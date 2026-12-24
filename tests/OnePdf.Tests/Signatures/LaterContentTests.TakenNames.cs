namespace OnePdf.Tests.Signatures;

/// <summary>Fields that updates add under names in use.</summary>
public partial class LaterContentTests
{
    // ---- Names in use ---------------------------------------------------------------------------------------------------

    private static string Hidden(string name, string extra = "", string type = "Tx") =>
        $"<< /Type /Annot /Subtype /Widget /FT /{type} /T ({name}) /Rect [0 0 0 0] /P 3 0 R /F 4 {extra} >>";

    private const string Utf16Total = "\\376\\377\\000t\\000o\\000t\\000a\\000l";

    // "total" is a field, and "order" groups "order.part".
    private static byte[] WithNames() => Signed(0,
        (3, Page("4 0 R 9 0 R 11 0 R")), (5, Form("4 0 R 9 0 R 8 0 R")),
        (8, "<< /T (order) /Kids [11 0 R] >>"), (9, Named("total", "/V (1)")), (11, Named("part", "/Parent 8 0 R")));

    private static byte[] Adding(byte[] file, params (int Number, string Body)[] more) => Update(file,
        [(3, Page("4 0 R 9 0 R 11 0 R 40 0 R")), (5, Form("4 0 R 9 0 R 8 0 R 40 0 R")), .. more]);

    [Theory]
    [InlineData("total", "Tx", "Refused")]
    [InlineData("total", "Sig", "Refused")]
    [InlineData("total.", "Tx", "Refused")]
    [InlineData(".total", "Tx", "Refused")]
    [InlineData(Utf16Total, "Tx", "Refused")]
    [InlineData("order", "Tx", "Refused")] // a node that only groups others
    [InlineData("order.part", "Tx", "Refused")]
    [InlineData("order..part", "Tx", "Refused")]
    [InlineData("Total", "Tx", "Accepted")]
    [InlineData("orders", "Tx", "Accepted")]
    [InlineData("total.more", "Tx", "Accepted")]
    [InlineData("", "Tx", "Accepted")] // no name
    public void AnAddedFieldMayNotTakeAName(string name, string type, string expected) =>
        Expect(Enum.Parse<Verdict>(expected), Adding(WithNames(), (40, Hidden(name, type: type))));

    [Fact]
    public void ANameIsTheSameThroughAnotherTree()
    {
        // Below the group that is there, by /Parent alone.
        Expect(Verdict.Refused, Adding(WithNames(), (40, Hidden("part", "/Parent 8 0 R"))));
        // A second node of the group's name, without a type, with a new name below it.
        Expect(Verdict.Refused, Adding(WithNames(), (40, "<< /T (order) /Kids [41 0 R] >>"), (41, "<< /T (new) /FT /Tx /Parent 40 0 R >>")));
        // By /Kids alone.
        Expect(Verdict.Refused, Adding(WithNames(), (40, "<< /T (order) /Kids [41 0 R] >>"), (41, "<< /T (part) /FT /Tx >>")));
        // Written inside the list.
        Expect(Verdict.Refused, Update(WithNames(), (5, Form("4 0 R 9 0 R 8 0 R << /T (total) /FT /Tx >>"))));
    }

    [Fact]
    public void TwoAddedFieldsMayNotShareAName()
    {
        byte[] file = Update(WithNames(), (3, Page("4 0 R 9 0 R 11 0 R 40 0 R 41 0 R")), (5, Form("4 0 R 9 0 R 8 0 R 40 0 R 41 0 R")),
            (40, Hidden("new")), (41, Hidden("new")));
        Expect(Verdict.Refused, file);
    }

    [Fact]
    public void ANameTakenByOneUpdateAndDroppedByTheNextCounts()
    {
        byte[] taken = Adding(WithNames(), (40, Hidden("total")));
        Expect(Verdict.Refused, Update(taken, (40, Hidden("other"))));
    }

    [Fact]
    public void AFieldWrittenAgainUnderANewNumberTakesTheName() => Expect(Verdict.Refused, Update(WithNames(),
        (3, Page("4 0 R 40 0 R 11 0 R")), (5, Form("4 0 R 40 0 R 8 0 R")), (40, Named("total", "/V (1)"))));

    [Fact]
    public void AnObjectThatWasNoFieldBeforeTakesTheNameOnceItIsListed()
    {
        byte[] orphan = Update(WithNames(), (40, Hidden("total")));
        Expect(Verdict.Refused, Adding(orphan));
    }

    [Fact]
    public void ASecondVerificationGivesTheSameAnswer()
    {
        byte[] file = Adding(WithNames(), (40, Hidden("total")));
        using var doc = PdfDocument.Open(file);
        PdfSignature signature = Assert.Single(doc.GetSignatures());
        Assert.False(signature.Verify(Pki.Trusting()).IsValid);
        Assert.False(signature.Verify(Pki.Trusting()).IsValid);
    }
}

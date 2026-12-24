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

    // ---- Mapping names, how names are written and how the tree is linked ------------------------------------------------

    [Theory]
    [InlineData("/TM (total)")]
    [InlineData("/TM (order..part)")]
    public void AMappingNameOfAnAddedFieldCounts(string mapping)
    {
        Expect(Verdict.Refused, Adding(WithNames(), (40, Hidden("new", mapping))));
        // A widget without a /T.
        Expect(Verdict.Refused, Adding(WithNames(), (40, "<< /Type /Annot /Subtype /Widget /FT /Tx /Rect [0 0 0 0] /P 3 0 R /F 4 " + mapping + " >>")));
    }

    [Fact]
    public void AMappingNameThatIsThereIsAName()
    {
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R")), (5, Form("4 0 R 9 0 R")), (9, Named("total", "/TM (sum)")));
        Expect(Verdict.Refused, Update(file, (3, Page("4 0 R 9 0 R 40 0 R")), (5, Form("4 0 R 9 0 R 40 0 R")), (40, Hidden("sum"))));
        Expect(Verdict.Accepted, Update(file, (3, Page("4 0 R 9 0 R 40 0 R")), (5, Form("4 0 R 9 0 R 40 0 R")), (40, Hidden("new", "/TM (other)"))));
    }

    [Theory]
    [InlineData("", "/TM (x)")]
    [InlineData("/TM (x)", "")]
    [InlineData("/TM (x)", "/TM (y)")]
    public void TheMappingNameOfAFieldMayNotChange(string before, string after)
    {
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R")), (5, Form("4 0 R 9 0 R")), (9, Named("total", before)));
        Expect(Verdict.Refused, Update(file, (9, Named("total", after))));
    }

    [Theory]
    [InlineData("a\\000")]
    [InlineData("a\\t")]
    [InlineData("a\\237")]
    [InlineData("a\\255")]
    [InlineData("\\376\\377\\000a\\000")]
    [InlineData("\\376\\377\\330\\000")]
    [InlineData("\\376\\377\\000\\033\\000e\\000n\\000\\033\\000a")]
    [InlineData("\\377\\376a\\000")]
    [InlineData("\\357\\273\\277a\\377")]
    public void AnAddedNameIsWrittenPlainly(string name) => ExpectUnknownWithTheOption(Adding(WithNames(), (40, Hidden(name))));

    [Theory]
    [InlineData("\\376\\377\\330\\075\\336\\000")]
    [InlineData("\\357\\273\\277\\303\\251")]
    [InlineData("\\030\\240")]
    public void OtherTextIsPlain(string name) => Expect(Verdict.Accepted, Adding(WithNames(), (40, Hidden(name))));

    [Fact]
    public void AnAddedFieldTreeIsMadeOfReferences()
    {
        ExpectUnknownWithTheOption(Adding(WithNames(), (40, "<< /T (new) /Kids [<< /T (below) /FT /Tx >>] >>")));
        ExpectUnknownWithTheOption(Adding(WithNames(), (40, "<< /T (new) /Kids [99 0 R] >>")));
        ExpectUnknownWithTheOption(Adding(WithNames(), (40, Hidden("new", "/Parent << /T (above) >>"))));
    }

    [Theory]
    [InlineData("/T 99 0 R")]
    [InlineData("/TU 99 0 R")]
    [InlineData("/V 99 0 R")]
    [InlineData("/AA 99 0 R")]
    [InlineData("/Parent 99 0 R")]
    [InlineData("/Parent 40 0 R")]
    [InlineData("/Parent 41 0 R")] // two that are each other's parent
    [InlineData("/Kids null")]
    [InlineData("/Parent null")]
    [InlineData("/Kids 99 0 R")]
    [InlineData("/Kids 41 0 R")]
    [InlineData("/Kids [99 0 R]")]
    public void ReferencesOfAnAddedFieldLeadSomewhere(string entry) => ExpectUnknownWithTheOption(Adding(WithNames(),
        (40, $"<< /Type /Annot /Subtype /Widget /FT /Tx /Rect [0 0 0 0] /P 3 0 R /F 4 {entry} >>"), (41, "<< /Parent 40 0 R >>")));
}

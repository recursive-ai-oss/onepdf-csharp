namespace OnePdf.Tests.Signatures;

/// <summary>Every object that an update adds has to be accounted for by a change the check understands.</summary>
public partial class LaterContentTests
{
    private const string Root = "/Type /Catalog /Pages 2 0 R /AcroForm 5 0 R";

    private const string Nothing = "/Type /XObject /Subtype /Form /BBox [0 0 10 10] /Resources << >>";

    private static string Empty(string dictionary = Nothing, string data = "x\u009c\u0003\u0000\u0000\u0000\u0000\u0001") =>
        $"<< {dictionary} /Filter /FlateDecode /Length {data.Length} >>\nstream\n{data}\nendstream";

    [Theory]
    [InlineData("<< >>")]
    [InlineData("(text)")]
    [InlineData("<< /Type /Sig >>")]
    [InlineData("<< /Length 3 >>\nstream\nabc\nendstream")]
    public void AnAddedObjectThatNothingRefersToLeavesTheResultOpen(string body) =>
        ExpectUnknownWithTheOption(Update(Signed(), (90, body)));

    [Theory]
    [InlineData("/DSS 90 0 R", "<< /Certs 91 0 R /VRI << /A 92 0 R >> >>", "[93 0 R]", "<< /TU 94 0 R >>", false)]
    [InlineData("/DSS 90 0 R", "<< /Certs [] /Other 91 0 R >>", "<< >>", "(a)", true)] // by an entry that is not followed
    [InlineData("/Other 90 0 R", "<< >>", "[]", "(a)", true)]
    public void OnlyTheEntriesOfAnUnderstoodChangeAreFollowed(string entry, string first, string second, string third, bool unknown)
    {
        (int, string)[] objects = [(1, $"<< {Root} {entry} >>"), (90, first), (91, second), (92, third),
            .. OnlyIfNamed(second, (93, Stream("abc"))), .. OnlyIfNamed(third, (94, "(20261224)"))];
        byte[] file = Update(Signed(), objects);
        if (unknown)
        {
            Assert.False(SignedPdf.VerifyOne(file, Pki.Trusting()).IsValid);
        }
        else
        {
            ExpectUnknownOrNot(false, file);
        }
    }

    [Fact]
    public void AnEmptyFormThatNothingRefersToIsAccepted()
    {
        byte[] file = Update(Signed(), (90, Empty()));
        ExpectUnknownOrNot(false, file);
        Assert.Contains(SignedPdf.VerifyOne(file, Pki.Trusting()).Changes, static c => c.ObjectNumber == 90 && c.Description.Contains("empty form", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Nothing + " /OC 1", "x\u009c\u0003\u0000\u0000\u0000\u0000\u0001")]
    [InlineData(Nothing + " /Subtype /Form", "x\u009c\u0003\u0000\u0000\u0000\u0000\u0001")]
    [InlineData("/Subtype /Form /BBox [0 0 10 10] /Resources << /Font << >> >>", "x\u009c\u0003\u0000\u0000\u0000\u0000\u0001")]
    [InlineData("/Subtype /Form /BBox [0 0 10 1 0 R]", "x\u009c\u0003\u0000\u0000\u0000\u0000\u0001")]
    [InlineData("/Subtype /Form", "x\u009c\u0003\u0000\u0000\u0000\u0000\u0001")] // no /BBox
    [InlineData(Nothing, "x\u009c\u0053\u0000\u0000\u0000\u0021\u0000\u0021")] // one space
    [InlineData(Nothing, "abc")]
    public void AnyOtherFormThatNothingRefersToLeavesTheResultOpen(string dictionary, string data) =>
        ExpectUnknownWithTheOption(Update(Signed(), (90, Empty(dictionary, data))));

    [Fact]
    public void AnEmptyFormThatSomethingRefersToIsNotExcused() =>
        ExpectUnknownWithTheOption(Update(Signed(), (90, Empty()), (91, "<< /Held 90 0 R >>"), (1, $"<< {Root} /DSS 91 0 R >>")));

    [Fact]
    public void AnObjectIsJudgedInTheUpdateThatWroteIt()
    {
        byte[] first = Update(Signed(), (1, $"<< {Root} /DSS 90 0 R >>"), (90, "<< >>"));
        ExpectUnknownOrNot(false, Update(first, (1, $"<< {Root} /DSS 91 0 R >>"), (91, "<< >>")));
        // Writing it again when nothing leads to it any more has to be accounted for anew.
        byte[] dropped = Update(first, (1, $"<< {Root} /DSS 91 0 R >>"), (91, "<< >>"));
        ExpectUnknownWithTheOption(Update(dropped, (90, "<< >>")));
    }
}

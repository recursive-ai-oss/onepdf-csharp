namespace OnePdf.Tests.Signatures;

/// <summary>A field below a read-only field or a push button.</summary>
public partial class LaterContentTests
{
    // ---- What is above the field that is filled -------------------------------------------------------------------------

    private static byte[] Below(string top, string middle = "", bool named = true) => Signed(0,
        (3, Page("4 0 R 9 0 R")), (5, Form("4 0 R 8 0 R")),
        (8, $"<< /T (order) {top} /Kids [11 0 R] >>"),
        (11, $"<< /T (part) {(named ? "/Parent 8 0 R" : string.Empty)} {middle} /Kids [9 0 R] >>"),
        (9, Named("total", "/Ff 0" + (named ? " /Parent 11 0 R" : string.Empty))));

    [Theory]
    [InlineData("", "", true, "Accepted")]
    [InlineData("/Ff 1", "", true, "Refused")]
    [InlineData("/Ff 1", "/Ff 0", true, "Refused")]
    [InlineData("", "/Ff 1", true, "Refused")]
    [InlineData("/Ff 1", "", false, "Refused")] // listed in /Kids only
    [InlineData("/FT /Btn /Ff 65536", "", true, "Refused")]
    [InlineData("/FT /Btn", "/Ff 65536", true, "Refused")]
    [InlineData("/FT /Btn", "", true, "Unchecked")]
    [InlineData("/FT /Sig", "", true, "Unchecked")]
    public void AFilledFieldTakesTheStricterAnswerFromAbove(string top, string middle, bool named, string expected)
    {
        byte[] file = Below(top, middle, named);
        Expect(Enum.Parse<Verdict>(expected), Update(file, (9, Named("total", "/Ff 0 /V (999)" + (named ? " /Parent 11 0 R" : string.Empty)))));
    }
}

namespace OnePdf.Tests.Signatures;

/// <summary>Default resources added or changed after signing that are not dictionaries (ISO 32000-2 Table 224).</summary>
public partial class LaterContentTests
{
    private const string FontEntry = "/Font << /F9 " + Helvetica + " >>";

    private static string StreamWithFont => Stream(string.Empty, " " + FontEntry);

    // Every signed field has its own appearance, so only the shape of what is added decides.
    private static byte[] SignedFieldWithAppearance(string? dr, int level = 0, params (int Number, string Body)[] more) =>
        Signed(level, Replacing([(3, Page("4 0 R 8 0 R")), (5, ResourceForm(dr)), (8, Widget("/AP << /N 9 0 R >>")), (9, Appearance("/Tx BMC EMC"))], more));

    private static (int, string)[] Replacing((int Number, string Body)[] objects, (int Number, string Body)[] more) =>
        [.. objects.Where(o => !more.Any(m => m.Number == o.Number)), .. more];

    [Theory]
    [InlineData("14 0 R")] // a stream
    [InlineData("[" + Helvetica + "]")]
    [InlineData("/Name")]
    public void AddedResourcesMustBeADictionary(string dr)
    {
        foreach (int level in new[] { 0, 2, 3 })
        {
            byte[] file = SignedFieldWithAppearance(null, level);
            Expect(Verdict.Refused, Update(file, (5, ResourceForm(dr)), (14, StreamWithFont)));
        }
    }

    [Theory]
    [InlineData("<< /Font 14 0 R >>", "Refused")]
    [InlineData("<< /ExtGState 14 0 R >>", "Refused")]
    [InlineData("<< /Font [1] >>", "Refused")]
    [InlineData("<< /ProcSet 14 0 R >>", "Refused")]
    [InlineData("<< /ProcSet [/PDF] >>", "Accepted")]
    public void AnAddedCategoryMustBeADictionary(string dr, string expected)
    {
        foreach (string? before in new[] { null, "<< >>" })
        {
            byte[] file = SignedFieldWithAppearance(before);
            Expect(Enum.Parse<Verdict>(expected), Update(file, [(5, ResourceForm(dr)), .. OnlyIfNamed(dr, (14, StreamWithFont))]));
        }
    }

    [Fact]
    public void ADictionaryNamedBeforeItExistedMayNotBecomeAStream() =>
        Expect(Verdict.Refused, Update(SignedFieldWithAppearance("14 0 R"), (14, StreamWithFont)));

    [Fact]
    public void SignedResourcesThatAreNotADictionaryMayStay() =>
        Expect(Verdict.Accepted, Update(SignedFieldWithAppearance("14 0 R", more: (14, StreamWithFont)), (5, ResourceForm("14 0 R"))));

    [Theory]
    [InlineData("<< " + FontEntry + " >>")]
    [InlineData("15 0 R")]
    public void SignedResourcesThatAreNotADictionaryMayNotChange(string dr) =>
        Expect(Verdict.Refused, Update(SignedFieldWithAppearance("14 0 R", more: (14, StreamWithFont)),
            (5, ResourceForm(dr)), (15, Stream("q Q", " " + FontEntry))));

    [Fact]
    public void TheFirstFormMayNotBringSuchResources()
    {
        const string catalog = "<< /Type /Catalog /Pages 2 0 R /Perms << /DocMDP 6 0 R >>";
        byte[] file = Signed(2, (1, catalog + " >>"), (3, Page("8 0 R")), (8, Widget("/AP << /N 9 0 R >>")), (9, Appearance("/Tx BMC EMC")));
        Expect(Verdict.Refused, Update(file, (1, catalog + " /AcroForm 40 0 R >>"), (14, StreamWithFont),
            (40, ResourceForm("14 0 R", fields: string.Empty))));
    }

    [Fact]
    public void ASignedFormThatWasNotADictionaryMayNotBecomeOne()
    {
        byte[] file = Signed(0, (3, Page("4 0 R")), (5, Stream(string.Empty, " /Fields [4 0 R] /SigFlags 3")));
        Expect(Verdict.Refused, Update(file, (5, ResourceForm(null, fields: "4 0 R"))));
    }

    // What cannot be read as it should be is taken to be a field that may use the default resources.
    [Theory]
    [InlineData("annotation")]
    [InlineData("parent")]
    public void AStreamAmongTheSignedFieldsCounts(string what)
    {
        const string parent = " /FT /Tx /T (Name)";
        byte[] file = what == "annotation"
            ? SignedFieldWithAppearance(OwnFont, more: [(3, Page("4 0 R 8 0 R 16 0 R")), (16, Stream(string.Empty, " /Subtype /Widget" + parent + " /Rect [10 130 100 150]"))])
            : SignedFieldWithAppearance(OwnFont, more: [(8, Widget("/Parent 16 0 R", type: "Sig")), (16, Stream(string.Empty, parent))]);
        ExpectUnknownWithTheOption(Update(file, (5, ResourceForm(AnotherName))));
    }
}

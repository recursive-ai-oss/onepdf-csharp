namespace OnePdf.Tests.Signatures;

/// <summary>Additions to the form's default resources (<c>/DR</c>) after signing.</summary>
public partial class LaterContentTests
{
    private const string SignedFields = "4 0 R 8 0 R";
    private const string OwnFont = "<< /Font << /Helv " + Helvetica + " >> >>";
    private const string AnotherName = "<< /Font << /Helv " + Helvetica + " /F9 " + Helvetica + " >> >>";

    private static string ResourceForm(string? dr, string extra = "", string fields = SignedFields) =>
        $"<< /Fields [{fields}] /SigFlags 3{(dr is null ? string.Empty : $" /DR {dr}")}{extra} >>";

    private static string Widget(string extra, string rect = "10 100 100 120", string type = "Tx") =>
        $"<< /Type /Annot /Subtype /Widget /FT /{type} /T (Name) /Rect [{rect}] /P 3 0 R /F 4 /DA (/Helv 10 Tf 0 g) {extra} >>";

    private static byte[] SignedWithField(string widget, string? dr = OwnFont, string extra = "", int level = 0, string fields = SignedFields) =>
        Signed(level, (3, Page("4 0 R 8 0 R")), (5, ResourceForm(dr, extra, fields)), (8, widget), (9, Appearance("/Tx BMC EMC")));

    [Theory]
    [InlineData(OwnFont, AnotherName)] // a new name
    [InlineData(OwnFont, "<< /Font << /Helv " + Helvetica + " >> /ExtGState << /G0 << /Type /ExtGState >> >> >>")] // a new category
    [InlineData(OwnFont, "<< /Font << /Helv " + Helvetica + " >> /ProcSet [/PDF] >>")]
    [InlineData(null, AnotherName)] // a first /DR
    [InlineData(null, "<< >>")]
    public void AddedResourceIsNotCheckedWhenASignedFieldHasNoAppearance(string? before, string after)
    {
        foreach (int level in new[] { 0, 2, 3 })
        {
            byte[] file = SignedWithField(Widget(string.Empty), before, level: level);
            Expect(Verdict.Unchecked, Update(file, (5, ResourceForm(after))));
        }
    }

    [Theory]
    [InlineData("/AP << /N 9 0 R >>", "", "Tx", "10 100 100 120", true)]
    [InlineData("/AP << /N << /Yes 9 0 R >> >> /AS /Yes", "", "Btn", "10 100 100 120", true)]
    [InlineData("", "", "Tx", "0 0 0 0", true)] // no box
    [InlineData("", "", "Sig", "10 100 100 120", true)]
    [InlineData("", " /NeedAppearances false", "Sig", "10 100 100 120", true)]
    [InlineData("/AP << >>", "", "Tx", "10 100 100 120", false)]
    [InlineData("/AP << /N 9 0 R >>", " /NeedAppearances true", "Tx", "10 100 100 120", false)]
    [InlineData("", " /NeedAppearances true", "Tx", "0 0 0 0", true)]
    [InlineData("/AP << /N 9 0 R >>", " /NeedAppearances (no)", "Tx", "10 100 100 120", false)]
    [InlineData("/F 8", "", "Tx", "0 0 0 0", false)] // NoZoom: the rectangle does not give the size
    [InlineData("/AP << /N 12 >>", "", "Tx", "10 100 100 120", false)]
    [InlineData("/AP << /N << >> >> /AS /Off", "", "Btn", "10 100 100 120", false)]
    [InlineData("/AP << /N << /Yes 9 0 R >> >>", "", "Btn", "10 100 100 120", false)] // no /AS
    [InlineData("/AP << /N << /Yes 9 0 R >> >> /AS /No", "", "Btn", "10 100 100 120", false)]
    [InlineData("/AP << /N << /Yes 9 0 R >> >> /AS /Off", "", "Btn", "10 100 100 120", true)]
    public void AddedResourceDependsOnTheSignedFields(string entries, string form, string type, string rect, bool accepted)
    {
        // A case that sets /F has it in place of the usual one: a key written twice could not be read without repair.
        string widget = Widget(entries, rect, type);
        widget = entries.StartsWith("/F ", StringComparison.Ordinal) ? widget.Replace(" /F 4", string.Empty, StringComparison.Ordinal) : widget;
        byte[] file = SignedWithField(widget, extra: form);
        Expect(accepted ? Verdict.Accepted : Verdict.Unchecked, Update(file, (5, ResourceForm(AnotherName, form))));
    }

    [Fact]
    public void AWidgetThatIsOnlyOnThePageCounts()
    {
        byte[] file = SignedWithField(Widget(string.Empty), fields: "4 0 R");
        Expect(Verdict.Unchecked, Update(file, (5, ResourceForm(AnotherName, fields: "4 0 R"))));
    }

    [Fact]
    public void AChangedResourceDictionaryOfItsOwnStaysRefused()
    {
        byte[] file = Signed(0, (3, Page("4 0 R 8 0 R")), (5, ResourceForm("14 0 R")), (8, Widget(string.Empty)), (14, OwnFont));
        Expect(Verdict.Refused, Update(file, (14, AnotherName)));
    }

    // Certified without any /AcroForm; the update brings the first one.
    [Theory]
    [InlineData("", false)]
    [InlineData("/AP << /N 9 0 R >>", true)]
    public void TheFirstFormCounts(string entries, bool accepted)
    {
        const string catalog = "<< /Type /Catalog /Pages 2 0 R /Perms << /DocMDP 6 0 R >>";
        byte[] file = Signed(2, (1, catalog + " >>"), (3, Page("8 0 R")), (8, Widget(entries)), (9, Appearance("/Tx BMC EMC")));
        Expect(accepted ? Verdict.Accepted : Verdict.Unchecked,
            Update(file, (1, catalog + " /AcroForm 40 0 R >>"), (40, ResourceForm("<< /Font << /F9 " + Helvetica + " >> >>", fields: string.Empty))));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ATimestampUpdateGetsTheSameAnswer(int level)
    {
        const string fields = SignedFields + " 13 0 R";
        byte[] file = SignedWithField(Widget(string.Empty), level: level);
        var objects = new Dictionary<int, string> { [5] = ResourceForm(AnotherName, fields: fields) };
        Expect(Verdict.Unchecked, SignedPdf.AppendDocumentTimestamp(file, DateTimeOffset.UtcNow, objects));
    }

    [Fact]
    public void ARefusalStaysARefusal()
    {
        byte[] file = SignedWithField(Widget(string.Empty), level: 1);
        Expect(Verdict.Refused, Update(file, (5, ResourceForm(AnotherName))));
    }
}

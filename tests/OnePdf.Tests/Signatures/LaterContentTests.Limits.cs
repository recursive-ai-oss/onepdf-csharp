using System.Globalization;
using System.Text;

namespace OnePdf.Tests.Signatures;

/// <summary>What is reached only so far: limits, fields listed by new fields, and objects held apart.</summary>
public partial class LaterContentTests
{
    private static PdfSignatureVerification WithTheOption(byte[] file) => SignedPdf.VerifyOne(
        file, new PdfSignatureVerifyOptions { TrustAnchors = Pki.Trusting().TrustAnchors, AllowUncheckedVisibleContent = true });

    // Fifty fields are given one long list each, which is more than is compared. Not all of them were looked at, so the
    // result is unknown whatever the option says.
    [Fact]
    public void ALimitThatIsReachedLeavesTheResultUnknown()
    {
        int[] fields = [.. Enumerable.Range(100, 50)];
        string list = string.Join(' ', fields.Select(static n => $"{n} 0 R"));
        static string Field(int n, string extra) => Named($"f{n}", extra, "Ch");
        byte[] file = Signed(0, [(3, Page("4 0 R " + list)), (5, Form("4 0 R " + list)), .. fields.Select(static n => (n, Field(n, string.Empty)))]);
        string values = "[" + string.Concat(Enumerable.Repeat("(a)", 100_000)) + "]";
        byte[] filled = Update(file, [(99, values), .. fields.Select(static n => (n, Field(n, "/V 99 0 R")))]);
        ExpectUnknownWithTheOption(filled);
        Assert.Contains(WithTheOption(filled).Warnings, static w => w.Contains("a limit was reached", StringComparison.Ordinal));
    }

    // What a field showed when signed is looked at once, not once for each of its widgets.
    [Fact]
    public void AFieldWithVeryManyWidgetsMayBeFilled()
    {
        string kids = string.Concat(Enumerable.Repeat("<< /Subtype /Widget /Parent 8 0 R /Rect [0 0 0 0] >> ", 4_000));
        byte[] file = Signed(0, (3, Page("4 0 R")), (5, Form("4 0 R 8 0 R")), (8, Parent(kids)));
        ExpectUnknownOrNot(false, Update(file, (8, Parent(kids, "/V (999)"))));
    }

    // A widget that more fields list than are followed.
    [Theory]
    [InlineData(4, false)]
    [InlineData(6, true)]
    public void MoreFieldsThanAreFollowedListOneWidget(int count, bool unknown)
    {
        int[] listers = [.. Enumerable.Range(30, count)];
        static string Lister(int n, string extra = "") => $"<< /T (g{n}) /FT /Tx /Kids [9 0 R] {extra} >>";
        byte[] file = Signed(0, [(3, Page("4 0 R 9 0 R")), (5, Form("4 0 R " + string.Join(' ', listers.Select(static n => $"{n} 0 R")))),
            (9, Child(string.Empty, 30)), .. listers.Select(static n => (n, Lister(n)))]);
        byte[] filled = Update(file, (30, Lister(30, "/V (999)")));
        Assert.Equal(unknown, WithTheOption(filled).Coverage == PdfSignatureCoverage.Unknown);
        Assert.Equal(!unknown, WithTheOption(filled).IsValid);
    }

    [Fact]
    public void FieldsThatListEachOther()
    {
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R")), (5, Form("4 0 R 8 0 R")), (8, Parent("9 0 R 30 0 R")), (9, Child()),
            (30, "<< /T (again) /Parent 8 0 R /Kids [8 0 R] >>"));
        ExpectUnknownOrNot(false, file);
        Assert.False(SignedPdf.VerifyOne(Update(file, (8, Parent("9 0 R 30 0 R", "/V (999)"))), Pki.Trusting()).IsValid);
    }

    // A name longer than is compared matches every name.
    [Theory]
    [InlineData("", "Accepted")]
    [InlineData("/Ff 1", "Refused")]
    public void ANameTooLongToCompare(string other, string expected)
    {
        byte[] file = SignedPair(Named("total"), Named(new string('n', 5000), other));
        Expect(Enum.Parse<Verdict>(expected), Update(file, (9, Named("total", "/V (999)"))));
    }

    // A new field that lists a signed widget gives it a value as a field above it would.
    [Theory]
    [InlineData("", "/FT /Tx", "Accepted")]
    [InlineData("/Ff 1", "/FT /Tx", "Refused")]
    [InlineData("/Ff 65536", "/FT /Btn", "Refused")]
    public void ANewFieldThatListsASignedWidget(string widget, string lister, string expected)
    {
        byte[] file = Signed(0, (3, Page("4 0 R 9 0 R")), (5, Form("4 0 R 9 0 R")), (9, Child("/T (w) " + widget, 0).Replace("/Parent 0 0 R", "/FT /Tx", StringComparison.Ordinal)));
        byte[] updated = Update(file, (5, Form("4 0 R 9 0 R 30 0 R")), (30, $"<< {lister} /Kids [9 0 R] /V (999) >>"));
        if (expected == "Accepted")
        {
            Assert.DoesNotContain(SignedPdf.VerifyOne(updated, Pki.Trusting()).Changes, static c => c.Description.StartsWith("a value was set", StringComparison.Ordinal));
        }
        else
        {
            Assert.Contains(SignedPdf.VerifyOne(updated, Pki.Trusting()).Changes, static c => c.Description.EndsWith("may not be given", StringComparison.Ordinal));
        }
    }

    // Once a value changed, every field's /V must be of its field's type.
    [Theory]
    [InlineData("/FT /Tx /V 5", true)]
    [InlineData("/FT /Tx /V /x", true)]
    [InlineData("/FT /Tx /V [(a)]", true)]
    [InlineData("/FT /Ch /V [(a) 5]", true)]
    [InlineData("/FT /Btn /V << >>", true)]
    [InlineData("/FT /Sig /V (a)", true)]
    [InlineData("/V 5", true)]
    [InlineData("/FT /Ch /V [(a)]", false)]
    [InlineData("/FT /Btn /V /Off", false)]
    [InlineData("/FT /Btn /V (Yes)", false)]
    [InlineData("/V /x", false)]
    public void EveryValueMustFitItsField(string entries, bool unknown)
    {
        byte[] file = SignedPair(Named("total"), $"<< /Type /Annot /Subtype /Widget /T (else) /Rect [0 0 0 0] /P 3 0 R {entries} >>");
        byte[] filled = Update(file, (9, Named("total", "/V (999)")));
        Assert.Equal(unknown, WithTheOption(filled).Warnings.Any(static w => w.Contains("/V; EntryType", StringComparison.Ordinal)));
        if (unknown)
        {
            ExpectUnknownWithTheOption(filled);
        }
    }

    // A name held in an object of its own is read with the field: an unrelated field may have the filled one's name.
    [Theory]
    [InlineData("(else)", false)]
    [InlineData("(else) x", true)]
    public void ANameInAnObjectOfItsOwnIsReadAsWritten(string held, bool unknown)
    {
        byte[] file = SignedPair(Named("total"), "<< /Type /Annot /Subtype /Widget /FT /Tx /T 30 0 R /Rect [0 0 0 0] /P 3 0 R >>", (30, held));
        ExpectUnknownOrNot(unknown, Update(file, (9, Named("total", "/V (999)"))));
    }

    // The members and the header of an update's object stream, and the number of its cross-reference stream.
    [Theory]
    [InlineData("51 0 ", "<< /A 1 >>", "<< >>", false)]
    [InlineData("51 0 ", "<< /Q x >>", "<< >>", true)]
    [InlineData("51 0 0 ", "<< /A 1 >>", "<< >>", true)]
    [InlineData("51 0 ", "<< /A 1 >>", "<< /Held 52 0 R >>", true)]
    public void AnObjectStreamInAnUpdate(string header, string member, string signedObject, bool unknown)
    {
        byte[] file = Signed(0, (20, signedObject));
        var text = new StringBuilder("\n");
        long holder = file.Length + text.Length;
        string data = header + member;
        text.Append(CultureInfo.InvariantCulture, $"50 0 obj\n<< /Type /ObjStm /N 1 /First {header.Length} /Length {data.Length} >>\nstream\n{data}\nendstream\nendobj\n");
        long xref = file.Length + text.Length;
        var entries = new StringBuilder();
        foreach ((int type, long second) in new[] { (1, holder), (2, 50L), (1, xref) })
        {
            entries.Append((char)type);
            for (int shift = 24; shift >= 0; shift -= 8)
            {
                entries.Append((char)((second >> shift) & 255));
            }

            entries.Append('\0').Append('\0');
        }

        text.Append(CultureInfo.InvariantCulture, $"52 0 obj\n<< /Type /XRef /W [1 4 2] /Index [50 3] /Size 100 /Root 1 0 R /Info 51 0 R /Prev {SignedPdf.LastStartXref(file)} /Length {entries.Length} >>\nstream\n{entries}\nendstream\nendobj\nstartxref\n{xref}\n%%EOF\n");
        ExpectUnknownOrNot(unknown, [.. file, .. Encoding.Latin1.GetBytes(text.ToString())]);
    }
}

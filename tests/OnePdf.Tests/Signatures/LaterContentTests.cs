using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace OnePdf.Tests.Signatures;

/// <summary>
/// What an unsigned update may add to what the pages show: nothing that could leave the signed content unreadable or looking
/// different. An update that cannot be confirmed harmless is reported as not checked, which the caller may choose to accept.
/// </summary>
public partial class LaterContentTests
{
    private static readonly TestPki Pki = TestPki.Shared;

    private const string SignedAnnots = "4 0 R 8 0 R 9 0 R 10 0 R";
    private const string Fields = SignedAnnots;
    private const string Helvetica = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>";

    private enum Verdict
    {
        Accepted,
        Unchecked,
        Refused,
    }

    private static string Page(string annots) =>
        $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources << /Font << /F1 {Helvetica} >> >> /Annots [{annots}] >>";

    private static string Form(string fields, string extra = "", string da = "/Helv 0 Tf 0 g") =>
        $"<< /Fields [{fields}] /SigFlags 3 /DA ({da}) /DR << /Font << /Helv {Helvetica} >> >>{extra} >>";

    private static string Stream(string data, string extra = "") => $"<< /Length {data.Length}{extra} >>\nstream\n{data}\nendstream";

    private static string Appearance(string content, string box = "0 0 90 20") =>
        Stream(content, $" /Type /XObject /Subtype /Form /BBox [{box}] /Resources << /Font << /Helv {Helvetica} >> >>");

    private static string Text(string name, string extra) => $"<< /Type /Annot /Subtype /Widget /FT /Tx /T ({name}) /Rect [{(name == "Other" ? "10 130 100 150" : "10 100 100 120")}] /P 3 0 R /F 4 /DA (/Helv 10 Tf 0 g) {extra} >>";

    private static byte[] Signed(int level = 0, params (int Number, string Body)[] objects) =>
        SignedPdf.SignWith(
            SignedPdf.BaseFile(new SignedPdf.Options { CertifyLevel = level > 0 ? level : null, ExtraObjects = objects.ToDictionary(static o => o.Number, static o => o.Body) }, out _),
            Pki.RsaSigner, new CmsSpec { Cades = false });

    private static byte[] Update(byte[] file, params (int Number, string Body)[] objects) =>
        SignedPdf.Append(file, objects.ToDictionary(static o => o.Number, static o => o.Body), Math.Max(100, objects.Max(static o => o.Number) + 1));

    /// <summary>Appends annotations (objects 40 onwards) to the page.</summary>
    private static byte[] Add(byte[] file, params string[] annots) => Update(file,
        [(3, Page(SignedAnnots + string.Concat(annots.Select(static (_, i) => $" {40 + i} 0 R")))), .. annots.Select(static (a, i) => (40 + i, a))]);

    // The object, only where 'by' refers to it: an added object that nothing accounts for leaves the result open.
    private static IEnumerable<(int Number, string Body)> OnlyIfNamed(string by, (int Number, string Body) item) =>
        by.Contains($"{item.Number} 0 R", StringComparison.Ordinal) ? [item] : [];

    private static string Dump(PdfSignatureVerification v) =>
        $"{v.Coverage}: " + string.Join(" | ", v.Changes.Select(static c => $"{c.ObjectNumber} {c.Category} {c.Allowed} {c.IsUncheckedVisibleContent} {c.Description}"))
        + " / " + string.Join(" ", v.Warnings);

    private static void Expect(Verdict expected, byte[] file, PdfSignatureVerifyOptions? options = null)
    {
        options ??= Pki.Trusting();
        PdfSignatureVerification v = SignedPdf.VerifyOne(file, options);
        PdfSignatureVerification lenient = SignedPdf.VerifyOne(file, new PdfSignatureVerifyOptions
        {
            TrustAnchors = options.TrustAnchors,
            RevocationCheck = options.RevocationCheck,
            AllowUncheckedVisibleContent = true,
        });
        Assert.True(v.IsValid == (expected == Verdict.Accepted), $"expected {expected}: {Dump(v)}");
        Assert.True(v.HasOnlyUncheckedVisibleContent == (expected == Verdict.Unchecked), $"expected {expected}: {Dump(v)}");
        Assert.True(lenient.IsValid == (expected != Verdict.Refused), $"expected {expected}, option on: {Dump(lenient)}");
        Assert.False(lenient.HasOnlyUncheckedVisibleContent);
        if (expected == Verdict.Unchecked)
        {
            Assert.Equal(PdfSignatureCoverage.EarlierRevisionDisallowedChanges, v.Coverage);
            Assert.Contains(v.Changes, static c => c.IsUncheckedVisibleContent && !c.Allowed);
            Assert.Contains(lenient.Changes, static c => c.IsUncheckedVisibleContent && c.Allowed);
        }
    }

    // ---- New fields -----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("", false)] // viewers draw a widget without /AP in its box
    [InlineData("/V (Pay 10000) /MK << /BG [1 1 1] >>", false)]
    [InlineData("/V (Pay 10000)", false)]
    [InlineData("/DV (Pay 10000)", false)]
    [InlineData("/MK << /BG [0 0 0] >>", false)]
    [InlineData("/AP << /N 41 0 R >>", false)] // viewers make a frame of their own for some fields, whatever /AP paints
    public void NewFieldMustShowNothing(string extra, bool accepted)
    {
        foreach (int level in new[] { 0, 2, 3 })
        {
            byte[] file = Update(Signed(level), [(3, Page(SignedAnnots + " 40 0 R")), (5, Form(Fields + " 40 0 R")), (40, Text("New", extra)), .. OnlyIfNamed(extra, (41, Appearance("")))]);
            Expect(accepted ? Verdict.Accepted : Verdict.Unchecked, file);
        }
    }

    [Fact]
    public void NewFieldWithoutAreaShowsNothingUnlessItHoldsAValue()
    {
        const string widget = "<< /Type /Annot /Subtype /Widget /FT /Tx /T (New) /Rect [0 0 0 0]";
        Expect(Verdict.Accepted, Add(Signed(3), widget + " >>"));
        Expect(Verdict.Unchecked, Add(Signed(3), widget + " /V (Pay 10000) >>"));
    }

    [Fact]
    public void NewWidgetInheritsWhatItsParentShows() =>
        Expect(Verdict.Unchecked, Update(Signed(),
            (3, Page(SignedAnnots + " 40 0 R")), (5, Form(Fields + " 42 0 R")),
            (40, "<< /Type /Annot /Subtype /Widget /Parent 42 0 R /Rect [10 100 100 120] >>"),
            (42, "<< /FT /Tx /T (New) /V (Pay 10000) /Kids [40 0 R] >>")));

    // ---- Text markup ----------------------------------------------------------------------------------------------------

    private static string Markup(string subtype, string extra = "", string quad = "20 212 120 212 20 196 120 196", int flags = 4) =>
        $"<< /Type /Annot /Subtype /{subtype} /Rect [20 196 120 212] /F {flags} /QuadPoints [{quad}] {extra} >>";

    // A mark over text can change what it says, so markup of any kind counts as visible content.
    [Theory]
    [InlineData("Highlight", "")]
    [InlineData("Highlight", "/C [1 1 0]")]
    [InlineData("Highlight", "/AP << /N 41 0 R >>")]
    [InlineData("Underline", "/C [1 0 0]")]
    [InlineData("StrikeOut", "/C [1 1 1]")]
    [InlineData("Squiggly", "")]
    [InlineData("Caret", "")]
    public void AddedMarkupIsNotChecked(string subtype, string extra) =>
        Expect(Verdict.Unchecked, Update(Signed(), [(3, Page(SignedAnnots + " 40 0 R")), (40, Markup(subtype, extra)),
            .. OnlyIfNamed(extra, (41, Appearance("1 1 0 rg 0 0 90 20 re f")))]));

    [Theory]
    [InlineData("false", true)]
    [InlineData("true", false)]
    public void PopupMustBeClosed(string open, bool accepted) =>
        Expect(accepted ? Verdict.Accepted : Verdict.Unchecked, Add(Signed(3), $"<< /Type /Annot /Subtype /Popup /Rect [0 0 200 200] /Open {open} >>"));

    // ---- Annotations where they may change (level 3) --------------------------------------------------------------------

    [Theory]
    [InlineData("<< /Type /Annot /Subtype /Square /Rect [0 0 300 300] /IC [1 1 1] >>", false)]
    [InlineData("<< /Type /Annot /Subtype /FreeText /Rect [0 0 300 300] /Contents (Pay 10000) /DA (/Helv 10 Tf 0 g) >>", false)]
    [InlineData("<< /Type /Annot /Subtype /Link /Rect [0 0 300 300] /Border [0 0 0] >>", true)]
    [InlineData("<< /Type /Annot /Subtype /Link /Rect [0 0 300 300] /C [1 1 1] /BS << /W 200 >> >>", false)]
    [InlineData("<< /Type /Annot /Subtype /Popup /Rect [0 0 300 300] >>", true)]
    [InlineData("<< /Type /Annot /Subtype /Popup /Rect [0 0 300 300] /Open 150 0 R >>", false)] // a later update could define it
    public void AddedAnnotationsAtLevel3(string annot, bool accepted) => Expect(accepted ? Verdict.Accepted : Verdict.Unchecked, Add(Signed(3), annot));

    private const string Note = "<< /Type /Annot /Subtype /Stamp /Rect [10 200 110 240] /F 4 /AP << /N 15 0 R >> /Contents (note) >>";

    private static byte[] WithStamp() => Signed(3, (3, Page(SignedAnnots + " 14 0 R")), (14, Note), (15, Appearance("0 g 0 0 5 5 re f")));

    [Fact]
    public void SignedAnnotationsAtLevel3()
    {
        byte[] file = WithStamp();
        Expect(Verdict.Unchecked, Update(file, (3, Page(SignedAnnots))));
        Expect(Verdict.Unchecked, Update(file, (14, Note.Replace("10 200 110 240", "0 0 300 300", StringComparison.Ordinal))));
        Expect(Verdict.Refused, Update(file, (15, Appearance("1 g 0 0 90 20 re f"))));
        Expect(Verdict.Unchecked, Update(file, (14, Note.Replace("(note)", "(another note)", StringComparison.Ordinal))));
        Expect(Verdict.Accepted, Update(file, (14, Note.Replace("(note)", "(note) /M (D:20260301000000Z) /NM (a)", StringComparison.Ordinal))));
    }

    // ---- Existing fields ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public void FillingAnEmptyFieldIsAcceptedAndChangingAValueIsNotChecked(int level)
    {
        byte[] file = Signed(level);
        byte[] filled = Update(file, (9, Text("Other", "/V (Alice)")));
        Expect(Verdict.Accepted, filled);
        Expect(Verdict.Accepted, Update(filled, (9, Text("Other", "/V (Alicia)"))));
        Expect(Verdict.Unchecked, Update(file, (8, Text("Name", "/V (Alice)"))));
    }

    [Fact]
    public void ValueOfTheWrongTypeIsNotChecked() => ExpectUnknownWithTheOption(Update(Signed(), (9, Text("Other", "/V /Alice"))));

    [Fact]
    public void AppearanceChangedWithoutAValueIsNotChecked() =>
        Expect(Verdict.Unchecked, Update(Signed(), (9, Text("Other", "/AP << /N 41 0 R >>")), (41, Appearance("BT /Helv 10 Tf 2 5 Td (Pay 10000) Tj ET"))));

    [Fact]
    public void ReadOnlyFieldAndUnsignedSignatureFieldMayNotChange()
    {
        byte[] file = Signed(0, (9, Text("Other", "/Ff 1")));
        Expect(Verdict.Refused, Update(file, (9, Text("Other", "/Ff 1 /V (Alice)"))));
        Expect(Verdict.Refused, Update(Signed(), (10, "<< /Type /Annot /Subtype /Widget /FT /Sig /T (Sig2) /Rect [110 10 200 50] /P 3 0 R /F 132 /AP << /N 41 0 R >> >>"),
            (41, Appearance("0 g 0 0 90 40 re f"))));
    }

    // ---- What viewers make of an appearance ------------------------------------------------------------------------------

    [Theory]
    [InlineData(" /Subtype /Form", true)]
    [InlineData("", true)]
    [InlineData(" /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceGray /BitsPerComponent 8", false)] // some viewers draw it
    public void AnAppearanceIsAForm(string subtype, bool accepted) => Expect(accepted ? Verdict.Accepted : Verdict.Unchecked,
        Update(Signed(), (3, Page(SignedAnnots + " 40 0 R")), (5, Form(Fields + " 40 0 R")),
            (40, "<< /Type /Annot /Subtype /Widget /FT /Sig /T (New) /Rect [0 0 0 0] /P 3 0 R /F 132 /AP << /N 41 0 R >> >>"),
            (41, Stream("%", $" /Type /XObject{subtype} /BBox [0 0 1 1]"))));

    [Theory]
    [InlineData("/Rect [0 0 0 0]", true)]
    [InlineData("/Rect [0 0 200 200]", false)] // viewers may take it for the button that has its name
    public void AnAddedSignatureFieldThatIsNotTrustedHasNoArea(string rect, bool accepted) => Expect(accepted ? Verdict.Accepted : Verdict.Unchecked,
        Update(Signed(), (3, Page(SignedAnnots + " 40 0 R")), (5, Form(Fields + " 40 0 R")),
            (40, $"<< /Type /Annot /Subtype /Widget /FT /Sig /T (New) {rect} /P 3 0 R /F 132 /V 42 0 R /AP << /N 41 0 R >> >>"),
            (41, Appearance("")), (42, "<< /Type /Sig >>")));

    [Theory]
    [InlineData("/AP << /N 41 0 R >>", "1 0 0 1 2 2 cm", true)]
    [InlineData("/AP << /N 41 0 R >>", "1 0 0 1 2 2 cm 1 0 0 1 2 2 cm", false)]
    [InlineData("/AP << /D 41 0 R >>", "", false)]
    [InlineData("/AP << /N << /Yes 41 0 R >> >>", "", false)]
    public void TheNewAppearanceOfAFill(string ap, string content, bool accepted) => Expect(accepted ? Verdict.Accepted : Verdict.Unchecked,
        Update(Signed(), (9, Text("Other", "/V (Alice) " + ap)), (41, Appearance(content))));

    [Theory]
    [InlineData(1 << 20, true)]
    [InlineData((1 << 20) + 1, false)]
    public void AJudgedAppearanceIsAtMostOneMebibyte(int length, bool accepted) => Expect(accepted ? Verdict.Accepted : Verdict.Unchecked,
        Update(Signed(), (9, Text("Other", "/V (Alice) /AP << /N 41 0 R >>")), (41, Appearance(new string(' ', length)))));

    // Another library matches these descriptions word for word.
    [Fact]
    public void DescriptionsOfACatalogThatHoldsTheFormItself()
    {
        static string Catalog(string fields, string extra) => $"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [{fields}] /SigFlags 3 >>{extra} >>";
        byte[] file = Signed(0, (1, Catalog("4 0 R", "")));
        byte[] updated = Update(file, (1, Catalog("4 0 R 40 0 R", " /DSS 60 0 R")), (3, Page(SignedAnnots + " 40 0 R")),
            (40, "<< /Type /Annot /Subtype /Widget /FT /Sig /T (New) /Rect [0 0 0 0] /P 3 0 R /F 132 >>"), (60, "<< /Type /DSS >>"));
        string[] found = [.. SignedPdf.VerifyOne(updated, Pki.Trusting()).Changes.Select(static c => c.Description)];
        const string why = "catalog changed: form definition (signature fields were added to the form's field list), validation data";
        Assert.Contains(why, found);
        Assert.Contains("new object: " + why, found);
    }

    // ---- The form -------------------------------------------------------------------------------------------------------

    [Fact]
    public void FormDefaultsThatRedrawSignedFieldsAreNotChecked()
    {
        byte[] file = Signed();
        Expect(Verdict.Unchecked, Update(file, (5, Form(Fields, da: "/Helv 40 Tf 1 g"))));
        Expect(Verdict.Unchecked, Update(file, (5, Form(Fields, " /Q 2"))));
        Expect(Verdict.Accepted, Update(file, (5, Form(Fields, " /NeedAppearances false"))));

        // Field "Name" holds a value and has no signed appearance to compare with.
        Expect(Verdict.Unchecked, Update(file, (5, Form(Fields, " /NeedAppearances true"))));
    }

    // A redraw changes nothing only where the signed revision has no field or widget but signature fields.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void RedrawIsAcceptedOnlyWhereThereAreOnlySignatureFields(bool textField, bool accepted)
    {
        byte[] file = SignedPdf.SignWith(SignedPdf.BaseFile(new SignedPdf.Options { TextFields = textField }, out _), Pki.RsaSigner, new CmsSpec { Cades = false });
        Expect(accepted ? Verdict.Accepted : Verdict.Unchecked, Update(file, (5, Form(textField ? Fields : "4 0 R", " /NeedAppearances true"))));
    }

    [Fact]
    public void RedrawWithACheckBoxIsNotChecked()
    {
        byte[] file = Signed(0, (8, "<< /Type /Annot /Subtype /Widget /FT /Btn /T (Name) /Rect [10 100 30 120] /F 4 /V /Off /AS /Off >>"));
        Expect(Verdict.Unchecked, Update(file, (5, Form(Fields, " /NeedAppearances true"))));
    }

    // A /DA the form did not have matters to no signature field; anything else could take its text settings from it.
    [Theory]
    [InlineData("signature fields only", null, true)]
    [InlineData("text field in the form", "/Fields [4 0 R 8 0 R]", false)]
    [InlineData("text field only on the page", "/Fields [4 0 R]", false)]
    [InlineData("free text without its own settings", "/Fields [4 0 R]", false)]
    public void ADefaultAppearanceAddedToAForm(string kind, string? fields, bool accepted)
    {
        string form = $"{fields ?? "/Fields [4 0 R]"} /SigFlags 3";
        var objects = new Dictionary<int, string> { [5] = $"<< {form} >>" };
        if (fields is not null)
        {
            objects[3] = Page("4 0 R 8 0 R");
            objects[8] = kind.StartsWith("free", StringComparison.Ordinal)
                ? "<< /Type /Annot /Subtype /FreeText /Rect [10 100 100 120] /F 4 /Contents (note) >>"
                : "<< /Type /Annot /Subtype /Widget /FT /Tx /T (Name) /Rect [10 100 100 120] /P 3 0 R /F 4 >>";
        }

        byte[] file = SignedPdf.SignWith(SignedPdf.BaseFile(new SignedPdf.Options { TextFields = false, ExtraObjects = objects }, out _), Pki.RsaSigner, new CmsSpec { Cades = false });
        Expect(accepted ? Verdict.Accepted : Verdict.Unchecked,
            Update(file, (5, $"<< {form} /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv {Helvetica} >> >> >>")));
    }

    // A trusted later signature's appearance uses a resource under a name that elsewhere leads back up a tree.
    [Theory]
    [InlineData("P")]
    [InlineData("V")]
    [InlineData("Parent")]
    public void ResourceOfALaterSignatureChangedAfterwards(string resource)
    {
        const string box = " /Type /XObject /Subtype /Form /BBox [0 0 300 300]";
        byte[] two = SignedPdf.Sign(
            SignedPdf.Append(Signed(), new Dictionary<int, string>
            {
                [3] = Page(SignedAnnots + " 14 0 R"),
                [5] = Form(Fields + " 14 0 R"),
                [14] = "<< /Type /Annot /Subtype /Widget /FT /Sig /T (Two) /Rect [0 0 300 300] /P 3 0 R /F 132 /V 15 0 R /AP << /N 16 0 R >> >>",
                [15] = $"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /ByteRange [0 0000000000 0000000000 0000000000] /Contents <{new string('0', SignedPdf.ContentsBytes * 2)}> >>",
                [16] = Stream($"/{resource} Do", box + $" /Resources << /XObject << /{resource} 17 0 R >> >>"),
                [17] = Stream("0 g 250 5 20 20 re f", box),
            }, 18),
            digest => CmsKit.Build(digest(HashAlgorithmName.SHA256), Pki.EcSigner, [Pki.EcSigner, Pki.Intermediate], new CmsSpec { Scheme = SigScheme.Ecdsa }));
        Expect(Verdict.Accepted, two);
        byte[] three = Update(two, (17, Stream("1 g 0 0 300 300 re f", box)));
        Assert.False(SignedPdf.VerifyOne(three, Pki.Trusting()).IsValid);
    }

    // A viewer already shows the selection that /I names, so such a list box is not empty.
    [Theory]
    [InlineData("", Verdict.Unchecked)]
    [InlineData("/Ff 1", Verdict.Refused)]
    public void TheSelectionOfAListBoxThatShowsOneCannotChange(string flags, object expected)
    {
        string list = $"<< /Type /Annot /Subtype /Widget /FT /Ch /T (List) /Rect [10 100 100 160] /P 3 0 R /F 4 {flags} /Opt [(a) (b)] /DA (/Helv 10 Tf 0 g)";
        byte[] file = Signed(0, (8, list + " /I [0] >>"));
        Expect((Verdict)expected, Update(file, (8, list + " /I [1] >>")));
        Expect((Verdict)expected, Update(file, (8, list + " /I [1] /V (b) >>")));
    }

    // Signing software locks the widget of the field it fills; no other flag may change. Below level 3 /F may not change at all.
    [Theory]
    [InlineData(3, 132, true, Verdict.Accepted)]
    [InlineData(3, 644, true, Verdict.Accepted)]
    [InlineData(3, 132, false, Verdict.Unchecked)]
    [InlineData(3, 6, true, Verdict.Unchecked)]
    [InlineData(3, 12, true, Verdict.Unchecked)]
    [InlineData(3, 20, true, Verdict.Unchecked)]
    [InlineData(0, 132, true, Verdict.Refused)]
    public void ALaterSignatureMayLockTheFieldItFills(int level, int flags, bool trusted, object expected)
    {
        static string Field(int f, string value) => $"<< /Type /Annot /Subtype /Widget /FT /Sig /T (Sig2) /Rect [110 10 200 50] /P 3 0 R /F {f}{value} >>";
        byte[] file = SignedPdf.Sign(
            SignedPdf.Append(Signed(level, (10, Field(4, string.Empty))), new Dictionary<int, string>
            {
                [10] = Field(flags, " /V 11 0 R"),
                [11] = $"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /ByteRange [0 0000000000 0000000000 0000000000] /Contents <{new string('0', SignedPdf.ContentsBytes * 2)}> >>",
            }, 12),
            digest => trusted
                ? CmsKit.Build(digest(HashAlgorithmName.SHA256), Pki.RsaSigner, [Pki.RsaSigner, Pki.Intermediate], new CmsSpec())
                : CmsKit.Build(digest(HashAlgorithmName.SHA256), Pki.Stranger, [Pki.Stranger, Pki.OtherRoot], new CmsSpec()));
        Expect((Verdict)expected, file);
    }

    // ---- Later signatures -----------------------------------------------------------------------------------------------

    private static byte[] Countersign(byte[] file, X509Certificate2 signer, IReadOnlyList<X509Certificate2> chain, Func<byte[], byte[]>? alter = null) =>
        SignedPdf.AppendSecondSignature(file, digest =>
        {
            byte[] cms = CmsKit.Build(digest(HashAlgorithmName.SHA256), signer, chain, new CmsSpec { Scheme = signer.GetRSAPublicKey() is null ? SigScheme.Ecdsa : SigScheme.RsaPkcs1 });
            return alter is null ? cms : alter(cms);
        });

    [Fact]
    public void VisibleSignatureCountsOnlyWhenItLeadsToATrustedCertificate()
    {
        byte[] file = Signed();
        Expect(Verdict.Accepted, Countersign(file, Pki.EcSigner, [Pki.EcSigner, Pki.Intermediate]));
        Expect(Verdict.Unchecked, Countersign(file, Pki.Stranger, [Pki.Stranger, Pki.OtherRoot]));
        Expect(Verdict.Unchecked, Countersign(file, Pki.EcSigner, [Pki.EcSigner, Pki.Intermediate]), new PdfSignatureVerifyOptions
        {
            TrustAnchors = [Pki.RootAnchor],
            RevocationCheck = static (certificate, _) => certificate.Subject.Contains("Edna", StringComparison.Ordinal) ? PdfRevocationStatus.Revoked : PdfRevocationStatus.Good,
        });
    }

    private static byte[] CountersignWithTimestamp(X509Certificate2 signer, IReadOnlyList<X509Certificate2> chain, X509Certificate2? tsa,
        DateTimeOffset? time = null, bool mismatched = false) =>
        SignedPdf.AppendSecondSignature(Signed(), digest =>
        {
            var spec = new CmsSpec { Timestamp = true, TimestampAuthority = tsa, TimestampTime = time };
            byte[] cms = CmsKit.Build(digest(HashAlgorithmName.SHA256), signer, chain, spec);
            if (mismatched)
            {
                // The token's imprint is the digest of the signature value, which ends just before the token; change it there.
                int at = cms.AsSpan().IndexOf(SHA256.HashData(SignatureValue(cms)));
                cms[at] ^= 1;
            }

            return cms;
        });

    // The one 256-byte octet string whose digest the time-stamp names.
    private static byte[] SignatureValue(byte[] cms)
    {
        ReadOnlySpan<byte> header = [0x04, 0x82, 0x01, 0x00];
        for (int at = cms.AsSpan().IndexOf(header); ; at += 1 + cms.AsSpan(at + 1).IndexOf(header))
        {
            byte[] value = cms[(at + 4)..(at + 260)];
            if (cms.AsSpan().IndexOf(SHA256.HashData(value)) >= 0)
            {
                return value;
            }
        }
    }

    // The embedded time-stamp says when, not who: it cannot take away what the signature itself proves.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALaterSignatureWithABadTimestampStillCounts(bool mismatched)
    {
        byte[] file = CountersignWithTimestamp(Pki.RsaSigner, [Pki.RsaSigner, Pki.Intermediate], mismatched ? null : Pki.OtherTsa, mismatched: mismatched);
        PdfSignatureVerification later = SignedPdf.VerifyOne(file, Pki.Trusting(), index: 1);
        Assert.False(later.Timestamp!.IsValid);
        Assert.Equal(mismatched ? PdfCheckStatus.Invalid : PdfCheckStatus.Valid, later.Timestamp.Imprint);
        Assert.False(later.IsValid);
        Expect(Verdict.Accepted, file);
    }

    [Fact]
    public void ATrustedTimestampDoesNotMakeAStrangerTrusted() =>
        Expect(Verdict.Unchecked, CountersignWithTimestamp(Pki.Stranger, [Pki.Stranger, Pki.OtherRoot], tsa: null));

    [Fact]
    public void TheTimeOfABadTimestampIsNotUsedForTheChain()
    {
        DateTimeOffset claimed = DateTimeOffset.UtcNow.AddYears(-3);
        byte[] file = CountersignWithTimestamp(Pki.ExpiredSigner, [Pki.ExpiredSigner, Pki.Intermediate], Pki.OtherTsa, claimed);
        PdfSignatureVerification later = SignedPdf.VerifyOne(file, Pki.Trusting(), index: 1);
        Assert.NotEqual(PdfValidationTimeSource.Timestamp, later.ValidationTimeSource);
        Assert.True(later.ValidationTime > claimed.AddYears(1));
        Expect(Verdict.Unchecked, file);
    }

    [Fact]
    public void VisibleSignatureWithAnAlgorithmThatCannotBeVerifiedIsNotChecked()
    {
        byte[] file = Countersign(Signed(), Pki.EcSigner, [Pki.EcSigner, Pki.Intermediate], static cms =>
        {
            // ecdsa-with-SHA256 becomes an algorithm identifier nobody has assigned.
            byte[] oid = Der.Oid("1.2.840.10045.4.3.2");
            int at = cms.AsSpan().LastIndexOf(oid);
            cms[at + oid.Length - 1] = 9;
            return cms;
        });
        Assert.Equal(PdfCheckStatus.NotChecked, SignedPdf.VerifyOne(file, index: 1).SignatureCheck);
        Expect(Verdict.Unchecked, file);
    }

    [Fact]
    public void InvisibleSignatureByAStrangerShowsNothing()
    {
        byte[] file = Signed(0, (10, "<< /Type /Annot /Subtype /Widget /FT /Sig /T (Sig2) /Rect [0 0 0 0] /P 3 0 R /F 132 >>"));
        byte[] updated = SignedPdf.Sign(
            SignedPdf.Append(file, new Dictionary<int, string>
            {
                [10] = "<< /Type /Annot /Subtype /Widget /FT /Sig /T (Sig2) /Rect [0 0 0 0] /P 3 0 R /F 132 /V 11 0 R >>",
                [11] = $"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /ByteRange [0 0000000000 0000000000 0000000000] /Contents <{new string('0', SignedPdf.ContentsBytes * 2)}> >>",
            }, 12),
            digest => CmsKit.Build(digest(HashAlgorithmName.SHA256), Pki.Stranger, [Pki.Stranger, Pki.OtherRoot], new CmsSpec()));
        Expect(Verdict.Accepted, updated);
    }

    [Fact]
    public void VisibleDocumentTimestampIsNotChecked()
    {
        var visible = new Dictionary<int, string> { [13] = "<< /Type /Annot /Subtype /Widget /FT /Sig /T (TS) /Rect [0 0 300 300] /P 3 0 R /F 132 /V 12 0 R /AP << /N 40 0 R >> >>", [40] = Appearance("1 g 0 0 300 300 re f", "0 0 300 300") };
        var page = new Dictionary<int, string>(visible) { [3] = Page(SignedAnnots + " 13 0 R") };
        Expect(Verdict.Unchecked, SignedPdf.AppendDocumentTimestamp(Signed(), DateTimeOffset.UtcNow, page));
    }

    [Fact]
    public void AppearanceReplacedAfterTheLaterSignatureIsNotChecked()
    {
        byte[] two = Countersign(Signed(), Pki.EcSigner, [Pki.EcSigner, Pki.Intermediate]);
        Expect(Verdict.Unchecked, Update(two, (10, "<< /Type /Annot /Subtype /Widget /FT /Sig /T (Sig2) /Rect [110 10 200 50] /P 3 0 R /F 132 /V 11 0 R /AP << /N 41 0 R >> >>"),
            (41, Appearance("0 g 0 0 90 40 re f"))));
    }

    // A further signature in a new field that covers the whole page (objects: field 14, dictionary 15, appearance 16).
    private static byte[] DrawOverThePage(byte[] file, X509Certificate2 signer, IReadOnlyList<X509Certificate2> chain, string annots = SignedAnnots, string fields = Fields, string? appearance = null) =>
        SignedPdf.Sign(
            SignedPdf.Append(file, new Dictionary<int, string>
            {
                [3] = Page(annots + " 14 0 R"),
                [5] = Form(fields + " 14 0 R"),
                [14] = "<< /Type /Annot /Subtype /Widget /FT /Sig /T (Over) /Rect [0 0 300 300] /P 3 0 R /F 132 /V 15 0 R /AP << /N 16 0 R >> >>",
                [15] = $"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /ByteRange [0 0000000000 0000000000 0000000000] /Contents <{new string('0', SignedPdf.ContentsBytes * 2)}> >>",
                [16] = appearance ?? Appearance("1 g 0 0 300 300 re f 0 g BT /Helv 20 Tf 20 150 Td (Pay 10000) Tj ET", "0 0 300 300"),
            }, 17),
            digest => CmsKit.Build(digest(HashAlgorithmName.SHA256), signer, chain, new CmsSpec { Scheme = signer.GetRSAPublicKey() is null ? SigScheme.Ecdsa : SigScheme.RsaPkcs1 }));

    [Fact]
    public void ATrustedLaterSignerMayDrawOverThePageAndIsListed()
    {
        byte[] file = DrawOverThePage(Signed(), Pki.EcSigner, [Pki.EcSigner, Pki.Intermediate]);
        Expect(Verdict.Accepted, file);
        Assert.Contains(SignedPdf.VerifyOne(file).Changes, static c => c.ObjectNumber == 15 && c.Category == PdfChangeCategory.NewSignature && c.Allowed);
    }

    [Fact]
    public void AnUntrustedLaterSignerMayNotDrawOverThePage() =>
        Expect(Verdict.Unchecked, DrawOverThePage(Signed(), Pki.Stranger, [Pki.Stranger, Pki.OtherRoot]));

    [Fact]
    public void TheLaterSignatureThatDoesNotCountIsNamed()
    {
        byte[] two = Countersign(Signed(), Pki.EcSigner, [Pki.EcSigner, Pki.Intermediate]);
        byte[] three = DrawOverThePage(two, Pki.Stranger, [Pki.Stranger, Pki.OtherRoot]);
        PdfSignatureVerification v = SignedPdf.VerifyOne(three);
        Assert.False(v.IsValid);
        Assert.True(v.HasOnlyUncheckedVisibleContent, Dump(v));
        PdfSignatureChange named = Assert.Single(v.Changes, static c => c.Category == PdfChangeCategory.NewSignature && c.IsUncheckedVisibleContent);
        Assert.Equal(15, named.ObjectNumber);
        Assert.Contains(v.Changes, static c => c.ObjectNumber == 11 && c.Category == PdfChangeCategory.NewSignature && c.Allowed);
    }

    [Fact]
    public void ADirectLaterSignatureIsNamedByItsField()
    {
        byte[] file = Update(Signed(), (3, Page(SignedAnnots + " 40 0 R")), (5, Form(Fields + " 40 0 R")),
            (40, "<< /Type /Annot /Subtype /Widget /FT /Sig /T (New) /Rect [0 0 300 300] /F 4 /V << /Type /Sig /ByteRange [0 0 0 0] /Contents <00> >> >>"));
        // The direct dictionary signs nothing, so it sorts before the real signature.
        PdfSignatureVerification v = SignedPdf.VerifyOne(file, index: 1);
        Assert.Equal(PdfCheckStatus.Valid, v.SignatureCheck);
        Assert.False(v.IsValid);
        Assert.Contains(v.Changes, static c => c.ObjectNumber == 40 && c.Category == PdfChangeCategory.NewSignature && c.IsUncheckedVisibleContent);
    }

    private const string Unreferred = "new object that nothing refers to";

    // ---- Descriptions that applications match on ------------------------------------------------------------------------

    [Theory]
    [InlineData("new object: signature widget")]
    [InlineData(Unreferred)]
    [InlineData("signature fields were added to the page's annotation list")]
    [InlineData("signature fields were added to the form's field list")]
    public void DescriptionsStayAsTheyWere(string description)
    {
        byte[] file = SignedPdf.AppendDocumentTimestamp(Signed(), DateTimeOffset.UtcNow,
            description == Unreferred
                ? new Dictionary<int, string> { [3] = Page(SignedAnnots + " 13 0 R"), [50] = "<< >>" }
                : new Dictionary<int, string> { [3] = Page(SignedAnnots + " 13 0 R") });
        PdfSignatureVerification v = SignedPdf.VerifyOne(file);
        Assert.True(v.IsValid == (description != Unreferred), Dump(v));
        Assert.Contains(v.Changes, c => c.Description.Contains(description, StringComparison.Ordinal));
    }
}

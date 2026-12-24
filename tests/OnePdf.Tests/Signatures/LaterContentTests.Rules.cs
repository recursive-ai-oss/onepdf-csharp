using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using OnePdf.Internal;

namespace OnePdf.Tests.Signatures;

// The conditions on appearances, fields and annotations, one by one.
public partial class LaterContentTests
{
    private static bool Reads(string content, AppearanceAllows allows) => AppearanceReader.Reads(Encoding.Latin1.GetBytes(content), allows, [], []);

    // ---- What "paints nothing" reads ------------------------------------------------------------------------------------

    [Theory]
    [InlineData("", true)]
    [InlineData("\0\t\n\f\r ", true)]
    [InlineData("\v", false)]
    [InlineData("% printable\tcomment\nq Q", true)]
    [InlineData("% to the end", true)]
    [InlineData("% \u0001\n", false)]
    [InlineData("% \u00e9\n", false)]
    [InlineData("+1 -2.5 .5 4. re n", true)]
    [InlineData("1e2 w", false)]
    [InlineData("1-2 w", false)]
    [InlineData("1.2.3 w", false)]
    [InlineData("00000000000000000000000000000001 w", true)]
    [InlineData("000000000000000000000000000000001 w", false)]
    [InlineData("/Tx BMC EMC", true)]
    [InlineData("/a.b_c-d+1 BMC EMC", true)]
    [InlineData("/a#41 BMC EMC", false)]
    [InlineData("BT /F1 12 Tf 0 0 Td ET", true)]
    [InlineData("q 1 0 0 1 0 0 cm 0 0 m 1 1 l 1 1 2 2 3 3 c h W n 0 g 1 0 0 RG Q", true)]
    [InlineData("(a) BMC", false)]
    [InlineData("<41> BMC", false)]
    [InlineData("[1] 0 d", false)]
    [InlineData("/T <<>> BDC EMC", false)]
    [InlineData("{ }", false)]
    [InlineData("0 0m", false)]
    [InlineData("q(", false)]
    [InlineData("q/Tx BMC Q", true)]
    [InlineData("f", false)]
    [InlineData("F", false)]
    [InlineData("f*", false)]
    [InlineData("B", false)]
    [InlineData("B*", false)]
    [InlineData("b", false)]
    [InlineData("b*", false)]
    [InlineData("S", false)]
    [InlineData("s", false)]
    [InlineData("(a) Tj", false)]
    [InlineData("[(a)] TJ", false)]
    [InlineData("(a) '", false)]
    [InlineData("0 0 (a) \"", false)]
    [InlineData("/S sh", false)]
    [InlineData("BI /W 1 ID x EI", false)]
    [InlineData("xyz", false)]
    [InlineData("/Fm Do", true)]
    [InlineData("Do", false)]
    [InlineData("/A /B Do", false)]
    [InlineData("1 Do", false)]
    public void PaintsNothingReadsStrictly(string content, bool passes) => Assert.Equal(passes, Reads(content, AppearanceReader.Nothing));

    // ---- The list for a fill --------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("BT /F1 12 Tf 2 2 Td (a) Tj <41 42> Tj [(a) -20 (b)] TJ (a) ' 1 2 (a) \" ET", true)]
    [InlineData("0 0 5 5 re f 0 0 m 1 1 l S s F f* B B* b b*", true)]
    [InlineData("(\\n\\r\\t\\b\\f\\(\\)\\\\\\1\\12\\123) Tj", true)]
    [InlineData("(a(b)) Tj", false)]
    [InlineData("(\\q) Tj", false)]
    [InlineData("(a Tj", false)]
    [InlineData("<4G> Tj", false)]
    [InlineData("<41 Tj", false)]
    [InlineData("[/N] TJ", false)]
    [InlineData("/Fm Do", false)]
    [InlineData("/G gs", false)]
    [InlineData("/S sh", false)]
    [InlineData("BI /W 1 ID x EI", false)]
    [InlineData("/P scn", false)]
    [InlineData("/CS cs", false)]
    [InlineData("q q q q q q q q Q Q Q Q Q Q Q Q", true)]
    [InlineData("q q q q q q q q q Q Q Q Q Q Q Q Q Q", false)]
    [InlineData("q", false)]
    [InlineData("Q q", false)]
    [InlineData("BT q Q ET", false)]
    [InlineData("32767 -32767 m", true)]
    [InlineData("32768 0 m", false)]
    [InlineData("1 0 0 1 0 0 cm", true)]
    [InlineData("1 0 0 1 0 0 cm 1 0 0 1 0 0 cm", false)]
    public void TheClosedListOfAFill(string content, bool passes) => Assert.Equal(passes, Reads(content, AppearanceReader.FillLook));

    [Theory]
    [InlineData("(a) Tj /G gs /S sh", true)]
    [InlineData("1 Tf", false)]
    [InlineData("[1 TJ", false)]
    [InlineData("1] TJ", false)]
    [InlineData("<< /A 1 BDC", false)]
    public void ATrustedSignersOperandsFitAndBracketsBalance(string content, bool passes) => Assert.Equal(passes, Reads(content, AppearanceReader.Trusted));

    // ---- The streams that are judged -------------------------------------------------------------------------------------

    private const string Unseen = "<< /Type /Annot /Subtype /Widget /FT /Sig /T (New) /Rect [0 0 0 0] /P 3 0 R /F 132 /AP << /N 41 0 R >> >>";

    private static byte[] AddUnseen(string widget, params (int Number, string Body)[] streams) =>
        Update(Signed(), [(3, Page(SignedAnnots + " 40 0 R")), (5, Form(Fields + " 40 0 R")), (40, widget), .. streams]);

    private static string FormStream(string data, string extra = "") => Stream(data, " /Type /XObject /Subtype /Form /BBox [0 0 1 1]" + extra);

    [Theory]
    [InlineData("", true)]
    [InlineData(" /F (x)", false)]
    [InlineData(" /FFilter /FlateDecode", false)]
    [InlineData(" /FDecodeParms << >>", false)]
    [InlineData(" /DP << >>", false)]
    [InlineData(" /DecodeParms << >>", false)]
    [InlineData(" /Filter /ASCIIHexDecode", false)]
    [InlineData(" /Filter /Fl", false)]
    [InlineData(" /Filter [/FlateDecode /FlateDecode]", false)]
    public void TheKeysOfAJudgedStream(string extra, bool accepted)
    {
        Verdict expected = accepted ? Verdict.Accepted : Verdict.Unchecked;
        Expect(expected, AddUnseen(Unseen, (41, FormStream("", extra))));
        Expect(expected, AddUnseen(Unseen, (41, FormStream("/Fm Do", " /Resources << /XObject << /Fm 43 0 R >> >>")), (43, FormStream("", extra))));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("0 0 1 1 re f", false)]
    public void AFormThatIsDrawnPassesTheSameTest(string inner, bool accepted) => Expect(accepted ? Verdict.Accepted : Verdict.Unchecked,
        AddUnseen(Unseen, (41, FormStream("/Fm Do", " /Resources << /XObject << /Fm 43 0 R >> >>")), (43, FormStream(inner))));

    [Theory]
    [InlineData("/AP << /N 41 0 R /D 41 0 R >>", true)]
    [InlineData("/AP << /D 41 0 R >>", false)]
    [InlineData("/AP << /N << /Yes 41 0 R >> >>", false)]
    [InlineData("/AP << /N 41 0 R /D 5 >>", false)]
    [InlineData("/AP << >>", false)]
    public void TheAppearancesOfAnAddedSignatureField(string ap, bool accepted) => Expect(accepted ? Verdict.Accepted : Verdict.Unchecked,
        AddUnseen(Unseen.Replace("/AP << /N 41 0 R >>", ap, StringComparison.Ordinal), (41, FormStream(""))));

    // ---- What else an added widget or annotation may not have -----------------------------------------------------------

    [Theory]
    [InlineData("/Rect [0 0 0 0]", true)]
    [InlineData("/Rect [0 0 0 0] /AP << /N 41 0 R >>", false)]
    [InlineData("/Rect [0 0 0 0] /RV (x)", false)]
    [InlineData("/Rect [0 0 0 0] /Opt [(x)]", false)]
    [InlineData("/Rect [0 0 0 0] /AS /Yes", false)]
    [InlineData("/Rect [0 0 0 0] /A << /S /URI /URI (u) >>", true)]
    [InlineData("/Rect [0 0 0 0] /A << /S /GoTo /D [3 0 R /Fit] >>", true)]
    [InlineData("/Rect [0 0 0 0] /A << /S /URI /URI (u) /Next << /S /URI /URI (v) >> >>", false)]
    [InlineData("/Rect [0 0 0 0] /A << /S /Launch /F (x) >>", false)]
    [InlineData("/Rect [0 0 0 0] /AA << >>", false)]
    [InlineData("/Rect [0 0 0 0] /PA << /S /URI /URI (u) >>", false)]
    [InlineData("", false)] // a missing /Rect is not a box without area
    public void WhatAnAddedFieldMayHold(string entries, bool accepted) => Expect(accepted ? Verdict.Accepted : Verdict.Unchecked,
        Update(Signed(), (3, Page(SignedAnnots + " 40 0 R")), (5, Form(Fields + " 40 0 R")),
            (40, $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (New) /P 3 0 R {entries} >>"), (41, FormStream(""))));

    [Theory]
    [InlineData("/Subtype /Link /Rect [0 0 9 9] /Border [0 0 0]", true)]
    [InlineData("/Subtype /Link /Rect [0 0 9 9] /Border [0 0 0] /AP << /N 41 0 R >>", false)]
    [InlineData("/Subtype /Link /Rect [0 0 9 9]", false)]
    [InlineData("/Subtype /Link /Rect [0 0 9 9] /Border [0 0 0] /IRT 4 0 R", false)]
    [InlineData("/Subtype /Popup /Rect [0 0 9 9] /AP << /N 41 0 R >>", false)]
    public void WhatAnAddedAnnotationMayHold(string entries, bool accepted) =>
        Expect(accepted ? Verdict.Accepted : Verdict.Unchecked, Update(Signed(3), (3, Page(SignedAnnots + " 40 0 R")), (40, $"<< /Type /Annot {entries} >>"), (41, FormStream(""))));

    [Fact]
    public void TheCreationDateOfAnAnnotationMayChange() => Expect(Verdict.Accepted,
        Update(WithStamp(), (14, Note.Replace("(note)", "(note) /CreationDate (D:20260301000000Z)", StringComparison.Ordinal))));

    // ---- When a field was empty -----------------------------------------------------------------------------------------

    private const string Look = "/AP << /N 41 0 R >>";

    [Theory]
    [InlineData("/V ()", "", true)]
    [InlineData("/V <FEFF>", "", true)]
    [InlineData("/MK << /BG [0.5 0.5 0.5] >>", "", true)] // no stored appearance
    [InlineData(Look, "/Tx BMC EMC", true)]
    [InlineData(Look, "1 g 0 0 90 20 re f", false)] // draws a background
    [InlineData("/I [0]", "", false)]
    public void AFieldThatWasEmptyWhenSigned(string before, string content, bool empty)
    {
        byte[] file = Signed(0, (9, Text("Other", before)), (41, Appearance(content)));
        string kept = before.StartsWith("/V", StringComparison.Ordinal) ? string.Empty : before;
        Expect(empty ? Verdict.Accepted : Verdict.Unchecked, Update(file, (9, Text("Other", kept + " /V (Alice)"))));
    }

    [Theory]
    [InlineData("/V (Alice) /I [0]", true)] // together with the value of an empty field
    [InlineData("/I [0]", false)]
    [InlineData("/V (Alice) /TI 1", false)]
    public void SelectionAndFirstEntryShown(string entries, bool accepted)
    {
        const string list = "<< /Type /Annot /Subtype /Widget /FT /Ch /T (Other) /Rect [10 130 100 150] /P 3 0 R /F 4 /DA (/Helv 10 Tf 0 g) /Opt [(Alice) (Bob)]";
        byte[] file = Signed(0, (9, list + " >>"));
        byte[] updated = Update(file, (9, $"{list} {entries} >>"));
        if (accepted)
        {
            Expect(Verdict.Accepted, updated);
        }
        else
        {
            Assert.False(SignedPdf.VerifyOne(updated, Pki.Trusting()).IsValid);
        }
    }

    private const string Box = "<< /Type /Annot /Subtype /Widget /FT /Btn /T (C) /Rect [10 160 30 180] /P 3 0 R /F 4 /AP << /N << /Off 31 0 R /Yes 32 0 R >> >>";

    private static byte[] WithBox(string off) => Signed(0, (3, Page(SignedAnnots + " 30 0 R")), (5, Form(Fields + " 30 0 R")),
        (30, Box + " /V /Off /AS /Off >>"), (31, Appearance(off)), (32, Appearance("0 g 0 0 5 5 re f")));

    // ---- The new appearance of a fill -------------------------------------------------------------------------------------

    private static string Filled(string box, string more = "", string content = "", string resources = "") =>
        Stream(content, $" /Type /XObject /Subtype /Form /BBox {box} {more} /Resources << {resources} >>");

    private static byte[] Fill(byte[] file, string appearance, params (int Number, string Body)[] more) =>
        Update(file, [(9, Text("Other", "/V (Alice) " + Look)), (41, appearance), .. more]);

    [Theory]
    [InlineData("[0 0 90 20]", "", true)]
    [InlineData("[0 0 1 1]", "", true)]
    [InlineData("[0 0 0.5 20]", "", false)]
    [InlineData("[0 0 90]", "", false)]
    [InlineData("[0 0 40000 20]", "", false)]
    [InlineData("[0 0 90 20]", "/Matrix [1 0 0 1 5 5]", true)]
    [InlineData("[0 0 90 20]", "/Matrix [1 0 1 0 0 0]", false)]
    [InlineData("[0 0 90 20]", "/Matrix [1 0 0 1]", false)]
    [InlineData("[0 0 90 20]", "/Matrix [1 0 0 1 40000 0]", false)]
    public void TheBoxAndMatrixOfAFill(string box, string matrix, bool accepted) =>
        Expect(accepted ? Verdict.Accepted : Verdict.Unchecked, Fill(Signed(), Filled(box, matrix)));

    [Theory]
    [InlineData("/Font << /G 42 0 R >>", "G", "/Type1", true)] // in the appearance's own resources
    [InlineData("", "Helv", "/Type1", true)] // else in the form's /DR
    [InlineData("", "Nope", "/Type1", false)]
    [InlineData("/Font << /G 42 0 R >>", "G", "/Type3", false)]
    public void TheFontOfAFill(string resources, string name, string type, bool accepted) => Expect(accepted ? Verdict.Accepted : Verdict.Unchecked,
        Fill(Signed(), Filled("[0 0 90 20]", content: $"BT /{name} 10 Tf (a) Tj ET", resources: resources),
            [.. OnlyIfNamed(resources, (42, $"<< /Type /Font /Subtype {type} /BaseFont /Helvetica >>"))]));

    [Theory]
    [InlineData("", true)]
    [InlineData("0 0 5 5 re f", false)]
    public void AFieldWithoutAreaIsFilledWithNothingPainted(string content, bool accepted)
    {
        string widget = Text("Other", "").Replace("10 130 100 150", "0 0 0 0", StringComparison.Ordinal);
        byte[] file = Signed(0, (9, widget));
        Expect(accepted ? Verdict.Accepted : Verdict.Unchecked, Update(file, (9, widget.Replace(">>", "/V (Alice) " + Look + " >>", StringComparison.Ordinal)), (41, Appearance(content))));
    }

    // ---- Fields that may not change, and which answer comes first ----------------------------------------------------------

    [Fact]
    public void APushButtonsAppearanceMayNotChange()
    {
        const string button = "<< /Type /Annot /Subtype /Widget /FT /Btn /Ff 65536 /T (P) /Rect [10 160 30 180] /P 3 0 R /F 4";
        byte[] file = Signed(0, (3, Page(SignedAnnots + " 30 0 R")), (5, Form(Fields + " 30 0 R")), (30, button + " /AP << /N 31 0 R >> >>"), (31, Appearance("")));
        Expect(Verdict.Refused, Update(file, (30, button + " /AP << /N 32 0 R >> >>"), (32, Appearance("0 g 0 0 5 5 re f"))));
        Expect(Verdict.Refused, Update(file, (30, button + " >>")));
    }

    [Theory]
    [InlineData(0, Verdict.Refused)]
    [InlineData(3, Verdict.Accepted)]
    public void TheBorderOfAFieldBeingFilled(int level, object expected) =>
        Expect((Verdict)expected, Update(Signed(level), (9, Text("Other", "/V (Alice) /BS << /W 3 >> " + Look)), (41, Appearance(""))));

    [Fact]
    public void NotAllowedComesBeforeNotCheckedAndBeforeUnknown()
    {
        byte[] file = Signed(0, (9, Text("Other", "/Ff 1")));
        (int, string) refused = (9, Text("Other", "/Ff 1 /V (Alice)"));
        (int, string) unchecked_ = (8, Text("Name", "/V (Alice)"));
        const string twice = "<< /A 1 /A 2 >>"; // makes the result unknown
        foreach (bool option in new[] { false, true })
        {
            PdfSignatureVerifyOptions options = Pki.Trusting();
            var with = new PdfSignatureVerifyOptions { TrustAnchors = options.TrustAnchors, AllowUncheckedVisibleContent = option };
            Assert.Equal(PdfSignatureCoverage.EarlierRevisionDisallowedChanges, SignedPdf.VerifyOne(Update(file, refused, unchecked_, (50, twice)), with).Coverage);
            PdfSignatureVerification both = SignedPdf.VerifyOne(Update(file, unchecked_, (50, twice)), with);
            Assert.False(both.IsValid);
            Assert.False(both.HasOnlyUncheckedVisibleContent);
            Assert.Equal(option ? PdfSignatureCoverage.Unknown : PdfSignatureCoverage.EarlierRevisionDisallowedChanges, both.Coverage);
        }
    }

    // ---- A trusted later signature's appearance ---------------------------------------------------------------------------

    private const string Covering = "1 g 0 0 300 300 re f";
    private const string WholePage = " /Type /XObject /BBox [0 0 300 300]";

    private static byte[] Trusted(string appearance) =>
        DrawOverThePage(Signed(), Pki.EcSigner, [Pki.EcSigner, Pki.Intermediate], appearance: appearance);

    [Theory]
    [InlineData(" /Subtype /Form", Covering, true)]
    [InlineData(" /Subtype /Image", Covering, false)]
    [InlineData(" /Subtype /Form /F (x)", Covering, false)]
    [InlineData(" /Subtype /Form /FFilter /FlateDecode", Covering, false)]
    [InlineData(" /Subtype /Form /FDecodeParms << >>", Covering, false)]
    [InlineData(" /Subtype /Form /DP << >>", Covering, false)]
    [InlineData(" /Subtype /Form", "0 Tf", false)] // an operand short
    [InlineData(" /Subtype /Form", "[(a) TJ", false)]
    [InlineData(" /Subtype /Form", "BT /Nope 9 Tf (a) Tj ET", false)] // a name that is not in its own resources
    public void ATrustedSignersAppearance(string keys, string content, bool accepted) =>
        Expect(accepted ? Verdict.Accepted : Verdict.Unchecked, Trusted(Stream(content, WholePage + keys)));

    // The limit of one mebibyte is for the other appearances.
    [Fact]
    public void ATrustedSignersAppearanceMayBeLongerThanOneMebibyte() =>
        Expect(Verdict.Accepted, Trusted(Stream(new string(' ', (1 << 20) + 1), WholePage + " /Subtype /Form")));

    // ---- Names that a default appearance reaches --------------------------------------------------------------------------

    [Fact]
    public void AnAppearanceThatIsRewrittenUnderItsOwnNumberCountsAsAChange() =>
        Expect(Verdict.Refused, Update(WithStamp(), (15, Appearance("0 g 0 0 6 6 re f"))));

    // ---- A description that another library matches word for word -----------------------------------------------------

    private const string FieldsAndValidationData = "catalog changed: form definition (signature fields were added to the form's field list), validation data";

    private static string WithForm(string fields, string catalog, string form) =>
        $"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [{fields}] {form} >>{catalog} >>";

    // Adds a signature field to the form inside the catalog, and /DSS, on top of whatever else the catalog and the form get.
    private static PdfSignatureVerification AddAField(string catalog, string form, string newCatalog, string newForm, params (int Number, string Body)[] more)
    {
        byte[] file = Signed(0, (1, WithForm("4 0 R", catalog, form)), (70, "<< /Dests << >> >>"));
        byte[] updated = Update(file, [(1, WithForm("4 0 R 40 0 R", newCatalog + " /DSS 60 0 R", newForm)), (3, Page(SignedAnnots + " 40 0 R")),
            (40, "<< /Type /Annot /Subtype /Widget /FT /Sig /T (New) /Rect [0 0 0 0] /P 3 0 R /F 132 >>"), (60, "<< /Type /DSS >>"), .. more]);
        return SignedPdf.VerifyOne(updated, Pki.Trusting());
    }

    [Theory]
    [InlineData("", "/OpenAction << /S /JavaScript /JS (1) >>", "/SigFlags 3", "/SigFlags 3")]
    [InlineData("/OpenAction [3 0 R /Fit]", "/OpenAction << /S /JavaScript /JS (1) >>", "/SigFlags 3", "/SigFlags 3")]
    [InlineData("", "/Names << /Dests << >> >>", "/SigFlags 3", "/SigFlags 3")]
    [InlineData("/Names << /Dests << >> >>", "/Names << /JavaScript << >> >>", "/SigFlags 3", "/SigFlags 3")]
    [InlineData("", "", "/SigFlags 3", "/SigFlags 3 /NeedAppearances true")]
    [InlineData("", "", "/SigFlags 3 /NeedAppearances false", "/SigFlags 3 /NeedAppearances true")]
    [InlineData("", "", "/SigFlags 3", "/SigFlags 3 /DA (/Helv 0 Tf 0 g)")]
    [InlineData("", "", "/SigFlags 3 /DA (/Helv 0 Tf 0 g)", "/SigFlags 3 /DA (/Helv 9 Tf 0 g)")]
    [InlineData("", "", "/SigFlags 3", "/SigFlags 3 /DR << /Font << >> >>")]
    [InlineData("", "", "/SigFlags 3 /DR << /Font << >> >>", "/SigFlags 3 /DR << /Font << /Helv 41 0 R >> >>")]
    [InlineData("", "", "/SigFlags 1", "/SigFlags 3")]
    [InlineData("", "", "", "/SigFlags 3")]
    public void TheDescriptionNamesNothingLessThanWhatChanged(string catalog, string newCatalog, string form, string newForm) =>
        Assert.DoesNotContain(AddAField(catalog, form, newCatalog, newForm).Changes,
            static c => c.ObjectNumber == 1 && c.Description == FieldsAndValidationData);

    // The catalog is written as before; what it refers to is an entry of its own.
    [Fact]
    public void AReferredObjectThatIsRewrittenIsListedByItself()
    {
        PdfSignatureVerification v = AddAField("/Names 70 0 R", "/SigFlags 3", "/Names 70 0 R", "/SigFlags 3", (70, "<< /JavaScript << >> >>"));
        Assert.Contains(v.Changes, static c => c.ObjectNumber == 1 && c.Description == FieldsAndValidationData);
        Assert.Contains(v.Changes, static c => c.ObjectNumber == 70 && !c.Allowed);
    }

    // ---- Every widget of a field ----------------------------------------------------------------------------------------

    private static string Kid(string entries) => $"<< /Type /Annot /Subtype /Widget /Parent 30 0 R /Rect [10 160 30 180] /P 3 0 R /F 4 {entries} >>";

    private static (int, string)[] TwoWidgets(string field, string first, string second, params (int Number, string Body)[] more) =>
        [(3, Page(SignedAnnots + " 31 0 R 32 0 R")), (5, Form(Fields + " 30 0 R")), (30, $"<< /T (Two) /Kids [31 0 R 32 0 R] {field} >>"),
            (31, Kid(first)), (32, Kid(second)), .. more];

    // The field was empty only if no widget of it showed anything.
    [Theory]
    [InlineData("", true)]
    [InlineData("1 g 0 0 90 20 re f", false)]
    public void AnEmptyFieldShowsNothingOnAnyWidget(string second, bool accepted)
    {
        const string field = "/FT /Tx /DA (/Helv 10 Tf 0 g)";
        byte[] file = Signed(0, TwoWidgets(field, "/AP << /N 41 0 R >>", "/AP << /N 42 0 R >>", (41, Appearance("")), (42, Appearance(second))));
        Expect(accepted ? Verdict.Accepted : Verdict.Unchecked, Update(file, (30, $"<< /T (Two) /Kids [31 0 R 32 0 R] {field} /V (Alice) >>")));
    }

    // ---- A default resource that signed content reaches for -------------------------------------------------------------

    // With signature fields only, a name that a /DA uses may be added to /DR; a name that a signed appearance uses without
    // having it in its own resources never.
    [Theory]
    [InlineData("/Font << /Helv 42 0 R >>", true)]
    [InlineData("", false)]
    public void ADefaultFontAddedForSignedContent(string own, bool accepted)
    {
        const string form = "/Fields [4 0 R] /SigFlags 3 /DA (/Helv 0 Tf 0 g)";
        var objects = new Dictionary<int, string>
        {
            [4] = "<< /Type /Annot /Subtype /Widget /FT /Sig /T (Sig1) /Rect [10 10 100 50] /P 3 0 R /F 132 /V 6 0 R /AP << /N 41 0 R >> >>",
            [5] = $"<< {form} >>",
            [41] = Stream("BT /Helv 10 Tf (Signed) Tj ET", $" /Type /XObject /Subtype /Form /BBox [0 0 90 40] /Resources << {own} >>"),
            [42] = Helvetica,
        };
        byte[] file = SignedPdf.SignWith(SignedPdf.BaseFile(new SignedPdf.Options { TextFields = false, ExtraObjects = objects }, out _), Pki.RsaSigner, new CmsSpec { Cades = false });
        Expect(accepted ? Verdict.Accepted : Verdict.Unchecked, Update(file, (5, $"<< {form} /DR << /Font << /Helv {Helvetica} >> >> >>")));
    }

    // ---- A later signer that the caller's policy does not accept -------------------------------------------------------

    [Fact]
    public void ALaterSignerWithoutASigningKeyUsageMayNotDrawOverThePage()
    {
        byte[] file = DrawOverThePage(Signed(), Pki.ServerAuthSigner, [Pki.ServerAuthSigner, Pki.Intermediate]);
        Expect(Verdict.Unchecked, file);

        // The key usage is all that stands against it.
        Assert.True(SignedPdf.VerifyOne(file, new PdfSignatureVerifyOptions { TrustAnchors = [Pki.RootAnchor], RequireSigningKeyUsage = false }).IsValid);
    }

    [Fact]
    public void ARevokedLaterSignerMayNotDrawOverThePage()
    {
        byte[] file = DrawOverThePage(Signed(), Pki.EcSigner, [Pki.EcSigner, Pki.Intermediate]);
        Expect(Verdict.Accepted, file);
        Expect(Verdict.Unchecked, file, new PdfSignatureVerifyOptions
        {
            TrustAnchors = [Pki.RootAnchor],
            RevocationCheck = static (certificate, _) => certificate.Subject.Contains("Edna", StringComparison.Ordinal) ? PdfRevocationStatus.Revoked : PdfRevocationStatus.Good,
        });
    }

    // ---- A signature field whose widget is a kid of its own --------------------------------------------------------------

    private const string SplitField = "<< /FT /Sig /T (Split) /Kids [31 0 R] >>";

    private static byte[] WithSplitField(string rect) => Signed(0, (3, Page(SignedAnnots + " 31 0 R")), (5, Form(Fields + " 30 0 R")),
        (30, SplitField), (31, $"<< /Type /Annot /Subtype /Widget /Parent 30 0 R /Rect {rect} /P 3 0 R /F 132 /AP << /N 41 0 R >> >>"), (41, Appearance("")));

    private static byte[] SignSplitField(byte[] file, X509Certificate2 signer, IReadOnlyList<X509Certificate2> chain) => SignedPdf.Sign(
        SignedPdf.Append(file, new Dictionary<int, string>
        {
            [30] = SplitField.Replace("/Kids", "/V 15 0 R /Kids", StringComparison.Ordinal),
            [15] = $"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /ByteRange [0 0000000000 0000000000 0000000000] /Contents <{new string('0', SignedPdf.ContentsBytes * 2)}> >>",
        }, 100),
        digest => CmsKit.Build(digest(HashAlgorithmName.SHA256), signer, chain, new CmsSpec { Scheme = signer.GetRSAPublicKey() is null ? SigScheme.Ecdsa : SigScheme.RsaPkcs1 }));

    [Theory]
    [InlineData("[100 100 300 150]")]
    [InlineData("[0 0 0 0]")]
    public void ASplitFieldSignedByATrustedSigner(string rect) =>
        Expect(Verdict.Accepted, SignSplitField(WithSplitField(rect), Pki.EcSigner, [Pki.EcSigner, Pki.Intermediate]));

    [Theory]
    [InlineData("[100 100 300 150]")]
    [InlineData("[0 0 0 0]")] // the rule would allow this one: the answer is stricter
    public void ASplitFieldSignedByAStranger(string rect) =>
        Expect(Verdict.Unchecked, SignSplitField(WithSplitField(rect), Pki.Stranger, [Pki.Stranger, Pki.OtherRoot]));

    // A dictionary that only calls itself a signature.
    [Theory]
    [InlineData("Sig")]
    [InlineData("DocTimeStamp")]
    public void ASplitFieldGivenAMadeUpSignature(string type)
    {
        byte[] updated = Update(WithSplitField("[100 100 300 150]"), (30, SplitField.Replace("/Kids", "/V 50 0 R /Kids", StringComparison.Ordinal)), (50, $"<< /Type /{type} >>"));
        foreach (bool option in new[] { false, true })
        {
            var options = new PdfSignatureVerifyOptions { TrustAnchors = [Pki.RootAnchor], AllowUncheckedVisibleContent = option };
            PdfSignatureVerification v = SignedPdf.VerifyOne(updated, options);
            Assert.Equal(option, v.Changes.All(static c => c.Allowed));
        }

        Expect(Verdict.Unchecked, updated);
    }

    // ---- Check boxes and radio buttons: no change to /V or /AS is checked --------------------------------------------------

    [Fact]
    public void ATickThatDropsTheStateName() => Expect(Verdict.Unchecked, Update(WithBox(""), (30, Box + " /V /Yes >>")));

    [Theory]
    [InlineData("/V /Yes /AS /Yes")] // a tick
    [InlineData("/V /Yes /AS /Nope")] // a state without a look
    [InlineData("/V /Off")] // the state is dropped
    [InlineData("/AS /Off")] // the value is dropped
    [InlineData("/V /Off /AS /Yes")]
    [InlineData("/V /Yes /AS /Off")]
    [InlineData("")]
    public void AChangedCheckBox(string entries) => Expect(Verdict.Unchecked, Update(WithBox(""), (30, $"{Box} {entries} >>")));

    [Theory]
    [InlineData("/V /Off")]
    [InlineData("/AS /Off")]
    [InlineData("/V /Yes /AS /Yes")]
    public void AValueOrStateAddedToACheckBox(string entries)
    {
        byte[] file = Signed(0, (3, Page(SignedAnnots + " 30 0 R")), (5, Form(Fields + " 30 0 R")),
            (30, Box + " >>"), (31, Appearance("")), (32, Appearance("0 g 0 0 5 5 re f")));
        Expect(Verdict.Unchecked, Update(file, (30, $"{Box} {entries} >>")));
    }

    [Fact]
    public void ACheckBoxWrittenAgainAsSigned() => Expect(Verdict.Accepted, Update(WithBox(""), (30, Box + " /V /Off /AS /Off >>")));

    private const string BoxLook = "/AP << /N << /Off 40 0 R /Yes 41 0 R >> >>";

    // A check box whose only widget is a kid of its field.
    [Theory]
    [InlineData("/V /Off", "/V /Yes", "/AS /Yes")]
    [InlineData("/V /Off", "/V /Off", "/AS /Yes")]
    [InlineData("/V /Off", "/V /Off", "")]
    [InlineData("/V /Off", "/V /Yes", "/AS /Off")]
    [InlineData("/V /Off", "", "/AS /Off")]
    [InlineData("", "/V /Off", "/AS /Off")]
    public void AChangedCheckBoxWithAKid(string before, string value, string state)
    {
        byte[] file = Signed(0, (3, Page(SignedAnnots + " 31 0 R")), (5, Form(Fields + " 30 0 R")),
            (30, $"<< /T (K) /Kids [31 0 R] /FT /Btn {before} >>"), (31, Kid($"/AS /Off {BoxLook}")), (40, Appearance("")), (41, Appearance("0 0 5 5 re f")));
        Expect(Verdict.Unchecked, Update(file, (30, $"<< /T (K) /Kids [31 0 R] /FT /Btn {value} >>"), (31, Kid($"{state} {BoxLook}"))));
    }

    // Also where the type stands on the widgets only.
    [Theory]
    [InlineData("/Ff 32768 /FT /Btn", "", "/V /1", "/1")]
    [InlineData("/Ff 32768 /FT /Btn", "/V /1", "/V /2", "/Off")]
    [InlineData("", "", "/V /Off", "/Off")]
    [InlineData("", "/V /Off", "", "/Off")]
    public void AChangedRadioGroup(string field, string before, string value, string first)
    {
        string type = field.Length == 0 ? "/FT /Btn " : "";
        string Widget(string on, string state) => Kid($"{type}/AS {state} /AP << /N << /Off 40 0 R /{on} 41 0 R >> >>");
        byte[] file = Signed(0, (3, Page(SignedAnnots + " 31 0 R 32 0 R")), (5, Form(Fields + " 30 0 R")), (30, $"<< /T (R) /Kids [31 0 R 32 0 R] {field} {before} >>"),
            (31, Widget("1", "/Off")), (32, Widget("2", "/Off")), (40, Appearance("")), (41, Appearance("0 0 5 5 re f")));
        Expect(Verdict.Unchecked, Update(file, (30, $"<< /T (R) /Kids [31 0 R 32 0 R] {field} {value} >>"), (31, Widget("1", first))));
    }

    [Theory]
    [InlineData(1, "/V /Yes /AS /Yes")] // read-only
    [InlineData(1, "/V /Off /AS /Yes")]
    [InlineData(65536, "/V /Yes /AS /Off")] // a push button
    public void AReadOnlyBoxOrAPushButtonMayNotChange(int flags, string entries)
    {
        string box = $"{Box} /Ff {flags}";
        byte[] file = Signed(0, (3, Page(SignedAnnots + " 30 0 R")), (5, Form(Fields + " 30 0 R")),
            (30, box + " /V /Off /AS /Off >>"), (31, Appearance("")), (32, Appearance("0 g 0 0 5 5 re f")));
        Expect(Verdict.Refused, Update(file, (30, $"{box} {entries} >>")));
    }
}

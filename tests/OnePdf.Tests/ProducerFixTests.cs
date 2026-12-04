using System.Text;
using OnePdf.Tests.Tagging;

namespace OnePdf.Tests;

/// <summary>
/// Findings of an outside conformance suite against 1.26.0 for the PDF/A converter and checker, the substitute fonts and the tagging pass.
/// Each fixture is a small generated file kept in testdata/repros.
/// </summary>
public class ProducerFixTests
{
    private static byte[] Repro(string name) => File.ReadAllBytes(Path.Combine(TestData.Root(), "repros", name + ".pdf"));

    private static byte[] Verapdf(string folder, string file) => File.ReadAllBytes(Path.Combine(TestData.Root(), "verapdf", folder, file));

    private static readonly PdfAConversionOptions s_options = new() { FontProvider = OnePdf.Fonts.FontsPackage.Provider };

    private static (byte[] Output, PdfAConversionResult Result) Convert(byte[] input, PdfAConversionOptions? options = null)
    {
        using var inStream = new MemoryStream(input);
        using var outStream = new MemoryStream();
        PdfAConversionResult result = PdfAConverter.Convert(inStream, outStream, options ?? s_options);
        return (outStream.ToArray(), result);
    }

    private static IReadOnlyList<PdfAViolation> Check(byte[] pdf, PdfAPart part = PdfAPart.Part2, PdfAConformance conformance = PdfAConformance.B)
    {
        using PdfDocument doc = PdfDocument.Open(pdf);
        return doc.CheckPdfA(new PdfAOptions { Part = part, Conformance = conformance });
    }

    // ---- convert ----

    [Fact]
    public void ConversionListsTheMetadataItWroteForAFileWithNoPacket()
    {
        (byte[] output, PdfAConversionResult result) = Convert(Repro("prod-convert-no-xmp-packet"));
        Assert.Contains(result.Changes, static c => c.Kind == PdfAChangeKind.MetadataWritten);
        Assert.Empty(Check(output));
    }

    [Fact]
    public void ASimpleFontsCffProgramLabelledForCidFontsIsRelabelledType1C()
    {
        byte[] input = Repro("prod-convert-fontfile3-cidtype0c-in-type1-font");

        // ISO 32000-1 9.9, Table 126: a simple font's bare CFF program is Type1C; the check says so before the repair.
        Assert.Contains(Check(input), static v => v.Clause == "6.2.11.4.1");

        (byte[] output, PdfAConversionResult result) = Convert(input);
        Assert.Contains(result.Changes, static c => c.Kind == PdfAChangeKind.FontsRepaired);
        Assert.Empty(Check(output));
        using PdfDocument doc = PdfDocument.Open(output);
        bool seen = false;
        for (int i = 1; i < 40; i++)
        {
            if (doc.GetObject(i) is PdfDictionary { } d && d.GetStream("FontFile3") is { } ff3)
            {
                Assert.Equal("Type1C", ff3.Dictionary.GetName("Subtype"));
                seen = true;
            }
        }

        Assert.True(seen);
    }

    [Fact]
    public void LevelUMapsAType3GlyphThatNamesNoCharacterToPrivateUse()
    {
        (byte[] output, PdfAConversionResult result) = Convert(Repro("prod-convert-type3-unnameable-glyph"), new PdfAConversionOptions { Conformance = PdfAConformance.U, FontProvider = OnePdf.Fonts.FontsPackage.Provider });
        Assert.Contains(result.Warnings, static w => w.Contains("private-use", StringComparison.Ordinal));
        Assert.Empty(Check(output, PdfAPart.Part2, PdfAConformance.U));
    }

    [Theory]
    [InlineData("prod-convert-jpx-no-header-box")]
    [InlineData("prod-convert-jpx-no-signature-box")]
    public void AJpeg2000ImageWithoutItsSignatureOrHeaderBoxIsRefused(string name)
    {
        byte[] input = Repro(name);
        Assert.Contains(Check(input), static v => v.Clause == "6.2.8.3");
        PdfAException ex = Assert.Throws<PdfAException>(() => Convert(input));
        Assert.Contains(ex.Violations, static v => v.Clause == "6.2.8.3");
    }

    // ---- checks ----

    [Theory]
    [InlineData("prod-pdfa-sigref-digest-location")]
    [InlineData("prod-pdfa-sigref-digest-method")]
    [InlineData("prod-pdfa-sigref-digest-value")]
    public void ASignatureReferenceWithDigestEntriesBreaks6112(string name)
    {
        Assert.Contains(Check(Repro(name)), static v => v.Clause == "6.1.12");
    }

    [Fact]
    public void FontsOnlyNamedByTheFormsDefaultResourcesAreNotChecked()
    {
        byte[] pdf = Verapdf("PDF_A-2b/6.1 File structure/6.1.12 Permissions", "veraPDF test suite 6-1-12-t02-pass-a.pdf");
        Assert.DoesNotContain(Check(pdf), static v => v.Clause == "6.2.11.4.1");
    }

    [Fact]
    public void ASymbolicType1FontWithGlyphListNamesNeedsNoToUnicode()
    {
        byte[] pdf = Verapdf("PDF_A-2u/6.2 Graphics/6.2.11 Fonts/6.2.11.7 Unicode character maps/6.2.11.7.2 Level A and Level U conformance", "veraPDF test suite 6-2-11-7-2-t01-pass-d.pdf");
        Assert.DoesNotContain(Check(pdf, PdfAPart.Part2, PdfAConformance.U), static v => v.Clause == "6.2.11.7");
    }

    [Fact]
    public void APageThumbnailsDeviceColourIsNotAUseOfColour()
    {
        byte[] pdf = Verapdf("PDF_A-3b/6.8 Embedded files", "veraPDF test suite 6-8-t02-pass-b.pdf");
        Assert.DoesNotContain(Check(pdf, PdfAPart.Part3), static v => v.Clause == "6.2.4.3");
    }

    // ---- substitute fonts ----

    private sealed class Glyphs : PdfDevice
    {
        public Dictionary<int, double[]> ByCode { get; } = [];

        public override void ShowGlyphRun(in PdfGlyphRun run, in PdfGraphicsState state)
        {
            foreach (PdfGlyph g in run.Glyphs.Span)
            {
                ByCode[g.Code] = g.Outline.Points.ToArray();
            }
        }
    }

    private static Glyphs Draw(byte[] pdf)
    {
        using PdfDocument doc = PdfDocument.Open(pdf);
        var device = new Glyphs();
        doc.Pages[0].Interpret(device);
        return device;
    }

    private static byte[] Substituted(byte[] pdf)
    {
        using PdfDocument doc = PdfDocument.Open(pdf, new PdfOpenOptions { AllowEditing = true });
        doc.EmbedSubstituteFonts(new PdfSubstituteEmbedOptions { Provider = OnePdf.Fonts.FontsPackage.Provider });
        using var ms = new MemoryStream();
        doc.Save(ms);
        return ms.ToArray();
    }

    [Fact]
    public void ASymbolSubstituteDrawsTheGreekGlyphNotTheLatinLetterOfTheSameCode()
    {
        // Code 97 of Symbol is alpha and code 97 of a Latin face is "a". The stand-in must be reached by the character, not by the code.
        byte[] symbol = Substituted(Repro("prod-fonts-symbol-not-embedded"));
        Glyphs drawn = Draw(symbol);
        Assert.True(drawn.ByCode.ContainsKey(97));

        // The Latin "a" of the same family, for comparison.
        var b = new PdfBuilder();
        b.Obj(1, "<< /Type /Catalog /Pages 2 0 R >>");
        b.Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        b.Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>");
        b.Stream(4, string.Empty, Encoding.Latin1.GetBytes("BT /F1 12 Tf 10 100 Td (a) Tj ET"));
        b.Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Times-Roman /Encoding /WinAnsiEncoding >>");
        long xref = b.XrefTable(6);
        Glyphs latin = Draw(Substituted(b.Trailer("/Size 6 /Root 1 0 R", xref).ToArray()));

        Assert.NotEmpty(latin.ByCode[97]);
        Assert.False(drawn.ByCode[97].AsSpan().SequenceEqual(latin.ByCode[97]), "code 97 of Symbol drew the Latin letter a");
    }

    [Fact]
    public void ASymbolSubstituteGivesEveryShownCodeItsOwnShape()
    {
        Glyphs drawn = Draw(Substituted(Repro("prod-fonts-symbol-all-codes")));

        // Distinct codes of Symbol are distinct characters; none may share the outline of another unless the font itself repeats a shape.
        int same = drawn.ByCode.Values.GroupBy(static p => string.Join(',', p.Select(static v => Math.Round(v, 3)))).Count(static g => g.Count() > 1);
        Assert.True(same <= 6, $"{same} outlines are shared by several codes");
        Assert.True(drawn.ByCode.Count > 100);
    }

    // ---- tagging ----

    [Fact]
    public void AnElementWithNeitherContentNorChildrenIsAWarning()
    {
        byte[] source = Repro("prod-tagging-one-block");
        TagDocs.Tag(source, (_, pages, plan) =>
        {
            plan.Add(PdfTagRole.P, PdfTagContent.Block(pages[0], 0));
            plan.Add(PdfTagRole.Div);
        }, out PdfTaggingResult result);
        Assert.Contains(result.Warnings, static w => w.Contains("neither content nor children", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("prod-tagging-form-two-text-objects")]
    [InlineData("prod-tagging-form-three-text-objects")]
    public void AFormWhoseContentBelongsToOneElementIsWrappedWholeAtItsDo(string name)
    {
        byte[] source = Repro(name);
        TagDocs.Tag(source, (_, pages, plan) =>
        {
            plan.Add(PdfTagRole.H1, PdfTagContent.Block(pages[0], 0));
            plan.Add(PdfTagRole.P, [.. Enumerable.Range(1, pages[0].Blocks.Count - 1).Select(i => PdfTagContent.Block(pages[0], i))]);
        }, out PdfTaggingResult result);
        Assert.Equal(0, result.FormsCopied);
        Assert.DoesNotContain(result.Warnings, static w => w.Contains("matched no painted content", StringComparison.Ordinal));
    }
}

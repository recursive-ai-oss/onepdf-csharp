using System.Text;
using OneFont;
using OnePdf.Fonts;
using OnePdf.Text;

namespace OnePdf.Layout.Tests;

/// <summary>
/// Nastaliq text (Noto Nastaliq Urdu): letters step down a word along a slope, so the shaped glyphs sit far above and below the baseline. The line box has
/// to follow them, words must not be broken or lose their spaces, and extraction has to read the words back whole. Also the opt-in synthetic bold and the
/// diagnostics for text the fonts cannot draw.
/// </summary>
public class NastaliqTests
{
    private const string Sentence = "\u06A9\u06C1 \u067E\u06CC\u0686\u06CC\u062F\u06AF\u06CC\u060C \u0679\u06BE\u06CC\u06A9\u06CC\u062F\u0627\u0631\u060C \u0628\u0646\u062A\u06CC \u062A\u06CC\u062A\u0644\u06CC\u060C \u0646\u0633\u062A\u0639\u0644\u06CC\u0642 \u0627\u0648\u0631 \u0645\u062D\u0645\u062F";

    private static byte[] NotoNastaliq() => File.ReadAllBytes(Path.Combine(Support.Root(), "testdata", "fonts", "NotoNastaliqUrdu-Regular.ttf"));

    private static TextFontRegistry Registry()
    {
        var r = new TextFontRegistry();
        r.Add(NotoNastaliq(), "Nastaliq");
        return r;
    }

    private static ShapedParagraph Shape(string text, double size = 18)
    {
        var style = new TextStyle { Families = ["Nastaliq"], Size = size, LineHeight = 1.2, AutoLineHeight = true };
        return new TextParagraph(text, style) { Direction = ParagraphDirection.RightToLeft }.Shape(Registry());
    }

    private static byte[] Make(string text, double width, Action<TextDescriptor>? more = null)
    {
        LayoutDocument layout = LayoutDocument.Compose(doc =>
        {
            doc.Title("Nastaliq").Language("ur");
            doc.RightToLeft();
            doc.Fonts.Add(NotoNastaliq(), "Nastaliq");
            doc.Page(page =>
            {
                page.Size(width + 40, 3000);
                page.Margin(20);
                page.Content().Text(t =>
                {
                    t.FontFamily("Nastaliq");
                    t.FontSize(18);
                    more?.Invoke(t);
                    t.Span(text);
                });
            });
        });
        return Support.Save(layout);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(100)]
    [InlineData(141)]
    [InlineData(200)]
    [InlineData(260)]
    public void ExtractionReadsTheWordsWhole(double width)
    {
        using PdfDocument doc = PdfDocument.Open(Make(Sentence + " " + Sentence, width));
        string got = Support.Normalize(doc.ExtractText(new PdfTextOptions())[0].Text);
        Assert.Equal(Sentence + " " + Sentence, got);
    }

    [Fact]
    public void TheSpaceAfterKafHeHasItsOwnAdvance()
    {
        ShapedParagraph shaped = Shape(Sentence);
        int space = Sentence.IndexOf(' ');
        for (int i = 0; i < shaped.ItemCount; i++)
        {
            Item it = shaped.ItemAt(i);
            if (it.Start == space)
            {
                Assert.True(it.Advance > 1, "the space is a real advance");
                Assert.True(it.Stretch && it.TrimSpace);
                return;
            }
        }

        Assert.Fail("no item for the space");
    }

    [Fact]
    public void LinesBreakOnlyAtSpaces()
    {
        string text = Sentence + " " + Sentence;
        ShapedParagraph shaped = Shape(text);
        for (double w = 30; w <= 320; w += 7)
        {
            ParagraphLayout layout = shaped.Layout(w);
            for (int i = 0; i + 1 < layout.Lines.Count; i++)
            {
                int end = layout.Lines[i].TextEnd;
                Assert.True(shaped.Text[end] == ' ', $"width {w}: line {i} ends inside a word");
            }
        }
    }

    // The ink of each line, measured on the shaped glyphs (outline bounds plus the placement offsets), above and below its baseline.
    private static (double Up, double Down) Ink(ShapedParagraph shaped, ParagraphLine line)
    {
        double up = 0;
        double down = 0;
        for (int k = line.ItemStart; k < line.ItemEnd; k++)
        {
            Item it = shaped.ItemAt(k);
            Fmt f = shaped.FmtAt(it.Fmt);
            double sc = f.Size / f.Face.UnitsPerEm;
            for (int g = it.GlyphStart; g < it.GlyphStart + it.GlyphCount; g++)
            {
                GlyphRec gr = shaped.GlyphAt(g);
                GlyphBounds b = f.Face.GetGlyphBounds(gr.Gid);
                if (b.IsEmpty)
                {
                    continue;
                }

                up = Math.Max(up, (b.MaxY * sc) + gr.Dy);
                down = Math.Max(down, -((b.MinY * sc) + gr.Dy));
            }
        }

        return (up, down);
    }

    [Theory]
    [InlineData(18)]
    [InlineData(11)]
    [InlineData(40)]
    public void ConsecutiveLinesDoNotOverlapAtTheDefaultLineHeight(double size)
    {
        ShapedParagraph shaped = Shape(Sentence + " " + Sentence + " " + Sentence, size);
        for (double w = 60 * size / 18; w <= 330 * size / 18; w += 23)
        {
            ParagraphLayout layout = shaped.Layout(w);
            Assert.True(layout.Lines.Count > 1 || w > 250 * size / 18);
            for (int i = 0; i + 1 < layout.Lines.Count; i++)
            {
                ParagraphLine a = layout.Lines[i];
                ParagraphLine b = layout.Lines[i + 1];
                double aBottom = a.Top + a.Baseline + Ink(shaped, a).Down;
                double bTop = b.Top + b.Baseline - Ink(shaped, b).Up;
                Assert.True(aBottom <= bTop + 1e-6, $"width {w}, lines {i}/{i + 1}: ink overlaps by {aBottom - bTop:0.##} pt");
            }
        }
    }

    [Fact]
    public void AFixedLineHeightIsUsedExactly()
    {
        var style = new TextStyle { Families = ["Nastaliq"], Size = 18, LineHeight = 1.2 };
        ShapedParagraph shaped = new TextParagraph(Sentence + " " + Sentence, style) { Direction = ParagraphDirection.RightToLeft }.Shape(Registry());
        // The line box is not the 2.5 em box of the font: 1.2 em was asked for and nothing widens it.
        Assert.All(shaped.Layout(120).Lines, l => Assert.InRange(l.Height, 1.2 * 18 - 1e-6, 1.3 * 18));
    }

    [Fact]
    public void LatinTextKeepsItsLineHeight()
    {
        var style = new TextStyle { Size = 12, LineHeight = 1.2, AutoLineHeight = true };
        var plain = new TextStyle { Size = 12, LineHeight = 1.2 };
        const string text = "Hamburgefonstiv \u00C5ngstr\u00F6m \u00C4pfel fl\u00F8de Jump over the lazy dog again and again and again";
        ParagraphLayout a = new TextParagraph(text, style).Shape(TextFontRegistry.Shared).Layout(120);
        ParagraphLayout b = new TextParagraph(text, plain).Shape(TextFontRegistry.Shared).Layout(120);
        Assert.Equal(a.Lines.Select(l => l.Height), b.Lines.Select(l => l.Height));
    }

    // ---- synthetic bold ----

    private static byte[] RegularOnly() =>
        SubstituteFonts.AllFaces.First(f => f.Family == "Liberation Sans" && !f.IsBold && !f.IsItalic).GetData().ToArray();

    private static string ContentOf(byte[] pdf)
    {
        using PdfDocument doc = PdfDocument.Open(pdf);
        PdfObject? contents = doc.Pages[0].Dictionary.Get("Contents");
        var sb = new StringBuilder();
        if (contents is PdfArray arr)
        {
            for (int i = 0; i < arr.Count; i++)
            {
                sb.Append(Encoding.Latin1.GetString(((PdfStream)arr[i]!).GetDecodedBytes().Span)).Append('\n');
            }
        }
        else if (contents is PdfStream s)
        {
            sb.Append(Encoding.Latin1.GetString(s.GetDecodedBytes().Span));
        }

        return sb.ToString();
    }

    private static LayoutDocument BoldSample(bool synthetic, bool bold = true)
    {
        return LayoutDocument.Compose(doc =>
        {
            doc.Title("Bold").Language("en");
            doc.Fonts.Add(RegularOnly(), "Plain");
            doc.Page(page =>
            {
                page.Size(300, 200);
                page.Margin(20);
                page.Content().Text(t =>
                {
                    t.FontFamily("Plain");
                    t.Span("regular ");
                    TextSpanDescriptor s = t.Span("heavy");
                    if (bold)
                    {
                        s.Bold();
                    }

                    if (synthetic)
                    {
                        s.SyntheticBold();
                    }

                    t.Span(" regular again");
                });
            });
        });
    }

    private static int Count(string s, string needle) => s.Split(needle).Length - 1;

    [Fact]
    public void SyntheticBoldStrokesOnlyTheFakedRun()
    {
        string content = ContentOf(Support.Save(BoldSample(synthetic: true)));
        Assert.Equal(1, Count(content, "\n2 Tr"));
        Assert.Equal(2, Count(content, "\n0 Tr"));
        Assert.Contains("0.44 w", content);
        Assert.Equal(1, Count(content, " RG"));
        Assert.Equal(1, Count(content, " j\n"));
    }

    [Fact]
    public void SyntheticBoldIsOffByDefaultAndForRegularText()
    {
        byte[] plain = Support.Save(BoldSample(synthetic: false));
        Assert.DoesNotContain(" Tr\n", ContentOf(plain).Replace("0 Tr\n", string.Empty));
        Assert.DoesNotContain(" RG", ContentOf(plain));

        // Asked for but not bold: nothing to fake.
        Assert.DoesNotContain("2 Tr", ContentOf(Support.Save(BoldSample(synthetic: true, bold: false))));
    }

    [Fact]
    public void SyntheticBoldKeepsAdvancesAndExtractedText()
    {
        byte[] fake = Support.Save(BoldSample(synthetic: true));
        byte[] plain = Support.Save(BoldSample(synthetic: false));
        using PdfDocument a = PdfDocument.Open(fake);
        using PdfDocument b = PdfDocument.Open(plain);
        PdfPageText ta = a.ExtractText(new PdfTextOptions { RetainGlyphs = true })[0];
        PdfPageText tb = b.ExtractText(new PdfTextOptions { RetainGlyphs = true })[0];
        Assert.Equal(tb.Text, ta.Text);
        Assert.Equal(tb.Glyphs.Select(g => (g.Text, Math.Round(g.Matrix.E, 3))), ta.Glyphs.Select(g => (g.Text, Math.Round(g.Matrix.E, 3))));
    }

    [Fact]
    public void SyntheticBoldIsNotUsedWhenTheFamilyHasABoldFace()
    {
        LayoutDocument layout = LayoutDocument.Compose(doc =>
        {
            doc.Page(page => page.Content().Text(t => t.Span("real bold").Bold().SyntheticBold()));
        });
        Assert.DoesNotContain("2 Tr", ContentOf(Support.Save(layout)));
    }

    [Fact]
    public void SyntheticBoldPassesVeraPdf()
    {
        LayoutDocument layout = BoldSample(synthetic: true);
        using var ms = new MemoryStream();
        layout.Save(ms, new PdfSaveOptions { DocumentId = new byte[16], PdfA = new PdfAOptions { Part = PdfAPart.Part2, Conformance = PdfAConformance.A }, PdfUA = new PdfUAOptions() });
        byte[] pdf = ms.ToArray();
        Assert.Empty(TagSupport.Vera(pdf, "2a"));
        Assert.Empty(TagSupport.Vera(pdf, "ua1"));
    }

    [Fact]
    public void SyntheticBoldKeepsTheTagging()
    {
        using PdfDocument fake = PdfDocument.Open(Support.Save(BoldSample(synthetic: true)));
        using PdfDocument plain = PdfDocument.Open(Support.Save(BoldSample(synthetic: false)));
        Assert.Empty(TagSupport.Untagged(fake));
        SNode a = TagSupport.ReadTree(fake);
        SNode b = TagSupport.ReadTree(plain);
        Assert.Equal(b.ToString(), a.ToString());
    }

    // ---- diagnostics ----

    [Fact]
    public void ShapingWarningsReachTheDocumentDiagnostics()
    {
        LayoutDocument layout = LayoutDocument.Compose(doc =>
        {
            doc.Page(page =>
            {
                page.Size(100, 100);
                page.Margin(40);
                page.Content().Text("Incomprehensibilities");
            });
        });
        Support.Save(layout);
        Assert.Contains(layout.Diagnostics, d => d.Message.Contains("wider than the line", StringComparison.Ordinal));
    }

    [Fact]
    public void MissingCodePointsAreReportedOnceWithTheFontName()
    {
        LayoutDocument layout = LayoutDocument.Compose(doc =>
        {
            doc.Fonts.Add(NotoNastaliq(), "Noto Nastaliq");
            doc.Fonts.DefaultFamily = "Noto Nastaliq";
            doc.Page(page => page.Content().Column(c =>
            {
                c.Item().Text("\u06A9\u06C1 \u4E2D\u6587 \u4E2D");
                c.Item().Text("\u4E2D again \u4E2D");
            }));
        });
        Support.Save(layout);
        List<string> notes = [.. layout.Diagnostics.Select(d => d.Message).Where(m => m.Contains("U+4E2D", StringComparison.Ordinal))];
        string note = Assert.Single(notes);
        Assert.Contains("Noto Nastaliq", note, StringComparison.Ordinal);
        Assert.Contains(layout.Diagnostics, d => d.Message.Contains("U+6587", StringComparison.Ordinal));
    }

    [Fact]
    public void JameelNooriMissingCharactersAreReported()
    {
        string? path = Environment.GetEnvironmentVariable("ONEPDF_JAMEEL_NOORI");
        if (path is null || !File.Exists(path))
        {
            Assert.Skip("Set ONEPDF_JAMEEL_NOORI to the path of Jameel Noori Nastaleeq to run this test (the font is not redistributable and is not in the repository).");
        }

        byte[] font = File.ReadAllBytes(path);
        LayoutDocument layout = LayoutDocument.Compose(doc =>
        {
            doc.Fonts.Add(font, "Jameel");
            doc.Fonts.DefaultFamily = "Jameel";
            doc.RightToLeft();
            doc.Page(page => page.Content().Text("\u06A9\u06C1 caf\u0101 \u067E\u06CC\u0686\u06CC\u062F\u06AF\u06CC"));
        });
        Support.Save(layout);
        Assert.Contains(layout.Diagnostics, d => d.Message.Contains("U+0101", StringComparison.Ordinal) && d.Message.Contains("Jameel", StringComparison.Ordinal));
        Assert.DoesNotContain(layout.Diagnostics, d => d.Message.Contains("U+067E", StringComparison.Ordinal));
    }

    [Fact]
    public void NeutralCharactersFollowTheScriptOfTheRunNotTheFirstFace()
    {
        // The first family (Liberation Sans) has a space, a comma and digits but no Urdu: they must still come from the Nastaliq face inside Urdu text.
        var registry = TextFontRegistry.CreateDefault();
        registry.Add(NotoNastaliq(), "Nastaliq");
        var style = new TextStyle { Families = ["Sans", "Nastaliq"], Size = 18, LineHeight = 1.2, AutoLineHeight = true };
        ShapedParagraph shaped = new TextParagraph(Sentence, style) { Direction = ParagraphDirection.RightToLeft }.Shape(registry);
        for (int i = 0; i < shaped.ItemCount; i++)
        {
            Item it = shaped.ItemAt(i);
            Assert.Equal("Nastaliq", shaped.FmtAt(it.Fmt).Entry.Family);
        }

        // Latin text with the same chain still comes from the first face.
        ShapedParagraph latin = new TextParagraph("plain text, 12", style).Shape(registry);
        for (int i = 0; i < latin.ItemCount; i++)
        {
            Assert.Equal("Liberation Sans", latin.FmtAt(latin.ItemAt(i).Fmt).Entry.Family);
        }
    }
}

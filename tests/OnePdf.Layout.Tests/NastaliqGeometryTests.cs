using System.Globalization;

namespace OnePdf.Layout.Tests;

/// <summary>
/// Where the glyphs of Urdu words land in the written PDF, measured from the outlines the interpreter hands to a device: Nastaliq words sit on the
/// baseline of their line with their letters stepping up from it, so a word never floats above or sinks below its neighbours.
/// </summary>
public class NastaliqGeometryTests
{
    private sealed record Glyph(string Text, double Advance, double X, double Y, double InkLeft, double InkBottom, double InkRight, double InkTop);

    private sealed record Word(string Text, int Glyphs, double Left, double Right, double Bottom, double Top, double Advance);

    private sealed class Collector(double pageHeight) : PdfDevice
    {
        public List<Glyph> Glyphs { get; } = [];

        public override void ShowGlyphRun(in PdfGlyphRun run, in PdfGraphicsState state)
        {
            ReadOnlySpan<PdfGlyph> glyphs = run.Glyphs.Span;
            for (int i = 0; i < glyphs.Length; i++)
            {
                PdfMatrix m = run.GlyphMatrix(i).Then(state.Ctm);
                double size = Math.Sqrt((m.A * m.A) + (m.B * m.B));
                double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
                ReadOnlySpan<double> p = glyphs[i].Outline.Points.Span;
                for (int k = 0; k + 1 < p.Length; k += 2)
                {
                    (double x, double y) = m.Transform(p[k], p[k + 1]);
                    x0 = Math.Min(x0, x);
                    x1 = Math.Max(x1, x);
                    y0 = Math.Min(y0, pageHeight - y);
                    y1 = Math.Max(y1, pageHeight - y);
                }

                bool ink = x0 <= x1 && Math.Abs(x0) < 1e6;
                Glyphs.Add(new Glyph(glyphs[i].Unicode ?? string.Empty, glyphs[i].Width * size, m.E, pageHeight - m.F, ink ? x0 : 0, ink ? y0 : 0, ink ? x1 : 0, ink ? y1 : 0));
            }
        }
    }

    // The words of a one-line document in drawing order (left to right), cut at the space glyphs; the text of a word is its glyphs' text in reverse drawing order,
    // which is its logical order for a right-to-left word (a glyph that stands for several letters carries them in logical order already). The baseline is where the spaces sit: they take no placement offset.
    private static (List<Word> Words, double Baseline) Measure(byte[] pdf)
    {
        using PdfDocument doc = PdfDocument.Open(pdf);
        var c = new Collector(doc.Pages[0].CropBox.Height);
        doc.Pages[0].Interpret(c);
        var words = new List<Word>();
        var spaces = new List<double>();
        var cur = new List<Glyph>();
        void Flush()
        {
            if (cur.Count > 0)
            {
                string logical = string.Concat(Enumerable.Reverse(cur).Select(g => g.Text)).Replace("\u200C", string.Empty, StringComparison.Ordinal);
                List<Glyph> inked = [.. cur.Where(g => g.InkRight > g.InkLeft)];
                words.Add(new Word(logical, cur.Count, inked.Min(g => g.InkLeft), inked.Max(g => g.InkRight), inked.Min(g => g.InkBottom), inked.Max(g => g.InkTop), cur.Sum(g => g.Advance)));
                cur.Clear();
            }
        }

        foreach (Glyph g in c.Glyphs)
        {
            if (g.Text == " ")
            {
                Flush();
                spaces.Add(g.Y);
            }
            else
            {
                cur.Add(g);
            }
        }

        Flush();
        Assert.NotEmpty(spaces);
        Assert.All(spaces, y => Assert.Equal(spaces[0], y, 3));
        return (words, spaces[0]);
    }

    private const string Urdu = "\u06A9\u06C1 \u0627\u0648\u0631 \u06C1\u06D2 \u067E\u06CC\u0686\u06CC\u062F\u06AF\u06CC\u060C \u0679\u06BE\u06CC\u06A9\u06CC\u062F\u0627\u0631\u060C \u0627\u0648\u0631 \u06C1\u06D2 \u0628\u0646\u062A\u06CC \u0627\u0648\u0631 \u0645\u062D\u0645\u062F \u06C1\u06D2";

    private static byte[] Make(byte[] font, string text, bool fontFirst, double size = 18)
    {
        LayoutDocument layout = LayoutDocument.Compose(doc =>
        {
            doc.RightToLeft();
            doc.Fonts.Add(font, "Urdu");
            if (!fontFirst)
            {
                // The default family (Liberation Sans) comes first, the Urdu font only as the fallback for what it lacks.
                doc.Fonts.FallbackFamilies.Add("Urdu");
            }

            doc.Page(page =>
            {
                page.Size(440, 300);
                page.Margin(20);
                page.Content().Text(t =>
                {
                    if (fontFirst)
                    {
                        t.FontFamily("Urdu");
                    }

                    t.FontSize(size);
                    t.Span(text);
                });
            });
        });
        return Support.Save(layout);
    }

    private static byte[] Noto() => File.ReadAllBytes(Path.Combine(Support.Root(), "testdata", "fonts", "NotoNastaliqUrdu-Regular.ttf"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WordsSitOnTheBaselineOfTheirLine(bool fontFirst)
    {
        const double size = 18;
        (List<Word> words, double baseline) = Measure(Make(Noto(), Urdu, fontFirst, size));
        double em = size;

        // No word sinks far below the line: the lowest ink is a descender of ye or he-ye, under half an em.
        Assert.All(words, w => Assert.True(w.Bottom >= baseline - (0.55 * em), $"{w.Text}: ink {(w.Bottom - baseline) / em:0.00} em from the baseline"));

        // Words that end in a letter with no descender stand on the baseline, as the letters of a short word do.
        Word name = Assert.Single(words, w => w.Text == "\u0645\u062D\u0645\u062F");
        Assert.True(name.Bottom >= baseline - (0.1 * em), $"name: ink {(name.Bottom - baseline) / em:0.00} em from the baseline");
        foreach (Word aur in words.Where(w => w.Text == "\u0627\u0648\u0631"))
        {
            Assert.InRange(aur.Bottom - baseline, -0.1 * em, 0.1 * em);
            Assert.True(aur.Top - baseline >= 0.6 * em, "alef is tall");
        }

        Assert.Equal(3, words.Count(w => w.Text == "\u0627\u0648\u0631"));
    }

    [Fact]
    public void TheFirstFaceDoesNotChangeTheWordsOrTheirSpacing()
    {
        // Liberation Sans first (it has the space, the comma and the digits) must give the same page as the Urdu font alone.
        (List<Word> a, double ba) = Measure(Make(Noto(), Urdu, fontFirst: true));
        (List<Word> b, double bb) = Measure(Make(Noto(), Urdu, fontFirst: false));
        Assert.Equal(a.Count, b.Count);
        for (int i = 0; i < a.Count; i++)
        {
            Assert.Equal(a[i].Text, b[i].Text);
            Assert.Equal(a[i].Left, b[i].Left, 2);
            Assert.Equal(a[i].Right, b[i].Right, 2);
            Assert.Equal(a[i].Bottom - ba, b[i].Bottom - bb, 2);
        }
    }

    [Fact]
    public void JameelNooriDaggerAlefIsAMarkAboveTheLetters()
    {
        string? path = Environment.GetEnvironmentVariable("ONEPDF_JAMEEL_NOORI");
        if (path is null || !File.Exists(path))
        {
            Assert.Skip("Set ONEPDF_JAMEEL_NOORI to the path of Jameel Noori Nastaleeq to run this test (the font is not redistributable and is not in the repository).");
        }

        byte[] font = File.ReadAllBytes(path);
        const string with = "\u0645\u062D\u0645\u062F \u06CC\u062D\u06CC\u06CC\u0670 \u0628\u0646 \u0645\u062D\u0645\u062F \u067E\u0631\u0648\u06CC\u0632";
        const string without = "\u0645\u062D\u0645\u062F \u06CC\u062D\u06CC\u06CC \u0628\u0646 \u0645\u062D\u0645\u062F \u067E\u0631\u0648\u06CC\u0632";
        foreach (bool fontFirst in new[] { true, false })
        {
            (List<Word> a, double baseline) = Measure(Make(font, with, fontFirst));
            (List<Word> b, _) = Measure(Make(font, without, fontFirst));
            const double em = 18;
            Word marked = Assert.Single(a, w => w.Text.Contains('\u0670', StringComparison.Ordinal));
            Word plain = Assert.Single(b, w => w.Text == "\u06CC\u062D\u06CC\u06CC");

            // The dagger alef is a mark: it adds no advance, it stands above the letters, and the word is not drawn with a full alef on the line.
            Assert.True(marked.Advance <= plain.Advance + (0.15 * em), $"advance {marked.Advance:0.0} against {plain.Advance:0.0} without the mark");
            Assert.True(marked.Top >= plain.Top + (0.1 * em) || marked.Top >= baseline + (0.9 * em), "the mark stands above the word");
            Assert.True(marked.Right - marked.Left <= plain.Right - plain.Left + (0.2 * em), "no letter-wide alef was added");
            Assert.Equal(a.Count, b.Count);
        }
    }
}

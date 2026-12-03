using System.Runtime.CompilerServices;
using OnePdf.Text;

namespace OnePdf.Tests.Extraction;

/// <summary>
/// Arabic lam-alef ligatures: a glyph for several letters keeps its letters in logical order, and a zero-advance mark glyph (the hamza of
/// lam-alef-hamza) stays in drawing order next to its ligature, in reading-order and layout text.
/// </summary>
public class LamAlefTests
{
    private const string Forms = "الإسكندرية لا لأ لإ لآ الأمل الآن إلى المسألة";

    private static string Repro(string file, [CallerFilePath] string source = "")
    {
        for (string? d = Path.GetDirectoryName(source); d is not null; d = Path.GetDirectoryName(d))
        {
            string c = Path.Combine(d, "testdata", "repros", file);
            if (File.Exists(c))
            {
                return c;
            }
        }

        throw new FileNotFoundException(file);
    }

    private static string Text(string file, PdfTextMode mode)
    {
        using PdfDocument doc = PdfDocument.Open(Repro(file));
        return string.Join("\n", doc.ExtractText(new PdfTextOptions { Mode = mode }).Select(t => t.Text));
    }

    private static string[] Words(string text) => text.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void EveryLamAlefFormReadsInLogicalOrder()
    {
        Assert.Equal(Forms, string.Join(" ", Words(Text("lam-alef-forms.pdf", PdfTextMode.ReadingOrder))));
    }

    [Fact]
    public void EveryLamAlefFormIsWholeInLayoutText()
    {
        // Layout text lists a line's words left to right as they stand on the page.
        Assert.Equal(Words(Forms).Order(StringComparer.Ordinal), Words(Text("lam-alef-forms.pdf", PdfTextMode.Layout)).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(PdfTextMode.ReadingOrder)]
    [InlineData(PdfTextMode.Layout)]
    public void HamzaMarkGlyphStaysWithItsLigature(PdfTextMode mode)
    {
        string text = Text("arabic-naskh-table-lam-alef-hamza.pdf", mode);
        string[] row = text.Split('\n').Single(l => l.Contains("الإسكندرية", StringComparison.Ordinal)).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("الإسكندرية", row);
        Assert.DoesNotContain("ا", row);
    }
}

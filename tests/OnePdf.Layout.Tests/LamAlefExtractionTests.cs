using OnePdf.Text;

namespace OnePdf.Layout.Tests;

/// <summary>
/// Arabic lam-alef ligatures. A font draws lam + alef-with-hamza as a ligature glyph plus a mark glyph that takes no advance and sits at the
/// ligature's position; extraction must keep the mark with its ligature and the following letters in the same word, in every text mode that
/// reads logical text.
/// </summary>
public class LamAlefExtractionTests
{
    public const string Sample = "الإسكندرية لا لأ لإ لآ الأمل الآن إلى المسألة";

    internal static byte[] Make(string text)
    {
        LayoutDocument layout = LayoutDocument.Compose(doc =>
        {
            doc.Title("Lam-alef").Language("ar");
            doc.RightToLeft();
            doc.Fonts.Add(File.ReadAllBytes(Path.Combine(Support.Root(), "testdata", "fonts", "NotoSansArabic-Subset-Regular.ttf")), "Noto Sans Arabic");
            doc.Fonts.FallbackFamilies.Add("Noto Sans Arabic");
            doc.Page(page => page.Content().Text(text));
        });
        using var ms = new MemoryStream();
        layout.Save(ms, new PdfSaveOptions { DocumentId = new byte[16] });
        return ms.ToArray();
    }

    [Theory]
    [InlineData(PdfTextMode.ReadingOrder)]
    [InlineData(PdfTextMode.Layout)]
    public void LigatureWordsExtractWhole(PdfTextMode mode)
    {
        using PdfDocument doc = PdfDocument.Open(Make(Sample));
        string got = Support.Normalize(doc.ExtractText(new PdfTextOptions { Mode = mode })[0].Text);
        if (mode == PdfTextMode.Layout)
        {
            // Layout mode lists the words of a line left to right as they stand on the page, so only the words are compared.
            Assert.Equal(Sample.Split(' ').Order(StringComparer.Ordinal), got.Split(' ').Order(StringComparer.Ordinal));
        }
        else
        {
            Assert.Equal(Sample, got);
        }
    }
}

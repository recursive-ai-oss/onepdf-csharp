using System.Text;
using OnePdf.Text;

namespace OnePdf.Tests.PageGeometry;

/// <summary>Conversion between default user space and the upright page space that extraction reports.</summary>
public class PageSpaceTests
{
    // Text "Hello" is shown with its origin at (X, Y) in default user space, on a page with an offset crop box.
    private const double X = 150, Y = 220;

    private static byte[] Make(int rotate, double unit, string link = "")
    {
        var b = new PdfBuilder();
        b.Obj(1, "<< /Type /Catalog /Pages 2 0 R >>");
        b.Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        b.Obj(3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 400 500] /CropBox [60 80 360 420] /Rotate {rotate} /UserUnit {unit.ToString(System.Globalization.CultureInfo.InvariantCulture)} /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> {link} >>");
        b.Stream(4, string.Empty, Encoding.Latin1.GetBytes($"BT /F1 12 Tf {X} {Y} Td (Hello) Tj ET\n"));
        b.Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        b.Obj(6, $"<< /Type /Annot /Subtype /Link /Rect [{X - 2} {Y - 4} {X + 40} {Y + 12}] /Border [0 0 0] >>");
        long x = b.XrefTable(7);
        b.Trailer("/Size 7 /Root 1 0 R", x);
        return b.ToArray();
    }

    [Theory]
    [InlineData(0, 1.0)]
    [InlineData(90, 1.0)]
    [InlineData(180, 1.0)]
    [InlineData(270, 1.0)]
    [InlineData(0, 2.5)]
    [InlineData(90, 2.5)]
    [InlineData(180, 0.5)]
    [InlineData(270, 3.0)]
    public void ExtractedWordMapsBackToWhereItWasDrawn(int rotate, double unit)
    {
        using PdfDocument doc = PdfDocument.Open(Make(rotate, unit));
        PdfPage page = doc.Pages[0];
        PdfPageText text = page.ExtractText();
        PdfTextWord word = Assert.Single(text.Words);
        PdfTextGlyph first = text.ReadGlyphs()[0];

        // The glyph origin is the drawn point, converted both ways.
        (double ox, double oy) = page.ToUserSpace(first.Origin.X, first.Origin.Y);
        Assert.Equal(X, ox, 2);
        Assert.Equal(Y, oy, 2);
        (double px, double py) = page.ToPageSpace(X, Y);
        Assert.Equal(first.Origin.X, px, 2);
        Assert.Equal(first.Origin.Y, py, 2);

        // The word box in user space starts at the drawn x and spans the glyph ascent and descent around the baseline.
        PdfRectangle user = page.ToUserSpace(word.Bounds);
        Assert.Equal(X, user.Left, 2);
        Assert.True(user.Bottom <= Y && user.Top >= Y);
        Assert.Equal(12 * 1.1, user.Height, 0);

        // The upright page has the size of the displayed crop box.
        PdfPageSize size = page.GetDisplaySize();
        Assert.Equal(size.Width, text.Width, 2);
        Assert.Equal(size.Height, text.Height, 2);
        PdfRectangle whole = page.ToPageSpace(page.CropBox);
        Assert.Equal(0, whole.Left, 2);
        Assert.Equal(0, whole.Bottom, 2);
        Assert.Equal(text.Width, whole.Right, 2);
        Assert.Equal(text.Height, whole.Top, 2);

        // Both directions round-trip.
        PdfRectangle round = page.ToPageSpace(page.ToUserSpace(word.Bounds));
        Assert.Equal(word.Bounds.Left, round.Left, 6);
        Assert.Equal(word.Bounds.Bottom, round.Bottom, 6);
        Assert.Equal(word.Bounds.Right, round.Right, 6);
        Assert.Equal(word.Bounds.Top, round.Top, 6);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void LinkRectCoversTheWordUnderItOnARotatedCroppedPage(int rotate)
    {
        using PdfDocument doc = PdfDocument.Open(Make(rotate, 2, "/Annots [6 0 R]"));
        PdfPage page = doc.Pages[0];
        PdfTextWord word = Assert.Single(page.ExtractText().Words);
        PdfRectangle area = page.ToPageSpace(page.Annotations[0].Rect);
        Assert.True(area.Left <= word.Bounds.Left && area.Right >= word.Bounds.Right, $"{area} vs {word.Bounds}");
        Assert.True(area.Bottom <= word.Bounds.Bottom && area.Top >= word.Bounds.Top, $"{area} vs {word.Bounds}");
    }

    [Fact]
    public void MatrixInverseUndoesTheMatrix()
    {
        var m = new PdfMatrix(0, 2, -2, 0, 5, 7);
        Assert.True(m.TryInvert(out PdfMatrix inv));
        PdfMatrix id = m.Then(inv);
        Assert.Equal(1, id.A, 12);
        Assert.Equal(0, id.B, 12);
        Assert.Equal(0, id.C, 12);
        Assert.Equal(1, id.D, 12);
        Assert.Equal(0, id.E, 12);
        Assert.Equal(0, id.F, 12);
        Assert.False(new PdfMatrix(1, 2, 2, 4, 0, 0).TryInvert(out _));
    }
}

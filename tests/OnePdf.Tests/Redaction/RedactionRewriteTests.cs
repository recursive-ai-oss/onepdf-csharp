using System.Text;
using OnePdf.Content;
using OnePdf.Tests.Content;

namespace OnePdf.Tests.Redaction;

/// <summary>
/// What a redaction rewrite writes: tokens are separated by white space (ISO 32000-2 7.8.2, 7.2.3), so the text keeps its place and
/// colours survive; and a page that cannot be read completely stops the whole call.
/// </summary>
public class RedactionRewriteTests
{
    private const string Lines =
        "BT /F1 10 Tf 20 360 Td (Header public line zeta0) Tj ET\n" +
        "BT /F1 10 Tf 20 330 Td (alpha ALPHASECRET zeta1) Tj ET\n" +
        "BT /F1 10 Tf 20 300 Td [(beta ) -500 (BETASECRET) -500 ( zeta2)] TJ ET\n" +
        "BT /F1 10 Tf 14 TL 20 284 Td (GAMMASECRET zeta3) ' 0 0 (DELTASECRET zeta4) \" ET\n" +
        "BT /F1 10 Tf 20 200 Td (tail zeta5) Tj ET\n";

    private static byte[] LinesPage() => TestPdf.Build(Lines, RedactionSupport.Font, b =>
        b.Obj(5, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"), "[0 0 300 400]", 6);

    private static PdfRedactionRegion Around(byte[] pdf, string word)
    {
        PdfRectangle b = RedactionSupport.WordRect(pdf, word);
        return new PdfRedactionRegion(0, new PdfRectangle(b.Left + 0.5, b.Bottom + 0.5, b.Right - 0.5, b.Top - 0.5));
    }

    /// <summary>Decoded bytes of every content stream of every page.</summary>
    internal static List<byte[]> Contents(byte[] pdf)
    {
        var all = new List<byte[]>();
        using PdfDocument d = PdfDocument.Open(pdf);
        foreach (PdfPage p in d.Pages)
        {
            foreach (PdfStream s in p.ContentStreams)
            {
                all.Add(s.GetDecodedBytes().ToArray());
            }
        }

        return all;
    }

    /// <summary>Fails when a content stream holds a keyword the lexer does not know: the sign of two tokens written without a separator.</summary>
    internal static void AssertNoGluedTokens(byte[] content)
    {
        var lx = new ContentLexer(content, 64);
        while (true)
        {
            ContentToken t = lx.Next(out _, out ContentOp op);
            if (t == ContentToken.End || (t == ContentToken.Operator && op == ContentOp.BeginInline))
            {
                return;
            }

            if (t == ContentToken.Operator && op == ContentOp.Unknown)
            {
                Assert.Fail("Unknown operator '" + lx.LastKeyword + "' in: " + Encoding.Latin1.GetString(content));
            }
        }
    }

    private static void AssertSamePlace(byte[] before, byte[] after, params string[] gone)
    {
        List<(string Text, PdfRectangle Bounds)> a = RedactionSupport.Words(before);
        List<(string Text, PdfRectangle Bounds)> z = RedactionSupport.Words(after);
        foreach ((string text, PdfRectangle bounds) in a)
        {
            if (gone.Any(g => text.Contains(g, StringComparison.Ordinal)))
            {
                Assert.DoesNotContain(z, w => w.Text == text);
                continue;
            }

            (string Text, PdfRectangle Bounds) match = Assert.Single(z, w => w.Text == text);
            Assert.True(Math.Abs(match.Bounds.Left - bounds.Left) < 0.01 && Math.Abs(match.Bounds.Bottom - bounds.Bottom) < 0.01, $"'{text}' moved from {bounds} to {match.Bounds}");
        }
    }

    [Fact]
    public void ARedactedQuoteLineKeepsTheOtherTextWhereItWas()
    {
        byte[] pdf = LinesPage();
        byte[] after = RedactionSupport.Redact(pdf, [Around(pdf, "GAMMASECRET")]);
        AssertSamePlace(pdf, after, "GAMMASECRET");
        Assert.Contains(RedactionSupport.Words(after), w => w.Text == "zeta3");
        Assert.Contains(RedactionSupport.Words(after), w => w.Text == "zeta4");
        Contents(after).ForEach(AssertNoGluedTokens);
    }

    [Fact]
    public void ARedactedDoubleQuoteLineKeepsTheLinesAfterIt()
    {
        byte[] pdf = LinesPage();
        byte[] after = RedactionSupport.Redact(pdf, [Around(pdf, "DELTASECRET")]);
        AssertSamePlace(pdf, after, "DELTASECRET");
        Assert.Contains(RedactionSupport.Words(after), w => w.Text == "zeta4");
        Assert.Contains(RedactionSupport.Words(after), w => w.Text == "zeta5");
        Contents(after).ForEach(AssertNoGluedTokens);
    }

    [Fact]
    public void SeveralRegionsInOneCallKeepEverythingElseInPlace()
    {
        byte[] pdf = LinesPage();
        byte[] after = RedactionSupport.Redact(pdf, [Around(pdf, "ALPHASECRET"), Around(pdf, "BETASECRET"), Around(pdf, "GAMMASECRET"), Around(pdf, "DELTASECRET")]);
        AssertSamePlace(pdf, after, "ALPHASECRET", "BETASECRET", "GAMMASECRET", "DELTASECRET");
        Contents(after).ForEach(AssertNoGluedTokens);
    }

    [Fact]
    public void ClipOutKeepsTheColourOfThePathItKeeps()
    {
        byte[] pdf = RedactionSupport.Page("1 0 0 rg 20 200 40 40 re f\n0 0.6 0 rg 100 200 40 40 re f\n");
        byte[] after = RedactionSupport.Redact(pdf, [new PdfRedactionRegion(0, new PdfRectangle(40, 190, 80, 250))], new PdfRedactionOptions { VectorMode = PdfRedactionVectorMode.ClipOut });
        Contents(after).ForEach(AssertNoGluedTokens);

        string list = RedactionSupport.DisplayList(after);
        // The kept path is still red, the other rectangle still green; nothing fell back to the default black.
        Assert.Contains("fill=rgb(1 0 0)", list);
        Assert.Contains("fill=rgb(0 0.6 0)", list);
        Assert.DoesNotContain("fill=gray(0)", list);
    }

    [Fact]
    public void EveryRewriteTheRedactorMakesIsFreeOfGluedTokens()
    {
        string[] contents =
        [
            "1 0 0 rg 20 20 160 160 re f",
            "q 1 0 0 RG 2 w 20 20 m 180 180 l S Q",
            "0.5 g 20 20 160 160 re B",
            "BT /F1 12 Tf 14 TL 20 100 Td (one secret) ' (two secret) ' 3 1 (three secret) \" ET",
            "/OC /P1 BDC BT /F1 12 Tf 20 100 Td (marked secret) Tj ET EMC",
            "q 0 0 1 rg 20 20 160 160 re W n 30 30 100 100 re f Q",
        ];
        foreach (string c in contents)
        {
            byte[] pdf = RedactionSupport.Page(c);
            foreach (PdfRedactionVectorMode mode in Enum.GetValues<PdfRedactionVectorMode>())
            {
                byte[] after = RedactionSupport.Redact(pdf, [new PdfRedactionRegion(0, new PdfRectangle(30, 30, 90, 110))], new PdfRedactionOptions { VectorMode = mode });
                Contents(after).ForEach(AssertNoGluedTokens);
            }
        }
    }

    // ---- fail closed ----

    private static byte[] UnreadablePage()
    {
        var b = new PdfBuilder();
        b.Obj(1, "<< /Type /Catalog /Pages 2 0 R >>");
        b.Obj(2, "<< /Type /Pages /Kids [5 0 R 6 0 R] /Count 2 >>");
        b.Obj(4, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        b.Obj(5, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 400] /Contents 8 0 R /Resources << /Font << /F1 4 0 R >> >> >>");
        b.Obj(6, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 400] /Contents 7 0 R /Resources << /Font << /F1 4 0 R >> >> >>");
        b.Stream(7, "/Filter /FlateDecode", Encoding.Latin1.GetBytes("this is not flate data at all"));
        b.Stream(8, string.Empty, Encoding.Latin1.GetBytes("BT /F1 10 Tf 20 330 Td (alpha ALPHASECRET zeta1) Tj ET\nBT /F1 10 Tf 20 300 Td (beta BETASECRET zeta2) Tj ET\n"));
        long x = b.XrefTable(9);
        b.Trailer("/Size 9 /Root 1 0 R", x);
        return b.ToArray();
    }

    [Fact]
    public void AnUndecodablePageStopsTheCallAndChangesNothing()
    {
        byte[] pdf = UnreadablePage();
        using PdfDocument d = RedactionSupport.Edit(pdf);
        PdfRectangle r0 = RedactionSupport.WordRect(pdf, "ALPHASECRET");
        PdfRedactionException e = Assert.Throws<PdfRedactionException>(() => d.Redact([new PdfRedactionRegion(0, r0), new PdfRedactionRegion(1, new PdfRectangle(0, 0, 100, 100))]));
        Assert.Equal(1, e.PageIndex);
        Assert.False(d.IsRedacted);

        // Nothing was changed: the first page still has its text, and the bad stream is still what it was.
        byte[] saved = RedactionSupport.Save(d);
        Assert.Contains("ALPHASECRET", RedactionSupport.Words(saved).Select(w => w.Text));
        PdfStream bad = d.Pages[1].ContentStreams.Single();
        Assert.Equal("this is not flate data at all", Encoding.Latin1.GetString(bad.GetRawBytes().Span));

        // A later call that touches only the good page works on the same document.
        d.Redact([new PdfRedactionRegion(0, r0)]);
        Assert.True(d.IsRedacted);
        byte[] after = RedactionSupport.Save(d);
        List<string> words = [.. RedactionSupport.Words(after).Select(w => w.Text)];
        Assert.DoesNotContain("ALPHASECRET", words);
        Assert.Contains("BETASECRET", words);
    }

    [Fact]
    public void AnUndecodablePageThatHasNoRegionIsLeftAlone()
    {
        byte[] pdf = UnreadablePage();
        using PdfDocument d = RedactionSupport.Edit(pdf);
        d.Redact([new PdfRedactionRegion(0, RedactionSupport.WordRect(pdf, "ALPHASECRET"))]);
        Assert.True(d.IsRedacted);
    }

    // ---- IsRedacted ----

    [Fact]
    public void ApplyingNoRedactAnnotationsLeavesTheDocumentNotRedacted()
    {
        using PdfDocument d = RedactionSupport.Edit(LinesPage());
        PdfRedactionResult r = d.ApplyRedactAnnotations();
        Assert.Equal(0, r.RedactAnnotationsApplied);
        Assert.False(d.IsRedacted);

        d.Redact([]);
        Assert.False(d.IsRedacted);
    }
}

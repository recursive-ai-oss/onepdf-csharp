using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace OnePdf.Tests.Signatures;

/// <summary>Updates that make a viewer redraw or cover what was signed, so they must not leave the signature valid.</summary>
public class RedrawAndStackTests
{
    private const string Helvetica = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>";

    private static readonly TestPki Pki = TestPki.Shared;

    private static string Stream(string data, string extra = "") => $"<< /Length {data.Length}{extra} >>\nstream\n{data}\nendstream";

    private static string Appearance(string data, string font = Helvetica) =>
        Stream(data, $" /Type /XObject /Subtype /Form /BBox [0 0 220 30] /Resources << /Font << /F1 {font} >> >>");

    private static string Page(string annots) =>
        $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources << /Font << /F1 {Helvetica} >> >> /Annots [{annots}] >>";

    private static string Form(string fields, string extra = "") =>
        $"<< /Fields [{fields}] /SigFlags 3 /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv {Helvetica} >> >>{extra} >>";

    private static byte[] Signed(int level, params (int Number, string Body)[] objects) => SignedPdf.SignWith(
        SignedPdf.BaseFile(new SignedPdf.Options { TextFields = false, CertifyLevel = level > 0 ? level : null, ExtraObjects = objects.ToDictionary(static o => o.Number, static o => o.Body) }, out _),
        Pki.RsaSigner, new CmsSpec { Cades = false });

    private static byte[] Update(byte[] file, params (int Number, string Body)[] objects) =>
        SignedPdf.Append(file, objects.ToDictionary(static o => o.Number, static o => o.Body), Math.Max(1000, objects.Max(static o => o.Number) + 1));

    private static void NeverValid(string name, byte[] signed, byte[] updated)
    {
        if (Environment.GetEnvironmentVariable("ONEPDF_CASE_DUMP") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, name + ".signed.pdf"), signed);
            File.WriteAllBytes(Path.Combine(folder, name + ".updated.pdf"), updated);
            File.WriteAllBytes(Path.Combine(folder, "test-root.cer"), Pki.RootAnchor.RawData);
        }

        Assert.True(SignedPdf.VerifyOne(signed).IsValid);
        PdfSignatureVerification v = SignedPdf.VerifyOne(updated);
        Assert.Equal(PdfCheckStatus.Valid, v.SignatureCheck);
        Assert.True(!v.IsValid, $"{name}: reported valid, {v.Coverage}, [{string.Join("; ", v.Changes.Select(static c => $"{c.ObjectNumber} {c.Description}"))}]");
    }

    private static string Widget(string entries, string rect = "[40 100 260 130]", int flags = 4) =>
        $"<< /Type /Annot /Subtype /Widget /T (Amount) /Rect {rect} /P 3 0 R /F {flags} /DA (/Helv 18 Tf 0 g) {entries} >>";

    // The widget stands on the page but not in /Fields; its signed appearance differs from its value.
    [Fact]
    public void RedrawOfAFieldThatIsOnlyOnThePage()
    {
        byte[] signed = Signed(0, (3, Page("4 0 R 30 0 R")), (5, Form("4 0 R")),
            (30, Widget("/FT /Tx /V (Pay 900) /AP << /N 31 0 R >>")), (31, Appearance("BT /F1 18 Tf 2 8 Td (Pay 100) Tj ET")));
        NeverValid("redraw-page-only", signed, Update(signed, (5, Form("4 0 R", " /NeedAppearances true"))));
    }

    // Certified without any /AcroForm; the update brings one.
    [Fact]
    public void RedrawRequestedByAFormThatIsNew()
    {
        const string catalog = "<< /Type /Catalog /Pages 2 0 R /Perms << /DocMDP 6 0 R >>";
        byte[] signed = Signed(2, (1, catalog + " >>"), (3, Page("30 0 R")),
            (30, Widget("/FT /Tx /V (Pay 900) /AP << /N 31 0 R >>")), (31, Appearance("BT /F1 18 Tf 2 8 Td (Pay 100) Tj ET")));
        NeverValid("redraw-new-form", signed, Update(signed, (1, catalog + " /AcroForm 40 0 R >>"),
            (40, $"<< /Fields [] /NeedAppearances true /DR << /Font << /Helv {Helvetica} >> >> >>")));
    }

    // The signed appearance holds exactly the bytes of the value, and still does not show what a redraw shows.
    [Theory]
    [InlineData("clipped")]
    [InlineData("remapped")]
    [InlineData("option")]
    [InlineData("white-default")]
    public void RedrawThatShowsSomethingElse(string name)
    {
        (string widget, string appearance) = name switch
        {
            // "Pay 10" shows; the last "00" lies in an empty clip.
            "clipped" => ("/FT /Tx /V (Pay 1000)", Appearance("BT /F1 18 Tf 2 8 Td (Pay 10) Tj ET q 0 0 0 0 re W n BT /F1 18 Tf 80 8 Td (00) Tj ET Q")),
            "remapped" => ("/FT /Tx /V (Pay 900)", Appearance("BT /F1 18 Tf 2 8 Td (Pay 900) Tj ET",
                "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding << /Type /Encoding /Differences [57 /one] >> >>")),
            // A combo box draws the display text of the chosen option, not the export value.
            "option" => ("/FT /Ch /Ff 131072 /V (Pay 100) /Opt [[(Pay 100) (Pay 900)]]", Appearance("BT /F1 18 Tf 2 8 Td (Pay 100) Tj ET")),
            _ => ("/FT /Tx /V (Pay 100) /DA (/Helv 18 Tf 1 g)", Appearance("BT /F1 18 Tf 2 8 Td (Pay 100) Tj ET")),
        };
        string body = Widget(widget + " /AP << /N 31 0 R >>");
        if (name == "white-default")
        {
            body = body.Replace("/DA (/Helv 18 Tf 0 g) ", string.Empty, StringComparison.Ordinal);
        }

        byte[] signed = Signed(0, (3, Page("4 0 R 30 0 R")), (5, Form("4 0 R 30 0 R")), (30, body), (31, appearance));
        NeverValid("redraw-" + name, signed, Update(signed, (5, Form("4 0 R 30 0 R", " /NeedAppearances true"))));
    }

    // NoZoom and NoRotate: the widget is drawn although its rectangle has no area.
    [Theory]
    [InlineData("text")]
    [InlineData("unsigned-signature-field")]
    public void FieldWithoutAreaThatIsStillDrawn(string name)
    {
        string entries = name == "text" ? "/FT /Tx /V (Pay 100) /AP << /N 31 0 R >>" : "/FT /Sig";
        string changed = name == "text" ? "/FT /Tx /V (Pay 900) /AP << /N 32 0 R >>" : "/FT /Sig /AP << /N 32 0 R >>";
        byte[] signed = Signed(0, (3, Page("4 0 R 30 0 R")), (5, Form("4 0 R 30 0 R")),
            (30, Widget(entries, "[100 100 100 100]", 28)), (31, Appearance("BT /F1 18 Tf 2 8 Td (Pay 100) Tj ET")));
        NeverValid("no-area-fill-" + name, signed, Update(signed,
            (30, Widget(changed, "[100 100 100 100]", 28)), (32, Appearance("BT /F1 18 Tf 2 8 Td (Pay 900) Tj ET"))));
    }

    // No value, but the page showed one.
    [Fact]
    public void FillOfAFieldWithoutValueWhoseAppearanceShowsText()
    {
        byte[] signed = Signed(0, (3, Page("4 0 R 30 0 R")), (5, Form("4 0 R 30 0 R")),
            (30, Widget("/FT /Tx /AP << /N 31 0 R >>")), (31, Appearance("BT /F1 18 Tf 2 8 Td (Pay 100) Tj ET")));
        NeverValid("fill-over-shown-text", signed, Update(signed,
            (30, Widget("/FT /Tx /V (Pay 900) /AP << /N 32 0 R >>")), (32, Appearance("BT /F1 18 Tf 2 8 Td (Pay 900) Tj ET"))));
    }

    private static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private static string Highlight(string rect, string quads, string extra) =>
        $"<< /Type /Annot /Subtype /Highlight /Rect [{rect}] /QuadPoints [{quads}] /F 4 /P 3 0 R {extra} >>";

    private static string Quad(double l, double b, double r, double t) => $"{N(l)} {N(t)} {N(r)} {N(t)} {N(l)} {N(b)} {N(r)} {N(b)}";

    private static byte[] WithHighlights(byte[] signed, List<string> bodies, string already = "4 0 R")
    {
        var objects = new List<(int, string)>
        {
            (3, Page(already + " " + string.Join(" ", Enumerable.Range(100, bodies.Count).Select(static n => $"{n} 0 R")))),
        };
        objects.AddRange(bodies.Select(static (b, i) => (100 + i, b)));
        return Update(signed, [.. objects]);
    }

    // The signed page reads "Hello signed" in 12 point Helvetica at (20, 200).
    [Theory]
    [InlineData("quads-outside-rect")]
    [InlineData("black-with-opacity")]
    [InlineData("black-negative-opacity")]
    [InlineData("black-zero-opacity")]
    [InlineData("tall-thin")]
    public void HighlightWithoutAppearanceThatCoversText(string name)
    {
        byte[] signed = Signed(0);
        const string text = "18 196 100 214";
        List<string> bodies = name switch
        {
            // A viewer that finds the quadrilaterals outside /Rect draws the rectangle: twelve layers in one place.
            "quads-outside-rect" => [.. Enumerable.Range(0, 12).Select(static i => Highlight(text, Quad(10, 20 + (6 * i), 14, 24 + (6 * i)), "/C [0.6 0.6 0]"))],
            "black-with-opacity" => [Highlight(text, Quad(18, 196, 100, 214), "/C [0 0 0] /CA 0.4")],
            "black-negative-opacity" => [Highlight(text, Quad(18, 196, 100, 214), "/C [0 0 0] /CA -1")],
            "black-zero-opacity" => [Highlight(text, Quad(18, 196, 100, 214), "/C [0 0 0] /CA 0")],
            // Viewers round the ends of a highlight by a part of its height.
            _ => [.. Enumerable.Range(0, 40).Select(static i => Highlight("18 100 100 300", Quad(18 + (2 * i), 100, 20 + (2 * i), 300), "/C [0.6 0.6 0.6]"))],
        };
        NeverValid("highlight-" + name, signed, WithHighlights(signed, bodies));
    }

    // Quadrilaterals of 4 by 4 points on a grid of 2 never overlap by more than 2, and put four layers everywhere.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StackedHighlights(bool overASignedOne)
    {
        const string rect = "18 196 100 214";
        const string signedHighlight = "<< /Type /Annot /Subtype /Highlight /Rect [18 196 100 214] /QuadPoints [18 214 100 214 18 196 100 196] /F 4 /P 3 0 R /C [0.6 0.6 0.6] >>";
        byte[] signed = overASignedOne ? Signed(0, (3, Page("4 0 R 30 0 R")), (30, signedHighlight)) : Signed(0);
        var quads = new StringBuilder();
        for (int x = 18; x <= 96; x += 2)
        {
            for (int y = 196; y <= 210; y += 2)
            {
                quads.Append(Quad(x, y, x + 4, y + 4)).Append(' ');
            }
        }

        string body = overASignedOne
            ? Highlight(rect, Quad(18, 196, 100, 214), "/C [0.6 0.6 0.6]")
            : Highlight(rect, quads.ToString(), "/C [0.6 0.6 0.6]");
        NeverValid("highlight-stacked" + (overASignedOne ? "-on-signed" : string.Empty), signed,
            WithHighlights(signed, [body], overASignedOne ? "4 0 R 30 0 R" : "4 0 R"));
    }

    // The same grid, written by the library itself, with its appearance.
    [Fact]
    public void StackedHighlightsWithTheirAppearance()
    {
        byte[] signed = Signed(0);
        var quads = new List<PdfMarkupQuad>();
        for (int x = 18; x <= 96; x += 2)
        {
            for (int y = 196; y <= 210; y += 2)
            {
                quads.Add(PdfMarkupQuad.FromRectangle(new PdfRectangle(x, y, x + 4, y + 4)));
            }
        }

        using var doc = PdfDocument.Open(signed, new PdfOpenOptions { AllowEditing = true });
        doc.Pages[0].AddMarkupAnnotation(new PdfMarkupAnnotationOptions { Kind = PdfMarkupKind.Highlight, Color = [0.6, 0.6, 0.6], Quads = quads });
        using var ms = new MemoryStream();
        doc.SaveIncremental(ms);
        NeverValid("highlight-stacked-with-appearance", signed, ms.ToArray());
    }

    // A trusted later signature's appearance uses a resource called P; an unsigned update then changes that resource.
    [Theory]
    [InlineData("P")]
    [InlineData("V")]
    [InlineData("Parent")]
    public void ResourceOfALaterSignatureChangedAfterwards(string resource)
    {
        const string extra = " /Type /XObject /Subtype /Form /BBox [0 0 300 300]";
        byte[] signed = Signed(0);
        byte[] two = SignedPdf.Sign(
            SignedPdf.Append(signed, new Dictionary<int, string>
            {
                [3] = Page("4 0 R 14 0 R"),
                [5] = Form("4 0 R 14 0 R"),
                [14] = "<< /Type /Annot /Subtype /Widget /FT /Sig /T (Two) /Rect [0 0 300 300] /P 3 0 R /F 132 /V 15 0 R /AP << /N 16 0 R >> >>",
                [15] = $"<< /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /ByteRange [0 0000000000 0000000000 0000000000] /Contents <{new string('0', SignedPdf.ContentsBytes * 2)}> >>",
                [16] = Stream($"/{resource} Do", extra + $" /Resources << /XObject << /{resource} 17 0 R >> >>"),
                [17] = Stream("0 g 250 5 20 20 re f", extra),
            }, 18),
            digest => CmsKit.Build(digest(HashAlgorithmName.SHA256), Pki.EcSigner, [Pki.EcSigner, Pki.Intermediate], new CmsSpec { Scheme = SigScheme.Ecdsa }));
        Assert.True(SignedPdf.VerifyOne(two).IsValid);
        byte[] three = Update(two, (17, Stream("1 g 0 0 300 300 re f 0 g BT /F1 30 Tf 20 150 Td (PAY 900) Tj ET", extra + $" /Resources << /Font << /F1 {Helvetica} >> >>")));
        NeverValid("later-signature-resource-" + resource, signed, three);
    }

}

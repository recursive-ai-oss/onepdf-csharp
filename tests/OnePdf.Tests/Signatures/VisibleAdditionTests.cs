using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace OnePdf.Tests.Signatures;

/// <summary>Additions after signing that change what some viewer shows, so they must not leave the signature valid.</summary>
public class VisibleAdditionTests
{
    private const string Helvetica = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>";
    private const string Fields = "4 0 R 8 0 R 9 0 R 10 0 R";

    private static readonly TestPki Pki = TestPki.Shared;

    private static string Stream(string data, string extra = "") => $"<< /Length {data.Length}{extra} >>\nstream\n{data}\nendstream";

    private static byte[] Signed(int level, params (int Number, string Body)[] objects) => SignedPdf.SignWith(
        SignedPdf.BaseFile(new SignedPdf.Options { CertifyLevel = level > 0 ? level : null, ExtraObjects = objects.ToDictionary(static o => o.Number, static o => o.Body) }, out _),
        Pki.RsaSigner, new CmsSpec { Cades = false });

    private static byte[] Update(byte[] file, params (int Number, string Body)[] objects) =>
        SignedPdf.Append(file, objects.ToDictionary(static o => o.Number, static o => o.Body), Math.Max(100, objects.Max(static o => o.Number) + 1));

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

    private static byte[] Markup(byte[] file, PdfMarkupKind kind, IReadOnlyList<double> colour, PdfMarkupQuad[] quads, PdfRectangle? rect = null)
    {
        using var doc = PdfDocument.Open(file, new PdfOpenOptions { AllowEditing = true });
        doc.Pages[0].AddMarkupAnnotation(new PdfMarkupAnnotationOptions { Kind = kind, Color = colour, Quads = quads, Rectangle = rect });
        using var ms = new MemoryStream();
        doc.SaveIncremental(ms);
        return ms.ToArray();
    }

    // The signed page reads "-500" in 12 point Helvetica at (20, 200): the minus sign spans x 20.5 to 23.5, y 202.8 to 203.9.
    [Theory]
    [InlineData("white-strikeout-removes-minus")]
    [InlineData("white-caret-removes-minus")]
    [InlineData("upright-underline-makes-plus")]
    public void MarkupThatChangesWhatTheTextSays(string name)
    {
        byte[] signed = Signed(0, (7, Stream("BT /F1 12 Tf 20 200 Td (-500) Tj ET")));
        byte[] updated = name switch
        {
            "white-strikeout-removes-minus" => Markup(signed, PdfMarkupKind.StrikeOut, [1, 1, 1], [PdfMarkupQuad.FromRectangle(new PdfRectangle(19, 200.33, 24.5, 206.33))]),
            "white-caret-removes-minus" => Markup(signed, PdfMarkupKind.Caret, [1, 1, 1], [], new PdfRectangle(12, 202.4, 32, 222)),

            // The underline runs from the lower left to the lower right corner, here upwards. The second quadrilateral only widens
            // the appearance's box.
            _ => Markup(signed, PdfMarkupKind.Underline, [0, 0, 0],
                [new PdfMarkupQuad(16, 200.3, 16, 206.3, 22, 200.3, 22, 206.3), new PdfMarkupQuad(30, 156, 30.01, 156, 30, 150, 30.01, 150)]),
        };
        NeverValid(name, signed, updated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FontAddedUnderANameASignedFieldAlreadyUses(bool storedAppearance)
    {
        string appearance = storedAppearance ? " /AP << /N 41 0 R >>" : string.Empty;
        string Form(string fonts) =>
            $"<< /Fields [{Fields}] /SigFlags 3 /DA (/Helv 0 Tf 0 g){(storedAppearance ? " /NeedAppearances true" : string.Empty)} /DR << /Font << /Helv {Helvetica}{fonts} >> >> >>";
        byte[] signed = Signed(0,
            (5, Form(string.Empty)),
            (8, $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (Name) /Rect [10 100 200 130] /P 3 0 R /F 4 /V (Pay 100) /DA (/F9 18 Tf 0 g){appearance} >>"),
            (41, Stream("BT /F1 18 Tf 2 8 Td (Pay 100) Tj ET", $" /Type /XObject /Subtype /Form /BBox [0 0 190 30] /Resources << /Font << /F1 {Helvetica} >> >>")));
        byte[] updated = Update(signed, (5, Form(" /F9 50 0 R")),
            (50, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding << /Type /Encoding /Differences [49 /nine] >> >>"));
        NeverValid("new-default-font-" + (storedAppearance ? "redrawn" : "bare"), signed, updated);
    }

    // NoZoom and NoRotate (flags 8 and 16): a viewer draws the appearance at its own size at the point, whatever the rectangle's area.
    [Theory]
    [InlineData("widget", 0, "[100 100 100 100]")]
    [InlineData("widget", 2, "[100 100 100 100]")]
    [InlineData("widget", 3, "[100 50 100 150]")]
    [InlineData("stamp", 3, "[100 100 100 100]")]
    public void AnnotationWithoutAreaThatIsStillDrawn(string kind, int level, string rect)
    {
        byte[] signed = Signed(level);
        string what = kind == "widget" ? "/Subtype /Widget /FT /Tx /T (New)" : "/Subtype /Stamp";
        byte[] updated = Update(signed,
            (3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources << /Font << /F1 {Helvetica} >> >> /Annots [{Fields} 40 0 R] >>"),
            (5, $"<< /Fields [{Fields}{(kind == "widget" ? " 40 0 R" : string.Empty)}] /SigFlags 3 /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv {Helvetica} >> >> >>"),
            (40, $"<< /Type /Annot {what} /Rect {rect} /F 28 /AP << /N 41 0 R >> >>"),
            (41, Stream("BT /F1 30 Tf 5 40 Td (PAY 900) Tj ET", $" /Type /XObject /Subtype /Form /BBox [0 0 220 80] /Resources << /Font << /F1 {Helvetica} >> >>")));
        NeverValid($"no-area-{kind}-level{level}", signed, updated);
    }
}

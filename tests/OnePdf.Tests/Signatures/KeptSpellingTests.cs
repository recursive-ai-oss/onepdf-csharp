using System.Text;
using static OnePdf.Tests.Signatures.SigningFixture;

namespace OnePdf.Tests.Signatures;

/// <summary>
/// A later update rewrites whole objects (the page, a form field). The numbers in them that did not change have to come out as the
/// signed file wrote them, or the earlier signature is reported as broken by an ordinary fill or a further signature. The first
/// signature here is made outside the library's writer, so the signed file really holds <c>612.00</c> and <c>576.0</c>.
/// </summary>
public class KeptSpellingTests
{
    private static byte[] SignedElsewhere(params (int Number, string Body)[] objects)
    {
        var options = new SignedPdf.Options { ExtraObjects = objects.ToDictionary(static o => o.Number, static o => o.Body) };
        byte[] file = SignedPdf.BaseFile(options, out _);
        return SignedPdf.SignWith(file, TestPki.Shared.RsaSigner, new CmsSpec());
    }

    private static (int, string) Page => (3,
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612.00 792.00] /CropBox [0.0 .0 612. +792] /Contents 7 0 R "
        + "/Resources << /Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >> >> /Annots [4 0 R 8 0 R 9 0 R 10 0 R] >>");

    [Fact]
    public void TextFillAfterSigningKeepsFieldPositionsAsWritten()
    {
        byte[] signed = SignedElsewhere(
            (9, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (Other) /Rect [36.0 700.00 576.0 0720] /P 3 0 R /F 4 /DA (/Helv 10 Tf 0 g) >>"));

        byte[] filled;
        using (PdfDocument doc = Editable(signed))
        {
            doc.Form!.SetValue("Other", "Ada");
            using var ms = new MemoryStream();
            doc.SaveIncremental(ms);
            filled = ms.ToArray();
        }

        Assert.Contains("[ 36.0 700.00 576.0 0720]", Encoding.Latin1.GetString(filled.AsSpan(signed.Length)));
        PdfSignatureVerification v = SignedPdf.VerifyOne(filled, Trust);
        Assert.True(v.IsValid, string.Join("; ", v.Changes.Select(static c => c.Description)));
        Assert.Equal(PdfSignatureCoverage.EarlierRevisionAllowedChanges, v.Coverage);
        Assert.Contains(v.Changes, static c => c.Category == PdfChangeCategory.FormFieldValue && c.Allowed);
    }

    [Fact]
    public void SecondSignatureAndTimestampKeepThePageBoxAsWritten()
    {
        byte[] one = SignedElsewhere(Page);
        Assert.True(SignedPdf.VerifyOne(one, Trust).IsValid);

        byte[] two;
        using (PdfDocument doc = Editable(one))
        {
            two = SignToBytes(doc, Credential(TestPki.Shared.EcSigner), new PdfSigningOptions { FieldName = "Second" });
        }

        byte[] three;
        using (PdfDocument doc = Editable(two))
        {
            using var ms = new MemoryStream();
            doc.AddDocumentTimestamp(ms, new TestTsa().Callback);
            three = ms.ToArray();
        }

        Assert.Contains("[ 0 0 612.00 792.00]", Encoding.Latin1.GetString(two.AsSpan(one.Length)));
        foreach (byte[] file in new[] { two, three })
        {
            using PdfDocument check = PdfDocument.Open(file);
            PdfSignatureReport report = check.VerifySignatures(Trust);
            Assert.True(report.AllValid, WarningsOf(report));
            Assert.All(report.Signatures[0].Changes, static c => Assert.True(c.Allowed, c.Description));
        }
    }

    [Theory]
    [InlineData("/TU <6E616D65>")]
    [InlineData("/TU <feff0041>")]
    [InlineData("/TU (\\050a\\051)")]
    [InlineData("/TU (a(b)c)")]
    [InlineData("/TU (two\nlines)")]
    [InlineData("/TU <ABC>")]
    [InlineData("/TU <AB CD>")]
    [InlineData("/Kind /A#42")]
    [InlineData("/A#42 -0")]
    [InlineData("/PieceX null")]
    [InlineData("/PieceX << /Deep null /N#41 1 >>")]
    public void TextFillAfterSigningKeepsTheFieldAsWritten(string entry)
    {
        byte[] signed = SignedElsewhere(
            (9, "<< /Type /Annot /Subtype /Widget /FT /Tx /T (Other) /Rect [10 130 100 150] /P 3 0 R /F 4 /DA (/Helv 10 Tf 0 g) " + entry + " >>"));
        Assert.True(SignedPdf.VerifyOne(signed, Trust).IsValid);

        byte[] filled;
        using (PdfDocument doc = Editable(signed))
        {
            doc.Form!.SetValue("Other", "Ada");
            using var ms = new MemoryStream();
            doc.SaveIncremental(ms);
            filled = ms.ToArray();
        }

        PdfSignatureVerification v = SignedPdf.VerifyOne(filled, Trust);
        Assert.True(v.IsValid, string.Join("; ", v.Changes.Select(static c => c.Description)));
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace OnePdf.Tests.Signatures;

/// <summary>
/// An update that writes a signed object again with a number spelled with hundreds of leading zeros. The value is the same when
/// read in full, but some viewers read only the first 255 or so characters of a number, so what they show changes.
/// </summary>
public class LongNumberTests
{
    private const string Helvetica = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>";

    private static readonly TestPki Pki = TestPki.Shared;

    private static readonly string Zeros = new('0', 300);

    private static string Stream(string data) => $"<< /Length {data.Length} >>\nstream\n{data}\nendstream";

    private static string Page(string box) =>
        $"<< /Type /Page /Parent 2 0 R /MediaBox {box} /Contents 30 0 R /Resources << /Font << /F1 {Helvetica} >> /ExtGState << /G 31 0 R /H 32 0 R >> >> >>";

    private static byte[] Signed() => SignedPdf.SignWith(
        SignedPdf.BaseFile(new SignedPdf.Options
        {
            TextFields = false,
            ExtraObjects = new Dictionary<int, string>
            {
                [3] = Page("[0 0 300 300]"),
                [30] = Stream("BT /F1 24 Tf 20 200 Td (I do ) Tj /G gs (NOT ) Tj /H gs (agree) Tj ET"),
                [31] = "<< /Type /ExtGState /ca 1 >>",
                [32] = "<< /Type /ExtGState /ca 1 >>",
            },
        }, out _),
        Pki.RsaSigner, new CmsSpec { Cades = false });

    private static void NeverValid(string name, byte[] signed, int number, string body)
    {
        byte[] updated = SignedPdf.Append(signed, new Dictionary<int, string> { [number] = body }, 1000);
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

    // Some viewers then draw the word "NOT" fully transparent.
    [Fact]
    public void AnOpacityRewrittenWithLeadingZeros() => NeverValid("long-opacity", Signed(), 31, $"<< /Type /ExtGState /ca {Zeros}1 >>");

    // Some viewers then read 2 for the width: only a sliver of the page is left.
    [Fact]
    public void APageBoxRewrittenWithLeadingZeros() => NeverValid("long-page-box", Signed(), 3, Page($"[0 0 {Zeros[..254]}300 300]"));
}

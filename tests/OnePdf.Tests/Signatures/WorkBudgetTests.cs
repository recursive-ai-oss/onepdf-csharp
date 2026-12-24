using System.IO.Compression;
using System.Text;

namespace OnePdf.Tests.Signatures;

/// <summary>Loading and decoding objects while revisions are compared is counted, and stops at a limit.</summary>
public class WorkBudgetTests
{
    private const int Members = 200;
    private const int Padding = 1 << 20;

    private static readonly TestPki Pki = TestPki.Shared;

    // A signed page that refers to many objects in one object stream of about a megabyte, then one more update.
    private static byte[] LargeObjectStream(bool sharedTail = false)
    {
        var header = new StringBuilder();
        var body = new StringBuilder();
        for (int i = 0; i < Members; i++)
        {
            header.Append(100 + i).Append(' ').Append(sharedTail ? i : body.Length).Append(' ');
            body.Append(sharedTail ? " " : "<< >> ");
        }

        // Shared tail: every member is the same integer, and telling it from a reference means looking past all the space.
        body.Append(sharedTail ? "1" : string.Empty).Append(' ', Padding);
        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(Encoding.Latin1.GetBytes(header.ToString() + body));
        }

        string data = Encoding.Latin1.GetString(packed.ToArray());
        string container = $"90 0 obj\n<< /Type /ObjStm /N {Members} /First {header.Length} /Filter /FlateDecode /Length {data.Length} >>\nstream\n{data}\nendstream\nendobj\n";
        string list = string.Join(' ', Enumerable.Range(100, Members).Select(static n => $"{n} 0 R"));
        byte[] file = SignedPdf.BaseFile(new SignedPdf.Options { ExtraObjects = new Dictionary<int, string> { [3] = $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Annots [4 0 R] /Extra [{list}] >>" } }, out _);

        // The stream and a cross-reference stream that lists its members, before signing.
        long at = file.Length + 1;
        long xref = at + container.Length;
        var rows = new StringBuilder();
        rows.Append($"01{at:X8}0000");
        for (int i = 0; i < Members; i++)
        {
            rows.Append($"02{90:X8}{i:X4}");
        }

        rows.Append($"01{xref:X8}0000");
        string tail = $"91 0 obj\n<< /Type /XRef /Size 400 /Root 1 0 R /Prev {SignedPdf.LastStartXref(file)} /W [1 4 2] /Index [90 1 100 {Members} 91 1] /Filter /ASCIIHexDecode /Length {rows.Length + 1} >>\nstream\n{rows}>\nendstream\nendobj\nstartxref\n{xref}\n%%EOF\n";
        byte[] signed = SignedPdf.SignWith([.. file, .. Encoding.Latin1.GetBytes("\n" + container + tail)], Pki.RsaSigner, new CmsSpec { Cades = false });
        return SignedPdf.Append(signed, new Dictionary<int, string> { [1] = "<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R /DSS 300 0 R >>", [300] = "<< >>" }, 400);
    }

    private static PdfSignatureVerification Verify(byte[] file, long cacheBytes, long? budget = null)
    {
        using var doc = PdfDocument.Open(file, new PdfOpenOptions { ObjectCacheBytes = cacheBytes });
        return doc.GetSignatures()[0].Verify(new PdfSignatureVerifyOptions { TrustAnchors = Pki.Trusting().TrustAnchors, WorkBudget = budget });
    }

    [Fact]
    public void AnObjectStreamOverTheCacheLimitIsNotLoadedForEveryMember()
    {
        byte[] file = LargeObjectStream();
        PdfSignatureVerification roomy = Verify(file, 64 << 20);
        PdfSignatureVerification small = Verify(file, 4096);
        Assert.True(roomy.IsValid, string.Join(" | ", roomy.Warnings));
        Assert.True(small.IsValid, string.Join(" | ", small.Warnings));
        Assert.InRange(small.WorkUsed, Padding, 12L * Padding);
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(Padding + 1000)]
    public void AtTheLimitTheResultIsUnknown(long budget)
    {
        PdfSignatureVerification v = Verify(LargeObjectStream(), 64 << 20, budget);
        Assert.Equal(PdfSignatureCoverage.Unknown, v.Coverage);
        Assert.False(v.IsValid);
        Assert.False(v.HasOnlyUncheckedVisibleContent);
        Assert.Empty(v.Changes);
        Assert.Contains(v.Warnings, static w => w.Contains("its limit for loading", StringComparison.Ordinal));
    }

    [Fact]
    public void ReadingAheadAndGoingBackIsCounted()
    {
        byte[] file = LargeObjectStream(sharedTail: true);
        Assert.InRange(Verify(file, 64 << 20).WorkUsed, (long)Members * Padding, long.MaxValue);

        PdfSignatureVerification v = Verify(file, 64 << 20, 20L * Padding);
        Assert.Equal(PdfSignatureCoverage.Unknown, v.Coverage);
        Assert.False(v.IsValid);
        Assert.InRange(v.WorkUsed, 20L * Padding, 23L * Padding); // it stops at the limit, not after the last member
        Assert.Contains(v.Warnings, static w => w.Contains("its limit for loading", StringComparison.Ordinal));
    }

    [Fact]
    public void CancellationIsSeenAfterALoad()
    {
        using var cancel = new CancellationTokenSource();
        using var meter = new OnePdf.Internal.WorkMeter(100, cancel.Token);
        OnePdf.Internal.WorkMeter.Charge(10);
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(static () => OnePdf.Internal.WorkMeter.Charge(10));
        Assert.Equal(20, meter.Used);
    }
}

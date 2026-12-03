using System.Security.Cryptography;
using System.Text;

namespace OnePdf.Tests.Signatures;

/// <summary>Time-stamp trust, the signer certificate's lifetime, indirect byte ranges and two-phase fill errors.</summary>
public class VerificationFixTests
{
    private static readonly TestPki Pki = TestPki.Shared;

    private static byte[] Signed(CmsSpec spec) =>
        SignedPdf.SignWith(SignedPdf.BaseFile(new SignedPdf.Options(), out _), Pki.RsaSigner, spec);

    [Fact]
    public void TimestampFromAnUntrustedAuthorityMakesTheSignatureInvalid()
    {
        PdfSignatureVerification v = SignedPdf.VerifyOne(Signed(new CmsSpec { Timestamp = true, TimestampAuthority = Pki.OtherTsa }), Pki.Trusting());
        Assert.Equal(PdfChainStatus.Trusted, v.Chain);
        Assert.NotNull(v.Timestamp);
        Assert.Equal(PdfCheckStatus.Valid, v.Timestamp.Imprint);
        Assert.Equal(PdfCheckStatus.Valid, v.Timestamp.Signature);
        Assert.Equal(PdfChainStatus.UntrustedRoot, v.Timestamp.Chain);
        Assert.False(v.Timestamp.IsValid);
        Assert.False(v.IsValid);
        // An untrusted time is not used as the validation time either.
        Assert.NotEqual(PdfValidationTimeSource.Timestamp, v.ValidationTimeSource);
    }

    [Fact]
    public void TimestampFromATrustedAuthorityStillValidates()
    {
        PdfSignatureVerification v = SignedPdf.VerifyOne(Signed(new CmsSpec { Timestamp = true }), Pki.Trusting());
        Assert.True(v.Timestamp!.IsValid);
        Assert.True(v.IsValid, string.Join("; ", v.Warnings));
    }

    [Fact]
    public void DocumentTimestampFromAnUntrustedAuthorityIsInvalid()
    {
        byte[] file = Signed(new CmsSpec());
        byte[] stamped = SignedPdf.AppendDocumentTimestamp(file, DateTimeOffset.UtcNow, null, Pki.OtherTsa);
        using var doc = PdfDocument.Open(stamped);
        PdfSignatureVerification ts = doc.GetSignatures()[1].Verify(Pki.Trusting());
        Assert.Equal(PdfChainStatus.UntrustedRoot, ts.Timestamp!.Chain);
        Assert.False(ts.Timestamp.IsValid);
        Assert.False(ts.IsValid);
    }

    [Fact]
    public void SignerCertificateOutlivesTheVerification()
    {
        PdfSignatureVerification v = SignedPdf.VerifyOne(Signed(new CmsSpec()), Pki.Trusting());
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Assert.NotNull(v.SignerCertificate);
        Assert.Contains("Rita RSA", v.SignerCertificate.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false), StringComparison.Ordinal);
        Assert.True(v.SignerCertificate.RawData.AsSpan().SequenceEqual(Pki.RsaSigner.RawData));
        Assert.True(v.ChainElements.Count > 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IndirectByteRangeIsMalformed(bool targetExists)
    {
        byte[] file = Signed(new CmsSpec());
        string t = Encoding.Latin1.GetString(file);
        int at = t.LastIndexOf("/ByteRange ", StringComparison.Ordinal) + "/ByteRange ".Length;
        int end = t.IndexOf(']', at) + 1;
        byte[] copy = (byte[])file.Clone();
        Encoding.Latin1.GetBytes("99 0 R".PadRight(end - at)).CopyTo(copy, at);
        if (targetExists)
        {
            string range = t.Substring(at, end - at).TrimEnd();
            copy = SignedPdf.Append(copy, new Dictionary<int, string> { [99] = range }, 100);
        }

        PdfSignatureVerification v = SignedPdf.VerifyOne(copy, Pki.Trusting());
        Assert.Equal(PdfByteRangeStatus.Malformed, v.ByteRange);
        Assert.False(v.IsValid);
    }

    [Fact]
    public void FillWithOffsetsThatAreNotTheHoleIsBadHole()
    {
        using PdfDocument doc = SigningFixture.Editable(SigningFixture.UnsignedPdf());
        using var ms = new MemoryStream();
        PdfSignaturePlaceholder p = doc.AddSignaturePlaceholder(ms, null, 4096);
        byte[] before = ms.ToArray();
        byte[] cms = [0x30, 0x03, 0x02, 0x01, 0x01];
        foreach ((long s, long e) in new[] { (p.HoleStart + 3, p.HoleEnd), (p.HoleStart + 2, p.HoleEnd), (p.HoleStart, p.HoleEnd - 1), (p.HoleStart + 10, p.HoleEnd - 10) })
        {
            var ex = Assert.Throws<PdfSigningException>(() => PdfSignatureHole.Fill(ms, s, e, cms));
            Assert.Equal(PdfSigningError.BadHole, ex.Reason);
        }

        Assert.True(before.AsSpan().SequenceEqual(ms.ToArray()));
    }
}

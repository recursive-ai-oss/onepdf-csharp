using System.Security.Cryptography;
using OnePdf.Security;
using static OnePdf.Tests.Signatures.SigningFixture;

namespace OnePdf.Tests.Signatures;

/// <summary>
/// Saving into a signed file needs no RSA or ECDSA: where the platform has none, the changes alone decide, so that what is allowed is
/// still written, what a certification or a lock forbids is still refused, and a lost result is still named.
/// </summary>
[Collection("PdfCryptoProvider")]
public class EarlierSignatureLockNoCryptoTests
{
    private const string IncludeName = "/Lock << /Type /SigFieldLock /Action /Include /Fields [(Name)] >>";

    [Theory]
    [InlineData("", 2, "fill-other", false, false, false)]
    [InlineData("", 2, "nothing", false, false, false)]
    [InlineData("", 2, "placeholder", false, false, false)]
    [InlineData("", 2, "timestamp", false, false, false)]
    [InlineData("", 1, "timestamp", false, false, false)]
    [InlineData("", 2, "rotate", false, true, true)]
    [InlineData("", 2, "markup", false, true, true)]
    [InlineData(IncludeName, null, "fill-other", false, false, false)]
    [InlineData(IncludeName, null, "fill-name", false, true, true)]
    [InlineData("", null, "fill-other", false, false, false)]
    [InlineData("", null, "rotate", false, false, true)]
    [InlineData("", 2, "fill-other", true, false, false)]
    [InlineData("", 2, "rotate", true, true, true)]
    public void TheChangesDecideWhereSignaturesCannotBeChecked(string lockEntry, int? certify, string action, bool timestamped, bool refused, bool lost)
    {
        byte[] signed = EarlierSignatureLockTests.Signed(lockEntry, certify);
        if (timestamped)
        {
            // A time-stamp added after the signature has to count as one although its value cannot be checked here.
            using var stamped = new MemoryStream();
            using (PdfDocument doc = Editable(signed))
            {
                doc.AddDocumentTimestamp(stamped, new TestTsa().Callback);
            }

            signed = stamped.ToArray();
        }

        PdfCryptoProvider before = PdfCryptoProvider.Current;
        PdfCryptoProvider.Current = new NoPublicKey();
        try
        {
            Assert.Throws<PdfCryptoUnavailableException>(() =>
            {
                using PdfDocument plain = PdfDocument.Open(signed);
                plain.VerifySignatures();
            });

            using var output = new MemoryStream();
            using (PdfDocument doc = Editable(signed))
            {
                if (refused)
                {
                    Assert.Throws<PdfSigningException>(() => EarlierSignatureLockTests.Do(doc, action, output, breaking: false));
                    Assert.Equal(0, output.Length);
                }
                else
                {
                    EarlierSignatureLockTests.Do(doc, action, output, breaking: false);
                    Assert.True(output.Length > signed.Length);
                    Assert.Equal(lost ? ["Sig1"] : [], doc.SignaturesAtRisk);
                }
            }

            if (refused)
            {
                using PdfDocument doc = Editable(signed);
                EarlierSignatureLockTests.Do(doc, action, output, breaking: true);
                Assert.Equal(lost ? ["Sig1"] : [], doc.SignaturesAtRisk);
            }
        }
        finally
        {
            PdfCryptoProvider.Current = before;
        }
    }

    // A platform with no X.509 and no public-key algorithms, like a browser: the base class refuses RSA and ECDSA.
    private sealed class NoPublicKey : PdfCryptoProvider
    {
        private readonly PdfCryptoProvider _inner = BclCryptoProvider.Instance;

        public override bool SupportsCertificates => false;

        public override byte[] ComputeHash(HashAlgorithmName algorithm, ReadOnlySpan<byte> data) => _inner.ComputeHash(algorithm, data);

        public override PdfIncrementalHash CreateIncrementalHash(HashAlgorithmName algorithm) => _inner.CreateIncrementalHash(algorithm);

        public override void FillRandom(Span<byte> destination) => _inner.FillRandom(destination);

        public override byte[] AesCbcEncrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> data) => _inner.AesCbcEncrypt(key, iv, data);

        public override byte[] AesCbcDecrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> data) => _inner.AesCbcDecrypt(key, iv, data);

        public override byte[] AesEcbEncrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data) => _inner.AesEcbEncrypt(key, data);

        public override byte[] AesEcbDecrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data) => _inner.AesEcbDecrypt(key, data);
    }
}

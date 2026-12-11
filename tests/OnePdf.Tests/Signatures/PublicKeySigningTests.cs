using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using OnePdf.Asn1;
using OnePdf.Internal;
using OnePdf.Security;

namespace OnePdf.Tests.Signatures;

/// <summary>
/// Signing from certificate bytes and verifying with a provider that has RSA and ECDSA but no runtime X.509, the situation of a
/// platform whose runtime aborts on any X.509 call. Each result is also checked by the runtime's own CMS reader.
/// </summary>
[Collection("PdfCryptoProvider")]
public sealed class PublicKeySigningTests
{
    private static TestPki Pki => TestPki.Shared;

    [Theory]
    [InlineData("rsa-pkcs1")]
    [InlineData("rsa-pss")]
    [InlineData("ec256")]
    [InlineData("ec384")]
    public void SignedFromPkcs8WithoutX509ItVerifiesWithoutX509AndWithTheRuntime(string id)
    {
        (X509Certificate2 cert, PdfRsaPadding padding) = SigningFixture.Key(id);
        byte[] pkcs8 = PrivateKey(cert);
        var provider = new NoX509Provider();
        byte[] signed = With(provider, () => Sign(PdfSigningCredential.FromPkcs8(cert.RawData, pkcs8, [Pki.Intermediate.RawData]),
            new PdfSigningOptions { RsaPadding = padding, Hash = id == "ec384" ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256 }));
        Assert.True(provider.Signs >= 1 && provider.Verifies >= 1, $"signs {provider.Signs}, verifies {provider.Verifies}");

        // Verified where the runtime has no X.509: integrity and signature valid, trust undecided with a typed status.
        PdfSignatureVerification v = With(new NoX509Provider(), () => VerifyOne(signed));
        Assert.Equal(PdfCheckStatus.Valid, v.Integrity);
        Assert.Equal(PdfCheckStatus.Valid, v.SignatureCheck);
        Assert.Equal(PdfCheckStatus.Valid, v.KeyUsage);
        Assert.Equal(PdfChainStatus.Unknown, v.Chain);
        Assert.Null(v.SignerCertificate);
        Assert.Equal(cert.RawData, v.SignerCertificateDer);
        Assert.Equal(cert.GetNameInfo(X509NameType.SimpleName, false), v.SignerName);

        // The default provider accepts it too, with a trusted chain, and so does the runtime's SignedCms.
        using PdfDocument check = PdfDocument.Open(signed);
        PdfSignatureReport report = check.VerifySignatures(SigningFixture.Trust);
        Assert.True(report.AllValid, string.Join("; ", report.Signatures.SelectMany(static s => s.Warnings)));
        AssertSignedCms(signed);
    }

    [Theory]
    [InlineData("rsa-pkcs1")]
    [InlineData("ec256")]
    public void SignedFromDerWithAnExternalSignerNeedsNoX509(string id)
    {
        (X509Certificate2 cert, PdfRsaPadding padding) = SigningFixture.Key(id);
        PdfExternalSigner signer = request =>
        {
            if (request.KeyType == PdfSigningKeyType.Rsa)
            {
                using RSA rsa = cert.GetRSAPrivateKey()!;
                return rsa.SignHash(request.Hash.ToArray(), request.HashAlgorithm, RSASignaturePadding.Pkcs1);
            }

            using ECDsa ec = cert.GetECDsaPrivateKey()!;
            return ec.SignHash(request.Hash.ToArray(), DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        };
        byte[] signed = With(new NoX509Provider(), () => Sign(PdfSigningCredential.FromDer(cert.RawData, signer, [Pki.Intermediate.RawData]), new PdfSigningOptions { RsaPadding = padding }));
        PdfSignatureVerification v = With(new NoX509Provider(), () => VerifyOne(signed));
        Assert.Equal(PdfCheckStatus.Valid, v.SignatureCheck);
        AssertSignedCms(signed);
    }

    [Fact]
    public void ASignatureFromTheCertificatePathVerifiesWithoutX509()
    {
        var sink = new MemoryStream();
        SigningFixture.Editable(SigningFixture.UnsignedPdf()).Sign(sink, SigningFixture.Credential(Pki.RsaSigner), new PdfSigningOptions { RsaPadding = PdfRsaPadding.Pss });
        byte[] signed = sink.ToArray();
        PdfSignatureVerification v = With(new NoX509Provider(), () => VerifyOne(signed));
        Assert.Equal(PdfCheckStatus.Valid, v.Integrity);
        Assert.Equal(PdfCheckStatus.Valid, v.SignatureCheck);
        Assert.Equal(PdfChainStatus.Unknown, v.Chain);
    }

    [Fact]
    public void ATimestampedSignatureAndADocumentTimestampVerifyWithoutX509()
    {
        var tsa = new SigningFixture.TestTsa();
        byte[] signed = With(new NoX509Provider(), () => Sign(PdfSigningCredential.FromPkcs8(Pki.RsaSigner.RawData, PrivateKey(Pki.RsaSigner), [Pki.Intermediate.RawData]),
            new PdfSigningOptions { Timestamp = tsa.Callback }));
        Assert.Equal(1, tsa.Calls);
        PdfSignatureVerification v = With(new NoX509Provider(), () => VerifyOne(signed));
        Assert.Equal(PdfCheckStatus.Valid, v.SignatureCheck);
        Assert.NotNull(v.Timestamp);
        Assert.Equal(PdfCheckStatus.Valid, v.Timestamp!.Imprint);
        Assert.Equal(PdfCheckStatus.Valid, v.Timestamp.Signature);
        Assert.False(v.IsValid);
        Assert.Equal(PdfChainStatus.Unknown, v.Timestamp.Chain);
        Assert.NotNull(v.Timestamp.CertificateDer);
        AssertSignedCms(signed);
    }

    [Fact]
    public void AlteredBytesAreRejectedWithoutX509()
    {
        byte[] signed = With(new NoX509Provider(), () => Sign(PdfSigningCredential.FromPkcs8(Pki.RsaSigner.RawData, PrivateKey(Pki.RsaSigner)), new PdfSigningOptions()));
        byte[] altered = (byte[])signed.Clone();
        int at = Array.IndexOf(altered, (byte)'w', 100);
        altered[at] ^= 1;
        PdfSignatureVerification v = With(new NoX509Provider(), () => VerifyOne(altered));
        Assert.Equal(PdfCheckStatus.Invalid, v.Integrity);
    }

    [Fact]
    public void AProviderWithoutPublicKeySupportGetsATypedError()
    {
        var none = new NoX509Provider { PublicKey = false };
        With(none, () =>
        {
            Assert.Throws<PdfCryptoUnavailableException>(() =>
                Sign(PdfSigningCredential.FromPkcs8(Pki.RsaSigner.RawData, PrivateKey(Pki.RsaSigner)), new PdfSigningOptions()));
            return 0;
        });
    }

    [Fact]
    public void ABadKeyFailsAsASigningError()
    {
        PdfSigningException e = With(new NoX509Provider(), () => Assert.Throws<PdfSigningException>(() =>
            Sign(PdfSigningCredential.FromPkcs8(Pki.RsaSigner.RawData, PrivateKey(Pki.EcSigner)), new PdfSigningOptions())));
        Assert.Equal(PdfSigningError.SignerFailed, e.Reason);
    }

    [Fact]
    public void CertificateBytesThatAreNotACertificateAreRefused()
    {
        Assert.Throws<ArgumentException>(() => PdfSigningCredential.FromPkcs8([1, 2, 3], [4, 5]));
        Assert.Throws<ArgumentException>(() => PdfSigningCredential.FromDer([0x30, 0x03, 0x02, 0x01, 0x00], static _ => []));
        Assert.Throws<ArgumentException>(() => PdfSigningCredential.FromPkcs8(Pki.RsaSigner.RawData, [1], [[1, 2]]));
    }

    [Fact]
    public void TheManagedCertificateReaderAgreesWithTheRuntime()
    {
        foreach (X509Certificate2 c in new[] { Pki.Root, Pki.Intermediate, Pki.RsaSigner, Pki.EcSigner, Pki.Ec384Signer, Pki.Tsa, Pki.ExpiredSigner, Pki.KeyEnciphermentSigner, Pki.ServerAuthSigner, Pki.EmailSigner })
        {
            Assert.True(ManagedCertificate.TryParse(c.RawData, out ManagedCertificate? m));
            Assert.Equal(c.GetNameInfo(X509NameType.SimpleName, false), m!.SimpleName);
            Assert.Equal(new DateTimeOffset(c.NotBefore.ToUniversalTime()).ToUnixTimeSeconds(), m.NotBefore.ToUnixTimeSeconds());
            Assert.Equal(new DateTimeOffset(c.NotAfter.ToUniversalTime()).ToUnixTimeSeconds(), m.NotAfter.ToUnixTimeSeconds());
            Assert.Equal(c.PublicKey.ExportSubjectPublicKeyInfo(), m.SubjectPublicKeyInfo);
            Assert.Equal(c.SubjectName.RawData, m.Subject.ToArray());
            Assert.Equal(c.IssuerName.RawData, m.Issuer.ToArray());
            using RSA? rsa = c.GetRSAPublicKey();
            using ECDsa? ec = c.GetECDsaPublicKey();
            Assert.Equal(rsa?.KeySize ?? ec!.KeySize, m.KeyBits);
            X509KeyUsageExtension? ku = c.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
            Assert.Equal(ku is null, m.KeyUsage is null);
            if (ku is not null)
            {
                Assert.Equal((ku.KeyUsages & X509KeyUsageFlags.DigitalSignature) != 0, (m.KeyUsage & 0x80) != 0);
            }

            X509EnhancedKeyUsageExtension? eku = c.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
            Assert.Equal(eku?.EnhancedKeyUsages.Cast<Oid>().Select(static o => o.Value!).Order().ToArray() ?? [], m.ExtendedKeyUsage?.Order().ToArray() ?? []);
        }
    }

    [Fact]
    public void TruncatedCertificatesAreRejectedNotThrown()
    {
        byte[] der = Pki.RsaSigner.RawData;
        for (int n = 0; n < der.Length; n += 7)
        {
            Assert.False(ManagedCertificate.TryParse(der.AsSpan(0, n).ToArray(), out _));
        }
    }

    [Fact]
    public void KeyUsageAndPurposeAreJudgedWithoutX509()
    {
        foreach ((X509Certificate2 c, bool allowed) in new[] { (Pki.RsaSigner, true), (Pki.KeyEnciphermentSigner, false), (Pki.ServerAuthSigner, false), (Pki.EmailSigner, true) })
        {
            Assert.True(ManagedCertificate.TryParse(c.RawData, out ManagedCertificate? m));
            Assert.Equal(allowed, m!.KeyUsageProblem() is null);
        }
    }

    private static void AssertSignedCms(byte[] signed)
    {
        using PdfDocument doc = PdfDocument.Open(signed);
        PdfSignature sig = doc.GetSignatures()[0];
        ByteRangeInfo br = sig.Range;
        byte[] content = [.. signed.AsSpan(0, (int)br.HoleStart), .. signed.AsSpan((int)br.SecondStart, (int)br.SecondLength)];
        var cms = new SignedCms(new ContentInfo(content), detached: true);
        cms.Decode(sig.Contents.ToArray());
        cms.CheckSignature(verifySignatureOnly: true);
    }

    private static byte[] PrivateKey(X509Certificate2 cert)
    {
        using RSA? rsa = cert.GetRSAPrivateKey();
        if (rsa is not null)
        {
            return rsa.ExportPkcs8PrivateKey();
        }

        using ECDsa ec = cert.GetECDsaPrivateKey()!;
        return ec.ExportPkcs8PrivateKey();
    }

    private static byte[] Sign(PdfSigningCredential credential, PdfSigningOptions options)
    {
        using var sink = new MemoryStream();
        SigningFixture.Editable(SigningFixture.UnsignedPdf()).Sign(sink, credential, options);
        return sink.ToArray();
    }

    private static PdfSignatureVerification VerifyOne(byte[] signed)
    {
        using PdfDocument doc = PdfDocument.Open(signed);
        return doc.GetSignatures()[0].Verify(SigningFixture.Trust);
    }

    private static T With<T>(PdfCryptoProvider p, Func<T> run)
    {
        PdfCryptoProvider before = PdfCryptoProvider.Current;
        PdfCryptoProvider.Current = p;
        try
        {
            return run();
        }
        finally
        {
            PdfCryptoProvider.Current = before;
        }
    }

    /// <summary>
    /// Plays a platform with no X.509: <see cref="PdfCryptoProvider.SupportsCertificates"/> is false, so any attempt to reach the runtime's
    /// certificate code is refused by OnePdf itself, and RSA/ECDSA come only through the four overridden methods.
    /// </summary>
    private sealed class NoX509Provider : PdfCryptoProvider
    {
        private readonly PdfCryptoProvider _inner = BclCryptoProvider.Instance;
        public int Signs, Verifies;
        public bool PublicKey = true;

        public override bool SupportsCertificates => false;

        public override bool SupportsPublicKeySignatures => PublicKey;

        public override bool RsaVerify(ReadOnlySpan<byte> spki, HashAlgorithmName hash, ReadOnlySpan<byte> data, ReadOnlySpan<byte> sig, PdfRsaPadding padding)
        {
            Verifies++;
            return BclPublicKey.RsaVerify(spki, hash, data, sig, padding);
        }

        public override bool EcdsaVerify(ReadOnlySpan<byte> spki, HashAlgorithmName hash, ReadOnlySpan<byte> data, ReadOnlySpan<byte> sig)
        {
            Verifies++;
            return BclPublicKey.EcdsaVerify(spki, hash, data, sig);
        }

        public override byte[] RsaSign(ReadOnlySpan<byte> pkcs8, HashAlgorithmName hash, ReadOnlySpan<byte> data, PdfRsaPadding padding)
        {
            Signs++;
            return BclPublicKey.RsaSign(pkcs8, hash, data, padding);
        }

        public override byte[] EcdsaSign(ReadOnlySpan<byte> pkcs8, HashAlgorithmName hash, ReadOnlySpan<byte> data)
        {
            Signs++;
            return BclPublicKey.EcdsaSign(pkcs8, hash, data);
        }

        public override byte[] ComputeHash(HashAlgorithmName a, ReadOnlySpan<byte> d) => _inner.ComputeHash(a, d);

        public override PdfIncrementalHash CreateIncrementalHash(HashAlgorithmName a) => _inner.CreateIncrementalHash(a);

        public override void FillRandom(Span<byte> d) => _inner.FillRandom(d);

        public override byte[] AesCbcEncrypt(ReadOnlySpan<byte> k, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> d) => _inner.AesCbcEncrypt(k, iv, d);

        public override byte[] AesCbcDecrypt(ReadOnlySpan<byte> k, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> d) => _inner.AesCbcDecrypt(k, iv, d);

        public override byte[] AesEcbEncrypt(ReadOnlySpan<byte> k, ReadOnlySpan<byte> d) => _inner.AesEcbEncrypt(k, d);

        public override byte[] AesEcbDecrypt(ReadOnlySpan<byte> k, ReadOnlySpan<byte> d) => _inner.AesEcbDecrypt(k, d);
    }
}

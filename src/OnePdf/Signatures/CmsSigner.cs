using OnePdf.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using OnePdf.Asn1;

namespace OnePdf.Internal;

/// <summary>
/// Makes the CMS for one signature: signed attributes, the signature value (from a local key or an external signer, always checked
/// with the certificate's public key before use) and the optional time-stamp token. It needs only BCL hashing, RSA and ECDSA.
/// </summary>
internal sealed class CmsSigner
{
    private readonly PdfSigningCredential _credential;
    private readonly int _keyBits;
    private readonly byte[] _certDer;
    private readonly byte[] _spki;
    private readonly IReadOnlyList<byte[]> _chainDer;

    private CmsSigner(PdfSigningCredential credential, ManagedCertificate cert, PdfSigningKeyType keyType, int keyBits, HashAlgorithmName hash, PdfRsaPadding padding, bool cades)
    {
        _credential = credential;
        _certDer = cert.Der;
        _spki = cert.SubjectPublicKeyInfo;
        _chainDer = credential.ChainDer;
        SimpleName = cert.SimpleName;
        KeyType = keyType;
        _keyBits = keyBits;
        Hash = hash;
        Padding = padding;
        Cades = cades;
    }

    public PdfSigningKeyType KeyType { get; }

    public HashAlgorithmName Hash { get; }

    public PdfRsaPadding Padding { get; }

    public bool Cades { get; }

    /// <summary>The certificate's subject name for the visible appearance and the signer name.</summary>
    public string SimpleName { get; }

    /// <summary>Checks the credential against the options before anything in the document is touched.</summary>
    public static CmsSigner Create(PdfSigningCredential credential, HashAlgorithmName hash, PdfRsaPadding padding, bool cades)
    {
        if (hash != HashAlgorithmName.SHA256 && hash != HashAlgorithmName.SHA384 && hash != HashAlgorithmName.SHA512)
        {
            throw new PdfSigningException(PdfSigningError.UnsupportedAlgorithm, "The digest must be SHA-256, SHA-384 or SHA-512.");
        }

        // A runtime certificate needs the runtime's X.509 support; certificate bytes need only the provider's RSA or ECDSA.
        bool runtimeCert = credential.DerBytes is null;
        if (runtimeCert)
        {
            PdfCryptoProvider.RequireCertificates();
        }

        PdfCryptoProvider.RequirePublicKey();
        if (runtimeCert)
        {
            // Certificate bytes can be accepted and only fail when read (macOS); find out now, before the document is touched.
            bool readable = Internal.SignatureVerifier.CertPool.IsUsable(credential.Certificate);
            foreach (X509Certificate2 c in credential.Chain)
            {
                readable &= Internal.SignatureVerifier.CertPool.IsUsable(c);
            }

            if (!readable)
            {
                throw new PdfSigningException(PdfSigningError.UnsupportedAlgorithm, "The signer certificate or a chain certificate is damaged and cannot be read.");
            }
        }

        if (!ManagedCertificate.TryParse(credential.CertificateDer, out ManagedCertificate? cert))
        {
            throw new PdfSigningException(PdfSigningError.UnsupportedAlgorithm, "The signer certificate cannot be read as an X.509 certificate.");
        }

        PdfSigningKeyType type;
        int bits = cert!.KeyBits;
        if (cert.IsRsa)
        {
            type = PdfSigningKeyType.Rsa;
        }
        else if (cert.IsEcdsa)
        {
            type = PdfSigningKeyType.Ecdsa;
            if (bits == 0 && runtimeCert)
            {
                using ECDsa? ec = credential.Certificate.GetECDsaPublicKey();
                bits = ec?.KeySize ?? 0;
            }

            if (bits == 0)
            {
                throw new PdfSigningException(PdfSigningError.UnsupportedAlgorithm, "The signer certificate's elliptic curve is not supported.");
            }
        }
        else
        {
            throw new PdfSigningException(PdfSigningError.UnsupportedAlgorithm, "Only RSA and ECDSA certificates can sign.");
        }

        if (credential.External is null && credential.PrivateKeyPkcs8 is null)
        {
            X509Certificate2 x = credential.Certificate;
            bool usable = false;
            try
            {
                if (x.HasPrivateKey && type == PdfSigningKeyType.Rsa)
                {
                    using RSA? key = x.GetRSAPrivateKey();
                    usable = key is not null;
                }
                else if (x.HasPrivateKey)
                {
                    using ECDsa? key = x.GetECDsaPrivateKey();
                    usable = key is not null;
                }
            }
            catch (CryptographicException)
            {
                usable = false;
            }

            if (!usable)
            {
                throw new PdfSigningException(PdfSigningError.NoPrivateKey, "The signer certificate has no private key available; supply a certificate with its key or an external signer.");
            }
        }

        return new CmsSigner(credential, cert, type, bits, hash, padding, cades);
    }

    /// <summary>A generous guess of the DER size of the CMS, so that the placeholder in <c>/Contents</c> fits it.</summary>
    public int EstimateBytes(bool withTimestamp)
    {
        long total = 1800;
        total += _certDer.Length;
        foreach (byte[] c in _chainDer)
        {
            total += c.Length;
        }

        total += KeyType == PdfSigningKeyType.Rsa ? (_keyBits + 7) / 8 : (2 * ((_keyBits + 7) / 8)) + 16;
        total += withTimestamp ? 8192 : 0;
        return (int)Math.Min(total, 1 << 22);
    }

    /// <summary>
    /// Builds the CMS over <paramref name="contentDigest"/> (the digest of the signed byte ranges in <see cref="Hash"/>).
    /// <paramref name="timestamp"/>, when given, is asked for a token over the signature value.
    /// </summary>
    public byte[] Build(byte[] contentDigest, DateTimeOffset signingTime, PdfTimestampCallback? timestamp, CancellationToken ct)
    {
        byte[] attrs = CmsWriter.SignedAttributes(contentDigest, _certDer, Cades, Cades ? null : signingTime);
        byte[] signature = SignAttributes(attrs);
        ct.ThrowIfCancellationRequested();
        byte[]? token = null;
        if (timestamp is not null)
        {
            token = RequestToken(timestamp, SignatureHash(signature), Hash);
        }

        byte[] algorithm = CmsWriter.SignatureAlgorithm(KeyType, Padding, Hash);
        return CmsWriter.SignedData(Hash, _certDer, _chainDer, attrs, algorithm, signature, token);
    }

    private byte[] SignatureHash(byte[] signature) => PdfCryptoProvider.Current.ComputeHash(Hash, signature);

    /// <summary>Gets a token for <paramref name="imprint"/> (computed with <paramref name="hash"/>) and checks it.</summary>
    public static byte[] RequestToken(PdfTimestampCallback callback, byte[] imprint, HashAlgorithmName hash)
    {
        byte[] nonce = new byte[8];
        PdfCryptoProvider.Current.FillRandom(nonce);
        nonce[0] &= 0x7F;
        nonce[0] |= 0x01;
        byte[] request = Rfc3161.BuildRequest(hash, imprint, nonce);
        byte[] response = callback(new PdfTimestampRequest(hash, imprint, nonce, request))
            ?? throw new PdfSigningException(PdfSigningError.TimestampRejected, "The time-stamp callback returned null.");
        if (!Rfc3161.TryExtractToken(response, hash, imprint, nonce, out byte[] token, out string error))
        {
            throw new PdfSigningException(PdfSigningError.TimestampRejected, error);
        }

        return token;
    }

    private byte[] SignAttributes(byte[] attributes)
    {
        try
        {
            byte[] signature;
            if (_credential.External is { } external)
            {
                byte[] digest = PdfCryptoProvider.Current.ComputeHash(Hash, attributes);
                byte[] raw = external(new PdfSignRequest(digest, Hash, KeyType, Padding))
                    ?? throw new PdfSigningException(PdfSigningError.SignerFailed, "The external signer returned null.");
                signature = KeyType == PdfSigningKeyType.Ecdsa ? EcdsaToDer(raw) : raw;
            }
            else if (_credential.PrivateKeyPkcs8 is { } pkcs8)
            {
                PdfCryptoProvider p = PdfCryptoProvider.Current;
                signature = KeyType == PdfSigningKeyType.Rsa ? p.RsaSign(pkcs8, Hash, attributes, Padding) : p.EcdsaSign(pkcs8, Hash, attributes);
            }
            else if (KeyType == PdfSigningKeyType.Rsa)
            {
                using RSA rsa = _credential.Certificate.GetRSAPrivateKey()!;
                signature = rsa.SignData(attributes, Hash, ToBcl(Padding));
            }
            else
            {
                using ECDsa ec = _credential.Certificate.GetECDsaPrivateKey()!;
                signature = ec.SignData(attributes, Hash, DSASignatureFormat.Rfc3279DerSequence);
            }

            if (!VerifyOwn(attributes, signature))
            {
                throw new PdfSigningException(PdfSigningError.SignerFailed, "The signature value does not verify with the signer certificate's public key.");
            }

            return signature;
        }
        catch (CryptographicException e)
        {
            throw new PdfSigningException(PdfSigningError.SignerFailed, "The signing key failed: " + e.Message, e);
        }
    }

    private bool VerifyOwn(byte[] attributes, byte[] signature)
    {
        PdfCryptoProvider p = PdfCryptoProvider.Current;
        return KeyType == PdfSigningKeyType.Rsa ? p.RsaVerify(_spki, Hash, attributes, signature, Padding) : p.EcdsaVerify(_spki, Hash, attributes, signature);
    }

    private static RSASignaturePadding ToBcl(PdfRsaPadding p) => p == PdfRsaPadding.Pss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1;

    // An external ECDSA signer may return the DER Ecdsa-Sig-Value or the IEEE P1363 pair r||s (as HSMs and PKCS#11 do).
    private byte[] EcdsaToDer(byte[] raw)
    {
        int coordinate = (_keyBits + 7) / 8;
        if (raw.Length == 2 * coordinate)
        {
            return DerWriter.Sequence(DerWriter.UnsignedInteger(raw.AsSpan(0, coordinate)), DerWriter.UnsignedInteger(raw.AsSpan(coordinate)));
        }

        return raw;
    }
}

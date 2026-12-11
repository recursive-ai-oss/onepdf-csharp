using System.Security.Cryptography;

namespace OnePdf.Security;

/// <summary>RSA and ECDSA through the runtime, on raw SubjectPublicKeyInfo and PKCS #8 keys.</summary>
internal static class BclPublicKey
{
    public static bool RsaVerify(ReadOnlySpan<byte> spki, HashAlgorithmName hash, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, PdfRsaPadding padding)
    {
        try
        {
            using RSA rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(spki, out _);
            return rsa.VerifyData(data, signature, hash, Padding(padding));
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    public static bool EcdsaVerify(ReadOnlySpan<byte> spki, HashAlgorithmName hash, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        try
        {
            using ECDsa ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(spki, out _);
            return ec.VerifyData(data, signature, hash, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Verifies against a digest that is already computed (a signature made without signed attributes).</summary>
    public static bool RsaVerifyDigest(ReadOnlySpan<byte> spki, HashAlgorithmName hash, ReadOnlySpan<byte> digest, ReadOnlySpan<byte> signature, PdfRsaPadding padding)
    {
        try
        {
            using RSA rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(spki, out _);
            return rsa.VerifyHash(digest, signature, hash, Padding(padding));
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    public static bool EcdsaVerifyDigest(ReadOnlySpan<byte> spki, ReadOnlySpan<byte> digest, ReadOnlySpan<byte> signature)
    {
        try
        {
            using ECDsa ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(spki, out _);
            return ec.VerifyHash(digest, signature, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    public static byte[] RsaSign(ReadOnlySpan<byte> pkcs8, HashAlgorithmName hash, ReadOnlySpan<byte> data, PdfRsaPadding padding)
    {
        using RSA rsa = RSA.Create();
        rsa.ImportPkcs8PrivateKey(pkcs8, out _);
        return rsa.SignData(data, hash, Padding(padding));
    }

    public static byte[] EcdsaSign(ReadOnlySpan<byte> pkcs8, HashAlgorithmName hash, ReadOnlySpan<byte> data)
    {
        using ECDsa ec = ECDsa.Create();
        ec.ImportPkcs8PrivateKey(pkcs8, out _);
        return ec.SignData(data, hash, DSASignatureFormat.Rfc3279DerSequence);
    }

    private static RSASignaturePadding Padding(PdfRsaPadding p) => p == PdfRsaPadding.Pss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1;
}

using System.Security.Cryptography;

namespace OnePdf.Security;

/// <summary>
/// The cryptography OnePdf uses where a security property depends on it: the standard security handler (hashes, random keys and
/// salts, AES) and the digests and nonces of signatures and time-stamp requests. The default provider uses the runtime's
/// <see cref="System.Security.Cryptography"/>. A platform whose runtime has no cryptography library (for example Android under
/// NativeAOT without the system TLS stack) sets <see cref="Current"/> once at start-up to a provider backed by its own API.
/// </summary>
/// <remarks>
/// Identifiers and keys that only need to be unique or stable (the trailer <c>/ID</c>, font subset tags, image de-duplication) do not
/// use a provider; they are computed in managed code on every platform. Members can be called from any thread, so an implementation
/// must be thread-safe. Inputs are never null; spans are only valid for the duration of the call. Implementations signal a failure with
/// <see cref="CryptographicException"/> and an operation they do not offer with <see cref="PdfCryptoUnavailableException"/>.
/// </remarks>
public abstract class PdfCryptoProvider
{
    private static PdfCryptoProvider? s_current;

    /// <summary>The provider in use. Setting it replaces it for every later operation in the process; set it before using OnePdf. The default uses the runtime's cryptography.</summary>
    /// <exception cref="ArgumentNullException">The value set is null.</exception>
    public static PdfCryptoProvider Current
    {
        get => Volatile.Read(ref s_current) ?? BclCryptoProvider.Instance;
        set => Volatile.Write(ref s_current, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>The digest of <paramref name="data"/>. <paramref name="algorithm"/> is SHA-1 (only to check old signatures), SHA-256, SHA-384 or SHA-512.</summary>
    /// <exception cref="PdfCryptoUnavailableException">The platform has no implementation.</exception>
    public abstract byte[] ComputeHash(HashAlgorithmName algorithm, ReadOnlySpan<byte> data);

    /// <summary>Starts a digest over data that arrives in pieces.</summary>
    /// <exception cref="PdfCryptoUnavailableException">The platform has no implementation.</exception>
    public abstract PdfIncrementalHash CreateIncrementalHash(HashAlgorithmName algorithm);

    /// <summary>Fills <paramref name="destination"/> with cryptographically strong random bytes (file keys, salts, initialization vectors, nonces).</summary>
    /// <exception cref="PdfCryptoUnavailableException">The platform has no implementation.</exception>
    public abstract void FillRandom(Span<byte> destination);

    /// <summary>AES in CBC mode without padding; the length of <paramref name="data"/> is a multiple of 16, the key 16 or 32 bytes, the IV 16 bytes.</summary>
    /// <exception cref="PdfCryptoUnavailableException">The platform has no implementation.</exception>
    public abstract byte[] AesCbcEncrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> data);

    /// <summary>The inverse of <see cref="AesCbcEncrypt"/>: AES-CBC decryption without padding removal.</summary>
    /// <exception cref="PdfCryptoUnavailableException">The platform has no implementation.</exception>
    public abstract byte[] AesCbcDecrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> data);

    /// <summary>AES in ECB mode without padding (the 16-byte <c>/Perms</c> block of revision 6); the key is 32 bytes.</summary>
    /// <exception cref="PdfCryptoUnavailableException">The platform has no implementation.</exception>
    public abstract byte[] AesEcbEncrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data);

    /// <summary>The inverse of <see cref="AesEcbEncrypt"/>.</summary>
    /// <exception cref="PdfCryptoUnavailableException">The platform has no implementation.</exception>
    public abstract byte[] AesEcbDecrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data);

    /// <summary>
    /// True when certificates, RSA and ECDSA (signing and checking signatures) work on this platform. Signing and verification
    /// throw <see cref="PdfCryptoUnavailableException"/> up front when it is false, instead of reaching the runtime's X.509 code.
    /// Apps on such a platform sign through the external-signer callback with <see cref="ComputeHash"/> digests.
    /// </summary>
    public virtual bool SupportsCertificates => true;

    internal static void RequireCertificates()
    {
        if (!Current.SupportsCertificates)
        {
            throw new PdfCryptoUnavailableException("This platform's runtime has no X.509 or public-key support, so signatures cannot be made or checked with certificates.");
        }
    }
}

/// <summary>A digest over data given in pieces, from <see cref="PdfCryptoProvider.CreateIncrementalHash"/>.</summary>
public abstract class PdfIncrementalHash : IDisposable
{
    /// <summary>Adds bytes to the digest.</summary>
    public abstract void Append(ReadOnlySpan<byte> data);

    /// <summary>The digest of everything appended since the start or the last call, after which the digest starts over.</summary>
    public abstract byte[] GetHashAndReset();

    /// <summary>Releases what the digest holds.</summary>
    public abstract void Dispose();
}

/// <summary>The platform has no implementation of a cryptographic operation OnePdf needs, and no <see cref="PdfCryptoProvider"/> that supplies one.</summary>
public sealed class PdfCryptoUnavailableException : NotSupportedException
{
    /// <summary>Creates the exception with the default message.</summary>
    public PdfCryptoUnavailableException()
        : base("This platform's runtime has no cryptography library. Set PdfCryptoProvider.Current to a provider backed by the platform's own API.")
    {
    }

    /// <summary>Creates the exception with <paramref name="message"/>.</summary>
    public PdfCryptoUnavailableException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with <paramref name="message"/> and the exception that caused it.</summary>
    public PdfCryptoUnavailableException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>The default provider: the runtime's cryptography, or a typed error where the runtime has none.</summary>
internal sealed class BclCryptoProvider : PdfCryptoProvider
{
    public static readonly BclCryptoProvider Instance = new();

    // The runtime's cryptography binds to the system OpenSSL, which an Android (linux-bionic) process does not have; calling it there
    // ends the process, so the check comes first. Android sets ANDROID_ROOT in every process. The browser runtime has hashes and a
    // random source but no AES, which is reported as it always was.
    private static readonly bool s_available =
        !OperatingSystem.IsAndroid() && !(OperatingSystem.IsLinux() && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANDROID_ROOT")));

    /// <summary>True when the runtime can run AES at all.</summary>
    public static bool AesAvailable => s_available && !OperatingSystem.IsBrowser();

    public override bool SupportsCertificates => s_available;

    private static void Require()
    {
        if (!s_available)
        {
            throw new PdfCryptoUnavailableException();
        }
    }

    private static void RequireAes()
    {
        Require();
        if (OperatingSystem.IsBrowser())
        {
            throw new PlatformNotSupportedException("AES is not available in the browser runtime.");
        }
    }

    public override byte[] ComputeHash(HashAlgorithmName algorithm, ReadOnlySpan<byte> data)
    {
        Require();
        return CryptographicOperations.HashData(algorithm, data);
    }

    public override PdfIncrementalHash CreateIncrementalHash(HashAlgorithmName algorithm)
    {
        Require();
        return new Hash(IncrementalHash.CreateHash(algorithm));
    }

    public override void FillRandom(Span<byte> destination)
    {
        Require();
        RandomNumberGenerator.Fill(destination);
    }

    public override byte[] AesCbcEncrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> data)
    {
        RequireAes();
        using Aes aes = NewAes(key);
        return aes.EncryptCbc(data, iv, PaddingMode.None);
    }

    public override byte[] AesCbcDecrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> data)
    {
        RequireAes();
        using Aes aes = NewAes(key);
        return aes.DecryptCbc(data, iv, PaddingMode.None);
    }

    public override byte[] AesEcbEncrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data)
    {
        RequireAes();
        using Aes aes = NewAes(key);
        return aes.EncryptEcb(data, PaddingMode.None);
    }

    public override byte[] AesEcbDecrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data)
    {
        RequireAes();
        using Aes aes = NewAes(key);
        return aes.DecryptEcb(data, PaddingMode.None);
    }

    // The key copy handed to the runtime is cleared once the runtime has taken its own.
    private static Aes NewAes(ReadOnlySpan<byte> key)
    {
        Aes aes = Aes.Create();
        byte[] copy = key.ToArray();
        try
        {
            aes.Key = copy;
        }
        catch
        {
            aes.Dispose();
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(copy);
        }

        return aes;
    }

    private sealed class Hash(IncrementalHash inner) : PdfIncrementalHash
    {
        public override void Append(ReadOnlySpan<byte> data) => inner.AppendData(data);

        public override byte[] GetHashAndReset() => inner.GetHashAndReset();

        public override void Dispose() => inner.Dispose();
    }
}

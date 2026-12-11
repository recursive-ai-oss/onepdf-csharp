# Cryptography

OnePdf separates values that only need to be unique or stable from operations that a security property rests on.

## Managed, on every platform

These never call the runtime's cryptography library, so they work where it is missing (for example an Android process under NativeAOT, where the first `System.Security.Cryptography` call ends the process):

- the trailer `/ID` (unique bytes from `Guid.NewGuid`; content-derived values use a managed SHA-256, FIPS 180-4),
- font subset tags, image de-duplication keys, PDF/A conversion and redaction bookkeeping,
- MD5 and RC4 of the standard security handler, revisions 2 to 4 (RFC 1321).

Files saved with a fixed `PdfSaveOptions.DocumentId` or derived identifiers are byte-identical to earlier versions.

## `PdfCryptoProvider`

Everything else goes through `PdfCryptoProvider.Current`: SHA-1/256/384/512, random keys, salts, IVs and nonces, AES-CBC and AES-ECB (revision 4 and 6 encryption and decryption), and the digests of signatures, verification and time-stamp requests. The default uses the runtime. On a platform without it, set a provider once at start-up:

```csharp
PdfCryptoProvider.Current = new MyPlatformCrypto(); // derives from PdfCryptoProvider
```

With no provider on such a platform the operation throws `PdfCryptoUnavailableException` (a `NotSupportedException`); opening an AES document reports `SecurityUnsupportedException`. Signing and signature checks use X.509 and RSA/ECDSA types of the runtime; a provider whose `SupportsCertificates` is false makes `Sign` and `VerifySignatures` throw `PdfCryptoUnavailableException` up front. Such an app signs through `PdfSigningCredential.FromExternalSigner` on a platform where certificates can be created.

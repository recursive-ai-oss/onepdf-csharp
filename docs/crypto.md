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

With no provider on such a platform the operation throws `PdfCryptoUnavailableException` (a `NotSupportedException`); opening an AES document reports `SecurityUnsupportedException`. Signing with an `X509Certificate2`, and chain building, need the runtime's X.509 (`SupportsCertificates`). Signing from certificate bytes and checking signatures need only RSA and ECDSA, which a provider supplies, as follows.

## Signing and verifying without the runtime's X.509

A provider for a platform with no X.509 (`SupportsCertificates` false) overrides four methods and `SupportsPublicKeySignatures`:

```csharp
public override bool SupportsCertificates => false;
public override bool SupportsPublicKeySignatures => true;
public override bool RsaVerify(ReadOnlySpan<byte> spki, HashAlgorithmName hash, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, PdfRsaPadding padding);
public override bool EcdsaVerify(ReadOnlySpan<byte> spki, HashAlgorithmName hash, ReadOnlySpan<byte> data, ReadOnlySpan<byte> derSignature);
public override byte[] RsaSign(ReadOnlySpan<byte> pkcs8, HashAlgorithmName hash, ReadOnlySpan<byte> data, PdfRsaPadding padding);
public override byte[] EcdsaSign(ReadOnlySpan<byte> pkcs8, HashAlgorithmName hash, ReadOnlySpan<byte> data); // DER Ecdsa-Sig-Value
```

Keys are DER `SubjectPublicKeyInfo` (RFC 5280) and PKCS #8 (RFC 5958); the implementation hashes `data` itself. PSS uses MGF1 with the same digest and a salt as long as the digest. A curve the platform lacks throws `PdfCryptoUnavailableException`.

Sign with `PdfSigningCredential.FromPkcs8(certificateDer, pkcs8Key, chainDer)` or `FromDer(certificateDer, externalSigner, chainDer)`. OnePdf reads the certificate itself and checks every signature value with the certificate's key before embedding it. `VerifySignatures` and `PdfSignature.Verify` check integrity and the signature, key usage and the time-stamp token; because no chain can be built, `Chain` is `PdfChainStatus.Unknown` (and `IsValid` is false), with the signer certificate's validity period reported in the warnings. A signature made without signed attributes needs a digest-level check that a custom provider does not offer, and is reported `NotChecked`. The result gives the signer certificate as `SignerCertificateDer` and its name as `SignerName`.

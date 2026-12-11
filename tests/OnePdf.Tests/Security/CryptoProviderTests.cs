using System.Security.Cryptography;
using System.Text;
using OnePdf.Security;
using OnePdf.Tests.Signatures;

namespace OnePdf.Tests.Security;

[CollectionDefinition("PdfCryptoProvider", DisableParallelization = true)]
public sealed class PdfCryptoProviderGroup;

/// <summary>The managed hashes, the identifiers that no longer need a crypto library, and the provider seam for the paths that do.</summary>
[Collection("PdfCryptoProvider")]
public sealed class CryptoProviderTests
{
    // FIPS 180-4 example messages and the long-message vector.
    [Theory]
    [InlineData("", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")]
    [InlineData("abc", "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    [InlineData("abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq", "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1")]
    [InlineData("abcdefghbcdefghicdefghijdefghijkefghijklfghijklmghijklmnhijklmnoijklmnopjklmnopqklmnopqrlmnopqrsmnopqrstnopqrstu", "cf5b16a778af8380036ce59e7b0492370b249b11e8f07a51afac45037afee9d1")]
    public void ManagedSha256MatchesFipsVectors(string message, string hex)
    {
        Assert.Equal(hex, Convert.ToHexString(ManagedSha256.Hash(Encoding.ASCII.GetBytes(message))).ToLowerInvariant());
    }

    [Fact]
    public void ManagedSha256OfAMillionAsMatchesFips()
    {
        var h = new ManagedSha256();
        byte[] chunk = new byte[1000];
        Array.Fill(chunk, (byte)'a');
        for (int i = 0; i < 1000; i++)
        {
            h.Append(chunk);
        }

        Assert.Equal("cdc76e5c9914fb9281a1c7e284d73e67f1809a48a497200e046d39ccc7112cd0", Convert.ToHexString(h.Finish()).ToLowerInvariant());
    }

    [Fact]
    public void ManagedSha256AgreesWithTheRuntimeAtEveryBoundaryAndInPieces()
    {
        var rng = new Random(7);
        for (int length = 0; length < 300; length++)
        {
            byte[] data = new byte[length];
            rng.NextBytes(data);
            Assert.Equal(SHA256.HashData(data), ManagedSha256.Hash(data));
            var h = new ManagedSha256();
            int cut = length / 3;
            h.Append(data.AsSpan(0, cut));
            h.Append(data.AsSpan(cut));
            Assert.Equal(SHA256.HashData(data), h.Finish());
            // Finish starts over.
            h.Append("abc"u8);
            Assert.Equal(SHA256.HashData("abc"u8), h.Finish());
        }
    }

    // RFC 1321 A.5 test suite.
    [Theory]
    [InlineData("", "d41d8cd98f00b204e9800998ecf8427e")]
    [InlineData("a", "0cc175b9c0f1b6a831c399e269772661")]
    [InlineData("abc", "900150983cd24fb0d6963f7d28e17f72")]
    [InlineData("message digest", "f96b697d7cb7938d525a2f31aaf161d0")]
    [InlineData("abcdefghijklmnopqrstuvwxyz", "c3fcd3d76192e4007dfb496cca67e13b")]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345678901234567890", "57edf4a22be3c955ac49da2e2107b67a")]
    public void ManagedMd5MatchesRfc1321(string message, string hex)
    {
        Assert.Equal(hex, Convert.ToHexString(PdfMd5.Hash(Encoding.ASCII.GetBytes(message))).ToLowerInvariant());
    }

    [Fact]
    public void ManagedMd5AgreesWithTheRuntimeAtEveryLength()
    {
        var rng = new Random(11);
        for (int length = 0; length < 300; length++)
        {
            byte[] data = new byte[length];
            rng.NextBytes(data);
#pragma warning disable CA5351
            Assert.Equal(MD5.HashData(data), PdfMd5.Hash(data));
#pragma warning restore CA5351
        }
    }

    [Fact]
    public void UniqueBytesAreTheRequestedLengthAndDiffer()
    {
        Assert.Equal(16, UniqueBytes.Get(16).Length);
        Assert.Equal(40, UniqueBytes.Get(40).Length);
        Assert.NotEqual(UniqueBytes.Get(16), UniqueBytes.Get(16));
    }

    private static byte[] Doc(bool font, DocumentOptions? o = null)
    {
        using PdfDocument doc = PdfDocument.CreateEmpty();
        PdfPage page = doc.InsertBlankPage(0, 300, 200);
        using (PdfPageContentBuilder b = page.BeginContent())
        {
            if (font)
            {
                byte[] lib = Creation.CreationSupport.Font("LiberationSans-Regular.ttf") ?? Creation.SyntheticFont.Build();
                PdfCreatedFont emb = doc.AddFont(lib);
                b.SetFont(emb, 18);
                b.DrawText("Hello subset", 10, 100);
            }

            PdfCreatedImage img = doc.AddRawImage(2, 2, PdfImageColor.Gray, [0, 80, 160, 255]);
            b.DrawImage(img, 10, 10, 40, 40);
            b.Commit();
        }

        using var ms = new MemoryStream();
        doc.Save(ms, o?.Save ?? new PdfSaveOptions());
        return ms.ToArray();
    }

    private sealed record DocumentOptions(PdfSaveOptions Save);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavedFilesCarryAnIdAndReopen(bool font)
    {
        byte[] pdf = Doc(font);
        using PdfDocument back = PdfDocument.Open(pdf);
        Assert.Equal(1, back.PageCount);
        Assert.Matches("/ID\\s*\\[\\s*<[0-9A-Fa-f]{32}>\\s*<[0-9A-Fa-f]{32}>\\s*\\]", Encoding.Latin1.GetString(pdf));
        if (font)
        {
            Assert.Matches("/[A-Z]{6}\\+", Encoding.Latin1.GetString(pdf));
        }
    }

    [Fact]
    public void DerivedSaveIsDeterministicWithAFixedDocumentId()
    {
        var o = new DocumentOptions(new PdfSaveOptions { DocumentId = new byte[16] });
        byte[] a = Doc(true, o);
        byte[] b = Doc(true, o);
        Assert.Equal(a, b);
    }

    /// <summary>Counts what goes through the provider; everything else is the default.</summary>
    private sealed class Recording : PdfCryptoProvider
    {
        private readonly PdfCryptoProvider _inner = BclCryptoProvider.Instance;
        public int Hashes, Randoms, Aes, Incrementals;
        public bool Certificates = true;

        public override bool SupportsCertificates => Certificates;

        public override byte[] ComputeHash(HashAlgorithmName a, ReadOnlySpan<byte> d)
        {
            Hashes++;
            return _inner.ComputeHash(a, d);
        }

        public override PdfIncrementalHash CreateIncrementalHash(HashAlgorithmName a)
        {
            Incrementals++;
            return _inner.CreateIncrementalHash(a);
        }

        public override void FillRandom(Span<byte> d)
        {
            Randoms++;
            _inner.FillRandom(d);
        }

        public override byte[] AesCbcEncrypt(ReadOnlySpan<byte> k, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> d)
        {
            Aes++;
            return _inner.AesCbcEncrypt(k, iv, d);
        }

        public override byte[] AesCbcDecrypt(ReadOnlySpan<byte> k, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> d)
        {
            Aes++;
            return _inner.AesCbcDecrypt(k, iv, d);
        }

        public override byte[] AesEcbEncrypt(ReadOnlySpan<byte> k, ReadOnlySpan<byte> d)
        {
            Aes++;
            return _inner.AesEcbEncrypt(k, d);
        }

        public override byte[] AesEcbDecrypt(ReadOnlySpan<byte> k, ReadOnlySpan<byte> d)
        {
            Aes++;
            return _inner.AesEcbDecrypt(k, d);
        }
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

    [Theory]
    [InlineData(PdfCipher.Aes256)]
    [InlineData(PdfCipher.Aes128)]
    public void EncryptionAndDecryptionGoThroughTheProvider(PdfCipher cipher)
    {
        var rec = new Recording();
        var save = new PdfSaveOptions
        {
            Encryption = PdfEncryptionAction.Set,
            NewEncryption = new PdfEncryptionOptions { UserPassword = "pw", OwnerPassword = "owner", Cipher = cipher },
        };
        byte[] enc = With(rec, () => Doc(true, new DocumentOptions(save)));
        Assert.True(rec.Aes > 0 && rec.Randoms > 0, $"aes {rec.Aes}, random {rec.Randoms}");
        if (cipher == PdfCipher.Aes256)
        {
            Assert.True(rec.Hashes > 0);
        }

        int aesBefore = rec.Aes;
        With(rec, () =>
        {
            using PdfDocument back = PdfDocument.Open(enc, new PdfOpenOptions { Password = "pw" });
            Assert.True(back.IsEncrypted);
            Assert.Equal(1, back.PageCount);
            return 0;
        });
        if (cipher == PdfCipher.Aes256)
        {
            // Revision 6 unwraps the file key with AES when the password is checked; revision 4 decrypts streams lazily.
            Assert.True(rec.Aes > aesBefore);
        }

        // The same file opens with the default provider.
        using PdfDocument plain = PdfDocument.Open(enc, new PdfOpenOptions { Password = "pw" });
        Assert.Equal(1, plain.PageCount);
    }

    [Fact]
    public void SigningAndVerifyingGoThroughTheProvider()
    {
        var rec = new Recording();
        byte[] signed = With(rec, () =>
        {
            var sink = new MemoryStream();
            SigningFixture.Editable(SigningFixture.UnsignedPdf()).Sign(sink, PdfSigningCredential.FromCertificate(TestPki.Shared.RsaSigner));
            return sink.ToArray();
        });
        Assert.True(rec.Hashes > 0 && rec.Incrementals > 0, $"hash {rec.Hashes}, incremental {rec.Incrementals}");
        int before = rec.Hashes + rec.Incrementals;
        With(rec, () =>
        {
            using PdfDocument check = PdfDocument.Open(signed);
            _ = check.VerifySignatures(SigningFixture.Trust);
            return 0;
        });
        Assert.True(rec.Hashes + rec.Incrementals > before);
    }

    [Fact]
    public void ACertificateFreePlatformGetsATypedErrorFromSigningAndVerifying()
    {
        byte[] signed;
        using (var sink = new MemoryStream())
        {
            SigningFixture.Editable(SigningFixture.UnsignedPdf()).Sign(sink, PdfSigningCredential.FromCertificate(TestPki.Shared.RsaSigner));
            signed = sink.ToArray();
        }

        var rec = new Recording { Certificates = false };
        With(rec, () =>
        {
            Assert.Throws<PdfCryptoUnavailableException>(() =>
                SigningFixture.Editable(SigningFixture.UnsignedPdf()).Sign(new MemoryStream(), PdfSigningCredential.FromCertificate(TestPki.Shared.RsaSigner)));
            using PdfDocument check = PdfDocument.Open(signed);
            Assert.Throws<PdfCryptoUnavailableException>(() => check.VerifySignatures());
            return 0;
        });
    }

    [Fact]
    public void ThePlainSaveNeedsNoProvider()
    {
        // Ids, subset tags and image keys are managed: a provider that refuses everything still lets a document with a font and an image save.
        byte[] pdf = With(new Refusing(), () => Doc(true));
        using PdfDocument back = PdfDocument.Open(pdf);
        Assert.Equal(1, back.PageCount);
    }

    [Fact]
    public void ReadingAnRc4FileNeedsNoProvider()
    {
        // Revision 3 uses the managed MD5 and RC4 only, so a provider that refuses everything still opens it.
        EncryptedPdf pdf = EncryptedPdf.LoadVector("r3-latin1.pdf");
        SecurityResult r = With(new Refusing(), () => StandardSecurityHandler.Authenticate(pdf.Parameters, pdf.Id, "p\u00e4ssw\u00f6rd"));
        Assert.Equal(SecurityOutcome.User, r.Outcome);
        r.Decryptor?.Dispose();
    }

    private sealed class Refusing : PdfCryptoProvider
    {
        private static PdfCryptoUnavailableException No() => new PdfCryptoUnavailableException();

        public override byte[] ComputeHash(HashAlgorithmName a, ReadOnlySpan<byte> d) => throw No();

        public override PdfIncrementalHash CreateIncrementalHash(HashAlgorithmName a) => throw No();

        public override void FillRandom(Span<byte> d) => throw No();

        public override byte[] AesCbcEncrypt(ReadOnlySpan<byte> k, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> d) => throw No();

        public override byte[] AesCbcDecrypt(ReadOnlySpan<byte> k, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> d) => throw No();

        public override byte[] AesEcbEncrypt(ReadOnlySpan<byte> k, ReadOnlySpan<byte> d) => throw No();

        public override byte[] AesEcbDecrypt(ReadOnlySpan<byte> k, ReadOnlySpan<byte> d) => throw No();

        public override bool SupportsCertificates => false;
    }
}

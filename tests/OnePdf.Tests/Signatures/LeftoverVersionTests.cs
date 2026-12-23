using System.Globalization;
using System.IO.Compression;
using System.Text;
using OnePdf.Internal;

namespace OnePdf.Tests.Signatures;

/// <summary>
/// A viewer that drops the cross-reference tables collects the objects itself, and may take another definition than the tables
/// list. A file that holds such a definition keeps its result only while nothing but padding follows the signed bytes.
/// </summary>
public class LeftoverVersionTests
{
    private const string Signed40 = "<< /Note (a) /Next 41 0 R >>";
    private const string Other = "40 0 obj\n<< /Note (b) >>\nendobj\n";

    private static readonly TestPki Pki = TestPki.Shared;

    private static byte[] Base(string body40 = Signed40) =>
        SignedPdf.BaseFile(new SignedPdf.Options { ExtraObjects = new Dictionary<int, string> { [40] = body40, [41] = "[]" } }, out _);

    private static byte[] Sign(byte[] file) => SignedPdf.SignWith(file, Pki.RsaSigner, new CmsSpec { Cades = false });

    // An update made before signing. 'loose' stands before the listed objects and no table names it; each listed text is a
    // whole object, and its entry points at 'at' bytes into it.
    private static byte[] Update(byte[] file, string loose = "", params (int Number, string Text, int At)[] listed)
    {
        var sb = new StringBuilder("\n").Append(loose);
        var offsets = new List<(int, long)>();
        foreach ((int number, string text, int at) in listed)
        {
            offsets.Add((number, file.Length + sb.Length + at));
            sb.Append(text);
        }

        long xref = file.Length + sb.Length;
        sb.Append("xref\n0 1\n0000000000 65535 f \n");
        foreach ((int number, long offset) in offsets)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{number} 1\n{offset:D10} 00000 n \n");
        }

        sb.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size 100 /Root 1 0 R /Prev {SignedPdf.LastStartXref(file)} >>\nstartxref\n{xref}\n%%EOF\n");
        return [.. file, .. Encoding.Latin1.GetBytes(sb.ToString())];
    }

    // An update with a cross-reference stream, object 90, that lists 'compressed' as the first members of their object streams.
    private static byte[] StreamUpdate(byte[] file, (int Number, string Text)[] objects, params (int Member, int Container)[] compressed)
    {
        var sb = new StringBuilder("\n");
        var entries = new SortedDictionary<int, (int Type, long Second)>();
        foreach ((int number, string text) in objects)
        {
            entries[number] = (1, file.Length + sb.Length);
            sb.Append(text);
        }

        foreach ((int member, int container) in compressed)
        {
            entries[member] = (2, container);
        }

        long xref = file.Length + sb.Length;
        entries[90] = (1, xref);
        var data = new StringBuilder();
        foreach ((int number, (int type, long second)) in entries)
        {
            data.Append(CultureInfo.InvariantCulture, $"{type:X2}{second:X8}0000");
        }

        string index = string.Join(' ', entries.Keys.Select(static n => $"{n} 1"));
        sb.Append(CultureInfo.InvariantCulture, $"90 0 obj\n<< /Type /XRef /Size 100 /Root 1 0 R /Prev {SignedPdf.LastStartXref(file)} /W [1 4 2] /Index [{index}] /Filter /ASCIIHexDecode /Length {data.Length + 1} >>\nstream\n{data}>\nendstream\nendobj\nstartxref\n{xref}\n%%EOF\n");
        return [.. file, .. Encoding.Latin1.GetBytes(sb.ToString())];
    }

    private static string Stream(int number, string data, string extra = "") =>
        $"{number} 0 obj\n<< /Length {data.Length}{extra} >>\nstream\n{data}\nendstream\nendobj\n";

    private static string ObjectStream(int number, int member, string body, string extra = " /Type /ObjStm")
    {
        string header = $"{member} 0 ";
        return Stream(number, header + body, $"{extra} /N 1 /First {header.Length}");
    }

    private static string? Find(byte[] file)
    {
        using var doc = PdfDocument.Open(file);
        return LeftoverVersionSearch.Find(doc, TestContext.Current.CancellationToken);
    }

    // The signed file verifies as it is; after one harmless update, it does not.
    private static void Unknown(byte[] signed)
    {
        Assert.True(SignedPdf.VerifyOne(signed).IsValid);
        PdfSignatureVerification v = SignedPdf.VerifyOne(Update(signed));
        Assert.Equal(PdfSignatureCoverage.Unknown, v.Coverage);
        Assert.False(v.IsValid);
        Assert.Contains(v.Warnings, static w => w.Contains("rebuilds the file", StringComparison.Ordinal));
    }

    private static void Kept(byte[] signed)
    {
        PdfSignatureVerification v = SignedPdf.VerifyOne(Update(signed));
        Assert.True(v.IsValid, $"{v.Coverage} | {string.Join(" | ", v.Warnings)}");
    }

    [Fact]
    public void PaddingAloneDoesNotStartTheSearch()
    {
        byte[] signed = Sign(Update(Base(), Other)); // Object 40 has a second definition after the one in use.
        PdfSignatureVerification padded = SignedPdf.VerifyOne([.. signed, .. "\r\n \0\0\t\f"u8]);
        Assert.Equal(PdfSignatureCoverage.WholeDocument, padded.Coverage);
        Assert.True(padded.IsValid);

        PdfSignatureVerification more = SignedPdf.VerifyOne([.. signed, .. "\r\n x"u8]);
        Assert.False(more.IsValid);
        Assert.Contains(more.Warnings, static w => w.Contains("rebuilds the file", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Other)]
    [InlineData("40 1 obj\n<< /Note (a) /Next 41 0 R >>\nendobj\n")] // The same bytes, another generation.
    [InlineData("40 0 obj 7 endobj\n")]
    public void AnotherDefinitionAfterTheOneInUse(string loose) => Unknown(Sign(Update(Base(), loose)));

    [Theory]
    [InlineData("% 40 0 obj << /Note (b) >>\n")]
    [InlineData("(40 0 obj << /Note \\(b\\) >>)\n")]
    [InlineData("xx40 0 obj<</Note(b)>>\n")]
    [InlineData("40 %c\n0 obj\n")]
    [InlineData("40\u00000\u0000obj\n")]
    [InlineData("40\n\n0\n\nobj\n")]
    [InlineData("40 0 o#62j\n")]
    [InlineData("40 0 #6fbj\n")]
    [InlineData("+40 0 obj\n")]
    [InlineData("40.0 0 obj\n")]
    [InlineData("40 -1 obj\n")]
    [InlineData("4294967336 0 obj\n")]
    [InlineData("40 65536 obj\n")]
    [InlineData("41 0 obj\n<< /Length 33 >>\nstream\n40 0 obj << /Note (b) >> endobj\nendstream\nendobj\n")]
    public void HoweverTheOtherDefinitionIsSpelled(string loose) => Unknown(Sign(Update(Base(), loose)));

    [Theory]
    [InlineData("40 0 obj\n<< /Note (a) /Next 41 0 R >>\nendobj\n")] // Byte for byte the one in use.
    [InlineData("% object 40 and 40 obj\n")]
    [InlineData("% 60 0 obj\n")] // A number that is not in use and that nothing refers to.
    public void WhatIsNoOtherVersion(string loose) => Kept(Sign(Update(Base(), loose)));

    [Fact]
    public void AnEarlierRevisionIsNoOtherVersion() => Kept(Sign(Update(Base(), listed: (40, Other, 0))));

    [Fact]
    public void ANumberThatIsNotInUseCountsOnceSomethingRefersToIt()
    {
        const string loose = "60 0 obj\n<< /Note (b) >>\nendobj\n";
        Kept(Sign(Update(Base("<< /Ref 61 0 R >>"), loose)));
        Unknown(Sign(Update(Base("<< /Ref 60 0 R >>"), loose)));
        Unknown(Sign(Update(Base(), loose + ObjectStream(70, 71, "[60 0 R]"))));
    }

    [Theory]
    [InlineData("50 0\nobj\n<< >>\nendobj\n", 0)]
    [InlineData("50\n0 obj\n<< >>\nendobj\n", 0)]
    [InlineData("50 %c\n0 obj\n<< >>\nendobj\n", 0)]
    [InlineData("xx50 0 obj\n<< >>\nendobj\n", 2)]
    public void TheDefinitionInUseHasAPlainHeader(string text, int at)
    {
        Kept(Sign(Update(Base(), listed: (50, "50\t0  obj<< >>\nendobj\n", 0))));
        Unknown(Sign(Update(Base(), listed: (50, text, at))));
    }

    [Theory]
    [InlineData("%\n50 0 obj\n<< >>\nendobj\n", "% ")]
    [InlineData("(\n50 0 obj\n<< >>\nendobj\n)\n", "")]
    public void TheDefinitionInUseStandsInTheOpen(string hidden, string comment)
    {
        if (comment.Length > 0)
        {
            hidden = Stream(51, hidden);
        }

        Unknown(Sign(Update(Base(), listed: (50, hidden, hidden.IndexOf("50 0 obj", StringComparison.Ordinal)))));
    }

    [Theory]
    [InlineData("<< /Root 40 0 R >>")]
    [InlineData("<< /R#6Fot 40 0 R >>")]
    [InlineData("<< /Root << >> >>")]
    [InlineData("<< /Encrypt 40 0 R >>")]
    [InlineData("% /Root 1 1 R")]
    public void RootAndEncryptStayTheCurrentOnes(string loose)
    {
        Kept(Sign(Update(Base(), "<< /Root 1 0 R /Encrypted 2 /Roots 3 >>\n")));
        Unknown(Sign(Update(Base(), loose + "\n")));
    }

    [Fact]
    public void AnObjectStreamAfterTheDirectDefinition()
    {
        Unknown(Sign(Update(Base(), ObjectStream(70, 40, "<< /Note (b) >>"))));
        Unknown(Sign(Update(Base(), ObjectStream(70, 40, "<< /Note (b) >>", " /#54ype /ObjStm"))));
        Unknown(Sign(Update(Base(), ObjectStream(70, 40, "<< /Note (b) >>", ""))));
        Kept(Sign(Update(Base(), ObjectStream(70, 40, Signed40))));
    }

    [Theory]
    [InlineData(" /Filter /FlateDecode")]
    [InlineData(" /Filter /NoSuchDecode")]
    public void AnObjectStreamThatCannotBeDecoded(string filter) =>
        Unknown(Sign(Update(Base(), ObjectStream(70, 71, "<< >>", " /Type /ObjStm" + filter))));

    [Fact]
    public void AnObjectStreamBeforeTheDirectDefinition()
    {
        // The older version is compressed, the current one direct and later in the file.
        byte[] file = Update(Base(), ObjectStream(70, 40, "<< /Note (b) >>"), (40, Other, 0));
        Kept(Sign(file));
    }

    [Fact]
    public void AnObjectInAnObjectStream()
    {
        byte[] compressed = StreamUpdate(Base(), [(70, ObjectStream(70, 42, "<< /Note (a) >>"))], (42, 70));
        Kept(Sign(compressed));

        // A direct header for it anywhere, unless it says the same.
        Unknown(Sign(Update(compressed, "42 0 obj\n<< /Note (b) >>\nendobj\n")));
        Unknown(Sign(Update(compressed, "42 1 obj\n<< /Note (a) >>\nendobj\n")));
        Kept(Sign(Update(compressed, "42 0 obj\n<< /Note (a) >>\nendobj\n")));

        // A later object stream with another member of that number.
        Unknown(Sign(Update(compressed, ObjectStream(72, 42, "<< /Note (b) >>"))));
        Kept(Sign(Update(compressed, ObjectStream(72, 42, "<< /Note (a) >>"))));

        // An earlier one does not count.
        Kept(Sign(StreamUpdate(Update(Base(), ObjectStream(72, 42, "<< /Note (b) >>")), [(70, ObjectStream(70, 42, "<< /Note (a) >>"))], (42, 70))));
    }

    [Fact]
    public void ALeftoverCrossReferenceStreamCountsOnceSomethingRefersToItsNumber()
    {
        const string loose = "90 0 obj\n<< /Note (b) >>\nendobj\n";
        Kept(Sign(Update(StreamUpdate(Base(), []), loose)));
        Unknown(Sign(Update(StreamUpdate(Base("<< /Ref 90 0 R >>"), []), loose)));
    }

    [Fact]
    public void AHybridFileKeepsItsResult()
    {
        // As word processors write them: a table, and in its trailer a cross-reference stream for the compressed objects.
        byte[] file = Base();
        string container = "\n" + ObjectStream(70, 42, "<< /Note (a) >>");
        long at = file.Length + 1;
        long stream = file.Length + container.Length;
        string data = $"02{70:X8}0000>";
        string hidden = $"71 0 obj\n<< /Type /XRef /Size 100 /W [1 4 2] /Index [42 1] /Filter /ASCIIHexDecode /Length {data.Length} >>\nstream\n{data}\nendstream\nendobj\n";
        long xref = stream + hidden.Length;
        string tail = $"xref\n0 1\n0000000000 65535 f \n70 2\n{at:D10} 00000 n \n{stream:D10} 00000 n \ntrailer\n<< /Size 100 /Root 1 0 R /Prev {SignedPdf.LastStartXref(file)} /XRefStm {stream} >>\nstartxref\n{xref}\n%%EOF\n";
        Kept(Sign([.. file, .. Encoding.Latin1.GetBytes(container + hidden + tail)]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FilesWithObjectStreamsAsTheLibraryWritesThem(bool encrypted)
    {
        using var plain = PdfDocument.Open(Sign(Base()), new PdfOpenOptions { AllowEditing = true });
        using var rewritten = new MemoryStream();
        plain.Save(rewritten, encrypted ? new PdfSaveOptions { Encryption = PdfEncryptionAction.Set, NewEncryption = new PdfEncryptionOptions() } : new PdfSaveOptions());
        using var toSign = PdfDocument.Open(rewritten.ToArray(), new PdfOpenOptions { AllowEditing = true });
        using var signed = new MemoryStream();
        toSign.Sign(signed, PdfSigningCredential.FromCertificate(Pki.RsaSigner, [Pki.Intermediate]), new PdfSigningOptions { FieldName = "Later" });

        Assert.Null(Find(signed.ToArray()));
        Assert.NotNull(Find([.. signed.ToArray(), .. "% 1 0 obj\n"u8]));
    }

    // In an encrypted file a trailer that names the catalog has to name the current /Encrypt as well.
    [Fact]
    public void ATrailerWithARootAndNoEncryptInAnEncryptedFile()
    {
        using var plain = PdfDocument.Open(Sign(Base()), new PdfOpenOptions { AllowEditing = true });
        using var encrypted = new MemoryStream();
        plain.Save(encrypted, new PdfSaveOptions { Encryption = PdfEncryptionAction.Set, NewEncryption = new PdfEncryptionOptions() });
        using var toSign = PdfDocument.Open(encrypted.ToArray(), new PdfOpenOptions { AllowEditing = true });
        using var signed = new MemoryStream();
        toSign.Sign(signed, PdfSigningCredential.FromCertificate(Pki.RsaSigner, [Pki.Intermediate]), new PdfSigningOptions { FieldName = "Later" });
        using var doc = PdfDocument.Open(signed.ToArray());
        var root = (PdfReference)doc.Trailer.GetRaw("Root")!;
        byte[] loose = Encoding.Latin1.GetBytes($"% trailer << /Root {root.Number} {root.Generation} R >>\n");

        Assert.Contains("without the current /Encrypt", Find([.. signed.ToArray(), .. Encoding.Latin1.GetBytes($"trailer << /Root {root.Number} {root.Generation} R >>\n")]), StringComparison.Ordinal);
        Assert.Contains("without the current /Encrypt", Find([.. signed.ToArray(), .. loose]), StringComparison.Ordinal);
    }

    [Fact]
    public void ACompressedObjectStreamIsSearched()
    {
        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write("40 0 << /Note (b) >>"u8);
        }

        string data = Encoding.Latin1.GetString(packed.ToArray());
        Unknown(Sign(Update(Base(), Stream(70, data, " /Type /ObjStm /N 1 /First 5 /Filter /FlateDecode"))));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(48, false)]
    public void AnObjectStreamIsReadOnlyUpToALimit(int megabytes, bool read)
    {
        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write("71 0 << >>"u8);
            byte[] blank = new byte[1 << 20];
            Array.Fill(blank, (byte)' ');
            for (int i = 0; i < megabytes; i++)
            {
                zlib.Write(blank);
            }
        }

        string data = Encoding.Latin1.GetString(packed.ToArray());
        Assert.Equal(read, Find(Update(Base(), Stream(70, data, " /Type /ObjStm /N 1 /First 5 /Filter /FlateDecode"))) is null);
    }

    [Theory]
    [InlineData("1 ", 1 << 20)]
    [InlineData("obj ", 1 << 19)]
    [InlineData("% 1 0 obj ", 200_000)]
    [InlineData("1 0 obj<<", 100_000)]
    [InlineData("1 0 obj ( ", 100_000)]
    [InlineData("1 0 obj<</Length 9>>stream\n", 40_000)]
    [InlineData("60 0 obj\n", 200_000)]
    public void HostileInputEnds(string unit, int count)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < count; i++)
        {
            sb.Append(unit);
        }

        // Whatever the answer, it comes without time or memory running away.
        Find(Update(Base(), sb.ToString() + "\n"));
    }

    [Fact]
    public void ManyObjectStreamsAndOneLargeOne()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 2000; i++)
        {
            sb.Append(ObjectStream(70, 1000 + i, "<< >>"));
        }

        Assert.Null(Find(Update(Base(), sb.ToString())));

        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            byte[] blank = new byte[1 << 20];
            Array.Fill(blank, (byte)' ');
            for (int i = 0; i < 300; i++)
            {
                zlib.Write(blank);
            }
        }

        string data = Encoding.Latin1.GetString(packed.ToArray());
        Assert.Contains("cannot be decoded", Find(Update(Base(), Stream(70, data, " /Type /ObjStm /N 0 /First 0 /Filter /FlateDecode"))), StringComparison.Ordinal);
    }
}

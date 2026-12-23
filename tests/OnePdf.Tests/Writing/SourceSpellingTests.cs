using System.Text;

namespace OnePdf.Tests.Writing;

/// <summary>
/// Numbers, strings, names and null entries read from a file and not changed are written back with the same bytes; only new or oddly
/// written ones take the normal form.
/// </summary>
public class SourceSpellingTests
{
    // Plainly written numbers, all of which must survive.
    private static readonly string[] Plain =
    [
        "0", "-0", "+0", "5", "+5", "-5", "007", "-007", "00", "612", "612.00", "576.0", ".5", "-.5", "+.50", "5.", "0.", "-0.0", "0.0",
        "+612.5", "0612.50", "0.000000000000001", "0.100000000000000000", "0.7999999999999999", "595.2755737304688",
        "100000000000000000.5", "9223372036854775807", "-9223372036854775808", "+9223372036854775807",
        "99999999999999999999999999", "00000000000000000000000000000001", "0.000000000000000000000000000001",
        "12.5", "-0.001", "1234567.8912345", "123456789012345.",
    ];

    // Spellings that are not plain numbers, with what the writer makes of them.
    private static readonly (string Written, string Normal)[] Odd =
    [
        ("--3", "-3"), ("1.2.3", "1.2"), ("5-3", "5"), ("+-7", "-7"), ("000000000000000000000000000000001", "1"),
        ("0.0000000000000000000000000000000100", "0"),
    ];

    // Object 4 is a dictionary, object 5 a bare number; with packed set both live in object stream 6.
    private static byte[] Build(string dictionary, string bare, bool packed)
    {
        var b = new PdfBuilder().BasicPages();
        if (!packed)
        {
            b.Obj(4, dictionary).Obj(5, bare);
            long at = b.XrefTable(6);
            return b.Trailer("/Size 6 /Root 1 0 R", at).ToArray();
        }

        string head = $"4 0 5 {dictionary.Length + 1} ";
        byte[] body = Encoding.Latin1.GetBytes(head + dictionary + " " + bare);
        b.Stream(6, $"/Type /ObjStm /N 2 /First {head.Length}", body);
        var rows = new List<byte>();
        void Row(int type, long field, int last)
        {
            rows.Add((byte)type);
            rows.AddRange([(byte)(field >> 24), (byte)(field >> 16), (byte)(field >> 8), (byte)field]);
            rows.Add((byte)last);
        }

        long xref = b.Position;
        Row(0, 0, 0);
        for (int n = 1; n <= 3; n++)
        {
            Row(1, b.Offsets[n], 0);
        }

        Row(2, 6, 0);
        Row(2, 6, 1);
        Row(1, b.Offsets[6], 0);
        Row(1, xref, 0);
        b.Stream(7, "/Type /XRef /Size 8 /Root 1 0 R /W [1 4 1]", [.. rows]);
        return b.Write($"startxref\n{xref}\n%%EOF\n").ToArray();
    }

    private static string Latest(byte[] file, int number)
    {
        string s = Encoding.Latin1.GetString(file);
        int at = s.LastIndexOf($"\n{number} 0 obj\n", StringComparison.Ordinal) + $"\n{number} 0 obj\n".Length;
        return s[at..s.IndexOf("\nendobj", at, StringComparison.Ordinal)].Trim();
    }

    private static byte[] Save(PdfDocument doc, bool incremental, PdfSaveOptions? options = null)
    {
        using var ms = new MemoryStream();
        if (incremental)
        {
            doc.SaveIncremental(ms, options);
        }
        else
        {
            doc.Save(ms, options ?? new PdfSaveOptions { UseObjectStreams = false, XrefFormat = PdfXrefFormat.Table });
        }

        return ms.ToArray();
    }

    private static PdfDocument Open(byte[] file) => PdfDocument.Open(file, new PdfOpenOptions { AllowEditing = true });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void UnchangedNumbersKeepTheirBytes(bool incremental, bool packed)
    {
        string array = string.Join(' ', Plain);
        byte[] file = Build($"<< /A [{array}] /D << /V 612.00 >> /Edit 1.50 >>", "007", packed);

        using PdfDocument doc = Open(file);
        PdfDictionary d = (PdfDictionary)doc.GetObject(4)!;
        d.SetEntry("New", new PdfReal(2.50));
        doc.Catalog.SetEntry("Keep", new PdfReference(4, 0));
        doc.Catalog.SetEntry("Bare", new PdfReference(5, 0));
        if (incremental)
        {
            // Writes object 5 again without changing it.
            Assert.NotNull(doc.GetObject(5));
            doc.MarkDirty(5);
        }

        byte[] saved = Save(doc, incremental);
        using PdfDocument again = Open(saved);
        PdfDictionary catalog = again.Catalog;
        int dictionary = ((PdfReference)catalog.GetRaw("Keep")!).Number;
        int bare = ((PdfReference)catalog.GetRaw("Bare")!).Number;

        // A compact save renumbers, so the object is found through the catalog.
        string written = Latest(saved, dictionary);
        Assert.Contains($"/A[ {array}]", written);
        Assert.Contains("/V 612.00", written);
        Assert.Contains("/Edit 1.50", written);
        Assert.Contains("/New 2.5>>", written);
        Assert.Equal("007", Latest(saved, bare));
    }

    [Fact]
    public void ObjectStreamSavesKeepThem()
    {
        string array = string.Join(' ', Plain);
        using PdfDocument doc = Open(Build($"<< /A [{array}] >>", "007", packed: true));
        doc.Catalog.SetEntry("Keep", new PdfReference(4, 0));
        byte[] packedAgain = Save(doc, incremental: false, new PdfSaveOptions { XrefFormat = PdfXrefFormat.Stream });

        using PdfDocument second = Open(packedAgain);
        byte[] plain = Save(second, incremental: false);
        using PdfDocument third = Open(plain);
        Assert.Contains($"/A[ {array}]", Latest(plain, ((PdfReference)third.Catalog.GetRaw("Keep")!).Number));
    }

    [Fact]
    public void OddSpellingsAreNormalised()
    {
        using PdfDocument doc = Open(Build($"<< /A [{string.Join(' ', Odd.Select(static o => o.Written))}] >>", "1", packed: false));
        doc.Catalog.SetEntry("Keep", new PdfReference(4, 0));
        byte[] saved = Save(doc, incremental: false);
        using PdfDocument again = Open(saved);
        Assert.Contains($"/A[ {string.Join(' ', Odd.Select(static o => o.Normal))}]", Latest(saved, ((PdfReference)again.Catalog.GetRaw("Keep")!).Number));
    }

    [Fact]
    public void ReplacingOneEntryLeavesTheOthersAlone()
    {
        using PdfDocument doc = Open(Build("<< /A [1.0 2.0 3.0] /B 4.0 /C 05 >>", "1", packed: false));
        var d = (PdfDictionary)doc.GetObject(4)!;
        PdfArray a = d.GetArray("A")!;
        a.RemoveAt(1);
        a.Insert(1, new PdfReal(2));
        d.SetEntry("B", new PdfInteger(4));
        d.SetEntry("D", d.GetRaw("C")!);
        Assert.Contains("<</A[ 1.0 2 3.0]/B 4/C 05/D 05>>", Latest(Save(doc, incremental: true), 4));
    }

    [Fact]
    public void ImportedPagesKeepTheirNumbers()
    {
        var b = new PdfBuilder();
        b.Obj(1, "<< /Type /Catalog /Pages 2 0 R >>").Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>")
            .Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612.00 0.7999999999999999] >>");
        long at = b.XrefTable(4);
        using PdfDocument source = PdfDocument.Open(b.Trailer("/Size 4 /Root 1 0 R", at).ToArray());
        using PdfDocument target = Open(PdfBuilder.Simple());
        target.ImportPages(source);
        Assert.Contains("[ 0 0 612.00 0.7999999999999999]", Encoding.Latin1.GetString(Save(target, incremental: false)));
    }

    // Plainly written strings and names, each a different way of writing something the writer would write otherwise.
    private static readonly string[] Spelled =
    [
        "(abc)", "(a\\(b)", "(a(b)c)", "(\\050x\\051)", "(\\101BC)", "(line\nbreak)", "(line\r\nbreak)", "(a\\\nb)", "(tab\\there)", "()", "<>",
        "<6E616D65>", "<6e616d65>", "<6E616d65>", "<ABC>", "<abc>", "<AB CD>", "<4E\n616D>", "<00FF>", "<00ff>", "<FEFF0041>", "(\u00e9)",
        "/Name", "/A#42", "/A#20B", "/A#2fB", "/A#2FB", "/#41", "/\u00c3\u00a9", "/\u00e9", "/Type", "/T#79pe", "/",
    ];

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void UnchangedStringsAndNamesKeepTheirBytes(bool incremental, bool packed)
    {
        string array = string.Join(' ', Spelled);
        byte[] file = Build($"<< /A [{array}] /K#65y#20 <6b> /D << /T#79pe (a(b)) >> /Edit 1 >>", "<6e>", packed);
        using PdfDocument doc = Open(file);
        var d = (PdfDictionary)doc.GetObject(4)!;
        Assert.Equal("k", d.GetString("Key ")!.GetText());
        d.SetEntry("Edit", new PdfInteger(2));
        doc.Catalog.SetEntry("Keep", new PdfReference(4, 0));
        doc.Catalog.SetEntry("Bare", new PdfReference(5, 0));
        if (incremental)
        {
            Assert.NotNull(doc.GetObject(5));
            doc.MarkDirty(5);
        }

        byte[] saved = Save(doc, incremental);
        using PdfDocument again = Open(saved);
        string written = Latest(saved, ((PdfReference)again.Catalog.GetRaw("Keep")!).Number);

        // Values in an array are separated by the writer; the tokens themselves are the file's.
        int from = 0;
        foreach (string token in Spelled)
        {
            int at = written.IndexOf(token, from, StringComparison.Ordinal);
            Assert.True(at >= 0, token + " in " + written);
            from = at + token.Length;
        }

        Assert.Contains("/K#65y#20<6b>", written);
        Assert.Contains("/T#79pe(a(b))", written);
        Assert.Equal("<6e>", Latest(saved, ((PdfReference)again.Catalog.GetRaw("Bare")!).Number));
    }

    [Fact]
    public void DamagedTokensAreNormalised()
    {
        using PdfDocument doc = Open(Build("<< /A [(a\\qb) (\\777) /A#GG /B#] >>", "1", packed: false));
        doc.Catalog.SetEntry("Keep", new PdfReference(4, 0));
        byte[] saved = Save(doc, incremental: false);
        using PdfDocument again = Open(saved);
        string written = Latest(saved, ((PdfReference)again.Catalog.GetRaw("Keep")!).Number);
        Assert.Contains("(aqb)", written);
        Assert.Contains("<FF>", written);
        Assert.Contains("/A#23GG/B#23", written);
    }

    [Fact]
    public void EncryptedStringsKeepTheirValue()
    {
        using var encrypted = new MemoryStream();
        using (PdfDocument doc = Open(Build("<< /S <6e61> /A#42 (x) >>", "1", packed: false)))
        {
            doc.Catalog.SetEntry("Keep", new PdfReference(4, 0));
            doc.Save(encrypted, new PdfSaveOptions { Encryption = PdfEncryptionAction.Set, NewEncryption = new PdfEncryptionOptions { UserPassword = "u" }, UseObjectStreams = false });
        }

        using var update = new MemoryStream();
        using (PdfDocument doc = PdfDocument.Open(encrypted.ToArray(), new PdfOpenOptions { AllowEditing = true, Password = "u" }))
        {
            doc.Catalog.GetDictionary("Keep")!.SetEntry("New", PdfString.FromText("n"));
            doc.SaveIncremental(update);
        }

        using PdfDocument again = PdfDocument.Open(update.ToArray(), new PdfOpenOptions { AllowEditing = true, Password = "u" });
        Assert.Equal("na", again.Catalog.GetDictionary("Keep")!.GetString("S")!.GetText());
        byte[] plain = Save(again, incremental: false, new PdfSaveOptions { Encryption = PdfEncryptionAction.Remove, UseObjectStreams = false });
        using PdfDocument open = PdfDocument.Open(plain);
        PdfDictionary kept = open.Catalog.GetDictionary("Keep")!;
        Assert.Equal("na", kept.GetString("S")!.GetText());
        Assert.Equal("x", kept.GetString("AB")!.GetText());
    }

    [Fact]
    public void NullEntriesAreWrittenBackAndStayAbsent()
    {
        using PdfDocument doc = Open(Build("<< /One null /N#65st << /Two null /V 1 >> /Set null /Gone null /Both 3 /Both null >>", "1", packed: false));
        doc.Catalog.SetEntry("Keep", new PdfReference(4, 0));
        var d = (PdfDictionary)doc.GetObject(4)!;
        Assert.Equal(["Nest", "Both"], d.Keys);
        Assert.Equal(2, d.Count);
        Assert.False(d.ContainsKey("One"));
        Assert.Null(d.GetRaw("One"));

        d.SetEntry("Set", new PdfInteger(7));
        Assert.False(d.RemoveEntry("Gone"));
        byte[] saved = Save(doc, incremental: true);
        string written = Latest(saved, 4);
        Assert.Contains("/N#65st<</V 1/Two null>>", written);
        Assert.Contains("/One null", written);
        Assert.Contains("/Set 7", written);
        Assert.DoesNotContain("/Set null", written);
        Assert.DoesNotContain("/Gone", written);
        Assert.DoesNotContain("/Both null", written);

        d.RemoveEntry("Set");
        Assert.DoesNotContain("/Set", Latest(Save(doc, incremental: true), 4));
    }

    [Fact]
    public void RandomPlainSpellingsRoundTrip()
    {
        var random = new Random(20240601);
        var spellings = new List<string>();
        while (spellings.Count < 20000)
        {
            var s = new StringBuilder(random.Next(5) switch { 0 => "+", 1 => "-", _ => string.Empty });
            s.Append('0', random.Next(4) == 0 ? random.Next(1, 4) : 0);
            Digits(s, random.Next(0, random.Next(10) == 0 ? 20 : 8));
            if (random.Next(2) == 0)
            {
                s.Append('.');
                Digits(s, random.Next(0, random.Next(10) == 0 ? 20 : 6));
                s.Append('0', random.Next(3) == 0 ? random.Next(1, 4) : 0);
            }

            string text = s.ToString();
            if (text.Length <= 32 && text.Any(char.IsAsciiDigit))
            {
                spellings.Add(text);
            }
        }

        string array = string.Join(' ', spellings);
        using PdfDocument doc = Open(Build($"<< /A [{array}] >>", "1", packed: false));
        doc.Catalog.SetEntry("Keep", new PdfReference(4, 0));
        byte[] saved = Save(doc, incremental: false);
        using PdfDocument again = Open(saved);
        string written = Latest(saved, ((PdfReference)again.Catalog.GetRaw("Keep")!).Number);
        string[] got = written[(written.IndexOf('[') + 1)..written.IndexOf(']')].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(spellings.Count, got.Length);
        Assert.All(spellings.Zip(got), static p => Assert.Equal(p.First, p.Second));

        void Digits(StringBuilder s, int count)
        {
            for (int i = 0; i < count; i++)
            {
                s.Append((char)('0' + random.Next(10)));
            }
        }
    }
}

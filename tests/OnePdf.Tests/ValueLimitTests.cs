using System.Runtime.CompilerServices;
using System.Text;
using OnePdf.Tests.Signatures;

namespace OnePdf.Tests;

/// <summary>The bounds on the number of values one object holds and on the number held in memory at the same time.</summary>
public class ValueLimitTests
{
    private const int PerObject = 1 << 20;

    private static PdfOpenOptions Limited(int perObject = PerObject, long held = 1L << 22, bool editing = false) =>
        new() { Limits = new PdfLimits { MaxValuesPerObject = perObject, MaxValues = held }, AllowEditing = editing };

    // Object 4 stands directly in the file.
    private static byte[] WithObject4(string body, string catalog = "")
    {
        var b = new PdfBuilder();
        b.Obj(1, $"<< /Type /Catalog /Pages 2 0 R {catalog} >>");
        b.Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        b.Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>");
        b.Obj(4, body);
        long x = b.XrefTable(5);
        b.Trailer("/Size 5 /Root 1 0 R", x);
        return b.ToArray();
    }

    // Objects 10 onwards are members of one compressed object stream each.
    private static byte[] Packed(int count, Func<int, string> body, string catalog)
    {
        var b = new PdfBuilder("1.7");
        b.Obj(1, $"<< /Type /Catalog /Pages 2 0 R {catalog} >>");
        b.Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        b.Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>");
        for (int i = 0; i < count; i++)
        {
            string head = $"{10 + i} 0 ";
            b.Stream(10 + count + i, $"/Type /ObjStm /N 1 /First {head.Length} /Filter /FlateDecode", PdfBuilder.Deflate(Encoding.Latin1.GetBytes(head + body(i))));
        }

        int self = 10 + (2 * count);
        long at = b.Position;
        b.Offsets[self] = at;
        var rows = new List<byte>();
        for (int n = 0; n <= self; n++)
        {
            bool packed = n >= 10 && n < 10 + count;
            long second = packed ? n + count : b.Offsets.GetValueOrDefault(n);
            rows.Add((byte)(packed ? 2 : b.Offsets.ContainsKey(n) ? 1 : 0));
            rows.AddRange([(byte)(second >> 24), (byte)(second >> 16), (byte)(second >> 8), (byte)second, 0, 0]);
        }

        b.Stream(self, $"/Type /XRef /Size {self + 1} /W [1 4 2] /Root 1 0 R", [.. rows]);
        b.Write($"startxref\n{at}\n%%EOF\n");
        return b.ToArray();
    }

    private static string Array(string unit, int count) => "[" + string.Concat(Enumerable.Repeat(unit + " ", count)) + "]";

    private static void Over(Action read, string setting)
    {
        PdfLimitException e = Assert.Throws<PdfLimitException>(read);
        Assert.Contains("PdfLimits." + setting + ")", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[1 2 3 4 5 6 7 8 9 10]")]
    [InlineData("<< /A 1 /B 2 /C 3 /D 4 /E 5 /F 6 /G 7 /H 8 /I 9 /J 10 >>")]
    [InlineData("<< /A [<< /B 1 >> [2 3]] /C << /D null /E 4 0 R >> /F (x) >>")]
    public void EveryElementAndEntryCountsOnce(string tenValues)
    {
        using (PdfDocument ok = PdfDocument.Open(WithObject4(tenValues), Limited(perObject: 10)))
        {
            Assert.NotNull(ok.GetObject(4));
        }

        using PdfDocument doc = PdfDocument.Open(WithObject4(tenValues), Limited(perObject: 9));
        Over(() => doc.GetObject(4), "MaxValuesPerObject");
        Over(() => doc.GetObject(4), "MaxValuesPerObject");
        PdfDiagnostic d = Assert.Single(doc.Diagnostics, static d => d.Severity == PdfSeverity.Error);
        Assert.Equal(4, d.ObjectNumber);
        Assert.Contains("MaxValuesPerObject", d.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<<>>")]
    [InlineData("[]")]
    [InlineData("0")]
    [InlineData("()")]
    public void AHugeObjectIsRefusedBeforeItTakesMuchMemory(string unit)
    {
        byte[] file = Packed(1, _ => Array(unit, 8 << 20), "/X 10 0 R");
        using PdfDocument doc = PdfDocument.Open(file);

        long before = GC.GetAllocatedBytesForCurrentThread();
        Over(() => doc.GetObject(10), "MaxValuesPerObject");
        long first = GC.GetAllocatedBytesForCurrentThread() - before;
        Over(() => doc.GetObject(10), "MaxValuesPerObject");

        // Read in full, the array alone takes several times this; the second request parses nothing.
        Assert.InRange(first, 0, 400L << 20);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before - first, 0, 1 << 20);
    }

    [Theory]
    [InlineData(1000, 1L << 22)]
    [InlineData(4 << 20, 1L << 22)]
    [InlineData(6 << 20, 6L << 20)]
    [InlineData(16 << 20, 1L << 24)]
    [InlineData(40 << 20, 1L << 24)]
    public void TheDefaultFollowsTheFileLength(int length, long expected)
    {
        byte[] file = new byte[Math.Max(length, PdfBuilder.Simple().Length)];
        PdfBuilder.Simple().CopyTo(file, 0);
        file.AsSpan(PdfBuilder.Simple().Length).Fill((byte)' ');

        using PdfDocument doc = PdfDocument.Open(file);
        Assert.Equal(expected, doc.Limits.MaxValues);
        Assert.Equal(PdfLimits.Default.MaxValuesPerObject, doc.Limits.MaxValuesPerObject);

        // A set value applies as it is, the default one included.
        using PdfDocument set = PdfDocument.Open(file, new PdfOpenOptions { Limits = new PdfLimits { MaxValues = 1L << 22 } });
        Assert.Equal(1L << 22, set.Limits.MaxValues);
        using PdfDocument changed = PdfDocument.Open(file, new PdfOpenOptions { Limits = PdfLimits.Default with { MaxNestingDepth = 64 } });
        Assert.Equal(expected, changed.Limits.MaxValues);
    }

    [Fact]
    public void ADocumentWithMoreThanOneValueInFourBytesCanBeEditedAndSaved()
    {
        // Compressed, then padded to 5 MiB: 4,500,000 values, more than the 4,194,304 every document has.
        byte[] packed = Packed(5, static _ => Array("0", 900_000), "");
        byte[] file = new byte[5 << 20];
        file.AsSpan().Fill((byte)' ');
        packed.CopyTo(file, 0);
        "\n"u8.CopyTo(file.AsSpan(packed.Length));
        packed.AsSpan(packed.AsSpan().LastIndexOf("startxref"u8)).CopyTo(file.AsSpan(file.Length - (packed.Length - packed.AsSpan().LastIndexOf("startxref"u8))));

        using var saved = new MemoryStream();
        using (PdfDocument doc = PdfDocument.Open(file, new PdfOpenOptions { AllowEditing = true }))
        {
            // An editable document keeps what it reads, so all of it is held here.
            for (int i = 0; i < 5; i++)
            {
                Assert.Equal(900_000, ((PdfArray)doc.GetObject(10 + i)!).Count);
            }

            doc.Pages[0].Dictionary.SetEntry("Rotate", new PdfInteger(90));
            doc.Save(saved);
        }

        using PdfDocument again = PdfDocument.Open(saved.ToArray());
        Assert.Equal(90, again.Pages[0].Rotate);
    }

    [Fact]
    public void UnrestrictedReadsEverything()
    {
        byte[] file = Packed(1, static _ => Array("0", PerObject + 1), "/X 10 0 R");
        using PdfDocument doc = PdfDocument.Open(file, new PdfOpenOptions { Limits = PdfLimits.Unrestricted });
        Assert.Equal(PerObject + 1, Assert.IsType<PdfArray>(doc.GetObject(10)).Count);

        using PdfDocument limited = PdfDocument.Open(file);
        Over(() => limited.GetObject(10), "MaxValuesPerObject");
    }

    [Fact]
    public void ADamagedFileWithOneObjectOverTheLimitStillOpens()
    {
        byte[] file = PdfBuilder.Replace(WithObject4(Array("0", 100)), "startxref", "startxref 1%");
        using PdfDocument doc = PdfDocument.Open(file, Limited(perObject: 50));
        Assert.Equal(1, doc.PageCount);
        Over(() => doc.GetObject(4), "MaxValuesPerObject");
    }

    // Not inlined, so that no local of the caller keeps the object alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Read(PdfDocument doc, int number) => ((PdfArray)doc.GetObject(number)!).Count;

    [Fact]
    public void ObjectsThatWereLetGoDoNotAddUp()
    {
        using PdfDocument doc = PdfDocument.Open(Packed(50, static _ => Array("0", 500), ""), Limited(held: 2000));
        for (int pass = 0; pass < 3; pass++)
        {
            for (int i = 0; i < 50; i++)
            {
                Assert.Equal(500, Read(doc, 10 + i));
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ObjectsHeldAtTheSameTimeAddUp(bool editing)
    {
        using PdfDocument doc = PdfDocument.Open(Packed(50, static _ => Array("<<>>", 500), ""), Limited(held: 2000, editing: editing));
        var held = new List<PdfObject>();
        Over(
            () =>
            {
                for (int i = 0; i < 50; i++)
                {
                    held.Add(doc.GetObject(10 + i)!);
                }
            },
            "MaxValues");

        // An editable document keeps what it read whether or not the caller does.
        Assert.InRange(held.Count, 3, 4);
        GC.KeepAlive(held);
    }

    [Theory]
    [InlineData("(", ")")]
    [InlineData("/", "")]
    [InlineData("<< /X (", ") >>")]
    public void TheBytesOfStringsAndNamesHeldAtTheSameTimeAreBoundedToo(string before, string after)
    {
        byte[] file = Packed(20, _ => before + new string('a', 30_000) + after, "");
        using PdfDocument doc = PdfDocument.Open(file, Limited(held: 2000)); // 64,000 bytes
        var held = new List<PdfObject>();
        Over(
            () =>
            {
                for (int i = 0; i < 20; i++)
                {
                    held.Add(doc.GetObject(10 + i)!);
                }
            },
            "MaxValues");
        Assert.InRange(held.Count, 2, 5);
        GC.KeepAlive(held);

        using PdfDocument again = PdfDocument.Open(file, Limited(held: 2000));
        for (int i = 0; i < 20; i++)
        {
            Assert.NotNull(again.GetObject(10 + i));
        }
    }

    [Theory]
    [InlineData("(", ")")]
    [InlineData("<", ">")]
    [InlineData("/", "")]
    public void AStringOverTheBoundByItselfIsNotBuilt(string before, string after)
    {
        byte[] file = Packed(1, _ => before + new string('a', 8 << 20) + after, "");
        using PdfDocument doc = PdfDocument.Open(file, Limited(held: 2000));
        long start = GC.GetAllocatedBytesForCurrentThread();
        PdfLimitException e = Assert.Throws<PdfLimitException>(() => doc.GetObject(10));
        Assert.Contains("too large: more than 64000 bytes", e.Message, StringComparison.Ordinal);
        Assert.Contains("PdfLimits.MaxValues", e.Message, StringComparison.Ordinal);
        Assert.Equal(10, e.ObjectNumber);

        // The object stream is decoded (8 MiB) but no copy of the string is made.
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - start, 0, 40L << 20);
    }

    [Fact]
    public void APartOfAnObjectKeepsTheWholeCounted()
    {
        using PdfDocument doc = PdfDocument.Open(Packed(20, static _ => "[<< /A 1 >> " + Array("0", 500) + "]", ""), Limited(held: 2000));
        var held = new List<PdfObject>();
        Over(
            () =>
            {
                for (int i = 0; i < 20; i++)
                {
                    held.Add(First(doc, 10 + i));
                }
            },
            "MaxValues");
        GC.KeepAlive(held);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static PdfObject First(PdfDocument doc, int number) => ((PdfArray)doc.GetObject(number)!)[0]!;
    }

    [Fact]
    public void AFormThatWouldHoldTooMuchThrowsInsteadOfListingFewerFields()
    {
        string fields = string.Concat(Enumerable.Range(10, 20).Select(static n => $"{n} 0 R "));
        byte[] file = Packed(20, static i => $"<< /FT /Sig /T (s{i}) /V << /Type /Sig >> /X {Array("<<>>", 500)} >>", $"/AcroForm << /Fields [{fields}] >>");

        using (PdfDocument all = PdfDocument.Open(file))
        {
            Assert.Equal(20, all.GetSignatures().Count);
        }

        using PdfDocument doc = PdfDocument.Open(file, Limited(held: 3000));
        Over(() => doc.GetSignatures(), "MaxValues");
        Over(() => doc.VerifySignatures(), "MaxValues");
        Over(() => _ = doc.Form, "MaxValues");

        // The document is still usable.
        Assert.NotNull(doc.GetObject(3));
        Assert.Equal(1, doc.PageCount);
        Assert.Contains(doc.Diagnostics, static d => d.Severity == PdfSeverity.Error && d.Message.Contains("MaxValues)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("annotations")]
    [InlineData("pages")]
    [InlineData("outline")]
    [InlineData("destinations")]
    [InlineData("files")]
    [InlineData("form")]
    public void AListThatNeedsAnObjectOverTheLimitThrowsInsteadOfComingOutShorter(string list)
    {
        // Object 4 is the second entry of the list asked for, and the only one with many values.
        string many = "/Many " + Array("0", 100);
        var b = new PdfBuilder();
        b.Obj(1, list switch
        {
            "outline" => "<< /Type /Catalog /Pages 2 0 R /Outlines 5 0 R >>",
            "destinations" => "<< /Type /Catalog /Pages 2 0 R /Names << /Dests 5 0 R >> >>",
            "files" => "<< /Type /Catalog /Pages 2 0 R /Names << /EmbeddedFiles 5 0 R >> >>",
            "form" => "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R 4 0 R] >> >>",
            _ => "<< /Type /Catalog /Pages 2 0 R >>",
        });
        b.Obj(2, list == "pages" ? "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>" : "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        b.Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] /Annots [6 0 R 4 0 R] >>");
        b.Obj(4, list switch
        {
            "pages" => $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] {many} >>",
            "outline" => $"<< /Title (b) /Parent 5 0 R {many} >>",
            "destinations" => $"<< /Names [(b) [3 0 R /Fit]] {many} >>",
            "files" => $"<< /Names [(b) << /Type /Filespec /F (b) >>] {many} >>",
            "form" => $"<< /FT /Tx /T (b) {many} >>",
            _ => $"<< /Type /Annot /Subtype /Text /Rect [0 0 1 1] {many} >>",
        });
        b.Obj(5, list == "outline" ? "<< /Type /Outlines /First 6 0 R /Last 4 0 R >>" : "<< /Kids [6 0 R 4 0 R] >>");
        b.Obj(6, list switch
        {
            "outline" => "<< /Title (a) /Parent 5 0 R /Next 4 0 R >>",
            "destinations" => "<< /Names [(a) [3 0 R /Fit]] >>",
            "files" => "<< /Names [(a) << /Type /Filespec /F (a) >>] >>",
            "form" => "<< /FT /Tx /T (a) >>",
            _ => "<< /Type /Annot /Subtype /Text /Rect [0 0 1 1] >>",
        });
        long x = b.XrefTable(7);
        b.Trailer("/Size 7 /Root 1 0 R", x);

        using PdfDocument doc = PdfDocument.Open(b.ToArray(), Limited(perObject: 50));
        Over(
            () => _ = list switch
            {
                "annotations" => (object?)doc.Pages[0].Annotations.Count,
                "pages" => doc.Pages.Count,
                "outline" => doc.Outline.Count,
                "destinations" => doc.NamedDestinationNames.Count,
                "files" => doc.EmbeddedFiles.Count,
                _ => doc.Form,
            },
            "MaxValuesPerObject");
    }

    [Fact]
    public void GoingOnAfterTheHeldLimitDoesNotHoldMore()
    {
        using PdfDocument doc = PdfDocument.Open(
            Packed(60, static i => i < 40 ? Array("0", 500) : "<< /A 1 >>", ""),
            Limited(held: 4000));
        var held = new List<PdfObject>();
        int refused = 0;
        for (int i = 0; i < 40; i++)
        {
            try
            {
                held.Add(doc.GetObject(10 + i)!);
            }
            catch (PdfLimitException)
            {
                refused++;
            }
        }

        // The limit, the slack before the first refusal, and no more however often the caller goes on.
        Assert.InRange(held.Count, 8, 10);
        Assert.Equal(40 - held.Count, refused);

        for (int i = 40; i < 60; i++)
        {
            Assert.NotNull(doc.GetObject(10 + i));
        }

        // Once the objects are let go, large ones are read again.
        held.Clear();
        int read = 0;
        for (int i = 0; i < 40; i++)
        {
            try
            {
                Assert.Equal(500, Read(doc, 10 + i));
                read++;
            }
            catch (PdfLimitException)
            {
            }
        }

        Assert.InRange(read, 38, 40);
    }

    [Theory]
    [InlineData(new[] { 200 })] // small
    [InlineData(new[] { 16 })]
    [InlineData(new[] { 900 })] // large
    [InlineData(new[] { 900, 200, 3 })]
    [InlineData(new[] { 3, 3, 3, 2000, 250 })]
    public void WhatIsHeldStaysBelowOneAndAHalfTimesTheLimit(int[] sizes)
    {
        const int Limit = 4000;
        using PdfDocument doc = PdfDocument.Open(Packed(600, i => Array("0", sizes[i % sizes.Length]), ""), Limited(held: Limit));
        var held = new List<PdfObject>();
        long values = 0;
        for (int i = 0; i < 600; i++)
        {
            try
            {
                var read = (PdfArray)doc.GetObject(10 + i)!;
                held.Add(read);
                values += read.Count;
            }
            catch (PdfLimitException)
            {
            }

            Assert.True(values < Limit + (Limit / 2), $"{values} values held");
        }

        Assert.True(values > Limit / 2, $"only {values} values held");
        GC.KeepAlive(held);
    }

    [Fact]
    public void AListRefusedForWhatWasHeldCanBeReadOnceItIsLetGo()
    {
        string fields = string.Concat(Enumerable.Range(10, 6).Select(static n => $"{n} 0 R "));
        byte[] file = Packed(16, static i => i < 6 ? $"<< /FT /Tx /T (f{i}) /X {Array("0", 500)} >>" : Array("0", 500), $"/AcroForm << /Fields [{fields}] >>");
        using PdfDocument doc = PdfDocument.Open(file, Limited(held: 4000));
        var held = new List<PdfObject>();
        Over(
            () =>
            {
                for (int i = 6; i < 16; i++)
                {
                    held.Add(doc.GetObject(10 + i)!);
                }
            },
            "MaxValues");
        Over(() => _ = doc.Form, "MaxValues");

        held.Clear();
        PdfAcroForm? form = null;
        for (int attempt = 0; attempt < 3 && form is null; attempt++)
        {
            try
            {
                form = doc.Form;
            }
            catch (PdfLimitException)
            {
            }
        }

        Assert.True(form is not null, "still refused");
        Assert.Equal(6, form.AllFields.Count);
    }

    // A damaged file (no startxref) is repaired by scanning. Object 4 is never closed, so the reading of it runs into the
    // header of the next object, at a different count for each length.
    [Theory]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(40)]
    public void ARepairFindsTheObjectsBehindARefusedOne(int zeros)
    {
        var b = new PdfBuilder();
        b.Write("4 0 obj\n[" + string.Concat(Enumerable.Repeat("0 ", zeros)) + "\n");
        b.Obj(1, "<< /Type /Catalog /Pages 2 0 R >>");
        b.Write("5 0 obj\n[" + string.Concat(Enumerable.Repeat("0 ", zeros)) + "\n");
        b.Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        b.Write("6 0 obj\n[" + string.Concat(Enumerable.Repeat("0 ", zeros)) + "\n");
        b.Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>");
        b.Write("trailer\n<< /Root 1 0 R >>\n%%EOF\n");

        using PdfDocument doc = PdfDocument.Open(b.ToArray(), Limited(perObject: 10));
        Assert.Equal(1, doc.PageCount);
        Assert.Equal(200, doc.Pages[0].MediaBox.Width);
        for (int number = 4; number <= 6; number++)
        {
            if (zeros > 10)
            {
                Over(() => doc.GetObject(number), "MaxValuesPerObject");
            }
        }
    }

    [Theory]
    [InlineData(100_000, 50)]
    [InlineData(100_000, 1_000_000)]
    [InlineData(1_000_000, 50_000)] // over the held limit by itself
    public void ARepairReadsARefusedObjectOnce(int perObject, int held)
    {
        // Many lines that look like a header stand in comments inside one array.
        var b = new PdfBuilder();
        b.BasicPages();
        b.Write("9 0 obj [\n" + string.Concat(Enumerable.Repeat("% 9 0 obj [\n", 300)) + string.Concat(Enumerable.Repeat("0 ", 200_000)) + "]\nendobj\n");
        b.Write("trailer\n<< /Root 1 0 R >>\n%%EOF\n");
        byte[] file = b.ToArray();

        long before = GC.GetAllocatedBytesForCurrentThread();
        using PdfDocument doc = PdfDocument.Open(file, Limited(perObject, held));
        Assert.Equal(1, doc.PageCount);
        Assert.Contains(doc.Diagnostics, static d => d.ObjectNumber == 9 && d.Severity == PdfSeverity.Error);

        // Read for every header it would be hundreds of times the 100,000 values.
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 100L << 20);
    }

    [Fact]
    public void AnUpdateWithAnObjectOverTheLimitIsNeverValid()
    {
        TestPki pki = TestPki.Shared;
        byte[] signed = SignedPdf.SignWith(SignedPdf.BaseFile(new SignedPdf.Options(), out _), pki.RsaSigner, new CmsSpec { Cades = false });
        foreach (int number in new[] { 1, 3, 5, 60 })
        {
            byte[] updated = SignedPdf.Append(signed, new Dictionary<int, string> { [number] = $"<< /Type /Catalog /Pages 2 0 R /X {Array("0", 2000)} >>" }, 100);
            try
            {
                // The catalog is needed to open the file at all, so there the limit is reported by Open.
                using PdfDocument doc = PdfDocument.Open(updated, Limited(perObject: 1000));
                PdfSignatureReport report = doc.VerifySignatures(pki.Trusting());
                Assert.All(report.Signatures, static v => Assert.False(v.IsValid));

                // Whatever the check could not read, it says which limit stopped it.
                if (number != 60)
                {
                    Assert.Contains(report.Signatures[0].Warnings, static w => w.Contains("PdfLimits.", StringComparison.Ordinal));
                }
            }
            catch (PdfLimitException)
            {
            }
        }
    }
}

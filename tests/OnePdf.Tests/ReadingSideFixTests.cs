using System.IO.Compression;
using System.Text;
using OnePdf.Filters;
using OnePdf.Tests.Content;
using OnePdf.Tests.Writing;

namespace OnePdf.Tests;

/// <summary>Reading-side behaviour that a conformance review found to differ from the documentation or the specification.</summary>
public class ReadingSideFixTests
{
    private static string Repro(string name) => Path.Combine(WriterSupport.Root(), "testdata", "repros", name);

    // ---- encryption: raw stream bytes are the stored bytes after decryption ----

    [Theory]
    [InlineData("enc-raw-aes-128-empty-user")]
    [InlineData("enc-raw-aes-256-empty-user")]
    [InlineData("enc-raw-rc4-128-empty-user")]
    public void RawBytesOfAnEncryptedFileAreTheStoredBytesAfterDecryption(string name)
    {
        using PdfDocument doc = PdfDocument.Open(WriterSupport.Generated(name + ".pdf"));
        int flate = 0;
        for (int n = 1; n < doc.ObjectCount + 8; n++)
        {
            if (doc.GetObject(n) is not PdfStream s || s.Dictionary.GetName("Type") is "XRef" or "ObjStm")
            {
                continue;
            }

            if (s.FilterNames is not ["FlateDecode"] || s.GetDecodedBytes().Length == 0)
            {
                continue;
            }

            using var z = new ZLibStream(new MemoryStream(s.GetRawBytes().ToArray()), CompressionMode.Decompress);
            using var o = new MemoryStream();
            z.CopyTo(o);
            Assert.Equal(s.GetDecodedBytes().ToArray(), o.ToArray());
            flate++;
        }

        Assert.True(flate > 0);
    }

    // ---- syntax: numbers ----

    [Fact]
    public void NumbersWithAStrayDotOrMinusKeepTheirLeadingPartAndTheSmallest64BitIntegerIsAnInteger()
    {
        var b = new PdfBuilder();
        b.BasicPages();
        b.Obj(4, "[--5 1.2.3 5-3 -9223372036854775808 9223372036854775807 -9223372036854775809 1.5-2 +.5]");
        long x = b.XrefTable(5);
        b.Trailer("/Size 5 /Root 1 0 R", x);
        using PdfDocument doc = PdfDocument.Open(b.ToArray());
        var a = (PdfArray)doc.GetObject(4)!;
        Assert.Equal(-5, Assert.IsType<PdfInteger>(a[0]).Value);
        Assert.Equal(1.2, Assert.IsType<PdfReal>(a[1]).Value);
        Assert.Equal(5, Assert.IsType<PdfInteger>(a[2]).Value);
        Assert.Equal(long.MinValue, Assert.IsType<PdfInteger>(a[3]).Value);
        Assert.Equal(long.MaxValue, Assert.IsType<PdfInteger>(a[4]).Value);
        Assert.IsType<PdfReal>(a[5]);
        Assert.Equal(1.5, Assert.IsType<PdfReal>(a[6]).Value);
        Assert.Equal(0.5, Assert.IsType<PdfReal>(a[7]).Value);
    }

    // ---- model ----

    [Theory]
    [InlineData("D:20240101120059Z", true)]
    [InlineData("D:20240101120060Z", true)]
    [InlineData("D:20240101120061Z", false)]
    [InlineData("D:20240101120099Z", false)]
    public void DateSecondsAbove60Fail(string text, bool ok) => Assert.Equal(ok, PdfDate.TryParse(text, out _));

    [Fact]
    public void NamedDestinationWrittenAsUtf16IsFoundByItsName()
    {
        var b = new PdfBuilder();
        b.Obj(1, "<< /Type /Catalog /Pages 2 0 R /Names << /Dests << /Names [ <FEFF00E9> [3 0 R /Fit] (plain) [3 0 R /FitH 10] ] >> >> >>");
        b.Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        b.Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>");
        long x = b.XrefTable(4);
        b.Trailer("/Size 4 /Root 1 0 R", x);
        using PdfDocument doc = PdfDocument.Open(b.ToArray());
        Assert.Contains("\u00e9", doc.NamedDestinationNames);
        PdfDestination d = Assert.IsType<PdfDestination>(doc.GetNamedDestination("\u00e9"));
        Assert.Equal(0, d.PageIndex);
        Assert.Equal("\u00e9", d.Name);
        Assert.Equal("FitH", doc.GetNamedDestination("plain")!.FitType);
        Assert.Null(doc.GetNamedDestination("missing"));
    }

    [Fact]
    public void RemoteGoToWithANameDestinationReportsTheName()
    {
        var b = new PdfBuilder();
        b.Obj(1, "<< /Type /Catalog /Pages 2 0 R /Outlines 4 0 R >>");
        b.Obj(2, "<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        b.Obj(3, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 200] >>");
        b.Obj(4, "<< /Type /Outlines /First 5 0 R /Last 5 0 R /Count 1 >>");
        b.Obj(5, "<< /Title (T) /Parent 4 0 R /A << /S /GoToR /F (other.pdf) /D (chapter1) >> >>");
        long x = b.XrefTable(6);
        b.Trailer("/Size 6 /Root 1 0 R", x);
        using PdfDocument doc = PdfDocument.Open(b.ToArray());
        PdfAction action = Assert.IsType<PdfAction>(doc.Outline[0].Action);
        PdfDestination d = Assert.IsType<PdfDestination>(action.Destination);
        Assert.Equal("chapter1", d.Name);
        Assert.True(d.IsRemotePage);
        Assert.Equal("other.pdf", action.FileName);
    }

    // ---- filters: Group 3 with byte-aligned return-to-control ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ByteAlignedReturnToControlEndsTheDataWithoutExtraRows(bool eol)
    {
        const int W = 40;
        var rows = new bool[20][];
        for (int y = 0; y < rows.Length; y++)
        {
            rows[y] = new bool[W];
            for (int x = 0; x < W; x++)
            {
                rows[y][x] = (x / (3 + (y % 4))) % 2 == 1;
            }
        }

        var bits = new StringBuilder();
        foreach (bool[] row in rows)
        {
            if (eol)
            {
                while ((bits.Length + 12) % 8 != 0)
                {
                    bits.Append('0');
                }

                bits.Append("000000000001");
            }
            else
            {
                while (bits.Length % 8 != 0)
                {
                    bits.Append('0');
                }
            }

            bool black = false;
            int px = 0;
            while (px < W)
            {
                int run = 0;
                while (px + run < W && row[px + run] == black)
                {
                    run++;
                }

                bits.Append(CcittFax.CodeFor(black, run));
                px += run;
                black = !black;
            }
        }

        // Six EOLs, each preceded by fill bits so that it ends on a byte boundary (ITU-T T.4 4.1.4).
        for (int i = 0; i < 6; i++)
        {
            while ((bits.Length + 12) % 8 != 0)
            {
                bits.Append('0');
            }

            bits.Append("000000000001");
        }

        while (bits.Length % 8 != 0)
        {
            bits.Append('0');
        }

        byte[] data = new byte[bits.Length / 8];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = Convert.ToByte(bits.ToString(i * 8, 8), 2);
        }

        var p = new FilterParameters(K: 0, EndOfLine: eol, EncodedByteAlign: true, CcittColumns: W, Rows: 0, BlackIs1: true);
        FilterResult r = StreamFilters.Decode("CCITTFaxDecode", data, p, DecodeLimits.Default);
        Assert.Equal(20 * ((W + 7) / 8), r.Data.Length);
    }

    // ---- write: an incremental save with no changes ----

    [Fact]
    public void IncrementalSaveWithoutChangesWritesAValidSection()
    {
        byte[] original = PdfBuilder.Simple();
        using PdfDocument doc = PdfDocument.Open(original, new PdfOpenOptions { AllowEditing = true });
        using var ms = new MemoryStream();
        doc.SaveIncremental(ms);
        byte[] saved = ms.ToArray();
        Assert.True(saved.AsSpan(0, original.Length).SequenceEqual(original));
        string appended = Encoding.Latin1.GetString(saved, original.Length, saved.Length - original.Length);
        Assert.DoesNotContain("xref\ntrailer", appended, StringComparison.Ordinal);
        Assert.Contains("xref\n0 1\n0000000000 65535 f \ntrailer", appended, StringComparison.Ordinal);
        using PdfDocument back = PdfDocument.Open(saved);
        Assert.Equal(1, back.PageCount);
        Assert.Equal(2, back.Revisions.Count);
    }

    // ---- interpret: Default colour spaces (ISO 32000-2 8.6.5.6) ----

    private sealed class FillSpaces : PdfDevice
    {
        public List<PdfColorSpaceKind> Kinds { get; } = [];

        public override void FillPath(in PdfPath path, bool evenOdd, in PdfGraphicsState state) => Kinds.Add(state.FillColor.Space.Kind);
    }

    private static List<PdfColorSpaceKind> Fills(string content, string resources)
    {
        byte[] file = TestPdf.Build(content, $"/Resources << {resources} >>");
        using PdfDocument doc = PdfDocument.Open(file);
        var d = new FillSpaces();
        doc.Pages[0].Interpret(d);
        return d.Kinds;
    }

    [Fact]
    public void DefaultColourSpacesReplaceTheDeviceSpacesTheOperatorsSelect()
    {
        const string Cal = "[/CalGray << /WhitePoint [0.9505 1 1.089] /Gamma 1 >>]";
        const string Content = "0.5 g 0 0 10 10 re f /DeviceGray cs 0 0 10 10 re f 1 0 0 rg 0 0 10 10 re f";

        Assert.Equal([PdfColorSpaceKind.DeviceGray, PdfColorSpaceKind.DeviceGray, PdfColorSpaceKind.DeviceRgb], Fills(Content, ""));
        Assert.Equal([PdfColorSpaceKind.CalGray, PdfColorSpaceKind.CalGray, PdfColorSpaceKind.DeviceRgb], Fills(Content, $"/ColorSpace << /DefaultGray {Cal} >>"));

        // An entry with the wrong number of components is ignored.
        Assert.Equal([PdfColorSpaceKind.DeviceGray, PdfColorSpaceKind.DeviceGray, PdfColorSpaceKind.DeviceRgb], Fills(Content, $"/ColorSpace << /DefaultRGB {Cal} >>"));
    }

    // ---- interpret: a font without hinting tables whose name marks it as one that needs its glyph programs ----

    private sealed class Outlines : PdfDevice
    {
        public Dictionary<int, double[]> Points { get; } = [];

        public override void ShowGlyphRun(in PdfGlyphRun run, in PdfGraphicsState state)
        {
            foreach (PdfGlyph g in run.Glyphs.Span)
            {
                Points.TryAdd(g.Code, g.Outline.Points.ToArray());
            }
        }
    }

    [Fact]
    public void TrickyFontWithoutHintingTablesStillRunsItsGlyphPrograms()
    {
        using PdfDocument doc = PdfDocument.Open(Repro("tricky-font-no-hinting-tables.pdf"));
        var o = new Outlines();
        doc.Pages[0].Interpret(o);
        double[] composite = o.Points[67];
        // The composite's program lifts its second component 400 units (0.4 em); stored offsets alone leave it at the base line.
        Assert.Contains(composite.Chunk(2), p => Math.Abs(p[0] - 0.1) < 0.005 && Math.Abs(p[1] - 0.4) < 0.005);
    }

    // ---- appearance: /MK /CA of a check box is a ZapfDingbats string ----

    [Fact]
    public void CheckBoxMarkIsTheZapfDingbatsGlyphOfItsCode()
    {
        using PdfDocument doc = PdfDocument.Open(Repro("checkbox-ca-zapf-code.pdf"));
        var c = new AppearanceGenerationTests.Collector();
        doc.Pages[0].Interpret(c);
        AppearanceGenerationTests.AnnotRecord widget = Assert.Single(c.Records, r => r.Subtype == "Widget");
        Assert.NotEqual(0, widget.Text.Length);
        Assert.DoesNotContain(doc.Diagnostics, d => d.Message.Contains("is not in the ZapfDingbats font", StringComparison.Ordinal));
    }
}

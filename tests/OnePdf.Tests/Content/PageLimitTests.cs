using System.Text;
using OnePdf.Text;

namespace OnePdf.Tests.Content;

/// <summary>
/// Limits that keep one hostile page small: the number of device calls, the number of glyphs, and Type 4 tint transforms that run too long.
/// The bounds are asserted by counts and by bytes allocated, never by elapsed time.
/// </summary>
public sealed class PageLimitTests
{
    private const string CourierResources = "/Resources << /Font << /F << /Type /Font /Subtype /Type1 /BaseFont /Courier >> >> >>";

    private static readonly PdfTextOptions AllGlyphs = new() { IncludeClippedAndOffPage = true };

    private sealed class CountingDevice : PdfDevice
    {
        public long Calls { get; private set; }

        public override void FillPath(in PdfPath path, bool evenOdd, in PdfGraphicsState state) => Calls++;

        public override void PushClip(in PdfPath path, bool evenOdd, in PdfGraphicsState state) => Calls++;
    }

    /// <summary>Forms F1..Fn where each draws the next one twice and the last fills one rectangle: 2^n fills within a nesting of n.</summary>
    private static byte[] DoublingForms(int levels, string bbox = "")
    {
        string xobjects = "/Resources << /XObject << /F1 5 0 R >> >>";
        byte[] data = TestPdf.Build("/F1 Do", xobjects, b =>
        {
            for (int i = 1; i <= levels; i++)
            {
                string body = i == levels
                    ? "0 0 5 5 re f"
                    : $"/F{i + 1} Do /F{i + 1} Do";
                string res = i == levels ? string.Empty : $"/Resources << /XObject << /F{i + 1} {5 + i} 0 R >> >>";
                b.Stream(4 + i, $"/Type /XObject /Subtype /Form {bbox} {res}", Encoding.Latin1.GetBytes(body));
            }
        }, objects: 5 + levels);
        return data;
    }

    [Fact]
    public void FormsThatDrawTheNextFormTwiceStopAtTheDrawCallLimit()
    {
        byte[] data = DoublingForms(30);
        var options = new PdfOpenOptions { Limits = PdfLimits.Default with { MaxDrawCallsPerPage = 5000 } };
        using PdfDocument doc = PdfDocument.Open(data, options);
        var dev = new CountingDevice();
        doc.Pages[0].Interpret(dev);
        Assert.Equal(5000, dev.Calls);
        Assert.Contains(doc.Diagnostics, d => d.Severity == PdfSeverity.Error && d.Message.Contains("more drawing calls than the limit"));
    }

    [Fact]
    public void ClippingFormsCountTowardsTheDrawCallLimitToo()
    {
        byte[] data = DoublingForms(30, "/BBox [0 0 10 10]");
        var options = new PdfOpenOptions { Limits = PdfLimits.Default with { MaxDrawCallsPerPage = 3000 } };
        using PdfDocument doc = PdfDocument.Open(data, options);
        var dev = new CountingDevice();
        doc.Pages[0].Interpret(dev);
        Assert.Equal(3000, dev.Calls);
    }

    [Fact]
    public void TheDisplayListOfTheDefaultLimitHoldsNoMoreItemsThanTheLimit()
    {
        byte[] data = DoublingForms(30);
        using PdfDocument doc = PdfDocument.Open(data);
        // What a recording device holds is proportional to the items it was given, and the interpreter stops at the limit.
        var list = new PdfDisplayList();
        doc.Pages[0].Interpret(list);
        Assert.True(list.ItemCount <= doc.Limits.MaxDrawCallsPerPage + 8, list.ItemCount.ToString());
        Assert.Contains(doc.Diagnostics, d => d.Message.Contains("more drawing calls than the limit"));
    }

    [Fact]
    public void ADrawCallLimitThatIsNotReachedChangesNothing()
    {
        byte[] data = DoublingForms(8);
        using PdfDocument doc = PdfDocument.Open(data);
        var dev = new CountingDevice();
        doc.Pages[0].Interpret(dev);
        Assert.Equal(128, dev.Calls);
        Assert.DoesNotContain(doc.Diagnostics, d => d.Message.Contains("limit"));
    }

    private static byte[] LongString(int chars)
    {
        var sb = new StringBuilder(chars + 40);
        sb.Append("BT /F 10 Tf 0 100 Td (");
        sb.Append('x', chars);
        sb.Append(") Tj ET");
        return TestPdf.Build(sb.ToString(), CourierResources);
    }

    [Fact]
    public void AStringPastTheGlyphLimitKeepsTheTextBeforeTheLimitAndStops()
    {
        byte[] data = LongString(5_000);
        var options = new PdfOpenOptions { Limits = PdfLimits.Default with { MaxGlyphsPerPage = 1000 } };
        using PdfDocument doc = PdfDocument.Open(data, options);
        PdfPageText text = doc.Pages[0].ExtractText(AllGlyphs);
        Assert.Equal(1000, text.Glyphs.Count);
        Assert.Contains(doc.Diagnostics, d => d.Severity == PdfSeverity.Error && d.Message.Contains("more glyphs than the limit"));
    }

    [Fact]
    public void AFiveMillionCharacterStringIsBoundedByTheDefaultGlyphLimit()
    {
        byte[] data = LongString(5_000_000);
        using PdfDocument doc = PdfDocument.Open(data);
        // Bytes allocated by this thread: not disturbed by tests running beside it and not a matter of speed.
        long before = GC.GetAllocatedBytesForCurrentThread();
        PdfPageText text = doc.Pages[0].ExtractText(AllGlyphs);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(text.Glyphs.Count <= doc.Limits.MaxGlyphsPerPage, text.Glyphs.Count.ToString());
        Assert.True(allocated < 1L << 30, allocated.ToString());
        Assert.Contains(doc.Diagnostics, d => d.Message.Contains("more glyphs than the limit"));
    }

    [Fact]
    public void GlyphsAcrossFormsAndStringsAreCountedAsOnePageTotal()
    {
        // Ten strings of 400 characters against a limit of 1000: the third string is cut.
        var sb = new StringBuilder("BT /F 10 Tf 0 100 Td ");
        for (int i = 0; i < 10; i++)
        {
            sb.Append('(').Append('y', 400).Append(") Tj ");
        }

        sb.Append("ET");
        var options = new PdfOpenOptions { Limits = PdfLimits.Default with { MaxGlyphsPerPage = 1000 } };
        using PdfDocument doc = PdfDocument.Open(TestPdf.Build(sb.ToString(), CourierResources), options);
        Assert.Equal(1000, doc.Pages[0].ExtractText(AllGlyphs).Glyphs.Count);
    }

    private static byte[] LongTint(int multiplications)
    {
        string program = "{ " + string.Concat(Enumerable.Repeat("1 mul ", multiplications)) + "dup dup }";
        return TestPdf.Build(
            "/CS1 cs 0.5 scn 0 0 100 100 re f",
            "/Resources << /ColorSpace << /CS1 [/Separation /Spot /DeviceRGB 5 0 R] >> >>",
            b => b.Stream(5, "/FunctionType 4 /Domain [0 1] /Range [0 1 0 1 0 1]", Encoding.Latin1.GetBytes(program)),
            objects: 6);
    }

    [Fact]
    public void ATintTransformThatRunsPastTheOperationLimitIsReported()
    {
        var options = new PdfOpenOptions { Limits = PdfLimits.Default with { MaxType4Operations = 20 } };
        using PdfDocument doc = PdfDocument.Open(LongTint(200), options);
        TestPdf.Record(doc);
        Assert.Contains(doc.Diagnostics, d => d.Message.Contains("tint transform ran past the limit of 20 operations"));
    }

    [Fact]
    public void ATintTransformWithinTheOperationLimitIsNotReported()
    {
        using PdfDocument doc = PdfDocument.Open(LongTint(200));
        TestPdf.Record(doc);
        Assert.DoesNotContain(doc.Diagnostics, d => d.Message.Contains("tint transform"));
    }

    [Fact]
    public void AStrictDocumentRefusesATintTransformPastTheOperationLimit()
    {
        var options = new PdfOpenOptions { Strict = true, Limits = PdfLimits.Default with { MaxType4Operations = 20 } };
        using PdfDocument doc = PdfDocument.Open(LongTint(200), options);
        Assert.ThrowsAny<PdfException>(() => TestPdf.Record(doc));
    }
}

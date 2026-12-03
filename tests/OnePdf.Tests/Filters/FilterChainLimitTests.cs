using System.Text;
using OnePdf.Filters;

namespace OnePdf.Tests.Filters;

/// <summary>The length of a <c>/Filter</c> array is bounded once, before any stage runs (ISO 32000-2 7.4).</summary>
public class FilterChainLimitTests
{
    private static byte[] DocWithChain(int filters)
    {
        var names = new StringBuilder("/Filter [");
        for (int i = 0; i < filters; i++)
        {
            names.Append("/ASCIIHexDecode ");
        }

        names.Append(']');
        var b = new PdfBuilder();
        b.BasicPages();
        b.Stream(4, names.ToString(), Encoding.ASCII.GetBytes(">"));
        long x = b.XrefTable(5);
        b.Trailer("/Size 5 /Root 1 0 R", x);
        return b.ToArray();
    }

    [Fact]
    public void LongFilterArrayIsALimitErrorThatCostsNothingPerName()
    {
        using PdfDocument doc = PdfDocument.Open(DocWithChain(16_000));
        var stream = (PdfStream)doc.GetObject(4)!;
        GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        var ex = Assert.Throws<PdfLimitException>(() => stream.GetDecodedBytes());
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(4, ex.ObjectNumber);
        // Running the stages cost about 16 KB each (over 256 MB); the bound leaves only the name list and the parameter array.
        Assert.True(allocated < 4L << 20, "allocated " + allocated);
    }

    [Fact]
    public void ChainAtTheBoundDecodesAndOneMoreDoesNot()
    {
        PdfLimits lim = PdfLimits.Default;
        Assert.Equal(32, lim.MaxFilterChainLength);
        using (PdfDocument ok = PdfDocument.Open(DocWithChain(lim.MaxFilterChainLength)))
        {
            Assert.Empty(((PdfStream)ok.GetObject(4)!).GetDecodedBytes().ToArray());
        }

        using PdfDocument over = PdfDocument.Open(DocWithChain(lim.MaxFilterChainLength + 1));
        Assert.Throws<PdfLimitException>(() => ((PdfStream)over.GetObject(4)!).GetDecodedBytes());
    }

    [Fact]
    public void BoundCanBeRaisedOrRemoved()
    {
        var opt = new PdfOpenOptions { Limits = PdfLimits.Default with { MaxFilterChainLength = 100 } };
        using PdfDocument doc = PdfDocument.Open(DocWithChain(100), opt);
        Assert.Empty(((PdfStream)doc.GetObject(4)!).GetDecodedBytes().ToArray());

        var open = new PdfOpenOptions { Limits = PdfLimits.Unrestricted };
        using PdfDocument all = PdfDocument.Open(DocWithChain(2_000), open);
        Assert.Empty(((PdfStream)all.GetObject(4)!).GetDecodedBytes().ToArray());
    }

    [Fact]
    public void UnboundedChainWorkIsLinearInTheNumberOfFilters()
    {
        byte[] data = Encoding.ASCII.GetBytes(">");
        long Measure(int n)
        {
            string[] names = [.. Enumerable.Repeat("ASCIIHexDecode", n)];
            GC.Collect();
            long before = GC.GetAllocatedBytesForCurrentThread();
            FilterResult r = StreamFilters.DecodeChain(names, null, data, DecodeLimits.Unrestricted);
            Assert.Empty(r.Data.ToArray());
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Measure(10); // warm up
        long small = Measure(1_000);
        long large = Measure(8_000);
        Assert.True(large < small * 10, $"1000 filters allocated {small}, 8000 allocated {large}");
        Assert.True(large < 8_000L * 1024, "allocated " + large);
    }

    [Fact]
    public void ChainBoundAppliesToInlineStyleCallersToo()
    {
        string[] names = [.. Enumerable.Repeat("ASCIIHexDecode", 33)];
        FilterResult r = StreamFilters.DecodeChain(names, null, Encoding.ASCII.GetBytes(">"), DecodeLimits.Default);
        Assert.NotEqual(0, (int)(r.Issues & FilterIssues.LimitExceeded));
        Assert.Empty(r.Data.ToArray());
    }
}

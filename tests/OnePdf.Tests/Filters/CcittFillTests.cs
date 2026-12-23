using System.Text;
using OnePdf.Filters;
using OnePdf.Tests.Images;

namespace OnePdf.Tests.Filters;

/// <summary>Fill bits, optional EOL codes and zero bytes around Group 3 rows (ITU-T T.4 4.1, ISO 32000-2 7.4.6).</summary>
public class CcittFillTests
{
    private const int W = 32;
    private const int H = 16;
    private const string Eol = "000000000001";

    // Row y is 4+y white, 4 black, 24-y white. These are the white codes for runs 0 to 28 (ITU-T T.4 Table 2); black 4 is 011.
    private static string OneDimensional(int y) => CcittFax.CodeFor(false, 4 + y) + "011" + CcittFax.CodeFor(false, 24 - y);

    // The same row coded against the one above: both changes moved right by one (VR1, VR1), then V0 to the edge.
    private const string TwoDimensional = "011" + "011" + "1";

    private static bool IsOneDimensional(int k, int y) => k == 0 || y % k == 0;

    private static string Row(int k, int y) => IsOneDimensional(k, y) ? OneDimensional(y) : TwoDimensional;

    private static string Marker(int k, int y) => k == 0 ? Eol : Eol + (IsOneDimensional(k, y) ? "1" : "0");

    private static string Rtc(int k, int fill) => string.Concat(Enumerable.Repeat(new string('0', fill) + (k == 0 ? Eol : Eol + "1"), 6));

    private static byte[] Bytes(string bits)
    {
        var o = new byte[(bits.Length + 7) / 8];
        for (int i = 0; i < bits.Length; i++)
        {
            if (bits[i] == '1')
            {
                o[i >> 3] |= (byte)(0x80 >> (i & 7));
            }
        }

        return o;
    }

    private sealed record Sample(byte[] Data, bool ByteAlign = false);

    private static Sample Build(string layout, int k)
    {
        var b = new StringBuilder();
        void PadTo(int remainder)
        {
            while (b.Length % 8 != remainder)
            {
                b.Append('0');
            }
        }

        for (int y = 0; y < H; y++)
        {
            switch (layout)
            {
                case "fill0" or "fill1" or "fill7" or "fill16" or "fill200":
                    b.Append('0', int.Parse(layout[4..])).Append(Marker(k, y));
                    break;
                case "no-rtc" or "rtc-fill" or "zeros-tail":
                    b.Append("000").Append(Marker(k, y));
                    break;
                case "some-eol":
                    b.Append(y % 3 == 0 ? "000" + Marker(k, y) : "");
                    break;
                case "some-eol-no-fill":
                    b.Append(y % 3 == 0 ? Marker(k, y) : "");
                    break;
                case "align-no-eol":
                    PadTo(0);
                    break;
                case "align-eol-ends-on-byte" or "eol-ends-on-byte-align-undeclared":
                    PadTo((8 - (Marker(k, y).Length % 8)) % 8);
                    b.Append(Marker(k, y));
                    break;
                case "align-eol-starts-on-byte":
                    PadTo(0);
                    b.Append(Marker(k, y));
                    break;
            }

            b.Append(Row(k, y));
        }

        if (layout is "fill0" or "fill1" or "fill7" or "fill16" or "fill200" or "some-eol" or "some-eol-no-fill"
            or "align-eol-ends-on-byte" or "eol-ends-on-byte-align-undeclared" or "align-eol-starts-on-byte")
        {
            b.Append(Rtc(k, 0));
        }
        else if (layout == "rtc-fill")
        {
            b.Append(Rtc(k, 3));
        }

        if (layout is "zeros-tail" or "align-no-eol")
        {
            PadTo(0);
            b.Append('0', 320);
        }

        bool align = layout is "align-no-eol" or "align-eol-ends-on-byte" or "align-eol-starts-on-byte";
        return new Sample(Bytes(b.ToString()), align);
    }

    private static FilterResult Decode(byte[] data, int k, bool blackIs1 = true, int rows = 0, bool endOfBlock = true, bool byteAlign = false, bool endOfLine = false)
    {
        var p = new FilterParameters(K: k, EndOfLine: endOfLine, EncodedByteAlign: byteAlign, CcittColumns: W, Rows: rows, EndOfBlock: endOfBlock, BlackIs1: blackIs1);
        return StreamFilters.Decode("CCITTFaxDecode", data, p, DecodeLimits.Default);
    }

    // The rows (by index) that differ from the picture.
    private static int[] WrongRows(FilterResult r, bool blackIs1 = true)
    {
        var wrong = new List<int>();
        ReadOnlySpan<byte> data = r.Data.Span;
        for (int y = 0; y < data.Length / 4; y++)
        {
            uint black = 0xF000_0000u >> (4 + y);
            uint expected = blackIs1 ? black : ~black;
            if (System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data[(y * 4)..]) != expected)
            {
                wrong.Add(y);
            }
        }

        return [.. wrong];
    }

    private static void AssertPicture(FilterResult r, bool blackIs1, string what)
    {
        Assert.True(r.IsClean, what + ": " + r.Message);
        Assert.True(r.Data.Length == 4 * H, $"{what}: {r.Data.Length / 4} rows");
        Assert.True(WrongRows(r, blackIs1).Length == 0, what + ": wrong rows " + string.Join(",", WrongRows(r, blackIs1)));
    }

    [Theory]
    [InlineData("fill0")]
    [InlineData("fill1")]
    [InlineData("fill7")]
    [InlineData("fill16")]
    [InlineData("fill200")]
    [InlineData("no-rtc")]
    [InlineData("rtc-fill")]
    [InlineData("zeros-tail")]
    [InlineData("some-eol")]
    [InlineData("some-eol-no-fill")]
    [InlineData("align-no-eol")]
    [InlineData("align-eol-ends-on-byte")]
    [InlineData("eol-ends-on-byte-align-undeclared")]
    [InlineData("align-eol-starts-on-byte")]
    [InlineData("no-eol-zeros-tail")]
    public void ValidLayoutsDecodeEveryRow(string layout)
    {
        foreach (int k in new[] { 0, 4 })
        {
            Sample s = layout == "no-eol-zeros-tail"
                ? new Sample([.. Bytes(string.Concat(Enumerable.Range(0, H).Select(y => Row(k, y)))), .. new byte[40]])
                : Build(layout, k);
            foreach (bool blackIs1 in new[] { true, false })
            {
                foreach (int rows in new[] { 0, H })
                {
                    foreach (bool endOfBlock in new[] { true, false })
                    {
                        FilterResult r = Decode(s.Data, k, blackIs1, rows, endOfBlock, s.ByteAlign);
                        AssertPicture(r, blackIs1, $"{layout} K={k} BlackIs1={blackIs1} Rows={rows} EndOfBlock={endOfBlock}");
                    }
                }
            }
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public void VeryLongFillIsSkipped(int k, bool endOfLine)
    {
        string fill = new('0', 1 << 22);
        var b = new StringBuilder();
        for (int y = 0; y < H; y++)
        {
            b.Append(y is 0 or 9 ? fill : "").Append(Marker(k, y)).Append(Row(k, y));
        }

        b.Append(fill);
        AssertPicture(Decode(Bytes(b.ToString()), k, endOfLine: endOfLine), true, "long fill");
    }

    private static byte[] WithRowSeven(int k, string replacement, int fill) =>
        Bytes(string.Concat(Enumerable.Range(0, H).Select(y => new string('0', fill) + Marker(k, y) + (y == 7 ? replacement : Row(k, y)))) + Rtc(k, 0));

    [Theory]
    [InlineData(0, 0, "0000000011111111")]
    [InlineData(0, 3, "0000000011111111")]
    [InlineData(4, 3, "0000000011111111")]
    [InlineData(0, 0, "0000000000000000000000000000000000000000")]
    [InlineData(0, 3, "0000000000000000000000000000000000000000")]
    [InlineData(4, 0, "0000000000000000000000000000000000000000")]
    [InlineData(4, 3, "0000000000000000000000000000000000000000")]
    [InlineData(0, 0, "00000")]
    [InlineData(0, 0, "")]
    public void ADamagedOrLostRowIsReportedAndTheOthersSurvive(int k, int fill, string rowSeven)
    {
        FilterResult r = Decode(WithRowSeven(k, rowSeven, fill), k, rows: H);
        if (rowSeven.Length == 0 && fill == 0)
        {
            // Two EOLs back to back are a return-to-control code: the data ends there.
            Assert.True((r.Issues & FilterIssues.Truncated) != 0, r.Message);
            Assert.Equal(7 * 4, r.Data.Length);
            Assert.Empty(WrongRows(r));
            return;
        }

        Assert.True((r.Issues & FilterIssues.DataError) != 0, r.Message);
        Assert.Equal(H * 4, r.Data.Length);
        Assert.Equal([7], WrongRows(r));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void TruncatedDataKeepsWholeRowsAndIsReported(int k)
    {
        string bits = string.Concat(Enumerable.Range(0, 8).Select(y => "000" + Marker(k, y) + Row(k, y))) + "000" + Marker(k, 8) + Row(k, 8)[..5];
        FilterResult r = Decode(Bytes(bits), k, rows: H);
        Assert.True((r.Issues & FilterIssues.Truncated) != 0, r.Message);
        Assert.InRange(r.Data.Length, 8 * 4, 9 * 4);
        Assert.All(WrongRows(r), y => Assert.Equal(8, y));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    public void ZerosOnlyIsReportedWhenRowsAreDeclared(int k, bool endOfLine)
    {
        FilterResult r = Decode(new byte[60], k, rows: H, endOfLine: endOfLine);
        Assert.True((r.Issues & FilterIssues.Truncated) != 0, r.Message);
        Assert.Equal(0, r.Data.Length);

        // Without /Rows the image's /Height is what declares them.
        using ImageKit.Result image = ImageKit.Make(
            $"/Width {W} /Height {H} /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /CCITTFaxDecode /DecodeParms << /K {k} /Columns {W} >>", new byte[60]);
        Assert.Contains(image.Warnings, m => m.Contains("missing samples", StringComparison.Ordinal));
    }
}

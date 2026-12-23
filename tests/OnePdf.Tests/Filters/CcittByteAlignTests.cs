using System.Text;
using OnePdf.Filters;

namespace OnePdf.Tests.Filters;

/// <summary>
/// Byte-aligned Group 3 data (ISO 32000-2 Table 11, ITU-T T.4 4.1), where the padding before a row and the zeros that begin its
/// first code word can look like an EOL.
/// </summary>
public class CcittByteAlignTests
{
    private const string Eol = "000000000001";
    private const int Wide = 2624;

    private sealed record Picture(int Width, byte[] Data, byte[] Expected, int Rows, int Paddings);

    // A run of any length: 2560 make-up codes, then the usual make-up and terminating codes.
    private static string Run(bool black, int run)
    {
        var b = new StringBuilder();
        while (run > 2560)
        {
            b.Append("000000011111");
            run -= 2560;
        }

        return b.Append(CcittFax.CodeFor(black, run)).ToString();
    }

    // White, black, white. The 2-D form uses horizontal mode twice, so it does not depend on the row above.
    private static string Code(bool oneDimensional, int width, int white, int black) => oneDimensional
        ? Run(false, white) + Run(true, black) + Run(false, width - white - black)
        : "001" + Run(false, white) + Run(true, black) + "001" + Run(false, width - white - black) + Run(true, 0);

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

    private static void PadTo(StringBuilder b, int remainder)
    {
        while (b.Length % 8 != remainder)
        {
            b.Append('0');
        }
    }

    // Every first white run in <paramref name="firstRuns"/> (plus 0 to 63) on a one-dimensional row after every padding length
    // from 0 to 7: each row's length is chosen so that the next one-dimensional row gets the padding wanted.
    private static Picture Build(string layout, int k, int width, int[] firstRuns)
    {
        int oneDimensionalRows = firstRuns.Length * 8;
        int rows = k == 0 ? oneDimensionalRows : oneDimensionalRows * k;
        var b = new StringBuilder();
        var expected = new byte[rows * ((width + 7) / 8)];
        var paddings = new HashSet<(int Run, int Padding)>(); // before each one-dimensional row without its EOL
        for (int y = 0; y < rows; y++)
        {
            bool oneD = k == 0 || y % k == 0;
            int n = k == 0 ? y : y / k;
            int next = k == 0 ? y + 1 : (y / k) + 1;
            bool nextOneD = k == 0 || (y + 1) % k == 0;
            int padding = (8 - (b.Length % 8)) % 8;
            string marker = k == 0 ? Eol : Eol + (oneD ? "1" : "0");
            switch (layout)
            {
                case "no-eol":
                    PadTo(b, 0);
                    break;
                case "eol-ends-on-byte":
                    PadTo(b, (8 - (marker.Length % 8)) % 8);
                    b.Append(marker);
                    break;
                case "eol-starts-on-byte":
                    PadTo(b, 0);
                    b.Append(marker);
                    break;
            }

            (int white, int black, string code) = (0, 0, "");
            int base0 = firstRuns[oneD ? n % firstRuns.Length : (n + 3) % firstRuns.Length];
            int target = (8 - (next % 8)) % 8;
            bool found = false;
            for (int extra = 0; extra < (base0 < 64 ? 1 : 64) && !found; extra++)
            {
                for (black = 1; black <= 40 && !found; black++)
                {
                    white = base0 + extra;
                    code = Code(oneD, width, white, black);
                    found = !nextOneD || (b.Length + code.Length) % 8 == target;
                    if (found)
                    {
                        break;
                    }
                }

                if (found)
                {
                    break;
                }
            }

            // A short first run leaves few lengths to choose from; the padding is then whatever comes out.
            if (oneD)
            {
                paddings.Add((base0, padding));
            }

            b.Append(code);
            for (int x = white; x < white + black; x++)
            {
                expected[(y * ((width + 7) / 8)) + (x / 8)] |= (byte)(0x80 >> (x % 8));
            }
        }

        return new Picture(width, Bytes(b.ToString()), expected, rows, paddings.Count);
    }

    private static readonly int[] MakeUpRuns = [.. Enumerable.Range(0, 13).Select(i => 1792 + (64 * i))];

    // White terminating codes that begin with four or more zeros: they need no wide image to be mistaken.
    private static readonly int[] ShortRuns = [19, 20, 21, 22, 23, 24, 26, 27, 28, 29, 30, 31, 32];

    private static FilterResult Decode(byte[] data, int k, int width, int rows = 0, bool endOfLine = false, bool endOfBlock = false)
    {
        var p = new FilterParameters(K: k, EndOfLine: endOfLine, EncodedByteAlign: true, CcittColumns: width, Rows: rows, EndOfBlock: endOfBlock, BlackIs1: true);
        return StreamFilters.Decode("CCITTFaxDecode", data, p, DecodeLimits.Default);
    }

    private static void AssertPicture(Picture picture, FilterResult r, string what)
    {
        Assert.True(r.IsClean, what + ": " + r.Message);
        int rowBytes = (picture.Width + 7) / 8;
        Assert.True(r.Data.Length == picture.Expected.Length, $"{what}: {r.Data.Length / rowBytes} of {picture.Rows} rows");
        for (int y = 0; y < picture.Rows; y++)
        {
            Assert.True(r.Data.Span.Slice(y * rowBytes, rowBytes).SequenceEqual(picture.Expected.AsSpan(y * rowBytes, rowBytes)), $"{what}: row {y}");
        }
    }

    [Theory]
    [InlineData("no-eol", 0, false)]
    [InlineData("no-eol", 4, false)]
    [InlineData("eol-ends-on-byte", 0, false)]
    [InlineData("eol-ends-on-byte", 0, true)]
    [InlineData("eol-ends-on-byte", 4, false)]
    [InlineData("eol-ends-on-byte", 4, true)]
    [InlineData("eol-starts-on-byte", 0, false)]
    [InlineData("eol-starts-on-byte", 0, true)]
    [InlineData("eol-starts-on-byte", 4, false)]
    [InlineData("eol-starts-on-byte", 4, true)]
    public void PaddingAndEolAreToldApart(string layout, int k, bool endOfLine)
    {
        foreach ((int width, int[] runs) in new[] { (64, ShortRuns), (Wide, MakeUpRuns), (10208, MakeUpRuns) })
        {
            Picture picture = Build(layout, k, width, runs);
            if (layout == "no-eol" && runs == MakeUpRuns)
            {
                Assert.Equal(runs.Length * 8, picture.Paddings); // every run after every padding length
            }

            string rtc = string.Concat(Enumerable.Repeat(k == 0 ? Eol : Eol + "1", 6));
            byte[][] endings = [picture.Data, [.. picture.Data, .. Bytes(rtc)], [.. picture.Data, .. new byte[40]]];
            for (int e = 0; e < endings.Length; e++)
            {
                foreach (int rows in new[] { 0, picture.Rows })
                {
                    AssertPicture(picture, Decode(endings[e], k, width, rows, endOfLine, endOfBlock: e == 1), $"{layout} K={k} width={width} ending={e} Rows={rows}");
                }
            }
        }
    }

    private static List<byte[]> EqualRows(int count) => [.. Enumerable.Range(0, count).Select(_ => Bytes(Code(true, Wide, 1792, 5)))];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void TruncatedRowWithoutEolIsReported(int bytesKept)
    {
        // The row is longer than three bytes, so every cut here is inside it.
        List<byte[]> rows = EqualRows(4);
        rows[^1] = rows[^1][..bytesKept];
        foreach (int declared in new[] { 0, 4 })
        {
            FilterResult r = Decode([.. rows.SelectMany(x => x)], 0, Wide, declared);
            Assert.True((r.Issues & (FilterIssues.Truncated | FilterIssues.DataError)) != 0, $"Rows={declared}: {r.Message}");
            Assert.InRange(r.Data.Length, 3 * (Wide / 8), 4 * (Wide / 8));
        }
    }

    [Fact]
    public void DamagedRowWithoutEolIsReported()
    {
        List<byte[]> rows = EqualRows(6);
        rows[2] = [0x01, 0xFF, 0xFF, 0xFF];
        FilterResult r = Decode([.. rows.SelectMany(x => x)], 0, Wide, 6);
        Assert.True((r.Issues & FilterIssues.DataError) != 0, r.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DamagedRowBetweenEolsIsReportedAndTheOthersSurvive(bool endOfLine)
    {
        // Each EOL ends on a byte boundary and could, after the first, also be padding.
        string good = Code(true, Wide, 1792, 5);
        var b = new StringBuilder();
        for (int y = 0; y < 8; y++)
        {
            PadTo(b, 4);
            b.Append(Eol).Append(y == 3 ? "0000000111111111" : good);
        }

        FilterResult r = Decode(Bytes(b.ToString()), 0, Wide, 8, endOfLine);
        Assert.True((r.Issues & FilterIssues.DataError) != 0, r.Message);
        Assert.Equal(8 * (Wide / 8), r.Data.Length);
        ReadOnlySpan<byte> data = r.Data.Span;
        for (int y = 0; y < 8; y++)
        {
            Assert.Equal(0xF8, data[(y * (Wide / 8)) + (1792 / 8)]);
        }
    }
}

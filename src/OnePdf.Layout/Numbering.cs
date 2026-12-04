using System.Globalization;
using System.Text;

namespace OnePdf.Layout;

/// <summary>How a counter is written: page numbers, list markers.</summary>
public enum NumberingStyle
{
    /// <summary>1, 2, 3, ...</summary>
    Arabic = 0,

    /// <summary>a, b, ..., z, aa, bb, ..., zz, aaa, ... (the letter repeats, as ISO 32000-2 12.4.2 writes page labels).</summary>
    LowerLetters,

    /// <summary>A, B, ..., Z, AA, BB, ..., ZZ, AAA, ...</summary>
    UpperLetters,

    /// <summary>i, ii, iii, iv, ... Numbers above 3999 are written in decimal.</summary>
    LowerRoman,

    /// <summary>I, II, III, IV, ... Numbers above 3999 are written in decimal.</summary>
    UpperRoman,
}

internal static class Numbering
{
    /// <summary>Writes <paramref name="n"/> in <paramref name="style"/>. Zero and negative numbers are always decimal, since the other styles have no sign or zero.</summary>
    public static string Format(long n, NumberingStyle style)
    {
        if (n <= 0 || style == NumberingStyle.Arabic)
        {
            return n.ToString(CultureInfo.InvariantCulture);
        }

        switch (style)
        {
            case NumberingStyle.LowerLetters:
                return Letters(n, 'a');
            case NumberingStyle.UpperLetters:
                return Letters(n, 'A');
            default:
                if (n > 3999)
                {
                    return n.ToString(CultureInfo.InvariantCulture);
                }

                string roman = Roman((int)n);
                return style == NumberingStyle.LowerRoman ? roman.ToLowerInvariant() : roman;
        }
    }

    public static PdfPageLabelStyle LabelStyle(NumberingStyle style) => style switch
    {
        NumberingStyle.LowerLetters => PdfPageLabelStyle.LowerLetters,
        NumberingStyle.UpperLetters => PdfPageLabelStyle.UpperLetters,
        NumberingStyle.LowerRoman => PdfPageLabelStyle.LowerRoman,
        NumberingStyle.UpperRoman => PdfPageLabelStyle.UpperRoman,
        _ => PdfPageLabelStyle.Arabic,
    };

    // ISO 32000-2 12.4.2 (Table 159): 1 to 26 is a to z, 27 to 52 is aa to zz, 53 to 78 is aaa to zzz.
    private static string Letters(long n, char a)
    {
        long repeat = ((n - 1) / 26) + 1;
        char c = (char)(a + (int)((n - 1) % 26));
        return new string(c, (int)Math.Min(repeat, 100_000));
    }

    private static string Roman(int n)
    {
        ReadOnlySpan<int> values = [1000, 900, 500, 400, 100, 90, 50, 40, 10, 9, 5, 4, 1];
        string[] symbols = ["M", "CM", "D", "CD", "C", "XC", "L", "XL", "X", "IX", "V", "IV", "I"];
        var sb = new StringBuilder();
        for (int i = 0; i < values.Length; i++)
        {
            while (n >= values[i])
            {
                sb.Append(symbols[i]);
                n -= values[i];
            }
        }

        return sb.ToString();
    }
}

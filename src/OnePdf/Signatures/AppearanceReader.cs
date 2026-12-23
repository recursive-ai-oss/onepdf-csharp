using System.Buffers;
using System.Globalization;
using System.Text;

namespace OnePdf.Internal;

/// <summary>
/// What an appearance may hold besides graphics and text state, path building, clipping, <c>n</c>, plain colours, text position
/// and marked content, which never paint.
/// </summary>
[Flags]
internal enum AppearanceAllows
{
    None = 0,

    /// <summary>The operators that fill and stroke paths.</summary>
    Paint = 1,

    /// <summary>Strings, arrays for <c>TJ</c> and the operators that show text.</summary>
    Text = 2,

    /// <summary><c>Do</c>; the caller judges what it draws.</summary>
    Forms = 4,

    /// <summary><c>gs</c>.</summary>
    States = 8,

    /// <summary>Colour operators with a name as operand.</summary>
    NamedColours = 16,

    /// <summary>
    /// <c>q</c> and <c>Q</c> balance, never below the start, at most eight deep and not within a text object; no number is above
    /// 32,767 in size, and there is at most one <c>cm</c>. What keeps a viewer inside the appearance's box.
    /// </summary>
    Contained = 32,

    /// <summary>Every operator but inline images, with any well-formed operand: only its shape is judged.</summary>
    AnyWellFormed = 64,
}

/// <summary>
/// Reads the content of an appearance with no tolerance at all. Viewers read damaged content in different ways, so anything this
/// reader does not know fails: it is not the library's content lexer, which is built to make sense of broken files.
/// </summary>
internal static class AppearanceReader
{
    /// <summary>An added widget, or a field that was empty when signed: nothing may be painted.</summary>
    public const AppearanceAllows Nothing = AppearanceAllows.Forms | AppearanceAllows.States | AppearanceAllows.NamedColours;

    /// <summary>The new appearance of a filled field.</summary>
    public const AppearanceAllows FillLook = AppearanceAllows.Paint | AppearanceAllows.Text | AppearanceAllows.Contained;

    /// <summary>The appearance of a later signature the caller trusts.</summary>
    public const AppearanceAllows Trusted = Nothing | AppearanceAllows.Paint | AppearanceAllows.Text | AppearanceAllows.AnyWellFormed;

    /// <summary>The largest number a contained appearance, its <c>/BBox</c> or its <c>/Matrix</c> may hold.</summary>
    public const double MaxContainedNumber = 32767;

    private const int MaxOperands = 34;
    private const int MaxSaveDepth = 8;
    private const int MaxNesting = 32;
    private const int MaxNumberLength = 32;

    private static readonly SearchValues<byte> White = SearchValues.Create("\0\t\n\f\r "u8);
    private static readonly SearchValues<byte> Delimiters = SearchValues.Create("()<>[]{}/%"u8);
    private static readonly SearchValues<byte> NumberBytes = SearchValues.Create("+-.0123456789"u8);
    private static readonly SearchValues<byte> PlainNameBytes = SearchValues.Create("+-._0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"u8);
    private static readonly SearchValues<byte> OperatorBytes = SearchValues.Create("*'\"01ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"u8);
    private static readonly SearchValues<byte> HexBytes = SearchValues.Create("\0\t\n\f\r 0123456789ABCDEFabcdef"u8);

    /// <summary>
    /// Whether the content holds only what <paramref name="allows"/> lets through, each operator with the operands it takes. The
    /// forms it draws and the fonts it selects are added to <paramref name="forms"/> and <paramref name="fonts"/>.
    /// </summary>
    public static bool Reads(ReadOnlySpan<byte> data, AppearanceAllows allows, List<string> forms, List<string> fonts)
    {
        bool text = (allows & AppearanceAllows.Text) != 0;
        bool any = (allows & AppearanceAllows.AnyWellFormed) != 0;
        bool contained = (allows & AppearanceAllows.Contained) != 0;
        Span<char> operands = stackalloc char[MaxOperands]; // n number, N name, s string, a array, d dictionary.
        Span<char> open = stackalloc char[MaxNesting];      // The arrays and dictionaries not yet closed.
        int count = 0, depth = 0, saved = 0, transforms = 0;
        bool inText = false;
        string? name = null;
        int i = 0;
        while (i < data.Length)
        {
            byte b = data[i];
            char operand;
            bool mustEnd = false; // A number, name or operator has to end where no viewer can read on.
            if (White.Contains(b))
            {
                i++;
                continue;
            }

            if (b == '%')
            {
                int end = data[i..].IndexOfAny((byte)'\r', (byte)'\n');
                end = end < 0 ? data.Length : i + end;
                if (!any && !IsPrintable(data[i..end]))
                {
                    return false;
                }

                i = end;
                continue;
            }

            if (NumberBytes.Contains(b))
            {
                int length = data[i..].IndexOfAnyExcept(NumberBytes);
                length = length < 0 ? data.Length - i : length;
                if (length > MaxNumberLength || !IsNumber(data.Slice(i, length), out double value) || (contained && Math.Abs(value) > MaxContainedNumber))
                {
                    return false;
                }

                i += length;
                operand = 'n';
                mustEnd = true;
            }
            else if (b == '/')
            {
                int start = ++i;
                while (i < data.Length && (any ? !White.Contains(data[i]) && !Delimiters.Contains(data[i]) : PlainNameBytes.Contains(data[i])))
                {
                    i++;
                }

                if (i == start && !any)
                {
                    return false;
                }

                name = Encoding.Latin1.GetString(data[start..i]);
                operand = 'N';
                mustEnd = true;
            }
            else if (b == '(' && text)
            {
                if (!SkipString(data, ref i, any))
                {
                    return false;
                }

                operand = 's';
            }
            else if (b == '<' && i + 1 < data.Length && data[i + 1] == '<' && any)
            {
                if (depth == MaxNesting)
                {
                    return false;
                }

                open[depth++] = 'd';
                i += 2;
                continue;
            }
            else if (b == '>' && i + 1 < data.Length && data[i + 1] == '>' && depth > 0 && open[depth - 1] == 'd')
            {
                depth--;
                i += 2;
                operand = 'd';
            }
            else if (b == '<' && text)
            {
                int length = data[(i + 1)..].IndexOfAnyExcept(HexBytes);
                if (length < 0 || data[i + 1 + length] != '>')
                {
                    return false;
                }

                i += length + 2;
                operand = 's';
            }
            else if (b == '[' && text)
            {
                if (depth == (any ? MaxNesting : 1))
                {
                    return false;
                }

                open[depth++] = 'a';
                i++;
                continue;
            }
            else if (b == ']' && depth > 0 && open[depth - 1] == 'a')
            {
                depth--;
                i++;
                operand = 'a';
            }
            else
            {
                int length = data[i..].IndexOfAnyExcept(OperatorBytes);
                length = length < 0 ? data.Length - i : length;
                if (length is 0 or > 5 || !Ends(data, i + length, inArray: false))
                {
                    return false;
                }

                string word = Encoding.Latin1.GetString(data.Slice(i, length));
                i += length;
                if (depth > 0)
                {
                    if (any && word is "true" or "false" or "null")
                    {
                        continue;
                    }

                    return false;
                }

                if (!Fits(word, operands[..count], allows))
                {
                    return false;
                }

                switch (word)
                {
                    case "q" or "Q" when contained:
                        saved += word == "q" ? 1 : -1;
                        if (inText || saved is < 0 or > MaxSaveDepth)
                        {
                            return false;
                        }

                        break;
                    // Two very large ones make some viewers give up on the page.
                    case "cm" when contained && ++transforms > 1:
                        return false;
                    case "BT":
                        inText = true;
                        break;
                    case "ET":
                        inText = false;
                        break;
                    case "Do":
                        forms.Add(name!);
                        break;
                    case "Tf":
                        fonts.Add(name!);
                        break;
                }

                count = 0;
                continue;
            }

            if (mustEnd && !Ends(data, i, depth > 0))
            {
                return false;
            }

            if (depth > 0)
            {
                // TJ takes numbers and strings (ISO 32000-2 9.4.3).
                if (!any && operand is not ('n' or 's'))
                {
                    return false;
                }
            }
            else if (count == MaxOperands)
            {
                return false;
            }
            else
            {
                operands[count++] = operand;
            }
        }

        return depth == 0 && count == 0 && (!contained || saved == 0);
    }

    private static bool Ends(ReadOnlySpan<byte> data, int at, bool inArray) =>
        at >= data.Length || White.Contains(data[at]) || data[at] is (byte)'/' or (byte)'%' || (inArray && data[at] is (byte)'(' or (byte)'<' or (byte)'[' or (byte)']' or (byte)'>');

    private static bool IsPrintable(ReadOnlySpan<byte> comment)
    {
        foreach (byte c in comment)
        {
            if (c is not ((>= 0x20 and <= 0x7E) or 9))
            {
                return false;
            }
        }

        return true;
    }

    // [+-]?(digits(.digits*)?|.digits)
    private static bool IsNumber(ReadOnlySpan<byte> word, out double value)
    {
        ReadOnlySpan<byte> rest = word[0] is (byte)'+' or (byte)'-' ? word[1..] : word;
        value = 0;
        return rest.Length > 0 && rest.IndexOfAny((byte)'+', (byte)'-') < 0 && rest.Count((byte)'.') <= 1 && !rest.SequenceEqual("."u8)
            && double.TryParse(word, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
    }

    // A literal string (ISO 32000-2 7.3.4.2). Unless any well-formed one is taken: no bare '(' inside, and only the plain escapes.
    private static bool SkipString(ReadOnlySpan<byte> data, ref int i, bool any)
    {
        int depth = 0;
        for (; i < data.Length; i++)
        {
            switch (data[i])
            {
                case (byte)'(':
                    if (++depth > 1 && !any)
                    {
                        return false;
                    }

                    break;
                case (byte)')':
                    if (--depth == 0)
                    {
                        i++;
                        return true;
                    }

                    break;
                case (byte)'\\':
                    if (++i >= data.Length || (!any && data[i] is not ((byte)'n' or (byte)'r' or (byte)'t' or (byte)'b' or (byte)'f'
                        or (byte)'(' or (byte)')' or (byte)'\\' or (>= (byte)'0' and <= (byte)'7'))))
                    {
                        return false;
                    }

                    break;
            }
        }

        return false;
    }

    private static bool Fits(string word, ReadOnlySpan<char> operands, AppearanceAllows allows)
    {
        bool Has(AppearanceAllows flag) => (allows & flag) != 0;
        if (word is "sc" or "SC" or "scn" or "SCN")
        {
            if (word.Length == 3 && operands is [.., 'N'])
            {
                return Has(AppearanceAllows.NamedColours) && !operands[..^1].ContainsAnyExcept('n');
            }

            return operands.Length is > 0 and <= 32 && !operands.ContainsAnyExcept('n');
        }

        string? takes = word switch
        {
            "q" or "Q" or "h" or "W" or "W*" or "n" or "BT" or "ET" or "T*" or "EMC" => string.Empty,
            "w" or "J" or "j" or "M" or "i" or "Tc" or "Tw" or "Tz" or "TL" or "Tr" or "Ts" or "g" or "G" => "n",
            "ri" or "BMC" or "MP" => "N",
            "m" or "l" or "Td" or "TD" => "nn",
            "rg" or "RG" => "nnn",
            "k" or "K" or "v" or "y" or "re" => "nnnn",
            "c" or "cm" or "Tm" => "nnnnnn",
            "Tf" => "Nn",
            "BDC" or "DP" => operands is [_, 'd'] && Has(AppearanceAllows.AnyWellFormed) ? "Nd" : "NN",
            "S" or "s" or "f" or "F" or "f*" or "B" or "B*" or "b" or "b*" when Has(AppearanceAllows.Paint) => string.Empty,
            "Tj" or "'" when Has(AppearanceAllows.Text) => "s",
            "TJ" when Has(AppearanceAllows.Text) => "a",
            "\"" when Has(AppearanceAllows.Text) => "nns",
            "Do" when Has(AppearanceAllows.Forms) => "N",
            "gs" when Has(AppearanceAllows.States) => "N",
            "cs" or "CS" when Has(AppearanceAllows.NamedColours) => "N",
            "d" when Has(AppearanceAllows.AnyWellFormed) => "an",
            "sh" when Has(AppearanceAllows.AnyWellFormed) => "N",
            "d0" when Has(AppearanceAllows.AnyWellFormed) => "nn",
            "d1" when Has(AppearanceAllows.AnyWellFormed) => "nnnnnn",
            "BX" or "EX" when Has(AppearanceAllows.AnyWellFormed) => string.Empty,
            _ => null,
        };
        return takes is not null && operands.SequenceEqual(takes);
    }
}

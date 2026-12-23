using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using OnePdf.Writing;

namespace OnePdf.Internal;

/// <summary>
/// Remembers how a file wrote numbers, strings, names and null dictionary entries, so that saving an object writes back what did not
/// change as it stood: a signature check may compare what was signed as it was written, and <c>612.00</c> rewritten as <c>612</c>, or
/// <c>&lt;4142&gt;</c> as <c>(AB)</c>, then looks like a change.
/// <para>Only plain spellings are remembered. Numbers: <c>[+-]?(digits(.digits*)?|.digits)</c> of at most <see cref="MaxNumber"/>
/// bytes. Strings: closed literal strings whose escapes are all defined ones, and closed hexadecimal strings of hex digits and white
/// space, of at most <see cref="MaxString"/> bytes. Names: every <c>#</c> followed by two hex digits other than <c>00</c>, at most
/// <see cref="MaxName"/> bytes. Anything else is written in the writer's normal form.</para>
/// <para>What the writer would write the same way anyway costs nothing. Numbers and whole-byte hex strings are mostly described by a
/// code from which the bytes are rebuilt out of the value; only the rest keep their bytes. A name's spelling belongs to the string
/// instance that holds the name, so it follows the name through every copy of a dictionary.</para>
/// </summary>
internal static class SourceSpelling
{
    public const int MaxNumber = 32;
    public const int MaxName = 4096;
    public const int MaxString = 1 << 20;

    // The code of a number or a string, kept in PdfObject.OwnerPlusOne. For numbers: bits 0-5 digits before the point, bits 6-11 digits
    // after it, then the point and the sign. For strings: hexadecimal, in upper or lower case.
    private const int FractionShift = 6;
    private const int CountMask = 63;
    private const int Point = 1 << 12;
    private const int Plus = 1 << 13;
    private const int Minus = 1 << 14;
    private const int Present = 1 << 15;
    private const int Verbatim = 1 << 16;
    private const int UpperHex = 1 << 17;
    private const int LowerHex = 1 << 18;

    // A double formats back to the digits it was read from up to this many significant digits.
    private const int ExactDigits = 15;

    private static readonly string[] FixedFormats = ["F0", "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12", "F13", "F14", "F15"];

    private static readonly ConditionalWeakTable<PdfObject, byte[]> Objects = new();
    private static readonly ConditionalWeakTable<string, byte[]> Names = new();
    private static readonly ConditionalWeakTable<PdfDictionary, HashSet<string>> Nulls = new();

    /// <summary>Records how the integer just read, at <paramref name="start"/> up to the lexer's position, was written.</summary>
    public static long Integer(PdfInteger number, Lexer lexer, long start)
    {
        long length = lexer.Position - start;

        // As many bytes as the value has digits and a minus sign: this is the normal form, so there is no need to look.
        ulong magnitude = number.Value < 0 ? unchecked((ulong)-number.Value) : (ulong)number.Value;
        int normal = number.Value < 0 ? 1 : 0;
        do
        {
            normal++;
            magnitude /= 10;
        }
        while (magnitude != 0);

        return length == normal ? 0 : Number(number, lexer, start, isInteger: true);
    }

    /// <summary>Records how the real just read was written; returns the bytes of memory it took, roughly.</summary>
    public static long Real(PdfReal number, Lexer lexer, long start) => Number(number, lexer, start, isInteger: false);

    private static long Number(PdfObject number, Lexer lexer, long start, bool isInteger)
    {
        long length = lexer.Position - start;
        if (length is <= 0 or > MaxNumber)
        {
            return 0;
        }

        Span<byte> text = stackalloc byte[MaxNumber];
        text = text[..(int)length];
        lexer.Copy(start, text);
        int code = ClassifyNumber(text, isInteger);
        number.OwnerPlusOne = code;
        if ((code & Verbatim) == 0)
        {
            return 0;
        }

        Objects.AddOrUpdate(number, text.ToArray());
        return 64 + length;
    }

    // Zero when nothing has to be remembered: the normal form is the same bytes, or the spelling is not a plain one.
    private static int ClassifyNumber(ReadOnlySpan<byte> text, bool isInteger)
    {
        int sign = text[0] == '+' ? Plus : text[0] == '-' ? Minus : 0;
        ReadOnlySpan<byte> digits = sign == 0 ? text : text[1..];
        int before = 0;
        int after = 0;
        int significant = 0;
        bool point = false;
        foreach (byte c in digits)
        {
            if (c is >= (byte)'0' and <= (byte)'9')
            {
                if (point)
                {
                    after++;
                }
                else
                {
                    before++;
                }

                if (significant > 0 || c != '0')
                {
                    significant++;
                }
            }
            else if (c == '.' && !point)
            {
                point = true;
            }
            else
            {
                return 0;
            }
        }

        if (before + after == 0)
        {
            return 0;
        }

        bool plainStart = sign != Plus && (before == 1 || (before > 1 && digits[0] != '0'));
        int code = Present | sign | (point ? Point : 0) | (after << FractionShift) | before;
        if (isInteger)
        {
            return plainStart && !(sign == Minus && significant == 0) ? 0 : code;
        }

        // A real without a point is an integer too large for 64 bits.
        if (!point || after > ExactDigits || significant > ExactDigits)
        {
            return Present | Verbatim;
        }

        return plainStart && after > 0 && digits[^1] != '0' ? 0 : code;
    }

    /// <summary>Records how the string just read was written; returns the bytes of memory it took, roughly.</summary>
    public static long String(PdfString value, Lexer lexer, long start)
    {
        long length = lexer.Position - start;
        if (length is < 2 or > MaxString)
        {
            return 0;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent((int)length);
        try
        {
            Span<byte> text = rented.AsSpan(0, (int)length);
            lexer.Copy(start, text);
            int code = ClassifyString(text, value.Bytes.Span);
            value.OwnerPlusOne = code;
            if ((code & Verbatim) == 0)
            {
                return 0;
            }

            Objects.AddOrUpdate(value, text.ToArray());
            return 64 + length;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool IsPrintable(ReadOnlySpan<byte> value) => !value.ContainsAnyExceptInRange((byte)0x20, (byte)0x7E);

    private static int ClassifyString(ReadOnlySpan<byte> text, ReadOnlySpan<byte> value)
    {
        if (text[0] == '<')
        {
            return ClassifyHex(text, value);
        }

        if (text[0] != '(' || !IsPlainLiteral(text))
        {
            return 0;
        }

        // The normal literal form: every byte printable, and a backslash before each parenthesis and backslash.
        if (IsPrintable(value))
        {
            int at = 1;
            bool same = true;
            foreach (byte b in value)
            {
                if (b is (byte)'(' or (byte)')' or (byte)'\\')
                {
                    same = at < text.Length && text[at++] == '\\';
                }

                same = same && at < text.Length && text[at++] == b;
                if (!same)
                {
                    break;
                }
            }

            if (same && at == text.Length - 1)
            {
                return 0;
            }
        }

        return Present | Verbatim;
    }

    private static bool IsPlainLiteral(ReadOnlySpan<byte> text)
    {
        int depth = 0;
        for (int i = 0; i < text.Length; i++)
        {
            byte c = text[i];
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                if (--depth == 0)
                {
                    return i == text.Length - 1;
                }
            }
            else if (c == '\\')
            {
                if (++i >= text.Length)
                {
                    return false;
                }

                byte e = text[i];
                if (e is >= (byte)'0' and <= (byte)'7')
                {
                    int v = e - '0';
                    for (int k = 0; k < 2 && i + 1 < text.Length && text[i + 1] is >= (byte)'0' and <= (byte)'7'; k++)
                    {
                        v = (v << 3) | (text[++i] - '0');
                    }

                    if (v > 255)
                    {
                        return false;
                    }
                }
                else if ("nrtbf()\\\r\n"u8.IndexOf(e) < 0)
                {
                    return false;
                }
            }
        }

        return false;
    }

    private static int ClassifyHex(ReadOnlySpan<byte> text, ReadOnlySpan<byte> value)
    {
        if (text[^1] != '>')
        {
            return 0;
        }

        bool upper = false;
        bool lower = false;
        bool space = false;
        int digits = 0;
        foreach (byte c in text[1..^1])
        {
            if (c is >= (byte)'0' and <= (byte)'9')
            {
                digits++;
            }
            else if (c is >= (byte)'A' and <= (byte)'F')
            {
                digits++;
                upper = true;
            }
            else if (c is >= (byte)'a' and <= (byte)'f')
            {
                digits++;
                lower = true;
            }
            else if (c is 0 or 9 or 10 or 12 or 13 or 32)
            {
                space = true;
            }
            else
            {
                return 0;
            }
        }

        if (space || (upper && lower) || (digits & 1) != 0)
        {
            return Present | Verbatim;
        }

        if (lower)
        {
            return Present | LowerHex;
        }

        // Upper case is what the writer uses, when it uses the hex form at all.
        return IsPrintable(value) ? Present | UpperHex : 0;
    }

    /// <summary>
    /// The string to hold the name just read: <paramref name="name"/> itself when it was written in the normal form, otherwise an
    /// instance of its own that carries the spelling.
    /// </summary>
    public static string Name(string name, Lexer lexer, long start, ref long memory)
    {
        long length = lexer.Position - start;

        // One byte per character, all of them ones that are written as they are: the normal form.
        if (length == name.Length + 1 && !name.AsSpan().ContainsAnyExceptInRange('!', '~') && !name.Contains('#'))
        {
            return name;
        }

        if (length is < 2 or > MaxName)
        {
            return name;
        }

        byte[] text = new byte[length];
        lexer.Copy(start, text);
        for (int i = 1; i < text.Length; i++)
        {
            if (text[i] == '#')
            {
                if (i + 2 >= text.Length || !char.IsAsciiHexDigit((char)text[i + 1]) || !char.IsAsciiHexDigit((char)text[i + 2])
                    || (text[i + 1] == '0' && text[i + 2] == '0'))
                {
                    return name;
                }

                i += 2;
            }
        }

        // A new instance: the one passed in may be shared by every other use of the name.
        string own = new(name.AsSpan());
        Names.AddOrUpdate(own, text);
        memory += 64 + length + (2 * own.Length);
        return own;
    }

    public static void Null(PdfDictionary dictionary, string key) => Nulls.GetValue(dictionary, static _ => new HashSet<string>(StringComparer.Ordinal)).Add(key);

    /// <summary>The keys the file gave the value <c>null</c> in this dictionary, which the object model leaves out.</summary>
    public static IEnumerable<string>? NullKeys(PdfDictionary dictionary) => Nulls.TryGetValue(dictionary, out HashSet<string>? keys) ? keys : null;

    public static bool RemoveNull(PdfDictionary dictionary, string key) => Nulls.TryGetValue(dictionary, out HashSet<string>? keys) && keys.Remove(key);

    public static void CopyNulls(PdfDictionary from, PdfDictionary to)
    {
        if (Nulls.TryGetValue(from, out HashSet<string>? keys))
        {
            foreach (string key in keys)
            {
                Null(to, key);
            }
        }
    }

    /// <summary>Gives <paramref name="to"/>, a copy of the number or string <paramref name="from"/> with the same value, the same spelling.</summary>
    public static T Copy<T>(T from, T to)
        where T : PdfObject
    {
        to.OwnerPlusOne = from is PdfInteger or PdfReal or PdfString ? from.OwnerPlusOne : 0;
        if ((to.OwnerPlusOne & Verbatim) != 0 && Objects.TryGetValue(from, out byte[]? text))
        {
            Objects.AddOrUpdate(to, text);
        }

        return to;
    }

    public static bool TryWriteName(ByteSink sink, string name)
    {
        if (!Names.TryGetValue(name, out byte[]? text))
        {
            return false;
        }

        sink.Write(text);
        return true;
    }

    public static bool TryWriteString(ByteSink sink, PdfString value)
    {
        int code = value.OwnerPlusOne;
        if ((code & Verbatim) != 0)
        {
            return TryWriteKept(sink, value);
        }

        if ((code & (UpperHex | LowerHex)) == 0)
        {
            return false;
        }

        ReadOnlySpan<byte> alphabet = (code & LowerHex) != 0 ? "0123456789abcdef"u8 : "0123456789ABCDEF"u8;
        sink.Byte((byte)'<');
        foreach (byte b in value.Bytes.Span)
        {
            sink.Byte(alphabet[b >> 4]);
            sink.Byte(alphabet[b & 15]);
        }

        sink.Byte((byte)'>');
        return true;
    }

    private static bool TryWriteKept(ByteSink sink, PdfObject value)
    {
        if (!Objects.TryGetValue(value, out byte[]? kept))
        {
            return false;
        }

        sink.Write(kept);
        return true;
    }

    /// <summary>Writes the remembered spelling of an integer or real; false when there is none.</summary>
    public static bool TryWriteNumber(ByteSink sink, PdfObject number)
    {
        int code = number.OwnerPlusOne;
        if (code == 0)
        {
            return false;
        }

        if ((code & Verbatim) != 0)
        {
            return TryWriteKept(sink, number);
        }

        int before = code & CountMask;
        int after = (code >> FractionShift) & CountMask;

        // The digits of the magnitude, "12" or "12.50"; the sign and the padding come from the code.
        Span<byte> magnitude = stackalloc byte[64];
        int length;
        if (number is PdfInteger i)
        {
            ulong absolute = i.Value < 0 ? unchecked((ulong)-i.Value) : (ulong)i.Value;
            if (!absolute.TryFormat(magnitude, out length, default, CultureInfo.InvariantCulture))
            {
                return false;
            }
        }
        else if (!Math.Abs(((PdfReal)number).Value).TryFormat(magnitude, out length, FixedFormats[after], CultureInfo.InvariantCulture))
        {
            return false;
        }

        ReadOnlySpan<byte> digits = magnitude[..length];
        int dot = digits.IndexOf((byte)'.');
        ReadOnlySpan<byte> whole = dot < 0 ? digits : digits[..dot];
        if ((code & (Plus | Minus)) != 0)
        {
            sink.Byte((code & Plus) != 0 ? (byte)'+' : (byte)'-');
        }

        for (int n = whole.Length; n < before; n++)
        {
            sink.Byte((byte)'0');
        }

        // Without digits before the point (".5") the zero the formatter printed is left out.
        if (before > 0)
        {
            sink.Write(whole);
        }

        if ((code & Point) != 0)
        {
            sink.Byte((byte)'.');
            if (dot >= 0)
            {
                sink.Write(digits[(dot + 1)..]);
            }
        }

        return true;
    }
}

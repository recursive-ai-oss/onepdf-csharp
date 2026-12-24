using System.Linq;

namespace OnePdf.Internal;

/// <summary>
/// Whether a signed object that an update writes again is written as before wherever it says the same: the same tokens, byte
/// for byte, apart from white space. The rest of the analysis compares values, and viewers do not all read one value from two
/// spellings of it; what is written differently but reads the same here is therefore a change of its own.
/// </summary>
internal static class Spelling
{
    /// <summary>Whether the keys of a dictionary may be written in another order.</summary>
    private const bool KeyOrderIsFree = true;

    private const int MaxDepth = 200;

    /// <summary>One value as written: a single token (a reference counts as one), an array or a dictionary.</summary>
    internal sealed class Node
    {
        public ReadOnlyMemory<byte> Token;
        public List<Node>? Items;
        public List<(ReadOnlyMemory<byte> Key, Node Value)>? Entries;
        public List<ReadOnlyMemory<byte>>? Comments; // Those standing directly in this array or dictionary.
        private Dictionary<string, int>? _byName;

        // By what a key reads as, so that one spelled another way is still found.
        public Dictionary<string, int> ByName => _byName ??= Index();

        private Dictionary<string, int> Index()
        {
            var index = new Dictionary<string, int>(Entries!.Count, StringComparer.Ordinal);
            for (int i = 0; i < Entries.Count; i++)
            {
                index.TryAdd(NameOf(Entries[i].Key), i);
            }

            return index;
        }
    }

    /// <summary>The value that starts <paramref name="data"/>, or null when it cannot be read.</summary>
    public static Node? Read(ReadOnlyMemory<byte> data)
    {
        int at = 0;
        List<ReadOnlyMemory<byte>>? before = null;
        return Value(data, ref at, ref before, 0) is { } value && before is null ? value : null;
    }

    /// <summary>
    /// Whether some part of <paramref name="now"/> reads the same as in <paramref name="signed"/> and is written differently. A
    /// part that reads differently is a change the value comparison sees. In an encrypted file strings are left to it too.
    /// </summary>
    public static bool Differs(Node signed, Node now, bool encrypted)
    {
        if (!SameComments(signed.Comments, now.Comments))
        {
            return true;
        }

        if (signed.Items is { } before && now.Items is { } after)
        {
            for (int i = 0; i < Math.Min(before.Count, after.Count); i++)
            {
                if (Differs(before[i], after[i], encrypted))
                {
                    return true;
                }
            }

            return false;
        }

        if (signed.Entries is { } old && now.Entries is { } entries)
        {
            var found = new bool[old.Count];
            int previous = -1;
            foreach ((ReadOnlyMemory<byte> key, Node value) in entries)
            {
                if (!signed.ByName.TryGetValue(NameOf(key), out int at))
                {
                    // An entry with the value null reads as no entry.
                    if (IsNull(value))
                    {
                        return true;
                    }

                    continue;
                }

                found[at] = true;
                if (!old[at].Key.Span.SequenceEqual(key.Span) || (!KeyOrderIsFree && at < previous) || Differs(old[at].Value, value, encrypted))
                {
                    return true;
                }

                previous = at;
            }

            for (int i = 0; i < old.Count; i++)
            {
                if (!found[i] && IsNull(old[i].Value))
                {
                    return true;
                }
            }

            return false;
        }

        if (signed.Items is not null || signed.Entries is not null || now.Items is not null || now.Entries is not null
            || signed.Token.Span.SequenceEqual(now.Token.Span) || (encrypted && IsString(signed.Token) && IsString(now.Token)))
        {
            return false;
        }

        return Parse(signed.Token) is { } a && Parse(now.Token) is { } b && ModificationAnalyzer.DeepEqual(a, b);
    }

    private static bool SameComments(List<ReadOnlyMemory<byte>>? a, List<ReadOnlyMemory<byte>>? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        return a.Count == b.Count && a.Zip(b).All(static p => p.First.Span.SequenceEqual(p.Second.Span));
    }

    private static bool IsNull(Node node) => node.Token.Span.SequenceEqual("null"u8);

    private static bool IsString(ReadOnlyMemory<byte> token) => token.Span is [(byte)'(', ..] or [(byte)'<', ..];

    private static PdfObject? Parse(ReadOnlyMemory<byte> token)
    {
        using var source = new MemorySource(token);
        using var lexer = new Lexer(source, 0);
        return new ObjectParser(lexer, null!, PdfLimits.Unrestricted, null, -1, null, 0).ReadObject(out _);
    }

    private static string NameOf(ReadOnlyMemory<byte> key) => Parse(key) is PdfName name ? name.Value : string.Empty;

    // Past white space; comments are handed to the array or dictionary they stand in.
    private static void Skip(ReadOnlyMemory<byte> data, ref int at, ref List<ReadOnlyMemory<byte>>? comments)
    {
        ReadOnlySpan<byte> s = data.Span;
        while (at < s.Length)
        {
            if (Lexer.IsWhite(s[at]))
            {
                at++;
            }
            else if (s[at] == '%')
            {
                int length = s[at..].IndexOfAny((byte)'\r', (byte)'\n');
                length = length < 0 ? s.Length - at : length;
                (comments ??= []).Add(data.Slice(at, length));
                at += length;
            }
            else
            {
                return;
            }
        }
    }

    private static Node? Value(ReadOnlyMemory<byte> data, ref int at, ref List<ReadOnlyMemory<byte>>? before, int depth)
    {
        Skip(data, ref at, ref before);
        ReadOnlySpan<byte> s = data.Span;
        if (at >= s.Length || depth > MaxDepth)
        {
            return null;
        }

        int start = at;
        bool dictionary = s[at..].StartsWith("<<"u8);
        if (dictionary || s[at] == '[')
        {
            var node = new Node { Items = dictionary ? null : [], Entries = dictionary ? [] : null };
            at += dictionary ? 2 : 1;
            while (true)
            {
                Skip(data, ref at, ref node.Comments);
                if (at >= s.Length)
                {
                    return null;
                }

                if (dictionary ? s[at..].StartsWith(">>"u8) : s[at] == ']')
                {
                    at += dictionary ? 2 : 1;
                    return node;
                }

                if (Value(data, ref at, ref node.Comments, depth + 1) is not { } item)
                {
                    return null;
                }

                if (node.Items is { } items)
                {
                    items.Add(item);
                }
                else if (item.Token.Span is not [(byte)'/', ..] || Value(data, ref at, ref node.Comments, depth + 1) is not { } value)
                {
                    return null;
                }
                else
                {
                    node.Entries!.Add((item.Token, value));
                }
            }
        }

        if (!SkipToken(s, ref at))
        {
            return null;
        }

        // 'number generation R' is one value.
        if (IsDigits(s[start..at]))
        {
            int after = at;
            List<ReadOnlyMemory<byte>>? none = null;
            Skip(data, ref after, ref none);
            int second = after;
            if (SkipToken(s, ref after) && IsDigits(s[second..after]))
            {
                Skip(data, ref after, ref none);
                int keyword = after;
                if (SkipToken(s, ref after) && s[keyword..after].SequenceEqual("R"u8) && none is null)
                {
                    // Written the same whatever white space stands between the three.
                    byte[] reference = [.. s[start..at], (byte)' ', .. s[second..].Slice(0, IndexOfEnd(s[second..])), (byte)' ', (byte)'R'];
                    at = after;
                    return new Node { Token = reference };
                }
            }
        }

        return new Node { Token = data[start..at] };
    }

    private static bool IsDigits(ReadOnlySpan<byte> token) => token.Length > 0 && !token.ContainsAnyExceptInRange((byte)'0', (byte)'9');

    private static int IndexOfEnd(ReadOnlySpan<byte> s)
    {
        int at = 0;
        return SkipToken(s, ref at) ? at : 0;
    }

    // A name, string, hex string or bare word.
    private static bool SkipToken(ReadOnlySpan<byte> s, ref int at)
    {
        if (at >= s.Length)
        {
            return false;
        }

        if (s[at] == '(')
        {
            for (int depth = 0; at < s.Length; at++)
            {
                depth += s[at] == '(' ? 1 : s[at] == ')' ? -1 : 0;
                at += s[at] == '\\' ? 1 : 0;
                if (depth == 0)
                {
                    at++;
                    return true;
                }
            }

            return false;
        }

        if (s[at] == '<')
        {
            int end = s[at..].IndexOf((byte)'>');
            at = end < 0 ? s.Length : at + end + 1;
            return end >= 0;
        }

        int start = at;
        at += s[at] == '/' ? 1 : 0;
        while (at < s.Length && Lexer.IsRegular(s[at]))
        {
            at++;
        }

        return at > start;
    }
}

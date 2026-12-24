using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace OnePdf.Internal;

/// <summary>What about the way an object is written makes a reader repair it, or guess.</summary>
[Flags]
internal enum RepairKinds
{
    None = 0,

    /// <summary>Something other than white space and comments where the value has ended.</summary>
    Leftover = 1,

    /// <summary>The object is not closed by <c>endobj</c>.</summary>
    NoEndobj = 2,

    /// <summary>Another object header inside.</summary>
    NestedHeader = 4,

    /// <summary>A stray, missing or unclosed bracket.</summary>
    Bracket = 8,

    /// <summary>The same key twice in one dictionary, not written the same way both times.</summary>
    DuplicateKey = 16,

    /// <summary>A key without a value, or a value where a key belongs.</summary>
    MissingKeyOrValue = 32,

    /// <summary>A string, name, number or word that is not well formed, or no value at all.</summary>
    Malformed = 64,

    /// <summary>A comment holding bytes that some readers may take for its end.</summary>
    Comment = 128,

    /// <summary>The whole value is a reference to another object.</summary>
    ReferenceValue = 256,

    /// <summary>Stream data that does not end where its <c>/Length</c> says.</summary>
    StreamLength = 512,

    /// <summary>Not found where the cross-reference data puts it, or an object stream that cannot be read as written.</summary>
    NotAsListed = 1024,

    /// <summary>An entry of a field or widget that is not of the type the specification gives it.</summary>
    EntryType = 2048,
}

/// <summary>
/// The one strict check of how an object is written (ISO 32000-2 7.2, 7.3). It builds nothing and repairs nothing: it says
/// what the forgiving <see cref="ObjectParser"/> would have to pass over. Nesting is kept on an explicit stack.
/// </summary>
internal sealed class StrictSyntax(Lexer lexer, long end, int maxDepth) : IDisposable
{
    private const int MaxNumberLength = 32;

    // For reading an entry again that lies far back: a jump there costs little.
    private const int RereadWindow = 1024;

    private enum Kind
    {
        Eof,
        Integer,
        Number,
        Name,
        String,
        ArrayOpen,
        ArrayClose,
        DictOpen,
        DictClose,
        Word,
    }

    // Where a key and its value are written.
    private readonly record struct Entry(long KeyStart, long KeyEnd, long ValueEnd);

    private sealed class Level(bool dictionary)
    {
        public bool Dictionary { get; } = dictionary;

        public Dictionary<string, Entry>? Entries { get; } = dictionary ? new(StringComparer.Ordinal) : null;

        // The key whose value is being read, or null where a key or the end of the dictionary belongs.
        public string? Key { get; set; }

        public long KeyStart { get; set; }

        public long KeyEnd { get; set; }

        // The tokens of a repeated key's first entry, hashed when the key first comes again.
        public Dictionary<string, byte[]>? Firsts { get; set; }
    }

    private readonly long _end = Math.Min(end, lexer.Length);
    private string _text = string.Empty;
    private long _integer;
    private bool _commented;
    private long _start;
    private long _lengthValue = -1;
    private int _lengthReference = -1;
    private readonly Lexer _main = lexer;
    private Lexer? _reader; // set while something far back is read again
    private Lexer? _back;
    private IncrementalHash? _hash;

    public RepairKinds Found { get; private set; }

    private long _position;
    private long _furthest;

    public long Position
    {
        get => _position;
        private set
        {
            if (value < _position && _position > _furthest)
            {
                _furthest = _position;
            }

            _position = value;
        }
    }

    /// <summary>How far the check has read, looking ahead included.</summary>
    public long Reached => Math.Max(_furthest, _position);

    /// <summary>Told the object number of each reference a value holds.</summary>
    public Action<int>? Referred { get; init; }

    public void Dispose()
    {
        _back?.Dispose();
        _hash?.Dispose();
    }

    /// <summary>Checks <c>n g obj ... endobj</c> at <paramref name="at"/>.</summary>
    /// <param name="at">Where the cross-reference data puts the object.</param>
    /// <param name="number">The object number listed there.</param>
    /// <param name="length">Gives the value of an indirect <c>/Length</c>, or -1.</param>
    public void IndirectObject(long at, int number, Func<int, long> length)
    {
        Position = at;
        if (Next() != Kind.Integer || _integer != number || Next() != Kind.Integer || Next() != Kind.Word || _text != "obj")
        {
            Found |= RepairKinds.NotAsListed;
            return;
        }

        string stop = Value(out int values, out bool dictionary);
        switch (stop)
        {
            case "endobj":
                Found |= values == 0 ? RepairKinds.Malformed : RepairKinds.None;
                break;
            case "stream":
                Found |= dictionary && values == 1 ? RepairKinds.None : RepairKinds.Leftover;
                StreamEnd(length);
                break;
            case "obj":
                Found |= RepairKinds.NestedHeader | RepairKinds.NoEndobj;
                break;
            default:
                Found |= RepairKinds.NoEndobj;
                break;
        }
    }

    /// <summary>Checks an object stream member, which is a value and nothing else up to <c>end</c>.</summary>
    public void Member(long at)
    {
        Position = at;
        string stop = Value(out int values, out _);
        if (stop.Length > 0)
        {
            Found |= stop == "obj" ? RepairKinds.NestedHeader : RepairKinds.Leftover;
        }
        else if (values == 0)
        {
            Found |= RepairKinds.Malformed;
        }
    }

    /// <summary>
    /// Checks an object stream's header up to <c>end</c>: <paramref name="members"/> pairs of plain integers and nothing else,
    /// no number twice, the offsets increasing (ISO 32000-2 7.5.7).
    /// </summary>
    public void Header(long members)
    {
        Position = 0;
        var numbers = new HashSet<long>();
        long count = 0, last = -1;
        while (true)
        {
            Kind kind = Next();
            if (kind == Kind.Eof)
            {
                break;
            }

            if (kind != Kind.Integer || (count % 2 == 0 ? !numbers.Add(_integer) : _integer <= last))
            {
                Found |= RepairKinds.NotAsListed;
                return;
            }

            last = count++ % 2 == 0 ? last : _integer;
        }

        Found |= count % 2 == 0 && count / 2 == members && !_commented ? RepairKinds.None : RepairKinds.NotAsListed;
    }

    // ISO 32000-2 7.3.8: data, an end-of-line, 'endstream', then 'endobj'.
    private void StreamEnd(Func<int, long> length)
    {
        long p = Position;
        while (Peek(p) == ' ')
        {
            p++;
        }

        if (Peek(p) == 13)
        {
            p++;
        }

        if (Peek(p) == 10)
        {
            p++;
        }

        long declared = _lengthReference >= 0 ? length(_lengthReference) : _lengthValue;
        if (declared < 0 || declared > _end - p)
        {
            Found |= RepairKinds.StreamLength;
            return;
        }

        p += declared;
        for (int skipped = 0; skipped < 16 && Lexer.IsWhite(Peek(p)); skipped++)
        {
            p++;
        }

        Position = p;
        if (Next() != Kind.Word || _text != "endstream")
        {
            Found |= RepairKinds.StreamLength;
            return;
        }

        Kind after = Next();
        if (after != Kind.Word || _text != "endobj")
        {
            Found |= after == Kind.Eof || (after == Kind.Integer && Next() == Kind.Integer && Next() == Kind.Word && _text == "obj")
                ? RepairKinds.NoEndobj
                : RepairKinds.Leftover;
        }
    }

    // Reads up to the end of the data or a keyword that ends an object, which is returned.
    private string Value(out int values, out bool dictionary)
    {
        values = 0;
        dictionary = false;
        var levels = new List<Level>();
        bool lengthNext = false;
        while (true)
        {
            Kind kind = Next();
            long start = _start;
            bool reference = false;
            long number = _integer;
            if (kind == Kind.Integer)
            {
                long save = Position;
                RepairKinds found = Found;
                if (Next() == Kind.Integer && _integer <= 65535 && Next() == Kind.Word && _text == "R" && number <= int.MaxValue)
                {
                    reference = true;
                    Referred?.Invoke((int)number);
                }
                else
                {
                    Position = save;
                    Found = found;
                }
            }

            bool isLength = lengthNext;
            lengthNext = false;
            switch (kind)
            {
                case Kind.Eof:
                    Found |= levels.Count > 0 ? RepairKinds.Bracket : RepairKinds.None;
                    return string.Empty;
                case Kind.ArrayClose or Kind.DictClose:
                    if (levels.Count > 0 && levels[^1].Dictionary == (kind == Kind.DictClose))
                    {
                        Found |= levels[^1].Key is not null ? RepairKinds.MissingKeyOrValue : RepairKinds.None;
                        levels.RemoveAt(levels.Count - 1);
                        if (levels.Count > 0)
                        {
                            Complete(levels[^1]);
                        }
                    }
                    else
                    {
                        Found |= RepairKinds.Bracket;
                    }

                    continue;
                case Kind.Word when _text is "endobj" or "stream" or "endstream" or "obj" or "xref" or "trailer" or "startxref":
                    Found |= levels.Count > 0 ? RepairKinds.Bracket : RepairKinds.None;
                    return _text;
                case Kind.Word when _text is not ("true" or "false" or "null"):
                    Found |= RepairKinds.Malformed;
                    continue;
            }

            if (levels.Count == 0)
            {
                if (values++ == 0)
                {
                    Found |= reference ? RepairKinds.ReferenceValue : RepairKinds.None;
                    dictionary = kind == Kind.DictOpen;
                }
                else
                {
                    Found |= RepairKinds.Leftover;
                }
            }
            else if (levels[^1].Dictionary)
            {
                Level level = levels[^1];
                if (level.Key is null)
                {
                    if (kind == Kind.Name)
                    {
                        level.Key = _text;
                        level.KeyStart = start;
                        level.KeyEnd = Position;
                        lengthNext = levels.Count == 1 && _text == "Length";
                        continue;
                    }

                    Found |= RepairKinds.MissingKeyOrValue;
                }

                if (isLength)
                {
                    _lengthReference = reference ? (int)number : -1;
                    _lengthValue = !reference && kind == Kind.Integer ? number : -1;
                }

                if (kind is not (Kind.ArrayOpen or Kind.DictOpen))
                {
                    Complete(level);
                }
            }

            if (kind is Kind.ArrayOpen or Kind.DictOpen)
            {
                if (levels.Count >= maxDepth)
                {
                    Found |= RepairKinds.Malformed;
                    return string.Empty;
                }

                levels.Add(new Level(kind == Kind.DictOpen));
            }
        }
    }

    // A value has ended. A key may stand twice only where both entries are written the same, apart from white space.
    private void Complete(Level level)
    {
        if (level.Key is not { } key)
        {
            return;
        }

        level.Key = null;
        var entry = new Entry(level.KeyStart, level.KeyEnd, Position);

        // Once two entries have differed, no further pair can change what is found.
        if (!level.Entries!.TryAdd(key, entry) && (Found & RepairKinds.DuplicateKey) == 0 && !SameAsFirst(level, key, entry))
        {
            Found |= RepairKinds.DuplicateKey;
        }
    }

    // However often a key is repeated, its first entry is read again only once.
    private bool SameAsFirst(Level level, string key, Entry entry)
    {
        level.Firsts ??= new(StringComparer.Ordinal);
        if (!level.Firsts.TryGetValue(key, out byte[]? first))
        {
            _reader = _back ??= _main.Another(RereadWindow);
            level.Firsts[key] = first = HashTokens(level.Entries![key]);
            _reader = null;
        }

        return HashTokens(entry).AsSpan().SequenceEqual(first);
    }

    // A hash of the tokens of an entry, each with its length: what stands between them does not count.
    private byte[] HashTokens(Entry entry)
    {
        long at = Position;
        RepairKinds found = Found;
        _hash ??= IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[256];
        int used = 0;
        for (long i = entry.KeyStart; i < entry.ValueEnd; i = Position)
        {
            Position = i;
            Next();
            if (used > buffer.Length - sizeof(long))
            {
                _hash.AppendData(buffer[..used]);
                used = 0;
            }

            BinaryPrimitives.WriteInt64LittleEndian(buffer[used..], Position - _start);
            used += sizeof(long);
            for (long k = _start; k < Position; k++)
            {
                if (used == buffer.Length)
                {
                    _hash.AppendData(buffer);
                    used = 0;
                }

                buffer[used++] = (byte)Peek(k);
            }
        }

        _hash.AppendData(buffer[..used]);
        Position = at;
        Found = found;
        return _hash.GetHashAndReset();
    }

    private int Peek(long at) => at < _end ? (_reader ?? _main).ByteAt(at) : -1;

    private void SkipSpace()
    {
        while (true)
        {
            int b = Peek(Position);
            if (Lexer.IsWhite(b))
            {
                Position++;
            }
            else if (b == '%')
            {
                _commented = true;
                for (b = Peek(++Position); b is not (-1 or 10 or 13); b = Peek(++Position))
                {
                    Found |= b is 9 or (>= 32 and < 127) ? RepairKinds.None : RepairKinds.Comment;
                }
            }
            else
            {
                return;
            }
        }
    }

    private Kind Next()
    {
        while (true)
        {
            SkipSpace();
            _start = Position;
            int b = Peek(Position);
            switch (b)
            {
                case -1:
                    return Kind.Eof;
                case '/':
                    Position++;
                    Name();
                    return Kind.Name;
                case '(':
                    Position++;
                    Literal();
                    return Kind.String;
                case '<' when Peek(Position + 1) == '<':
                    Position += 2;
                    return Kind.DictOpen;
                case '<':
                    Position++;
                    Hex();
                    return Kind.String;
                case '>' when Peek(Position + 1) == '>':
                    Position += 2;
                    return Kind.DictClose;
                case '[':
                    Position++;
                    return Kind.ArrayOpen;
                case ']':
                    Position++;
                    return Kind.ArrayClose;
                case '>' or ')' or '{' or '}':
                    Position++;
                    Found |= RepairKinds.Bracket;
                    continue;
                default:
                    return Regular();
            }
        }
    }

    // A run of regular characters: a number, [+-]?(digits(.digits*)?|.digits), or a word.
    private Kind Regular()
    {
        Span<char> run = stackalloc char[MaxNumberLength];
        long start = Position;
        int digits = 0, dots = 0, signs = 0, others = 0;
        long value = 0;
        for (int b = Peek(Position); Lexer.IsRegular(b); b = Peek(++Position))
        {
            int n = (int)Math.Min(Position - start, int.MaxValue);
            if (n < run.Length)
            {
                run[n] = (char)b;
            }

            if (b is >= '0' and <= '9')
            {
                digits++;
                value = value > (long.MaxValue - 9) / 10 ? long.MaxValue : (value * 10) + (b - '0');
            }
            else if (b == '.')
            {
                dots++;
            }
            else if (b is '+' or '-' && n == 0)
            {
                signs++;
            }
            else
            {
                others++;
            }
        }

        long length = Position - start;
        if (others == 0 && digits > 0 && dots <= 1 && length <= MaxNumberLength)
        {
            _integer = value;
            return dots == 0 && signs == 0 ? Kind.Integer : Kind.Number;
        }

        _text = length <= run.Length ? new string(run[..(int)length]) : string.Empty;
        if (digits > 0 || dots > 0 || signs > 0)
        {
            Found |= RepairKinds.Malformed;
            return Kind.Number;
        }

        return Kind.Word;
    }

    // The name's bytes, one char each, so that keys are told apart exactly as written apart from '#' escapes.
    private void Name()
    {
        var name = new StringBuilder();
        for (int b = Peek(Position); Lexer.IsRegular(b); b = Peek(++Position))
        {
            if (b == '#')
            {
                int high = Digit(Peek(Position + 1)), low = Digit(Peek(Position + 2));
                if (high < 0 || low < 0 || (high | low) == 0)
                {
                    Found |= RepairKinds.Malformed;
                }
                else
                {
                    b = (high << 4) | low;
                    Position += 2;
                }
            }

            name.Append((char)b);
        }

        _text = name.ToString();
    }

    private static int Digit(int b) => b switch
    {
        >= '0' and <= '9' => b - '0',
        >= 'A' and <= 'F' => b - 'A' + 10,
        >= 'a' and <= 'f' => b - 'a' + 10,
        _ => -1,
    };

    private void Literal()
    {
        int open = 1;
        for (int b = Peek(Position); b >= 0; b = Peek(++Position))
        {
            if (b == '\\')
            {
                Position++;
            }
            else if (b == '(')
            {
                open++;
            }
            else if (b == ')' && --open == 0)
            {
                Position++;
                return;
            }
        }

        Found |= RepairKinds.Malformed;
    }

    private void Hex()
    {
        for (int b = Peek(Position); b >= 0; b = Peek(++Position))
        {
            if (b == '>')
            {
                Position++;
                return;
            }

            // What cannot stand in a hex string ends it here, so that the brackets after it are still seen.
            if (Digit(b) < 0 && !Lexer.IsWhite(b))
            {
                break;
            }
        }

        Found |= RepairKinds.Malformed;
    }
}

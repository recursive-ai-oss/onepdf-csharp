using System.Buffers;
using System.Linq;
using OnePdf.Security;

namespace OnePdf.Internal;

/// <summary>
/// Looks for a second version of an object that the document uses. Many oddities make a viewer drop the cross-reference tables
/// (ISO 32000-2 7.5.4, 7.5.8) and collect the objects itself, and which definition it then takes differs from viewer to viewer.
/// So the raw bytes of the whole file are searched for object headers, inside stream data, strings and comments too, and the
/// members of every object stream found that way count as headers at the place of their stream.
/// <para>A number in use is reported when a viewer could take another definition of it than the tables do; a number that is free
/// or missing when it has a header and something refers to it. A definition byte for byte the same as the one in use does not
/// count. A later or second <c>/Root</c> or <c>/Encrypt</c> that differs from the current one is reported as well.</para>
/// <para>Work and memory grow linearly with the file: everything that could be repeated by a hostile file is charged to a budget,
/// and reaching it, or a limit, or an object stream that cannot be decoded, is reported like a second version.</para>
/// </summary>
internal sealed class LeftoverVersionSearch : IDisposable
{
    private const int MaxFileLength = 1 << 30;
    private const int MaxNumber = (1 << 23) - 1; // ISO 32000-2 Annex C.
    private const int MaxGeneration = 65535;

    // Object streams hold dictionaries, and writers put a few hundred in each. These bound what is decoded and kept, on top of
    // what reading the document takes: one stream, and all of them together (or 16 times the file, when that is more).
    internal const int MaxObjectStreamBytes = 32 << 20;
    private const int MaxDecodedBytes = 64 << 20;

    private static readonly SearchValues<byte> RunBytes = SearchValues.Create("0123456789+-."u8);
    private static readonly SearchValues<byte> LexicalStarts = SearchValues.Create("%(<s"u8);

    // What may stand between the place reached and a keyword, reading leftwards: the second number (-1 when it is not one plain
    // number within range) and where the keyword ends.
    private readonly record struct Tail(bool On, long Second, int KeywordEnd);

    private readonly record struct Header(int Position, int Number, int Generation, int KeywordEnd);

    // The definition in use: a direct object (Container null) or a member of an object stream.
    private sealed class Current
    {
        public int Position;              // Of the header: the object's own, or its object stream's.
        public int Generation;
        public int KeywordEnd;
        public ObjectStream? Container;
        public int Index;
        public bool IsCrossReferenceStream;
        public (int From, int To, int End)? Body; // The value without white space around it; End is behind 'endobj', or -1.
    }

    private sealed record ObjectStream(ReadOnlyMemory<byte> Data, int[] Numbers, (int Start, int Length)[] Members);

    private sealed class Found(string why) : Exception(why);

    private readonly PdfDocument _doc;
    private readonly CancellationToken _ct;
    private readonly ReadOnlyMemory<byte> _data;
    private readonly MemorySource _source;
    private readonly bool _encrypted;
    private readonly List<Header> _headers = [];
    private readonly Dictionary<int, Current> _current = [];
    private readonly HashSet<int> _unlessReferred = [];
    private readonly Dictionary<int, int> _dataStarts = [];                     // Header position to where its stream data starts.
    private readonly HashSet<int> _crossReferenceStreams = [];                  // Header positions.
    private readonly Dictionary<int, int> _streamData = [];                     // 'stream' keyword to the end of the data.
    private readonly Dictionary<int, ObjectStream> _streamsByData = [];         // Object streams, by where their data starts.
    private readonly List<(int Position, ObjectStream Stream)> _streams = [];   // Every header that introduces one.
    private List<int>? _endStreams;
    private long _work;
    private long _decodeBudget;

    private LeftoverVersionSearch(PdfDocument doc, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        _doc = doc;
        _data = data;
        _source = new MemorySource(data);
        _ct = ct;
        _encrypted = doc.Trailer.ContainsKey("Encrypt");
        _work = (8L * data.Length) + (32 << 20);
        _decodeBudget = DecodeBudget(data.Length);
    }

    private ReadOnlySpan<byte> Data => _data.Span;

    /// <summary>How much the object streams of a file of this length may decode to, all together.</summary>
    internal static long DecodeBudget(long fileLength) => Math.Max(MaxDecodedBytes, 16 * fileLength);

    public void Dispose() => _source.Dispose();

    /// <summary>Why a viewer that rebuilds the file could show another version of an object, or null when it cannot.</summary>
    public static string? Find(PdfDocument doc, CancellationToken ct)
    {
        if (doc.FileLength > MaxFileLength)
        {
            return "the file is larger than 1 GiB";
        }

        try
        {
            using var search = new LeftoverVersionSearch(doc, doc.ReadRange(0, (int)doc.FileLength), ct);
            search.Run();
            return null;
        }
        catch (Found e)
        {
            return e.Message;
        }
        catch (PdfException e) when (e is not PdfSourceChangedException)
        {
            return e.Message;
        }
    }

    private void Run()
    {
        CheckRootAndEncrypt();
        Scan(Data, "obj", Collect);

        // In the order of the file: every object stream has to be known before a definition in use is looked up in one.
        _headers.Reverse();
        foreach (Header header in _headers)
        {
            Tick();
            Open(header);
        }

        foreach (int number in _doc.NumbersInUse)
        {
            Tick();
            Locate(number);
        }

        foreach (Header header in _headers)
        {
            Tick();
            Direct(header);
        }

        foreach ((int position, ObjectStream stream) in _streams)
        {
            for (int i = 0; i < stream.Numbers.Length; i++)
            {
                Tick();
                Member(position, stream, i);
            }
        }

        CheckOutside();
        CheckReferred();
    }

    private void Tick()
    {
        _ct.ThrowIfCancellationRequested();
        Charge(1);
    }

    private void Charge(long amount)
    {
        if ((_work -= amount) < 0)
        {
            throw new Found("the search for other versions reached its limit");
        }
    }

    // ---- Headers ----------------------------------------------------------------------------------------------------------

    // Reads the bytes once from the end and reports every 'run trivia run [trivia] keyword', where a run is made of digits,
    // signs and periods, and trivia is white space, NUL and comments. A '%' may or may not start a comment (it can stand in a
    // string), so both readings are followed: the 'open' states wait on a line for a '%' that makes its rest a comment.
    private void Scan(ReadOnlySpan<byte> data, string keyword, Action<int, long, long, int> found)
    {
        Tail beforeKeyword = default, beforeKeywordOpen = default, second = default, between = default, betweenOpen = default, first = default;
        int secondEnd = 0, firstEnd = 0;
        for (int i = data.Length - 1; i >= -1; i--)
        {
            if ((i & 0xFFFF) == 0)
            {
                _ct.ThrowIfCancellationRequested();
            }

            byte b = i >= 0 ? data[i] : (byte)0;
            if (i >= 0 && RunBytes.Contains(b))
            {
                if (beforeKeyword.On)
                {
                    second = beforeKeyword;
                    secondEnd = i + 1;
                }

                if (between.On)
                {
                    first = between;
                    firstEnd = i + 1;
                }

                beforeKeyword = between = default;
                continue;
            }

            if (first.On)
            {
                found(i + 1, Number(data[(i + 1)..firstEnd], MaxNumber), first.Second, first.KeywordEnd);
                first = default;
            }

            Tail done = second.On ? second with { Second = Number(data[(i + 1)..secondEnd], MaxGeneration) } : default;
            second = default;
            if (Lexer.IsWhite(b))
            {
                between = done.On ? done : between;
                if (b is 10 or 13)
                {
                    beforeKeywordOpen = beforeKeyword;
                    betweenOpen = between;
                }
            }
            else if (b == '%')
            {
                beforeKeyword = beforeKeywordOpen;
                between = betweenOpen;
            }
            else
            {
                between = default;
                beforeKeyword = KeywordAt(data, i, keyword) is int end and > 0 ? new Tail(true, 0, end) : default;
            }
        }
    }

    // Where the keyword that starts here ends, or 0. 'obj' may be written with '#' escapes, which some viewers decode.
    private static int KeywordAt(ReadOnlySpan<byte> data, int at, string keyword)
    {
        if (keyword == "R")
        {
            return data[at] == 'R' && (at + 1 == data.Length || !Lexer.IsRegular(data[at + 1])) ? at + 1 : 0;
        }

        if (data[at] is not ((byte)'o' or (byte)'#'))
        {
            return 0;
        }

        foreach (char c in keyword)
        {
            if (at >= data.Length || Character(data, ref at) != c)
            {
                return 0;
            }
        }

        return at;
    }

    // One character of a name or keyword, with a '#xx' escape decoded (ISO 32000-2 7.3.5).
    private static int Character(ReadOnlySpan<byte> data, ref int at)
    {
        if (data[at] == '#' && at + 2 < data.Length && Hex(data[at + 1]) is int high and >= 0 && Hex(data[at + 2]) is int low and >= 0)
        {
            at += 3;
            return (high << 4) | low;
        }

        return data[at++];

        static int Hex(byte c) => c is >= (byte)'0' and <= (byte)'9' ? c - '0' : (c | 0x20) is >= 'a' and <= 'f' ? (c | 0x20) - 'a' + 10 : -1;
    }

    private long Number(ReadOnlySpan<byte> run, int max)
    {
        Charge(run.Length);
        long value = 0;
        foreach (byte c in run)
        {
            if (c is < (byte)'0' or > (byte)'9' || (value = (value * 10) + (c - '0')) > max)
            {
                return -1;
            }
        }

        return value;
    }

    private void Collect(int position, long number, long generation, int keywordEnd)
    {
        Tick();
        if (number < 0 || generation < 0)
        {
            throw new Found($"the object header at offset {position} has no plain numbers within range");
        }

        if (_headers.Count >= _doc.Limits.MaxObjects)
        {
            throw new Found("the search for other versions reached its limit");
        }

        _headers.Add(new Header(position, (int)number, (int)generation, keywordEnd));
    }

    // Records the data of a stream, the members of an object stream, and what a cross-reference stream says.
    private void Open(Header header)
    {
        int at = SkipTrivia(header.KeywordEnd);
        if (!Data[at..].StartsWith("<<"u8) || ParseDictionary(at, out int end) is not { } dictionary)
        {
            return;
        }

        int keyword = SkipTrivia(end);
        if (!Data[keyword..].StartsWith("stream"u8))
        {
            return;
        }

        if (_encrypted && dictionary.ContainsKey("Root"))
        {
            RequireEncrypt(dictionary);
        }

        if (dictionary.GetName("Type") == "XRef")
        {
            _crossReferenceStreams.Add(header.Position);
        }

        int start = DataStart(keyword);
        _dataStarts[header.Position] = start;
        bool sound = TryDataEnd(dictionary, start, out int dataEnd);
        _streamData[keyword] = dataEnd;
        if (dictionary.GetName("Type") != "ObjStm" && !(dictionary.ContainsKey("N") && dictionary.ContainsKey("First")))
        {
            return;
        }

        if (!_streamsByData.TryGetValue(start, out ObjectStream? stream))
        {
            if (!sound)
            {
                throw new Found($"the object stream at offset {header.Position} has no sound /Length");
            }

            var source = new PdfStream(dictionary, _doc.RootResolver, start) { Reference = new PdfReference(header.Number, header.Generation) };
            _streamsByData[start] = stream = ReadObjectStream(source, dataEnd - start, header.Position);
        }

        Charge(stream.Numbers.Length);
        _streams.Add((header.Position, stream));
    }

    // ISO 32000-2 7.3.8.1: the data starts after the end of line that follows 'stream'.
    private int DataStart(int keyword)
    {
        int start = keyword + 6;
        while (start < Data.Length && Data[start] == ' ')
        {
            start++;
        }

        Charge(start - keyword);
        start += start < Data.Length && Data[start] == '\r' ? 1 : 0;
        start += start < Data.Length && Data[start] == '\n' ? 1 : 0;
        return start;
    }

    // Another direct header, held against the definition in use.
    private void Direct(Header header)
    {
        if (Locate(header.Number) is not { } current)
        {
            _unlessReferred.Add(header.Number);
        }
        else if (current.Container is null)
        {
            if (header.Position != current.Position && !SameObject(current, header)
                && (header.Generation != current.Generation || header.Position > current.Position))
            {
                Another(header.Number, current, $"object {header.Number} has another definition at offset {header.Position}");
            }
        }
        else if (_encrypted || header.Generation != 0 || !SameAsMember(current, header.KeywordEnd))
        {
            Another(header.Number, current, $"object {header.Number} is in an object stream and also stands at offset {header.Position}");
        }
    }

    private PdfDictionary? ParseDictionary(int at, out int end)
    {
        using var lexer = new Lexer(_source, at);
        var parser = new ObjectParser(lexer, _doc.RootResolver, _doc.Limits, null, -1, null, 0);
        PdfObject? value = parser.ReadObject(out _);
        end = (int)lexer.Position;
        Charge(lexer.Reached - at);
        return value as PdfDictionary;
    }

    // ISO 32000-2 7.3.8.2. A /Length that does not end at 'endstream' is not sound; the data then runs to the next one.
    private bool TryDataEnd(PdfDictionary dictionary, int start, out int end)
    {
        long length = dictionary.GetInt("Length", -1);
        if (length >= 0 && length <= Data.Length - start)
        {
            end = start + (int)length;
            int p = end;
            for (int skipped = 0; skipped < 16 && p < Data.Length && Lexer.IsWhite(Data[p]); skipped++)
            {
                p++;
            }

            if (Data[p..].StartsWith("endstream"u8))
            {
                return true;
            }
        }

        if (_endStreams is null)
        {
            _endStreams = [];
            for (int p = 0; Data[p..].IndexOf("endstream"u8) is int next and >= 0; p += next + 9)
            {
                _endStreams.Add(p + next);
            }
        }

        int i = _endStreams.BinarySearch(start);
        i = i < 0 ? ~i : i;
        end = i < _endStreams.Count ? _endStreams[i] : Data.Length;
        return false;
    }

    // ISO 32000-2 7.5.7: /N pairs 'number offset', then from /First the objects.
    private ObjectStream ReadObjectStream(PdfStream stream, int length, int position)
    {
        string unreadable = $"the object stream at offset {position} cannot be decoded, or is too large";
        IReadOnlyList<string> filters = stream.FilterNames;
        Charge(length);
        // Decoding stops at the limit. A filter that fails or a damaged stream leaves nothing either.
        ReadOnlyMemory<byte>? decoded = filters.Contains("Crypt") ? null : stream.DecodeAtMost(Math.Min(MaxObjectStreamBytes, _decodeBudget), _ct);
        if (decoded is not { } data || (filters.Count > 0 && data.IsEmpty))
        {
            throw new Found(unreadable);
        }

        _decodeBudget -= data.Length;
        long n = stream.Dictionary.GetInt("N", -1);
        long first = stream.Dictionary.GetInt("First", -1);
        if (first < 0 || first > data.Length || n < 0 || n > (first + 1) / 4 || n > _doc.Limits.MaxObjects)
        {
            throw new Found(unreadable);
        }

        var numbers = new int[n];
        var starts = new int[n + 1];
        int p = 0;
        for (int i = 0; i < n; i++)
        {
            long number = Next(data.Span, ref p, (int)first, MaxNumber);
            long offset = Next(data.Span, ref p, (int)first, data.Length - (int)first);
            if (number < 0 || offset < 0 || (i > 0 && first + offset < starts[i - 1]))
            {
                throw new Found($"the object stream at offset {position} has a header that cannot be relied on");
            }

            numbers[i] = (int)number;
            starts[i] = (int)(first + offset);
        }

        starts[n] = data.Length;
        var members = new (int Start, int Length)[n];
        for (int i = 0; i < n; i++)
        {
            (int from, int to) = Trim(data.Span, starts[i], Math.Max(starts[i], starts[i + 1]));
            members[i] = (from, to - from);
        }

        return new ObjectStream(data, numbers, members);

        long Next(ReadOnlySpan<byte> bytes, ref int at, int limit, int max)
        {
            while (at < limit && Lexer.IsWhite(bytes[at]))
            {
                at++;
            }

            int from = at;
            while (at < limit && !Lexer.IsWhite(bytes[at]))
            {
                at++;
            }

            return at > from ? Number(bytes[from..at], max) : -1;
        }
    }

    // ---- The definition in use ------------------------------------------------------------------------------------------

    // Null when the tables have the number free or do not list it.
    private Current? Locate(int number)
    {
        if (_current.TryGetValue(number, out Current? known))
        {
            return known;
        }

        // Some writers mark an entry 'in use' at offset 0; readers take that as free.
        if (number == 0 || _doc.XrefEntryOf(number) is not { Type: not 0 } entry || (entry.Type == 1 && entry.A == 0))
        {
            return null;
        }

        var current = new Current();
        if (entry.Type == 1)
        {
            ReadHeader(number, entry, current);
        }
        else
        {
            if (entry.A is <= 0 or > MaxNumber || _doc.XrefEntryOf((int)entry.A) is not { Type: 1 } || Locate((int)entry.A) is not { } holder)
            {
                throw new Found($"object {number} is in an object stream that is not in use");
            }

            if (!_dataStarts.TryGetValue(holder.Position, out int start) || !_streamsByData.TryGetValue(start, out ObjectStream? stream)
                || entry.B < 0 || entry.B >= stream.Numbers.Length
                || stream.Numbers[entry.B] != number)
            {
                throw new Found($"object {number} is not where its object stream should have it");
            }

            current.Position = holder.Position;
            current.Container = stream;
            current.Index = entry.B;
        }

        _current[number] = current;
        return current;
    }

    // Only the plainest header is found by every viewer: 'n g obj' on one line with white space or nothing before it.
    private void ReadHeader(int number, XrefEntry entry, Current current)
    {
        ReadOnlySpan<byte> data = Data;
        long offset = entry.A + _doc.XrefBias;
        if (offset >= 0 && offset < data.Length)
        {
            int p = (int)offset;
            int from = p;
            while (p < data.Length && Lexer.IsWhite(data[p]))
            {
                p++;
            }

            Charge(p - from);
            current.Position = p;
            current.Generation = entry.B;
            if ((p == 0 || Lexer.IsWhite(data[p - 1])) && Digits(ref p) == number && Blanks(ref p) && Digits(ref p) == entry.B
                && Blanks(ref p) && data[p..].StartsWith("obj"u8) && (p + 3 == data.Length || !Lexer.IsRegular(data[p + 3])))
            {
                current.KeywordEnd = p + 3;
                current.IsCrossReferenceStream = _crossReferenceStreams.Contains(current.Position);
                return;
            }
        }

        throw new Found($"the header of object {number} is not written plainly where the tables have it");

        long Digits(ref int at)
        {
            int from = at;
            while (at < Data.Length && Data[at] is >= (byte)'0' and <= (byte)'9')
            {
                at++;
            }

            return at > from ? Number(Data[from..at], MaxNumber) : -1;
        }

        bool Blanks(ref int at)
        {
            int from = at;
            while (at < Data.Length && Data[at] is (byte)' ' or (byte)'\t')
            {
                at++;
            }

            Charge(at - from);
            return at > from;
        }
    }

    private void Another(int number, Current current, string why)
    {
        // A cross-reference stream is found through 'startxref', so what else carries its number matters only to a reference.
        if (!current.IsCrossReferenceStream)
        {
            throw new Found(why);
        }

        _unlessReferred.Add(number);
    }

    // The value of the direct object in use and where its 'endobj' ends.
    private (int From, int To, int End) Body(Current current)
    {
        if (current.Body is { } known)
        {
            return known;
        }

        (int From, int To, int End) body = (0, 0, -1);
        int at = SkipTrivia(current.KeywordEnd);
        using var lexer = new Lexer(_source, at);
        var parser = new ObjectParser(lexer, _doc.RootResolver, _doc.Limits, null, -1, null, 0);
        PdfObject? value = parser.ReadObject(out _);
        Charge(lexer.Reached - at);
        if (value is not null)
        {
            int p = SkipTrivia((int)lexer.Position);
            if (value is PdfDictionary dictionary && Data[p..].StartsWith("stream"u8))
            {
                p = TryDataEnd(dictionary, DataStart(p), out int dataEnd) ? SkipTrivia(SkipTrivia(dataEnd) + 9) : Data.Length;
            }

            if (Data[p..].StartsWith("endobj"u8))
            {
                (int from, int to) = Trim(Data, current.KeywordEnd, p);
                Charge(p - current.KeywordEnd);
                body = (from, to, p + 6);
            }
        }

        current.Body = body;
        return body;
    }

    private static (int From, int To) Trim(ReadOnlySpan<byte> bytes, int from, int to)
    {
        while (from < to && Lexer.IsWhite(bytes[from]))
        {
            from++;
        }

        while (to > from && Lexer.IsWhite(bytes[to - 1]))
        {
            to--;
        }

        return (from, to);
    }

    // Byte for byte, from behind 'obj' to the end of the object in use.
    private bool SameObject(Current current, Header header)
    {
        if (header.Generation != current.Generation)
        {
            return false;
        }

        int end = Body(current).End;
        return end >= 0 && Same(Data[current.KeywordEnd..end], Data[header.KeywordEnd..Math.Min(Data.Length, header.KeywordEnd + (end - current.KeywordEnd))]);
    }

    private bool Same(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        int common = a.CommonPrefixLength(b);
        Charge(common);
        return common == a.Length && common == b.Length;
    }

    private static ReadOnlySpan<byte> MemberBytes(ObjectStream stream, int index) =>
        stream.Data.Span.Slice(stream.Members[index].Start, stream.Members[index].Length);

    // A direct definition that says what the member in use says.
    private bool SameAsMember(Current current, int keywordEnd)
    {
        ReadOnlySpan<byte> member = MemberBytes(current.Container!, current.Index);
        int p = SkipWhite(keywordEnd);
        int common = Data[p..].CommonPrefixLength(member);
        Charge(common);
        return common == member.Length && Data[SkipWhite(p + common)..].StartsWith("endobj"u8);
    }

    private int SkipWhite(int at)
    {
        int p = at;
        while (p < Data.Length && Lexer.IsWhite(Data[p]))
        {
            p++;
        }

        Charge(p - at);
        return p;
    }

    private void Member(int position, ObjectStream stream, int index)
    {
        int number = stream.Numbers[index];
        if (Locate(number) is not { } current)
        {
            _unlessReferred.Add(number);
        }
        else if (current.Container is null)
        {
            // A member has generation 0.
            bool same = false;
            if (!_encrypted && current.Generation == 0 && Body(current) is { End: >= 0 } body)
            {
                same = Same(Data[body.From..body.To], MemberBytes(stream, index));
            }

            if (current.Generation != 0 || (position > current.Position && !same))
            {
                Another(number, current, $"object {number} is also in the object stream at offset {position}");
            }
        }
        else if ((position > current.Position || (position == current.Position && index > current.Index))
            && !Same(MemberBytes(current.Container, current.Index), MemberBytes(stream, index)))
        {
            Another(number, current, $"object {number} is also in a later object stream, at offset {position}");
        }
    }

    // ---- Where the headers in use stand ---------------------------------------------------------------------------------

    // A viewer that reads the file from the start misses a header inside stream data, a string or a comment.
    private void CheckOutside()
    {
        var headers = new List<(int Position, int Number)>(_current.Count);
        foreach ((int number, Current current) in _current)
        {
            if (current.Container is null)
            {
                headers.Add((current.Position, number));
            }
        }

        headers.Sort();
        int[] positions = [.. headers.Select(static h => h.Position)];
        ReadOnlySpan<byte> data = Data;
        int i = 0;
        while (i < data.Length && data[i..].IndexOfAny(LexicalStarts) is int step and >= 0)
        {
            Tick();
            i += step;
            int end = i + 1;
            switch (data[i])
            {
                case (byte)'%':
                    int eol = data[i..].IndexOfAny((byte)'\r', (byte)'\n');
                    end = eol < 0 ? data.Length : i + eol;
                    break;
                case (byte)'(':
                    for (int depth = 1; end < data.Length && depth > 0; end++)
                    {
                        depth += data[end] == '(' ? 1 : data[end] == ')' ? -1 : 0;
                        end += data[end] == '\\' ? 1 : 0;
                    }

                    break;
                case (byte)'<':
                    if (i + 1 < data.Length && data[i + 1] == '<')
                    {
                        i += 2;
                        continue;
                    }

                    int close = data[i..].IndexOf((byte)'>');
                    end = close < 0 ? data.Length : i + close + 1;
                    break;
                default:
                    if (_streamData.TryGetValue(i, out int dataEnd))
                    {
                        end = dataEnd;
                    }

                    break;
            }

            end = Math.Min(end, data.Length);
            int at = Array.BinarySearch(positions, i + 1);
            for (at = at < 0 ? ~at : at; at < positions.Length && positions[at] < end; at++)
            {
                Tick();
                int number = headers[at].Number;
                Another(number, _current[number], $"the header of object {number} lies inside stream data, a string or a comment");
            }

            i = end;
        }
    }

    // ---- References, /Root and /Encrypt ---------------------------------------------------------------------------------

    private void CheckReferred()
    {
        if (_unlessReferred.Count == 0)
        {
            return;
        }

        // The file first, then what only an object stream shows.
        Scan(Data, "R", Reference);
        foreach (ObjectStream stream in _streamsByData.Values)
        {
            Scan(stream.Data.Span, "R", Reference);
        }
    }

    private void Reference(int position, long number, long generation, int keywordEnd)
    {
        if (number >= 0 && _unlessReferred.Contains((int)number))
        {
            throw new Found($"object {number}, which is referred to, has a definition that the tables do not use");
        }
    }

    // Every /Root and /Encrypt anywhere in the file, and every trailer, must agree with the current ones.
    private void CheckRootAndEncrypt()
    {
        ReadOnlySpan<byte> data = Data;
        PdfReference? root = _doc.Trailer.GetRaw("Root") as PdfReference;
        PdfReference? encrypt = _doc.Trailer.GetRaw("Encrypt") as PdfReference;
        Span<char> name = stackalloc char[8];
        for (int p = 0; data[p..].IndexOf((byte)'/') is int next and >= 0;)
        {
            Tick();
            int slash = p + next;
            p = slash + 1;
            int length = 0;
            int at = p;
            while (length < name.Length && at < data.Length && Lexer.IsRegular(data[at]))
            {
                name[length++] = (char)Character(data, ref at);
            }

            PdfReference? wanted;
            if (name[..length] is "Root")
            {
                wanted = root;
            }
            else if (name[..length] is "Encrypt")
            {
                wanted = encrypt;
            }
            else
            {
                continue;
            }

            if (wanted is null || !IsReference(SkipTrivia(at), wanted))
            {
                throw new Found($"the /{name[..length]} at offset {slash} is not the current one");
            }
        }

        if (!_encrypted)
        {
            return;
        }

        for (int p = 0; data[p..].IndexOf("trailer"u8) is int next and >= 0; p += next + 7)
        {
            Tick();
            int at = SkipTrivia(p + next + 7);
            if (data[at..].StartsWith("<<"u8) && ParseDictionary(at, out _) is { } dictionary && dictionary.ContainsKey("Root"))
            {
                RequireEncrypt(dictionary);
            }
        }
    }

    private void RequireEncrypt(PdfDictionary trailer)
    {
        if (_doc.Trailer.GetRaw("Encrypt") is not PdfReference current || trailer.GetRaw("Encrypt") is not PdfReference written
            || written.Number != current.Number || written.Generation != current.Generation)
        {
            throw new Found("a trailer has a /Root without the current /Encrypt");
        }
    }

    private bool IsReference(int at, PdfReference wanted)
    {
        if (!Next(ref at, wanted.Number))
        {
            return false;
        }

        at = SkipTrivia(at);
        if (!Next(ref at, wanted.Generation))
        {
            return false;
        }

        at = SkipTrivia(at);
        return at < Data.Length && Data[at] == 'R' && (at + 1 == Data.Length || !Lexer.IsRegular(Data[at + 1]));

        bool Next(ref int p, int value)
        {
            int from = p;
            while (p < Data.Length && Data[p] is >= (byte)'0' and <= (byte)'9')
            {
                p++;
            }

            return p > from && p < Data.Length && Number(Data[from..p], MaxNumber) == value;
        }
    }

    // Past white space, NUL and comments.
    private int SkipTrivia(int at)
    {
        ReadOnlySpan<byte> data = Data;
        int p = Math.Min(at, data.Length);
        while (p < data.Length)
        {
            if (Lexer.IsWhite(data[p]))
            {
                p++;
            }
            else if (data[p] == '%')
            {
                int eol = data[p..].IndexOfAny((byte)'\r', (byte)'\n');
                p = eol < 0 ? data.Length : p + eol;
            }
            else
            {
                break;
            }
        }

        Charge(p - at);
        return p;
    }
}

using System.Buffers;
using System.Buffers.Text;
using System.Linq;

namespace OnePdf.Internal;

/// <summary>
/// Accounts for every byte after the signed part of a file. Readers repair, search and guess in different ways, so what
/// follows a signature is read here with no tolerance at all: it must be a chain of complete incremental updates, each one
/// indirect objects, a cross-reference section that lists exactly those objects, <c>startxref</c>, the section's offset and
/// <c>%%EOF</c> (ISO 32000-2 7.5). Anything else (an object no section lists, a key written twice, a wrong offset or
/// <c>/Length</c>, padding that would hide the end of the file from a reader, a hybrid <c>/XRefStm</c>) is reported, and
/// the caller must not call the document unchanged.
/// </summary>
internal sealed class AppendedBytesCheck
{
    private static readonly SearchValues<byte> Digits = SearchValues.Create("0123456789"u8);
    private static readonly SearchValues<byte> NumberBytes = SearchValues.Create("0123456789."u8);

    private const int EndWindow = 1024;
    private const int MaxGapAtEnd = 4;
    private const int MaxCommentLength = 128;
    private const int MaxCommentBytes = 512;
    private const int MaxDepth = 200;
    private const int MaxNumberLength = 32; // Some viewers read only the first 255 or so characters of a number.
    private const int MaxRegion = 1 << 30;
    private const int MaxSize = 1 << 23; // ISO 32000-2 Annex C: object numbers up to 8,388,607.
    private const int TrailerHolder = -1; // Object 0 is the head of the free list.

    private readonly record struct Definition(long Space, long Offset, int Generation, object? Value, int Start, int Length);

    private sealed class Unaccounted(string why) : Exception(why);

    private readonly PdfDocument _doc;
    private readonly PdfDocument _signed;
    private readonly CancellationToken _ct;
    private readonly ReadOnlyMemory<byte> _data;
    private readonly long _base;
    private readonly long _bias;
    private readonly bool _fragment;
    private int _pos;
    private bool _ofSigned; // Reads the signed bytes, not an update.
    private int _commentBytes;
    private int _steps;
    private long _lastStartXref; // Where the newest 'startxref' keyword stands in the file.

    // The references each object written after the signed part holds now, the newest definition winning; -1 is the trailer.
    private readonly Dictionary<int, (int Number, int Generation)[]> _references = [];
    private HashSet<(int Number, int Generation)> _found = [];
    private long _referenceCount;

    // For object streams of the signed file: the decoded data, the object numbers, their offsets and /First.
    private readonly Dictionary<long, (ReadOnlyMemory<byte> Data, int[] Numbers, long[] Offsets, long First)> _signedStreams = [];
    private ReadOnlyMemory<byte>? _signedData;
    private long _decodeBudget; // What object streams may still decode to, the signed ones and the updates' together.

    // Numbers that were not in use when signed and are now, with their generation.
    private readonly Dictionary<int, int> _added = [];

    // Signed objects, as written there, and those an update writes differently without saying anything else.
    private readonly Dictionary<int, Spelling.Node?> _signedSpelling = [];
    private readonly HashSet<int> _respelled = [];

    private AppendedBytesCheck(PdfDocument doc, PdfDocument signed, ReadOnlyMemory<byte> data, long start, bool fragment, CancellationToken ct)
    {
        _doc = doc;
        _signed = signed;
        _data = data;
        _base = start;
        _bias = signed.XrefBias;
        _fragment = fragment;
        _ct = ct;
        _decodeBudget = LeftoverVersionSearch.DecodeBudget(doc.FileLength);
    }

    private ReadOnlySpan<byte> Data => _data.Span;

    private bool AtEnd => _pos >= _data.Length;

    /// <summary>Why the bytes from <paramref name="start"/> on cannot be accounted for, or null when they can.</summary>
    public static string? Check(PdfDocument doc, PdfDocument signed, long start, ICollection<int> respelled, CancellationToken ct)
    {
        long length = doc.FileLength - start;
        if (length <= 0)
        {
            return null;
        }

        if (length > MaxRegion)
        {
            return "more than 1 GiB follows the signed bytes";
        }

        try
        {
            var check = new AppendedBytesCheck(doc, signed, doc.ReadRange(start, (int)length), start, fragment: false, ct);
            check.ReadUpdates();
            foreach (int number in check._respelled)
            {
                respelled.Add(number);
            }

            return null;
        }
        catch (Unaccounted e)
        {
            return e.Message;
        }
    }

    // ---- Updates --------------------------------------------------------------------------------------------------------

    private void ReadUpdates()
    {
        (long previous, _lastStartXref) = LastStartXref(_signed);
        if (_signed.Revisions[^1].XrefOffset != previous + _bias)
        {
            throw new Unaccounted("the signed bytes have no sound cross-reference index of their own");
        }

        var entries = new Dictionary<int, XrefEntry>();
        long highest = _signed.HighestObjectNumber;
        while (true)
        {
            int rest = _pos;
            while (!AtEnd && (IsSpace(Data[_pos]) || Data[_pos] == 0))
            {
                _pos++;
            }

            if (AtEnd)
            {
                // Readers look for 'startxref' in a window at the end of the file, and rebuild the table when it is not there.
                if (_base + _pos - _lastStartXref > EndWindow)
                {
                    throw new Unaccounted("the file ends in padding that hides its last 'startxref'");
                }

                CheckGenerations(entries);
                return;
            }

            _pos = rest;
            previous = ReadUpdate(previous, entries, ref highest);
        }
    }

    private long ReadUpdate(long previous, Dictionary<int, XrefEntry> earlier, ref long highest)
    {
        _commentBytes = 0;
        var objects = new Dictionary<int, Definition>();
        var indirectLengths = new List<(int Number, int Found)>();
        var copies = new List<(int Number, Definition Copy)>();
        int lastNumber = -1;
        while (true)
        {
            _ct.ThrowIfCancellationRequested();
            int gap = _pos;
            Skip();
            if (AtEnd || !IsDigit(Data[_pos]))
            {
                break;
            }

            int at = _pos;

            // A listed offset may stand in the white space before the header, not in a comment there: readers that do not
            // find an object at its offset rebuild the table, and may then take an unused definition from the signed bytes.
            int space = at;
            while (space > gap && IsSpace(Data[space - 1]))
            {
                space--;
            }

            int number = (int)Integer(1, int.MaxValue);
            Skip();
            int generation = (int)Integer(0, 65535);
            Skip();
            int keyword = _pos;
            Expect("obj"u8);
            object? value = Value(0);
            Skip();
            if (Matches("stream"u8))
            {
                value = StreamBody(value as Dictionary<string, object?> ?? throw new Unaccounted("a stream without a dictionary"), number, indirectLengths);
                Skip();
            }

            Expect("endobj"u8);
            CheckKind(number, generation, value);
            var definition = new Definition(_base + space, _base + at, generation, value, keyword, _pos - keyword);
            if (!objects.TryAdd(number, definition))
            {
                // Every reader gets the same object whichever copy it takes, if the copies are the same bytes.
                Definition first = objects[number];
                if (first.Generation != generation || !Data.Slice(first.Start, first.Length).SequenceEqual(Data[keyword.._pos]))
                {
                    throw new Unaccounted($"object {number} is defined twice in one update");
                }

                copies.Add((number, definition));
            }

            Record(number);
            CompareSpelling(number, _data[(keyword + 3).._pos], value);
            lastNumber = number;
        }

        var listed = new Dictionary<int, XrefEntry>();
        Dictionary<string, object?> trailer;
        long section;
        int self = -1;
        if (Matches("xref"u8))
        {
            section = _base + _pos;
            _pos += 4;
            ReadTable(listed);
            Skip();
            Expect("trailer"u8);
            trailer = Value(0) as Dictionary<string, object?> ?? throw new Unaccounted("a trailer that is not a dictionary");
            Record(TrailerHolder);
        }
        else
        {
            if (lastNumber < 0 || objects[lastNumber].Value is not Dictionary<string, object?> dictionary || Name(dictionary, "Type") != "XRef")
            {
                throw new Unaccounted("bytes that are neither objects nor a cross-reference section");
            }

            self = lastNumber;
            _references.Remove(TrailerHolder);
            section = objects[self].Offset;
            trailer = dictionary;
            ReadStreamEntries(self, objects[self], trailer, listed);
        }

        Skip();
        _lastStartXref = _base + _pos;
        Expect("startxref"u8);
        SkipAtEnd();
        long declared = Integer(0, long.MaxValue / 2);
        SkipAtEnd();
        Expect("%%EOF"u8);
        if (!AtEnd && Data[_pos] is not ((byte)'\r' or (byte)'\n' or (byte)' '))
        {
            throw new Unaccounted("bytes on the %%EOF line");
        }

        if (declared + _bias != section)
        {
            throw new Unaccounted("startxref does not point at the update's cross-reference section");
        }

        CheckTrailer(trailer, previous);
        CheckListing(objects, copies, listed, earlier, self);
        CheckIndirectLengths(indirectLengths, objects);
        foreach ((int n, XrefEntry e) in listed)
        {
            earlier[n] = e;
            if (e.Type == 0)
            {
                _references.Remove(n);
                _added.Remove(n);
                continue;
            }

            highest = Math.Max(highest, n);

            // Some readers find an object by its number alone, others drop a reference whose generation differs (7.3.10).
            if (_signed.XrefEntryOf(n) is not { Type: not 0 } before)
            {
                _added[n] = GenerationOf(e);
            }
            else if (GenerationOf(e) != GenerationOf(before))
            {
                throw new Unaccounted($"object {n} has another generation number than when it was signed");
            }
        }

        // Readers give up on a section that lists numbers outside /Size, or a /Size beyond their limit, and rebuild the table.
        if (trailer.GetValueOrDefault("Size") is not long size || size <= highest || size > MaxSize || listed.Keys.Any(n => n >= size))
        {
            throw new Unaccounted("/Size does not fit the object numbers listed and in use");
        }

        return declared;
    }

    // ISO 32000-2 7.5.7: an object in an object stream has generation 0.
    private static int GenerationOf(XrefEntry e) => e.Type == 2 ? 0 : e.B;

    // ISO 32000-2 7.3.10: some readers follow an object that is only a reference to another, others read nothing there.
    // Object streams and cross-reference streams have generation 0 (7.5.7, 7.5.8), and readers differ over any other.
    private static void CheckKind(int number, int generation, object? value)
    {
        if (value is ValueTuple<int, int>)
        {
            throw new Unaccounted($"object {number} is only a reference to another object");
        }

        if (generation != 0 && value is Dictionary<string, object?> d && Name(d, "Type") is "ObjStm" or "XRef")
        {
            throw new Unaccounted($"object {number} is an object or cross-reference stream with a generation other than 0");
        }
    }

    // Takes over what was read for one object.
    private void Record(int holder, HashSet<(int Number, int Generation)>? found = null)
    {
        found ??= _found;
        if (_references.Remove(holder, out (int, int)[]? replaced))
        {
            _referenceCount -= replaced.Length;
        }

        if (found.Count == 0)
        {
            return;
        }

        if ((_referenceCount += found.Count) > _doc.Limits.MaxObjects)
        {
            throw new Unaccounted("too many references to check");
        }

        _references[holder] = [.. found];
        if (found == _found)
        {
            _found = []; // Clearing would keep the capacity of the largest object for every later one.
        }
    }

    // Every reference held after the signed part must name its target's generation, and a number brought into use under a new
    // generation must be one the signed file never referred to.
    private void CheckGenerations(Dictionary<int, XrefEntry> later)
    {
        foreach ((int Number, int Generation)[] references in _references.Values)
        {
            foreach ((int number, int generation) in references)
            {
                XrefEntry? target = later.TryGetValue(number, out XrefEntry e) ? e : _signed.XrefEntryOf(number);
                if (target is { Type: not 0 } t && GenerationOf(t) != generation)
                {
                    throw new Unaccounted($"a reference to object {number} names another generation number than the object has");
                }
            }
        }

        if (_added.Count == 0)
        {
            return;
        }

        foreach ((int number, int generation) in SignedReferences())
        {
            if (_added.TryGetValue(number, out int now) && (now != 0 || generation != 0))
            {
                throw new Unaccounted($"object {number}, which the signed file refers to, was defined later under a generation number that readers may not match");
            }
        }
    }

    // Every reference in the trailer and in the objects in use in the signed file.
    private IEnumerable<(int Number, int Generation)> SignedReferences()
    {
        long budget = (1L << 23) + _signed.FileLength;
        PdfRevision asSigned = _signed.Revisions[^1];
        var stack = new Stack<PdfObject>();
        stack.Push(_signed.Trailer);
        using IEnumerator<int> numbers = _signed.NumbersInUse.GetEnumerator();
        while (true)
        {
            while (stack.Count > 0)
            {
                if ((--budget & 0xFFF) == 0)
                {
                    _ct.ThrowIfCancellationRequested();
                }

                if (budget < 0)
                {
                    throw new Unaccounted("the signed file is too large to search for references");
                }

                switch (stack.Pop())
                {
                    case PdfReference r:
                        yield return (r.Number, r.Generation);
                        break;
                    case PdfDictionary d:
                        foreach (KeyValuePair<string, PdfObject> entry in d.Entries)
                        {
                            stack.Push(entry.Value);
                        }

                        break;
                    case PdfStream s:
                        stack.Push(s.Dictionary);
                        break;
                    case PdfArray a:
                        for (int i = 0; i < a.Count; i++)
                        {
                            stack.Push(a.GetRaw(i));
                        }

                        break;
                }
            }

            if (!numbers.MoveNext())
            {
                yield break;
            }

            _ct.ThrowIfCancellationRequested();
            stack.Push(asSigned.GetUnresolved(numbers.Current));
        }
    }

    // ---- Names ----------------------------------------------------------------------------------------------------------

    // Here a name is its bytes, one per character. The document model decodes them (PdfName), which can make two spellings
    // equal, so a changed object must not spell a name it had when signed in other bytes. An object that is new replaces no
    // spelling; in it only two keys of one dictionary that read alike matter (see Dictionary).
    // A signed object that an update writes again: whether it is written as before wherever it says the same.
    private void CompareSpelling(int number, ReadOnlyMemory<byte> now, object? value)
    {
        _respelled.Remove(number);

        // Cross-reference and object streams are the file's own structure.
        if (_signed.XrefEntryOf(number) is not { Type: not 0 } || (value is Dictionary<string, object?> d && Name(d, "Type") is "ObjStm" or "XRef"))
        {
            return;
        }

        if (!_signedSpelling.TryGetValue(number, out Spelling.Node? signed))
        {
            _signedSpelling[number] = signed = SignedBytes(number) is { } bytes ? Spelling.Read(bytes) : null;
        }

        if (signed is null || Spelling.Read(now) is not { } current)
        {
            throw new Unaccounted($"object {number} cannot be compared with the signed one as written");
        }

        if (Spelling.Differs(signed, current, _doc.Trailer.ContainsKey("Encrypt")))
        {
            _respelled.Add(number);
        }
    }

    // Where the value of the object starts in the signed bytes, or in its object stream there.
    private ReadOnlyMemory<byte>? SignedBytes(int number)
    {
        XrefEntry entry = _signed.XrefEntryOf(number)!.Value;
        try
        {
            if (entry.Type == 1)
            {
                _signedData ??= _signed.ReadRange(0, (int)Math.Min(_signed.FileLength, MaxRegion));
                long at = entry.A + _bias;
                if (at < 0 || at >= _signedData.Value.Length)
                {
                    return null;
                }

                var parser = new AppendedBytesCheck(_doc, _signed, _signedData.Value[(int)at..], 0, fragment: false, _ct) { _ofSigned = true };
                parser.Skip();
                parser.Integer(number, number);
                parser.Skip();
                parser.Integer(0, 65535);
                parser.Skip();
                parser.Expect("obj"u8);
                return _signedData.Value[((int)at + parser._pos)..];
            }

            if (!_signedStreams.TryGetValue(entry.A, out var stream))
            {
                if (entry.A is < 0 or > int.MaxValue || _signed.XrefEntryOf((int)entry.A) is not { Type: 1 } holder
                    || _signed.ParseStreamAt(holder.A + _bias, (int)entry.A) is not { } container)
                {
                    return null;
                }

                if (DecodeObjectStream(container) is not { } data)
                {
                    return null;
                }

                long n = container.Dictionary.GetInt("N", -1);
                long first = container.Dictionary.GetInt("First", -1);
                if (first < 0 || first > data.Length || n < 0 || n > (first + 1) / 4 || n > _doc.Limits.MaxObjects)
                {
                    return null;
                }

                var header = new AppendedBytesCheck(_doc, _signed, data, 0, fragment: false, _ct) { _ofSigned = true };
                var numbers = new int[n];
                var offsets = new long[n];
                for (int i = 0; i < n; i++)
                {
                    header.Skip();
                    numbers[i] = (int)header.Integer(1, int.MaxValue);
                    header.Skip();
                    offsets[i] = header.Integer(0, data.Length);
                }

                _signedStreams[entry.A] = stream = (data, numbers, offsets, first);
            }

            if (entry.B < 0 || entry.B >= stream.Numbers.Length || stream.Numbers[entry.B] != number)
            {
                return null;
            }

            return stream.Data[(int)Math.Min(stream.First + stream.Offsets[entry.B], stream.Data.Length)..];
        }
        catch (Exception e) when (e is Unaccounted || (e is PdfException && e is not PdfSourceChangedException))
        {
            return null;
        }
    }

    private static bool IsBeyondAscii(string name) => name.AsSpan().ContainsAnyExceptInRange('\0', '\u007f');

    private static string AsText(string name)
    {
        byte[] bytes = System.Text.Encoding.Latin1.GetBytes(name);
        return System.Text.Unicode.Utf8.IsValid(bytes) ? System.Text.Encoding.UTF8.GetString(bytes) : name;
    }

    private void CheckTrailer(Dictionary<string, object?> trailer, long previous)
    {
        if (trailer.GetValueOrDefault("Prev") is not long prev || prev != previous)
        {
            throw new Unaccounted("/Prev does not name the section before the update");
        }

        if (trailer.ContainsKey("XRefStm"))
        {
            throw new Unaccounted("a hybrid update, which readers may resolve in two ways");
        }

        PdfDictionary signed = _signed.Trailer;
        if (!SameReference(trailer.GetValueOrDefault("Root"), signed.GetRaw("Root")))
        {
            throw new Unaccounted("a later trailer drops or changes /Root");
        }

        PdfObject? encrypt = signed.GetRaw("Encrypt");
        if (encrypt is null ? trailer.ContainsKey("Encrypt") : !SameReference(trailer.GetValueOrDefault("Encrypt"), encrypt))
        {
            throw new Unaccounted("a later trailer adds, drops or changes /Encrypt");
        }

        // ISO 32000-2 7.6.4.3: the first identifier enters the encryption key.
        if (encrypt is not null && signed.GetRaw("ID") is PdfArray { Count: > 0 } ids && ids.GetRaw(0) is PdfString first
            && !(trailer.GetValueOrDefault("ID") is List<object?> { Count: > 0 } later && later[0] is byte[] id && first.Bytes.Span.SequenceEqual(id)))
        {
            throw new Unaccounted("a later trailer drops or changes the file identifier of an encrypted file");
        }
    }

    private static bool SameReference(object? written, PdfObject? signed) =>
        signed is PdfReference s && written is (int n, int g) && n == s.Number && g == s.Generation;

    // Every object is listed where it lies, and every listed object is here or restates an earlier entry.
    private void CheckListing(Dictionary<int, Definition> objects, List<(int Number, Definition Copy)> copies, Dictionary<int, XrefEntry> listed, Dictionary<int, XrefEntry> earlier, int self)
    {
        // Of identical copies the table has to list one; that one stands for the object.
        foreach ((int number, Definition copy) in copies)
        {
            if (listed.TryGetValue(number, out XrefEntry e) && e.Type == 1 && Points(e, copy))
            {
                objects[number] = copy;
            }
        }

        var members = new Dictionary<int, int[]>();
        foreach ((int number, Definition d) in objects)
        {
            if (number != self && !(listed.TryGetValue(number, out XrefEntry e) && e.Type == 1 && Points(e, d)))
            {
                throw new Unaccounted($"object {number} is not listed by the update's cross-reference section");
            }

            if (d.Value is Dictionary<string, object?> dictionary && Name(dictionary, "Type") == "ObjStm")
            {
                members[number] = ReadObjectStream(number, d, dictionary);
            }
        }

        foreach ((int number, XrefEntry e) in listed)
        {
            if (e.Type == 0 || (e.Type == 1 && objects.TryGetValue(number, out Definition d) && Points(e, d)))
            {
                continue;
            }

            if (e.Type == 2 && members.TryGetValue((int)Math.Min(e.A, int.MaxValue), out int[]? numbers) && e.B >= 0 && e.B < numbers.Length && numbers[e.B] == number)
            {
                continue;
            }

            XrefEntry? before = earlier.TryGetValue(number, out XrefEntry x) ? x : _signed.XrefEntryOf(number);
            if (before != e || (e.Type == 2 && objects.ContainsKey((int)Math.Min(e.A, int.MaxValue))))
            {
                throw new Unaccounted($"the cross-reference entry of object {number} does not point into its update");
            }
        }

        foreach ((int stream, int[] numbers) in members)
        {
            for (int i = 0; i < numbers.Length; i++)
            {
                if (!(listed.TryGetValue(numbers[i], out XrefEntry e) && e.Type == 2 && e.A == stream && e.B == i))
                {
                    throw new Unaccounted($"object {numbers[i]} in object stream {stream} is not listed");
                }
            }
        }

        bool Points(XrefEntry e, Definition d) => e.A + _bias >= d.Space && e.A + _bias <= d.Offset && e.B == d.Generation;
    }

    private void CheckIndirectLengths(List<(int Number, int Found)> lengths, Dictionary<int, Definition> objects)
    {
        foreach ((int number, int found) in lengths)
        {
            long? value = objects.TryGetValue(number, out Definition d) ? d.Value as long?
                : (_doc.Revisions[^1].GetObject(number) as PdfInteger)?.Value;
            if (value != found)
            {
                throw new Unaccounted("a stream's /Length does not match its data");
            }
        }
    }

    // ---- Cross-reference sections ---------------------------------------------------------------------------------------

    // ISO 32000-2 7.5.4: 'first count', then entries of exactly 20 bytes.
    private void ReadTable(Dictionary<int, XrefEntry> listed)
    {
        while (true)
        {
            Skip();
            if (AtEnd || !IsDigit(Data[_pos]))
            {
                return;
            }

            long first = Integer(0, int.MaxValue);
            Skip();
            long count = Integer(0, int.MaxValue);
            while (!AtEnd && IsSpace(Data[_pos]))
            {
                _pos++;
            }

            if (count > (_data.Length - _pos) / 20 || first + count > int.MaxValue)
            {
                throw new Unaccounted("a cross-reference subsection longer than its entries");
            }

            for (long i = 0; i < count; i++, _pos += 20)
            {
                ReadOnlySpan<byte> e = Data.Slice(_pos, 20);
                if (e[..10].ContainsAnyExcept(Digits) || e.Slice(11, 5).ContainsAnyExcept(Digits)
                    || !Utf8Parser.TryParse(e[..10], out long offset, out int a) || a != 10 || e[10] != ' '
                    || !Utf8Parser.TryParse(e.Slice(11, 5), out int generation, out int b) || b != 5 || e[16] != ' '
                    || e[17] is not ((byte)'n' or (byte)'f')
                    || !(e[18..].SequenceEqual(" \n"u8) || e[18..].SequenceEqual(" \r"u8) || e[18..].SequenceEqual("\r\n"u8)))
                {
                    throw new Unaccounted("a malformed cross-reference entry");
                }

                int number = (int)(first + i);
                bool free = e[17] == 'f';
                if (i == 0 && first == 1 && free && generation == 65535)
                {
                    throw new Unaccounted("a cross-reference table that readers number in two ways");
                }

                Add(listed, number, free ? new XrefEntry(0, offset, generation) : new XrefEntry(1, offset, generation));
            }
        }
    }

    private static void Add(Dictionary<int, XrefEntry> listed, int number, XrefEntry entry)
    {
        if (!listed.TryAdd(number, entry))
        {
            throw new Unaccounted($"object {number} is listed twice");
        }
    }

    private void ReadStreamEntries(int number, Definition d, Dictionary<string, object?> dictionary, Dictionary<int, XrefEntry> listed)
    {
        ReadOnlySpan<byte> data = Decode(d.Offset, number);
        if (dictionary.GetValueOrDefault("W") is not List<object?> { Count: 3 } w || w[0] is not long w0 || w[1] is not long w1 || w[2] is not long w2
            || w0 is < 0 or > 8 || w1 is < 1 or > 8 || w2 is < 0 or > 8 || dictionary.GetValueOrDefault("Size") is not long size)
        {
            throw new Unaccounted("a cross-reference stream with unusable /W or /Size");
        }

        var index = dictionary.GetValueOrDefault("Index") as List<object?> ?? [0L, size];
        int at = 0;
        if (index.Count % 2 != 0)
        {
            throw new Unaccounted("a cross-reference stream with an unusable /Index");
        }

        for (int i = 0; i < index.Count; i += 2)
        {
            if (index[i] is not long first || index[i + 1] is not long count || first < 0 || count < 0 || first + count > int.MaxValue
                || count > (data.Length - at) / (w0 + w1 + w2) || count > _doc.Limits.MaxObjects - listed.Count)
            {
                throw new Unaccounted("a cross-reference stream that declares other entries than it holds");
            }

            for (long k = 0; k < count; k++)
            {
                long type = w0 == 0 ? 1 : Field(data, ref at, (int)w0);
                long second = Field(data, ref at, (int)w1);
                long third = Field(data, ref at, (int)w2);
                if (type is < 0 or > 2 || second < 0 || third < 0 || third > (type == 2 ? int.MaxValue : 65535))
                {
                    throw new Unaccounted("a cross-reference entry of unknown type");
                }

                Add(listed, (int)(first + k), new XrefEntry((byte)type, second, (int)third));
            }
        }

        if (at != data.Length)
        {
            throw new Unaccounted("a cross-reference stream with data after its entries");
        }

        static long Field(ReadOnlySpan<byte> data, ref int at, int width)
        {
            long v = 0;
            for (int i = 0; i < width; i++)
            {
                v = (v << 8) | data[at++];
            }

            return v;
        }
    }

    private ReadOnlySpan<byte> Decode(long offset, int number)
    {
        try
        {
            return _doc.ParseStreamAt(offset, number) is { } s
                ? s.DecodeCore(_ct).Span
                : throw new Unaccounted("a stream that cannot be read");
        }
        catch (PdfException e) when (e is not PdfSourceChangedException)
        {
            throw new Unaccounted("a stream that cannot be decoded: " + e.Message);
        }
    }

    // Decoding stops at the limits of the search for other versions, so that no large stream is held here either. Null when
    // one is reached or the data is damaged.
    private ReadOnlyMemory<byte>? DecodeObjectStream(PdfStream stream)
    {
        try
        {
            ReadOnlyMemory<byte>? data = stream.DecodeAtMost(Math.Min(LeftoverVersionSearch.MaxObjectStreamBytes, _decodeBudget), _ct);
            _decodeBudget -= data?.Length ?? 0;
            return data;
        }
        catch (PdfException e) when (e is not PdfSourceChangedException)
        {
            return null;
        }
    }

    // ISO 32000-2 7.5.7: /N pairs 'number offset', then from /First the objects in that order.
    private int[] ReadObjectStream(int number, Definition d, Dictionary<string, object?> dictionary)
    {
        PdfStream source = _doc.ParseStreamAt(d.Offset, number) ?? throw new Unaccounted("a stream that cannot be read");
        ReadOnlyMemory<byte> data = DecodeObjectStream(source) ?? throw new Unaccounted("an object stream that cannot be decoded, or is too large");
        if (dictionary.GetValueOrDefault("N") is not long n || dictionary.GetValueOrDefault("First") is not long first
            || first < 0 || first > data.Length || n < 0 || n > (first + 1) / 4 || n > _doc.Limits.MaxObjects || dictionary.ContainsKey("Extends"))
        {
            throw new Unaccounted("an object stream with unusable /N or /First");
        }

        var inner = new AppendedBytesCheck(_doc, _signed, data, 0, fragment: true, _ct);
        // Checked first: each pair takes at least four bytes of the header, so the count cannot ask for more than the data holds.
        var numbers = new int[n];
        var offsets = new long[n];
        for (int i = 0; i < n; i++)
        {
            inner.Skip();
            numbers[i] = (int)inner.Integer(1, int.MaxValue);
            inner.Skip();
            offsets[i] = inner.Integer(0, data.Length);
        }

        inner.Skip();
        if (inner._pos > first)
        {
            throw new Unaccounted("an object stream whose header runs past /First");
        }

        inner._pos = (int)first;
        for (int i = 0; i < n; i++)
        {
            inner.Skip();
            int start = inner._pos;
            inner.Skip();
            if (start > first + offsets[i] || (i > 0 && offsets[i] <= offsets[i - 1]))
            {
                throw new Unaccounted("an object stream whose offsets do not match its objects");
            }

            int from = (int)Math.Min(first + offsets[i], data.Length);
            inner._pos = from;
            object? member = inner.Value(0);
            CheckKind(numbers[i], 0, member);
            Record(numbers[i], inner._found);
            CompareSpelling(numbers[i], data[from..inner._pos], member);
            inner._found = [];
        }

        inner.Skip();
        if (!inner.AtEnd)
        {
            throw new Unaccounted("bytes after the last object of an object stream");
        }

        return numbers;
    }

    // ---- Syntax ---------------------------------------------------------------------------------------------------------

    // Numbers are long or double, names strings, strings byte arrays, references (int, int), arrays lists.
    private object? Value(int depth)
    {
        if (depth > MaxDepth)
        {
            throw new Unaccounted("objects nested too deeply");
        }

        if ((++_steps & 0xFFF) == 0)
        {
            _ct.ThrowIfCancellationRequested();
        }

        Skip();
        if (AtEnd)
        {
            throw new Unaccounted("an object that stops early");
        }

        byte c = Data[_pos];
        switch (c)
        {
            case (byte)'/':
                return ReadName();
            case (byte)'(':
                return LiteralString();
            case (byte)'[':
                _pos++;
                var list = new List<object?>();
                while (true)
                {
                    Skip();
                    if (!AtEnd && Data[_pos] == ']')
                    {
                        _pos++;
                        return list;
                    }

                    list.Add(Value(depth + 1));
                }

            case (byte)'<':
                return Matches("<<"u8) ? Dictionary(depth) : HexString();
            default:
                return Word();
        }
    }

    private Dictionary<string, object?> Dictionary(int depth)
    {
        _pos += 2;
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        var written = new Dictionary<string, (Range Key, Range Value)>(StringComparer.Ordinal);
        HashSet<string>? decoded = null;
        while (true)
        {
            Skip();
            if (Matches(">>"u8))
            {
                _pos += 2;
                return d;
            }

            if (AtEnd || Data[_pos] != '/')
            {
                throw new Unaccounted("a dictionary key that is not a name");
            }

            int keyStart = _pos;
            string key = ReadName();
            Range keyBytes = keyStart.._pos;
            Skip();
            int valueStart = _pos;
            object? value = Value(depth + 1);
            Range valueBytes = valueStart.._pos;

            // ISO 32000-2 7.3.7: keys are unique. Readers differ over which of two wins, also when one is null.
            // Writing the same bytes again gives every reader the same entry.
            if (!d.TryAdd(key, value))
            {
                (Range Key, Range Value) first = written[key];
                if (!Data[first.Key].SequenceEqual(Data[keyBytes]) || !Data[first.Value].SequenceEqual(Data[valueBytes]))
                {
                    throw new Unaccounted($"a dictionary with the key /{key} twice");
                }

                continue;
            }

            written[key] = (keyBytes, valueBytes);

            // Some readers take a name as UTF-8 and others byte by byte, so two spellings can be one key to a reader.
            if (IsBeyondAscii(key) && !(decoded ??= new HashSet<string>(StringComparer.Ordinal)).Add(AsText(key)))
            {
                throw new Unaccounted("a dictionary with two names that a reader could take for one");
            }
        }
    }

    private string ReadName()
    {
        _pos++;
        var name = new System.Text.StringBuilder();
        while (!AtEnd && IsRegular(Data[_pos]))
        {
            int c = Data[_pos++];
            if (c == '#')
            {
                if (_pos + 2 > _data.Length || !Utf8Parser.TryParse(Data.Slice(_pos, 2), out byte hex, out int used, 'X') || used != 2 || hex == 0)
                {
                    throw new Unaccounted("a malformed name");
                }

                c = hex;
                _pos += 2;
            }

            name.Append((char)c);
        }

        return name.ToString();
    }

    private byte[] LiteralString()
    {
        _pos++;
        var bytes = new List<byte>();
        int open = 1;
        while (!AtEnd)
        {
            byte c = Data[_pos++];
            if (c == '\\' && !AtEnd)
            {
                // Only the identifier of an encrypted file is compared, so escapes are resolved just far enough for that.
                c = Data[_pos++];
                switch (c)
                {
                    case (byte)'n': bytes.Add(10); continue;
                    case (byte)'r': bytes.Add(13); continue;
                    case (byte)'t': bytes.Add(9); continue;
                    case (byte)'b': bytes.Add(8); continue;
                    case (byte)'f': bytes.Add(12); continue;
                    case (byte)'\r':
                        if (!AtEnd && Data[_pos] == '\n')
                        {
                            _pos++;
                        }

                        continue;
                    case (byte)'\n':
                        continue;
                    case >= (byte)'0' and <= (byte)'7':
                        int octal = c - '0';
                        for (int i = 0; i < 2 && !AtEnd && Data[_pos] is >= (byte)'0' and <= (byte)'7'; i++)
                        {
                            octal = (octal * 8) + (Data[_pos++] - '0');
                        }

                        bytes.Add((byte)octal);
                        continue;
                    default:
                        bytes.Add(c);
                        continue;
                }
            }

            if (c == '(')
            {
                open++;
            }
            else if (c == ')' && --open == 0)
            {
                return [.. bytes];
            }

            bytes.Add(c);
        }

        throw new Unaccounted("a string that does not end");
    }

    // Signature values make these long, and every signature reads those of all later ones: decoded in one pass.
    private byte[] HexString()
    {
        _pos++;
        int length = Data[_pos..].IndexOf((byte)'>');
        if (length >= 0)
        {
            var bytes = new byte[(length + 1) / 2];
            int digits = 0;
            foreach (byte c in Data.Slice(_pos, length))
            {
                if (char.IsAsciiHexDigit((char)c))
                {
                    int value = c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;
                    bytes[digits / 2] |= (byte)(digits % 2 == 0 ? value << 4 : value);
                    digits++;
                }
                else if (!IsSpace(c))
                {
                    throw new Unaccounted("a malformed hex string");
                }
            }

            _pos += length + 1;
            Array.Resize(ref bytes, (digits + 1) / 2);
            return bytes;
        }

        throw new Unaccounted("a malformed hex string");
    }

    // A number, a reference, true, false or null.
    private object? Word()
    {
        ReadOnlySpan<byte> word = ReadWord();
        if (word.SequenceEqual("true"u8) || word.SequenceEqual("false"u8))
        {
            return word[0] == 't';
        }

        if (word.SequenceEqual("null"u8))
        {
            return null;
        }

        bool sign = word.Length > 0 && word[0] is (byte)'+' or (byte)'-';
        ReadOnlySpan<byte> digits = sign ? word[1..] : word;
        int dot = digits.IndexOf((byte)'.');
        if (digits.Length == 0 || digits.SequenceEqual("."u8) || digits.ContainsAnyExcept(NumberBytes) || (dot >= 0 && digits[(dot + 1)..].Contains((byte)'.')))
        {
            throw new Unaccounted("a token that is not PDF syntax");
        }

        if (dot >= 0 || !Utf8Parser.TryParse(word, out long value, out int used) || used != word.Length)
        {
            return double.NaN;
        }

        // 'number generation R'
        if (!sign && value is > 0 and <= int.MaxValue)
        {
            int after = _pos;
            Skip();
            if (!AtEnd && IsDigit(Data[_pos]))
            {
                ReadOnlySpan<byte> second = ReadWord();
                Skip();
                if (Utf8Parser.TryParse(second, out int generation, out int n) && n == second.Length && ReadWord().SequenceEqual("R"u8))
                {
                    _found.Add(((int)value, generation));
                    return ((int)value, generation);
                }
            }

            _pos = after;
        }

        return value;
    }

    private ReadOnlySpan<byte> ReadWord()
    {
        int start = _pos;
        while (!AtEnd && IsRegular(Data[_pos]))
        {
            _pos++;
        }

        ReadOnlySpan<byte> word = Data[start.._pos];
        if (!_ofSigned && word.Length > MaxNumberLength && (NumberBytes.Contains(word[0]) || word[0] is (byte)'+' or (byte)'-'))
        {
            throw new Unaccounted("a number longer than 32 bytes, which readers may cut short");
        }

        return word;
    }

    private long Integer(long min, long max)
    {
        ReadOnlySpan<byte> word = ReadWord();
        return word.Length > 0 && !word.ContainsAnyExcept(Digits) && Utf8Parser.TryParse(word, out long v, out int used) && used == word.Length && v >= min && v <= max
            ? v
            : throw new Unaccounted("a number was expected");
    }

    // ISO 32000-2 7.3.8.1: 'stream', CR LF or LF, /Length bytes, then 'endstream'.
    private Dictionary<string, object?> StreamBody(Dictionary<string, object?> dictionary, int number, List<(int, int)> indirectLengths)
    {
        _pos += 6;
        if (Matches("\r\n"u8))
        {
            _pos += 2;
        }
        else if (Matches("\n"u8))
        {
            _pos++;
        }
        else
        {
            throw new Unaccounted("'stream' is not followed by a line end");
        }

        switch (dictionary.GetValueOrDefault("Length"))
        {
            case long length when length >= 0 && length <= _data.Length - _pos:
                _pos += (int)length;
                break;
            case ValueTuple<int, int> reference:
                int found = Data[_pos..].IndexOf("endstream"u8);
                if (found < 0)
                {
                    throw new Unaccounted($"the stream of object {number} does not end");
                }

                int data = found;
                if (data > 0 && Data[_pos + data - 1] == '\n')
                {
                    data--;
                }

                if (data > 0 && Data[_pos + data - 1] == '\r')
                {
                    data--;
                }

                indirectLengths.Add((reference.Item1, data));
                _pos += found;
                break;
            default:
                throw new Unaccounted($"object {number} has an unusable /Length");
        }

        for (int i = 0; i < 2 && !AtEnd && IsSpace(Data[_pos]); i++)
        {
            _pos++;
        }

        Expect("endstream"u8);
        return dictionary;
    }

    // White space and short comments. A comment that could be taken for structure, or long enough to serve as padding, is not one.
    private void Skip()
    {
        while (!AtEnd)
        {
            if (IsSpace(Data[_pos]))
            {
                _pos++;
                continue;
            }

            if (Data[_pos] != '%' || Matches("%%EOF"u8))
            {
                return;
            }

            ReadOnlySpan<byte> rest = Data[_pos..];
            int end = rest.IndexOfAny((byte)'\r', (byte)'\n');
            ReadOnlySpan<byte> comment = end < 0 ? rest : rest[..end];
            _commentBytes += comment.Length;
            if (_fragment || comment.Length > MaxCommentLength || _commentBytes > MaxCommentBytes || comment.IndexOf("obj"u8) >= 0
                || comment.IndexOf("xref"u8) >= 0 || comment.IndexOf("trailer"u8) >= 0 || comment.IndexOf("stream"u8) >= 0 || comment.IndexOf("EOF"u8) >= 0)
            {
                throw new Unaccounted("a comment that readers may trip over");
            }

            _pos += comment.Length;
        }
    }

    // Around the offset at the end of a file only a line end fits: readers look for startxref in a short window.
    private void SkipAtEnd()
    {
        int start = _pos;
        while (!AtEnd && IsSpace(Data[_pos]))
        {
            _pos++;
        }

        if (_pos - start > MaxGapAtEnd)
        {
            throw new Unaccounted("padding between startxref and %%EOF");
        }
    }

    private bool Matches(ReadOnlySpan<byte> text) => Data[Math.Min(_pos, _data.Length)..].StartsWith(text);

    private void Expect(ReadOnlySpan<byte> keyword)
    {
        if (!Matches(keyword))
        {
            throw new Unaccounted($"'{System.Text.Encoding.ASCII.GetString(keyword)}' was expected");
        }

        _pos += keyword.Length;
    }

    private static string? Name(Dictionary<string, object?> d, string key) => d.GetValueOrDefault(key) as string;

    private static bool IsDigit(byte c) => c is >= (byte)'0' and <= (byte)'9';

    private static bool IsSpace(byte c) => c is 0 or 9 or 10 or 12 or 13 or 32;

    private static bool IsRegular(byte c) => !IsSpace(c) && c is not ((byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%');

    // The startxref value that ends the signed bytes, and where its keyword stands.
    private static (long Value, long At) LastStartXref(PdfDocument signed)
    {
        int tail = (int)Math.Min(signed.FileLength, 1024);
        ReadOnlySpan<byte> end = signed.ReadRange(signed.FileLength - tail, tail).Span;
        int at = end.LastIndexOf("startxref"u8);
        if (at >= 0)
        {
            ReadOnlySpan<byte> rest = end[(at + 9)..].TrimStart(" \r\n\t"u8);
            int length = rest.IndexOfAnyExcept(Digits);
            if (length > 0 && Utf8Parser.TryParse(rest[..length], out long value, out _))
            {
                return (value, signed.FileLength - tail + at);
            }
        }

        throw new Unaccounted("the signed bytes do not end in startxref");
    }
}

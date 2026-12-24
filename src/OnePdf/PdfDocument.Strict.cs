using OnePdf.Internal;

namespace OnePdf;

public sealed partial class PdfDocument
{
    /// <summary>What has been checked already, so that nothing is read twice however many numbers lead to it.</summary>
    internal sealed class StrictMemo
    {
        public Dictionary<(long At, int Number), RepairKinds> Direct { get; } = [];

        public Dictionary<(int View, int Stream), (RepairKinds Found, int[] Offsets)> Streams { get; } = [];

        public Dictionary<(int View, int Stream, int Offset), RepairKinds> Members { get; } = [];

        /// <summary>Numbers to look for in the references of what is read.</summary>
        public HashSet<int>? Wanted { get; init; }

        /// <summary>The first object read that refers to one of them, and the number it refers to.</summary>
        public (int By, int To)? Referrer { get; private set; }

        public Action<int>? Watch(int by) => Wanted is null ? null : to =>
        {
            if (Referrer is null && Wanted.Contains(to))
            {
                Referrer = (by, to);
            }
        };
    }

    /// <summary>Where in the source an offset written in the file points.</summary>
    internal long FilePosition(long offset) => offset + _bias;

    /// <summary>A lexer of the source at a position; the caller disposes it.</summary>
    internal Lexer LexerAt(long position)
    {
        _source.EnsureUnchanged();
        return new Lexer(_source, Math.Clamp(position, 0, _source.Length), window: 4096);
    }

    /// <summary>The number in the object header at a position, or -1 when there is none.</summary>
    internal long ObjectNumberAt(long position)
    {
        using Lexer lexer = LexerAt(position);
        Token number = lexer.NextToken();
        return number.Kind == TokenKind.Integer && lexer.NextToken().Kind == TokenKind.Integer && lexer.NextToken().IsKeyword("obj") ? number.Int : -1;
    }

    /// <summary>Whether a view's cross-reference data has an object in use under this number.</summary>
    internal bool IsInUse(int number, int view) => LookupEntry(view, number) is { Type: not 0 };

    /// <summary>
    /// Checks strictly how the object a view holds under this number is written. Opening and reading documents never comes
    /// here. The bytes read are charged to the <see cref="WorkMeter"/> in place.
    /// </summary>
    internal RepairKinds CheckWriting(int number, int view, StrictMemo memo)
    {
        if (LookupEntry(view, number) is not { Type: not 0 } entry)
        {
            return RepairKinds.None;
        }

        if (entry.Type == 1)
        {
            return CheckDirect(number, view, entry.A, memo);
        }

        int streamNumber = (int)Math.Min(entry.A, int.MaxValue);
        if (LookupEntry(view, streamNumber) is not { Type: 1 } container)
        {
            return RepairKinds.NotAsListed;
        }

        var data = (ObjStmData)Cache.GetOrLoad(ObjectKeys.ObjStm(view, streamNumber), (this, streamNumber, view), static s => s.Item1.LoadObjectStream(s.streamNumber, s.view), keepLarge: true);
        if (!memo.Streams.TryGetValue((view, streamNumber), out var stream))
        {
            RepairKinds found = CheckDirect(streamNumber, view, container.A, memo);
            using (var source = new MemorySource(data.Data))
            using (var lexer = new Lexer(source, 0))
            {
                using var header = new StrictSyntax(lexer, data.First, Limits.MaxNestingDepth);
                header.Header(ResolveChain(streamNumber, view) is PdfStream objects ? objects.Dictionary.GetInt("N", -1) : -1);
                found |= header.Found;
                WorkMeter.Charge(header.Reached);
            }

            if (ResolveChain(streamNumber, view) is not PdfStream s || s.Dictionary.GetInt("First", -1) != data.First)
            {
                found |= RepairKinds.NotAsListed;
            }

            int[] offsets = [.. data.Offsets];
            Array.Sort(offsets);
            WorkMeter.Charge(sizeof(int) * (long)offsets.Length);
            memo.Streams[(view, streamNumber)] = stream = (found, offsets);
        }

        int index = entry.B;
        if ((uint)index >= (uint)data.Numbers.Length || data.Numbers[index] != number || (long)data.First + data.Offsets[index] >= data.Data.Length)
        {
            return stream.Found | RepairKinds.NotAsListed;
        }

        if (!memo.Members.TryGetValue((view, streamNumber, data.Offsets[index]), out RepairKinds member))
        {
            // A member ends where the next one in the stream starts.
            int after = Array.BinarySearch(stream.Offsets, data.Offsets[index]);
            while (after < stream.Offsets.Length && stream.Offsets[after] == data.Offsets[index])
            {
                after++;
            }

            long at = (long)data.First + data.Offsets[index];
            long to = after < stream.Offsets.Length ? (long)data.First + stream.Offsets[after] : data.Data.Length;
            using var source = new MemorySource(data.Data);
            using var lexer = new Lexer(source, at);
            using var strict = new StrictSyntax(lexer, to, Limits.MaxNestingDepth) { Referred = memo.Watch(number) };
            strict.Member(at);
            WorkMeter.Charge(strict.Reached - at);
            memo.Members[(view, streamNumber, data.Offsets[index])] = member = strict.Found;
        }

        return stream.Found | member;
    }

    private RepairKinds CheckDirect(int number, int view, long offset, StrictMemo memo)
    {
        long at = offset + _bias;
        if (at < 0 || at >= _source.Length)
        {
            return RepairKinds.NotAsListed;
        }

        if (!memo.Direct.TryGetValue((at, number), out RepairKinds found))
        {
            _source.EnsureUnchanged();
            using var lexer = new Lexer(_source, at);
            using var strict = new StrictSyntax(lexer, _source.Length, Limits.MaxNestingDepth) { Referred = memo.Watch(number) };
            strict.IndirectObject(at, number, length => ResolveChain(length, view) is PdfInteger i ? i.Value : -1);
            WorkMeter.Charge(strict.Reached - at); // Stream data that was skipped counts too: the scan is bounded by it.
            memo.Direct[(at, number)] = found = strict.Found;
        }

        return found;
    }
}

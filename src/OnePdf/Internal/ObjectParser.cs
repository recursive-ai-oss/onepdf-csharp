using OnePdf.Security;

namespace OnePdf.Internal;

/// <summary>
/// Builds COS objects from tokens. Nesting is handled with an explicit stack, so input depth never becomes call depth,
/// and the depth is checked against <see cref="PdfLimits.MaxNestingDepth"/> before anything is allocated for a new level.
/// </summary>
internal sealed class ObjectParser
{
    private struct Frame
    {
        public PdfArray? Array;
        public PdfDictionary? Dict;
        public string? Key;

        // The /Contents string as stored, kept in case the dictionary turns out to be a signature.
        public PdfString? RawContents;
    }

    private readonly Lexer _lx;
    private readonly PdfResolver? _resolver;
    private readonly int _maxDepth;
    private readonly int _maxValues;
    private int _values;
    private long _textBytes; // of strings, names and keys, after unescaping
    private readonly long _maxTextBytes;

    // The outermost array or dictionary. Those inside refer to it, so it lives for as long as any of them does, and
    // the document's value count watches it.
    private PdfObject? _root;
    private readonly DiagnosticBag? _diag;
    private readonly int _objNum;
    private readonly PdfDocument? _decrypting;
    private readonly int _generation;
    private Frame[] _stack = [];

    // How objects were written is remembered only for documents that can save them again as an update, so reading costs nothing.
    private readonly bool _keepSpelling;

    public ObjectParser(Lexer lexer, PdfResolver? resolver, PdfLimits limits, DiagnosticBag? diag, int objectNumber = -1, PdfDocument? decrypting = null, int generation = 0)
    {
        _decrypting = decrypting;
        _generation = generation;
        _lx = lexer;
        _resolver = resolver;
        _maxDepth = limits.MaxNestingDepth;
        _maxValues = limits.MaxValuesPerObject;
        _maxTextBytes = ValueLedger.TextBytesFor(limits.MaxValues);
        _diag = diag;
        _objNum = objectNumber;
        _keepSpelling = resolver?.Doc.KeepsSpelling == true;
    }

    /// <summary>Rough bytes of managed memory the objects built so far take, for the cache budget.</summary>
    public long EstimatedBytes { get; private set; }

    /// <summary>
    /// Reads one object. Returns null at the end of data, or when the next thing is a bare keyword (returned in
    /// <paramref name="keyword"/>, with the lexer left after it).
    /// </summary>
    public PdfObject? ReadObject(out string? keyword)
    {
        _values = 0;
        _textBytes = 0;
        _root = null;
        PdfObject? result;
        _lx.TextBound = _maxTextBytes;
        try
        {
            result = ReadValue(out keyword);
        }
        catch (PdfLimitException e) when (e.PerObject)
        {
            WorkMeter.Refuse(e.Message);
            throw new PdfLimitException(e.Message) { ObjectNumber = _objNum, PerObject = true };
        }
        finally
        {
            _lx.TextRoom = long.MaxValue;
        }

        // A lone string or name is counted for its bytes.
        PdfObject? holder = _root ?? result;
        if (holder is not null && (_values > 0 || _textBytes > 0))
        {
            _resolver?.Doc.Values?.Add(holder, _values, _textBytes, _objNum);
        }

        return result;
    }

    private PdfObject? ReadValue(out string? keyword)
    {
        keyword = null;
        int depth = 0;
        while (true)
        {
            _lx.TextRoom = _maxTextBytes - _textBytes;
            Token t = _lx.NextToken();
            PdfObject? value = null;
            switch (t.Kind)
            {
                case TokenKind.Eof:
                    if (depth == 0)
                    {
                        return null;
                    }

                    _diag?.Warn("Unexpected end of data inside an array or dictionary; closed it.", _objNum, t.Start);
                    value = Unwind(ref depth);
                    return value;
                case TokenKind.Junk:
                    continue;
                case TokenKind.ArrayOpen:
                    Push(ref depth, new Frame { Array = Inside(new PdfArray(_resolver)) }, t.Start);
                    continue;
                case TokenKind.DictOpen:
                    Push(ref depth, new Frame { Dict = Inside(new PdfDictionary(_resolver)) }, t.Start);
                    continue;
                case TokenKind.ArrayClose:
                    if (depth > 0 && _stack[depth - 1].Array is not null)
                    {
                        value = _stack[--depth].Array;
                        break;
                    }

                    _diag?.Warn("Stray ']' ignored.", _objNum, t.Start);
                    continue;
                case TokenKind.DictClose:
                    if (depth > 0 && _stack[depth - 1].Dict is not null)
                    {
                        if (_stack[depth - 1].Key is not null)
                        {
                            _diag?.Warn("Dictionary key without a value dropped.", _objNum, t.Start);
                        }

                        value = RestoreSignatureContents(ref _stack[--depth]);
                        break;
                    }

                    _diag?.Warn("Stray '>>' ignored.", _objNum, t.Start);
                    continue;
                case TokenKind.Integer:
                    value = ReadIntegerOrReference(t);
                    break;
                case TokenKind.Real:
                    var real = Count(new PdfReal(t.Real), 24);
                    if (_keepSpelling)
                    {
                        EstimatedBytes += SourceSpelling.Real(real, _lx, t.Start);
                    }

                    value = real;
                    break;
                case TokenKind.String:
                    _textBytes += _lx.TextLength;
                    if (_decrypting is not null && depth > 0 && _stack[depth - 1].Dict is not null && _stack[depth - 1].Key == "Contents")
                    {
                        var stored = new PdfString(t.Bytes!);
                        if (_keepSpelling)
                        {
                            EstimatedBytes += SourceSpelling.String(stored, _lx, t.Start);
                        }

                        _stack[depth - 1].RawContents = stored;
                    }

                    if (_decrypting is null)
                    {
                        var text = Count(new PdfString(t.Bytes!), 32 + t.Bytes!.Length);
                        if (_keepSpelling)
                        {
                            EstimatedBytes += SourceSpelling.String(text, _lx, t.Start);
                        }

                        value = text;
                    }
                    else
                    {
                        byte[] plain = _decrypting.DecryptStringBytes(t.Bytes!, _objNum, _generation, out DecryptIssues damage);
                        value = Count(new PdfString(plain) { DecryptDamage = damage }, 32 + t.Bytes!.Length);
                    }

                    break;
                case TokenKind.Name:
                    _textBytes += _lx.TextLength;
                    if (depth > 0 && _stack[depth - 1].Dict is not null && _stack[depth - 1].Key is null)
                    {
                        // A dictionary key: no object is needed for it.
                        _stack[depth - 1].Key = Spelled(t);
                        EstimatedBytes += 16;
                        continue;
                    }

                    value = Count(new PdfName(Spelled(t)), 32 + (2 * t.Text!.Length));
                    break;
                case TokenKind.Keyword:
                    switch (t.Text)
                    {
                        case "true":
                            value = Count(new PdfBoolean(true), 24);
                            break;
                        case "false":
                            value = Count(new PdfBoolean(false), 24);
                            break;
                        case "null":
                            value = PdfNull.Instance;
                            break;
                        case "endobj" or "endstream" or "stream" or "obj" or "xref" or "trailer" or "startxref":
                            if (depth == 0)
                            {
                                keyword = t.Text;
                                return null;
                            }

                            _diag?.Warn($"Unterminated array or dictionary before '{t.Text}'; closed it.", _objNum, t.Start);
                            _lx.Position = t.Start;
                            return Unwind(ref depth);
                        default:
                            continue; // unknown bare keyword: skipped
                    }

                    break;
            }

            if (depth == 0)
            {
                return value;
            }

            Attach(ref _stack[depth - 1], value!, t.Start);
        }
    }

    private PdfObject? Unwind(ref int depth)
    {
        PdfObject? result = null;
        while (depth > 0)
        {
            ref Frame f = ref _stack[--depth];
            PdfObject done = f.Array is not null ? f.Array : RestoreSignatureContents(ref f);
            if (depth == 0)
            {
                result = done;
            }
            else
            {
                Attach(ref _stack[depth - 1], done, -1);
            }
        }

        return result;
    }

    /// <summary>
    /// ISO 32000-2 7.6.2: strings in a signature dictionary's /Contents are not encrypted. Whether a dictionary is one is only
    /// known once it is complete (/Type and /ByteRange may follow /Contents), so the string was decrypted on the way in
    /// and is put back as stored here.
    /// </summary>
    private static PdfDictionary RestoreSignatureContents(ref Frame f)
    {
        PdfDictionary d = f.Dict!;
        if (f.RawContents is not null && d.GetRaw("Contents") is PdfString
            && (d.ContainsKey("ByteRange") || (d.GetRaw("Type") is PdfName { Value: "Sig" or "DocTimeStamp" })))
        {
            // Stored strings here are not ciphertext, so their spelling counts.
            d.Set("Contents", f.RawContents);
        }

        return d;
    }

    private void Push(ref int depth, Frame f, long at)
    {
        if (depth >= _maxDepth)
        {
            throw new PdfLimitException($"Arrays and dictionaries are nested deeper than {_maxDepth} levels.") { ObjectNumber = _objNum, Offset = at };
        }

        if (depth == _stack.Length)
        {
            Array.Resize(ref _stack, Math.Max(4, _stack.Length * 2));
        }

        EstimatedBytes += 64;
        _stack[depth++] = f;
    }

    private PdfArray Inside(PdfArray array)
    {
        array.Root = _root;
        _root ??= array;
        return array;
    }

    private PdfDictionary Inside(PdfDictionary dictionary)
    {
        dictionary.Root = _root;
        _root ??= dictionary;
        return dictionary;
    }

    // One value of an array or one entry of a dictionary, counted before it is stored.
    private void CountValue(long at)
    {
        if (++_values > _maxValues || _values < 0)
        {
            throw new PdfLimitException($"The object has more than {_maxValues} values (PdfLimits.MaxValuesPerObject).") { ObjectNumber = _objNum, Offset = at, PerObject = true };
        }
    }

    private void Attach(ref Frame f, PdfObject value, long at)
    {
        if (f.Array is not null)
        {
            CountValue(at);
            f.Array.Add(value);
            EstimatedBytes += 8;
            return;
        }

        if (f.Key is null)
        {
            if (value is PdfName n)
            {
                f.Key = n.Value;
            }
            else
            {
                _diag?.Warn("Dictionary key is not a name; entry skipped.", _objNum, at);
            }

            return;
        }

        CountValue(at);
        if (value is not PdfNull)
        {
            f.Dict!.Set(f.Key, value);
            EstimatedBytes += 56;
        }
        else
        {
            // A null reads as no entry. The signature check also asks whether these two were written that way.
            f.Dict!.WrittenNullKids |= f.Key == "Kids";
            f.Dict.WrittenNullParent |= f.Key == "Parent";
            if (_keepSpelling)
            {
                SourceSpelling.Null(f.Dict!, f.Key);
                EstimatedBytes += 64;
            }
        }

        f.Key = null;
    }

    private string Spelled(in Token name)
    {
        if (!_keepSpelling)
        {
            return name.Text!;
        }

        long memory = 0;
        string result = SourceSpelling.Name(name.Text!, _lx, name.Start, ref memory);
        EstimatedBytes += memory;
        return result;
    }

    private PdfObject ReadIntegerOrReference(Token t)
    {
        long end = _lx.Position;
        if (t.Int >= 0 && t.Int <= int.MaxValue)
        {
            long save = _lx.Position;
            Token g = _lx.NextToken();
            if (g.Kind == TokenKind.Integer && g.Int is >= 0 and <= 65535)
            {
                Token r = _lx.NextToken();
                if (r.IsKeyword("R"))
                {
                    _resolver?.Doc.NoteReference((int)t.Int);
                    return Count(new PdfReference((int)t.Int, (int)g.Int), 32);
                }
            }

            _lx.Position = save;
        }

        PdfInteger integer = Count(new PdfInteger(t.Int), 24);
        long after = _lx.Position;
        if (_keepSpelling)
        {
            _lx.Position = end;
            EstimatedBytes += SourceSpelling.Integer(integer, _lx, t.Start);
            _lx.Position = after;
        }

        return integer;
    }

    private T Count<T>(T o, int bytes)
        where T : PdfObject
    {
        EstimatedBytes += bytes;
        return o;
    }
}

using System.Globalization;

namespace OnePdf;

/// <summary>
/// A signature dictionary found in a document: its metadata as data, and <see cref="Verify"/> to check it.
/// Reading these properties never verifies anything and never leaves the document.
/// </summary>
public sealed class PdfSignature
{
    private readonly Lazy<Internal.ByteRangeInfo> _range;

    internal PdfSignature(PdfDocument document, PdfDictionary dictionary, PdfFormField? field)
    {
        Document = document;
        Dictionary = dictionary;
        Field = field;
        FieldName = field?.FullName;
        SubFilter = dictionary.GetName("SubFilter");
        Filter = dictionary.GetName("Filter");
        Name = dictionary.GetString("Name")?.GetText();
        Reason = dictionary.GetString("Reason")?.GetText();
        Location = dictionary.GetString("Location")?.GetText();
        ContactInfo = dictionary.GetString("ContactInfo")?.GetText();
        string? type = dictionary.GetName("Type");
        Kind = type == "DocTimeStamp" || SubFilter == "ETSI.RFC3161" ? PdfSignatureKind.DocumentTimestamp : PdfSignatureKind.Signature;
        if (dictionary.GetString("M") is { } m && PdfDate.TryParse(m.GetText(), out DateTimeOffset when))
        {
            SigningTime = when;
        }

        RawContents = dictionary.GetString("Contents")?.Bytes ?? ReadOnlyMemory<byte>.Empty;
        // ISO 32000-2 12.8.1 has both values as direct objects: /Contents is the very string the byte range leaves out, and a range
        // that is an indirect object, or holds indirect numbers, can be pointed at something other than what the file shows.
        IndirectValues = dictionary.GetRaw("Contents") is PdfReference || dictionary.GetRaw("ByteRange") is PdfReference;
        if (dictionary.Get("ByteRange") is PdfArray br && br.Count <= 64)
        {
            var list = new List<long>(br.Count);
            for (int k = 0; k < br.Count; k++)
            {
                IndirectValues |= br.GetRaw(k) is PdfReference;
            }

            foreach (PdfObject? o in br.Items)
            {
                if (o is PdfInteger i)
                {
                    list.Add(i.Value);
                }
                else
                {
                    list = [];
                    break;
                }
            }

            ByteRange = list.Count > 0 ? list : null;
        }

        ReadReferences();
        _range = new Lazy<Internal.ByteRangeInfo>(() => Internal.ByteRangeInfo.Analyze(this), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>The document this signature was found in.</summary>
    public PdfDocument Document { get; }

    /// <summary>Signature or document time-stamp.</summary>
    public PdfSignatureKind Kind { get; }

    /// <summary>The signature dictionary (the field's <c>/V</c>).</summary>
    public PdfDictionary Dictionary { get; }

    /// <summary>The signature field that holds it, or null when found only through <c>/Perms</c>.</summary>
    public PdfFormField? Field { get; }

    /// <summary>The fully qualified field name, if there is a field.</summary>
    public string? FieldName { get; }

    /// <summary>The <c>/SubFilter</c> name, e.g. <c>adbe.pkcs7.detached</c>, <c>ETSI.CAdES.detached</c> or <c>ETSI.RFC3161</c>.</summary>
    public string? SubFilter { get; }

    /// <summary>The <c>/Filter</c> name (the signature handler, e.g. <c>Adobe.PPKLite</c>).</summary>
    public string? Filter { get; }

    /// <summary>The signer's name as written in <c>/Name</c>; not authenticated. The certificate subject is in the verification result.</summary>
    public string? Name { get; }

    /// <summary>The <c>/Reason</c> text, or null.</summary>
    public string? Reason { get; }

    /// <summary>The <c>/Location</c> text, or null.</summary>
    public string? Location { get; }

    /// <summary>The <c>/ContactInfo</c> text, or null.</summary>
    public string? ContactInfo { get; }

    /// <summary>The <c>/M</c> signing time as written in the dictionary; not authenticated. Null when absent or unparsable.</summary>
    public DateTimeOffset? SigningTime { get; }

    /// <summary>
    /// The <c>/ByteRange</c> values as written (normally four), or null when absent or not made of integers. Use
    /// <see cref="PdfSignatureVerification.ByteRange"/> for a verdict.
    /// </summary>
    public IReadOnlyList<long>? ByteRange { get; }

    /// <summary>
    /// The raw <c>/Contents</c> bytes (the CMS or time-stamp token, followed by zero padding). The reader never decrypts this
    /// string, as ISO 32000-2 7.6.2 requires, so it is the same in encrypted and plain files.
    /// </summary>
    public ReadOnlyMemory<byte> Contents => RawContents;

    /// <summary>
    /// Opens the signed bytes: the two <c>/ByteRange</c> ranges concatenated, which is what the signature's digest covers (ISO 32000-2
    /// 12.8.1). The stream is read-only and seekable, reads through the document's source in place (the file is not copied into
    /// memory), and stays valid only while the document is open.
    /// </summary>
    /// <remarks>It returns the bytes the ranges name even when the signature does not verify; use <see cref="Verify"/> for a verdict.</remarks>
    /// <returns>The stream, or null when <c>/ByteRange</c> is missing, malformed, does not start at 0, overlaps itself or lies outside the file.</returns>
    public Stream? OpenSignedData()
    {
        Internal.ByteRangeInfo r = _range.Value;
        if (r.Status is PdfByteRangeStatus.Missing or PdfByteRangeStatus.Malformed or PdfByteRangeStatus.DoesNotStartAtZero or PdfByteRangeStatus.OverlapOrGap or PdfByteRangeStatus.OutsideFile)
        {
            return null;
        }

        return new SignedDataStream(Document, r.HoleStart, r.SecondStart, r.SecondLength);
    }

    internal ReadOnlyMemory<byte> RawContents { get; }

    /// <summary>True when <c>/Contents</c> or <c>/ByteRange</c> (or a number in it) is an indirect reference.</summary>
    internal bool IndirectValues { get; }

    /// <summary>
    /// The document permission level this signature declares when it certifies the document (<c>/DocMDP</c> transform or
    /// <c>/Perms /DocMDP</c>): 1 no changes, 2 form fill and signing, 3 also annotations. Null for an approval signature.
    /// </summary>
    public int? CertificationLevel { get; private set; }

    /// <summary>The field lock that applies to changes after this signature: the field's <c>/Lock</c>, else a FieldMDP transform.</summary>
    public PdfSignatureLock? FieldLock { get; private set; }

    /// <summary>
    /// The index in <see cref="PdfDocument.Revisions"/> of the revision this signature covers (the one that ends where the
    /// byte ranges end), or -1 when the byte range is not valid.
    /// </summary>
    public int CoveredRevision => _range.Value.Status == PdfByteRangeStatus.Valid ? _range.Value.Revision : -1;

    /// <summary>True when the file has revisions after the covered one. False when the byte range is not valid.</summary>
    public bool HasLaterRevisions => CoveredRevision >= 0 && CoveredRevision < Document.Revisions.Count - 1;

    internal Internal.ByteRangeInfo Range => _range.Value;

    /// <summary>
    /// Checks the signature: byte range, digest, cryptographic signature, certificate chain, time-stamp and changes after signing.
    /// Never contacts a network and never runs anything in the document.
    /// </summary>
    /// <param name="options">Trust anchors and policies; null means no trust anchors, so chains report <see cref="PdfChainStatus.UntrustedRoot"/>.</param>
    /// <param name="cancellationToken">Checked while the byte ranges are hashed.</param>
    /// <exception cref="OperationCanceledException">Cancelled.</exception>
    public PdfSignatureVerification Verify(PdfSignatureVerifyOptions? options = null, CancellationToken cancellationToken = default) =>
        Internal.SignatureVerifier.Verify(this, options ?? new PdfSignatureVerifyOptions(), cancellationToken);

    private void ReadReferences()
    {
        NoteHolders(Dictionary, "Reference");
        PermissionUnreadable |= IsUnreadableReference(Dictionary);
        PdfObject? refs = Dictionary.Get("Reference");
        if (refs is PdfArray arr)
        {
            for (int i = 0; i < Math.Min(arr.Count, 16); i++)
            {
                Note(arr.GetRaw(i));
                if (arr[i] is not PdfDictionary r)
                {
                    continue;
                }

                string? method = r.GetName("TransformMethod");
                PdfDictionary? p = r.GetDictionary("TransformParams");
                Note(r.GetRaw("TransformParams"));
                if (method == "FieldMDP" && !HasLockAction(p))
                {
                    LocksEveryField = true;
                }

                if (method == "DocMDP" && CertificationLevel is null)
                {
                    CertificationLevel = p is null ? 2 : ClampLevel(p.GetInt("P", 2));
                }
                else if (method == "FieldMDP" && FieldLock is null && p is not null)
                {
                    FieldLock = ReadLock(p, false);
                }
            }
        }

        if (Field?.Dictionary is { } field && field.Get("Lock") is { } written and not PdfNull)
        {
            NoteHolders(field, "Lock");
            var lockDict = written as PdfDictionary;
            LocksEveryField |= !HasLockAction(lockDict);
            PermissionUnreadable |= lockDict is null || IsUnreadablePermission(lockDict);
            if (lockDict is not null)
            {
                FieldLock = ReadLock(lockDict, true);
            }
        }

        if (CertificationLevel is null && Document.Catalog.GetDictionary("Perms") is { } perms && perms.GetRaw("DocMDP") is PdfReference pr && Dictionary.Reference is { } mine
            && pr.Number == mine.Number)
        {
            CertificationLevel = 2;
        }
    }

    // A lock that does not say which fields it means: every field counts as locked. FieldLock stays what can be read.
    internal bool LocksEveryField { get; private set; }

    // Something that limits later changes is there and cannot be read: which changes are permitted cannot be told.
    internal bool PermissionUnreadable { get; private set; }

    // The numbered objects that hold this signature's locks and permissions.
    internal HashSet<int> LockHolders { get; } = [];

    private void Note(PdfObject? raw)
    {
        if (raw is PdfReference r)
        {
            LockHolders.Add(r.Number);
        }
    }

    // The dictionary that has the entry, and the object the entry is where it is one of its own.
    private void NoteHolders(PdfDictionary holder, string key)
    {
        if (holder.GetRaw(key) is { } raw)
        {
            Note(holder.Reference);
            Note(raw);
        }
    }

    private static bool HasLockAction(PdfDictionary? d) => d?.GetName("Action") is "Include" or "Exclude" or "All";

    // ISO 32000-2 Tables 236 and 257: a level is 1, 2 or 3.
    private static bool IsUnreadablePermission(PdfDictionary? d) => d?.Get("P") is not (null or PdfNull or PdfInteger { Value: >= 1 and <= 3 });

    // Whether the signature's /Reference, or what stands in it, is not of the type it has to be (ISO 32000-2 Table 253). The /P of
    // usage rights is a boolean, so levels and field lists are only looked at for the two methods that limit changes.
    internal static bool IsUnreadableReference(PdfDictionary signature)
    {
        static bool Is<T>(PdfDictionary d, string key)
            where T : PdfObject => d.Get(key) is null or PdfNull or T;

        if (signature.Get("Reference") is not { } written || written is PdfNull)
        {
            return false;
        }

        if (written is not PdfArray references)
        {
            return true;
        }

        Internal.WorkMeter.Charge(16L * references.Count);
        for (int i = 0; i < references.Count; i++)
        {
            if (references[i] is not PdfDictionary r || !Is<PdfName>(r, "TransformMethod") || !Is<PdfDictionary>(r, "TransformParams"))
            {
                return true;
            }

            if (r.GetName("TransformMethod") is not ("DocMDP" or "FieldMDP") || r.GetDictionary("TransformParams") is not { } p)
            {
                continue;
            }

            if (IsUnreadablePermission(p) || !Is<PdfName>(p, "Action") || !Is<PdfArray>(p, "Fields"))
            {
                return true;
            }

            if (p.Get("Fields") is PdfArray fields)
            {
                Internal.WorkMeter.Charge(16L * fields.Count);
                for (int k = 0; k < fields.Count; k++)
                {
                    if (fields[k] is not PdfString)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    internal static int ClampLevel(long p) => p is >= 1 and <= 3 ? (int)p : 2;

    private const int MaxLockNames = 100_000;

    internal static PdfSignatureLock? ReadLock(PdfDictionary d, bool withPermission)
    {
        string? action = d.GetName("Action");
        PdfLockAction a = action switch
        {
            "Include" => PdfLockAction.Include,
            "Exclude" => PdfLockAction.Exclude,
            "All" => PdfLockAction.All,
            _ => (PdfLockAction)(-1),
        };
        if ((int)a < 0)
        {
            return null;
        }

        var names = new List<string>();
        PdfObject? listed = d.Get("Fields");
        bool unreadable = listed is not (null or PdfNull or PdfArray);
        if (listed is PdfArray f)
        {
            unreadable = f.Count > MaxLockNames;
            for (int i = 0; i < Math.Min(f.Count, MaxLockNames); i++)
            {
                if (f[i] is PdfString s)
                {
                    names.Add(s.GetText());
                }
                else
                {
                    unreadable = true;
                }
            }
        }

        int? perm = withPermission && d.Get("P") is PdfInteger pi ? ClampLevel(pi.Value) : null;
        return new PdfSignatureLock(a, names, perm) { Unreadable = unreadable };
    }

    /// <summary>A short description for logs.</summary>
    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture, $"{Kind} {FieldName ?? "(no field)"} {SubFilter}");
}

public sealed partial class PdfDocument
{
    /// <summary>
    /// The signatures and document time-stamps in the newest revision: every signature field that has a value, plus the
    /// <c>/Perms /DocMDP</c> signature if no field refers to it. In file order. Nothing is verified.
    /// </summary>
    /// <returns>An empty list when the document has none.</returns>
    public IReadOnlyList<PdfSignature> GetSignatures()
    {
        ThrowIfDisposed();
        var found = new List<PdfSignature>();
        var seen = new HashSet<int>();
        if (Form is { } form)
        {
            foreach (PdfFormField f in form.AllFields)
            {
                if (f.Kind == PdfFieldKind.Signature && f.RawValue is PdfDictionary d && Add(d))
                {
                    found.Add(new PdfSignature(this, d, f));
                }
            }
        }

        if (Catalog.GetDictionary("Perms")?.GetDictionary("DocMDP") is { } cert && Add(cert))
        {
            found.Add(new PdfSignature(this, cert, null));
        }

        found.Sort(static (a, b) =>
        {
            int c = EndOf(a).CompareTo(EndOf(b));
            return c != 0 ? c : (a.Dictionary.Reference?.Number ?? 0).CompareTo(b.Dictionary.Reference?.Number ?? 0);
        });
        return found;

        bool Add(PdfDictionary d) => d.Reference is not { } r || seen.Add(r.Number);

        static long EndOf(PdfSignature s) => s.ByteRange is { Count: 4 } r && r[2] >= 0 && r[3] >= 0 && r[2] <= long.MaxValue - r[3] ? r[2] + r[3] : long.MaxValue;
    }

    /// <summary>Verifies every signature (see <see cref="PdfSignature.Verify"/>) and returns the results with a summary.</summary>
    /// <param name="options">Trust anchors and policies.</param>
    /// <param name="cancellationToken">Checked while hashing.</param>
    public PdfSignatureReport VerifySignatures(PdfSignatureVerifyOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new PdfSignatureVerifyOptions();
        var results = new List<PdfSignatureVerification>();
        var checks = new Internal.SignatureChecks();
        foreach (PdfSignature s in GetSignatures())
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(Internal.SignatureVerifier.Verify(s, options, cancellationToken, checks: checks));
        }

        return new PdfSignatureReport(results);
    }
}

public sealed partial class PdfFormField
{
    /// <summary>The signature this field holds, or null when it is not a signed signature field.</summary>
    public PdfSignature? GetSignature() => Kind == PdfFieldKind.Signature && RawValue is PdfDictionary d ? new PdfSignature(_doc, d, this) : null;
}

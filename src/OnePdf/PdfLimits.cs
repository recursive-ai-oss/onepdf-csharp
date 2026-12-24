namespace OnePdf;

/// <summary>
/// Bounds that keep hostile or damaged files from exhausting memory or time. Each bound is checked against the declared
/// or running value before the allocation or work it guards. All defaults are untuned starting values.
/// </summary>
public sealed record PdfLimits
{
    /// <summary>The defaults, safe for untrusted input.</summary>
    public static PdfLimits Default { get; } = new();

    /// <summary>No practical bounds; for trusted input only. Sizes are still capped by what a .NET array can hold.</summary>
    public static PdfLimits Unrestricted { get; } = new()
    {
        MaxDecodedStreamBytes = int.MaxValue,
        MaxExpansionRatio = long.MaxValue / 2,
        MaxNestingDepth = 100_000,
        MaxValuesPerObject = int.MaxValue,
        MaxValues = long.MaxValue,
        MaxRecursionDepth = 100_000,
        MaxObjects = int.MaxValue,
        MaxOperatorsPerPage = long.MaxValue,
        MaxType4Operations = long.MaxValue,
        MaxFilterChainLength = int.MaxValue,
        MaxDrawCallsPerPage = long.MaxValue,
        MaxGlyphsPerPage = long.MaxValue,
        MaxImagePixels = long.MaxValue,
        MaxMetadataBytes = int.MaxValue,
        MaxAppearanceText = 1 << 24,
        MaxAppearanceItems = 1 << 24,
    };

    /// <summary>Most characters of a field value or annotation text that a generated appearance shows; the rest is cut off with a diagnostic. Default 65,536.</summary>
    public int MaxAppearanceText { get; init; } = 1 << 16;

    /// <summary>Most items (quadrilaterals, vertices, ink points, list box rows, comb cells) that a generated appearance draws; the rest is left out with a diagnostic. Default 65,536.</summary>
    public int MaxAppearanceItems { get; init; } = 1 << 16;

    /// <summary>Largest decoded stream in bytes. Default 256 MiB.</summary>
    public long MaxDecodedStreamBytes { get; init; } = 256L << 20;

    /// <summary>Largest ratio of decoded to encoded bytes for expanding filters, applied once the output passes <see cref="ExpansionCheckThreshold"/>. Default 1100.</summary>
    public long MaxExpansionRatio { get; init; } = 1100;

    /// <summary>Output size in bytes below which the expansion ratio is not checked. Default 16 MiB.</summary>
    public long ExpansionCheckThreshold { get; init; } = 16L << 20;

    /// <summary>Deepest nesting of arrays and dictionaries inside one object. Default 256.</summary>
    public int MaxNestingDepth { get; init; } = 256;

    /// <summary>
    /// Most values in one parsed object: every array element and every dictionary entry counts as one, nested ones
    /// included. An object with more is not read: asking for it, or for anything that needs it, throws
    /// <see cref="PdfLimitException"/> with a message that names this setting, and an error diagnostic names the object.
    /// Default 1,048,576 (2^20). Raise it, or use <see cref="Unrestricted"/>, to read larger objects.
    /// </summary>
    public int MaxValuesPerObject { get; init; } = 1 << 20;

    /// <summary>
    /// Most values, counted as for <see cref="MaxValuesPerObject"/>, in all the parsed objects that are in memory at the
    /// same time, whether the document holds them (pages, form fields, annotations, an editable document) or the caller
    /// does. Objects that were read and have been let go do not count, so reading a large document from end to end does
    /// not add up. The object that does not fit throws <see cref="PdfLimitException"/> with a message that names this
    /// setting.
    /// </summary>
    /// <remarks>
    /// <para><b>Default:</b> when this property is not set, the limit of an opened document follows the length of its file: one
    /// value for each byte, at least 4,194,304 (2^22) and at most 16,777,216 (2^24), so files up to 4 MiB have 4,194,304 and
    /// files from 16 MiB have 16,777,216. A stream that cannot seek is counted after it has been read. The property itself
    /// reads 4,194,304 when not set; <see cref="PdfDocument.Limits"/> has the number in force for a document. A value that is
    /// set applies exactly, whatever the file's length. Raise it, or use <see cref="Unrestricted"/>, to hold more. A program
    /// that opens files from strangers can set a lower value, to bound the memory such a file can take.</para>
    /// <para>To see what is still held, a full garbage collection is run when the values read since the last one could pass
    /// the limit, and before the limit is reported the object cache is emptied. After a collection the next one waits for
    /// another quarter of the limit to be read, and what a document reads first is not watched at all, so more than the
    /// limit can be held before the first such exception, and small objects can still be read after it. What is held stays
    /// below one and a half times the limit, whatever a caller does after the exception.</para>
    /// <para>The bytes of the strings and names those objects hold, keys included and counted after unescaping, are bounded
    /// in the same way, at 32 bytes for each value of this limit (128 to 512 MiB by default); one object whose text is over
    /// that is not read to its end. The count is kept per open document. A very large document that is held in memory as a
    /// whole, for example to edit and save it, can still reach the limit; raise it for that.</para>
    /// </remarks>
    public long MaxValues
    {
        get => _maxValues ?? LeastDefaultValues;
        init => _maxValues = value;
    }

    private const long LeastDefaultValues = 1L << 22;
    private const long MostDefaultValues = 1L << 24;

    // Null while the caller has not set it: the default then follows the file's length.
    private readonly long? _maxValues;

    /// <summary>These limits as they apply to a file of <paramref name="length"/> bytes.</summary>
    internal PdfLimits ForFileLength(long length) =>
        _maxValues is null && length > LeastDefaultValues ? this with { MaxValues = Math.Min(length, MostDefaultValues) } : this;

    /// <summary>Deepest chain of form XObjects, patterns, Type 3 glyphs and annotations, and of indirect references followed in a row. Default 32.</summary>
    public int MaxRecursionDepth { get; init; } = 32;

    /// <summary>Most indirect objects a document may declare. Default 2^23.</summary>
    public int MaxObjects { get; init; } = 1 << 23;

    /// <summary>Most content operators on one page. Default 2^24.</summary>
    public long MaxOperatorsPerPage { get; init; } = 1L << 24;

    /// <summary>
    /// Most calls the interpreter makes to the device on one page (paths, clips, glyph runs, images, shadings and groups, with forms
    /// and annotations included). Past it the page stops with an error diagnostic. Nested forms can draw one small shape
    /// millions of times within <see cref="MaxOperatorsPerPage"/>; this is what keeps a recording device small. Default 2^21.
    /// </summary>
    public long MaxDrawCallsPerPage { get; init; } = 1L << 21;

    /// <summary>
    /// Most glyphs shown on one page (forms and annotations included), counted before each glyph is built. Past it the page stops
    /// with an error diagnostic and the text shown so far is kept, so one huge string cannot exhaust memory. Default 2^19.
    /// </summary>
    public long MaxGlyphsPerPage { get; init; } = 1L << 19;

    /// <summary>Most operations in one evaluation of a Type 4 function. Default 100,000.</summary>
    public long MaxType4Operations { get; init; } = 100_000;

    /// <summary>
    /// Most filters in one stream's <c>/Filter</c> array (ISO 32000-2 7.4). Real files use one to three. A longer chain makes the stream
    /// unreadable: <see cref="PdfStream.GetDecodedBytes"/> throws <see cref="PdfLimitException"/>, and an inline image stops the page with the
    /// same error. Checked before any stage runs. Default 32.
    /// </summary>
    public int MaxFilterChainLength { get; init; } = 32;

    /// <summary>Most pixels in one image. Default 2^28.</summary>
    public long MaxImagePixels { get; init; } = 1L << 28;

    /// <summary>Most bytes of metadata read. Default 64 MiB.</summary>
    public int MaxMetadataBytes { get; init; } = 64 << 20;
}

/// <summary>Options for opening a document.</summary>
public sealed record PdfOpenOptions
{
    /// <summary>
    /// When true, every repair and every tolerated irregularity (a diagnostic of severity <see cref="PdfSeverity.Warning"/> or
    /// worse) throws <see cref="PdfFormatException"/> instead of being recorded. Default false.
    /// </summary>
    public bool Strict { get; init; }

    /// <summary>The bounds to apply. Default <see cref="PdfLimits.Default"/>.</summary>
    public PdfLimits Limits { get; init; } = PdfLimits.Default;

    /// <summary>
    /// Budget in bytes for parsed objects and decoded streams kept in memory. Least recently used entries are dropped
    /// beyond it and parsed again on demand. Default 64 MiB.
    /// </summary>
    public long ObjectCacheBytes { get; init; } = 64L << 20;

    /// <summary>
    /// The password to open an encrypted document with, tried as the user password and then as the owner password. Null or
    /// empty means the empty password, which opens documents that have no user password. A wrong password raises
    /// <see cref="PdfPasswordException"/>. For revisions 5 and 6 the text is prepared as the specification says (SASLprep-style
    /// normalization, UTF-8, at most 127 bytes); earlier revisions use the PDFDocEncoding / Latin-1 bytes.
    /// </summary>
    public string? Password { get; init; }

    /// <summary>For stream sources: leave the stream open when the document is disposed. Default false.</summary>
    public bool LeaveOpen { get; init; }

    /// <summary>
    /// Opens the document for changing: its objects can then be modified, added and removed, and saved with
    /// <see cref="PdfDocument.Save(Stream, PdfSaveOptions?, CancellationToken)"/> or <see cref="PdfDocument.SaveIncremental(Stream, PdfSaveOptions?, CancellationToken)"/>.
    /// Every object that is read stays in memory for the life of the document, so the object cache budget no longer bounds memory.
    /// Default false: a document opened without it is read-only and thread-safe as always (it can still be saved unchanged).
    /// </summary>
    public bool AllowEditing { get; init; }
}

/// <summary>How serious a <see cref="PdfDiagnostic"/> is.</summary>
public enum PdfSeverity
{
    /// <summary>Worth knowing; nothing was wrong with the file.</summary>
    Info = 0,

    /// <summary>The file deviates from the specification and was repaired or tolerated.</summary>
    Warning = 1,

    /// <summary>Content could not be recovered and was dropped or replaced by an empty value.</summary>
    Error = 2,
}

/// <summary>A repair or irregularity found while reading a document.</summary>
/// <param name="Severity">How serious it is.</param>
/// <param name="ObjectNumber">The indirect object number concerned, or -1.</param>
/// <param name="Offset">The byte offset in the file concerned, or -1.</param>
/// <param name="Message">A plain-language description.</param>
public sealed record PdfDiagnostic(PdfSeverity Severity, int ObjectNumber, long Offset, string Message)
{
    /// <inheritdoc/>
    public override string ToString() =>
        $"{Severity}: {Message}" + (ObjectNumber >= 0 ? $" (object {ObjectNumber})" : "") + (Offset >= 0 ? $" (offset {Offset})" : "");
}

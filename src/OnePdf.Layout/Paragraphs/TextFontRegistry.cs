using System.Globalization;
using OneFont;
#if !LAYOUT_CORE
using OnePdf.Fonts;
#endif

namespace OnePdf.Layout;

/// <summary>One face known to a <see cref="TextFontRegistry"/>.</summary>
internal sealed class FontEntry
{
    private readonly Func<byte[]>? _loader;
    private readonly int _faceIndex;
    private byte[]? _data;
    private FontFace? _face;
    private PdfFontSource? _source;
    private readonly object _gate = new();

    public FontEntry(string family, int weight, int width, bool italic, Func<byte[]> loader, int faceIndex)
    {
        Family = family;
        Weight = weight;
        Width = width;
        Italic = italic;
        _loader = loader;
        _faceIndex = faceIndex;
    }

    /// <summary>A standard-14 entry: measured with the metric-compatible substitute face, drawn with the standard font.</summary>
    public FontEntry(string standardName, FontEntry metricFace)
    {
        Family = standardName;
        Weight = metricFace.Weight;
        Width = metricFace.Width;
        Italic = metricFace.Italic;
        StandardName = standardName;
        MetricFace = metricFace;
    }

    public string Family { get; }

    public int Weight { get; }

    public int Width { get; }

    public bool Italic { get; }

    /// <summary>The PDF standard font name for an unshaped entry, else null.</summary>
    public string? StandardName { get; }

    private FontEntry? MetricFace { get; }

    public byte[] Data
    {
        get
        {
            if (MetricFace is not null)
            {
                return MetricFace.Data;
            }

            if (Volatile.Read(ref _data) is { } ready)
            {
                return ready;
            }

            // One thread loads; the others wait. Thirty-two documents starting together would otherwise each read and parse the same file.
            lock (_gate)
            {
                return _data ??= _loader!();
            }
        }
    }

    /// <summary>The font file as the writer wants it, read once and shared by every document laid out with this entry.</summary>
    public PdfFontSource Source
    {
        get
        {
            if (Volatile.Read(ref _source) is { } ready)
            {
                return ready;
            }

            byte[] data = Data;
            lock (_gate)
            {
                return _source ??= PdfFontSource.Load(data, _faceIndex);
            }
        }
    }

    /// <summary>The colour layers of this face (COLR version 0 with CPAL), or null when the font file has none. Read once.</summary>
    public ColorGlyphs? ColorGlyphs
    {
        get
        {
            if (StandardName is not null)
            {
                return null;
            }

            if (!Volatile.Read(ref _colorRead))
            {
                FontFace face = Face;
                byte[] data = Data;
                lock (_gate)
                {
                    if (!_colorRead)
                    {
                        _color = ColorGlyphs.Load(data, _faceIndex, face.GlyphCount);
                        Volatile.Write(ref _colorRead, true);
                    }
                }
            }

            return _color;
        }
    }

    private ColorGlyphs? _color;
    private bool _colorRead;

    public FontFace Face
    {
        get
        {
            if (MetricFace is not null)
            {
                return MetricFace.Face;
            }

            if (Volatile.Read(ref _face) is { } ready)
            {
                return ready;
            }

            byte[] data = Data;
            lock (_gate)
            {
                return _face ??= FontFace.Load(data, _faceIndex);
            }
        }
    }
}

/// <summary>The faces of one resolved style: the entries in preference order and, for shaped text, the OneFont chain over them.</summary>
internal sealed class ResolvedChain(FontEntry[] entries, FontFallbackChain? chain)
{
    public FontEntry[] Entries { get; } = entries;

    public FontFallbackChain? Chain { get; } = chain;

    public bool IsStandard => Chain is null;

    private ResolvedChain?[]? _led;

    /// <summary>
    /// The chain to shape <paramref name="run"/> with. The shaper picks a face for each character from the first face of the chain that has it, so with
    /// a Latin face ahead of an Urdu one the spaces, commas and digits of an Urdu sentence would come from the Latin face: the words would be cut apart
    /// and spaced with a space the Urdu font never tuned. A run whose letters and marks are not all in the first face is shaped with the face that has
    /// most of them put first, so its neutral characters follow the script around them. A run the first face covers keeps this chain.
    /// </summary>
    public ResolvedChain ForRun(ReadOnlySpan<char> run)
    {
        if (Chain is null || Entries.Length < 2 || Entries.Length > 16)
        {
            return this;
        }

        FontFace first = Entries[0].Face;
        Span<int> score = stackalloc int[Entries.Length];
        bool covered = true;
        for (int i = 0; i < run.Length;)
        {
            int cp = ShapedParagraph.CodePointAt(run, i, out int used);
            i += used;
            if (!IsLetterOrMark(cp))
            {
                continue;
            }

            if (covered && first.GetGlyphIndex(cp) != 0)
            {
                continue;
            }

            if (covered)
            {
                // The first face lacks a letter: count again from the start, for every face.
                covered = false;
                i = 0;
                continue;
            }

            for (int f = 0; f < score.Length; f++)
            {
                if (Entries[f].Face.GetGlyphIndex(cp) != 0)
                {
                    score[f]++;
                }
            }
        }

        if (covered)
        {
            return this;
        }

        int lead = 0;
        for (int f = 1; f < score.Length; f++)
        {
            if (score[f] > score[lead])
            {
                lead = f;
            }
        }

        if (lead == 0)
        {
            return this;
        }

        ResolvedChain?[]? led = Volatile.Read(ref _led);
        if (led is null)
        {
            Interlocked.CompareExchange(ref _led, new ResolvedChain?[Entries.Length], null);
            led = _led!;
        }

        if (Volatile.Read(ref led[lead]) is { } made)
        {
            return made;
        }

        var entries = new FontEntry[Entries.Length];
        var faces = new FontFace[Entries.Length];
        entries[0] = Entries[lead];
        int k = 1;
        for (int f = 0; f < Entries.Length; f++)
        {
            if (f != lead)
            {
                entries[k++] = Entries[f];
            }
        }

        for (int f = 0; f < entries.Length; f++)
        {
            faces[f] = entries[f].Face;
        }

        var reordered = new ResolvedChain(entries, new FontFallbackChain(faces));
        return Interlocked.CompareExchange(ref led[lead], reordered, null) ?? reordered;
    }

    private static bool IsLetterOrMark(int cp)
    {
        UnicodeCategory c = cp < 0x10000 ? CharUnicodeInfo.GetUnicodeCategory((char)cp) : CharUnicodeInfo.GetUnicodeCategory(cp);
        return c <= UnicodeCategory.OtherLetter || c is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
    }
}

/// <summary>
/// The fonts a paragraph can use: families built from font files, grouped by family, weight, width and style, plus the standard fonts by name.
/// </summary>
/// <remarks>
/// <para><see cref="CreateDefault"/> registers Liberation Sans, Serif and Mono (regular, bold, italic, bold italic) from the
/// <c>RecursiveAI.OnePdf.Fonts</c> package under their own names and the aliases <c>Sans</c>, <c>Serif</c>, <c>Mono</c> and <c>Monospace</c>.
/// Text set in them is shaped and embedded as a subset of the glyphs used.</para>
/// <para>A family name is looked up among the registered families, then the aliases, then the standard-14 names (<c>Helvetica</c>, <c>Arial</c>,
/// <c>Times-Roman</c>, <c>Courier-Bold</c>, ...), which are unshaped and not embedded. System fonts are never consulted unless
/// <see cref="UseSystemFonts"/> is called, so output does not depend on the machine.</para>
/// <para>Within a family the face with the right style is chosen first (italic or not), then the nearest width class, then the nearest weight;
/// for a requested weight of 500 or more, an equally near heavier face wins a tie. A registry may be shared by documents laid out one after
/// another or on several threads once its fonts are added; adding fonts while another thread lays out text is not supported.</para>
/// </remarks>
public sealed class TextFontRegistry
{
    private readonly object _gate = new();
    private readonly List<FontEntry> _entries = [];
    private readonly Dictionary<string, string> _aliases = new(StringComparer.OrdinalIgnoreCase);
    // Read on every paragraph from any thread without a lock; written (and cleared) under the gate.
    // An immutable snapshot: families -> the few chains resolved for it (by weight, italic, width). A miss publishes a new snapshot under the
    // gate. A reference-keyed dictionary is precompiled in the runtime; a struct-keyed concurrent one is compiled by the JIT on first use.
    private volatile Dictionary<string, ChainSlot[]> _chains = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FontEntry?> _systemCache = new(StringComparer.Ordinal);
#if !LAYOUT_CORE
    private readonly Dictionary<string, FontEntry> _standard = new(StringComparer.Ordinal);
#endif
    private IPdfFontProvider? _system;

    /// <summary>Creates an empty registry. The standard-14 fonts still resolve by name.</summary>
    public TextFontRegistry()
    {
    }

    /// <summary>The family used when a style names none. Default <c>Sans</c> (an alias of Liberation Sans in <see cref="CreateDefault"/>).</summary>
    public string DefaultFamily { get; set; } = "Sans";

    /// <summary>Families appended to every style's chain, for characters its own families lack. Add the families of the scripts the document needs.</summary>
    public IList<string> FallbackFamilies { get; } = [];

    /// <summary>A registry of the default faces shared by documents that set no registry of their own. Do not add fonts to it. In <c>RecursiveAI.OnePdf.Layout.Core</c> it is empty, so a document must set its own registry.</summary>
    public static TextFontRegistry Shared { get; } = CreateDefault();

#if LAYOUT_CORE
    /// <summary>Creates an empty registry: this package carries no fonts. Add the application's own with <see cref="Add"/>.</summary>
    public static TextFontRegistry CreateDefault() => new();
#else
    /// <summary>Creates a registry holding the Liberation faces of the fonts package.</summary>
    public static TextFontRegistry CreateDefault()
    {
        var r = new TextFontRegistry();
        foreach (SubstituteFace f in SubstituteFonts.AllFaces)
        {
            if (!f.Family.StartsWith("Liberation", StringComparison.Ordinal))
            {
                continue;
            }

            SubstituteFace face = f;
            r._entries.Add(new FontEntry(face.Family, face.IsBold ? 700 : 400, 5, face.IsItalic, () => face.GetData().ToArray(), 0));
        }

        r.AddAlias("Sans", "Liberation Sans");
        r.AddAlias("Sans-Serif", "Liberation Sans");
        r.AddAlias("Serif", "Liberation Serif");
        r.AddAlias("Mono", "Liberation Mono");
        r.AddAlias("Monospace", "Liberation Mono");
        return r;
    }
#endif

    /// <summary>Registers a face from the bytes of a TrueType, OpenType or TrueType Collection file.</summary>
    /// <param name="fontData">The file. It is kept, not copied; do not change it afterwards.</param>
    /// <param name="family">The family name to register it under; the font's own family name when null.</param>
    /// <param name="weight">The weight class; the font's own when null.</param>
    /// <param name="italic">Whether it is italic; the font's own when null.</param>
    /// <param name="width">The width class, 1 to 9. Default 5.</param>
    /// <param name="faceIndex">Which face of a collection. Default 0.</param>
    /// <exception cref="FontFormatException">The font cannot be read.</exception>
    public void Add(byte[] fontData, string? family = null, int? weight = null, bool? italic = null, int width = 5, int faceIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(fontData);
        FontFace face = FontFace.Load(fontData, faceIndex);
        var entry = new FontEntry(family ?? face.FamilyName, weight ?? face.Weight, Math.Clamp(width, 1, 9), italic ?? face.IsItalic, () => fontData, faceIndex);
        lock (_gate)
        {
            _entries.Add(entry);
            _chains = new(StringComparer.Ordinal);
        }
    }

    /// <summary>Whether a registered font file (not a standard or system font) has this family name, directly or through an alias.</summary>
    internal bool HasFamily(string name)
    {
        string family = name.Trim();
        lock (_gate)
        {
            if (_aliases.TryGetValue(family, out string? real))
            {
                family = real;
            }

            foreach (FontEntry e in _entries)
            {
                if (string.Equals(e.Family, family, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Makes <paramref name="alias"/> another name for a registered family.</summary>
    public void AddAlias(string alias, string family)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(alias);
        ArgumentException.ThrowIfNullOrWhiteSpace(family);
        lock (_gate)
        {
            _aliases[alias.Trim()] = family.Trim();
            _chains = new(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Lets family names that are not registered be looked up in <paramref name="provider"/> (for example a provider of installed fonts).
    /// Off by default; with it on, output can differ between machines.
    /// </summary>
    public void UseSystemFonts(IPdfFontProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        lock (_gate)
        {
            _system = provider;
            _chains = new(StringComparer.Ordinal);
        }
    }

    private sealed class ChainSlot(int weight, bool italic, int width, ResolvedChain chain)
    {
        public int Weight { get; } = weight;

        public bool Italic { get; } = italic;

        public int Width { get; } = width;

        public ResolvedChain Chain { get; } = chain;
    }

    private static ResolvedChain? Find(ChainSlot[] slots, int weight, bool italic, int width)
    {
        foreach (ChainSlot s in slots)
        {
            if (s.Weight == weight && s.Italic == italic && s.Width == width)
            {
                return s.Chain;
            }
        }

        return null;
    }

    internal ResolvedChain Resolve(TextStyle style)
    {
        // A single family name is its own key, so the usual paragraph resolves its fonts without building a string.
        IReadOnlyList<string> families = style.Families;
        string fam = families.Count == 0 ? string.Empty : families.Count == 1 ? families[0] : string.Join('|', families);
        int weight = style.Weight;
        bool italic = style.Italic;
        int width = style.Width;
        Dictionary<string, ChainSlot[]> snapshot = _chains;
        if (snapshot.TryGetValue(fam, out ChainSlot[]? slots) && Find(slots, weight, italic, width) is { } cached)
        {
            return cached;
        }

        lock (_gate)
        {
            snapshot = _chains;
            slots = snapshot.GetValueOrDefault(fam);
            if (slots is not null && Find(slots, weight, italic, width) is { } again)
            {
                return again;
            }

            ResolvedChain made = Build(style);
            var next = new Dictionary<string, ChainSlot[]>(snapshot, StringComparer.Ordinal);
            ChainSlot[] old = slots ?? [];
            var grown = new ChainSlot[old.Length + 1];
            old.CopyTo(grown, 0);
            grown[old.Length] = new ChainSlot(weight, italic, width, made);
            next[fam] = grown;
            _chains = next;
            return made;
        }
    }

    internal static string ChainKey(TextStyle style)
    {
        string fam = style.Families.Count == 0 ? string.Empty : string.Join('|', style.Families);
        return string.Create(CultureInfo.InvariantCulture, $"{fam}#{style.Weight}#{(style.Italic ? 1 : 0)}#{style.Width}");
    }

    private ResolvedChain Build(TextStyle style)
    {
        var entries = new List<FontEntry>();
        IReadOnlyList<string> names = style.Families.Count == 0 ? [DefaultFamily] : style.Families;
        for (int pass = 0; pass < 2 && entries.Count < FontFallbackChain.MaxFaces; pass++)
        {
            IEnumerable<string> list = pass == 0 ? names : FallbackFamilies;
            foreach (string name in list)
            {
                FontEntry? e = Find(name, style);
                if (e is null)
                {
                    continue;
                }

                if (e.StandardName is not null)
                {
                    if (entries.Count == 0 && pass == 0)
                    {
                        return new ResolvedChain([e], null);
                    }

                    continue;
                }

                if (!entries.Contains(e))
                {
                    entries.Add(e);
                }
            }
        }

        if (entries.Count == 0)
        {
#if LAYOUT_CORE
            FontEntry? def = Find(DefaultFamily, style) ?? throw new PdfFontNotRegisteredException(names, DefaultFamily);
#else
            FontEntry? def = Find(DefaultFamily, style) ?? throw new InvalidOperationException($"No font family could be found for '{string.Join(", ", names)}', and the default family '{DefaultFamily}' is not registered.");
#endif
            if (def.StandardName is not null)
            {
                return new ResolvedChain([def], null);
            }

            entries.Add(def);
        }

        var faces = new FontFace[entries.Count];
        for (int i = 0; i < faces.Length; i++)
        {
            faces[i] = entries[i].Face;
        }

        return new ResolvedChain([.. entries], new FontFallbackChain(faces));
    }

    private FontEntry? Find(string name, TextStyle style)
    {
        string family = name.Trim();
        if (_aliases.TryGetValue(family, out string? real))
        {
            family = real;
        }

        FontEntry? best = null;
        long bestCost = long.MaxValue;
        foreach (FontEntry e in _entries)
        {
            if (!string.Equals(e.Family, family, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            long cost = Cost(e, style);
            if (cost < bestCost)
            {
                bestCost = cost;
                best = e;
            }
        }

        if (best is not null)
        {
            return best;
        }

#if !LAYOUT_CORE
        // Standard fonts are measured with metric-compatible Liberation faces; the Core package has no such faces, so it skips this step.
        FontEntry? std = FindStandard(family, style);
        if (std is not null)
        {
            return std;
        }
#endif

        if (_system is not null)
        {
            string key = string.Create(CultureInfo.InvariantCulture, $"{family}#{style.Weight}#{(style.Italic ? 1 : 0)}");
            if (!_systemCache.TryGetValue(key, out FontEntry? sys))
            {
                sys = FromSystem(family, style);
                _systemCache[key] = sys;
            }

            return sys;
        }

        return null;
    }

    private static long Cost(FontEntry e, TextStyle style)
    {
        long cost = e.Italic != style.Italic ? 100_000_000L : 0;
        cost += Math.Abs(e.Width - style.Width) * 1_000_000L;
        int dw = e.Weight - style.Weight;
        cost += Math.Abs(dw) * 10L;
        if (dw < 0 && style.Weight >= 500)
        {
            cost += 1;
        }
        else if (dw > 0 && style.Weight < 500)
        {
            cost += 1;
        }

        return cost;
    }

    private FontEntry? FromSystem(string family, TextStyle style)
    {
        PdfSubstituteFont? found = _system!.FindFont(new PdfFontRequest
        {
            FontName = family,
            FamilyName = family,
            IsBold = style.Weight >= 600,
            IsItalic = style.Italic,
        });
        if (found is null)
        {
            return null;
        }

        byte[] bytes = found.Data.ToArray();
        FontFace face = FontFace.Load(bytes, found.FaceIndex);
        var entry = new FontEntry(family, face.Weight, 5, face.IsItalic, () => bytes, found.FaceIndex);
        _entries.Add(entry);
        return entry;
    }

#if !LAYOUT_CORE
    // Standard fonts: Helvetica/Arial, Times, Courier families, bold and italic from the name or the style. Measured with the
    // metric-compatible Liberation face, drawn with the PDF standard font.
    private FontEntry? FindStandard(string family, TextStyle style)
    {
        if (!SubstituteFonts.TryFind(family, out SubstituteFace face) || face.Family.StartsWith("Noto", StringComparison.Ordinal))
        {
            return null;
        }

        string lower = family.ToLowerInvariant();
        if (lower.Contains("symbol", StringComparison.Ordinal) || lower.Contains("dingbats", StringComparison.Ordinal))
        {
            return null;
        }

        bool bold = face.IsBold || style.Weight >= 600;
        bool italic = face.IsItalic || style.Italic;
        string[] names;
        switch (face.Family)
        {
            case "Liberation Serif":
                names = ["Times-Roman", "Times-Bold", "Times-Italic", "Times-BoldItalic"];
                break;
            case "Liberation Mono":
                names = ["Courier", "Courier-Bold", "Courier-Oblique", "Courier-BoldOblique"];
                break;
            default:
                names = ["Helvetica", "Helvetica-Bold", "Helvetica-Oblique", "Helvetica-BoldOblique"];
                break;
        }

        string std = names[(bold ? 1 : 0) + (italic ? 2 : 0)];
        if (_standard.TryGetValue(std, out FontEntry? known))
        {
            return known;
        }

        SubstituteFace metric = face;
        foreach (SubstituteFace f in SubstituteFonts.AllFaces)
        {
            if (f.Family == face.Family && f.IsBold == bold && f.IsItalic == italic)
            {
                metric = f;
                break;
            }
        }

        SubstituteFace metricFace = metric;
        var backing = new FontEntry(metric.Family, bold ? 700 : 400, 5, italic, () => metricFace.GetData().ToArray(), 0);
        var entry = new FontEntry(std, backing);
        _standard[std] = entry;
        return entry;
    }
#endif
}

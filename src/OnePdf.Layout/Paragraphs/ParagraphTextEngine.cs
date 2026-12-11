using OnePdf.Layout.Pagination;

namespace OnePdf.Layout;

/// <summary>The text engine of the layout: shapes each <see cref="Text"/> element with the paragraph engine, caches the shaping and the layout at the last width, and draws lines through a <see cref="TextRenderer"/>.</summary>
internal sealed class ParagraphTextEngine : ITextEngine
{
    private readonly TextFontRegistry _fonts;
    private readonly TextRenderer _renderer;
    // Weak, so text made on the fly (page numbers, list markers) does not stay for the whole document.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Text, Entry> _cache = [];

    public ParagraphTextEngine(ILayoutTarget target, TextFontRegistry fonts)
    {
        _fonts = fonts;
        _renderer = new TextRenderer(target.AddFont, target.AddStandardFont);
    }

    internal TextFontRegistry Fonts => _fonts;

    internal TextRenderer Renderer => _renderer;

    public ITextBlock Prepare(Text text, double width, LayoutContext ctx)
    {
        Entry e = Shaped(text, ctx);
        double w = Math.Max(width, 1);
        if (e.Block is null || e.Width != w)
        {
            e.Width = w;
            e.Block = new Block(e.Shared ? null : e, e.Shaped!.Layout(w), _renderer, e.Shaped.MaxContentWidth, e.Shaped.MinContentWidth);
            ctx.NoteText(e.Shaped.Warnings);
        }

        return e.Block;
    }

    public WidthRange Widths(Text text, LayoutContext ctx)
    {
        ShapedParagraph shaped = Shaped(text, ctx).Shaped!;
        return new WidthRange(shaped.MinContentWidth, shaped.MaxContentWidth);
    }

    // Short plain texts repeat a lot (the cells of a report column, the same label on every row), and shaping one costs far more than
    // finding it again. A shaped paragraph and its layout never change once made, so equal texts share them. The table is per document,
    // so nothing is shared between documents or threads, and it is small: it starts over when it holds MaxShared entries.
    // The first level is keyed by the text alone, a reference type, so the common case needs no generic instantiation over a struct key.
    private const int MaxShared = 2048;
    private const int MaxSharedLength = 128;
    private readonly Dictionary<string, Entry> _shared = new(StringComparer.Ordinal);
    private int _sharedCount;

    /// <summary>How many times a text found its shaping already made, and how many shareable texts had to be shaped; read by tests.</summary>
    internal int SharedHits { get; private set; }

    internal int SharedMisses { get; private set; }

    // A text qualifies when its whole content is one piece: plain, or a single unlinked span (what a feature, underline or letter spacing set
    // on the text turns into). The key then also carries everything that can change the shaping: the page default's extras and the span style.
    private static bool Shareable(Text t) => t.Hyphenator is null && SharedContent(t) is { Length: <= MaxSharedLength };

    private static string? SharedContent(Text t) => t.Spans.Count switch
    {
        0 => t.Content,
        1 when t.Spans[0] is { Inline: null, Style: null or { Link: null } } span => span.Text,
        _ => null,
    };

    private Entry? FindShared(Text t, LayoutDirection dir, LineBreakMode mode, KnuthPlassOptions? knuth)
    {
        if (!_shared.TryGetValue(SharedContent(t)!, out Entry? e))
        {
            return null;
        }

        for (; e is not null; e = e.Next)
        {
            if (e.Direction == dir && e.Matches(t, mode, knuth))
            {
                return e;
            }
        }

        return null;
    }

    private void AddShared(Entry e, string content)
    {
        if (_sharedCount >= MaxShared)
        {
            _shared.Clear();
            _sharedCount = 0;
        }

        _sharedCount++;
        if (_shared.TryGetValue(content, out Entry? head))
        {
            e.Next = head;
        }

        _shared[content] = e;
    }

    // The shaped paragraph of a text, made once and kept until the text has been drawn to its last line (see Block.Draw).
    private Entry Shaped(Text text, LayoutContext ctx)
    {
        LayoutDirection dir = ctx.Direction;
        LineBreakMode mode = text.LineBreakMode ?? ctx.Options.LineBreakMode;
        KnuthPlassOptions? knuth = text.KnuthPlass ?? ctx.Options.KnuthPlass;
        bool shareable = Shareable(text);
        if (shareable && FindShared(text, dir, mode, knuth) is { } found)
        {
            SharedHits++;
            return found;
        }

        Entry? e = null;
        if (!shareable && _cache.TryGetValue(text, out e) && e.Direction == dir && e.Shaped is not null)
        {
            return e;
        }

        var style = new TextStyle
        {
            Families = text.PageFamilies ?? (text.FontName is null ? [] : [text.FontName]),
            Size = text.Size,
            Color = text.Color,
            Palette = text.Palette,
            Weight = text.Weight,
            Italic = text.Italic,
            LineHeight = text.LineSpacing,
            AutoLineHeight = text.LineSpacingIsDefault,
            Language = text.Language,
            Underline = text.PageUnderline,
            Strike = text.PageStrike,
            LetterSpacing = text.PageLetterSpacing,
            Features = text.PageFeatures ?? [],
        };
        IEnumerable<TextSpan> spans = text.Spans.Count > 0 ? ResolveInlines(text.Spans, ctx) : [new TextSpan(text.Content ?? string.Empty)];
        var paragraph = new TextParagraph(spans)
        {
            DefaultStyle = style,
            Direction = dir == LayoutDirection.RightToLeft ? ParagraphDirection.RightToLeft : ParagraphDirection.LeftToRight,
            Alignment = text.Justify ? TextAlignment.Justify : text.Alignment switch
            {
                HorizontalAlignment.Center => TextAlignment.Center,
                HorizontalAlignment.End => TextAlignment.End,
                HorizontalAlignment.Left => TextAlignment.Left,
                HorizontalAlignment.Right => TextAlignment.Right,
                _ => TextAlignment.Start,
            },
            FirstLineIndent = text.FirstLineIndent,
            Hyphenator = text.Hyphenator,
            LineBreakMode = mode,
            KnuthPlass = knuth,
        };
        ShapedParagraph shaped = paragraph.Shape(_fonts);
        if (shareable)
        {
            SharedMisses++;
            e = new Entry(dir) { Shared = true, Mode = mode, Knuth = knuth, Shaped = shaped };
            e.SetKey(text);
            AddShared(e, SharedContent(text)!);
            return e;
        }

        if (e is null || e.Direction != dir)
        {
            e = new Entry(dir);
            _cache.AddOrUpdate(text, e);
        }
        else if (e.Drawn)
        {
            // Back after being drawn and let go: repeated content (a header on every page). Keep it from now on.
            e.Keep = true;
        }

        e.Shaped = shaped;
        e.Block = null;
        return e;
    }

    // Inline elements are laid out now, so the paragraph knows their sizes; the paragraph engine sees them as sized objects.
    private static IEnumerable<TextSpan> ResolveInlines(IList<TextSpan> spans, LayoutContext ctx)
    {
        List<TextSpan>? resolved = null;
        for (int i = 0; i < spans.Count; i++)
        {
            if (spans[i].Inline is InlineElement element)
            {
                resolved ??= [.. spans];
                resolved[i] = spans[i] with { Inline = Resolve(element, ctx) };
            }
        }

        return resolved ?? (IEnumerable<TextSpan>)spans;
    }

    private static ResolvedInline Resolve(InlineElement ie, LayoutContext ctx)
    {
        ie.Validate();
        Element child = ie.Child;
        ctx.Push("Inline");
        if (ie.Artifact)
        {
            ctx.LayoutArtifactDepth++;
        }

        try
        {
            double width;
            double offered;
            if (ie.Width is { } fixedWidth)
            {
                width = fixedWidth;
                offered = fixedWidth;
            }
            else
            {
                width = child.MeasureWidths(ctx).Max;
                if (ie.MaxWidth is { } cap && cap < width)
                {
                    width = cap;
                    offered = cap;
                }
                else
                {
                    // Text is laid out at exactly its natural width; a little room keeps rounding from wrapping its last word.
                    offered = width + 0.01;
                }
            }

            FlowFit fit = child.Layout(ctx, new Constraint(offered, double.PositiveInfinity, true), null);
            if (fit.Kind == FlowKind.Partial)
            {
                throw new PdfLayoutException(ctx.PathText, offered, double.PositiveInfinity, double.NaN, double.NaN, "An inline element cannot contain a page break");
            }

            if (fit.Placed is not Placed placed)
            {
                throw new PdfLayoutException(ctx.PathText, offered, double.PositiveInfinity, offered, double.NaN, "An inline element could not be laid out");
            }

            double height = ie.Height ?? placed.Height;
            double inner = ie.InnerBaseline ?? (FirstBaseline(placed) is { } fb ? Math.Max(0, height - fb) : 0);
            return new ResolvedInline(placed, width, height, inner, ie.AltText, ie.Link, ie.Alignment, ie.BaselineOffset, ie.GrowsLine, ie.KeepWithNeighbours, ie.Artifact);
        }
        finally
        {
            if (ie.Artifact)
            {
                ctx.LayoutArtifactDepth--;
            }

            ctx.Pop();
        }
    }

    // Distance from the top of the placed element to the baseline of its first line of text, or null when it has none.
    private static double? FirstBaseline(Placed root)
    {
        var stack = new Stack<(Placed Node, double Y)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            (Placed node, double y) = stack.Pop();
            if (node.Data is Text.Fragment { Count: > 0 } fragment)
            {
                return y + node.Y + fragment.Block.FirstBaseline;
            }

            for (int i = node.Children.Count - 1; i >= 0; i--)
            {
                stack.Push((node.Children[i], y + node.Y));
            }
        }

        return null;
    }

    private sealed class Entry(LayoutDirection direction)
    {
        public LayoutDirection Direction { get; } = direction;

        // For a shared entry: the next one with the same text, and the settings it was shaped with (a copy, since the element may change).
        public bool Shared { get; init; }

        public Entry? Next { get; set; }

        public LineBreakMode Mode { get; init; }

        public KnuthPlassOptions? Knuth { get; init; }

        public bool Matches(Text t, LineBreakMode mode, KnuthPlassOptions? knuth) =>
            Shared && Mode == mode && Equals(Knuth, knuth) && _key.Equals(new TextKey(t));

        private TextKey _key;

        public void SetKey(Text t) => _key = new TextKey(t);

        // Null once the text was drawn to its last line and nothing asks for it again.
        public ShapedParagraph? Shaped { get; set; }

        public double Width { get; set; }

        public Block? Block { get; set; }

        public bool Drawn { get; set; }

        public bool Keep { get; set; }

        // Shaped paragraphs are the biggest thing a long document holds, and a text is normally drawn once; letting go of the shaping after
        // its last line keeps memory to the pages in flight instead of the whole document.
        public void Release()
        {
            Drawn = true;
            if (!Keep)
            {
                Shaped = null;
                Block = null;
            }
        }
    }

    private sealed class Block(Entry? entry, ParagraphLayout layout, TextRenderer renderer, double natural, double minContent) : ITextBlock
    {
        public int LineCount => layout.Lines.Count;

        public double NaturalWidth => natural;

        public double MinContentWidth => minContent;

        public double FirstBaseline => layout.Lines.Count > 0 ? layout.Lines[0].Baseline : 0;

        public double LineHeight(int line) => layout.Lines[line].Height;

        public double LineWidth(int line) => layout.Lines[line].Width;

        public double LineX(int line) => layout.Lines[line].X;

        // Inline objects and linked text are both drawn through the host: each opens structure of its own between stretches of text.
        public bool HasInline => layout.Paragraph.HasInline || layout.Paragraph.HasLinks;

        public void Draw(in DrawContext d, Placed p, int first, int count)
        {
            renderer.Context = d.Ctx;
            renderer.DefaultPalette = d.Ctx.Options.ColorPalette;
            renderer.Draw(d.B, layout, d.X, d.PdfY(0), first, count, HasInline ? new Host(d) : null);
            if (first + count >= layout.Lines.Count)
            {
                entry?.Release();
            }
        }
    }
}


/// <summary>Carries out what the text renderer asks for inline objects: structure, links and the drawing of element subtrees, at positions in the paragraph's frame.</summary>
internal sealed class Host(DrawContext frame) : IInlineHost
{
    private sealed class Token
    {
        public TagScope Link;
        public TagScope Figure;
        public bool Artifact;
    }

    private Tagger Tag => frame.Ctx.Tag;

    public bool BeginContent() => Tag.BeginContent();

    public void EndContent(bool began) => Tag.EndContent(began);

    public object? Begin(InlineObject item, PdfContentBuilder b, double x, double y)
    {
        Tagger tag = Tag;
        var token = new Token();
        if (item.Link is { Length: > 0 } && !item.IsDecoration)
        {
            token.Link = tag.Open(item, false, false, "Link");
        }

        if (!tag.Enabled)
        {
            return token;
        }

        if (item.IsDecoration)
        {
            token.Artifact = tag.BeginArtifact(b);
        }
        else if (item.AltText is not null)
        {
            token.Figure = tag.Open(item, false, false, "Figure", item.AltText);
        }
        else if (item is InlineBox { Image: not null })
        {
            frame.Ctx.NoteOnce(item, "An inline image has no alternate text (AltText); assistive technology cannot describe it. Set AltText, or Artifact for a decorative image.");
            token.Figure = tag.Open(item, false, false, "Figure");
        }

        return token;
    }

    public void DrawElement(ResolvedInline item, double x, double y)
    {
        DrawContext at = At(x, y + item.ResolvedHeight);
        item.Placed.Element.Draw(at, item.Placed);
    }

    public void End(object? token, InlineObject item, PdfContentBuilder b, double x, double y)
    {
        var t = (Token)token!;
        Tagger tag = Tag;
        tag.Close(t.Figure);
        if (t.Artifact)
        {
            tag.EndArtifact(b, true);
        }

        if (item.Link is { Length: > 0 } link && !item.IsDecoration)
        {
            DrawContext at = At(x, y + item.ResolvedHeight);
            if (link[0] == '#')
            {
                frame.Ctx.AddLink(at, item.ResolvedWidth, item.ResolvedHeight, null, link[1..], t.Link.Node?.Element, item.AltText);
            }
            else
            {
                frame.Ctx.AddLink(at, item.ResolvedWidth, item.ResolvedHeight, link, null, t.Link.Node?.Element, item.AltText);
            }
        }

        tag.Close(t.Link);
    }

    private sealed class LinkToken
    {
        public TagScope Scope;
        public PdfStructureElement? Element;
    }

    // A stretch of linked text is a Link structure element holding its glyphs, with the annotation tied to it (ISO 32000-2 14.8.4.4.2). Inside an
    // element that is a link already, the text only adds its own annotation to that element.
    public object? BeginLink(string target)
    {
        Tagger tag = Tag;
        if (tag.Current is { Type: "Link" } outer)
        {
            return new LinkToken { Element = outer.Element };
        }

        TagScope scope = tag.Open(this, false, false, "Link");
        return new LinkToken { Scope = scope, Element = scope.Node?.Element };
    }

    public void EndLink(object? token, string target, string text, double x, double bottom, double width, double height)
    {
        var t = (LinkToken)token!;
        DrawContext at = At(x, bottom + height);
        string description = text.Length > 0 ? text : target;
        if (target[0] == '#')
        {
            frame.Ctx.AddLink(at, width, height, null, target[1..], t.Element, description);
        }
        else
        {
            frame.Ctx.AddLink(at, width, height, target, null, t.Element, description);
        }

        Tag.Close(t.Scope);
    }

    // A frame whose origin is the top-left corner of a box at (x, top) in the builder's coordinates.
    private DrawContext At(double x, double top) => frame.At(x - frame.X, frame.PdfY(0) - top);
}

/// <summary>The settings of a <see cref="Text"/> that decide how its content shapes and lays out, copied so a shared shaping can be matched later.</summary>
internal readonly struct TextKey(Text t) : IEquatable<TextKey>
{
    private readonly string? _font = t.FontName;
    private readonly string[]? _pageFamilies = t.PageFamilies;
    private readonly double _size = t.Size;
    private readonly LayoutColor _color = t.Color;
    private readonly ColorPalette? _palette = t.Palette;
    private readonly int _weight = t.Weight;
    private readonly bool _italic = t.Italic;
    private readonly double _lineSpacing = t.LineSpacing;
    private readonly bool _lineSpacingAuto = t.LineSpacingIsDefault;
    private readonly string? _language = t.Language;
    private readonly HorizontalAlignment _alignment = t.Alignment;
    private readonly bool _justify = t.Justify;
    private readonly double _indent = t.FirstLineIndent;
    private readonly bool _underline = t.PageUnderline;
    private readonly bool _strike = t.PageStrike;
    private readonly double _letterSpacing = t.PageLetterSpacing;
    private readonly IReadOnlyList<TextFeature>? _features = t.PageFeatures;
    private readonly bool _hasSpan = t.Spans.Count == 1 && !SpanIsTheTextsOwnStyle(t);
    private readonly TextStyle? _spanStyle = t.Spans.Count == 1 && !SpanIsTheTextsOwnStyle(t) ? t.Spans[0].Style : null;

    // A single span whose style is what the text's own settings would give (a feature spelled out at its default value, say) shapes exactly like
    // the same text without the span, so the two share. Compared field by field: building the style would allocate for every lookup.
    private static bool SpanIsTheTextsOwnStyle(Text t)
    {
        if (t.Spans[0].Style is not { } s)
        {
            return false;
        }

        bool family = t.PageFamilies is null && (t.FontName is null ? s.Families.Count == 0 : s.Families.Count == 1 && string.Equals(s.Families[0], t.FontName, StringComparison.Ordinal));
        return family && s.Link is null && s.Position == ScriptPosition.Normal && s.Width == 5
            && s.Size.Equals(t.Size) && s.Color.Equals(t.Color) && s.Palette == t.Palette && s.Weight == t.Weight && s.Italic == t.Italic
            && s.LineHeight == t.LineSpacing && s.AutoLineHeight == t.LineSpacingIsDefault && !s.SyntheticBold && string.Equals(s.Language, t.Language, StringComparison.Ordinal)
            && s.Underline == t.PageUnderline && s.Strike == t.PageStrike && s.LetterSpacing.Equals(t.PageLetterSpacing)
            && FeaturesEqual(s.Features, t.PageFeatures);
    }

    public bool Equals(TextKey o) =>
        string.Equals(_font, o._font, StringComparison.Ordinal) && SameFamilies(_pageFamilies, o._pageFamilies) && _size.Equals(o._size) && _color.Equals(o._color) && _palette.Equals(o._palette)
        && _weight == o._weight && _italic == o._italic && _lineSpacing.Equals(o._lineSpacing) && _lineSpacingAuto == o._lineSpacingAuto && string.Equals(_language, o._language, StringComparison.Ordinal)
        && _alignment == o._alignment && _justify == o._justify && _indent.Equals(o._indent)
        && _underline == o._underline && _strike == o._strike && _letterSpacing.Equals(o._letterSpacing) && FeaturesEqual(_features, o._features)
        && _hasSpan == o._hasSpan && StyleEquals(_spanStyle, o._spanStyle);

    private static bool SameFamilies(string[]? a, string[]? b) =>
        a is null || b is null ? a is null && b is null : a.AsSpan().SequenceEqual(b);

    // Two feature lists shape alike when each tag ends up with the same value (a later entry replaces an earlier one) and a feature set to what
    // the shaper does anyway is the same as none. Compared in place: this runs for every text that repeats.
    private static bool FeaturesEqual(IReadOnlyList<TextFeature>? a, IReadOnlyList<TextFeature>? b) =>
        (a is not { Count: > 0 } && b is not { Count: > 0 }) || (Covers(a, b) && Covers(b, a));

    private static bool Covers(IReadOnlyList<TextFeature>? a, IReadOnlyList<TextFeature>? b)
    {
        for (int i = 0; a is not null && i < a.Count; i++)
        {
            if (Effective(a, a[i].Tag) != Effective(b, a[i].Tag))
            {
                return false;
            }
        }

        return true;
    }

    // The value a tag ends up with, or -1 when it is not set or is set to its default (these three are on unless a text turns them off).
    private static int Effective(IReadOnlyList<TextFeature>? list, string tag)
    {
        for (int i = (list?.Count ?? 0) - 1; i >= 0; i--)
        {
            if (list![i].Tag == tag)
            {
                int v = list[i].Value;
                return v == 1 && tag is "kern" or "liga" or "clig" ? -1 : v;
            }
        }

        return -1;
    }

    private static bool StyleEquals(TextStyle? a, TextStyle? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a.Families.Count != b.Families.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Families.Count; i++)
        {
            if (!string.Equals(a.Families[i], b.Families[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return a.Size.Equals(b.Size) && a.Color.Equals(b.Color) && a.Weight == b.Weight && a.Italic == b.Italic && a.Width == b.Width
            && a.LetterSpacing.Equals(b.LetterSpacing) && a.Underline == b.Underline && a.Strike == b.Strike && a.Position == b.Position
            && a.LineHeight.Equals(b.LineHeight) && a.AutoLineHeight == b.AutoLineHeight && a.SyntheticBold == b.SyntheticBold && string.Equals(a.Language, b.Language, StringComparison.Ordinal) && a.Palette == b.Palette
            && FeaturesEqual(a.Features, b.Features);
    }

    public override bool Equals(object? obj) => obj is TextKey k && Equals(k);

    public override int GetHashCode() => HashCode.Combine(_font, _size, _color, _weight, _italic, _lineSpacing, _language);
}

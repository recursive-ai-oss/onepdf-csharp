using System.Buffers;
using System.Text;

namespace OnePdf.Text;

/// <summary>A glyph in the frame of its reading direction: x runs along the text, y towards the next line.</summary>
internal struct Item
{
    internal int G;
    internal int K;
    internal double X0, X1, Top, Bot, Base, Size;

    /// <summary>
    /// The baseline offset used to group glyphs into lines: <see cref="Base"/> measured across the glyph's own direction. It equals <see cref="Base"/>
    /// unless the page is skewed (see <see cref="TextLayout.EstimateSkew"/>), where it lets each line follow its own slope.
    /// </summary>
    internal double LineKey;
    internal bool Space;
    internal bool Cjk;
    internal int Line;
    internal int FirstCp;

    /// <summary>The last code point of the glyph's text (0 when it has none).</summary>
    internal int LastCp;

    /// <summary>A combination of <see cref="TextLayout.JoinControl"/>, <see cref="TextLayout.HasTatweel"/> and <see cref="TextLayout.JoinerOnly"/>.</summary>
    internal byte Flags;
}

/// <summary>A run of items on one line with no wide gap inside; its items are <c>ids[Start .. Start + Count)</c> of the class's item-id array.</summary>
internal struct Frag
{
    internal int Line;
    internal int Start;
    internal int Count;
    internal double X0, X1, Top, Bot, Base, Size;
    internal int NonSpace;

    /// <summary>True when the fragment's producer writes its word spaces as glyphs (see <see cref="TextLayout.WritesSpaceGlyphs"/>).</summary>
    internal bool SpaceGlyphs;
}

/// <summary>A sort key with the index it belongs to.</summary>
internal struct KeyIdx
{
    internal double Key;
    internal int Idx;
}

/// <summary>A sort key of two values (compared in order) with its index.</summary>
internal struct Key2Idx
{
    internal double A, B;
    internal int Idx;
}

/// <summary>A word as a run of the item-id array.</summary>
internal struct WordRec
{
    internal int Start;
    internal int Len;
    internal bool Cell;
}

/// <summary>Arrays rented from the shared pool for the duration of one analysis, all returned together.</summary>
internal struct Rental<T>
{
    private List<T[]>? _rented;

    internal T[] Rent(int length)
    {
        T[] a = ArrayPool<T>.Shared.Rent(Math.Max(length, 1));
        (_rented ??= []).Add(a);
        return a;
    }

    internal void ReturnAll()
    {
        if (_rented is null)
        {
            return;
        }

        foreach (T[] a in _rented)
        {
            ArrayPool<T>.Shared.Return(a);
        }

        _rented.Clear();
    }
}

/// <summary>Working storage of the layout of one reading-direction class. Rented arrays hold stale data; every user writes before it reads.</summary>
internal sealed class LayoutWork : IDisposable
{
    internal Rental<int> Ints;
    internal Rental<double> Doubles;
    internal Rental<KeyIdx> Keys;
    internal Rental<Key2Idx> Keys2;
    internal Rental<Item> Items;
    internal Rental<Frag> Frags;
    internal Rental<WordRec> Words;

    /// <summary>Per-line stamps: an entry is valid only when it equals the current generation.</summary>
    internal int[] Stamp = [];

    internal int Generation;

    /// <summary>False when the words of the result will not keep their glyph indices, so they need not be collected.</summary>
    internal bool KeepWordGlyphs = true;

    /// <summary>Leave the explicit directional formatting characters out of the texts built from the glyphs (<see cref="PdfTextOptions.RemoveBidiControls"/>).</summary>
    internal bool StripBidiControls;

    internal int[] Aux1 = [];
    internal int[] Aux2 = [];
    internal int[] Aux3 = [];
    internal double[] DAux = [];

    internal void InitLines(int lineCount)
    {
        Stamp = Ints.Rent(lineCount);
        Array.Clear(Stamp, 0, lineCount);
        Aux1 = Ints.Rent(lineCount);
        Aux2 = Ints.Rent(lineCount);
        Aux3 = Ints.Rent(lineCount);
        DAux = Doubles.Rent(lineCount);
        Generation = 0;
    }

    public void Dispose()
    {
        Ints.ReturnAll();
        Doubles.ReturnAll();
        Keys.ReturnAll();
        Keys2.ReturnAll();
        Items.ReturnAll();
        Frags.ReturnAll();
        Words.ReturnAll();
        Stamp = Aux1 = Aux2 = Aux3 = [];
        DAux = [];
    }
}

/// <summary>Builds items from glyphs and turns them into blocks of lines and words. See <c>docs/text-layout.md</c>.</summary>
internal static class TextLayout
{
    // Unit vectors of the four quantized reading directions in page space (y up): right, up, left, down.
    private static readonly double[] Dx = [1, 0, -1, 0];
    private static readonly double[] Dy = [0, 1, 0, -1];

    internal static int Quantize(in PdfTextGlyph g)
    {
        double dx, dy;
        if (g.IsVertical)
        {
            dx = -g.Matrix.C;
            dy = -g.Matrix.D;
        }
        else
        {
            dx = g.Matrix.A;
            dy = g.Matrix.B;
        }

        if (dx == 0 && dy == 0)
        {
            return 0;
        }

        double a = Math.Atan2(dy, dx);
        int k = (int)Math.Round(a / (Math.PI / 2));
        return ((k % 4) + 4) % 4;
    }

    // Text rotated by more than 12 degrees from its quantized direction is measured along its own baseline, so the glyphs of a diagonal line
    // share one baseline and run in order along it. Within 12 degrees the axis frame is kept: the baseline tolerance absorbs the slant of a skewed
    // scan, and on the real-world set a smaller threshold made multi-column reading order worse (7.6 to 8.0 % at 5 degrees, 8.3 % at 2).
    private const double TiltThreshold = 12.0 * Math.PI / 180;

    private static void TiltedFrame(in PdfTextGlyph g, ref double ux, ref double uy)
    {
        double dx, dy;
        if (g.IsVertical)
        {
            dx = -g.Matrix.C;
            dy = -g.Matrix.D;
        }
        else
        {
            dx = g.Matrix.A;
            dy = g.Matrix.B;
        }

        double len = Math.Sqrt((dx * dx) + (dy * dy));
        if (!(len > 0) || double.IsInfinity(len))
        {
            return;
        }

        double cross = ((ux * dy) - (uy * dx)) / len;
        if (Math.Abs(cross) > Math.Sin(TiltThreshold))
        {
            ux = dx / len;
            uy = dy / len;
        }
    }

    // A page is skewed when most of its upright-ish glyphs run at least this far from the axis (and within TiltThreshold of it). Below a quarter of a
    // degree a 500 pt line drifts 2 pt, which the baseline tolerance already absorbs, so such pages are left exactly as they were.
    private static readonly double SkewMinSin = Math.Sin(LayoutParameters.SkewMinDegrees * Math.PI / 180);
    private static readonly double SkewMinSin2 = SkewMinSin * SkewMinSin;
    private static readonly double TiltSin2 = Math.Sin(TiltThreshold) * Math.Sin(TiltThreshold);

    /// <summary>The reading direction of the glyph as a unit vector; false for a glyph without one.</summary>
    private static bool OwnDirection(in PdfTextGlyph g, out double ux, out double uy)
    {
        double dx, dy;
        if (g.IsVertical)
        {
            dx = -g.Matrix.C;
            dy = -g.Matrix.D;
        }
        else
        {
            dx = g.Matrix.A;
            dy = g.Matrix.B;
        }

        double len = Math.Sqrt((dx * dx) + (dy * dy));
        if (!(len > 0) || double.IsInfinity(len))
        {
            ux = uy = 0;
            return false;
        }

        ux = dx / len;
        uy = dy / len;
        return true;
    }

    /// <summary>
    /// The signed angle in radians from the axis of direction class <paramref name="k"/> to the glyph's direction, counter-clockwise, when the glyph is
    /// inside the class and turned by at least <see cref="LayoutParameters.SkewMinDegrees"/> but no more than the tilt window (12 degrees); 0 otherwise.
    /// </summary>
    private static double SkewOf(in PdfTextGlyph g, int k)
    {
        if (!OwnDirection(g, out double ux, out double uy))
        {
            return 0;
        }

        double along = (ux * Dx[k]) + (uy * Dy[k]);
        double cross = (Dx[k] * uy) - (Dy[k] * ux);
        double c2 = cross * cross;
        if (along <= 0 || c2 < SkewMinSin2 || c2 > TiltSin2)
        {
            return 0;
        }

        return Math.Atan2(cross, along);
    }

    internal static double OwnSkew(in PdfTextGlyph g, int k) => SkewOf(g, k);

    /// <summary>
    /// The skew of a direction class: the median angle of its glyphs from the axis, when at least three quarters of the glyphs that run within 12 degrees of
    /// the axis are turned by 0.25 degree or more and lie within 1.5 degrees of that median (an OCR text layer over a slightly rotated scan, a rotated
    /// page placed on a sheet). Otherwise 0, so text on an arc, a stamp or a few turned lines leave the page in its plain axis frame, and the
    /// class is laid out in its plain axis frame. One angle for the class keeps columns and blocks in one frame; each glyph still groups into its line
    /// by its own slope (<see cref="Item.LineKey"/>).
    /// </summary>
    internal static double EstimateSkew(LayoutWork w, PdfTextGlyph[] g, int[] idx, int offset, int count, int k)
    {
        int inWindow = 0, skewed = 0;
        for (int i = 0; i < count; i++)
        {
            ref readonly PdfTextGlyph gl = ref g[idx[offset + i]];
            if (!OwnDirection(gl, out double ux, out double uy))
            {
                continue;
            }

            double cross = (Dx[k] * uy) - (Dy[k] * ux);
            if ((ux * Dx[k]) + (uy * Dy[k]) <= 0 || cross * cross > TiltSin2 || Quantize(gl) != k)
            {
                continue;
            }

            inWindow++;
            if (cross * cross >= SkewMinSin2)
            {
                skewed++;
            }
        }

        if (skewed == 0 || skewed * 4 < inWindow * LayoutParameters.SkewShareQuarters)
        {
            return 0;
        }

        double[] angles = w.Doubles.Rent(skewed);
        int n = 0;
        for (int i = 0; i < count && n < skewed; i++)
        {
            ref readonly PdfTextGlyph gl = ref g[idx[offset + i]];
            if (Quantize(gl) != k)
            {
                continue;
            }

            double a = SkewOf(gl, k);
            if (a != 0)
            {
                angles[n++] = a;
            }
        }

        if (n == 0)
        {
            return 0;
        }

        double median = Median(angles.AsSpan(0, n));

        // The turn must be the page's, not a fan of glyphs each at its own angle (text set along a curve): the same share of the glyphs must lie
        // within a degree and a half of the median.
        double spread = LayoutParameters.SkewSpreadDegrees * Math.PI / 180;
        int close = 0;
        for (int i = 0; i < n; i++)
        {
            if (Math.Abs(angles[i] - median) <= spread)
            {
                close++;
            }
        }

        return close * 4 >= inWindow * LayoutParameters.SkewShareQuarters ? median : 0;
    }

    /// <summary>An item in the glyph's own frame: its quantized direction, turned by its own skew when that is small (used where there is no page to judge by).</summary>
    internal static Item MakeItem(in PdfTextGlyph g, int index)
    {
        int k = Quantize(g);
        return MakeItem(g, index, k, OwnSkew(g, k));
    }

    internal static Item MakeItem(in PdfTextGlyph g, int index, int k) => MakeItem(g, index, k, 0);

    /// <summary>
    /// <paramref name="skew"/> is the angle in radians by which the class's frame is turned from its axis (0 for an upright page), counter-clockwise in page space;
    /// see <see cref="EstimateSkew"/>.
    /// </summary>
    internal static Item MakeItem(in PdfTextGlyph g, int index, int k, double skew)
    {
        double ux = Dx[k], uy = Dy[k];
        if (skew != 0)
        {
            double cs = Math.Cos(skew), sn = Math.Sin(skew);
            (ux, uy) = ((ux * cs) - (uy * sn), (ux * sn) + (uy * cs));
        }

        bool own = Quantize(g) == k;
        bool tilted = false;
        if (own)
        {
            // Only text read in the direction it is set in; stacked ideographs set upright in a vertical column keep the axis frame.
            double bx0 = ux, by0 = uy;
            TiltedFrame(g, ref ux, ref uy);
            tilted = ux != bx0 || uy != by0;
        }

        // On a skewed page each line is grouped along its own baseline: the offset is measured across the glyph's own direction, so lines whose
        // slopes differ a little from the page's still sit at one offset along their length.
        double kx = uy, ky = -ux;
        if (skew != 0 && own && !tilted && OwnDirection(g, out double ox, out double oy))
        {
            kx = oy;
            ky = -ox;
        }

        double nx = uy, ny = -ux;
        g.Corners(out double ax, out double ay, out double bx, out double by, out double cx, out double cy, out double dx, out double dy);
        double f0 = ux * ax + uy * ay, g0 = nx * ax + ny * ay;
        double f1 = ux * bx + uy * by, g1 = nx * bx + ny * by;
        double f2 = ux * cx + uy * cy, g2 = nx * cx + ny * cy;
        double f3 = ux * dx + uy * dy, g3 = nx * dx + ny * dy;
        double x0 = Math.Min(Math.Min(f0, f1), Math.Min(f2, f3));
        double x1 = Math.Max(Math.Max(f0, f1), Math.Max(f2, f3));
        double y0 = Math.Min(Math.Min(g0, g1), Math.Min(g2, g3));
        double y1 = Math.Max(Math.Max(g0, g1), Math.Max(g2, g3));

        string t = g.Text ?? "";
        bool space;
        int first, last;
        byte flags = 0;
        if (t.Length == 1 && !char.IsSurrogate(t[0]))
        {
            // The common case: one BMP character.
            first = last = t[0];
            space = char.IsWhiteSpace(t[0]);
            if (first is 0x200C or 0x200D)
            {
                flags = JoinControl | JoinerOnly;
            }
            else if (first == 0x0640)
            {
                flags = HasTatweel;
            }
        }
        else
        {
            space = t.Length > 0;
            bool allJoin = t.Length > 0;
            for (int i = 0; i < t.Length; i++)
            {
                char c = t[i];
                if (!char.IsWhiteSpace(c))
                {
                    space = false;
                }

                if (c is '‌' or '‍')
                {
                    flags |= JoinControl;
                }
                else
                {
                    allJoin = false;
                    if (c == 'ـ')
                    {
                        flags |= HasTatweel;
                    }
                }
            }

            if (allJoin)
            {
                flags |= JoinerOnly;
            }

            first = t.Length > 0 ? char.ConvertToUtf32(t, 0) : 0;
            last = t.Length == 0 ? 0 : char.IsLowSurrogate(t[^1]) && t.Length > 1 && char.IsHighSurrogate(t[^2]) ? char.ConvertToUtf32(t, t.Length - 2) : t[^1];
        }

        if ((flags & JoinerOnly) != 0)
        {
            // A zero-width joiner has no extent of its own: layout engines put it at the junction of its neighbours, and a font's nominal advance
            // for it would make its box overlap the next glyph. It is a point, sorted just before a glyph that starts at the same place
            // (the junction is where the next glyph's pen position is, in either writing direction).
            x0 -= 1e-7 * Math.Max(g.Size, 1e-6);
            x1 = x0;
        }
        else if (t.Length == 0 && g.ActualTextSpan != 0)
        {
            // A glyph whose text was replaced by an enclosing /ActualText span has no text and no extent. It is a point at the start of the
            // span's box, sorted just before the glyph that carries the text, so it never opens a gap between the letters around it.
            x0 -= 1e-7 * Math.Max(g.Size, 1e-6);
            x1 = x0;
        }

        return new Item
        {
            G = index,
            K = k,
            X0 = x0,
            X1 = x1,
            Top = y0,
            Bot = y1,
            Base = nx * g.Matrix.E + ny * g.Matrix.F,
            // Grouped by the baseline the run was set on: a rise (Ts) that steps letters up and down a word must not cut the word out of its line.
            LineKey = (kx * g.Matrix.E) + (ky * g.Matrix.F) - (g.RiseEm * ((kx * g.Matrix.C) + (ky * g.Matrix.D))),
            Size = Math.Max(g.Size, 1e-6),
            Space = space,
            Cjk = IsCjk(first),
            FirstCp = first,
            LastCp = last,
            Flags = flags,
            Line = -1,
        };
    }

    /// <summary>The glyph's text holds U+200C or U+200D.</summary>
    internal const byte JoinControl = 1;

    /// <summary>The glyph's text holds U+0640 ARABIC TATWEEL (kashida).</summary>
    internal const byte HasTatweel = 2;

    /// <summary>The glyph's text is only joining controls.</summary>
    internal const byte JoinerOnly = 4;

    /// <summary>Arabic-script letters (Unicode block Arabic, Arabic Supplement, Arabic Extended-A and -B letters).</summary>
    private static bool IsArabicLetter(int cp) =>
        (cp >= 0x0620 && cp <= 0x064A) || (cp >= 0x066E && cp <= 0x066F) || (cp >= 0x0671 && cp <= 0x06D3) || cp == 0x06D5 || (cp >= 0x06EE && cp <= 0x06EF) ||
        (cp >= 0x06FA && cp <= 0x06FF) || (cp >= 0x0750 && cp <= 0x077F) || (cp >= 0x08A0 && cp <= 0x08C9);

    /// <summary>
    /// Letters that join only to the letter before them (Joining_Type R in ArabicShaping.txt, listed by block ranges) or to none (hamza):
    /// they never connect forward to the next letter, so no kashida can follow them.
    /// </summary>
    private static bool NoForwardJoin(int cp) =>
        cp is 0x0621 or 0x0622 or 0x0623 or 0x0624 or 0x0625 or 0x0627 or 0x0629 or 0x062F or 0x0630 or 0x0631 or 0x0632 or 0x0648 or 0x0674 or 0x06C0 or 0x06D5 or 0x06EE or 0x06EF
        || (cp >= 0x0671 && cp <= 0x0673) || (cp >= 0x0675 && cp <= 0x0677) || (cp >= 0x0688 && cp <= 0x0699) || (cp >= 0x06C3 && cp <= 0x06CB) || cp == 0x06CD || cp == 0x06CF
        || cp == 0x06D2 || cp == 0x06D3 || (cp >= 0x0759 && cp <= 0x075B) || (cp >= 0x076B && cp <= 0x076C) || cp == 0x0771 || (cp >= 0x0773 && cp <= 0x0774) || cp == 0x0778 || cp == 0x0779;

    /// <summary>
    /// True when two neighbouring glyphs on a line, with a gap too wide for one word, are still one word because of what they are: a tatweel or a
    /// joining control on either side (the gap is a kashida or the room a non-joining form leaves), or, on a line whose producer writes every word space
    /// as a glyph (<see cref="WritesSpaceGlyphs"/>), two Arabic letters that connect (a kashida drawn as a stretch of the positions only).
    /// <paramref name="left"/> is the glyph further left on the page, which for Arabic is the later letter of the word.
    /// </summary>
    private static bool BridgesGap(in Item left, in Item right, double gap, double size, bool spaceGlyphs) =>
        ((left.Flags | right.Flags) & (JoinControl | HasTatweel)) != 0 || (spaceGlyphs && JoinablePair(left, right, gap, size));

    /// <summary>Two Arabic letters of which the earlier (right) can join forward and the later (left) is not hamza, no further apart than <see cref="LayoutParameters.KashidaMaxEm"/>.</summary>
    private static bool JoinablePair(in Item left, in Item right, double gap, double size) =>
        gap <= LayoutParameters.KashidaMaxEm * size && IsArabicLetter(left.FirstCp) && IsArabicLetter(right.LastCp) && left.FirstCp != 0x0621 && left.FirstCp != 0x0674 && !NoForwardJoin(right.LastCp);

    /// <summary>
    /// True when the items <c>ids[start .. end)</c> of a line show that their producer writes the word spaces as glyphs: at least one word-sized gap holds a
    /// space glyph, and no word-sized gap is bare (without a space glyph) unless it could be a kashida or joiner gap. A producer that leaves some word spaces
    /// to the positions leaves all gaps ambiguous, because a bare gap between two connecting letters is then as likely a word space as a stretch.
    /// </summary>
    internal static bool WritesSpaceGlyphs(Item[] items, int[] ids, int start, int end)
    {
        bool spaced = false, spaceSeen = false;
        int prev = -1;
        for (int p = start; p < end; p++)
        {
            ref Item it = ref items[ids[p]];
            if (it.Space)
            {
                spaceSeen = true;
                continue;
            }

            if (prev >= 0)
            {
                ref Item left = ref items[ids[prev]];
                double size = (left.Size + it.Size) / 2;
                double gap = it.X0 - left.X1;
                if (gap > (left.Cjk || it.Cjk ? LayoutParameters.CjkWordGapEm : LayoutParameters.WordGapEm) * size)
                {
                    if (spaceSeen)
                    {
                        spaced = true;
                    }
                    else if (((left.Flags | it.Flags) & (JoinControl | HasTatweel)) == 0 && !JoinablePair(left, it, gap, size))
                    {
                        return false;
                    }
                }
            }

            prev = p;
            spaceSeen = false;
        }

        return spaced;
    }

    internal static bool IsCjk(int cp) =>
        (cp >= 0x2E80 && cp <= 0x9FFF) || (cp >= 0xAC00 && cp <= 0xD7AF) || (cp >= 0xF900 && cp <= 0xFAFF) ||
        (cp >= 0xFF00 && cp <= 0xFFEF) || (cp >= 0x20000 && cp <= 0x3FFFF);

    /// <summary>
    /// Groups glyph indices by reading direction, keeping their order within a direction. <paramref name="subset"/> is the list of glyph indices, or empty
    /// with <paramref name="count"/> glyphs taken in order when <paramref name="all"/> is set. Returns the dominant direction.
    /// </summary>
    internal static int Classify(LayoutWork w, PdfTextGlyph[] g, ReadOnlySpan<int> subset, bool all, int count, out int[] grouped, Span<int> start)
    {
        // start has 5 entries: the offsets of the four direction classes in grouped, then the end.
        Span<int> n = stackalloc int[4];
        int[] ks = w.Ints.Rent(count);
        for (int i = 0; i < count; i++)
        {
            int k = Quantize(g[all ? i : subset[i]]);
            ks[i] = k;
            n[k]++;
        }

        MarkStackedCjk(w, g, subset, all, count, ks, n);
        int dominant = 0;
        for (int k = 1; k < 4; k++)
        {
            if (n[k] > n[dominant])
            {
                dominant = k;
            }
        }

        start[0] = 0;
        for (int k = 0; k < 4; k++)
        {
            start[k + 1] = start[k] + n[k];
        }

        Span<int> cur = stackalloc int[4];
        for (int k = 0; k < 4; k++)
        {
            cur[k] = start[k];
        }

        grouped = w.Ints.Rent(count);
        for (int i = 0; i < count; i++)
        {
            grouped[cur[ks[i]]++] = all ? i : subset[i];
        }

        return dominant;
    }

    /// <summary>
    /// Some producers (browsers printing vertical-rl text) set each upright ideograph with its own horizontal text matrix instead of using the
    /// vertical writing mode. Such glyphs are recognised by the producer's own order: consecutive ideographs whose origins step straight down
    /// by about one em. Those glyphs are moved to the downward reading class (columns, right to left) so a column reads as a line.
    /// </summary>
    private static void MarkStackedCjk(LayoutWork w, PdfTextGlyph[] g, ReadOnlySpan<int> subset, bool all, int count, int[] ks, Span<int> n)
    {
        if (count < 4)
        {
            return;
        }

        int[] flag = w.Ints.Rent(count);
        Array.Clear(flag, 0, count);
        int down = 0;
        for (int i = 1; i < count; i++)
        {
            ref readonly PdfTextGlyph a = ref g[all ? i - 1 : subset[i - 1]];
            ref readonly PdfTextGlyph b = ref g[all ? i : subset[i]];
            if (ks[i - 1] != 0 || ks[i] != 0 || a.IsVertical || b.IsVertical || string.IsNullOrEmpty(a.Text) || string.IsNullOrEmpty(b.Text) ||
                !IsCjk(char.ConvertToUtf32(a.Text, 0)) || !IsCjk(char.ConvertToUtf32(b.Text, 0)))
            {
                continue;
            }

            double s = (a.Size + b.Size) / 2;
            double dx = b.Matrix.E - a.Matrix.E, dy = b.Matrix.F - a.Matrix.F;
            if (Math.Abs(dx) <= LayoutParameters.StackColumnDriftEm * s && dy <= -LayoutParameters.StackStepMinEm * s && dy >= -LayoutParameters.StackStepMaxEm * s)
            {
                flag[i - 1] |= 1;
                flag[i] |= 1;
                down++;
            }
            else if (Math.Abs(dy) <= LayoutParameters.StackColumnDriftEm * s && dx >= LayoutParameters.StackStepMinEm * s && dx <= LayoutParameters.StackStepMaxEm * s)
            {
                flag[i - 1] |= 2;
                flag[i] |= 2;
            }
        }

        if (down < LayoutParameters.StackMinSteps)
        {
            return;
        }

        for (int i = 0; i < count; i++)
        {
            if (flag[i] == 1)
            {
                ks[i] = 3;
                n[0]--;
                n[3]++;
            }
        }
    }

    /// <summary>Lays out the glyphs of <paramref name="subset"/> (indices into <paramref name="g"/>) and returns blocks in reading order.</summary>
    internal static List<PdfTextBlock> Run(PdfTextGlyph[] g, ReadOnlySpan<int> subset, CancellationToken ct, bool stripBidi = false) => RunCore(g, subset, false, subset.Length, true, stripBidi, ct);

    /// <summary>Lays out every glyph of <paramref name="g"/>.</summary>
    internal static List<PdfTextBlock> RunAll(PdfTextGlyph[] g, CancellationToken ct, bool stripBidi = false) => RunCore(g, default, true, g.Length, true, stripBidi, ct);

    /// <summary>Lays out the first <paramref name="count"/> glyphs of <paramref name="g"/>, which may be longer.</summary>
    internal static List<PdfTextBlock> RunAll(PdfTextGlyph[] g, int count, bool keepWordGlyphs, CancellationToken ct, bool stripBidi = false) => RunCore(g, default, true, count, keepWordGlyphs, stripBidi, ct);

    private static List<PdfTextBlock> RunCore(PdfTextGlyph[] g, ReadOnlySpan<int> subset, bool all, int count, bool keepWordGlyphs, bool stripBidi, CancellationToken ct)
    {
        List<PdfTextBlock> result = [];
        if (count == 0)
        {
            return result;
        }

        using LayoutWork w = new();
        Span<int> start = stackalloc int[5];
        int dominant = Classify(w, g, subset, all, count, out int[] grouped, start);
        for (int pass = -1; pass < 4; pass++)
        {
            int k = pass < 0 ? dominant : pass;
            int cnt = start[k + 1] - start[k];
            if ((pass >= 0 && k == dominant) || cnt == 0)
            {
                continue;
            }

            ct.ThrowIfCancellationRequested();
            LayoutClass(g, grouped, start[k], cnt, k, result, keepWordGlyphs, stripBidi, ct);
        }

        return result;
    }

    internal static Item[] MakeItems(LayoutWork w, PdfTextGlyph[] g, int[] idx, int offset, int count, int k)
    {
        Item[] items = w.Items.Rent(count);
        double skew = EstimateSkew(w, g, idx, offset, count, k);
        for (int i = 0; i < count; i++)
        {
            items[i] = MakeItem(g[idx[offset + i]], idx[offset + i], k, skew);
        }

        return items;
    }

    private static void LayoutClass(PdfTextGlyph[] g, int[] idx, int offset, int n, int k, List<PdfTextBlock> output, bool keepWordGlyphs, bool stripBidi, CancellationToken ct)
    {
        using LayoutWork w = new() { KeepWordGlyphs = keepWordGlyphs, StripBidiControls = stripBidi };
        Item[] items = MakeItems(w, g, idx, offset, n, k);
        int lineCount = ClusterLines(w, items, n);
        w.InitLines(lineCount);
        int[] ids = BucketLines(w, items, n, lineCount, out int[] lineStart);
        Frag[] frags = Fragment(w, items, ids, lineCount, lineStart, out int nf);
        bool rtlPage = IsMostlyRtl(items, n);

        // XY-cut: regions are runs of the fragment-id array; a split reorders a region in place and pushes its parts.
        // Room beyond the first nf entries is for the fragments and regions a narrow-gutter column cut creates; n (the glyph count) bounds them.
        int[] reg = w.Ints.Rent(2 * n + 1);
        for (int i = 0; i < nf; i++)
        {
            reg[i] = i;
        }

        int[] leafStart = w.Ints.Rent(n + 1);
        int[] leafLen = w.Ints.Rent(n + 1);
        int[] leafTable = w.Ints.Rent(n + 1);
        int leaves = XyCut(w, frags, items, ids, nf, n, reg, leafStart, leafLen, leafTable, ct);
        for (int i = 0; i < leaves; i++)
        {
            PdfTextBlock? b = MakeBlock(w, g, items, ids, frags, reg, leafStart[i], leafLen[i], leafTable[i] != 0, rtlPage);
            if (b is not null)
            {
                output.Add(b);
            }
        }
    }

    // ---- lines ------------------------------------------------------------------------------------------------------------------

    /// <summary>Assigns <see cref="Item.Line"/>: glyphs on one baseline, with sub/superscripts joined to the line they touch. Returns the line count.</summary>
    internal static int ClusterLines(LayoutWork w, Item[] items, int n)
    {
        Key2Idx[] ord = w.Keys2.Rent(n);
        for (int i = 0; i < n; i++)
        {
            ord[i] = new Key2Idx { A = items[i].LineKey, B = items[i].X0, Idx = i };
        }

        IntroSort.SortNearlyOrdered<Key2Idx, ByKey2Order>(ord.AsSpan(0, n), w.Keys2.Rent(n));

        // Clusters are consecutive runs of the sorted order: cluster c is ord[cs[c] .. cs[c + 1]).
        int[] cs = w.Ints.Rent(n + 1);
        int cc = 0;
        double sum = 0, minSize = 0;
        for (int p = 0; p < n; p++)
        {
            ref Item it = ref items[ord[p].Idx];
            if (cc > 0)
            {
                double mean = sum / (p - cs[cc - 1]);
                double tol = LayoutParameters.BaselineToleranceEm * Math.Min(minSize, it.Size);
                if (Math.Abs(it.LineKey - mean) <= tol)
                {
                    sum += it.LineKey;
                    minSize = Math.Min(minSize, it.Size);
                    continue;
                }
            }

            cs[cc++] = p;
            sum = it.LineKey;
            minSize = it.Size;
        }

        cs[cc] = n;

        // Join script runs (small clusters) to a larger neighbouring line they touch.
        double[] scratch = w.Doubles.Rent(n);
        double[] medSize = w.Doubles.Rent(cc);
        double[] medBase = w.Doubles.Rent(cc);
        for (int c = 0; c < cc; c++)
        {
            int len = cs[c + 1] - cs[c];
            for (int q = 0; q < len; q++)
            {
                scratch[q] = items[ord[cs[c] + q].Idx].Size;
            }

            medSize[c] = Median(scratch.AsSpan(0, len));
            for (int q = 0; q < len; q++)
            {
                scratch[q] = items[ord[cs[c] + q].Idx].LineKey;
            }

            medBase[c] = Median(scratch.AsSpan(0, len));
        }

        int[] parent = w.Ints.Rent(cc);
        for (int c = 0; c < cc; c++)
        {
            parent[c] = c;
        }

        for (int a = 0; a < cc; a++)
        {
            int best = -1;
            double bestD = double.MaxValue;
            for (int b = Math.Max(0, a - 4); b < Math.Min(cc, a + 5); b++)
            {
                if (b == a || medSize[a] > LayoutParameters.ScriptSizeRatio * medSize[b])
                {
                    continue;
                }

                double d = Math.Abs(medBase[a] - medBase[b]);
                if (d > LayoutParameters.ScriptOffsetEm * medSize[b] || d >= bestD)
                {
                    continue;
                }

                if (Touches(items, ord, cs[a], cs[a + 1], cs[b], cs[b + 1]))
                {
                    best = b;
                    bestD = d;
                }
            }

            if (best >= 0)
            {
                parent[a] = best;
            }
        }

        int[] id = w.Ints.Rent(cc);
        Array.Fill(id, -1, 0, cc);
        int count = 0;
        for (int c = 0; c < cc; c++)
        {
            int r = c;
            int guard = 0;
            while (parent[r] != r && guard++ < cc)
            {
                r = parent[r];
            }

            if (id[r] < 0)
            {
                id[r] = count++;
            }

            id[c] = id[r];
            for (int p = cs[c]; p < cs[c + 1]; p++)
            {
                items[ord[p].Idx].Line = id[r];
            }
        }

        return count;
    }

    /// <summary>
    /// True when some glyph of the small cluster is a script of a glyph of the larger one: smaller, with its baseline near the other's, and
    /// within a fraction of its own size horizontally. Checking glyph pairs keeps two real lines that merely sit near each other apart.
    /// </summary>
    private static bool Touches(Item[] items, Key2Idx[] ord, int s0, int s1, int b0, int b1)
    {
        for (int p = s0; p < s1; p++)
        {
            ref Item a = ref items[ord[p].Idx];
            if (a.Space)
            {
                continue;
            }

            for (int q = b0; q < b1; q++)
            {
                ref Item b = ref items[ord[q].Idx];
                if (b.Space)
                {
                    continue; // spaces are parked anywhere (often at the start of the next line) and say nothing about scripts
                }

                double gap = Math.Max(a.X0 - b.X1, b.X0 - a.X1);
                if (gap <= LayoutParameters.ScriptTouchEm * a.Size && a.Size <= LayoutParameters.ScriptSizeRatio * b.Size && Math.Abs(a.LineKey - b.LineKey) <= LayoutParameters.ScriptOffsetEm * b.Size)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>The median of the values; sorts them in place.</summary>
    internal static double Median(Span<double> v)
    {
        if (v.Length == 0)
        {
            return 0;
        }

        // A run of bit-identical values (one font size, one baseline) is its own sorted order; skip the sort.
        long first = BitConverter.DoubleToInt64Bits(v[0]);
        int i = 1;
        while (i < v.Length && BitConverter.DoubleToInt64Bits(v[i]) == first)
        {
            i++;
        }

        if (i < v.Length)
        {
            v.Sort();
        }

        return (v[(v.Length - 1) / 2] + v[v.Length / 2]) / 2;
    }

    /// <summary>
    /// Buckets the items by line (in item order within a line) and sorts each line by x. Returns the item indices line after line;
    /// <paramref name="lineStart"/> has <c>lineCount + 1</c> offsets into it.
    /// </summary>
    internal static int[] BucketLines(LayoutWork w, Item[] items, int n, int lineCount, out int[] lineStart)
    {
        lineStart = w.Ints.Rent(lineCount + 1);
        Array.Clear(lineStart, 0, lineCount + 1);
        for (int i = 0; i < n; i++)
        {
            lineStart[items[i].Line + 1]++;
        }

        int maxLen = 0;
        for (int l = 0; l < lineCount; l++)
        {
            maxLen = Math.Max(maxLen, lineStart[l + 1]);
            lineStart[l + 1] += lineStart[l];
        }

        int[] fill = w.Ints.Rent(lineCount);
        Array.Copy(lineStart, fill, lineCount);
        int[] sorted = w.Ints.Rent(n);
        for (int i = 0; i < n; i++)
        {
            sorted[fill[items[i].Line]++] = i;
        }

        KeyIdx[] ks = w.Keys.Rent(maxLen);
        KeyIdx[] scratch = w.Keys.Rent(maxLen);
        for (int l = 0; l < lineCount; l++)
        {
            int s = lineStart[l], len = lineStart[l + 1] - s;
            if (len < 2)
            {
                continue;
            }

            for (int q = 0; q < len; q++)
            {
                int i = sorted[s + q];
                ks[q] = new KeyIdx { Key = items[i].X0, Idx = i };
            }

            IntroSort.SortNearlyOrdered<KeyIdx, ByKeyThenIndexOrder>(ks.AsSpan(0, len), scratch);
            for (int q = 0; q < len; q++)
            {
                sorted[s + q] = ks[q].Idx;
            }
        }

        return sorted;
    }

    // ---- fragments --------------------------------------------------------------------------------------------------------------

    private static Frag[] Fragment(LayoutWork w, Item[] items, int[] ids, int lineCount, int[] lineStart, out int count)
    {
        Frag[] frags = w.Frags.Rent(lineStart[lineCount]);
        double[] scratch = w.Doubles.Rent(lineStart[lineCount]);
        int nf = 0;
        for (int l = 0; l < lineCount; l++)
        {
            int s = lineStart[l], e = lineStart[l + 1];
            int curStart = s;
            double lastX1 = double.NaN;
            double lastSize = 0;
            double coverEnd = double.NaN;
            for (int p = s; p < e; p++)
            {
                ref Item it = ref items[ids[p]];
                if (it.Space)
                {
                    // Space glyphs that follow the last word without a hole extend how far the gap is covered by explicit spaces.
                    if (!double.IsNaN(lastX1) && it.X0 <= (double.IsNaN(coverEnd) ? lastX1 : coverEnd) + LayoutParameters.SpaceCoverSlackEm * it.Size)
                    {
                        coverEnd = double.IsNaN(coverEnd) ? Math.Max(lastX1, it.X1) : Math.Max(coverEnd, it.X1);
                    }
                }
                else
                {
                    if (!double.IsNaN(lastX1) && p > curStart)
                    {
                        double gap = it.X0 - lastX1;
                        double avg = (lastSize + it.Size) / 2;

                        // A gap that space glyphs span end to end is a word space however wide the font made it (a fallback font's space, a justified
                        // line); only a gap with a hole in it separates cells.
                        bool spanned = !double.IsNaN(coverEnd) && it.X0 - coverEnd <= LayoutParameters.SpaceCoverSlackEm * avg;
                        if (gap > LayoutParameters.FragmentGapEm * avg && !spanned)
                        {
                            frags[nf++] = MakeFrag(items, ids, curStart, p, l, scratch);
                            curStart = p;
                        }
                    }

                    lastX1 = double.IsNaN(lastX1) ? it.X1 : Math.Max(lastX1, it.X1);
                    lastSize = it.Size;
                    coverEnd = double.NaN;
                }
            }

            if (e > curStart)
            {
                frags[nf++] = MakeFrag(items, ids, curStart, e, l, scratch);
            }
        }

        count = nf;
        return frags;
    }

    private static Frag MakeFrag(Item[] items, int[] ids, int start, int end, int line, double[] scratch)
    {
        Frag f = new() { Line = line, Start = start, Count = end - start, X0 = double.MaxValue, X1 = double.MinValue, Top = double.MaxValue, Bot = double.MinValue };
        double bs = 0;
        int ns = 0;
        for (int p = start; p < end; p++)
        {
            ref Item it = ref items[ids[p]];
            scratch[p - start] = it.Size;
            if (it.Space)
            {
                continue;
            }

            ns++;
            bs += it.Base;
            f.X0 = Math.Min(f.X0, it.X0);
            f.X1 = Math.Max(f.X1, it.X1);
            f.Top = Math.Min(f.Top, it.Top);
            f.Bot = Math.Max(f.Bot, it.Bot);
        }

        f.NonSpace = ns;
        f.SpaceGlyphs = WritesSpaceGlyphs(items, ids, start, end);
        if (ns == 0)
        {
            ref Item it0 = ref items[ids[start]];
            f.X0 = it0.X0;
            f.X1 = it0.X1;
            f.Top = it0.Top;
            f.Bot = it0.Bot;
            bs = it0.Base;
            ns = 1;
        }

        f.Base = bs / ns;
        f.Size = Median(scratch.AsSpan(0, end - start));
        return f;
    }

    // ---- XY-cut -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Cuts the fragments into leaf regions in reading order. A region is a run of <paramref name="reg"/>; a split rewrites it in place as its parts
    /// (sorted along the cut axis, or in their original order for a line-kind split) and pushes them on an explicit stack. A table keeps its region as it was.
    /// </summary>
    private static int XyCut(LayoutWork w, Frag[] f, Item[] items, int[] ids, int nf, int cap, int[] reg, int[] leafStart, int[] leafLen, int[] leafTable, CancellationToken ct)
    {
        int leaves = 0;
        int[] stS = w.Ints.Rent(cap + 1);
        int[] stL = w.Ints.Rent(cap + 1);
        int sp = 0;
        stS[sp] = 0;
        stL[sp++] = nf;
        KeyIdx[] ks = w.Keys.Rent(cap + 1);
        int[] gb = w.Ints.Rent(cap + 2);
        int[] tmp = w.Ints.Rent(cap + 1);
        double[] dscr = w.Doubles.Rent(cap + 1);
        double[] stripesA = w.Doubles.Rent(2 * cap + 2);
        double[] stripesB = w.Doubles.Rent(2 * cap + 2);
        double[] softScratch = w.Doubles.Rent(cap + 1);
        double[] softEnds = w.Doubles.Rent(cap + 1);
        double[] softBounds = new double[LayoutParameters.SoftMaxColumns];
        int[] softStart = new int[LayoutParameters.SoftMaxColumns];
        int[] softLen = new int[LayoutParameters.SoftMaxColumns];
        int fragCount = nf, regTail = nf;
        int guard = 0;
        while (sp > 0)
        {
            if ((++guard & 255) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            sp--;
            int s = stS[sp], len = stL[sp];
            if (len == 0)
            {
                continue;
            }

            if (len == 1 || DistinctLines(w, f, reg, s, len) <= 1)
            {
                AddLeaf(s, len, false);
                continue;
            }

            for (int i = 0; i < len; i++)
            {
                dscr[i] = f[reg[s + i]].Size;
            }

            double ms = Median(dscr.AsSpan(0, len));
            int groups = Partition(f, reg, s, len, true, LayoutParameters.ColumnGutterEm * ms, ks, gb);
            bool reverse = false;
            bool horizontal = false;
            if (groups > 0)
            {
                if (IsTable(w, f, reg, s, len, ks, gb, groups, ms, dscr))
                {
                    AddLeaf(s, len, true);
                    continue;
                }

                reverse = MajorityRtl(f, items, ids, reg, s, len);
            }
            else
            {
                groups = Partition(f, reg, s, len, false, LayoutParameters.BlockGapEm * ms, ks, gb);
                horizontal = true;
                int cols = groups == 0 ? SoftColumns(w, f, items, ids, reg, s, len, ms, cap, ks, softScratch, softEnds, stripesA, stripesB, softBounds, ref fragCount, ref regTail, softStart, softLen) : 0;
                if (cols > 0)
                {
                    // No wide gutter and no gap between blocks, but a narrow gutter runs clear through columns of running text: read them one
                    // after another, each cut on its own next.
                    bool rtl = MajorityRtl(f, items, ids, reg, s, len);
                    for (int j = 0; j < cols; j++)
                    {
                        int c = rtl ? j : cols - 1 - j;
                        stS[sp] = softStart[c];
                        stL[sp++] = softLen[c];
                    }

                    continue;
                }
            }

            if (groups > 0)
            {
                for (int i = 0; i < len; i++)
                {
                    reg[s + i] = ks[i].Idx;
                }

                if (horizontal)
                {
                    groups = MergeColumnBands(f, reg, s, ks, gb, groups, LayoutParameters.ColumnGutterEm * ms, stripesA, stripesB);
                }
            }

            if (groups <= 1)
            {
                groups = SplitByLineKind(w, f, reg, s, len, ks, gb, tmp);
                if (groups == 0)
                {
                    AddLeaf(s, len, false);
                    continue;
                }
            }

            // Popped in group order; right-to-left text reverses the groups of a column split.
            if (reverse)
            {
                for (int j = 0; j < groups; j++)
                {
                    stS[sp] = s + gb[j];
                    stL[sp++] = gb[j + 1] - gb[j];
                }
            }
            else
            {
                for (int j = groups - 1; j >= 0; j--)
                {
                    stS[sp] = s + gb[j];
                    stL[sp++] = gb[j + 1] - gb[j];
                }
            }
        }

        return leaves;

        void AddLeaf(int s, int len, bool table)
        {
            leafStart[leaves] = s;
            leafLen[leaves] = len;
            leafTable[leaves++] = table ? 1 : 0;
        }
    }

    /// <summary>
    /// Columns of running text separated by a gutter narrower than <see cref="LayoutParameters.ColumnGutterEm"/>. Lines whose gaps are under a fragment gap
    /// are one fragment, so a narrow gutter hides inside fragments and the region looks like full-width rows. This looks at the glyphs: when an empty stripe of
    /// at least <see cref="LayoutParameters.SoftGutterEm"/> runs clear through a region of at least <see cref="LayoutParameters.SoftMinLines"/> lines, the
    /// fragments are split at it and the columns returned, if every column is running text (at least <see cref="LayoutParameters.SoftColumnLines"/> lines, and
    /// its widest quarter of fragments at least <see cref="LayoutParameters.SoftColumnWidthEm"/> wide, so lists of labels, bullets and table cells stay as they are).
    /// The columns are written after the existing regions (<paramref name="regTail"/>) with new fragments after the existing ones; returns the column count
    /// with their runs in <paramref name="outStart"/>/<paramref name="outLen"/>, or 0 and nothing changed. The room is bounded by the glyph
    /// count, so the answer does not depend on pooled array sizes.
    /// </summary>
    private static int SoftColumns(LayoutWork w, Frag[] f, Item[] items, int[] ids, int[] reg, int s, int len, double ms, int cap, KeyIdx[] ks, double[] scratch,
        double[] ends, double[] pos, double[] cov, double[] bounds, ref int fragCount, ref int regTail, int[] outStart, int[] outLen)
    {
        if (CountLines(w, f, reg, s, len, LayoutParameters.SoftMinLines) < LayoutParameters.SoftMinLines)
        {
            return 0;
        }

        int n = 0;
        for (int i = 0; i < len; i++)
        {
            ref Frag fr = ref f[reg[s + i]];
            for (int p = fr.Start; p < fr.Start + fr.Count; p++)
            {
                if (!items[ids[p]].Space)
                {
                    ks[n++] = new KeyIdx { Key = items[ids[p]].X0, Idx = ids[p] };
                }
            }
        }

        if (n == 0)
        {
            return 0;
        }

        IntroSort.Sort<KeyIdx, ByKeyOrder>(ks.AsSpan(0, n));
        double gap = LayoutParameters.SoftGutterEm * ms;
        int nb = 0;
        double curEnd = items[ks[0].Idx].X1;
        for (int i = 1; i < n; i++)
        {
            if (ks[i].Key - curEnd >= gap)
            {
                if (nb == bounds.Length - 1)
                {
                    return 0;
                }

                bounds[nb++] = (curEnd + ks[i].Key) / 2;
            }

            curEnd = Math.Max(curEnd, items[ks[i].Idx].X1);
        }

        if (nb > 0)
        {
            int cols = BuildSoftColumns(w, f, items, ids, reg, s, len, ms, cap, scratch, bounds, null, nb, ref fragCount, ref regTail, outStart, outLen);
            if (cols > 0)
            {
                return cols;
            }
        }

        // No clean stripe gave columns. A few glyphs in the gutter can still hide it (see RobustBounds).
        if (CountLines(w, f, reg, s, len, LayoutParameters.RobustMinLines) < LayoutParameters.RobustMinLines)
        {
            return 0;
        }

        double[] cost = new double[LayoutParameters.SoftMaxColumns];
        double[] runs = new double[2 * LayoutParameters.SoftMaxColumns];
        nb = RobustBounds(items, ks, n, ends, pos, cov, ms, bounds, cost, runs);
        while (nb > 0)
        {
            int cols = BuildSoftColumns(w, f, items, ids, reg, s, len, ms, cap, scratch, bounds, runs, nb, ref fragCount, ref regTail, outStart, outLen);
            if (cols > 0)
            {
                return cols;
            }

            // The columns were not running text or differ too much in width: a stripe was a gap inside a column. Drop the one with the most glyphs in it.
            DropWorstStripe(bounds, cost, runs, ref nb);
        }

        return 0;
    }

    private static void DropWorstStripe(double[] bounds, double[] cost, double[] runs, ref int nb)
    {
        int worst = 0;
        for (int i = 1; i < nb; i++)
        {
            if (cost[i] > cost[worst])
            {
                worst = i;
            }
        }

        for (int i = worst; i < nb - 1; i++)
        {
            bounds[i] = bounds[i + 1];
            cost[i] = cost[i + 1];
            runs[2 * i] = runs[2 * i + 2];
            runs[2 * i + 1] = runs[2 * i + 3];
        }

        nb--;
    }

    /// <summary>
    /// Cuts the fragments of a region at the vertical lines <paramref name="bounds"/> (glyphs go to the column their centre is in) and appends the columns after
    /// the existing regions. Returns the column count, or 0 with nothing changed when a column is not running text (or, for stripes found by <see cref="RobustBounds"/>,
    /// when the widest column is more than <see cref="LayoutParameters.RobustColumnRatio"/> times the narrowest).
    /// </summary>
    private static int BuildSoftColumns(LayoutWork w, Frag[] f, Item[] items, int[] ids, int[] reg, int s, int len, double ms, int cap, double[] scratch,
        double[] bounds, double[]? runs, int nb, ref int fragCount, ref int regTail, int[] outStart, int[] outLen)
    {
        bool robust = runs is not null;
        int fragMark = fragCount, regMark = regTail;
        double minWidth = double.MaxValue, maxWidth = 0;
        int cols = nb + 1;
        for (int c = 0; c < cols; c++)
        {
            int first = regTail;
            for (int i = 0; i < len; i++)
            {
                Frag fr = f[reg[s + i]];
                int end = fr.Start + fr.Count;
                int runStart = -1;
                bool ink = false;
                int prevCol = -1;
                for (int p = fr.Start; p <= end; p++)
                {
                    bool inCol = false;
                    if (p < end)
                    {
                        ref Item it = ref items[ids[p]];
                        double mid = (it.X0 + it.X1) / 2;
                        int col = 0;
                        while (col < nb && mid > bounds[col])
                        {
                            col++;
                        }

                        // A glyph in the stripe itself (a word running on into the gutter) stays with the text before it on the line.
                        if (runs is not null && prevCol >= 0 && mid >= runs[2 * Math.Min(col, nb - 1)] && mid <= runs[2 * Math.Min(col, nb - 1) + 1])
                        {
                            col = prevCol;
                        }
                        else if (runs is not null && prevCol >= 0 && col > 0 && mid >= runs[2 * (col - 1)] && mid <= runs[2 * (col - 1) + 1])
                        {
                            col = prevCol;
                        }

                        prevCol = col;
                        inCol = col == c;
                        if (inCol)
                        {
                            ink |= !it.Space;
                        }
                    }

                    if (inCol)
                    {
                        if (runStart < 0)
                        {
                            runStart = p;
                        }
                    }
                    else if (runStart >= 0)
                    {
                        if (ink)
                        {
                            // Out of room (the arrays are sized from the glyph count): leave the region as it is.
                            if (fragCount >= cap || regTail >= 2 * cap)
                            {
                                fragCount = fragMark;
                                regTail = regMark;
                                return 0;
                            }

                            f[fragCount] = MakeFrag(items, ids, runStart, p, fr.Line, scratch);
                            reg[regTail++] = fragCount++;
                        }

                        runStart = -1;
                        ink = false;
                    }
                }
            }

            outStart[c] = first;
            outLen[c] = regTail - first;
            if (!SoftColumnIsText(w, f, reg, first, regTail - first, ms, scratch))
            {
                fragCount = fragMark;
                regTail = regMark;
                return 0;
            }

            double x0 = double.MaxValue, x1 = double.MinValue;
            for (int i = first; i < regTail; i++)
            {
                x0 = Math.Min(x0, f[reg[i]].X0);
                x1 = Math.Max(x1, f[reg[i]].X1);
            }

            minWidth = Math.Min(minWidth, x1 - x0);
            maxWidth = Math.Max(maxWidth, x1 - x0);
        }

        if (robust && maxWidth > LayoutParameters.RobustColumnRatio * minWidth)
        {
            fragCount = fragMark;
            regTail = regMark;
            return 0;
        }

        return cols;
    }

    /// <summary>
    /// Finds vertical stripes through a region of running text that a few glyphs cross (a word that runs on into the gutter, a stray page number), which
    /// the empty-stripe search misses. The glyph boxes are swept left to right counting how many cover each position. A stripe is a run of positions
    /// inside the text, at least <see cref="LayoutParameters.SoftGutterEm"/> wide, covered by at most a tenth of the peak count (and at least one glyph),
    /// with text standing up to it on both sides: over <see cref="LayoutParameters.RobustSideEm"/> em on each side the mean count is at least
    /// <see cref="LayoutParameters.RobustSideShare"/> of the peak, so the ragged right edge of one column with a few long lines is not a gutter. The stripe is
    /// placed in the middle of the longest part of the run with the fewest glyphs. Returns the stripe count (at most <see cref="LayoutParameters.SoftMaxColumns"/> - 1,
    /// the worst dropped first) with positions in <paramref name="bounds"/> and mean glyph counts in <paramref name="cost"/> and the extent of each run in <paramref name="runs"/>. <paramref name="ks"/> holds the
    /// glyphs sorted by left edge.
    /// </summary>
    private static int RobustBounds(Item[] items, KeyIdx[] ks, int n, double[] ends, double[] pos, double[] cov, double ms, double[] bounds, double[] cost, double[] runs)
    {
        for (int i = 0; i < n; i++)
        {
            ends[i] = items[ks[i].Idx].X1;
        }

        ends.AsSpan(0, n).Sort();

        // Segment k is [pos[k], pos[k + 1]) covered by cov[k] glyphs.
        int m = 0, si = 0, ei = 0, cur = 0;
        while (si < n || ei < n)
        {
            double x = si < n && (ei >= n || ks[si].Key <= ends[ei]) ? ks[si].Key : ends[ei];
            while (si < n && ks[si].Key <= x)
            {
                cur++;
                si++;
            }

            while (ei < n && ends[ei] <= x)
            {
                cur--;
                ei++;
            }

            pos[m] = x;
            cov[m++] = cur;
        }

        int peak = 0;
        for (int k = 0; k < m - 1; k++)
        {
            peak = Math.Max(peak, (int)cov[k]);
        }

        int tolerance = Math.Max(1, (peak + 9) / 10);
        double width = LayoutParameters.SoftGutterEm * ms;
        double side = LayoutParameters.RobustSideEm * ms;
        int nb = 0;
        for (int k = 1; k < m - 2; k++)
        {
            if (cov[k] > tolerance)
            {
                continue;
            }

            int first = k;
            while (k < m - 1 && cov[k] <= tolerance)
            {
                k++;
            }

            int last = k - 1;
            if (last >= m - 2)
            {
                break;
            }

            double a = pos[first], b = pos[last + 1];
            if (b - a < width
                || MeanCover(pos, cov, m, a - side, a) < LayoutParameters.RobustSideShare * peak
                || MeanCover(pos, cov, m, b, b + side) < LayoutParameters.RobustSideShare * peak)
            {
                continue;
            }

            // Middle of the longest part of the run with the lowest count.
            double low = double.MaxValue, mean = 0;
            for (int j = first; j <= last; j++)
            {
                low = Math.Min(low, cov[j]);
                mean += cov[j] * (pos[j + 1] - pos[j]);
            }

            double bestLen = -1, bestMid = (a + b) / 2;
            for (int j = first; j <= last; j++)
            {
                if (cov[j] != low)
                {
                    continue;
                }

                int e = j;
                while (e < last && cov[e + 1] == low)
                {
                    e++;
                }

                if (pos[e + 1] - pos[j] > bestLen)
                {
                    bestLen = pos[e + 1] - pos[j];
                    bestMid = (pos[j] + pos[e + 1]) / 2;
                }

                j = e;
            }

            if (nb == bounds.Length)
            {
                break;
            }

            bounds[nb] = bestMid;
            runs[2 * nb] = a;
            runs[2 * nb + 1] = b;
            cost[nb++] = mean / (b - a);
        }

        while (nb > LayoutParameters.SoftMaxColumns - 1)
        {
            DropWorstStripe(bounds, cost, runs, ref nb);
        }

        return nb;
    }

    /// <summary>The mean glyph count over [<paramref name="from"/>, <paramref name="to"/>); positions outside the swept text count as zero.</summary>
    private static double MeanCover(double[] pos, double[] cov, int m, double from, double to)
    {
        double sum = 0;
        for (int k = 0; k < m - 1; k++)
        {
            double lo = Math.Max(pos[k], from), hi = Math.Min(pos[k + 1], to);
            if (hi > lo)
            {
                sum += cov[k] * (hi - lo);
            }
        }

        return sum / (to - from);
    }


    private static bool SoftColumnIsText(LayoutWork w, Frag[] f, int[] reg, int s, int len, double ms, double[] widths)
    {
        if (len == 0 || CountLines(w, f, reg, s, len, LayoutParameters.SoftColumnLines) < LayoutParameters.SoftColumnLines)
        {
            return false;
        }

        for (int i = 0; i < len; i++)
        {
            widths[i] = (f[reg[s + i]].X1 - f[reg[s + i]].X0) / Math.Max(ms, 1e-6);
        }

        widths.AsSpan(0, len).Sort();
        return widths[(len - 1) / 2] >= LayoutParameters.SoftColumnWidthEm;
    }

    /// <summary>The number of distinct lines among the fragments of a region, counting no further than <paramref name="limit"/>.</summary>
    private static int CountLines(LayoutWork w, Frag[] f, int[] reg, int s, int len, int limit)
    {
        int gen = ++w.Generation;
        int[] stamp = w.Stamp;
        int c = 0;
        for (int i = 0; i < len && c < limit; i++)
        {
            int line = f[reg[s + i]].Line;
            if (stamp[line] != gen)
            {
                stamp[line] = gen;
                c++;
            }
        }

        return c;
    }

    /// <summary>
    /// Joins neighbouring horizontal bands that are the same columns cut at paragraph gaps. Some other part of the region (a full-width note, a figure
    /// caption) crosses the gutter, so the vertical cut failed and the region is being cut into bands; if two successive bands each split into columns
    /// and share a gutter, the gap between them is only the paragraph gap that both columns have at the same height. Cutting there would read the
    /// columns band by band, so the bands are kept together and the next round cuts them into columns. Bands under such a pair that have no gutter of
    /// their own are the first column going on after the second has ended; they are kept in the group too under the conditions of
    /// <see cref="HasTextBothSides"/>, <see cref="IsOneSidedText"/> and <see cref="LayoutParameters.ColumnContinueGapEm"/>. <paramref name="gb"/> is compacted in place;
    /// returns the new group count.
    /// </summary>
    private static int MergeColumnBands(Frag[] f, int[] reg, int s, KeyIdx[] ks, int[] gb, int groups, double gap, double[] prev, double[] cur)
    {
        int pn = GutterStripes(f, reg, s + gb[0], gb[1] - gb[0], gap, ks, prev, out bool pm);
        int outGroups = 1;

        // Set once a band without a gutter of its own has been joined: only more such bands may follow it into the group (a band with a
        // gutter of its own would have to share it with the first bands, which nothing has checked).
        bool tail = false;

        // What a band without a gutter needs to be joined (see HasTextBothSides and IsOneSidedText): the one gutter that every band of the group shares,
        // and the largest text in the group. The group is later cut at that gutter, with a width test made from the group's own median text size.
        double commonLo = pn == 1 ? prev[0] : 0, commonHi = pn == 1 ? prev[1] : 0, biggest = LargestText(f, reg, s + gb[0], gb[1] - gb[0]);
        bool single = pn == 1;
        for (int j = 1; j < groups; j++)
        {
            int cn = GutterStripes(f, reg, s + gb[j], gb[j + 1] - gb[j], gap, ks, cur, out bool cm);
            double size = LargestText(f, reg, s + gb[j], gb[j + 1] - gb[j]);
            if (!tail && pm && cm && ShareStripe(prev, pn, cur, cn, gap))
            {
                // Merged into the previous band: its start stays, this band's start is dropped.
                single &= cn == 1;
                if (single)
                {
                    commonLo = Math.Max(commonLo, cur[0]);
                    commonHi = Math.Min(commonHi, cur[1]);
                }

                biggest = Math.Max(biggest, size);
            }
            else if (single && pm && cn == 0
                && BandGap(f, reg, s + gb[j - 1], gb[j] - gb[j - 1], gb[j + 1] - gb[j]) <= LayoutParameters.ColumnContinueGapEm * size
                && commonHi - commonLo >= LayoutParameters.ColumnGutterEm * biggest
                && HasTextBothSides(f, reg, s + gb[outGroups - 1], gb[j] - gb[outGroups - 1], prev, gap)
                && IsOneSidedText(f, reg, s + gb[j], gb[j + 1] - gb[j], prev, pn, gap))
            {
                // The first column goes on after the second has ended: this band has no gutter of its own because only one column is left,
                // and it keeps clear of the gutter the bands above shared. It stays with them, and the stripes of those bands stay the
                // reference for the bands after it.
                tail = true;
                continue;
            }
            else
            {
                gb[outGroups++] = gb[j];
                tail = false;
                single = cn == 1;
                commonLo = cn == 1 ? cur[0] : 0;
                commonHi = cn == 1 ? cur[1] : 0;
                biggest = size;
            }

            (prev, cur) = (cur, prev);
            pn = cn;
            pm = cm;
        }

        gb[outGroups] = gb[groups];

        // 1 when everything merged: the region is whole again and the caller moves on to the next kind of cut.
        return outGroups;
    }

    /// <summary>The empty space between a band and the band above it (the following <paramref name="len"/> fragments after the <paramref name="prevLen"/> of the one above).</summary>
    private static double BandGap(Frag[] f, int[] reg, int s, int prevLen, int len)
    {
        double bottom = double.MinValue, top = double.MaxValue;
        for (int i = 0; i < prevLen; i++)
        {
            bottom = Math.Max(bottom, f[reg[s + i]].Bot);
        }

        for (int i = 0; i < len; i++)
        {
            top = Math.Min(top, f[reg[s + prevLen + i]].Top);
        }

        return top - bottom;
    }

    private static double LargestText(Frag[] f, int[] reg, int s, int len)
    {
        double m = 0;
        for (int i = 0; i < len; i++)
        {
            m = Math.Max(m, f[reg[s + i]].Size);
        }

        return m;
    }

    /// <summary>
    /// True when the bands joined so far have at least two wide fragments (see <see cref="LayoutParameters.SoftColumnWidthEm"/>) on each side of the
    /// first stripe: two real columns, not a line with an equation number, a margin note or a page number beside it.
    /// </summary>
    private static bool HasTextBothSides(Frag[] f, int[] reg, int s, int len, double[] stripes, double gap)
    {
        double ms = gap / LayoutParameters.ColumnGutterEm, slack = 0.25 * ms, wideMin = LayoutParameters.SoftColumnWidthEm * ms;
        int left = 0, right = 0;
        for (int i = 0; i < len; i++)
        {
            ref Frag fr = ref f[reg[s + i]];
            if (fr.X1 - fr.X0 < wideMin)
            {
                continue;
            }

            if (fr.X1 <= stripes[0] + slack)
            {
                left++;
            }
            else if (fr.X0 >= stripes[1] - slack)
            {
                right++;
            }
        }

        return left >= 2 && right >= 2;
    }

    /// <summary>
    /// True when a band is running text kept clear of every stripe in <paramref name="stripes"/>: at least three lines (a two-line footer or note is not a column), and at least half of its
    /// fragments wider than <see cref="LayoutParameters.SoftColumnWidthEm"/>. <paramref name="gap"/> is the gutter width, from which the text height follows.
    /// A full-width note crosses the gutter and a list of short labels is not running text, so neither is joined to the columns above.
    /// </summary>
    private static bool IsOneSidedText(Frag[] f, int[] reg, int s, int len, double[] stripes, int stripeCount, double gap)
    {
        double ms = gap / LayoutParameters.ColumnGutterEm;

        // The stripes come from the neighbouring band and its fragments end where the gutter starts, so touching is not crossing.
        double slack = 0.25 * ms;
        int seen = 0, wide = 0;
        int l0 = -1, l1 = -1;
        for (int i = 0; i < len; i++)
        {
            ref Frag fr = ref f[reg[s + i]];
            for (int k = 0; k < stripeCount; k++)
            {
                if (fr.X0 < stripes[2 * k + 1] - slack && fr.X1 > stripes[2 * k] + slack)
                {
                    return false;
                }
            }

            if (seen < 3 && fr.Line != l0 && fr.Line != l1)
            {
                (l1, l0) = (l0, fr.Line);
                seen++;
            }

            if (fr.X1 - fr.X0 >= LayoutParameters.SoftColumnWidthEm * ms)
            {
                wide++;
            }
        }

        return seen >= 3 && 2 * wide >= len;
    }

    /// <summary>Writes the empty vertical stripes (start, end pairs, at least <paramref name="gap"/> wide) of a run of fragments into <paramref name="stripes"/>; returns how many.</summary>
    private static int GutterStripes(Frag[] f, int[] reg, int s, int len, double gap, KeyIdx[] ks, double[] stripes, out bool paragraphs)
    {
        for (int i = 0; i < len; i++)
        {
            int id = reg[s + i];
            ks[i] = new KeyIdx { Key = f[id].X0, Idx = id };
        }

        IntroSort.Sort<KeyIdx, ByKeyOrder>(ks.AsSpan(0, len));
        int n = 0;
        bool multi = false;
        int firstLine = f[ks[0].Idx].Line;
        double curEnd = f[ks[0].Idx].X1;
        for (int i = 1; i < len; i++)
        {
            if (ks[i].Key - curEnd >= gap)
            {
                stripes[2 * n] = curEnd;
                stripes[2 * n + 1] = ks[i].Key;
                n++;
                firstLine = f[ks[i].Idx].Line;
            }
            else if (f[ks[i].Idx].Line != firstLine)
            {
                multi = true;
            }

            curEnd = Math.Max(curEnd, f[ks[i].Idx].X1);
        }

        paragraphs = n > 0 && multi;
        return n;
    }

    private static bool ShareStripe(double[] a, int an, double[] b, int bn, double gap)
    {
        int i = 0, j = 0;
        while (i < an && j < bn)
        {
            double lo = Math.Max(a[2 * i], b[2 * j]);
            double hi = Math.Min(a[2 * i + 1], b[2 * j + 1]);
            if (hi - lo >= gap)
            {
                return true;
            }

            if (a[2 * i + 1] < b[2 * j + 1])
            {
                i++;
            }
            else
            {
                j++;
            }
        }

        return false;
    }

    private static int DistinctLines(LayoutWork w, Frag[] f, int[] reg, int s, int len)
    {
        int gen = ++w.Generation;
        int[] stamp = w.Stamp;
        int c = 0;
        for (int i = 0; i < len; i++)
        {
            int line = f[reg[s + i]].Line;
            if (stamp[line] != gen)
            {
                stamp[line] = gen;
                if (++c > 1)
                {
                    break;
                }
            }
        }

        return c;
    }

    /// <summary>
    /// Sorts the region's fragments along one axis into <paramref name="ks"/> and finds every empty stripe of at least <paramref name="gap"/>. Returns the number of
    /// groups with their offsets in <paramref name="gb"/> (<c>groups + 1</c> entries), or 0 when there is no such stripe. The region itself is not changed.
    /// </summary>
    private static int Partition(Frag[] f, int[] reg, int s, int len, bool xAxis, double gap, KeyIdx[] ks, int[] gb)
    {
        for (int i = 0; i < len; i++)
        {
            int id = reg[s + i];
            ks[i] = new KeyIdx { Key = xAxis ? f[id].X0 : f[id].Top, Idx = id };
        }

        IntroSort.Sort<KeyIdx, ByKeyOrder>(ks.AsSpan(0, len));
        int groups = 1;
        gb[0] = 0;
        double curEnd = xAxis ? f[ks[0].Idx].X1 : f[ks[0].Idx].Bot;
        for (int i = 1; i < len; i++)
        {
            if (ks[i].Key - curEnd >= gap)
            {
                gb[groups++] = i;
            }

            curEnd = Math.Max(curEnd, xAxis ? f[ks[i].Idx].X1 : f[ks[i].Idx].Bot);
        }

        gb[groups] = len;
        return groups >= 2 ? groups : 0;
    }

    private static bool IsTable(LayoutWork w, Frag[] f, int[] reg, int s, int len, KeyIdx[] cols, int[] gb, int groups, double ms, double[] dscr)
    {
        int gen = ++w.Generation;
        int[] stamp = w.Stamp, firstCol = w.Aux1, multiRow = w.Aux2;
        int rows = 0, multi = 0;
        for (int c = 0; c < groups; c++)
        {
            for (int q = gb[c]; q < gb[c + 1]; q++)
            {
                int line = f[cols[q].Idx].Line;
                if (stamp[line] != gen)
                {
                    stamp[line] = gen;
                    firstCol[line] = c;
                    multiRow[line] = 0;
                    rows++;
                }
                else if (firstCol[line] != c && multiRow[line] == 0)
                {
                    multiRow[line] = 1;
                    multi++;
                }
            }
        }

        if (rows < LayoutParameters.TableMinRows)
        {
            return false;
        }

        if (multi < LayoutParameters.TableRowFraction * rows)
        {
            return false;
        }

        for (int i = 0; i < len; i++)
        {
            ref Frag fr = ref f[reg[s + i]];
            dscr[i] = (fr.X1 - fr.X0) / Math.Max(ms, 1e-6);
        }

        return Median(dscr.AsSpan(0, len)) <= LayoutParameters.TableCellWidthEm;
    }

    private static bool MajorityRtl(Frag[] f, Item[] items, int[] ids, int[] reg, int s, int len)
    {
        int rtl = 0, ltr = 0;
        for (int q = 0; q < len; q++)
        {
            ref Frag fr = ref f[reg[s + q]];
            CountDirections(items, ids, fr.Start, fr.Start + fr.Count, ref rtl, ref ltr);
        }

        return rtl > ltr;
    }

    private static void CountDirections(Item[] items, int[] ids, int start, int end, ref int rtl, ref int ltr)
    {
        for (int p = start; p < end; p++)
        {
            int cp = items[ids[p]].FirstCp;
            if (cp == 0)
            {
                continue;
            }

            BidiClass c = Bidi.GetClass(cp);
            if (Bidi.IsRtl(c))
            {
                rtl++;
            }
            else if (c == BidiClass.L)
            {
                ltr++;
            }
        }
    }

    /// <summary>
    /// Splits a region where lines with a gutter (several fragments) alternate with single-fragment lines. Rewrites the region as its runs
    /// (each in the region's order) and returns the run count with offsets in <paramref name="gb"/>; 0 when the lines are all of one kind.
    /// </summary>
    private static int SplitByLineKind(LayoutWork w, Frag[] f, int[] reg, int s, int len, KeyIdx[] ks, int[] gb, int[] tmp)
    {
        int gen = ++w.Generation;
        int[] stamp = w.Stamp, count = w.Aux1, runOf = w.Aux3;
        double[] top = w.DAux;
        int nl = 0;
        int[] lines = w.Ints.Rent(len);
        for (int i = 0; i < len; i++)
        {
            ref Frag fr = ref f[reg[s + i]];
            int line = fr.Line;
            if (stamp[line] != gen)
            {
                stamp[line] = gen;
                count[line] = 0;
                top[line] = fr.Base;
                lines[nl++] = line;
            }
            else
            {
                top[line] = Math.Min(top[line], fr.Base);
            }

            count[line]++;
        }

        for (int i = 0; i < nl; i++)
        {
            ks[i] = new KeyIdx { Key = top[lines[i]], Idx = lines[i] };
        }

        IntroSort.Sort<KeyIdx, ByKeyOrder>(ks.AsSpan(0, nl));
        int run = 0;
        bool prevMulti = count[ks[0].Idx] > 1;
        for (int i = 0; i < nl; i++)
        {
            int l = ks[i].Idx;
            bool multi = count[l] > 1;
            if (multi != prevMulti)
            {
                run++;
                prevMulti = multi;
            }

            runOf[l] = run;
        }

        if (run == 0)
        {
            return 0;
        }

        // Stable arrangement by run.
        int runs = run + 1;
        for (int j = 0; j <= runs; j++)
        {
            gb[j] = 0;
        }

        for (int i = 0; i < len; i++)
        {
            gb[runOf[f[reg[s + i]].Line] + 1]++;
        }

        for (int j = 0; j < runs; j++)
        {
            gb[j + 1] += gb[j];
        }

        Span<int> cur = runs <= 64 ? stackalloc int[runs] : new int[runs];
        for (int j = 0; j < runs; j++)
        {
            cur[j] = gb[j];
        }

        for (int i = 0; i < len; i++)
        {
            int id = reg[s + i];
            tmp[cur[runOf[f[id].Line]]++] = id;
        }

        Array.Copy(tmp, 0, reg, s, len);
        return runs;
    }

    // ---- blocks, lines, words ---------------------------------------------------------------------------------------------------

    private static PdfTextBlock? MakeBlock(LayoutWork w, PdfTextGlyph[] g, Item[] items, int[] ids, Frag[] f, int[] reg, int s, int len, bool table, bool rtlPage)
    {
        // Lines in order of first appearance, then sorted by the baseline of their first fragment.
        int gen = ++w.Generation;
        int[] stamp = w.Stamp, rank = w.Aux1;
        int[] firstFrag = w.Ints.Rent(len);
        int[] cnt = w.Ints.Rent(len);
        int nl = 0;
        int rtl = 0, ltr = 0;
        for (int i = 0; i < len; i++)
        {
            int fr = reg[s + i];
            int line = f[fr].Line;
            if (stamp[line] != gen)
            {
                stamp[line] = gen;
                rank[line] = nl;
                firstFrag[nl] = fr;
                cnt[nl] = 0;
                nl++;
            }

            cnt[rank[line]]++;
            CountDirections(items, ids, f[fr].Start, f[fr].Start + f[fr].Count, ref rtl, ref ltr);
        }

        KeyIdx[] ks = w.Keys.Rent(nl);
        for (int r = 0; r < nl; r++)
        {
            ks[r] = new KeyIdx { Key = f[firstFrag[r]].Base, Idx = r };
        }

        IntroSort.Sort<KeyIdx, ByKeyOrder>(ks.AsSpan(0, nl));

        int[] off = w.Ints.Rent(nl + 1);
        int[] cur = w.Ints.Rent(nl);
        off[0] = 0;
        for (int r = 0; r < nl; r++)
        {
            off[r + 1] = off[r] + cnt[r];
            cur[r] = off[r];
        }

        int[] bk = w.Ints.Rent(len);
        for (int i = 0; i < len; i++)
        {
            int fr = reg[s + i];
            bk[cur[rank[f[fr].Line]]++] = fr;
        }

        int para = rtl > ltr ? 1 : 0;
        bool edges = false;
        if (rtl > 0 && ltr > 0)
        {
            // Mixed block: words, not letters, tell the paragraph's direction. Arabic and Hebrew words run longer than English ones, so a left-to-right
            // sentence quoting a few Arabic words has more right-to-left letters than left-to-right ones.
            int rw = 0, lw = 0;
            for (int i = 0; i < len; i++)
            {
                ref Frag fr = ref f[reg[s + i]];
                int p = fr.Start, end = fr.Start + fr.Count;
                while (NextWord(items, ids, ref p, end, fr.SpaceGlyphs, out int ws, out int wl))
                {
                    int d = WordDirection(items, ids, ws, wl);
                    if (d > 0)
                    {
                        rw++;
                    }
                    else if (d == 0)
                    {
                        lw++;
                    }
                }
            }

            if (rw != lw && nl > 1)
            {
                para = rw > lw ? 1 : 0;
            }
            else
            {
                // A single line, or as many words one way as the other: too little to go by, so each line is judged by its ends, unless the page is
                // right-to-left through and through (a list item that starts and ends with an English word is still part of an Arabic page).
                edges = !rtlPage;
            }
        }

        KeyIdx[] ks2 = w.Keys.Rent(len);
        List<PdfTextLine> outLines = new(nl);
        double bl = double.MaxValue, bb = double.MaxValue, br = double.MinValue, bt = double.MinValue;
        for (int e = 0; e < nl; e++)
        {
            int r = ks[e].Idx;
            int os = off[r], oc = off[r + 1] - os;
            if (oc > 1)
            {
                for (int q = 0; q < oc; q++)
                {
                    ks2[q] = new KeyIdx { Key = f[bk[os + q]].X0, Idx = bk[os + q] };
                }

                IntroSort.Sort<KeyIdx, ByKeyOrder>(ks2.AsSpan(0, oc));
                for (int q = 0; q < oc; q++)
                {
                    bk[os + q] = ks2[q].Idx;
                }
            }

            PdfTextLine? line = MakeLine(w, g, items, ids, f, bk, os, oc, para, edges);
            if (line is null)
            {
                continue;
            }

            outLines.Add(line);
            bl = Math.Min(bl, line.Bounds.Left);
            bb = Math.Min(bb, line.Bounds.Bottom);
            br = Math.Max(br, line.Bounds.Right);
            bt = Math.Max(bt, line.Bounds.Top);
        }

        return outLines.Count == 0 ? null : new PdfTextBlock(outLines.ToArray(), new PdfRectangle(bl, bb, br, bt), table);
    }

    /// <summary>
    /// Finds the next word in <c>ids[p .. end)</c>, starting at <paramref name="p"/>: runs of non-space items, split at gaps wider than the word-gap thresholds.
    /// Space items are skipped. A gap that <see cref="BridgesGap"/> accepts does not end the word.
    /// <paramref name="spaceGlyphs"/> says the line writes its word spaces as glyphs. Returns false at the end.
    /// </summary>
    internal static bool NextWord(Item[] items, int[] ids, ref int p, int end, bool spaceGlyphs, out int start, out int length)
    {
        while (p < end && items[ids[p]].Space)
        {
            p++;
        }

        if (p >= end)
        {
            start = length = 0;
            return false;
        }

        start = p;
        ref Item prev = ref items[ids[p]];
        bool spaceBetween = false; // a space glyph drawn over the glyph before it was skipped since the last glyph
        p++;
        while (p < end)
        {
            ref Item it = ref items[ids[p]];
            if (it.Space)
            {
                // A space drawn on top of the previous glyph (a producer that parks the trailing space of a line at its start) is no separator.
                if (it.X0 < prev.X1 - LayoutParameters.SpaceOverlapRatio * (it.X1 - it.X0))
                {
                    spaceBetween = true;
                    p++;
                    continue;
                }

                break;
            }

            double gap = it.X0 - prev.X1;
            double size = (prev.Size + it.Size) / 2;
            double thr = (prev.Cjk || it.Cjk ? LayoutParameters.CjkWordGapEm : LayoutParameters.WordGapEm) * size;
            if (gap > thr && (spaceBetween || !BridgesGap(prev, it, gap, size, spaceGlyphs)))
            {
                break;
            }

            spaceBetween = false;

            prev = ref it;
            p++;
        }

        length = p - start;
        return true;
    }

    private static string WordText(PdfTextGlyph[] g, Item[] items, int[] ids, int start, int len)
    {
        // A word holds a space item only when the space was drawn over a glyph (see NextWord); it adds nothing to the text.
        if (len == 1)
        {
            return g[items[ids[start]].G].Text;
        }

        int total = 0;
        for (int k = 0; k < len; k++)
        {
            ref Item it = ref items[ids[start + k]];
            if (!it.Space)
            {
                total += g[it.G].Text.Length;
            }
        }

        if (total == 0)
        {
            return "";
        }

        return string.Create(total, (g, items, ids, start, len), static (span, st) =>
        {
            int pos = 0;
            for (int k = 0; k < st.len; k++)
            {
                ref Item it = ref st.items[st.ids[st.start + k]];
                if (it.Space)
                {
                    continue;
                }

                string t = st.g[it.G].Text;
                t.CopyTo(span.Slice(pos));
                pos += t.Length;
            }
        });
    }

    /// <summary>
    /// The word as a layout engine would have put it on the page, for <see cref="Reorder"/>. A single glyph that stands for several right-to-left
    /// characters (an Arabic lam-alef or lam-yeh ligature) holds them in logical order in its text; the page shows them reversed with the
    /// rest of the run, so their order inside the glyph is reversed here and the reordering restores it.
    /// </summary>
    internal static string VisualWordText(PdfTextGlyph[] g, Item[] items, int[] ids, int start, int len)
    {
        var sb = new StringBuilder();
        for (int k = 0; k < len; k++)
        {
            ref Item it = ref items[ids[start + k]];
            if (it.Space)
            {
                continue;
            }

            string t = g[it.G].Text;
            if (t.Length > 1 && IsAllRtl(t))
            {
                for (int i = t.Length - 1; i >= 0; i--)
                {
                    if (char.IsLowSurrogate(t[i]) && i > 0 && char.IsHighSurrogate(t[i - 1]))
                    {
                        sb.Append(t[i - 1]).Append(t[i]);
                        i--;
                    }
                    else
                    {
                        sb.Append(t[i]);
                    }
                }
            }
            else
            {
                sb.Append(t);
            }
        }

        return sb.ToString();
    }

    // True when every character with a direction of its own is right to left (marks and neutrals do not count) and there is at least one.
    private static bool IsAllRtl(string t)
    {
        bool any = false;
        for (int i = 0; i < t.Length; i++)
        {
            int cp = char.IsHighSurrogate(t[i]) && i + 1 < t.Length && char.IsLowSurrogate(t[i + 1]) ? char.ConvertToUtf32(t[i], t[i + 1]) : t[i];
            if (cp > 0xFFFF)
            {
                i++;
            }

            BidiClass c = Bidi.GetClass(cp);
            if (Bidi.IsRtl(c))
            {
                any = true;
            }
            else if (c is BidiClass.L or BidiClass.EN or BidiClass.AN)
            {
                return false;
            }
        }

        return any;
    }

    /// <summary>The length <see cref="WordText"/> would have, without building it.</summary>
    private static int WordTextLength(PdfTextGlyph[] g, Item[] items, int[] ids, int start, int len)
    {
        if (len == 1)
        {
            return g[items[ids[start]].G].Text.Length;
        }

        int total = 0;
        for (int k = 0; k < len; k++)
        {
            ref Item it = ref items[ids[start + k]];
            if (!it.Space)
            {
                total += g[it.G].Text.Length;
            }
        }

        return total;
    }

    /// <summary>Writes what <see cref="WordText"/> would return into <paramref name="span"/> and returns its length.</summary>
    private static int WriteWordText(Span<char> span, PdfTextGlyph[] g, Item[] items, int[] ids, int start, int len)
    {
        if (len == 1)
        {
            string one = g[items[ids[start]].G].Text;
            one.CopyTo(span);
            return one.Length;
        }

        int pos = 0;
        for (int k = 0; k < len; k++)
        {
            ref Item it = ref items[ids[start + k]];
            if (it.Space)
            {
                continue;
            }

            string t = g[it.G].Text;
            t.CopyTo(span.Slice(pos));
            pos += t.Length;
        }

        return pos;
    }

    private static PdfTextLine? MakeLine(LayoutWork w, PdfTextGlyph[] g, Item[] items, int[] ids, Frag[] f, int[] bk, int off, int nfr, int para, bool judgeByEnds)
    {
        int total = 0;
        for (int fi = 0; fi < nfr; fi++)
        {
            total += f[bk[off + fi]].Count;
        }

        WordRec[] wr = w.Words.Rent(total);
        int wc = 0;
        for (int fi = 0; fi < nfr; fi++)
        {
            ref Frag fr = ref f[bk[off + fi]];
            int p = fr.Start, end = fr.Start + fr.Count;
            bool first = true;
            while (NextWord(items, ids, ref p, end, fr.SpaceGlyphs, out int ws, out int wl))
            {
                wr[wc++] = new WordRec { Start = ws, Len = wl, Cell = first && fi > 0 };
                first = false;
            }
        }

        if (wc == 0)
        {
            return null;
        }

        wr[0].Cell = true;

        bool anyRtl = false;
        for (int i = 0; i < wc && !anyRtl; i++)
        {
            for (int k = 0; k < wr[i].Len && !anyRtl; k++)
            {
                string t = g[items[ids[wr[i].Start + k]].G].Text;
                anyRtl = t.Length > 0 && MayBeRtl(t);
            }
        }

        // A line with right-to-left letters is reordered by the bidirectional algorithm; so is any line of a right-to-left block, to keep numbers
        // and neutrals where a reader finds them.
        string[]? logical = null;
        int[]? order = null;
        bool[]? cellStart = null;
        bool needBidi = false;
        if (para == 1 || anyRtl)
        {
            string[] visual = new string[wc];
            cellStart = new bool[wc];
            for (int i = 0; i < wc; i++)
            {
                visual[i] = VisualWordText(g, items, ids, wr[i].Start, wr[i].Len);
                cellStart[i] = wr[i].Cell;
            }

            if (judgeByEnds)
            {
                para = LineDirection(visual, para);
            }

            needBidi = para == 1 || anyRtl;
            if (needBidi)
            {
                Reorder(visual, cellStart, para, out logical, out order, out cellStart);
            }
        }

        // With the bidi controls left out, the words' texts are built here (no slices of the line's text), since a word's text no longer equals its glyphs'.
        bool materialized = needBidi;
        if (w.StripBidiControls)
        {
            if (!needBidi)
            {
                logical = new string[wc];
                order = new int[wc];
                cellStart = new bool[wc];
                for (int i = 0; i < wc; i++)
                {
                    logical[i] = WordText(g, items, ids, wr[i].Start, wr[i].Len);
                    order[i] = i;
                    cellStart[i] = wr[i].Cell;
                }

                materialized = true;
            }

            for (int i = 0; i < wc; i++)
            {
                logical![i] = BidiControls.Strip(logical[i]);
            }
        }

        // A result that drops its glyphs keeps each word as a small record; PdfTextLine makes the word objects only if its Words are read.
        bool lazy = !w.KeepWordGlyphs && !materialized;
        PdfTextWord[] outWords = lazy ? [] : new PdfTextWord[wc];
        PdfTextWordRecord[] records = lazy ? new PdfTextWordRecord[wc] : [];
        int ow = 0;
        int[] cells = w.Ints.Rent(wc + 1);
        int[] kept = w.Ints.Rent(wc);
        int cellCount = 0;
        int textPos = 0; // where the next word starts in the line's text (words are separated by one character)
        double ll = double.MaxValue, lb = double.MaxValue, lr = double.MinValue, lt = double.MinValue;
        for (int i = 0; i < wc; i++)
        {
            WordRec rec = materialized ? wr[order![i]] : wr[i];
            string? text = materialized ? logical![i] : null;
            int textLen = materialized ? text!.Length : WordTextLength(g, items, ids, rec.Start, rec.Len);
            if (textLen == 0)
            {
                continue;
            }

            int ng = 0;
            for (int k = 0; k < rec.Len; k++)
            {
                if (!items[ids[rec.Start + k]].Space)
                {
                    ng++;
                }
            }

            // A result that drops its glyphs anyway never needs the indices.
            int[] gi = w.KeepWordGlyphs ? new int[ng] : [];
            ng = 0;
            double wl = double.MaxValue, wbm = double.MaxValue, wr2 = double.MinValue, wt = double.MinValue;
            bool vis = false;
            for (int k = 0; k < rec.Len; k++)
            {
                if (items[ids[rec.Start + k]].Space)
                {
                    continue;
                }

                int gx = items[ids[rec.Start + k]].G;
                if (w.KeepWordGlyphs)
                {
                    gi[ng++] = gx;
                }

                PdfRectangle b = g[gx].Bounds;
                wl = Math.Min(wl, b.Left);
                wbm = Math.Min(wbm, b.Bottom);
                wr2 = Math.Max(wr2, b.Right);
                wt = Math.Max(wt, b.Top);
                vis |= g[gx].IsVisible;
            }

            if (materialized ? cellStart![i] : rec.Cell)
            {
                cells[cellCount++] = ow;
            }

            kept[ow] = materialized ? 0 : i;
            if (lazy)
            {
                records[ow++] = new PdfTextWordRecord(textPos, textLen, new PdfRectangle(wl, wbm, wr2, wt), vis);
            }
            else
            {
                outWords[ow++] = materialized
                    ? new PdfTextWord(text!, new PdfRectangle(wl, wbm, wr2, wt), gi, vis)
                    : new PdfTextWord(textPos, textLen, new PdfRectangle(wl, wbm, wr2, wt), gi, vis);
            }

            textPos += textLen + 1;
            ll = Math.Min(ll, wl);
            lb = Math.Min(lb, wbm);
            lr = Math.Max(lr, wr2);
            lt = Math.Max(lt, wt);
        }

        if (ow == 0)
        {
            return null;
        }

        if (ow != wc)
        {
            if (lazy)
            {
                Array.Resize(ref records, ow);
            }
            else
            {
                Array.Resize(ref outWords, ow);
            }
        }

        bool lead = cellCount == 0 || cells[0] != 0;
        int[] cellStarts = new int[cellCount + (lead ? 1 : 0)];
        Array.Copy(cells, 0, cellStarts, lead ? 1 : 0, cellCount);

        // Words are separated by a space, and a word that starts a cell by a tab.
        int lineLen = textPos - 1;
        string lineText;
        if (materialized)
        {
            lineText = string.Create(lineLen, (outWords, cellStarts), static (span, st) =>
            {
                int pos = 0, ci = 0;
                for (int i = 0; i < st.outWords.Length; i++)
                {
                    if (i > 0)
                    {
                        while (ci < st.cellStarts.Length && st.cellStarts[ci] < i)
                        {
                            ci++;
                        }

                        span[pos++] = ci < st.cellStarts.Length && st.cellStarts[ci] == i ? '\t' : ' ';
                    }

                    string t = st.outWords[i].Text;
                    t.CopyTo(span.Slice(pos));
                    pos += t.Length;
                }
            });
        }
        else
        {
            // The words' texts are slices of this string; they are cut out only when someone asks.
            lineText = string.Create(lineLen, (g, items, ids, wr, kept, count: ow, cellStarts), static (span, st) =>
            {
                int pos = 0, ci = 0;
                for (int i = 0; i < st.count; i++)
                {
                    if (i > 0)
                    {
                        while (ci < st.cellStarts.Length && st.cellStarts[ci] < i)
                        {
                            ci++;
                        }

                        span[pos++] = ci < st.cellStarts.Length && st.cellStarts[ci] == i ? '\t' : ' ';
                    }

                    WordRec rec = st.wr[st.kept[i]];
                    pos += WriteWordText(span.Slice(pos), st.g, st.items, st.ids, rec.Start, rec.Len);
                }
            });
            if (!lazy)
            {
                for (int i = 0; i < ow; i++)
                {
                    outWords[i].SetLine(lineText);
                }
            }
        }

        PdfTextDirection direction = para == 1 ? PdfTextDirection.RightToLeft : PdfTextDirection.LeftToRight;
        bool vertical = g[items[ids[wr[0].Start]].G].IsVertical;
        return lazy
            ? new PdfTextLine(records, new PdfRectangle(ll, lb, lr, lt), direction, vertical, cellStarts, lineText)
            : new PdfTextLine(outWords, new PdfRectangle(ll, lb, lr, lt), direction, vertical, cellStarts, lineText);
    }

    /// <summary>The direction of a word's first letter with a direction of its own: 1 for right to left, 0 for left to right, -1 for none (numbers, punctuation).</summary>
    private static int WordDirection(Item[] items, int[] ids, int start, int len)
    {
        for (int k = 0; k < len; k++)
        {
            int cp = items[ids[start + k]].FirstCp;
            if (cp == 0)
            {
                continue;
            }

            BidiClass c = Bidi.GetClass(cp);
            if (Bidi.IsRtl(c))
            {
                return 1;
            }

            if (c == BidiClass.L)
            {
                return 0;
            }
        }

        return -1;
    }

    /// <summary>
    /// The base direction of a line given in visual order, for a block that gives too little to go by (one line, or as many right-to-left words as left-to-right ones). The text cannot say it:
    /// <c>abc ARABIC def</c> in a left-to-right paragraph and the mirror image of a right-to-left line look the same when both ends are left-to-right,
    /// so the ends are read as a producer would have laid them out. When the first and the last strong letters (left to right on the page) are of the
    /// same kind, that is the direction: a paragraph that starts and ends with the same kind of letter is of that kind far more often than not. When they
    /// differ, or the line has no letters, <paramref name="blockDirection"/> (the letter majority) decides.
    /// </summary>
    private static int LineDirection(string[] visual, int blockDirection)
    {
        int first = -1, last = -1;
        foreach (string s in visual)
        {
            for (int i = 0; i < s.Length; i++)
            {
                int cp = char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]) ? char.ConvertToUtf32(s[i], s[i + 1]) : s[i];
                if (cp > 0xFFFF)
                {
                    i++;
                }

                BidiClass c = Bidi.GetClass(cp);
                int d = c == BidiClass.L ? 0 : Bidi.IsRtl(c) ? 1 : -1;
                if (d >= 0)
                {
                    if (first < 0)
                    {
                        first = d;
                    }

                    last = d;
                }
            }
        }

        return first >= 0 && first == last ? first : blockDirection;
    }

    /// <summary>True when at least <see cref="LayoutParameters.RtlPageShare"/> of the letters of the items are right to left.</summary>
    private static bool IsMostlyRtl(Item[] items, int n)
    {
        int rtl = 0, ltr = 0;
        for (int i = 0; i < n; i++)
        {
            int cp = items[i].FirstCp;
            if (cp < 0x0590)
            {
                // Nothing below Hebrew is right to left; count letters only (ASCII, and Latin and other left-to-right scripts from U+00C0).
                if ((cp >= 'a' && cp <= 'z') || (cp >= 'A' && cp <= 'Z') || (cp >= 0xC0 && cp != 0xD7 && cp != 0xF7))
                {
                    ltr++;
                }

                continue;
            }

            BidiClass c = Bidi.GetClass(cp);
            if (Bidi.IsRtl(c))
            {
                rtl++;
            }
            else if (c == BidiClass.L)
            {
                ltr++;
            }
        }

        return rtl > 0 && rtl >= LayoutParameters.RtlPageShare * (rtl + ltr);
    }

    private static bool MayBeRtl(string t)
    {
        for (int k = 0; k < t.Length; k++)
        {
            char c = t[k];
            if ((c >= '\u0590' && c <= '\u08FF') || (c >= '\uFB1D' && c <= '\uFEFF') || char.IsHighSurrogate(c) || (c >= '\u200E' && c <= '\u200F') || (c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069'))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Puts words that were read in visual order (left to right) into logical order. The visual string is treated as the input of the
    /// bidirectional algorithm and reordered: that inverts the reordering a layout engine applied to produce it.
    /// </summary>
    private static void Reorder(string[] visual, bool[] cellStart, int para, out string[] logical, out int[] order, out bool[] cells)
    {
        int wc = visual.Length;
        List<int> cps = [];
        List<int> owner = [];
        for (int w = 0; w < wc; w++)
        {
            if (w > 0)
            {
                cps.Add(cellStart[w] ? '\t' : ' ');
                owner.Add(-1);
            }

            string s = visual[w];
            for (int i = 0; i < s.Length; i++)
            {
                int cp = char.ConvertToUtf32(s, i);
                if (cp > 0xFFFF)
                {
                    i++;
                }

                cps.Add(cp);
                owner.Add(w);
            }
        }

        int[] arr = cps.ToArray();
        byte[] levels = new byte[arr.Length];
        bool[] force = new bool[arr.Length];
        Bidi.ResolveLevels(arr, para, levels, Bidi.FindInvertedBrackets(arr, force) ? force : default);
        Bidi.KeepRemoved(levels, para);
        int[] vis = new int[arr.Length];
        int m = Bidi.VisualOrder(levels, vis);

        StringBuilder?[] sbs = new StringBuilder?[wc];
        List<int> wordOrder = [];
        bool[] cellNext = new bool[wc];
        bool pendingTab = false;
        for (int p = 0; p < m; p++)
        {
            int ci = vis[p];
            int w = owner[ci];
            if (w < 0)
            {
                pendingTab |= arr[ci] == '\t';
                continue;
            }

            if (sbs[w] is null)
            {
                sbs[w] = new StringBuilder();
                wordOrder.Add(w);
                cellNext[w] = pendingTab;
            }

            pendingTab = false;
            sbs[w]!.Append(char.ConvertFromUtf32(arr[ci]));
        }

        logical = new string[wc];
        order = new int[wc];
        cells = new bool[wc];
        int o = 0;
        foreach (int w in wordOrder)
        {
            logical[o] = sbs[w]!.ToString();
            order[o] = w;
            cells[o] = cellNext[w];
            o++;
        }

        for (; o < wc; o++)
        {
            logical[o] = "";
        }

        if (wc > 0)
        {
            cells[0] = true;
        }
    }
}

/// <summary>The explicit directional formatting characters (<see cref="PdfTextOptions.RemoveBidiControls"/>).</summary>
internal static class BidiControls
{
    internal static bool Is(char c) => c is >= '‪' and <= '‮' or >= '⁦' and <= '⁩' or '‎' or '‏' or '؜';

    /// <summary>The text without its directional formatting characters; the same instance when it has none.</summary>
    internal static string Strip(string s)
    {
        int i = 0;
        while (i < s.Length && !Is(s[i]))
        {
            i++;
        }

        if (i == s.Length)
        {
            return s;
        }

        var sb = new StringBuilder(s.Length);
        sb.Append(s, 0, i);
        for (; i < s.Length; i++)
        {
            if (!Is(s[i]))
            {
                sb.Append(s[i]);
            }
        }

        return sb.ToString();
    }
}

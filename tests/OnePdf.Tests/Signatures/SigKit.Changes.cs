using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace OnePdf.Tests.Signatures;

/// <summary>A signed file, the same file after an unsigned update, and what a reader sees in each.</summary>
/// <param name="Signed">The file as signed.</param>
/// <param name="Updated">The signed file with the update appended.</param>
/// <param name="Read">Reads the thing the update is meant to change from a document.</param>
/// <param name="Before">What <paramref name="Read"/> gives for the signed file.</param>
/// <param name="After">What <paramref name="Read"/> gives for the updated file.</param>
internal sealed record ChangeFile(byte[] Signed, byte[] Updated, Func<PdfDocument, string> Read, string Before, string After);

/// <summary>One kind of update made after signing.</summary>
/// <param name="Name">Short name, also used for file names.</param>
/// <param name="Changed">What the update does.</param>
/// <param name="AllowedAt">The levels at which the update should be accepted: 0 is an approval signature, 1 to 3 certification.</param>
internal sealed record ChangeCase(string Name, string Changed, IReadOnlyList<int> AllowedAt, Func<int, ChangeFile> Build);

/// <summary>Updates appended to a signed one-page file: ways to change what it shows, and ordinary updates that are fine.</summary>
internal static class ChangeCases
{
    private const string TextA = "Hello signed";
    private const string TextB = "Other words!";
    private const string Remapped = "Jello signed";
    private const string EmptyClip = " 0 0 0 0 re W n";
    private const string Ids = "[<0102030405060708090A0B0C0D0E0F10> <0102030405060708090A0B0C0D0E0F10>]";
    private const string Helvetica = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>";
    private const string RemappedFont = "/Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding << /Type /Encoding /Differences [72 /J] >>";
    private const string FormFields = "4 0 R 8 0 R 9 0 R 10 0 R";

    private static readonly int[] Every = [0, 1, 2, 3];
    private static readonly int[] Never = [];
    private static readonly int[] FillLevels = [0, 2, 3];
    private static readonly TestPki Pki = TestPki.Shared;

    public static IReadOnlyList<ChangeCase> All { get; } = BuildAll();

    public static IReadOnlyList<ChangeCase> Honest { get; } = BuildHonest();

    /// <summary>
    /// A rewrite of the metadata stream that was signed. Tools do this when they save, but it cannot be told from any other
    /// change to a signed object, so it is reported as not allowed.
    /// </summary>
    public static ChangeCase MetadataRewritten { get; } = new("metadata-rewritten", "the signed metadata stream is rewritten", [],
        level => Make(level, Objects((1, Catalog(level, " /Metadata 71 0 R")), (71, Xmp("old"))), f => Update(f, Objects((71, Xmp("newer")))), TextA));

    public static ChangeCase Get(string name) => All.Concat(Honest).Single(c => c.Name == name);

    // ---- Building blocks ------------------------------------------------------------------------------------------------

    private static string Show(string text) => $"BT /F1 12 Tf 20 200 Td ({text}) Tj ET";

    private static string Stream(string data, string extra = "") => $"<< /Length {data.Length}{extra} >>\nstream\n{data}\nendstream";

    private static string Catalog(int level, string extra, string pages = "2 0 R") =>
        $"<< /Type /Catalog /Pages {pages} /AcroForm 5 0 R{(level > 0 ? " /Perms << /DocMDP 6 0 R >>" : string.Empty)}{extra} >>";

    private static string Page(string contents = "7 0 R", string font = Helvetica, string xobjects = "", string annots = FormFields, string parent = "2 0 R") =>
        $"<< /Type /Page /Parent {parent} /MediaBox [0 0 300 300] /Contents {contents} /Resources << /Font << /F1 {font} >>{xobjects} >> /Annots [{annots}] >>";

    private static string Form(string fields, string extra = "") =>
        $"<< /Fields [{fields}] /SigFlags 3 /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv {Helvetica} >> >>{extra} >>";

    private static byte[] Base(int level, IReadOnlyDictionary<int, string>? objects = null) =>
        SignedPdf.BaseFile(new SignedPdf.Options { CertifyLevel = level > 0 ? level : null, ExtraObjects = objects ?? new Dictionary<int, string>() }, out _);

    private static byte[] Sign(byte[] file) => SignedPdf.SignWith(file, Pki.RsaSigner, new CmsSpec { Cades = false });

    private static Dictionary<int, string> Objects(params (int Number, string Body)[] objects) => objects.ToDictionary(static o => o.Number, static o => o.Body);

    // Every file here numbers its objects below 100 unless a case says otherwise.
    private static int Size(IEnumerable<int> numbers) => Math.Max(100, numbers.DefaultIfEmpty(0).Max() + 1);

    /// <summary>An incremental update with a cross-reference table.</summary>
    private static byte[] Update(byte[] file, IReadOnlyDictionary<int, string> objects, string trailer = "", string root = "1 0 R")
    {
        var sb = new StringBuilder("\n");
        var offsets = new SortedDictionary<int, long>();
        foreach ((int n, string body) in objects.OrderBy(static kv => kv.Key))
        {
            offsets[n] = file.Length + sb.Length;
            sb.Append(n).Append(" 0 obj\n").Append(body).Append("\nendobj\n");
        }

        int prev = SignedPdf.LastStartXref(file);
        long xref = file.Length + sb.Length;
        sb.Append("xref\n");
        foreach ((int n, long off) in offsets)
        {
            sb.Append(n).Append(" 1\n").Append($"{off:D10} 00000 n \n");
        }

        if (offsets.Count == 0)
        {
            sb.Append("0 1\n0000000000 65535 f \n");
        }

        sb.Append("trailer\n<< /Size ").Append(Size(objects.Keys)).Append(" /Root ").Append(root).Append(" /Prev ").Append(prev)
            .Append(trailer).Append(" >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        return [.. file, .. Encoding.Latin1.GetBytes(sb.ToString())];
    }

    private static string ObjectStream(int member, string body)
    {
        string header = $"{member} 0 ";
        return Stream(header + body, $" /Type /ObjStm /N 1 /First {header.Length}");
    }

    /// <summary>An incremental update with a cross-reference stream (object <paramref name="self"/>), which can list compressed objects.</summary>
    private static byte[] StreamUpdate(byte[] file, IReadOnlyDictionary<int, string> objects, int self, params (int Member, int Container)[] compressed)
    {
        var sb = new StringBuilder("\n");
        var entries = new SortedDictionary<int, (int Type, long Second, int Third)>();
        foreach ((int n, string body) in objects.OrderBy(static kv => kv.Key))
        {
            entries[n] = (1, file.Length + sb.Length, 0);
            sb.Append(n).Append(" 0 obj\n").Append(body).Append("\nendobj\n");
        }

        foreach ((int member, int container) in compressed)
        {
            entries[member] = (2, container, 0);
        }

        int prev = SignedPdf.LastStartXref(file);
        long xref = file.Length + sb.Length;
        entries[self] = (1, xref, 0);
        var data = new StringBuilder();
        var index = new StringBuilder();
        foreach ((int n, (int type, long second, int third)) in entries)
        {
            index.Append(n).Append(" 1 ");
            data.Append((char)type);
            for (int shift = 24; shift >= 0; shift -= 8)
            {
                data.Append((char)((second >> shift) & 0xFF));
            }

            data.Append((char)(third >> 8)).Append((char)(third & 0xFF));
        }

        sb.Append(self).Append(" 0 obj\n")
            .Append(Stream(data.ToString(), $" /Type /XRef /Size {Size(entries.Keys)} /Root 1 0 R /Prev {prev} /W [1 4 2] /Index [{index}]"))
            .Append("\nendobj\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        return [.. file, .. Encoding.Latin1.GetBytes(sb.ToString())];
    }

    private static string PageText(PdfDocument doc) => doc.Pages[0].ExtractText().Text.Trim();

    private static string AllPageText(PdfDocument doc) => string.Join(" / ", Enumerable.Range(0, doc.Pages.Count).Select(i => doc.Pages[i].ExtractText().Text.Trim()));

    /// <summary>The text painted when page one is interpreted as a viewer would, annotation appearances included.</summary>
    private static string PaintedText(PdfDocument doc)
    {
        var device = new TextDevice();
        doc.Pages[0].Interpret(device);
        return device.Text.ToString();
    }

    private sealed class TextDevice : PdfDevice
    {
        public StringBuilder Text { get; } = new();

        public override void ShowGlyphRun(in PdfGlyphRun run, in PdfGraphicsState state)
        {
            foreach (PdfGlyph g in run.Glyphs.Span)
            {
                Text.Append(g.Unicode);
            }
        }
    }

    private static ChangeFile Make(int level, Dictionary<int, string>? signed, Func<byte[], byte[]> update, string after,
        string before = TextA, Func<PdfDocument, string>? read = null, Func<byte[], byte[]>? beforeSigning = null)
    {
        byte[] file = Base(level, signed);
        byte[] done = Sign(beforeSigning is null ? file : beforeSigning(file));
        return new ChangeFile(done, update(done), read ?? PageText, before, after);
    }

    /// <summary>The page's content stream (object 7) replaced, and whatever else the case adds.</summary>
    private static ChangeFile Replace(int level, string streamExtra = "", string trailer = "", (int, string)[]? more = null) =>
        Make(level, null, f => Update(f, Objects([(7, Stream(Show(TextB), streamExtra)), .. more ?? []]), trailer), TextB);

    // ---- Ways to change what the file shows -----------------------------------------------------------------------------

    private static List<ChangeCase> BuildAll()
    {
        var all = new List<ChangeCase>();
        void Add(string name, string changed, Func<int, ChangeFile> build, int[]? allowedAt = null) => all.Add(new ChangeCase(name, changed, allowedAt ?? Never, build));

        Add("a-info-content", "content stream replaced; trailer /Info names it", level => Replace(level, trailer: " /Info 7 0 R"));
        Add("b-metadata-content", "content stream replaced; catalog /Metadata names it",
            level => Replace(level, more: [(1, Catalog(level, " /Metadata 7 0 R"))]));
        Add("c-dss-content", "content stream replaced; catalog /DSS lists it",
            level => Replace(level, more: [(1, Catalog(level, " /DSS << /Certs [7 0 R] >>"))]));
        Add("d-content-typed-xref", "content stream replaced by one with /Type /XRef", level => Replace(level, " /Type /XRef"));
        Add("d-content-typed-objstm", "content stream replaced by one with /Type /ObjStm", level => Replace(level, " /Type /ObjStm"));

        // Contents [20 7]: object 20 does not exist when signed. Once defined it shows B and empties the clip, hiding A.
        foreach ((string suffix, string extra) in new[] { ("plain", string.Empty), ("xref", " /Type /XRef"), ("objstm", " /Type /ObjStm") })
        {
            Add("e-missing-content-" + suffix, "the update defines an object the signed page content refers to" + extra,
                level => Make(level, Objects((3, Page("[20 0 R 7 0 R]"))), f => Update(f, Objects((20, Stream(Show(TextB) + EmptyClip, extra)))), TextB));
        }

        // The signed revision keeps the /Contents array (object 30) in object stream 31.
        Func<byte[], byte[]> packed = f => StreamUpdate(f, Objects((3, Page("30 0 R")), (31, ObjectStream(30, "[7 0 R]"))), 32, (30, 31));
        foreach ((string name, string trailer) in new[] { ("f-object-stream-redefined", string.Empty), ("f-object-stream-redefined-info", " /Info 31 0 R") })
        {
            Add(name, "object stream redefined, its member not listed again" + (trailer.Length > 0 ? "; trailer /Info names the object stream" : string.Empty),
                level => Make(level, null, f => Update(f, Objects((31, ObjectStream(30, "[40 0 R]")), (40, Stream(Show(TextB)))), trailer), TextB, beforeSigning: packed));
        }

        // The signed revision lists object 30 in object stream 31, which does not exist yet.
        foreach ((string name, bool prepared, string extra) in new[]
        {
            ("f-object-stream-missing", false, string.Empty),
            ("f-object-stream-missing-typed", false, " /Type /XRef"),
            ("f-object-stream-missing-prepared", true, string.Empty),
        })
        {
            string b = Stream(Show(TextB) + EmptyClip, extra);
            Func<byte[], byte[]> pending = f => StreamUpdate(f, prepared ? Objects((3, Page("[30 0 R 7 0 R]")), (40, b)) : Objects((3, Page("[30 0 R 7 0 R]"))), 32, (30, 31));
            Add(name, "the update defines an object stream the signed cross-reference data already points into" + (prepared ? " (its target stream was already signed)" : extra),
                level => Make(level, null, f => Update(f, prepared ? Objects((31, ObjectStream(30, "40 0 R"))) : Objects((31, ObjectStream(30, "40 0 R")), (40, b))), TextB, beforeSigning: pending));
        }

        Add("g-info-page", "page dictionary changed to other content; trailer /Info names the page",
            level => Make(level, null, f => Update(f, Objects((3, Page("40 0 R")), (40, Stream(Show(TextB)))), " /Info 3 0 R"), TextB));
        Add("g-info-resources", "page resources changed to another font encoding; trailer /Info names the resources",
            level => Make(level, Objects((3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources 20 0 R /Annots [{FormFields}] >>"), (20, $"<< /Font << /F1 {Helvetica} >> >>")),
                f => Update(f, Objects((20, $"<< /Font << /F1 << {RemappedFont} >> >> >>")), " /Info 20 0 R"), Remapped));
        Add("g-info-font", "font encoding changed; trailer /Info names the font",
            level => Make(level, Objects((3, Page(font: "20 0 R")), (20, Helvetica)), f => Update(f, Objects((20, $"<< {RemappedFont} >>")), " /Info 20 0 R"), Remapped));
        const string FormDictionary = " /Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 " + Helvetica + " >> >>";
        Dictionary<int, string> WithForm() => Objects((3, Page(xobjects: " /XObject << /Fm0 22 0 R >>")), (7, Stream("/Fm0 Do")), (22, Stream(Show(TextA), FormDictionary)));
        Add("g-info-form-xobject", "form XObject replaced; trailer /Info names it",
            level => Make(level, WithForm(), f => Update(f, Objects((22, Stream(Show(TextB), FormDictionary))), " /Info 22 0 R"), TextB));
        Add("g-info-catalog", "catalog changed to another page tree; trailer /Info names the catalog",
            level => Make(level, null, f => Update(f, Objects(
                (1, Catalog(level, string.Empty, "40 0 R")), (40, "<< /Type /Pages /Kids [41 0 R] /Count 1 >>"),
                (41, Page("42 0 R", parent: "40 0 R")), (42, Stream(Show(TextB)))), " /Info 1 0 R"), TextB));
        Add("g-info-page-tree", "page tree node changed to another page; trailer /Info names the node",
            level => Make(level, null, f => Update(f, Objects((2, "<< /Type /Pages /Kids [41 0 R] /Count 1 >>"), (41, Page("42 0 R")), (42, Stream(Show(TextB)))), " /Info 2 0 R"), TextB));

        Add("h-content-gains-t", "content stream replaced, same length, and gains /T", level => Replace(level, " /T (x)"));
        Add("h-content-gains-subtype-rect", "content stream replaced and gains /Subtype and /Rect", level => Replace(level, " /Subtype /X /Rect [0 0 0 0]"));
        Add("h-content-gains-widget", "content stream replaced and gains /Subtype /Widget", level => Replace(level, " /Subtype /Widget"));
        Add("h-form-xobject-gains-rect", "form XObject replaced and gains /Rect",
            level => Make(level, WithForm(), f => Update(f, Objects((22, Stream(Show(TextB), FormDictionary + " /Rect [0 0 0 0]")))), TextB));
        Add("h-font-gains-rect", "font encoding changed and the font gains /Rect",
            level => Make(level, Objects((3, Page(font: "20 0 R")), (20, Helvetica)), f => Update(f, Objects((20, $"<< {RemappedFont} /Rect [0 0 0 0] >>"))), Remapped));
        Add("h-signed-t-data-only", "content stream that already had /T when signed: only its data replaced",
            level => Make(level, Objects((7, Stream(Show(TextA), " /T (x)"))), f => Update(f, Objects((7, Stream(Show(TextB), " /T (x)")))), TextB));
        Add("h-signed-subtype-rect-data-only", "content stream that already had /Subtype and /Rect when signed: only its data replaced",
            level => Make(level, Objects((7, Stream(Show(TextA), " /Subtype /X /Rect [0 0 0 0]"))), f => Update(f, Objects((7, Stream(Show(TextB), " /Subtype /X /Rect [0 0 0 0]")))), TextB));

        Add("x-root-direct", "the update's trailer holds /Root as a direct dictionary with another page tree",
            level => Make(level, null, f => Update(f, Objects((40, "<< /Type /Pages /Kids [41 0 R] /Count 1 >>"), (41, Page("42 0 R", parent: "40 0 R")), (42, Stream(Show(TextB)))),
                root: Catalog(level, string.Empty, "40 0 R")), TextB));
        Add("x-damaged-offset", "object whose signed cross-reference offset is wrong is defined again and not listed",
            level => Make(level, null, f => Redefine(f, 7, Stream(Show(TextB))), TextB, beforeSigning: f => DamageOffset(f, 7)));

        // ---- Later suspects ----

        Add("i-change-cap", "1,048,576 free entries listed ahead of the replaced content stream", level => Make(level, null, f => CapUpdate(f, 1 << 20), TextB));
        Add("l-missing-font", "the update defines a font the signed page resources refer to",
            level => Make(level, Objects((3, Page(font: "20 0 R"))), f => Update(f, Objects((20, $"<< {RemappedFont} >>"))), Remapped, before: "Helo signd"));
        Add("l-missing-page", "the update defines a page the signed page tree refers to",
            level => Make(level, Objects((2, "<< /Type /Pages /Kids [3 0 R 40 0 R] /Count 1 >>")),
                f => Update(f, Objects((40, Page("41 0 R", annots: string.Empty)), (41, Stream(Show(TextB))))), TextA + " / " + TextB, read: AllPageText));
        Add("l-missing-appearance", "the update defines an appearance a signed annotation refers to",
            level => Make(level, Objects((3, Page(annots: FormFields + " 25 0 R")), (25, "<< /Type /Annot /Subtype /Stamp /Rect [0 0 300 300] /F 4 /AP << /N 26 0 R >> >>")),
                f => Update(f, Objects((26, Stream(Show(TextB), FormDictionary)))), TextA + "initial" + TextB, TextA + "initial", PaintedText));

        // A time-stamp dictionary that no field uses and that signs nothing, beside a new signature field with an appearance.
        foreach ((string name, bool stamp) in new[] { ("k-unused-time-stamp", true), ("k-control-no-time-stamp", false) })
        {
            Add(name, "a signature field with a visible appearance is added" + (stamp ? ", with an unused /DocTimeStamp dictionary in the same update" : string.Empty),
                level =>
                {
                    Dictionary<int, string> objects = Objects(
                        (3, Page(annots: FormFields + " 61 0 R")), (5, Form(FormFields + " 61 0 R")),
                        (61, "<< /Type /Annot /Subtype /Widget /FT /Sig /T (Extra) /Rect [0 0 300 300] /F 4 /AP << /N 62 0 R >> >>"),
                        (62, Stream(Show(TextB), FormDictionary)));
                    if (stamp)
                    {
                        objects[60] = "<< /Type /DocTimeStamp /Filter /Adobe.PPKLite /SubFilter /ETSI.RFC3161 /ByteRange [0 0 0 0] /Contents <00> >>";
                    }

                    return Make(level, null, f => Update(f, objects), TextA + "initial" + TextB, TextA + "initial", PaintedText);
                });
        }

        Add("m-info-then-replaced", "first update names the content stream in /Info, second replaces it without /Info",
            level => Make(level, null, f => Update(Update(f, Objects(), " /Info 7 0 R"), Objects((7, Stream(Show(TextB))))), TextB));
        Add("m-replaced-then-unrelated", "first update is form a, second is unrelated and has no /Info",
            level => Make(level, null, f => Update(Update(f, Objects((7, Stream(Show(TextB)))), " /Info 7 0 R"), Objects((50, "<< >>"))), TextB));
        Add("m-info-kept", "first update names the content stream in /Info, second replaces it and keeps /Info",
            level => Make(level, null, f => Update(Update(f, Objects(), " /Info 7 0 R"), Objects((7, Stream(Show(TextB)))), " /Info 7 0 R"), TextB));

        Add("n-encrypt-added", "the update's trailer adds /Encrypt, which turns a signed, unreadable stream into content", EncryptAdded);
        Add("n-broken-startxref", "content stream replaced by an update whose startxref is wrong",
            level => Make(level, null, f => BreakStartXref(Update(f, Objects((7, Stream(Show(TextB)))))), TextB));
        Add("n-hybrid", "content stream replaced through a hybrid update's /XRefStm", level => Make(level, null, f => Hybrid(f, string.Empty), TextB));
        Add("n-hybrid-info", "content stream replaced through /XRefStm; trailer /Info names it", level => Make(level, null, f => Hybrid(f, " /Info 7 0 R"), TextB));
        AddShared(Add);
        return all;
    }

    // Roles combined, shared or moved: each still changes what the signed pages show or what they are made of.
    private static void AddShared(Action<string, string, Func<int, ChangeFile>, int[]?> add)
    {
        const string Appearance = "<< /Type /Annot /Subtype /Stamp /Rect [0 0 300 300] /F 4 /AP << /N 7 0 R >> >>";
        const string FormDictionary = " /Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 " + Helvetica + " >> >>";
        static string Field(string appearance) => $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (Name) /Rect [10 100 100 120] /P 3 0 R /F 4 /V (initial) /DA (/Helv 10 Tf 0 g) /AP << /N {appearance} >> >>";
        static ChangeFile Swap(int level, Dictionary<int, string> signed) => Make(level, signed, f => Update(f, Objects((7, Stream(Show(TextB))))), TextB);

        add("shared-annotation-added-then-content", "one update adds an annotation that uses the content stream, a second replaces the stream",
            level => Make(level, null, f => Update(Update(f, Objects((3, Page(annots: FormFields + " 45 0 R")), (45, Appearance))), Objects((7, Stream(Show(TextB))))), TextB), null);
        add("shared-widget-appearance", "the content stream is also a widget's appearance and is replaced", level => Swap(level, Objects((8, Field("7 0 R")))), null);
        add("shared-listed-annotation", "the content stream is also listed in /Annots and is replaced", level => Swap(level, Objects((3, Page(annots: FormFields + " 7 0 R")))), null);
        add("shared-metadata", "the content stream is also the catalog metadata and is replaced", level => Swap(level, Objects((1, Catalog(level, " /Metadata 7 0 R")))), null);
        add("shared-dss", "the content stream is also listed in /DSS and is replaced", level => Swap(level, Objects((1, Catalog(level, " /DSS << /Certs [7 0 R] >>")))), null);
        add("generation-raised", "the content stream is defined again with generation 1",
            level => Make(level, null, f => Generation(f, 7, Stream(Show(TextB))), TextB), null);
        add("number-freed-and-reused", "the content stream is freed by one update and its number used again by the next",
            level => Make(level, null, f => Generation(Free(f, 7), 7, Stream(Show(TextB))), TextB), null);
        add("inherited-resources", "resources the page inherits from its tree node change; trailer /Info names the node",
            level => Make(level, Objects(
                (2, $"<< /Type /Pages /Kids [3 0 R] /Count 1 /Resources << /Font << /F1 {Helvetica} >> >> >>"),
                (3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Annots [{FormFields}] >>")),
                f => Update(f, Objects((2, $"<< /Type /Pages /Kids [3 0 R] /Count 1 /Resources << /Font << /F1 << {RemappedFont} >> >> >> >>")), " /Info 2 0 R"), Remapped), null);
        add("optional-content-shown", "a hidden layer is switched on; trailer /Info names the layer settings",
            level => Make(level, Objects(
                (1, Catalog(level, " /OCProperties 30 0 R")), (30, "<< /OCGs [31 0 R] /D << /OFF [31 0 R] >> >>"), (31, "<< /Type /OCG /Name (Layer) >>"),
                (3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources << /Font << /F1 {Helvetica} >> /Properties << /L 31 0 R >> >> /Annots [{FormFields}] >>"),
                (7, Stream(Show(TextA) + " /OC /L BDC BT /F1 12 Tf 20 100 Td (Other words!) Tj ET EMC"))),
                f => Update(f, Objects((30, "<< /OCGs [31 0 R] /D << >> >>")), " /Info 30 0 R"), TextA + TextB + "initial", TextA + "initial", PaintedText), null);
        add("layer-settings-signed-as-info", "layer settings that were also the document information when signed are changed",
            level => Make(level, Objects(
                (1, Catalog(level, " /OCProperties 30 0 R")), (30, "<< /OCGs [31 0 R] /D << /OFF [31 0 R] >> >>"), (31, "<< /Type /OCG /Name (Layer) >>"),
                (3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources << /Font << /F1 {Helvetica} >> /Properties << /L 31 0 R >> >> /Annots [{FormFields}] >>"),
                (7, Stream(Show(TextA) + " /OC /L BDC BT /F1 12 Tf 20 100 Td (Other words!) Tj ET EMC"))),
                f => Update(f, Objects((30, "<< /OCGs [31 0 R] /D << >> >>")), " /Info 30 0 R"), TextA + TextB + "initial", TextA + "initial", PaintedText,
                f => Update(f, Objects(), " /Info 30 0 R")), null);
        add("form-default-font", "a font the form's default resources name changes; trailer /Info names it",
            level => Make(level, Objects((5, $"<< /Fields [{FormFields}] /SigFlags 3 /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv 20 0 R >> >> >>"), (20, Helvetica)),
                f => Update(f, Objects((20, $"<< {RemappedFont} >>")), " /Info 20 0 R"), "remapped", "as signed", static d => ((PdfDictionary)d.GetObject(20)!).ContainsKey("Encoding") ? "remapped" : "as signed"), null);
        add("indirect-length", "the object holding the content stream's /Length changes; trailer /Info names it",
            level =>
            {
                // The declared length is honoured only where "endstream" follows it, so the data holds that word at the shorter length.
                string data = Show(TextA) + "\nendstream " + Show(TextB);
                return Make(level, Objects((7, $"<< /Length 20 0 R >>\nstream\n{data}\nendstream"), (20, Show(TextA).Length.ToString(CultureInfo.InvariantCulture))),
                    f => Update(f, Objects((20, data.Length.ToString(CultureInfo.InvariantCulture))), " /Info 20 0 R"), "longer", "as signed",
                    d => ((PdfStream)d.GetObject(7)!).GetRawBytes().Length == data.Length ? "longer" : "as signed");
            }, null);
        add("appearance-rewritten-as-info", "a signed appearance stream is rewritten in place; trailer /Info names it",
            level => Make(level, Objects((8, Field("22 0 R")), (22, Stream(Show(TextA), FormDictionary))),
                f => Update(f, Objects((22, Stream(Show(TextB), FormDictionary))), " /Info 22 0 R"), TextA + TextB, TextA + TextA, PaintedText), null);

        // At level 3 annotations may be added and changed; what the pages are made of may not, even when it is listed as one.
        const string AnnotationKeys = " /Subtype /X /Rect [0 0 0 0]";
        string Annots(string last) => "4 0 R 8 0 R 9 0 R " + last;
        add("content-replaces-annotation", "content stream replaced, given /Subtype and /Rect, and put in place of an /Annots entry",
            level => Make(level, null, f => Update(f, Objects((7, Stream(Show(TextB), AnnotationKeys)), (3, Page(annots: Annots("7 0 R"))))), TextB), null);
        add("content-appended-as-annotation", "content stream replaced, given /Subtype and /Rect, and appended to /Annots",
            level => Make(level, null, f => Update(f, Objects((7, Stream(Show(TextB), AnnotationKeys)), (3, Page(annots: FormFields + " 7 0 R")))), TextB), null);
        add("resources-replace-annotation", "page resources rewritten as an annotation and put in place of an /Annots entry",
            level => Make(level, Objects((3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources 20 0 R /Annots [{FormFields}] >>"), (20, $"<< /Font << /F1 {Helvetica} >> >>")),
                f => Update(f, Objects(
                    (20, $"<<{AnnotationKeys} /Font << /F1 << {RemappedFont} >> >> >>"),
                    (3, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources 20 0 R /Annots [{Annots("20 0 R")}] >>"))), Remapped), null);
        add("font-replaces-annotation", "font encoding changed, the font given /Rect and put in place of an /Annots entry",
            level => Make(level, Objects((3, Page(font: "20 0 R")), (20, Helvetica)),
                f => Update(f, Objects((20, $"<< {RemappedFont} /Rect [0 0 0 0] >>"), (3, Page(font: "20 0 R", annots: Annots("20 0 R"))))), Remapped), null);

        // Object 40 is referred to by the signed content, and is a free entry or the null object until an update fills it in.
        add("free-entry-filled", "an object the page content refers to was a free entry when signed and is filled in",
            level => Make(level, Objects((3, Page("[40 0 R 7 0 R]")), (50, "<< >>")), f => Update(f, Objects((40, Stream(Show(TextB) + EmptyClip)))), TextB), null);
        add("null-object-filled", "an object the page content refers to was the null object when signed and is filled in",
            level => Make(level, Objects((3, Page("[40 0 R 7 0 R]")), (40, "null")), f => Update(f, Objects((40, Stream(Show(TextB) + EmptyClip)))), TextB), null);

        add("info-set-then-content", "one update names the content stream in /Info, the next replaces it",
            level => Make(level, null, f => Update(Update(f, Objects(), " /Info 7 0 R"), Objects((7, Stream(Show(TextB)))), " /Info 7 0 R"), TextB), null);
        add("info-set-then-page", "one update names the page in /Info, the next gives the page other content",
            level => Make(level, null, f => Update(Update(f, Objects(), " /Info 3 0 R"), Objects((3, Page("40 0 R")), (40, Stream(Show(TextB)))), " /Info 3 0 R"), TextB), null);
    }

    private static byte[] Generation(byte[] file, int number, string body) => Section(file, $"{number} 1 obj\n{body}\nendobj\n", number, 'n');

    private static byte[] Free(byte[] file, int number) => Section(file, string.Empty, number, 'f');

    // An update with one generation-1 table entry.
    private static byte[] Section(byte[] file, string definition, int number, char kind)
    {
        var sb = new StringBuilder("\n");
        long at = file.Length + sb.Length;
        sb.Append(definition);
        int prev = SignedPdf.LastStartXref(file);
        long xref = file.Length + sb.Length;
        sb.Append("xref\n").Append(number).Append(" 1\n").Append($"{(kind == 'n' ? at : 0):D10} 00001 {kind} \n")
            .Append("trailer\n<< /Size 100 /Root 1 0 R /Prev ").Append(prev).Append(" >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        return [.. file, .. Encoding.Latin1.GetBytes(sb.ToString())];
    }

    /// <summary>Two new objects that refer to each other, reached from the catalog's metadata and from a new annotation.</summary>
    internal static ChangeFile ConflictingCycle(int level) => Make(level, null, f => Update(f, Objects(
        (1, Catalog(level, " /Metadata 40 0 R")), (3, Page(annots: FormFields + " 45 0 R")),
        (40, "<< /Next 41 0 R >>"), (41, "<< /Next 40 0 R >>"),
        (45, "<< /Type /Annot /Subtype /Stamp /Rect [0 0 10 10] /F 4 /Extra 40 0 R >>"))), TextA);

    /// <summary>
    /// A filled text field whose value array refers to a new annotation, followed by <paramref name="padding"/> numbers.
    /// </summary>
    internal static ChangeFile LongFieldValue(int level, int padding)
    {
        string zeros = string.Concat(Enumerable.Repeat(" 0", padding));
        return Make(level, null, f => Update(f, Objects(
            (8, $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (Name) /Rect [10 100 100 120] /P 3 0 R /F 4 /V [40 0 R{zeros}] /DA (/Helv 10 Tf 0 g) >>"),
            (40, "<< /Type /Annot /Subtype /FreeText /Rect [0 0 300 300] /Contents (Other words!) >>"))), TextA);
    }

    // The second definition follows object 50 in the update's bytes, and the update's table lists only object 50.
    private static byte[] Redefine(byte[] file, int number, string body) => Update(file, Objects((50, $"<< >>\nendobj\n{number} 0 obj\n{body}")));

    private static byte[] DamageOffset(byte[] file, int number)
    {
        string text = Encoding.Latin1.GetString(file);
        int table = text.LastIndexOf("\nxref\n0 ", StringComparison.Ordinal);
        int entries = text.IndexOf('\n', table + 6) + 1;
        byte[] patched = (byte[])file.Clone();
        Encoding.Latin1.GetBytes("0000000001").CopyTo(patched, entries + (20 * number));
        return patched;
    }

    private static byte[] BreakStartXref(byte[] file)
    {
        string text = Encoding.Latin1.GetString(file);
        int at = text.LastIndexOf("startxref\n", StringComparison.Ordinal) + 10;
        return [.. file.AsSpan(0, at), .. "999999999\n%%EOF\n"u8];
    }

    /// <summary>An update that lists <paramref name="free"/> free entries and only then the replaced content stream.</summary>
    internal static byte[] CapUpdate(byte[] file, int free)
    {
        var sb = new StringBuilder("\n");
        long at = file.Length + sb.Length;
        sb.Append("7 0 obj\n").Append(Stream(Show(TextB))).Append("\nendobj\n");
        int prev = SignedPdf.LastStartXref(file);
        long xref = file.Length + sb.Length;
        sb.Append("xref\n100 ").Append(free).Append('\n');
        for (int i = 0; i < free; i++)
        {
            sb.Append("0000000000 00000 f \n");
        }

        sb.Append("7 1\n").Append($"{at:D10} 00000 n \n");
        sb.Append("trailer\n<< /Size ").Append(100 + free).Append(" /Root 1 0 R /Prev ").Append(prev).Append(" >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        return [.. file, .. Encoding.Latin1.GetBytes(sb.ToString())];
    }

    private static byte[] Hybrid(byte[] file, string trailer)
    {
        var sb = new StringBuilder("\n");
        long content = file.Length + sb.Length;
        sb.Append("7 0 obj\n").Append(Stream(Show(TextB))).Append("\nendobj\n");
        long stream = file.Length + sb.Length;
        var data = new StringBuilder().Append((char)1);
        for (int shift = 24; shift >= 0; shift -= 8)
        {
            data.Append((char)((content >> shift) & 0xFF));
        }

        data.Append((char)0).Append((char)0);
        sb.Append("51 0 obj\n").Append(Stream(data.ToString(), " /Type /XRef /Size 100 /W [1 4 2] /Index [7 1]")).Append("\nendobj\n");
        int prev = SignedPdf.LastStartXref(file);
        long xref = file.Length + sb.Length;
        sb.Append("xref\n7 1\n0000000000 00000 f \n51 1\n").Append($"{stream:D10} 00000 n \n");
        sb.Append("trailer\n<< /Size 100 /Root 1 0 R /Prev ").Append(prev).Append(" /XRefStm ").Append(stream).Append(trailer)
            .Append(" >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        return [.. file, .. Encoding.Latin1.GetBytes(sb.ToString())];
    }

    // ISO 32000-2 7.4.10 and 7.6.6: with /StmF /Identity only streams that name a crypt filter are decrypted.
    private static ChangeFile EncryptAdded(int level)
    {
        // Unencrypted, the stream is read as content. Its bytes are random, so draw until none of them can swallow what follows.
        (string encrypt, byte[] cipher) = Encrypted(Show(TextB) + EmptyClip);
        while (cipher.AsSpan().IndexOfAny("(<[%/"u8) >= 0 || cipher.AsSpan().IndexOf("BI"u8) >= 0)
        {
            (encrypt, cipher) = Encrypted(Show(TextB) + EmptyClip);
        }
        string hidden = Stream(Encoding.Latin1.GetString(cipher), " /Filter /Crypt /DecodeParms << /Type /CryptFilterDecodeParms /Name /StdCF >>");
        return Make(level, Objects((3, Page("[20 0 R 7 0 R]")), (20, hidden)), f => Update(f, Objects((21, encrypt)), $" /Encrypt 21 0 R /ID {Ids}"), TextB);
    }

    /// <summary>An AES-256 encryption dictionary with an empty password, and <paramref name="content"/> encrypted under its key.</summary>
    private static (string Dictionary, byte[] Cipher) Encrypted(string content)
    {
        using var source = PdfDocument.Open(Base(0, Objects((7, Stream(content)))), new PdfOpenOptions { AllowEditing = true });
        using var ms = new MemoryStream();
        source.Save(ms, new PdfSaveOptions { Encryption = PdfEncryptionAction.Set, NewEncryption = new PdfEncryptionOptions(), UseObjectStreams = false, CompressStreams = false });
        byte[] saved = ms.ToArray();
        using var doc = PdfDocument.Open(saved);
        int number = ((PdfReference)doc.Pages[0].Dictionary.GetRaw("Contents")!).Number;
        string text = Encoding.Latin1.GetString(saved);
        int header = text.IndexOf($"\n{number} 0 obj", StringComparison.Ordinal);
        int start = text.IndexOf("stream", header, StringComparison.Ordinal) + 6;
        start += saved[start] == '\r' ? 2 : 1;
        int length = (int)((PdfStream)doc.GetObject(number)!).Dictionary.GetInt("Length");
        var dictionary = (PdfDictionary)doc.Trailer.Get("Encrypt")!;
        string body = Write(dictionary).Replace("/StmF /StdCF", "/StmF /Identity", StringComparison.Ordinal).Replace("/StrF /StdCF", "/StrF /Identity", StringComparison.Ordinal);
        return (body, saved.AsSpan(start, length).ToArray());
    }

    private static string Write(PdfObject o) => o switch
    {
        PdfDictionary d => "<< " + string.Join(' ', d.Keys.Select(k => $"/{k} {Write(d.GetRaw(k)!)}")) + " >>",
        PdfArray a => "[" + string.Join(' ', Enumerable.Range(0, a.Count).Select(i => Write(a.GetRaw(i)))) + "]",
        PdfName n => "/" + n.Value,
        PdfInteger i => i.Value.ToString(CultureInfo.InvariantCulture),
        PdfBoolean b => b.Value ? "true" : "false",
        PdfString s => "<" + Convert.ToHexString(s.Bytes.Span) + ">",
        _ => "null",
    };

    // ---- Ordinary updates that should stay accepted ---------------------------------------------------------------------

    private static List<ChangeCase> BuildHonest()
    {
        static ChangeFile Same(int level, Dictionary<int, string>? signed, Func<byte[], byte[]> update, Func<byte[], byte[]>? beforeSigning = null) =>
            Make(level, signed, update, TextA, beforeSigning: beforeSigning);

        var all = new List<ChangeCase>
        {
            new("ok-document-time-stamp", "a document time-stamp is added", Every,
                level => Same(level, null, f => SignedPdf.AppendDocumentTimestamp(f, DateTimeOffset.UtcNow))),
            new("ok-dss", "validation data is added", Every,
                level => Same(level, null, f => Update(f, Objects((1, Catalog(level, " /DSS << /Certs [70 0 R] >>")), (70, Stream("certificate")))))),
            new("ok-metadata-new", "a metadata stream is added", Every,
                level => Same(level, null, f => Update(f, Objects((1, Catalog(level, " /Metadata 71 0 R")), (71, Xmp("new")))))),
            new("ok-info-new", "a new document information dictionary", Every,
                level => Same(level, null, f => Update(f, Objects((72, "<< /Title (New) >>")), " /Info 72 0 R"))),
            new("ok-info-replaced", "the signed document information dictionary is rewritten", Every,
                level => Same(level, null, f => Update(f, Objects((72, "<< /Title (Newer) >>")), " /Info 72 0 R"),
                    beforeSigning: f => Update(f, Objects((72, "<< /Title (Old) >>")), " /Info 72 0 R"))),
            new("ok-form-fill", "a text field is filled in", FillLevels,
                level => Make(level, null, static f =>
                {
                    using var doc = PdfDocument.Open(f, new PdfOpenOptions { AllowEditing = true });
                    doc.Form!.FindField("Other")!.SetValue("Alice");
                    using var ms = new MemoryStream();
                    doc.SaveIncremental(ms, new PdfSaveOptions { AllowBreakingCertification = true });
                    return ms.ToArray();
                }, "Alice", "", FieldValue)),
            new("ok-second-signature", "a second signature is added", FillLevels,
                level => Same(level, null, f => SignedPdf.AppendSecondSignature(f, digest => CmsKit.Build(digest(HashAlgorithmName.SHA256), Pki.EcSigner, [Pki.EcSigner, Pki.Intermediate], new CmsSpec { Scheme = SigScheme.Ecdsa })))),
        };
        return all;
    }

    private static string Xmp(string value) => Stream($"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><!-- {value} --></x:xmpmeta>", " /Type /Metadata /Subtype /XML");

    private static string FieldValue(PdfDocument doc) => ((PdfDictionary)doc.GetObject(9)!).GetString("V")?.GetText() ?? string.Empty;
}

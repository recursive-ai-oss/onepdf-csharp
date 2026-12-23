using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using OnePdf.Tests.Signatures;

namespace OnePdf.Fuzz;

/// <summary>
/// The modes that reach the comparison of later updates: the input is only what follows a signed file that verifies.
/// <para>Mode byte: bit 2 set picks these modes, bits 3 and 4 the signed file. With bit 0 set the rest is appended as it is.
/// With bit 0 clear the rest is a list of chunks separated by the byte 0x1E, from which a sound update is written around the
/// fuzzed object bodies (offsets, table or stream): <c>N body</c> is object N; <c>oC M body</c> puts object M into the object
/// stream C (the update then has a cross-reference stream); <c>!bytes</c> are written as they are and not listed; <c>+</c>
/// ends one update and starts the next.</para>
/// </summary>
internal static partial class SignatureTarget
{
    private const byte Separator = 0x1E;
    private const int Size = 1000;
    private const int MaxUpdates = 8;
    private const int ComparedPages = 4;

    private static readonly Lazy<(byte[] File, string Pages)[]> Bases = new(BuildBases);

    private static readonly bool Trace = Environment.GetEnvironmentVariable("ONEPDF_FUZZ_TRACE") is { Length: > 0 };

    private static void Updates(byte mode, byte[] rest)
    {
        (byte[] file, string pages) = Bases.Value[(mode >> 3) & 3];
        byte[] changed = (mode & 1) != 0 ? [.. file, .. rest] : Assemble(file, rest);
        if (!PdfDocument.TryOpen(changed, out PdfDocument? doc, out _))
        {
            return;
        }

        using (doc)
        {
            PdfSignatureVerification? v = VerifyFirst(doc, allowUnchecked: false);
            if (v is null)
            {
                return;
            }

            if (v.HasOnlyUncheckedVisibleContent)
            {
                // The option accepts only what could not be checked, never a change to page content.
                if (VerifyFirst(doc, allowUnchecked: true) is { IsValid: true })
                {
                    Require(Describe(doc) == pages, "page content changed, and the option accepts it");
                }
            }
            else if (v.IsValid)
            {
                Require(Describe(doc) == pages, "page content changed, and the result is valid");
                RequireHarmlessAnnotations(doc, file);
            }
        }
    }

    private static PdfSignatureVerification? VerifyFirst(PdfDocument doc, bool allowUnchecked)
    {
        var options = new PdfSignatureVerifyOptions { TrustAnchors = [TestPki.Shared.RootAnchor], AllowUncheckedVisibleContent = allowUnchecked };
        IReadOnlyList<PdfSignature> signatures = doc.GetSignatures();
        // The signature of the signed file (object 6), wherever the changed file lists it.
        if (signatures.FirstOrDefault(static s => s.Dictionary.Reference?.Number == 6) is not { } signature)
        {
            return null;
        }

        PdfSignatureVerification v = signature.Verify(options);
        if (Trace)
        {
            Console.WriteLine($"  valid={v.IsValid} coverage={v.Coverage}");
            foreach (PdfSignatureChange c in v.Changes)
            {
                Console.WriteLine($"  change {c.ObjectNumber} allowed={c.Allowed} unchecked={c.IsUncheckedVisibleContent}: {c.Description}");
            }

            foreach (string warning in v.Warnings)
            {
                Console.WriteLine("  warning " + warning);
            }
        }

        return v;
    }

    private static void Require(bool holds, string what)
    {
        if (!holds)
        {
            throw new InvalidOperationException(what);
        }
    }

    // What no accepted update may change: the pages themselves.
    private static string Describe(PdfDocument doc)
    {
        var sb = new StringBuilder().Append(doc.Pages.Count);
        for (int i = 0; i < Math.Min(doc.Pages.Count, ComparedPages); i++)
        {
            PdfPage page = doc.Pages[i];
            sb.Append('|').Append(page.MediaBox).Append(page.CropBox).Append(page.Rotate).Append(page.UserUnit);
            foreach (PdfStream content in page.ContentStreams)
            {
                sb.Append('|').Append(Convert.ToBase64String(content.GetDecodedBytes().Span));
            }

            sb.Append('|').Append(page.ExtractText().Text);
        }

        return sb.ToString();
    }

    // An annotation that an accepted update adds, other than a signature's own widget, is a widget, link or pop-up without an
    // appearance.
    private static void RequireHarmlessAnnotations(PdfDocument doc, byte[] signedFile)
    {
        using var signed = PdfDocument.Open(signedFile);
        var had = new HashSet<int>();
        if (signed.Pages[0].Dictionary.Get("Annots") is PdfArray before)
        {
            for (int i = 0; i < before.Count; i++)
            {
                if (before.GetRaw(i) is PdfReference r)
                {
                    had.Add(r.Number);
                }
            }
        }

        if (doc.Pages[0].Dictionary.Get("Annots") is not PdfArray after)
        {
            return;
        }

        for (int i = 0; i < after.Count; i++)
        {
            if ((after.GetRaw(i) is PdfReference r && had.Contains(r.Number)) || after[i] is not PdfDictionary added
                || added.Get("V") is PdfDictionary value && value.ContainsKey("ByteRange"))
            {
                continue;
            }

            Require(added.GetName("Subtype") is null or "Widget" or "Link" or "Popup" && added.Get("AP") is null,
                "an annotation that draws was added, and the result is valid");
        }
    }

    // ---- Writing an update around fuzzed object bodies -------------------------------------------------------------------

    private static byte[] Assemble(byte[] file, byte[] input)
    {
        var output = new MemoryStream();
        output.Write(file);
        int previous = SignedPdf.LastStartXref(file);
        int updates = 0;
        var update = new Update();
        foreach (string chunk in Encoding.Latin1.GetString(input).Split((char)Separator))
        {
            if (chunk == "+")
            {
                previous = update.Write(output, previous);
                update = new Update();
                if (++updates == MaxUpdates)
                {
                    return output.ToArray();
                }
            }
            else if (chunk.StartsWith('!'))
            {
                update.Items.Add((0, chunk[1..]));
            }
            else if (chunk.StartsWith('o'))
            {
                string[] parts = chunk[1..].Split(' ', 3);
                if (parts.Length == 3 && Number(parts[0]) is int container and > 0 && Number(parts[1]) is int member and > 0)
                {
                    update.Member(container, member, parts[2]);
                }
            }
            else
            {
                string[] parts = chunk.Split(' ', 2);
                if (parts.Length == 2 && Number(parts[0]) is int number and > 0)
                {
                    update.Items.Add((number, parts[1]));
                }
            }
        }

        update.Write(output, previous);
        return output.ToArray();

        static int Number(string text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n < Size - 1 ? n : 0;
    }

    private sealed class Update
    {
        // In the order of writing; number 0 is loose text.
        public List<(int Number, string Body)> Items { get; } = [];

        private readonly SortedDictionary<int, List<(int Number, string Body)>> _streams = [];

        public void Member(int container, int number, string body)
        {
            if (!_streams.TryGetValue(container, out var members))
            {
                _streams[container] = members = [];
            }

            members.Add((number, body));
        }

        public int Write(MemoryStream output, int previous)
        {
            var entries = new SortedDictionary<int, (int Type, long Second, int Third)>();
            void Text(string text) => output.Write(Encoding.Latin1.GetBytes(text));
            void Object(int number, string body)
            {
                entries[number] = (1, output.Length, 0);
                Text($"{number} 0 obj\n{body}\nendobj\n");
            }

            Text("\n");
            foreach ((int number, string body) in Items)
            {
                if (number == 0)
                {
                    Text(body);
                }
                else
                {
                    Object(number, body);
                }
            }

            foreach ((int container, var members) in _streams)
            {
                var header = new StringBuilder();
                var data = new StringBuilder();
                for (int i = 0; i < members.Count; i++)
                {
                    header.Append(CultureInfo.InvariantCulture, $"{members[i].Number} {data.Length} ");
                    data.Append(members[i].Body).Append(' ');
                    entries[members[i].Number] = (2, container, i);
                }

                Object(container, $"<< /Type /ObjStm /N {members.Count} /First {header.Length} /Length {header.Length + data.Length} >>\nstream\n{header}{data}\nendstream");
            }

            long xref = output.Length;
            if (_streams.Count == 0)
            {
                Text("xref\n");
                foreach ((int number, (_, long offset, _)) in entries)
                {
                    Text(string.Create(CultureInfo.InvariantCulture, $"{number} 1\n{offset:D10} 00000 n \n"));
                }

                Text($"trailer\n<< /Size {Size} /Root 1 0 R /Prev {previous} >>\n");
            }
            else
            {
                entries[Size - 1] = (1, xref, 0);
                var rows = new StringBuilder();
                foreach ((_, (int type, long second, int third)) in entries)
                {
                    rows.Append(CultureInfo.InvariantCulture, $"{type:X2}{second:X8}{third:X4}");
                }

                string index = string.Join(' ', entries.Keys.Select(static n => $"{n} 1"));
                Text($"{Size - 1} 0 obj\n<< /Type /XRef /Size {Size} /Root 1 0 R /Prev {previous} /W [1 4 2] /Index [{index}] /Filter /ASCIIHexDecode /Length {rows.Length + 1} >>\nstream\n{rows}>\nendstream\nendobj\n");
            }

            Text($"startxref\n{xref}\n%%EOF\n");
            return (int)xref;
        }
    }

    // ---- The signed files and the starting inputs -------------------------------------------------------------------------

    private const string Helvetica = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>";

    private static string Form(string content, int side = 20) =>
        $"<< /Type /XObject /Subtype /Form /BBox [0 0 {side} {side}] /Length {content.Length} >>\nstream\n{content}\nendstream";

    // Base 0: no certification. Bases 1 and 3: certified at levels 3 and 2. Base 2: an empty text field and a check box that is
    // off, both with appearances, so that filling them in reaches the rules for fields.
    private static (byte[], string)[] BuildBases()
    {
        var fields = new Dictionary<int, string>
        {
            [8] = "<< /Type /Annot /Subtype /Widget /FT /Btn /T (Name) /Rect [10 100 30 120] /P 3 0 R /F 4 /V /Off /AS /Off /AP << /N << /Yes 51 0 R /Off 52 0 R >> >> >>",
            [9] = "<< /Type /Annot /Subtype /Widget /FT /Tx /T (Other) /Rect [10 130 100 150] /P 3 0 R /F 4 /DA (/Helv 10 Tf 0 g) /AP << /N 50 0 R >> >>",
            [50] = Form("/Tx BMC EMC"),
            [51] = Form("0 0 m 20 20 l S"),
            [52] = Form("0 0 20 20 re n"),
        };
        SignedPdf.Options[] options = [new(), new() { CertifyLevel = 3 }, new() { ExtraObjects = fields }, new() { CertifyLevel = 2 }];
        return [.. options.Select(static o =>
        {
            byte[] file = SignedPdf.SignWith(SignedPdf.BaseFile(o, out _), TestPki.Shared.RsaSigner, new CmsSpec { Cades = false });
            using var doc = PdfDocument.Open(file);
            return (file, Describe(doc));
        })];
    }

    private static byte[] Chunks(int mode, params string[] chunks) => [(byte)mode, .. Encoding.Latin1.GetBytes(string.Join((char)Separator, chunks))];

    private static string Widget(string entries) => "<< /Type /Annot /Subtype /Widget /P 3 0 R " + entries + " >>";

    private static string PageWith(string annots) =>
        $"3 << /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources << /Font << /F1 {Helvetica} >> >> /Annots [{annots}] >>";

    private static string FormWith(string fields, string extra = "") =>
        $"5 << /Fields [{fields}] /SigFlags 3 /DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv {Helvetica} >> >>{extra} >>";

    private static IEnumerable<byte[]> UpdateSeeds()
    {
        const int Plain = 4, Certified3 = 4 | 8, Empty = 4 | 16, Certified2 = 4 | 24;
        const string All = "4 0 R 8 0 R 9 0 R 10 0 R";

        // Fills: a text value, one with an appearance, a ticked box.
        string text = "9 " + Widget("/FT /Tx /T (Other) /Rect [10 130 100 150] /F 4 /DA (/Helv 10 Tf 0 g) /V (x)");
        yield return Chunks(Plain, text);
        yield return Chunks(Empty, "9 " + Widget("/FT /Tx /T (Other) /Rect [10 130 100 150] /F 4 /DA (/Helv 10 Tf 0 g) /V (x) /AP << /N 60 0 R >>"),
            "60 " + Form($"/Tx BMC q BT /Helv 10 Tf 0 g 2 5 Td (x) Tj ET Q EMC"));
        yield return Chunks(Empty, "8 " + Widget("/FT /Btn /T (Name) /Rect [10 100 30 120] /F 4 /V /Yes /AS /Yes /AP << /N << /Yes 51 0 R /Off 52 0 R >> >>"));

        // Additions: an empty field without a box, a link, a highlight, a relisted widget, form-wide entries.
        yield return Chunks(Plain, PageWith(All + " 20 0 R"), FormWith(All + " 20 0 R"), "20 " + Widget("/FT /Tx /T (n) /Rect [0 0 0 0]"));
        yield return Chunks(Certified3, PageWith(All + " 20 0 R"), "20 << /Type /Annot /Subtype /Link /Rect [0 0 9 9] /Border [0 0 0] /A << /S /URI /URI (a) >> >>");
        yield return Chunks(Plain, PageWith(All + " 20 0 R"), "20 << /Type /Annot /Subtype /Highlight /Rect [0 0 9 9] /QuadPoints [0 9 9 9 0 0 9 0] /AP << /N 51 0 R >> >>");
        yield return Chunks(Certified3, PageWith(All + " 8 0 R"));
        yield return Chunks(Certified2, FormWith(All, " /NeedAppearances true /Q 1"));

        // A later signature field that shows something, and a signature dictionary nobody can verify.
        yield return Chunks(Plain, PageWith(All + " 20 0 R"), FormWith(All + " 20 0 R"),
            "20 " + Widget("/FT /Sig /T (n) /Rect [0 0 50 20] /AP << /N 21 0 R >> /V 22 0 R"), "21 " + Form("0 0 9 9 re f"),
            "22 << /Type /Sig /Filter /Adobe.PPKLite /SubFilter /adbe.pkcs7.detached /ByteRange [0 1 3 1] /Contents <00> >>");

        // Object streams and a cross-reference stream, two updates, and loose bytes that the search has to read.
        yield return Chunks(Plain, text, "o30 41 [9 0 R]", "+", "o31 41 [9 0 R 41 0 R]");
        yield return Chunks(Plain, "o30 9 " + text[2..]);
        yield return Chunks(Plain, "7 << /Length 0 >>\nstream\n\nendstream");
        yield return Chunks(Plain, "!9 0 obj\n<< >>\nendobj\n", text);
        yield return Chunks(Plain, "!% a comment\n", "40 << /Type /XRef /Root 1 0 R >>", "+", text);

        // The same as raw bytes, for mutations of the syntax itself.
        foreach (byte[] seed in (byte[][])[Chunks(Plain, text), Chunks(Plain, "o30 9 " + text[2..])])
        {
            byte[] file = Bases.Value[0].File;
            yield return [Plain | 1, .. Assemble(file, seed[1..]).AsSpan(file.Length)];
        }
    }
}

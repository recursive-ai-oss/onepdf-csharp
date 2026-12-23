using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace OnePdf.Tests.Signatures;

/// <summary>
/// Updates that this library and other readers may resolve differently. Such a file must never be reported as valid:
/// a reference to an object whose generation changed is a reference to nothing for a conforming reader (ISO 32000-2 7.3.10).
/// </summary>
public class UpdateResolutionTests
{
    private const string Helvetica = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>";
    private const string Remapped = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding << /Type /Encoding /Differences [72 /J] >> >>";
    private const string Fields = "4 0 R 8 0 R 9 0 R 10 0 R";

    private static readonly TestPki Pki = TestPki.Shared;

    private sealed record Entry(int Number, string Body, int Generation = 0, string Before = "", int Shift = 0);

    private static string Stream(string data, string extra = "") => $"<< /Length {data.Length}{extra} >>\nstream\n{data}\nendstream";

    private static string Form(string text) => Stream($"BT /F1 24 Tf 20 100 Td ({text}) Tj ET",
        $" /Type /XObject /Subtype /Form /BBox [0 0 300 300] /Resources << /Font << /F1 {Helvetica} >> >>");

    private static string Page(string contents = "7 0 R", string font = Helvetica, string xobjects = "", string annots = "[" + Fields + "]") =>
        $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents {contents} /Resources << /Font << /F1 {font} >>{xobjects} >> /Annots {annots} >>";

    private static byte[] Signed(Dictionary<int, string> objects, bool prepared = false) => SignedPdf.SignWith(
        SignedPdf.BaseFile(new SignedPdf.Options { ExtraObjects = objects, PreparedContent = prepared }, out _), Pki.RsaSigner, new CmsSpec { Cades = false });

    /// <summary>One incremental update, with a cross-reference table or a cross-reference stream (object 99).</summary>
    private static byte[] Update(byte[] file, bool xrefStream, params Entry[] objects)
    {
        var sb = new StringBuilder("\n");
        var entries = new SortedDictionary<int, (long Offset, int Generation)>();
        foreach (Entry o in objects)
        {
            sb.Append(o.Before);
            entries[o.Number] = (file.Length + sb.Length + o.Shift, o.Generation);
            sb.Append(o.Number).Append(' ').Append(o.Generation).Append(" obj\n").Append(o.Body).Append("\nendobj\n");
        }

        int prev = SignedPdf.LastStartXref(file);
        long xref = file.Length + sb.Length;
        if (xrefStream)
        {
            entries[99] = (xref, 0);
            var data = new StringBuilder();
            foreach ((long offset, int generation) in entries.Values)
            {
                data.Append('\u0001');
                for (int shift = 24; shift >= 0; shift -= 8)
                {
                    data.Append((char)((offset >> shift) & 255));
                }

                data.Append((char)(generation >> 8)).Append((char)(generation & 255));
            }

            string index = string.Join(' ', entries.Keys.Select(static n => $"{n} 1"));
            sb.Append("99 0 obj\n")
                .Append(Stream(data.ToString(), $" /Type /XRef /W [1 4 2] /Index [{index}] /Size 100 /Root 1 0 R /Prev {prev}"))
                .Append("\nendobj\n");
        }
        else
        {
            sb.Append("xref\n");
            foreach ((int number, (long offset, int generation)) in entries)
            {
                sb.Append(number).Append(" 1\n").Append($"{offset:D10} {generation:D5} n \n");
            }

            sb.Append("trailer\n<< /Size 100 /Root 1 0 R /Prev ").Append(prev).Append(" >>\n");
        }

        sb.Append("startxref\n").Append(xref).Append("\n%%EOF\n");
        return [.. file, .. Encoding.Latin1.GetBytes(sb.ToString())];
    }

    private static void Dump(string name, byte[] signed, byte[] updated)
    {
        if (Environment.GetEnvironmentVariable("ONEPDF_CASE_DUMP") is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, name + ".signed.pdf"), signed);
            File.WriteAllBytes(Path.Combine(folder, name + ".updated.pdf"), updated);
            File.WriteAllBytes(Path.Combine(folder, "test-root.cer"), Pki.RootAnchor.RawData);
        }
    }

    private static void NeverValid(string name, byte[] signed, byte[] updated)
    {
        Dump(name, signed, updated);
        Assert.True(SignedPdf.VerifyOne(signed).IsValid);
        PdfSignatureVerification v = SignedPdf.VerifyOne(updated);
        Assert.Equal(PdfCheckStatus.Valid, v.SignatureCheck);
        using var doc = PdfDocument.Open(updated);
        string shown = doc.Pages[0].ExtractText().Text.Trim().ReplaceLineEndings(" ");
        Assert.True(!v.IsValid,
            $"{name}: reported valid, {v.Coverage}, changes [{string.Join("; ", v.Changes.Select(static c => $"{c.ObjectNumber} {c.Description}"))}], text here '{shown}'");
    }

    private static (Dictionary<int, string> Signed, int Number, string Body, string Other) Case(string kind)
    {
        switch (kind)
        {
            case "content":
                string not = Stream("BT /F1 12 Tf 130 200 Td (not) Tj ET");
                return (new() { [3] = Page("[7 0 R 20 0 R]"), [20] = not }, 20, not, Stream("BT /F1 12 Tf 130 200 Td (now) Tj ET"));
            case "font":
                return (new() { [3] = Page(font: "20 0 R"), [20] = Remapped }, 20, Remapped, Helvetica);
            case "form":
                return (new() { [3] = Page(xobjects: " /XObject << /Fm0 22 0 R >>"), [7] = Stream("/Fm0 Do"), [22] = Form("Inside a form") },
                    22, Form("Inside a form"), Form("Other words"));
            case "appearance":
            case "annotation":
                const string Stamp = "<< /Type /Annot /Subtype /Stamp /Rect [0 0 300 300] /F 4 /AP << /N 26 0 R >> >>";
                var objects = new Dictionary<int, string> { [3] = Page(annots: $"[{Fields} 25 0 R]"), [25] = Stamp, [26] = Form("Rejected") };
                return kind == "appearance"
                    ? (objects, 26, Form("Rejected"), Form("Approved"))
                    : (objects, 25, Stamp, "<< /Type /Annot /Subtype /Stamp /Rect [0 0 0 0] /F 4 >>");
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    [Theory]
    [InlineData("content", false)]
    [InlineData("content", true)]
    [InlineData("font", false)]
    [InlineData("font", true)]
    [InlineData("form", false)]
    [InlineData("form", true)]
    [InlineData("appearance", false)]
    [InlineData("appearance", true)]
    [InlineData("annotation", false)]
    [InlineData("annotation", true)]
    public void SameObjectUnderANewGeneration(string kind, bool xrefStream)
    {
        (Dictionary<int, string> objects, int number, string body, _) = Case(kind);
        byte[] signed = Signed(objects);
        NeverValid($"generation-same-{kind}-{(xrefStream ? "stream" : "table")}", signed, Update(signed, xrefStream, new Entry(number, body, 1)));
    }

    [Theory]
    [InlineData("content", false)]
    [InlineData("content", true)]
    [InlineData("font", false)]
    [InlineData("font", true)]
    [InlineData("form", false)]
    [InlineData("form", true)]
    [InlineData("appearance", false)]
    [InlineData("appearance", true)]
    [InlineData("annotation", false)]
    [InlineData("annotation", true)]
    public void OtherObjectUnderANewGeneration(string kind, bool xrefStream)
    {
        (Dictionary<int, string> objects, int number, _, string other) = Case(kind);
        byte[] signed = Signed(objects);
        NeverValid($"generation-other-{kind}-{(xrefStream ? "stream" : "table")}", signed, Update(signed, xrefStream, new Entry(number, other, 1)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PageRefersToItsAnnotationListByAnotherGeneration(bool xrefStream)
    {
        var objects = new Dictionary<int, string>
        {
            [3] = Page(annots: "30 0 R"),
            [25] = "<< /Type /Annot /Subtype /Stamp /Rect [0 0 300 300] /F 4 /AP << /N 26 0 R >> >>",
            [26] = Form("Rejected"),
            [30] = $"[{Fields} 25 0 R]",
        };
        byte[] signed = Signed(objects);
        NeverValid($"generation-annots-reference-{(xrefStream ? "stream" : "table")}", signed, Update(signed, xrefStream, new Entry(3, Page(annots: "30 1 R"))));
    }

    // The update restates the catalog unchanged, but its entry points into a comment rather than at the object. A reader that
    // rebuilds the table on such an offset takes the last definition of every number, including an unused one inside the signed bytes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EntryThatPointsIntoAComment(bool xrefStream)
    {
        byte[] signed = Signed([], prepared: true);
        byte[] updated = Update(signed, xrefStream, new Entry(1, "<< /Type /Catalog /Pages 2 0 R /AcroForm 5 0 R >>", Before: "%x\n", Shift: -2));
        NeverValid($"offset-in-comment-{(xrefStream ? "stream" : "table")}", signed, updated);
    }

    // One update that adds an unused object and is otherwise ordinary, except for one thing that makes some readers give up on
    // the cross-reference data and rebuild it. A rebuild takes the unused definition inside the signed bytes (ISO 32000-2 7.5.4:
    // entries are ten and five digits, and every object number is below /Size; Annex C limits object numbers to 8,388,607).
    [Theory]
    [InlineData("signed-offset", "50 1\n+{0:D9} 00000 n \n", "100")]
    [InlineData("signed-generation", "50 1\n{0:D10} +0000 n \n", "100")]
    [InlineData("free-entry-at-size", "101 1\n0000000000 00000 f \n50 1\n{0:D10} 00000 n \n", "100")]
    [InlineData("free-entry-huge", "2000000000 1\n0000000000 00000 f \n50 1\n{0:D10} 00000 n \n", "100")]
    [InlineData("size-over-limit", "50 1\n{0:D10} 00000 n \n", "8388609")]
    [InlineData("size-huge", "50 1\n{0:D10} 00000 n \n", "999999999999")]
    public void CrossReferenceDataThatSomeReadersReject(string name, string entries, string size)
    {
        byte[] signed = Signed([], prepared: true);
        int prev = SignedPdf.LastStartXref(signed);
        const string Added = "\n50 0 obj\n<< >>\nendobj\n";
        string table = string.Format(System.Globalization.CultureInfo.InvariantCulture, entries, signed.Length + 1);
        string update = $"{Added}xref\n{table}trailer\n<< /Size {size} /Root 1 0 R /Prev {prev} >>\nstartxref\n{signed.Length + Added.Length}\n%%EOF\n";
        NeverValid("xref-" + name, signed, [.. signed, .. Encoding.Latin1.GetBytes(update)]);
    }

    // ISO 32000-2 7.3.10: a reader need not follow an object whose whole value is another reference.
    [Theory]
    [InlineData("content", false)]
    [InlineData("content", true)]
    [InlineData("font", false)]
    [InlineData("font", true)]
    [InlineData("form", false)]
    [InlineData("form", true)]
    [InlineData("appearance", false)]
    [InlineData("appearance", true)]
    [InlineData("annotation", false)]
    [InlineData("annotation", true)]
    public void ObjectReplacedByAReferenceToACopy(string kind, bool xrefStream)
    {
        (Dictionary<int, string> objects, int number, string body, _) = Case(kind);
        byte[] signed = Signed(objects);
        byte[] updated = Update(signed, xrefStream, new Entry(number, "40 0 R"), new Entry(40, body));
        NeverValid($"chain-{kind}-{(xrefStream ? "stream" : "table")}", signed, updated);
    }

    // Names are byte sequences (ISO 32000-2 7.3.5): /F#E9 and /F#C3#A9 are two names.
    [Theory]
    [InlineData("renamed")]
    [InlineData("added-before")]
    [InlineData("added-after")]
    public void NamesThatDifferOnlyInTheirBytes(string how)
    {
        static string Resources(string fonts) => $"<< /Font << {fonts} >> >>";
        var objects = new Dictionary<int, string>
        {
            [3] = $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 7 0 R /Resources 20 0 R /Annots [{Fields}] >>",
            [7] = Stream("BT /F#E9 12 Tf 20 200 Td (Hello signed) Tj ET"),
            [20] = Resources($"/F#E9 {Helvetica}"),
        };
        byte[] signed = Signed(objects);
        string other = how switch
        {
            "renamed" => $"/F#C3#A9 {Helvetica}",
            "added-before" => $"/F#C3#A9 {Remapped} /F#E9 {Helvetica}",
            _ => $"/F#E9 {Remapped} /F#C3#A9 {Helvetica}",
        };
        NeverValid("name-" + how, signed, Update(signed, false, new Entry(20, Resources(other))));
    }

    [Fact]
    public void ObjectStreamCountIsBoundedBeforeItIsAllocated()
    {
        byte[] signed = Signed([]);
        var zipped = new MemoryStream();
        using (var z = new ZLibStream(zipped, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            z.Write(new byte[32 << 20]);
        }

        string data = Encoding.Latin1.GetString(zipped.ToArray());
        byte[] updated = Update(signed, false, new Entry(50, Stream(data, $" /Type /ObjStm /N {16 << 20} /First 0 /Filter /FlateDecode")));
        byte[] small = Update(signed, false, new Entry(50, Stream(data, " /Type /ObjStm /N 0 /First 0 /Filter /FlateDecode")));
        long Allocated(byte[] file)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Assert.False(SignedPdf.VerifyOne(file).IsValid);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        long baseline = Allocated(small);
        long declared = Allocated(updated);

        // 16 million entries is twice the library's object limit, from an update of about 33 KB.
        Assert.True(declared - baseline < 64 << 20, $"file {updated.Length} bytes; allocated {declared >> 20} MiB against {baseline >> 20} MiB with /N 0");
    }
}

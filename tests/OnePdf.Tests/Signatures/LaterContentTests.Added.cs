using System.Globalization;
using System.Text;

namespace OnePdf.Tests.Signatures;

/// <summary>Every object that an update adds has to be accounted for by a change the check understands.</summary>
public partial class LaterContentTests
{
    private const string Root = "/Type /Catalog /Pages 2 0 R /AcroForm 5 0 R";

    private const string Nothing = "/Type /XObject /Subtype /Form /BBox [0 0 10 10] /Resources << >>";

    private static string Empty(string dictionary = Nothing, string data = "x\u009c\u0003\u0000\u0000\u0000\u0000\u0001") =>
        $"<< {dictionary} /Filter /FlateDecode /Length {data.Length} >>\nstream\n{data}\nendstream";

    [Theory]
    [InlineData("<< >>")]
    [InlineData("(text)")]
    [InlineData("<< /Type /Sig >>")]
    [InlineData("<< /Length 3 >>\nstream\nabc\nendstream")]
    public void AnAddedObjectThatNothingRefersToLeavesTheResultOpen(string body) =>
        ExpectUnknownWithTheOption(Update(Signed(), (90, body)));

    [Theory]
    [InlineData("/DSS 90 0 R", "<< /Certs 91 0 R /VRI << /A 92 0 R >> >>", "[93 0 R]", "<< /TU 94 0 R >>", false)]
    [InlineData("/DSS 90 0 R", "<< /Certs [] /Other 91 0 R >>", "<< >>", "(a)", true)] // by an entry that is not followed
    [InlineData("/Other 90 0 R", "<< >>", "[]", "(a)", true)]
    public void OnlyTheEntriesOfAnUnderstoodChangeAreFollowed(string entry, string first, string second, string third, bool unknown)
    {
        (int, string)[] objects = [(1, $"<< {Root} {entry} >>"), (90, first), (91, second), (92, third),
            .. OnlyIfNamed(second, (93, Stream("abc"))), .. OnlyIfNamed(third, (94, "(20261224)"))];
        byte[] file = Update(Signed(), objects);
        if (unknown)
        {
            Assert.False(SignedPdf.VerifyOne(file, Pki.Trusting()).IsValid);
        }
        else
        {
            ExpectUnknownOrNot(false, file);
        }
    }

    [Fact]
    public void AnEmptyFormThatNothingRefersToIsAccepted()
    {
        byte[] file = Update(Signed(), (90, Empty()));
        ExpectUnknownOrNot(false, file);
        Assert.Contains(SignedPdf.VerifyOne(file, Pki.Trusting()).Changes, static c => c.ObjectNumber == 90 && c.Description.Contains("empty form", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Nothing + " /OC 1", "x\u009c\u0003\u0000\u0000\u0000\u0000\u0001")]
    [InlineData(Nothing + " /Subtype /Form", "x\u009c\u0003\u0000\u0000\u0000\u0000\u0001")]
    [InlineData("/Subtype /Form /BBox [0 0 10 10] /Resources << /Font << >> >>", "x\u009c\u0003\u0000\u0000\u0000\u0000\u0001")]
    [InlineData("/Subtype /Form /BBox [0 0 10 1 0 R]", "x\u009c\u0003\u0000\u0000\u0000\u0000\u0001")]
    [InlineData("/Subtype /Form", "x\u009c\u0003\u0000\u0000\u0000\u0000\u0001")] // no /BBox
    [InlineData(Nothing, "x\u009c\u0053\u0000\u0000\u0000\u0021\u0000\u0021")] // one space
    [InlineData(Nothing, "abc")]
    public void AnyOtherFormThatNothingRefersToLeavesTheResultOpen(string dictionary, string data) =>
        ExpectUnknownWithTheOption(Update(Signed(), (90, Empty(dictionary, data))));

    [Fact]
    public void AnEmptyFormThatSomethingRefersToIsNotExcused() =>
        ExpectUnknownWithTheOption(Update(Signed(), (90, Empty()), (91, "<< /Held 90 0 R >>"), (1, $"<< {Root} /DSS 91 0 R >>")));

    [Fact]
    public void AnObjectIsJudgedInTheUpdateThatWroteIt()
    {
        byte[] first = Update(Signed(), (1, $"<< {Root} /DSS 90 0 R >>"), (90, "<< >>"));
        ExpectUnknownOrNot(false, Update(first, (1, $"<< {Root} /DSS 91 0 R >>"), (91, "<< >>")));
        // Writing it again when nothing leads to it any more has to be accounted for anew.
        byte[] dropped = Update(first, (1, $"<< {Root} /DSS 91 0 R >>"), (91, "<< >>"));
        ExpectUnknownWithTheOption(Update(dropped, (90, "<< >>")));
    }

    // A classic update whose table also lists, as object 91, a cross-reference stream that nothing names.
    private static byte[] WithLeftover(byte[] file, string variant)
    {
        var text = new StringBuilder("\n");
        long catalog = file.Length + text.Length;
        text.Append(CultureInfo.InvariantCulture, $"1 0 obj\n<< {Root} /DSS 90 0 R >>\nendobj\n");
        long data = file.Length + text.Length;
        text.Append("90 0 obj\n<< >>\nendobj\n");
        long stream = file.Length + text.Length;
        int previous = SignedPdf.LastStartXref(file);
        var entries = new List<(int Number, int Type, long Offset, int Generation)>
        {
            variant == "zero in use" ? (0, 1, 0, 0) : (0, 0, 0, variant == "generation of entry 0" ? 0 : 65535), (1, 1, catalog, 0), (90, 1, data, 0),
        };
        switch (variant)
        {
            case "changed entry": entries[2] = (90, 1, catalog, 0); break;
            case "extra entry": entries.Add((92, 1, data, 0)); break;
            case "missing entry": entries.RemoveAt(2); break;
            case "lists itself": entries.Add((91, 1, stream, 0)); break;
            case "lists itself elsewhere": entries.Add((91, 1, data, 0)); break;
        }

        var rows = new StringBuilder();
        var index = new StringBuilder();
        foreach ((int number, int type, long offset, int generation) in entries)
        {
            index.Append(CultureInfo.InvariantCulture, $"{number} 1 ");
            rows.Append((char)type);
            for (int shift = 24; shift >= 0; shift -= 8)
            {
                rows.Append((char)((offset >> shift) & 255));
            }

            rows.Append((char)(generation >> 8)).Append((char)(generation & 255));
        }

        rows.Append(variant == "data left over" ? "x" : string.Empty);
        string root = variant == "another /Root" ? "90 0 R" : "1 0 R";
        int prev = variant == "another /Prev" ? previous + 1 : previous;
        string extra = variant == "another key" ? " /Foo 1" : string.Empty;
        text.Append("91 0 obj\n").Append(Stream(rows.ToString(), $" /Type /XRef /Size 100 /Root {root} /Prev {prev} /W [1 4 2] /Index [{index}]{extra}")).Append("\nendobj\n");
        long xref = file.Length + text.Length;
        text.Append(CultureInfo.InvariantCulture, $"xref\n0 1\n0000000000 65535 f \n1 1\n{catalog:D10} 00000 n \n90 2\n{data:D10} 00000 n \n{stream:D10} 00000 n \n")
            .Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size 100 /Root 1 0 R /Prev {previous} >>\nstartxref\n{xref}\n%%EOF\n");
        return [.. file, .. Encoding.Latin1.GetBytes(text.ToString())];
    }

    [Theory]
    [InlineData("as written", false)]
    [InlineData("generation of entry 0", false)]
    [InlineData("lists itself", false)]
    [InlineData("lists itself elsewhere", true)]
    [InlineData("changed entry", true)]
    [InlineData("extra entry", true)]
    [InlineData("missing entry", true)]
    [InlineData("zero in use", true)]
    [InlineData("another /Root", true)]
    [InlineData("another /Prev", true)]
    [InlineData("another key", true)]
    [InlineData("data left over", true)]
    public void ALeftoverCrossReferenceStreamHasToSayWhatTheTableSays(string variant, bool unknown)
    {
        byte[] file = WithLeftover(Signed(), variant);
        if (unknown)
        {
            ExpectUnknownWithTheOption(file);
        }
        else
        {
            ExpectUnknownOrNot(false, file);
        }
    }

    // Number 90 is an object stream with one member (91), number 95 the cross-reference stream; 92 is the /Length of one of
    // them. A length in an object of its own is a simple value like any other.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStreamOfTheFileStructureMayHaveItsLengthInAnObjectOfItsOwn(bool ofCrossReference)
    {
        byte[] signed = Signed();
        const string member = "91 0 << >>";
        var text = new StringBuilder("\n");
        var entries = new SortedDictionary<int, (int Type, long Second)>();
        void Object(int number, string body)
        {
            entries[number] = (1, signed.Length + text.Length);
            text.Append(CultureInfo.InvariantCulture, $"{number} 0 obj\n{body}\nendobj\n");
        }

        Object(1, $"<< {Root} /DSS 91 0 R >>");
        string held = ofCrossReference ? member.Length.ToString(CultureInfo.InvariantCulture) : "92 0 R";
        Object(90, $"<< /Type /ObjStm /N 1 /First 5 /Length {held} >>\nstream\n{member}\nendstream");
        Object(92, (ofCrossReference ? 5 * 7 : member.Length).ToString(CultureInfo.InvariantCulture)); // five rows of 7 bytes

        entries[91] = (2, 90);
        long xref = signed.Length + text.Length;
        entries[95] = (1, xref);
        var rows = new StringBuilder();
        var index = new StringBuilder();
        foreach ((int number, (int type, long second)) in entries)
        {
            index.Append(CultureInfo.InvariantCulture, $"{number} 1 ");
            rows.Append((char)type);
            for (int shift = 24; shift >= 0; shift -= 8)
            {
                rows.Append((char)((second >> shift) & 255));
            }

            rows.Append('\0').Append('\0');
        }

        string length = ofCrossReference ? "92 0 R" : rows.Length.ToString(CultureInfo.InvariantCulture);
        text.Append("95 0 obj\n").Append(CultureInfo.InvariantCulture, $"<< /Length {length} /Type /XRef /Size 100 /Root 1 0 R /Prev {SignedPdf.LastStartXref(signed)} /W [1 4 2] /Index [{index}] >>\nstream\n{rows}\nendstream")
            .Append(CultureInfo.InvariantCulture, $"\nendobj\nstartxref\n{xref}\n%%EOF\n");
        ExpectUnknownOrNot(false, [.. signed, .. Encoding.Latin1.GetBytes(text.ToString())]);
    }

    [Fact]
    public void ManyEmptyFormsAreLookedForOnce()
    {
        byte[] file = Update(Signed(), [.. Enumerable.Range(90, 3000).Select(static n => (n, Empty()))]);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        ExpectUnknownOrNot(false, file);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"took {clock.Elapsed}");
    }

    // Only the lists account for a field or an annotation, whatever else leads to it.
    [Theory]
    [InlineData("/Metadata 90 0 R", "/Type /Metadata /Subtype /XML /FT /Tx")]
    [InlineData("/DSS 90 0 R", "/FT /Tx")]
    [InlineData("/DSS 90 0 R", "/Type /Annot /Subtype /Text")]
    public void AFieldOrAnnotationReachedAnotherWayIsNotAccountedFor(string entry, string dictionary)
    {
        string body = entry.StartsWith("/Metadata", StringComparison.Ordinal) ? Stream("<x/>", " " + dictionary) : $"<< {dictionary} >>";
        byte[] file = Update(Signed(), (1, $"<< {Root} {entry} >>"), (90, body));
        Assert.False(SignedPdf.VerifyOne(file, Pki.Trusting()).IsValid);
    }
}

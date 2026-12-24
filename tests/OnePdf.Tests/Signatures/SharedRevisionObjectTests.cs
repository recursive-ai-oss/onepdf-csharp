using System.Text;

namespace OnePdf.Tests.Signatures;

/// <summary>
/// An object that no later update wrote may be loaded once for several revisions, but only when it reads the same in each.
/// </summary>
public class SharedRevisionObjectTests
{
    [Theory]
    [InlineData(10)] // stored in an object stream whose /First is a reference
    [InlineData(5)] // only a reference to an object that the update writes
    [InlineData(8)] // a stream whose /Filter is a reference
    public void AnObjectThatDependsOnAChangedObjectIsReadAsOfTheRevision(int number)
    {
        using PdfDocument doc = PdfDocument.Open(TwoRevisions());
        PdfRevision newest = doc.Revisions[1];

        Assert.Equal(Text(newest.GetObject(number)), Text(newest.Sharing().GetObject(number)));
        Assert.NotEqual(Text(doc.Revisions[0].GetObject(number)), Text(newest.Sharing().GetObject(number)));
    }

    private static string Text(PdfObject? o) => o switch
    {
        PdfDictionary d => d.GetString("T")!.ToString()!,
        PdfStream s => Encoding.Latin1.GetString(s.GetDecodedBytes(TestContext.Current.CancellationToken).Span),
        PdfInteger i => i.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => throw new InvalidOperationException(o?.GetType().Name),
    };

    // The update writes objects 4, 6 and 9 alone: the /First of object stream 3, the target of 5 and the filter of 8.
    private static byte[] TwoRevisions()
    {
        const string one = "<< /T (one) >> ";
        const string two = "<< /T (two) >> ";
        const string header = "10 0 ";
        var file = new MemoryStream();
        void Write(string s) => file.Write(Encoding.Latin1.GetBytes(s));
        var offsets = new SortedDictionary<int, long>();
        void Object(int n, string body)
        {
            offsets[n] = file.Length;
            Write($"{n} 0 obj\n{body}\nendobj\n");
        }

        long CrossReference(int number, long previous)
        {
            long at = file.Length;
            offsets[number] = at;
            var rows = new MemoryStream();
            var index = new StringBuilder();
            void Row(int n, byte type, long a)
            {
                index.Append(n).Append(" 1 ");
                rows.WriteByte(type);
                for (int shift = 24; shift >= 0; shift -= 8)
                {
                    rows.WriteByte((byte)(a >> shift));
                }

                rows.WriteByte(0);
            }

            foreach ((int n, long offset) in offsets)
            {
                Row(n, 1, offset);
            }

            if (previous < 0)
            {
                Row(10, 2, 3);
            }

            string prev = previous < 0 ? string.Empty : $" /Prev {previous}";
            Write($"{number} 0 obj\n<< /Type /XRef /Size 20 /Root 1 0 R /W [1 4 1] /Index [{index}] /Length {rows.Length}{prev} >>\nstream\n");
            rows.WriteTo(file);
            Write($"\nendstream\nendobj\nstartxref\n{at}\n%%EOF\n");
            offsets.Clear();
            return at;
        }

        Write("%PDF-1.7\n");
        Object(1, "<< /Type /Catalog /Pages 2 0 R >>");
        Object(2, "<< /Type /Pages /Kids [] /Count 0 >>");
        string data = header + one + two;
        Object(3, $"<< /Type /ObjStm /N 1 /First 4 0 R /Length {data.Length} >>\nstream\n{data}\nendstream");
        Object(4, $"{header.Length}");
        Object(5, "6 0 R");
        Object(6, "1");
        Object(8, "<< /Filter 9 0 R /Length 3 >>\nstream\n41>\nendstream");
        Object(9, "[]");
        long first = CrossReference(11, -1);

        Object(4, $"{header.Length + one.Length}");
        Object(6, "2");
        Object(9, "/ASCIIHexDecode");
        CrossReference(12, first);
        return file.ToArray();
    }
}

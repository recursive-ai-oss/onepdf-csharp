# RecursiveAI.OnePdf

A pure-managed .NET PDF library that reads, repairs, edits, signs and creates PDFs, and extracts text in reading order. No dependency beyond .NET; `MIT OR Apache-2.0`. Faster than PdfPig on every published benchmark row, and safe on untrusted files: no `unsafe` code, limits on by default, nothing in a file is ever run or fetched.

```csharp
using OnePdf;
using OnePdf.Text;

using PdfDocument doc = PdfDocument.Open("in.pdf");
Console.WriteLine($"{doc.PageCount} pages");
foreach (PdfPageText page in doc.ExtractText())
    Console.WriteLine(page.Text);   // reading order
```

Target framework `net10.0`. Repair, decryption (to AES-256), page operations, forms, redaction, signatures, PDF/A and PDF/UA are in the same package. To create documents in code, add [RecursiveAI.OnePdf.Layout](https://github.com/recursive-ai-oss/onepdf-csharp/blob/main/docs/layout.md).

[Source, documentation and benchmarks](https://github.com/recursive-ai-oss/onepdf-csharp)

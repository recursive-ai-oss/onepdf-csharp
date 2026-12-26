# OnePDF

[Website](https://recursiveai.org/onepdf/) · [Docs](https://recursiveai.org/onepdf/docs/) · [Cookbook](https://recursiveai.org/onepdf/cookbook/)

**A pure-managed .NET PDF library that reads, repairs, edits, signs and creates PDFs, and extracts text in reading
order.** Pure C# with no dependency beyond .NET itself, permissively licensed, and faster than PdfPig with less memory on every row of its
published benchmark. Untrusted files are read through safe, bounds-checked code with size limits on by default.

[![NuGet](https://img.shields.io/nuget/v/RecursiveAI.OnePdf)](https://www.nuget.org/packages/RecursiveAI.OnePdf)
[![NuGet: Layout](https://img.shields.io/nuget/v/RecursiveAI.OnePdf.Layout?label=layout)](https://www.nuget.org/packages/RecursiveAI.OnePdf.Layout)
[![CI](https://github.com/recursive-ai-oss/onepdf-csharp/actions/workflows/ci.yml/badge.svg)](https://github.com/recursive-ai-oss/onepdf-csharp/actions/workflows/ci.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](#install)
[![License](https://img.shields.io/badge/license-MIT%20OR%20Apache--2.0-blue)](#license)

> **Redaction: known problem in 1.6.0 to 1.29.0.** Text removed by `Redact` can remain elsewhere in the saved file,
> including the XFA copy of a form (the IRS Form W-9 has one), tags and other widgets of a field. For XFA, call
> `doc.Catalog.GetDictionary("AcroForm")?.RemoveEntry("XFA")` before saving; for tags, call
> `doc.RemoveTags()` after you have searched for the text and before `Redact`. Search the saved file again before you pass it on.
> Read [what stays and how to remove it](docs/redaction.md#what-stays-in-the-saved-file) before publishing a redacted file.

## Why OnePDF

- **Reading is fast and light.** Against PdfPig 0.1.16 on the same files it opens a damaged file that needs repair 4×
  faster and extracts a scanned 40-page document with an OCR layer 4.6× faster at the default degree of parallelism
  (single thread: 1.9×) ([every row, with the method](docs/benchmarks.md)).
- **Text comes out in reading order.** Glyphs, words, lines and blocks, following the structure tree of tagged files and
  the geometry otherwise, with right-to-left and vertical text. On 92 real-world PDFs the reading-order error is 8.2%
  against PdfPig's best of 36.5%, and the content error 4.6% against 13.5%
  ([how it is measured](docs/benchmarks.md#text-extraction-quality)).
- **It opens what is out there.** Cross-reference tables and streams, hybrid and incremental files, encryption up to
  AES-256, and a documented repair chain for broken files that records every fix as a diagnostic
  ([repair rules](docs/repair.md)). In a sweep of over 13,000 public files it opened every file PdfPig opened, plus 20 that PdfPig
  could not.
- **One library from reading to writing.** Edit, merge and split, fill and flatten forms, redact, sign (PAdES), write
  PDF/A and tagged PDF/UA, convert existing files to PDF/A, and lay out new documents in code with
  `RecursiveAI.OnePdf.Layout`: 4.7× faster than MigraDoc on a 50-page report, with a sixth of the allocation
  ([layout numbers](docs/benchmarks.md#layout)).
- **Safe on files you did not write.** No `unsafe` code. Limits on decoded size, expansion, nesting, recursion and page work
  are checked before the work they guard, the parsers are fuzzed, and nothing in a file is ever run or fetched. NativeAOT
  and trimming are supported ([security](docs/security.md)).
- **No native code, no licence trap.** `MIT OR Apache-2.0`, no native binaries and no runtime dependency beyond .NET: it
  deploys to containers, Linux, macOS, Windows, ARM and NativeAOT with nothing extra to ship, and has no native crash surface. Unlike
  PDFium wrappers, [iText](https://itextpdf.com/) (AGPL or commercial) or
  [QuestPDF](https://www.questpdf.com/license/) (native Skia binaries, and a [licence](https://www.questpdf.com/license/) with conditions). Where OnePDF loses, [the docs say so](docs/benchmarks.md): PDFium and mutool use less peak memory, and it
  draws no pixels itself ([limitations](docs/limitations.md)).

## Install

```sh
dotnet add package RecursiveAI.OnePdf
dotnet add package RecursiveAI.OnePdf.Layout   # optional: create documents in code, with Liberation fonts included
```

The package is `RecursiveAI.OnePdf`; the namespace is `OnePdf` (`using OnePdf;`). Target framework `net10.0`. Other
packages (substitute fonts, layout without bundled fonts, hyphenation) are in [packages](docs/packages.md).

## Quick start

Read the text of every page, in reading order:

```csharp
using OnePdf;
using OnePdf.Text;

using PdfDocument doc = PdfDocument.Open("in.pdf");
foreach (PdfPageText page in doc.ExtractText())
    Console.WriteLine(page.Text);
```

Create a document with `RecursiveAI.OnePdf.Layout`:

```csharp
using OnePdf.Layout;

LayoutDocument.Compose(doc =>
{
    doc.Title("Hello");
    doc.Page(page =>
    {
        page.Size(PageSize.A4);
        page.Margin(36);
        page.Content().Text("Hello, world").FontSize(24);
    });
}).Save("hello.pdf");
```

`PdfDocument` is `IDisposable` and holds the file open, so dispose it. Page indexes are zero-based. Lenient by default:
repairs are recorded in `doc.Diagnostics` instead of thrown. See [Reading documents](docs/reading.md) for metadata,
passwords, limits and interpreting pages into a drawing device.

## Where to go

- **Reading:** [reading documents](docs/reading.md) (open, metadata, text, passwords, limits and errors),
  [text layout rules](docs/text-layout.md), [extraction JSON](docs/extraction-json.md),
  [repair rules](docs/repair.md), [structure](docs/structure.md).
- **Interpreting pages:** [display-list format](docs/display-list-format.md); rasterizing is done by
  [`RecursiveAI.OneImage.Pdf`](https://github.com/recursive-ai-oss/oneimage-csharp).
- **Editing:** [writing and saving](docs/writing.md), [page operations](docs/page-operations.md), [forms](docs/forms.md),
  [content creation](docs/content-creation.md), [markup annotations](docs/markup-annotations.md),
  [redaction](docs/redaction.md), [print geometry](docs/print.md).
- **Signing and standards:** [signatures](docs/signatures.md), [PDF/A](docs/pdfa.md), [PDF/UA](docs/pdfua.md),
  [tagging](docs/tagging.md), [fonts](docs/fonts.md).
- **Creating documents:** [layout guide](docs/layout.md), [text and shaping](docs/layout-text.md), [SVG](docs/layout-svg.md).
- **Everything it does:** [the full capability list](docs/overview.md); [what it does not do](docs/limitations.md).
- **Migrating:** [from PdfPig](docs/migrating-from-pdfpig.md), [from PDFsharp](docs/migrating-from-pdfsharp.md),
  [from QuestPDF](docs/migrating-from-questpdf.md).
- **PDF to HTML and HTML to PDF:** the separate package
  [OnePdf.Html](https://github.com/recursive-ai-oss/onepdf-html-csharp) (`RecursiveAI.OnePdf.Html`) is built on OnePDF.
- **Evidence:** [benchmarks and extraction quality](docs/benchmarks.md), [fuzzing](fuzz/README.md).
- **Packages, platforms, building:** [packages](docs/packages.md).
- **What changed:** [CHANGELOG.md](CHANGELOG.md).

## License

Licensed under either of [MIT](LICENSE-MIT) or [Apache-2.0](LICENSE-APACHE) at your option.

Copyright (c) Recursive AI, LLC. Third-party data and fonts are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

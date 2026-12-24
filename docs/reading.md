# Reading documents

Open a file, read metadata and text, interpret pages, handle passwords, limits and errors.

Open a document, look at pages and metadata. `PdfDocument` is `IDisposable`: it holds the file open and reads it by position, so
dispose it (a finalizer covers forgetting, but don't rely on it). Page indexes are zero-based.

<!-- sample: Open -->
```csharp
using OnePdf;

using PdfDocument doc = PdfDocument.Open("in.pdf");
Console.WriteLine($"{doc.PageCount} pages, PDF {doc.Version}");

PdfPage page = doc.Pages[0];
Console.WriteLine($"{page.CropBox.Width} x {page.CropBox.Height} pt, rotated {page.Rotate}, label {page.Label}");

DocumentInfo info = doc.Info;                       // the Info dictionary
Console.WriteLine($"{info.Title} / {info.Author} / {info.CreationDate}");
Console.WriteLine(doc.Xmp?.Title);                  // XMP, when present

// No exception for a file that will not open:
if (PdfDocument.TryOpen("maybe.pdf", out PdfDocument? other, out PdfException? error))
    other.Dispose();
else
    Console.WriteLine(error?.Message);
```

Sources can be a path, a seekable `Stream` (left open with `LeaveOpen`), a non-seekable stream (copied; use `OpenAsync`), or a
`ReadOnlyMemory<byte>`. If the file changes underneath an open document, reads throw `PdfSourceChangedException`.

## Text

<!-- sample: Text -->
```csharp
using OnePdf;
using OnePdf.Text;

using PdfDocument doc = PdfDocument.Open("in.pdf");

// Every page, in parallel (min(4, cores) by default), headers and footers flagged by their repetition.
IReadOnlyList<PdfPageText> pages = doc.ExtractText(new PdfTextOptions { Mode = PdfTextMode.ReadingOrder });
Console.WriteLine(pages[0].Text);                              // plain text, in the chosen mode

// One page, by itself.
PdfPageText text = doc.Pages[0].ExtractText();

foreach (PdfTextWord w in text.Words)                          // words with positions (upright page space, see Coordinates)
    Console.WriteLine($"{w.Text} {w.Bounds}");

foreach (PdfTextBlock block in text.Blocks)                    // blocks > lines > words, in reading order
    foreach (PdfTextLine line in block.Lines)
        Console.WriteLine(line.Text);
```

Plain-text modes are `ReadingOrder` (default), `ContentOrder` and `Layout` (spatial, like `pdftotext -layout`). Ligatures are
decomposed, presentation forms (Kangxi radicals, Arabic and Hebrew forms) are folded to their base characters, `/ActualText` replaces its span, and invisible text (such as an OCR layer) is included and flagged `IsVisible = false`.
The Unicode chain is ToUnicode, then glyph names through the Adobe Glyph List, then the font's own cmap, then predefined CMaps,
then U+FFFD. OnePDF does no OCR.

> **Untrusted documents:** extracted text keeps the file's bidirectional control characters (U+202A–U+202E, U+2066–U+2069, U+200E,
> U+200F, U+061C) by default, so a hostile PDF can make text display in a different order from the one it is read in ("Trojan
> Source"). Set `PdfTextOptions.RemoveBidiControls = true` before you display or process text from files you don't trust; see
> [text layout](text-layout.md).

Whole-document `doc.ExtractText()` does not keep each page's glyph list, so a long document stays small; words, lines, blocks and every
plain-text mode are still there, and `pageText.ReadGlyphs()` reads a page's glyphs on request. Single-page `page.ExtractText()` keeps
them. Set `PdfTextOptions.RetainGlyphs` to choose either way.

### Coordinates

Extracted bounds (glyph, word, line and block) are in *upright page space*: points, origin at the bottom-left of the displayed crop box, y up, with `/Rotate` and `/UserUnit` applied. Annotation `/Rect`s, redaction regions, stamps and every other stored or written coordinate are in *default user space*, as stored, before `/Rotate`. `page.ToPageSpace` and `page.ToUserSpace` convert points and rectangles in either direction (the matrices are `page.UserSpaceToPageSpace` and `PageSpaceToUserSpace`); they agree exactly with extraction.

```csharp
PdfPage page = doc.Pages[0];
PdfPageText text = page.ExtractText();

// The words under each link annotation.
foreach (PdfAnnotation link in page.Links)
{
    PdfRectangle area = page.ToPageSpace(link.Rect);
    var words = text.Words.Where(w => w.Bounds.Left < area.Right && w.Bounds.Right > area.Left && w.Bounds.Bottom < area.Top && w.Bounds.Top > area.Bottom);
}

// A word's bounds as a rectangle to write (a highlight, a redaction region).
PdfRectangle rect = page.ToUserSpace(text.Words[0].Bounds);
```

## Interpret a page

<!-- sample: Interpret -->
```csharp
using OnePdf;

using PdfDocument doc = PdfDocument.Open("in.pdf");

var list = new PdfDisplayList();            // an IPdfDevice that records
doc.Pages[0].Interpret(list);               // or pass your own IPdfDevice

Console.WriteLine($"{list.ItemCount} items");
File.WriteAllText("page1.txt", list.ToText());   // the versioned text form
list.Replay(new PdfDisplayList());          // replay into any device; safe from several threads
```

The device receives paths in user space with the full matrix, final colors, glyph runs with identity and Unicode, finished image
buffers with masks, and bracketed groups and soft masks. JPEG, JPEG 2000 and JBIG2 data are decoded through an
`IPdfImageDecoder` registry you fill; with none registered, the device gets the encoded bytes and a diagnostic.

## Passwords

<!-- sample: Password -->
```csharp
using OnePdf;

try
{
    using PdfDocument doc = PdfDocument.Open("secret.pdf", new PdfOpenOptions { Password = "hunter2" });
    Console.WriteLine($"{doc.Encryption?.Cipher}, {doc.AccessLevel}, {doc.Permissions}");
}
catch (PdfPasswordException)
{
    Console.WriteLine("wrong or missing password");
}
```

Either the user or the owner password opens the file. `doc.Permissions` exposes the permission flags; OnePDF does not enforce
them, and honouring them is the application's job.

## Limits, diagnostics and errors

<!-- sample: Limits -->
```csharp
using OnePdf;

var options = new PdfOpenOptions
{
    Strict = false,                                         // default: repair and record instead of throwing
    Limits = PdfLimits.Default with { MaxDecodedStreamBytes = 64L << 20, MaxObjects = 1_000_000 },
};

try
{
    using PdfDocument doc = PdfDocument.Open("untrusted.pdf", options);
    doc.Pages[0].Interpret(new PdfDisplayList(), cancellationToken: CancellationToken.None);
    foreach (PdfDiagnostic d in doc.Diagnostics)            // what was repaired or skipped
        Console.WriteLine(d);                               // severity, object number, offset, message
}
catch (PdfLimitException e) { Console.WriteLine(e.Message); }
catch (PdfFormatException e) { Console.WriteLine(e.Message); }
```

- **Lenient by default.** Unambiguous repairs and skipped operators become `PdfDiagnostic`s on `doc.Diagnostics`. A page that
  cannot be parsed throws only when you access it. `PdfOpenOptions.Strict` turns warnings into errors.
- **Exceptions** are `PdfFormatException`, `PdfPasswordException`, `PdfEncryptionException`, `PdfLimitException` and
  `PdfSourceChangedException` (all `PdfException`), plus argument exceptions, `OperationCanceledException` and I/O exceptions passed
  through.
- **Limits** are on by default (`PdfLimits.Default`: for example 256 MiB per decoded stream, an expansion ratio of 1100 after the
  first 16 MiB, nesting 256, 2^23 objects, 2^24 operators, 2^21 device calls and 2^19 glyphs per page, 2^28 image pixels, 2^20 values in one object, and 2^22 to 2^24 values, one for each byte of the file, with 32 bytes of strings and names for each, held in memory at
  once). `PdfLimits.Unrestricted` turns them off.
  Wall-clock limits are yours: pass a `CancellationToken`.

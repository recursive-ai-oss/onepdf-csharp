# Print geometry

## Page boxes

Set, clear and read all five page boxes, `/Rotate` and `/UserUnit` on existing pages or while creating them; the effective size after rotation and user unit comes in points, inches and millimetres:

```csharp
using var doc = PdfDocument.Open(path, new PdfOpenOptions { AllowEditing = true });
doc.Pages[0].SetPrintGeometry(new PdfRectangle(36, 36, 264, 264), bleed: 9); // media = bleed = trim + 9 pt
PdfPageSize size = doc.Pages[0].GetDisplaySize(PdfPageBox.TrimBox);
Console.WriteLine($"{size.WidthMillimeters:0.#} x {size.HeightMillimeters:0.#} mm");
doc.Save("print.pdf");
```

See [docs/page-geometry.md](page-geometry.md).

## Slug and marks room

`SetPrintGeometry(trim, bleed, slug)` adds a slug outside the bleed (media = bleed box + slug; the crop box is cleared so the marks show). `PdfDocumentWriter.BeginPrintPage(w, h, bleed, slug, rotate)` and `PdfStreamPageBuilder.SetBoxColorInfo` do the same for new pages. With `RecursiveAI.OnePdf.Layout` it is one line, and content stays put relative to the trim size:

```csharp
LayoutDocument layout = LayoutDocument.Compose(doc =>
{
    doc.Print(bleed: 9, slug: 18);
    doc.ViewerPreferences(new PdfViewerPreferences { PrintScaling = PdfPrintScaling.None });
    doc.Page(page => { page.Size(PageSize.A5); page.Content().Text("Hello"); });
});
layout.Save("brochure.pdf");
```

See [docs/layout.md](layout.md#print-geometry).

## Printer's marks and per-side bleed

Bleed and slug can differ per side, and crop and registration marks can be drawn in the slug (registration colour, page artifacts, outside the bleed box). A slug too small for the marks is refused. Layout has the same through `PrintSetup`:

```csharp
var marks = new PdfPrinterMarks();                        // crop + registration, needs a slug of 18.125 pt
using var doc = PdfDocument.Open(path, new PdfOpenOptions { AllowEditing = true });
doc.SetPrintGeometry(new PdfPrintMargins(9, 9, 3, 3), new PdfPrintMargins(24), marks);   // left, bottom, right, top
doc.Save("print.pdf");

LayoutDocument layout = LayoutDocument.Compose(c => c
    .Print(new PdfPrintMargins(9), new PdfPrintMargins(24), marks)
    .Page(p => { p.Size(PageSize.A5); p.Content().Text("Hello"); }));
```

`PrintSetup` also takes `BleedBoxColor`, `TrimBoxColor`, `CropBoxColor` and `ArtBoxColor` (`PdfBoxColorInfo`) for `/BoxColorInfo`. See [docs/page-geometry.md](page-geometry.md).

## Print preferences

The catalog's `/ViewerPreferences` (print scaling, duplex, copies, page ranges, tray by page size, the deprecated area and clip boxes) is
read and written, for new and edited documents. Page ranges are one-based, as stored. See [docs/print-preferences.md](print-preferences.md).

```csharp
using var doc = PdfDocument.Open("in.pdf", new PdfOpenOptions { AllowEditing = true });
doc.SetPrintPreferences(PdfPrintScaling.None, PdfDuplex.DuplexFlipLongEdge, copies: 2);
doc.Save("out.pdf");
```

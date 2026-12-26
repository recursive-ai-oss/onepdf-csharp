# Redaction

`PdfDocument.Redact` removes what is drawn inside given areas of a page: the glyphs, the vector paths, the image samples, the annotations and form values under them, and (on request) metadata that repeats the text. It rewrites the content; nothing is hidden under a box.

> **Known problems in versions 1.6.0 to 1.29.0.** The removed text can still be in the saved file, outside the page content: in the XFA copy of a form, in tags, in other widgets of a field and in the places listed under [What stays in the saved file](#what-stays-in-the-saved-file). Read that list and search the saved file, not only its page text, before you publish it.

```csharp
using PdfDocument doc = PdfDocument.Open("in.pdf", new PdfOpenOptions { AllowEditing = true });
PdfRedactionResult r = doc.Redact(
    [new PdfRedactionRegion(0, new PdfRectangle(72, 600, 300, 620))],
    new PdfRedactionOptions { Overlay = new PdfRedactionOverlay(), MetadataTerms = ["Jane Doe"] });
doc.Save("out.pdf");
```

`ApplyRedactAnnotations` does the same for the `/Redact` annotations in the file (quad points or `/Rect`, `/IC`, `/OverlayText`) and removes them.

## What the rewrite does

The interpreter runs the page and reports, for every operator, the device calls it caused and the bytes it occupies. The rewrite is made from that reading, so fonts, widths, matrices and clips decide what is under an area exactly as they decide what is drawn. Areas are in the page's default user space (before `/Rotate`).

- **Text.** A glyph is removed when its box meets an area. The box is the advance wide, from 0.2 em below the baseline to 0.9 em above, united with the outline's control bounds; vertical glyphs use their vertical advance. A glyph that overlaps by no more than 0.01 pt does not count. `FullyContainedOnly` removes only glyphs wholly inside. `Tj`, `TJ`, `'` and `"` become a `TJ` whose numbers move the remaining glyphs back to where they were. A Type 3 glyph is removed whole.
- **Vector paths.** `RemovePaths` (default) drops a fill, stroke or both when the path's control bounds (widened by half the line width for strokes) meet an area, including the coordinates. A clipping path stays. `ClipOut` keeps the path but draws it inside a clip that excludes the areas; the geometry then remains readable in the file.
- **Shadings** (`sh`) whose clipped extent meets an area are dropped.
- **Images.** Samples inside an area are blanked in the image's stored sample domain (zero, the unpainted value for a mask, or transparent through the soft mask) and the image is written again as Flate. DCT, JPX and JBIG2 are decoded with the decoder registry (`PdfRedactionOptions.Decoders`); with no decoder for the codec the image is removed whole. Inline images that meet an area are removed whole. Images are copied before they change, so other pages that share one keep the original.
- **Form XObjects** are copied before they are changed; other uses keep the original. Annotation appearances that are kept are redacted the same way.
- **Soft masks.** The group of a soft mask (`/SMask` in an `ExtGState`) is read at the place it is selected, in the coordinate system the mask has there, and edited by the rules above: text, vector paths and image samples under an area are removed from it. The graphics state and the group are copied, so other pages and other uses keep the original. Because a mask works pixel by pixel, content removed from it changes nothing outside the area.
- **Tiling patterns.** A pattern cell is one procedure repeated across the shape it paints, so the part under an area cannot be cut out of it. The whole use goes instead: a path that meets an area and is painted with a tiling pattern is removed even with `ClipOut` (the cell's text and images would stay readable in the file), and a glyph or stencil image painted with a pattern goes with its own removal. A tiling pattern that no remaining paint uses is replaced by an empty cell of the same name, so its text and images are no longer reachable. A pattern used by paint outside the areas is kept whole.
- **Type 3 glyphs.** A glyph is removed from its string when its box meets an area or when anything its procedure paints (a path, an image, text, a shading) does, wherever the glyph itself stands. The procedure is shared by every place the glyph is shown, so it stays while any other place on the page still shows the glyph, and goes with the last one: the font is copied without the procedures of glyphs the page no longer shows (and without the resources only they used), and the page's font entry points at the copy.
- **Unused resources.** On a page that something was removed from, the fonts, XObjects, graphics states, patterns and shadings that the rewritten content no longer refers to are dropped from its resource dictionary (and from the copies of forms and mask groups it makes). A font that remaining operators still select but that no remaining text uses is replaced by a bare Helvetica reference of the same name, so the font program is unreachable and the selecting operator stays valid. Only the copy changes: a resource dictionary shared with another page is not touched, and a page nothing was removed from keeps its resources as they were. Nothing is dropped when an annotation without an appearance resource dictionary could still use the page's, or when a Type 3 font without resources of its own may name things in them.
- **Marked content.** `/ActualText`, `/Alt` and `/E` of the marked-content sequences in the page content that cover removed content are removed, and so are those of the structure elements that this marked content belongs to. Tags of content in form XObjects, tags of removed annotations and tag titles are not cleaned; see [What stays in the saved file](#what-stays-in-the-saved-file).
- **Annotations** that meet an area are removed with their pop-ups (`Remove`, default), or kept with their appearance redacted and `/Contents`, `/RC` and values cleared (`KeepRedacted`). Form fields whose widget meets an area lose their value.
- **Metadata.** `MetadataTerms` clears matching Info entries, XMP elements and attributes, and matching outline titles (case-insensitive substring). `RemoveJavaScript`, `RemoveEmbeddedFiles` and `RemoveThumbnails` strip those parts, but `RemoveJavaScript` leaves scripts in 3D and rich media annotations, in XFA, on bookmarks and chained behind other actions; thumbnails of redacted pages always go.
- **Overlay.** `PdfRedactionOverlay` (or a region's own `FillColor` and `OverlayText`) is drawn over each area after the content is gone.
- **Comments** in rewritten content streams are dropped, because a comment can hold text from the page.

## Fail closed

This is about the content of the pages with areas: what the rewrite cannot check there is not copied through. Other parts of the file are not checked and stay as they were; see [What stays in the saved file](#what-stays-in-the-saved-file). If a page's content cannot be read completely, the call throws `PdfRedactionException` naming the page and the document is unchanged. This covers an undecodable content stream or form, a limit being hit, a form XObject that uses itself, and a text operator whose glyphs do not match its string. The work is two-phase: every page is planned first and applied only if all of them succeeded.

Bytes after the last operator the interpreter executed (a string or array cut off by the end of the data, operands without an operator) are dropped from the rewritten stream, since they were never checked against the areas.

A page with areas is always written back from what was read.

## What stays in the saved file

These places are not cleaned, so text that was removed from a page can still be read in the saved file. Unless a row says otherwise, every version from 1.6.0 (the first with redaction) to 1.29.0 is affected. The ways around were run with 1.29.0 on test files, and the saved files searched afterwards; apply them to a document opened with `AllowEditing`, before `Save`. They cover what was tested and are no proof that a particular file is clean. Before you pass the saved file on, search it for the text again, both the page text and the decoded streams.

| What stays | Way around |
|---|---|
| **XFA forms** (`/AcroForm /XFA`, for example the IRS Form W-9): a second copy of the form's text and values. On the W-9, every phone number and email address removed from the pages was still there. | `doc.Catalog.GetDictionary("AcroForm")?.RemoveEntry("XFA"); doc.Catalog.RemoveEntry("NeedsRendering");` |
| **Tagged content in a form XObject**: the tags still point at the form as it was before redaction, with its text, and keep its `/ActualText` and `/Alt`. | Search for the text first, then `doc.RemoveTags();`, then `Redact` (1.12.0 and later). Not before the search: without tags the reading order can change and a phrase may not be found. The file loses its tags, and with them its structure for screen readers. |
| **Tags of a removed link, form field or file attachment**: the tag's description, and the removed annotation itself with its address, tooltip, choices or attached file. | `doc.RemoveTags();` |
| **Tag titles** (`/T` of a structure element). | `doc.RemoveTags();` |
| **Kept annotations** (`Annotations = KeepRedacted`): the tooltip (`/TU`), choices (`/Opt`) and attached file (`/FS`). | Use the default, `Remove`. |
| **Other widgets of a cleared field**, also on other pages: they keep their drawn value. | Add an area over every widget of the field. |
| **Files listed by a page's `/AF`**, even with `RemoveEmbeddedFiles`, which removes only the document's `/AF` list. | `page.Dictionary.RemoveEntry("AF");` for each page, with `RemoveEmbeddedFiles = true`. |
| **Scripts chained behind another action** (`/Next`) **or on a bookmark**, even with `RemoveJavaScript`. | `doc.Catalog.RemoveEntry("OpenAction");` for a chain behind the open action; `doc.Catalog.RemoveEntry("Outlines");` for bookmarks, which removes all of them. No tested way for chains elsewhere. |
| **Document properties** (title, subject, author, keywords): they are only cleaned of the text you name. On the W-9, the subject repeats text of the page and stays. | `MetadataTerms = ["the text"]` in the options; every property that contains it is removed. |
| **XMP values written with entities**: `MetadataTerms` compares the raw XML, so the term `Smith & Co` does not match `Smith &amp; Co`. | `doc.Catalog.RemoveEntry("Metadata");` |
| **A page's `/PieceInfo` and `/Metadata`** (data stored by other programs, and the page's own metadata). | `page.Dictionary.RemoveEntry("PieceInfo"); page.Dictionary.RemoveEntry("Metadata");` for each page. |

**Damaged files** (all versions from 1.0.0): a file whose page tree is lost can open with `PageCount` 0 and an empty `LostPages`. `Redact` then throws `ArgumentOutOfRangeException` for any page, but `ApplyRedactAnnotations` applies nothing without a warning and `Save` writes a file. Check that `PageCount` is above 0 and that `RedactAnnotationsApplied` is what you expect. OnePDF cannot recover the pages.

## Limits

These are not covered; look at the output before relying on it for them.

- A Type 3 font that a form or annotation appearance with nothing to remove also shows keeps the procedures of glyphs removed elsewhere on the page: that form is not rewritten, so it still points at the original font.
- Resources that nothing selects any more are dropped, but a font, pattern or XObject that a remaining operator selects stays selected (as a stand-in for fonts and tiling patterns that nothing paints with). Colour spaces and property lists are not pruned.
- Embedded font programs of fonts that remaining text still uses are kept whole, including outlines of glyphs that were removed. They hold shapes, not the text, but a font subset made for the page does name its glyphs.
- Text in outlines (bookmark titles) is cleared only through `MetadataTerms`; destinations and named-destination names are not touched.
- Signatures are invalid once the document is saved. `PdfRedactionResult.SignaturesInvalidated` and a warning say so.
- Only a full `Save` is supported afterwards (it writes no earlier revisions and no unreferenced objects); `SaveIncremental` is refused, because the old bytes would remain in the file.
- Text that is only visible as an image (a scan without a text layer) is removed only by the image blanking above.
- Matching is by geometry. A word that is drawn twice in different places is removed only where an area covers it.

# What OnePDF does not do

- No PDF/A validator (the converter rewrites a file only as far as its documented repairs go; otherwise it refuses), and no long-term validation data (`/DSS`, PAdES B-LT/B-LTA) when signing. Field scripts are never run, so calculated fields are not recomputed. The core content builder's
  `DrawText` does no shaping, so complex scripts drawn with it are not shaped (`DrawGlyphRun` takes glyphs a shaping engine has
  chosen). `RecursiveAI.OnePdf.Layout` shapes Arabic, Devanagari and other complex scripts.
- **It does not render pixels.** OnePDF resolves a page into drawing calls; a 2D engine paints them. Rasterizing lives in a
  separate package, `RecursiveAI.OneImage.Pdf`, built on [OneImage](https://github.com/recursive-ai-oss/oneimage-csharp); it
  implements OnePDF's device and registers PDF as an image format. OnePDF has no imaging dependency.
- **No OCR.** Scanned pages without a text layer give no text (OnePdf.Html's OCR package reads them).
- **Missing annotation appearances are generated** for form fields and simple markup only (see [appearance generation](appearance-generation.md)); other annotation types without one draw nothing and record a diagnostic.
- **Public-key encryption** is not supported yet. Encrypted files need the standard handler and the BCL's AES, which
  browser WebAssembly lacks (those files fail with a typed error there).
- Permissions are reported, not enforced.

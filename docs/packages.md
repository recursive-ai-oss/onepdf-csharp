# Packages, platforms and building

## Packages

| Package | Contents |
|---|---|
| `RecursiveAI.OnePdf` | The library (assembly and namespace `OnePdf`). `MIT OR Apache-2.0`. |
| `RecursiveAI.OnePdf.Fonts` | Substitute outlines for the standard 14 fonts when a document does not embed them: Liberation Sans, Serif and Mono; Noto Sans Math and Noto Sans Symbols for Symbol and ZapfDingbats. |
| `RecursiveAI.OnePdf.Layout` | Fluent page layout (`OnePdf.Layout`) with Liberation Sans, Serif and Mono as the default fonts. Depends on `RecursiveAI.OnePdf.Fonts` and `RecursiveAI.OneFont`. |
| `RecursiveAI.OnePdf.Layout.Core` | The same layout API and namespace without any bundled font: you register your own fonts, and text with no registered font throws `PdfFontNotRegisteredException`. No dependency on `RecursiveAI.OnePdf.Fonts`; pick it or `RecursiveAI.OnePdf.Layout`, not both. |
| `RecursiveAI.OnePdf.Hyphenation` | Hyphenation for layout: Liang patterns with exceptions for 26 language variants (English, German, French, Spanish, Italian, Dutch, Portuguese, Polish, Danish, Norwegian and more), loaded lazily. Opt-in: `Text(...).Hyphenator(Hyphenators.Auto())`. It does not bring in a layout package: add `RecursiveAI.OnePdf.Layout` or `RecursiveAI.OnePdf.Layout.Core` as well. The pattern files keep their own permissive licences (MIT, BSD-3-Clause, Unlicense and two short copy permissions), so the license expression is `(MIT OR Apache-2.0) AND MIT AND BSD-3-Clause AND Unlicense`; the notices ship in the package. |

Register the substitutes once at startup; documents that do not embed Helvetica, Times, Courier, Symbol or ZapfDingbats (or their
Arial, Times New Roman and Courier New aliases) then get outlines from the package, behind any matching installed font:

```csharp
OnePdf.Fonts.FontsPackage.Register();   // before opening documents; calling it again is harmless
```

The Fonts package ships the upstream font files unmodified under the SIL Open Font License 1.1, so its license expression is
`(MIT OR Apache-2.0) AND OFL-1.1`: the code is `MIT OR Apache-2.0`, the fonts are OFL. Each font's license text and copyright
lines are in the package under `licenses/`. The fonts are never offered on their own. Core stays `MIT OR Apache-2.0`; the data
tables it embeds from Adobe and Unicode, with their notices, are listed in [THIRD-PARTY-NOTICES.md](https://github.com/recursive-ai-oss/onepdf-csharp/blob/main/THIRD-PARTY-NOTICES.md).

## Platforms

Target framework `net10.0` on any platform .NET 10 supports. CI builds, tests and publishes a NativeAOT smoke app on win-x64,
linux-x64, linux-arm64 and osx-arm64. The library has no reflection, `dynamic` or runtime code generation, so it is trim- and
AOT-compatible (`IsAotCompatible` and `IsTrimmable`), with warnings as errors. Output is deterministic: the same input gives the same
geometry and the same text on every platform.

## Building

```sh
dotnet build
dotnet test
dotnet publish tests/OnePdf.AotSmoke -c Release -r linux-x64 -warnaserror
```

Build output goes outside the source tree. Set `ONEPDF_ARTIFACTS` to choose where; without it, output goes to `artifacts/` at the
repository root, which is ignored by git.

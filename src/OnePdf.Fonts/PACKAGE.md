# RecursiveAI.OnePdf.Fonts

Substitute fonts for [OnePDF](https://github.com/recursive-ai-oss/onepdf-csharp), for documents that use the standard 14 fonts (Helvetica, Times, Courier, Symbol, ZapfDingbats) without embedding them. Liberation Sans, Serif and Mono and Noto symbol fonts, shipped unmodified under the SIL Open Font License 1.1.

```csharp
OnePdf.Fonts.FontsPackage.Register();   // once at startup, before opening documents
```

Documents that do not embed those fonts then get outlines from this package, behind any matching installed font. License expression: `(MIT OR Apache-2.0) AND OFL-1.1`.

[Source and documentation](https://github.com/recursive-ai-oss/onepdf-csharp)

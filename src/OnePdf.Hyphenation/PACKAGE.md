# RecursiveAI.OnePdf.Hyphenation

Hyphenation for [OnePDF](https://github.com/recursive-ai-oss/onepdf-csharp) layout: Liang patterns with exceptions for 26 language variants (English, German, French, Spanish, Italian, Dutch, Portuguese, Polish, Danish, Norwegian and more), loaded lazily. Add it together with RecursiveAI.OnePdf.Layout or RecursiveAI.OnePdf.Layout.Core.

```csharp
page.Content().Text("A long paragraph...").Hyphenator(Hyphenators.Auto());
```

The pattern files keep their own permissive licences; the license expression is `(MIT OR Apache-2.0) AND MIT AND BSD-3-Clause AND Unlicense` and the notices ship in the package.

[Source and documentation](https://github.com/recursive-ai-oss/onepdf-csharp)

# RecursiveAI.OnePdf.Layout

Create PDF documents in code with a fluent layout API: tables, lists, shaped and bidirectional text, images, headers, footers and page numbers, written as tagged PDF. Built on [OnePDF](https://github.com/recursive-ai-oss/onepdf-csharp) and RecursiveAI.OneFont; pure managed, no native dependencies, NativeAOT-clean. Liberation fonts are included.

```csharp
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

If you bring your own fonts, use RecursiveAI.OnePdf.Layout.Core instead (same API, no bundled fonts); install one of the two, not both. [Layout guide](https://github.com/recursive-ai-oss/onepdf-csharp/blob/main/docs/layout.md), [migrating from QuestPDF](https://github.com/recursive-ai-oss/onepdf-csharp/blob/main/docs/migrating-from-questpdf.md).

[Source and documentation](https://github.com/recursive-ai-oss/onepdf-csharp)

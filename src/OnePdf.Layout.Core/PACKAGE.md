# RecursiveAI.OnePdf.Layout.Core

The fluent PDF layout API of RecursiveAI.OnePdf.Layout without bundled fonts, for applications that register their own. Same namespace and types; text with no registered font throws `PdfFontNotRegisteredException`. Built on [OnePDF](https://github.com/recursive-ai-oss/onepdf-csharp); pure managed. Install this or RecursiveAI.OnePdf.Layout, not both.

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

Register fonts before composing; see the [layout guide](https://github.com/recursive-ai-oss/onepdf-csharp/blob/main/docs/layout.md#which-package).

[Source and documentation](https://github.com/recursive-ai-oss/onepdf-csharp)

# Security

**OnePDF never runs code or touches the network.** JavaScript, actions and URIs in a document are data that you can read, never
executed or fetched. External stream references are treated as empty with a diagnostic. XFA is raw XML and is never rendered.
Embedded files are read only when you ask. The only files OnePDF opens are the document you give it and, through the font provider,
local system fonts. The code is safe C# with no `unsafe`, `Unsafe.*` or `MemoryMarshal`.

Size and recursion limits, diagnostics and the exception types are in [Reading documents](reading.md#limits-diagnostics-and-errors).

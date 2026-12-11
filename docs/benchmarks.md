# Benchmarks and quality

Measured numbers behind the README, with their method. Results are for these files on this machine; yours will differ.

## Text and open speed: OnePDF against PdfPig

OnePDF against [PdfPig](https://github.com/UglyToad/PdfPig) 0.1.16 on the same files, in the same process, for each task: wall-clock
time and peak memory, each at degree of parallelism 1 and at the default degree (min(4, cores), so 4 here). Parallel figures are
shown on their own rows and are never single-thread results. PdfPig has no parallel mode; at the default degree each worker opens its
own copy of the file and extracts a run of pages. Open and metadata work is single-threaded in both libraries. Speedup is PdfPig time
divided by OnePDF time.

| Task | Degree | OnePDF time | PdfPig time | Speedup | OnePDF peak | PdfPig peak |
|---|---|---|---|---|---|---|
| Open + page count, small (2 pages) | — | 17.4 µs | 27.7 µs | 1.59× | 36 MiB | 79 MiB |
| Open + page count, 1,000 pages | — | 2.55 ms | 4.15 ms | 1.63× | 38 MiB | 87 MiB |
| Open + page count, broken (needs repair) | — | 4.41 ms | 17.5 ms | 3.96× | 44 MiB | 87 MiB |
| Open + page count, AES-256 | — | 1.31 ms | 6.77 ms | 5.15× | 48 MiB | 103 MiB |
| Metadata, small file | — | 20.5 µs | 22.6 µs | 1.10× | 42 MiB | 79 MiB |
| Metadata, 300-page article | — | 0.48 ms | 4.06 ms | 8.50× | 40 MiB | 88 MiB |
| Full text, born-digital 300 pages | 1 | 211 ms | 238 ms | 1.13× | 104 MiB | 124 MiB |
| Full text, born-digital 300 pages (whole-document parallel) | default | 68.9 ms | 123 ms | 1.79× | 112 MiB | 135 MiB |
| Full text, 40-page scan with OCR layer | 1 | 18.4 ms | 34.7 ms | 1.89× | 56 MiB | 165 MiB |
| Full text, 40-page scan with OCR layer | default | 5.11 ms | 23.3 ms | 4.57× | 67 MiB | 230 MiB |
| Full text, CJK (120 pages) | 1 | 57.5 ms | 229 ms | 3.99× | 66 MiB | 120 MiB |
| Full text, CJK (120 pages) | default | 28.3 ms | 98.8 ms | 3.49× | 96 MiB | 138 MiB |
| Words with positions, 300 pages | 1 | 214 ms | 327 ms | 1.53× | 117 MiB | 124 MiB |
| Words with positions, 300 pages | default | 96.4 ms | 149 ms | 1.55× | 118 MiB | 139 MiB |
| Words with positions, one dense page | 1 | 4.64 ms | 13.8 ms | 2.97× | 67 MiB | 101 MiB |
| AES-256, full text (300 pages) | 1 | 217 ms | 249 ms | 1.15× | 112 MiB | 135 MiB |
| AES-256, full text (300 pages) | default | 70.0 ms | 132 ms | 1.89× | 115 MiB | 143 MiB |

OnePDF is faster on every row. The smallest margins are single-thread born-digital text (1.13×) and metadata of a small file
(1.10×, about 2 µs). Allocation is lower throughout: for example 62 MB against 562 MB for the 300-page text row at degree 1.

Information rows (not part of the comparison above):

| Row | Degree | Time | Peak |
|---|---|---|---|
| OnePDF full text, 300 pages, glyph lists kept (`RetainGlyphs = true`) | 1 | 282 ms | 239 MiB |
| OnePDF full text, 300 pages, glyph lists kept (`RetainGlyphs = true`) | default | 126 ms | 258 MiB |
| OnePDF interpret one text-heavy page into a display list | 1 | 2.07 ms | 55 MiB |
| OnePDF interpret one vector-heavy page (about 60,000 segments) | 1 | 5.51 ms | 45 MiB |
| PDFium (Docnet.Core 2.6.0) full text, born-digital 300 pages | 1 | 626 ms | 43 MiB |
| PDFium full text, 40-page scan with OCR layer | 1 | 31.9 ms | 52 MiB |
| PDFium full text, CJK (120 pages) | 1 | 410 ms | 42 MiB |
| mutool 1.23.10 (`mutool draw -F txt`, process start included) full text, born-digital 300 pages | 1 | 261 ms | 45 MiB |
| mutool full text, 40-page scan with OCR layer | 1 | 43.2 ms | 43 MiB |
| mutool full text, CJK (120 pages) | 1 | 188 ms | 44 MiB |

Whole-document extraction drops each page's glyph list by default to keep long documents small; keeping them costs time and
about 2.3× the peak memory on the 300-page file (single-page extraction keeps them).

**PDFium and mutool use less peak memory than OnePDF.** On born-digital text, PDFium peaks at 43 MiB and mutool at 45 MiB against
OnePDF's 104 MiB at degree 1 (112 MiB at the default degree); on the scan and CJK files the gap is smaller (PDFium 52 and 42 MiB,
mutool 43 and 44 MiB, OnePDF 56 and 66 MiB). The PDFium figures go through Docnet.Core at one thread; the mutool figures include
starting its process, and its peak includes the child process.

**Method.** Measured on a dedicated workstation (AMD Ryzen 9 7950X3D, 16 cores / 32 threads, Linux Mint 22.3 x64, .NET SDK
10.0.402, runtime .NET 10.0.13); other jobs were held off during the run. Times are BenchmarkDotNet 0.15.8 means with the default job and
`[MemoryDiagnoser]`. Peak memory is the process's maximum resident set (`/usr/bin/time -v`), one cold process per row, and includes
the .NET runtime itself, so the differences matter more than the absolute figures. Load average
(1 minute) was 1.18 at the start, 1.40 when BenchmarkDotNet finished and 1.53 at the end, and stayed between 1.06 and 2.83 in the
30-second trace during the run. Inputs and the benchmark project are in [bench/](https://github.com/recursive-ai-oss/onepdf-csharp/blob/main/bench/README.md); the files are generated by
`tools/corpus/make_bench_inputs.py`. The mutool rows come from a second run on the same machine and commit (load 1.25 at the start, at most 1.31). The two interpretation rows were re-measured for 1.9.0 on the same machine (load 2.65 at the start and 4.70 at the end of that part, the benchmark itself). Results are for these files on this machine; yours will differ.

## Layout

`OnePdf.Layout` against [MigraDoc](https://github.com/empira/MigraDoc) (PDFsharp-MigraDoc 6.2.4) producing the same documents,
one document per operation unless noted. Time and allocation are BenchmarkDotNet means; peak is the process's maximum resident set,
one fresh process per row, median of three.

| Row | OnePDF time | MigraDoc time | OnePDF allocated | MigraDoc allocated | OnePDF peak | MigraDoc peak |
|---|---|---|---|---|---|---|
| Invoice, 1 page | 1.01 ms | 1.30 ms | 0.96 MB | 1.97 MB | 49 MiB | 50 MiB |
| Report, 50 pages (tables, images, headers, page X of Y) | 37.1 ms | 175 ms | 30.8 MB | 188 MB | 87 MiB | 127 MiB |
| Table, 10,000 rows (about 250 pages, repeated header) | 362 ms | 1,191 ms | 357 MB | 574 MB | 146 MiB | 291 MiB |
| Book, 500 pages, justified | 317 ms | 496 ms | 216 MB | 1,099 MB | 109 MiB | 177 MiB |
| 32 invoices concurrently | 9.99 ms | 51.7 ms | 30.8 MB | 74.9 MB | 99 MiB | 111 MiB |

Information rows (not part of the comparison above):

| Row | OnePDF | MigraDoc |
|---|---|---|
| First invoice in a fresh process, JIT included | 103 ms, 49 MiB | 108 ms, 50 MiB |
| First invoice in a fresh NativeAOT process | 4 ms, 12 MiB | — (not NativeAOT-compatible) |
| Mixed scripts (Latin, Arabic, Devanagari), 20 pages | 129 ms, 66 MiB | 35.7 ms, 100 MiB |
| Book, 500 pages, with Knuth–Plass line breaking (`LineBreakMode.KnuthPlass`) | 333 ms, 262 MB allocated | — |
| Output size: invoice / report / table / book | 26 KB / 300 KB / 2.0 MB / 1.6 MB | 39 KB / 268 KB / 1.2 MB / 1.7 MB |

The first document in a fresh process, JIT included, takes 103 ms against MigraDoc's 108 ms; published as NativeAOT, OnePDF's
first document takes 4 ms. **MigraDoc does not shape these scripts:** in the mixed-scripts
row it draws Arabic and Devanagari characters unshaped, so it measures layout of the same characters, not the same
glyphs. OnePDF's documents are tagged by default; the table's 2.0 MB is mostly its structure tree (about 90,000 elements, one per cell
and paragraph), which MigraDoc does not write.

[iText](https://itextpdf.com/) 9.8.0 (AGPL-3.0 or commercial) ran as an information row: 5.19 ms for the invoice, 154 ms for the report,
2,771 ms for the table, 765 ms for the book. Method, inputs and the licence notes are in
[bench/OnePdf.Layout.Benchmarks](https://github.com/recursive-ai-oss/onepdf-csharp/blob/main/bench/OnePdf.Layout.Benchmarks/README.md).
Same machine as above (Ryzen 9 7950X3D, 32 threads, .NET SDK 10.0.402, runtime 10.0.13), other jobs held off: load average 0.02
at the start, at most 2.65 during the run (the benchmark itself) and at the end.

## Text extraction quality

Character error rate on content (order-free) and reading-order error, in percent, lower is better. PdfPig is shown as its default
`Page.Text` and as its documented layout pipeline (Docstrum blocks plus unsupervised reading order); on the real-world set the
PdfPig figure is the better of the two for each metric and category, best of 8 runs.

| Generated set (62 files, exact truth) | Content error | Reading-order error |
|---|---|---|
| **OnePDF** | **0.1** | **0.7** |
| PdfPig, default | 21.9 | 22.7 |
| PdfPig, layout pipeline | 5.6 | 10.7 |

| Real-world set (92 files, 11 categories) | Content error | Reading-order error |
|---|---|---|
| **OnePDF** | **4.6** | **8.2** |
| PdfPig, best of default and layout | 13.5 | 36.5 |

The OnePDF rows were re-measured on 2026-12-11 with `tools/OnePdf.Quality all --set all` on the committed sets, at source commit 5e2039a (release 1.27.0 plus docs); the PdfPig rows are the recorded bar and were unchanged by that run. How it is measured, and the per-category tables: [tools/OnePdf.Quality](https://github.com/recursive-ai-oss/onepdf-csharp/blob/main/tools/OnePdf.Quality/README.md) and
[testdata/realworld](https://github.com/recursive-ai-oss/onepdf-csharp/blob/main/testdata/realworld/README.md). Reference text is the PDF's text layer in logical order, so an extractor that
emits right-to-left text in visual order scores worse by design.

## Robustness

Over the test data and three public corpora, GovDocs1 (5,767 files), a 5,000-file sample of SafeDocs CC-MAIN-2021-31 and the veraPDF
corpus (2,906 files; fetched by script, not committed), PdfPig opened no file that OnePDF failed to open, and OnePDF opened 20 files PdfPig did not. A sweep that
opens each file, extracts all text and interprets every page, with default options, found 0 crashes and 0 hangs (slowest page 0.40 s,
highest peak memory 889 MiB). The 13 fuzz targets (parser, document and repair, typed model, interpreter, filters, CCITT, decryption, PDF fonts, font programs,
CMaps, shadings, Type 4 functions and text extraction) each ran 600 s under libFuzzer with no findings.

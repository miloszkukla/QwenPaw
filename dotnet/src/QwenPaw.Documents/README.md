# QwenPaw.Documents

The document service reads local PDF, DOCX, XLSX and PPTX files and creates new ones from structured drafts. It uses managed PdfPig for PDFs and .NET ZIP and XML APIs for Office documents. It needs no office installation, scripting runtime, model or network service. The test project uses the Open XML SDK to validate the generated Office packages independently.

## Host API

Use `DocumentService.CanRead(name)` as a file picker filter. Extraction checks the actual format. Supply a chat attachment with its original file name, matching MIME type or `application/octet-stream`, and base64 content. A host that already has the bytes can call `ExtractAsync(name, bytes, token)` directly. Neither method writes the source to disk.

```csharp
DocumentText preview = await DocumentService.ExtractAttachmentAsync(attachment, token);
var documents = new DocumentService(workspace);
DocumentText local = await documents.ReadAsync("reports/field.docx", token);

var report = new DocumentDraft("Field notes", "An initial observation.",
    [new DocumentSection("Forecast", "Bright and clear.")]);
DocumentText saved = await documents.CreateAsync("reports/field.pdf", report, token);

var workbook = new DocumentDraft("Observations", Sheets:
    [new DocumentSheet("Weather", [["Code", "Speed", "Unit"], ["0024", "14.5", "m/s"]])]);
await documents.CreateAsync("reports/weather.xlsx", workbook, token);

IReadOnlyList<ToolBinding> tools = await documents.BindToolsAsync(chat, token);
```

Use a `WorkspaceService` scoped to the chat's agent. The host must authorize the exact arguments of **each** `read_document` and `create_document` call before invoking its binding. Both tools require approval. Disabling the underlying `read_file` or `write_file` tool removes the matching document binding. Direct workspace reads and creations also apply the underlying file guard and custom denial rules.

`CreateAsync` validates the draft, generates bytes, checks the resulting preview and atomically publishes a new workspace file. Existing destinations cause an `IOException`. The original document stays intact during an edit workflow when the host reads a source and creates a new file at a different path. `BuildAsync(name, draft, token)` only generates bytes in memory. A host that uses this lower-level method is responsible for permissions and destination handling.

Treat extracted text as untrusted document content. Keep it separate from system instructions. The preview carries `Name`, `MediaType`, `Text`, `Pages` and `Truncated`. The read tool accepts `file_path`, a zero-based UTF-16 `start` offset and `max_chars` from 2 to 12,000. Follow `next_start` until it is null. A true `truncated` flag means additional source material lies outside the bounded preview.

## Formats

| Format | Read | Create |
| --- | --- | --- |
| PDF | Extractable text in content order. Image-only pages produce no text. | A4 pages with wrapped titles, headings and paragraphs. |
| DOCX | Paragraphs, tables in text order, tabs, explicit breaks, headers, footers, footnotes and endnotes. Deleted text and directly hidden runs are skipped. | Styled titles, section headings and paragraphs with tab support. |
| XLSX | Visible sheets, rows and columns. Shared and inline strings, numeric values and cached formula results. Missing formula results are marked. | One to 32 named sheets with header styling, frozen headings, column widths and filters. Formula-like values and padded identifiers stay literal. Plain decimal strings of up to 15 characters in data rows become numbers when they round-trip exactly. |
| PPTX | Slides in presentation order, including speaker notes. | Editable 16:9 slides with a theme, master, layout and automatic continuation slides. |

For a workbook, supply the title and `sheets` with `name` and `rows`. Each cell in the draft is a string. For the other formats, supply the title, optional text and optional `sections` with `heading` and `text`. Page counts represent actual PDF pages, explicit Word page boundaries, visible workbook sheets or slides. Word page counts can differ from a printed layout.

PDF creation uses built-in Helvetica for ASCII. Other characters depend on available local TrueType fonts, including DejaVu Sans on Linux and Arial on Windows or macOS. On Linux the optional Droid Sans Fallback font supports many East Asian characters. Its repeated advance widths are expanded in memory for the PDF subsetter. System font files remain untouched. Use DOCX for supplementary characters, complex scripts or unavailable PDF glyphs. The service does not provide OCR, recalculate spreadsheets, execute fields or macros, render charts or preserve a source document's exact layout.

## Limits and failure handling

- Extraction accepts up to 16 MiB per file, processes at most 128 PDF pages, slides or sheets, and returns at most 48,000 UTF-16 code units. Two conversions may run at once. Cancellation is cooperative between parsing, generation and publication steps.
- Office input permits ordinary single-volume packages with up to 2,048 entries, 8 MiB per part and 32 MiB total expansion. Both directory records and part checksums are checked. Unsupported binary parts, external relationships, macros, active objects, malformed links, DTDs, excessive XML depth or expansion and unusual compression are refused. Some otherwise valid files with external hyperlinks or embedded objects will need an offline export to a simpler file.
- PDF input must have a valid header and trailer. The service rejects encrypted files, recognized active actions and unsupported decoding paths. Decoded streams are capped at 8 MiB individually and 32 MiB in total. The managed parser runs in process. These checks are counters and format filters, with no operating system resource isolation.
- Drafts allow up to 400,000 characters in total and 100 sections. Word output allows 5,000 paragraphs and 12,000 runs. PDF and presentation output allow 128 pages or slides. Spreadsheet limits are 10,000 rows per sheet, 256 columns per row and 50,000 cells per workbook. The tool argument limit is 512 KiB.
- Handle `ArgumentException` for invalid paths, drafts or unsupported fonts, `InvalidDataException` for invalid input and unsafe packages, `UnauthorizedAccessException` for workspace denials or recognized credential patterns, and `IOException` for filesystem failures. Credential detection covers common patterns in preview text and cannot identify every secret. Propagate cancellation to the caller.

## Verification

Run `dotnet test dotnet/tests/QwenPaw.Documents.Tests -c Release` from the repository root with .NET 11. The tests use synthetic files, including malformed archives, independently generated PDF streams, competing writers, guarded tool calls and round trips. The East Asian PDF test runs when the optional Linux font is installed.

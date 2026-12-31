using System.Xml;
using QwenPaw.Core;
using QwenPaw.Workspace;

namespace QwenPaw.Documents;

/// <summary>Local document conversion and extraction. No Office process, shell, network or embedded content execution.</summary>
public sealed partial class DocumentService(WorkspaceService workspace)
{
    public const int MaxInputBytes = 16 * 1024 * 1024;
    public const int MaxCharacters = 48_000;
    public const int MaxPages = 128;
    private static readonly SemaphoreSlim Workers = new(2, 2);
    private readonly WorkspaceService workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));

    public static bool CanRead(string fileName) => !string.IsNullOrWhiteSpace(fileName) &&
        Path.GetExtension(fileName).ToLowerInvariant() is ".docx" or ".xlsx" or ".pptx" or ".pdf";

    public static string MediaType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".pdf" => "application/pdf",
        _ => throw new ArgumentException("Choose a PDF, DOCX, XLSX or PPTX document.")
    };

    private static string Name(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string name = Path.GetFileName(path.Replace('\\', '/'));
        if (!CanRead(name) || name.Length > 255 || name.Any(char.IsControl))
            throw new ArgumentException("Choose a supported document with a valid file name.");
        return name;
    }

    public static async Task<DocumentText> ExtractAttachmentAsync(Attachment attachment,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        cancellationToken.ThrowIfCancellationRequested();
        string name = Name(attachment.Name);
        if (!string.IsNullOrWhiteSpace(attachment.MediaType) &&
            !string.Equals("application/octet-stream", attachment.MediaType, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(MediaType(name), attachment.MediaType, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The attachment type does not match the document name.");
        if (string.IsNullOrEmpty(attachment.DataBase64) || attachment.DataBase64.Length > (MaxInputBytes + 2) / 3 * 4)
            throw new InvalidDataException("Choose a nonempty document up to 16 MiB.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(attachment.DataBase64); }
        catch (FormatException ex) { throw new InvalidDataException("Invalid attachment encoding.", ex); }
        return await ExtractAsync(name, bytes, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<DocumentText> ExtractAsync(string fileName, byte[] data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        cancellationToken.ThrowIfCancellationRequested();
        string name = Name(fileName);
        if (data.Length is 0 or > MaxInputBytes)
            throw new InvalidDataException("Choose a nonempty document up to 16 MiB.");
        await Workers.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                var bytes = data.ToArray();
                var text = new TextBudget();
                string extension = Path.GetExtension(name).ToLowerInvariant();
                int pages = extension == ".pdf"
                    ? PdfFiles.Read(bytes, text, cancellationToken)
                    : OfficeReader.Read(bytes, extension, text, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                string content = text.ToString();
                if (WorkspaceService.ContainsCredentials(content))
                    throw new UnauthorizedAccessException("This document appears to contain credentials.");
                return new DocumentText(name, MediaType(name), content, pages, text.Truncated);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not InvalidDataException and not UnauthorizedAccessException and not OutOfMemoryException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidDataException("The document is damaged, unsupported or contains active content.", ex);
        }
        finally { Workers.Release(); }
    }

    public async Task<DocumentText> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Name(path);
        CheckAccess(path);
        byte[] source = await workspace.ReadBytesAsync(path, cancellationToken).ConfigureAwait(false);
        return await ExtractAsync(path, source, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<byte[]> BuildAsync(string fileName, DocumentDraft draft, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        string extension = Path.GetExtension(Name(fileName)).ToLowerInvariant();
        await Workers.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                draft = Snapshot(draft, extension);
                byte[] result = extension == ".pdf" ? PdfFiles.Create(draft, cancellationToken)
                    : OfficeWriter.Create(draft, extension, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Length > MaxInputBytes)
                    throw new InvalidDataException("The finished document exceeds 16 MiB.");
                return result;
            }, cancellationToken).ConfigureAwait(false);
        }
        finally { Workers.Release(); }
    }

    /// <summary>Publish only after a successful read-back. Existing files are never replaced.</summary>
    public async Task<DocumentText> CreateAsync(string path, DocumentDraft draft, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        draft = Snapshot(draft, Path.GetExtension(Name(path)).ToLowerInvariant());
        CheckAccess(path, draft);
        var bytes = await BuildAsync(path, draft, cancellationToken).ConfigureAwait(false);
        var preview = await ExtractAsync(path, bytes, cancellationToken).ConfigureAwait(false);
        await workspace.CreateBytesAsync(path, bytes, cancellationToken).ConfigureAwait(false);
        return preview;
    }

    private static DocumentDraft Snapshot(DocumentDraft draft, string extension)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (draft.Sections?.Length > 100 || draft.Sheets?.Length > 32)
            throw new ArgumentException("Limit a document to 100 sections or 32 sheets.");
        draft = draft with { Sections = draft.Sections?.ToArray(), Sheets = draft.Sheets?.ToArray() };
        int length = 0;
        void Check(string value, int max, bool required = false)
        {
            if (value == null || value.Length > max || required && string.IsNullOrWhiteSpace(value) ||
                (length += value.Length) > 400_000)
                throw new ArgumentException("Check the draft fields and document size.");
            try { XmlConvert.VerifyXmlChars(value); }
            catch (XmlException ex) { throw new ArgumentException("Unsupported characters in the document.", ex); }
        }

        Check(draft.Title, 160, true);
        Check(draft.Text, 128_000);
        if (extension == ".xlsx")
        {
            if (draft.Sheets is not { Length: > 0 and <= 32 } || draft.Sections is { Length: > 0 } || draft.Text.Length > 0)
                throw new ArgumentException("Provide one to 32 named sheets and rows for a workbook.");
            int cells = 0;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < draft.Sheets.Length; i++)
            {
                var sheet = draft.Sheets[i];
                if (sheet == null || sheet.Rows is not { Length: > 0 and <= 10_000 })
                    throw new ArgumentException("Each sheet needs between one and 10,000 rows.");
                Check(sheet.Name, 31, true);
                if (sheet.Name.IndexOfAny(['\\', '/', '?', '*', '[', ']', ':']) >= 0 ||
                    sheet.Name.StartsWith('\'') || sheet.Name.EndsWith('\'') || !names.Add(sheet.Name))
                    throw new ArgumentException("Choose a unique, valid Excel sheet name.");
                var rows = sheet.Rows.ToArray();
                draft.Sheets[i] = sheet with { Rows = rows };
                for (int j = 0; j < rows.Length; j++)
                {
                    var row = rows[j];
                    if (row is not { Length: > 0 and <= 256 } || (cells += row.Length) > 50_000)
                        throw new ArgumentException("Limit a row to 256 columns and a workbook to 50,000 cells.");
                    rows[j] = row.ToArray();
                    foreach (string value in rows[j]) Check(value, 32_767);
                }
            }
        }
        else
        {
            if (draft.Sheets is { Length: > 0 } || draft.Sections?.Length > 100)
                throw new ArgumentException("Use title, text and up to 100 sections for a document.");
            foreach (var part in draft.Sections ?? [])
            {
                if (part == null) throw new ArgumentException("Choose valid document sections.");
                Check(part.Heading, 160, true);
                Check(part.Text, 64_000);
            }
        }
        return draft;
    }
}

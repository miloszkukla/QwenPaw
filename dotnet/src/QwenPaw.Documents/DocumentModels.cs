namespace QwenPaw.Documents;

/// <summary>Pages counts logical pages for DOCX, visible sheets for XLSX and slides for PPTX.</summary>
public sealed record DocumentText(string Name, string MediaType, string Text, int Pages, bool Truncated);

public sealed record DocumentSection(string Heading, string Text);
public sealed record DocumentSheet(string Name, string[][] Rows);
public sealed record DocumentDraft(string Title, string Text = "", DocumentSection[]? Sections = null, DocumentSheet[]? Sheets = null);

internal sealed class TextBudget
{
    private readonly System.Text.StringBuilder text = new();
    public bool Truncated { get; set; }
    public bool Full => Truncated || text.Length >= DocumentService.MaxCharacters;
    public void Add(string? value)
    {
        if (Truncated || string.IsNullOrEmpty(value)) return;
        int length = Math.Min(value.Length, DocumentService.MaxCharacters - text.Length);
        if (length < value.Length)
        {
            Truncated = true;
            if (length > 0 && char.IsHighSurrogate(value[length - 1])) length--;
        }
        text.Append(value, 0, length);
    }

    public void Line(string? value = null)
    {
        Add(value);
        Add("\n");
    }

    public override string ToString() => text.ToString().TrimEnd();
}

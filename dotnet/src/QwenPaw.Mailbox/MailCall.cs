using System.Globalization;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Mailbox;

internal sealed record Operation(string Name, string Description, string[] Required, string[] Optional)
{
    internal ToolDefinition Definition()
    {
        var properties = Required.Concat(Optional).ToDictionary(key => key, key => key switch
        {
            "limit" or "offset" or "days" or "uidvalidity" => (object)new { type = "integer" },
            "to" or "cc" or "bcc" or "uids" or "labels" or "add_labels" or "remove_labels" =>
                new { type = "array", items = new { type = "string" } },
            _ => new { type = "string" }
        });
        var schema = JsonSerializer.Serialize(new { type = "object", properties, required = Required, additionalProperties = false });
        return new(Name, Description, schema, RequiresApproval: true);
    }
}

internal sealed class MailCall
{
    private readonly Dictionary<string, string[]> _values = [];
    internal string Name { get; }

    internal MailCall(Operation operation, ToolCall call)
    {
        Name = operation.Name;
        if (Name != call.Name || call.Arguments is not { Length: > 0 and <= 131072 })
            throw Invalid();
        var args = JsonElement.Parse(call.Arguments, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
        if (args.ValueKind != JsonValueKind.Object)
            throw Invalid();
        foreach (var prop in args.EnumerateObject())
        {
            var key = prop.Name;
            bool mandatory = operation.Required.Contains(key);
            if (!mandatory && !operation.Optional.Contains(key))
                throw Invalid();
            var value = prop.Value;
            if (value.ValueKind == JsonValueKind.Null && !mandatory)
                continue;
            bool list = key is "to" or "cc" or "bcc" or "uids" or "labels" or "add_labels" or "remove_labels";
            var values = (value.ValueKind, list) switch
            {
                (JsonValueKind.String, true) => value.GetString()!.Split(','),
                (JsonValueKind.Array, true) when value.GetArrayLength() <= 100 =>
                    value.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString()! : throw Invalid()).ToArray(),
                (JsonValueKind.String, false) => [value.GetString()!],
                (JsonValueKind.Number, false) when key is "limit" or "offset" or "days" or "uidvalidity" or "uid" =>
                    [value.GetRawText()],
                _ => throw Invalid()
            };
            if (values.Length > 100 || mandatory && values.Length == 0)
                throw Invalid();
            for (int i = 0; i < values.Length; i++)
            {
                string field = key == "body" ? values[i] : values[i].Trim();
                int max = key switch { "body" => 65536, "subject" => 998, "save_path" => 2048, _ => 512 };
                if (field.Length > max || string.IsNullOrWhiteSpace(field) && (mandatory || list) ||
                    values[i].Any(c => char.IsControl(c) && !(key == "body" && c is '\r' or '\n' or '\t')))
                    throw Invalid();
                values[i] = field;
            }
            if (values.Length > 0 && (list || values[0].Length != 0))
                _values.Add(key, values);
        }
        if (operation.Required.Any(key => !_values.ContainsKey(key)))
            throw Invalid();
        if (Get("uid") is { } uid)
            _ = ParseUid(uid);
        if (Get("uidvalidity") is { } validity)
            _ = ParseUid(validity);
        foreach (var id in Many("uids"))
            _ = ParseUid(id);
        foreach (string date in new[] { "since", "before", "after" })
            _ = Date(date);
        _ = Limit;
        _ = Offset;
        _ = Int("days", 30, 1, 365);
    }

    internal string? Get(string key) => _values.GetValueOrDefault(key)?.FirstOrDefault();
    internal string this[string key] => Get(key) ?? throw Invalid();
    internal string[] Many(string key) => _values.GetValueOrDefault(key) ?? [];
    internal string Folder => Get("folder") ?? "INBOX";
    internal uint Uid => ParseUid(this["uid"]);
    internal uint? Validity => Get("uidvalidity") is { } value ? ParseUid(value) : null;
    internal int Limit => Int("limit", 20, 1, 100);
    internal int Offset => Int("offset", 0, 0, 10_000_000);

    internal static uint ParseUid(string id) =>
        uint.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out uint value) && value > 0 ? value : throw Invalid();

    internal int Int(string key, int fallback, int min, int max) => Get(key) is not { } raw ? fallback :
        int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int value) && value >= min && value <= max
            ? value : throw Invalid();

    internal DateTime? Date(string key) => Get(key) is not { } raw ? null :
        DateTime.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : throw Invalid();

    private static MailboxException Invalid() => new("Invalid mailbox tool arguments. Check field names, limits, dates and UIDs.");
}

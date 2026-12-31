using System.Text.Json;

namespace QwenPaw.Plugins;

/// <summary>A bounded, local subset of JSON Schema. External references and unknown assertions fail closed.</summary>
internal static class PluginSchema
{
    internal static void Check(JsonElement schema, int depth = 0)
    {
        if (depth > 12 || schema.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("A plugin tool schema must be a bounded object.");
        string type = schema.Required("type");
        if (depth == 0 && type != "object" || type is not ("object" or "array" or "integer" or "number" or "boolean" or "string" or "null"))
            throw new InvalidDataException("Unsupported plugin parameter type.");
        foreach (var member in schema.EnumerateObject())
        {
            switch (member.Name)
            {
                case "type" or "title" or "description" or "examples" or "default" or "$schema": break;
                case "properties" or "required" when type == "object": break;
                case "additionalProperties" when type == "object" && member.Value.ValueKind is JsonValueKind.True or JsonValueKind.False: break;
                case "items" when type == "array":
                    Check(member.Value, depth + 1);
                    break;
                case "enum" when member.Value.ValueKind == JsonValueKind.Array && member.Value.GetArrayLength() > 0: break;
                case "minimum" or "maximum" when type is "integer" or "number" && member.Value.ValueKind == JsonValueKind.Number: break;
                case "minLength" or "maxLength" when type == "string" && Size(member.Value): break;
                case "minItems" or "maxItems" when type == "array" && Size(member.Value): break;
                default: throw new InvalidDataException("Unsupported plugin schema keyword or value.");
            }
        }
        if (type == "object")
        {
            var properties = schema.Field("properties");
            if (properties.ValueKind != JsonValueKind.Object || schema.Names("required").Any(x => !properties.TryGetProperty(x, out _)))
                throw new InvalidDataException("A tool needs object properties for all required fields.");
            foreach (var property in properties.EnumerateObject())
                Check(property.Value, depth + 1);
        }
    }

    private static bool Size(JsonElement element) => element.ValueKind == JsonValueKind.Number &&
        element.TryGetInt32(out int n) && n >= 0;

    internal static void Validate(JsonElement schema, JsonElement value)
    {
        static void Require(bool ok)
        {
            if (!ok)
                throw new InvalidDataException("Arguments do not match the reviewed tool schema.");
        }

        string type = schema.Required("type");
        Require(type switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            "number" => value.ValueKind == JsonValueKind.Number && double.IsFinite(value.GetDouble()),
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => value.ValueKind == JsonValueKind.Null,
            _ => false
        });
        if (schema.TryGetProperty("enum", out var choices))
            Require(choices.EnumerateArray().Any(option => JsonElement.DeepEquals(option, value)));
        if (type == "object")
        {
            foreach (string key in schema.Names("required"))
                Require(value.TryGetProperty(key, out _));
            var properties = schema.Field("properties");
            foreach (var member in value.EnumerateObject())
            {
                if (properties.TryGetProperty(member.Name, out var property))
                    Validate(property, member.Value);
                else
                    Require(schema.Field("additionalProperties").ValueKind != JsonValueKind.False);
            }
        }
        if (type == "array" && schema.TryGetProperty("items", out var elements))
        {
            foreach (var element in value.EnumerateArray())
                Validate(elements, element);
        }
        if (type is "string" or "array")
        {
            int length = type == "array" ? value.GetArrayLength() : value.GetString()!.EnumerateRunes().Count();
            string suffix = type == "array" ? "Items" : "Length";
            if (schema.TryGetProperty("min" + suffix, out var minimum))
                Require(length >= minimum.GetInt32());
            if (schema.TryGetProperty("max" + suffix, out var maximum))
                Require(length <= maximum.GetInt32());
        }
        if (type is "number" or "integer")
        {
            if (schema.TryGetProperty("minimum", out var minimum))
                Require(value.GetDouble() >= minimum.GetDouble());
            if (schema.TryGetProperty("maximum", out var maximum))
                Require(value.GetDouble() <= maximum.GetDouble());
        }
    }
}

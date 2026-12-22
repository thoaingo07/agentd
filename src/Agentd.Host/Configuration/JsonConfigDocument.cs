using System.Text.Json;
using System.Text.Json.Nodes;

namespace Agentd.Host.Configuration;

/// <summary>
/// Reads and edits a settings document shaped like <c>agentd.json</c> (the <c>Agentd</c> section's keys) by configuration
/// path (<c>Models:Profiles:fable:Kind</c>): case-insensitive keys, numeric segments as array indexes. Shared by
/// <see cref="AgentdJsonFile"/> and <see cref="DatabaseConfigWriter"/>.
/// </summary>
internal static class JsonConfigDocument
{
    private static readonly JsonDocumentOptions s_read = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>The document, or null when <paramref name="json"/> isn't a JSON object. Comments and trailing commas are allowed.</summary>
    public static JsonObject? Parse(string json) => JsonNode.Parse(json, documentOptions: s_read) as JsonObject;

    /// <summary>The value at <paramref name="key"/> as text, or null when it's missing or a section.</summary>
    public static string? Value(JsonObject? root, string key) =>
        Find(root, key.Split(':')) is JsonValue value ? (value.TryGetValue<string>(out var text) ? text : value.ToJsonString()) : null;

    /// <summary>The names under <paramref name="section"/>, or null when the document hasn't that section.</summary>
    public static IReadOnlyList<string>? Children(JsonObject? root, string section) =>
        Find(root, section.Split(':')) is JsonObject node ? [.. node.Select(p => p.Key)] : null;

    private static JsonNode? Find(JsonNode? node, string[] path)
    {
        foreach (var segment in path)
        {
            node = node is null ? null : Child(node, segment);
        }

        return node;
    }

    /// <summary>Sets or removes one key. A numeric segment is an array index (<c>Users:0:Name</c>), like configuration.</summary>
    public static void Apply(JsonObject root, string key, string? value)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(key);
        var path = key.Split(':');
        JsonNode current = root;
        for (var i = 0; i < path.Length - 1; i++)
        {
            var next = Child(current, path[i]);
            if (next is not (JsonObject or JsonArray))
            {
                if (value is null)
                {
                    return;   // nothing to remove
                }

                next = Index(path[i + 1]) is null ? new JsonObject() : new JsonArray();
                SetChild(current, path[i], next);
            }

            current = next;
        }

        if (value is null)
        {
            RemoveChild(current, path[^1]);
        }
        else
        {
            SetChild(current, path[^1], JsonValue.Create(value));
        }
    }

    private static JsonNode? Child(JsonNode node, string segment) => node switch
    {
        JsonObject o => Property(o, segment) is { } name ? o[name] : null,
        JsonArray a => Index(segment) is { } i && i < a.Count ? a[i] : null,
        _ => null,
    };

    private static void SetChild(JsonNode node, string segment, JsonNode value)
    {
        if (node is JsonObject o)
        {
            o[Property(o, segment) ?? segment] = value;
            return;
        }

        var array = (JsonArray)node;
        var index = Index(segment) ?? throw new ArgumentException($"'{segment}' isn't an array index.", nameof(segment));
        if (index < array.Count)
        {
            array[index] = value;
        }
        else if (index == array.Count)
        {
            array.Add(value);
        }
        else
        {
            throw new ArgumentException($"Index {index} would leave a gap (the array has {array.Count} items).", nameof(segment));
        }
    }

    private static void RemoveChild(JsonNode node, string segment)
    {
        if (node is JsonObject o && Property(o, segment) is { } name)
        {
            o.Remove(name);
        }
        else if (node is JsonArray a && Index(segment) is { } i && i < a.Count)
        {
            a.RemoveAt(i);
        }
    }

    private static int? Index(string segment) =>
        int.TryParse(segment, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var i) ? i : null;

    private static string? Property(JsonObject o, string name) =>
        o.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
}

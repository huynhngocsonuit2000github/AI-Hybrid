using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace FactoryCentral.Domain.Requirements;

/// <summary>
/// Deterministic canonical JSON serializer and SHA-256 hasher for Contract V2 approved requirements.
/// Excludes top-level "payloadHash" and "approval" (detached approval metadata),
/// recursively sorts all JSON object property keys lexicographically (Ordinal),
/// preserves array element order, and emits compact UTF-8 JSON matching JavaScript JSON.stringify.
/// </summary>
public static class CanonicalJsonHasher
{
    private static readonly HashSet<string> ExcludedTopLevelFields = new(StringComparer.Ordinal)
    {
        "payloadHash",
        "approval"
    };

    public static string CanonicalizeForHash(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return CanonicalizeForHash(doc.RootElement);
    }

    public static string CanonicalizeForHash(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Approved requirement payload must be a JSON object.");

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions
        {
            Indented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
        {
            WriteCanonicalElement(writer, root, isTopLevel: true);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static string ComputePayloadHash(string json)
    {
        var canonical = CanonicalizeForHash(json);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(bytes);
    }

    public static string ComputePayloadHash(JsonElement root)
    {
        var canonical = CanonicalizeForHash(root);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexStringLower(bytes);
    }

    public static string ComputeCorrelationKey(string projectId, string requirementId, int version, string taskId)
    {
        var raw = $"{projectId.Trim()}:{requirementId.Trim()}:v{version}:{taskId.Trim()}";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
        return hash[..24];
    }

    private static void WriteCanonicalElement(Utf8JsonWriter writer, JsonElement element, bool isTopLevel)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var props = element.EnumerateObject()
                    .Where(p => !isTopLevel || !ExcludedTopLevelFields.Contains(p.Name))
                    .OrderBy(p => p.Name, StringComparer.Ordinal);
                foreach (var prop in props)
                {
                    writer.WritePropertyName(prop.Name);
                    WriteCanonicalElement(writer, prop.Value, isTopLevel: false);
                }
                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonicalElement(writer, item, isTopLevel: false);
                }
                writer.WriteEndArray();
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FactoryCentral.Domain.Requirements;

/// <summary>
/// Deterministic canonical JSON serializer and SHA-256 hasher aligned with the Contract V2
/// specification in application-factory-knowledge (scripts/requirement-v2.cjs).
/// </summary>
public static class CanonicalJsonHasher
{
    private static readonly HashSet<string> ExcludedHashFields = new(StringComparer.Ordinal)
    {
        "status",
        "payloadHash",
        "approval"
    };

    private static readonly UTF8Encoding StrictUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static string DecodeStrictUtf8WithoutBom(byte[] rawBytes)
    {
        ArgumentNullException.ThrowIfNull(rawBytes);
        if (rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF)
            throw new ArgumentException("UTF-8 BOM is not allowed in canonical approved requirement files.");
        return StrictUtf8NoBom.GetString(rawBytes);
    }

    public static string CanonicalizeForHash(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return CanonicalizeForHash(doc.RootElement);
    }

    public static string CanonicalizeForHash(JsonElement root)
        => SerializeCanonical(root, excludeHashEnvelopeFields: true);

    public static string CanonicalizeFull(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return CanonicalizeFull(doc.RootElement);
    }

    public static string CanonicalizeFull(JsonElement root)
        => SerializeCanonical(root, excludeHashEnvelopeFields: false);

    public static string ComputePayloadHash(string json)
    {
        var canonical = CanonicalizeForHash(json);
        return ComputeSha256Hex(canonical);
    }

    public static string ComputePayloadHash(JsonElement root)
    {
        var canonical = CanonicalizeForHash(root);
        return ComputeSha256Hex(canonical);
    }

    public static string ComputeSha256Hex(string utf8Text)
    {
        var bytes = StrictUtf8NoBom.GetBytes(utf8Text);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    public static string ComputeCorrelationKey(string projectId, string requirementId, int version, string taskId)
    {
        var raw = BuildCorrelationToken(projectId, requirementId, version, taskId);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
        return hash[..24];
    }

    public static string BuildCorrelationToken(string projectId, string requirementId, int version, string taskId)
        => $"factory:{projectId.Trim()}:{requirementId.Trim()}:v{version}:{taskId.Trim()}";

    public static string BuildApprovalStatement(string requirementId, int version, string payloadHash)
        => $"APPROVE {requirementId} v{version} sha256:{payloadHash}";

    private static string SerializeCanonical(JsonElement root, bool excludeHashEnvelopeFields)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Approved requirement payload must be a JSON object.");

        var sb = new StringBuilder(4096);
        WriteElement(sb, root, isTopLevel: true, excludeHashEnvelopeFields);
        return sb.ToString();
    }

    private static void WriteElement(StringBuilder sb, JsonElement element, bool isTopLevel, bool excludeHashEnvelopeFields)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                sb.Append('{');
                var props = element.EnumerateObject()
                    .Where(p => !isTopLevel || !excludeHashEnvelopeFields || !ExcludedHashFields.Contains(p.Name))
                    .OrderBy(p => p.Name, StringComparer.Ordinal);
                bool firstProp = true;
                foreach (var prop in props)
                {
                    if (!firstProp) sb.Append(',');
                    firstProp = false;
                    WriteCanonicalString(sb, prop.Name);
                    sb.Append(':');
                    WriteElement(sb, prop.Value, isTopLevel: false, excludeHashEnvelopeFields: false);
                }
                sb.Append('}');
                break;

            case JsonValueKind.Array:
                sb.Append('[');
                bool firstItem = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!firstItem) sb.Append(',');
                    firstItem = false;
                    WriteElement(sb, item, isTopLevel: false, excludeHashEnvelopeFields: false);
                }
                sb.Append(']');
                break;

            case JsonValueKind.String:
                WriteCanonicalString(sb, element.GetString() ?? string.Empty);
                break;

            case JsonValueKind.Number:
                if (!element.TryGetInt64(out var intVal))
                    throw new ArgumentException("Only safe integer decimal numbers are allowed in canonical Contract V2 payloads.");
                sb.Append(intVal.ToString(CultureInfo.InvariantCulture));
                break;

            case JsonValueKind.True:
                sb.Append("true");
                break;

            case JsonValueKind.False:
                sb.Append("false");
                break;

            case JsonValueKind.Null:
                sb.Append("null");
                break;

            default:
                throw new ArgumentException($"Unsupported JSON value kind '{element.ValueKind}'.");
        }
    }

    private static void WriteCanonicalString(StringBuilder sb, string value)
    {
        // Reject unpaired UTF-16 surrogates identically to requirement-v2.cjs
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                    throw new ArgumentException("Unpaired Unicode surrogate is not allowed.");
                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                throw new ArgumentException("Unpaired Unicode surrogate is not allowed.");
            }
        }

        sb.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20)
                    {
                        sb.Append("\\u");
                        sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }
                    break;
            }
        }
        sb.Append('"');
    }
}

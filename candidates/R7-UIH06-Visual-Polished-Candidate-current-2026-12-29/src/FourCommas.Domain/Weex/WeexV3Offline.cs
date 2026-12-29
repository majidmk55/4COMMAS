using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FourCommas.Domain.Weex;

// Pure V3 signing primitive. Caller supplies exact encoded query and body bytes.
public static class WeexV3Signing
{
    public static string Sign(ReadOnlySpan<byte> secret, string timestamp, string method,
        string path, string query, ReadOnlySpan<byte> body)
    {
        if (secret.IsEmpty) throw new ArgumentException("Synthetic signing key required.", nameof(secret));
        if (method is null || method.ToUpperInvariant() is not ("GET" or "POST" or "PUT" or "DELETE"))
            throw new ArgumentException("Unsupported local method.", nameof(method));
        if (query is null || query.Any(char.IsControl) || query.StartsWith('?'))
            throw new ArgumentException("Expected encoded query without prefix.", nameof(query));
        if (string.IsNullOrEmpty(timestamp) || timestamp.Any(c => c < '0' || c > '9'))
            throw new ArgumentException("Expected decimal millisecond timestamp.", nameof(timestamp));
        if (string.IsNullOrEmpty(path) || !path.StartsWith("/capi/v3/", StringComparison.Ordinal) || path.Contains('?') || path.Contains('#') || path.Any(char.IsControl))
            throw new ArgumentException("Expected V3 path without query.", nameof(path));
        var prefix = Encoding.UTF8.GetBytes(timestamp + method.ToUpperInvariant() + path +
            (query.Length == 0 ? "" : "?" + query));
        var message = new byte[prefix.Length + body.Length];
        prefix.CopyTo(message, 0);
        body.CopyTo(message.AsSpan(prefix.Length));
        return Convert.ToBase64String(HMACSHA256.HashData(secret, message));
    }
}

// Conservative local acceptance policy. Parsing does not establish terminal closure.
public sealed record WeexV3Position(long Id, string Symbol, string Side, string MarginType,
    string SeparatedMode, long? SeparatedOpenOrderId)
{
    public static WeexV3Position Parse(JsonElement row, string expectedSymbol)
    {
        if (row.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in row.EnumerateObject())
                if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate position field.");
        }
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var id) ||
            id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var positionId) || positionId <= 0)
            throw new InvalidDataException("Position identity unavailable.");
        static string Read(JsonElement row, string name) =>
            row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()! : throw new InvalidDataException("Missing position field: " + name);
        var symbol = Read(row, "symbol");
        var side = Read(row, "side");
        var margin = Read(row, "marginType");
        var mode = Read(row, "separatedMode");
        if (string.IsNullOrEmpty(expectedSymbol) || symbol != expectedSymbol ||
            side is not ("LONG" or "SHORT") || margin is not ("CROSSED" or "ISOLATED") ||
            mode is not ("COMBINED" or "SEPARATED"))
            throw new InvalidDataException("Unknown or mismatched position scope.");
        long? opening = null;
        if (mode == "SEPARATED")
        {
            if (!row.TryGetProperty("separatedOpenOrderId", out var value) ||
                value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var orderId) || orderId <= 0)
                throw new InvalidDataException("Separated opening identity unavailable.");
            opening = orderId;
        }
        return new(positionId, symbol, side, margin, mode, opening);
    }
}

using System.Globalization;
using System.Text.Json;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    // SQL CE has typed result columns. JSON_EXTRACT returns text for
    // scalar and compound values, SQL NULL for JSON null or missing paths.
    static object ExtractJson(object input, object pathValue)
    {
        if (input is DBNull || pathValue is DBNull) return DBNull.Value;
        if (input is not string text || pathValue is not string path || !path.StartsWith('$'))
            throw new ArgumentException("Expected JSON text and a path starting with $.");
        using var document = JsonDocument.Parse(text);
        var current = document.RootElement;
        int pos = 1;
        while (pos < path.Length)
        {
            if (path[pos] == '.')
            {
                int start = ++pos;
                string key;
                if (pos < path.Length && path[pos] == '"')
                {
                    pos++;
                    while (pos < path.Length && path[pos] != '"')
                    {
                        if (path[pos] == '\\') pos++;
                        pos++;
                    }
                    if (pos >= path.Length) throw new ArgumentException("Unterminated JSON key.");
                    key = JsonSerializer.Deserialize<string>(path[start..++pos])!;
                }
                else
                {
                    while (pos < path.Length && path[pos] is not ('.' or '[')) pos++;
                    if (pos == start) throw new ArgumentException("Empty JSON key.");
                    key = path[start..pos];
                }
                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(key, out current))
                    return DBNull.Value;
            }
            else if (path[pos] == '[')
            {
                int close = path.IndexOf(']', ++pos);
                if (close < 0 || !int.TryParse(path.AsSpan(pos, close - pos), NumberStyles.None,
                    CultureInfo.InvariantCulture, out int index)) throw new ArgumentException("Invalid JSON index.");
                if (current.ValueKind != JsonValueKind.Array || index >= current.GetArrayLength()) return DBNull.Value;
                current = current[index];
                pos = close + 1;
            }
            else throw new ArgumentException("Invalid JSON path.");
        }
        return current.ValueKind switch
        {
            JsonValueKind.Null => DBNull.Value,
            JsonValueKind.String => current.GetString()!,
            _ => current.GetRawText()
        };
    }
}

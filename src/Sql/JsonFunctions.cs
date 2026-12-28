using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    readonly record struct JsonStep(string? Property, int Index = -1);
    sealed record JsonPath(string Text, bool Strict, bool Append, JsonStep[] Steps);

    static JsonPath ParseJsonPath(string path, string op)
    {
        int pos = 0;
        bool Prefix(string token)
        {
            if (!path.AsSpan(pos).StartsWith(token, StringComparison.OrdinalIgnoreCase)) return false;
            pos += token.Length;
            while (pos < path.Length && path[pos] == ' ') pos++;
            return true;
        }
        bool append = op == "JSON_MODIFY" && Prefix("append ");
        bool strict = op != "JSON_EXTRACT" && !Prefix("lax ") && Prefix("strict ");
        if (pos == path.Length || path[pos++] != '$') throw new ArgumentException("Expected a JSON path starting with $.");
        var steps = new List<JsonStep>();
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
                    while (pos < path.Length && path[pos] is not ('.' or '['))
                    {
                        if (op != "JSON_EXTRACT" && (char.IsWhiteSpace(path[pos]) || path[pos] is ']' or '"' or '*'))
                            throw new ArgumentException("Quote special JSON property names.");
                        pos++;
                    }
                    if (pos == start) throw new ArgumentException("Empty JSON key.");
                    key = path[start..pos];
                }
                steps.Add(new(key));
            }
            else if (path[pos] == '[')
            {
                int close = path.IndexOf(']', ++pos);
                if (close < 0 || !int.TryParse(path.AsSpan(pos, close - pos), NumberStyles.None,
                    CultureInfo.InvariantCulture, out int index)) throw new ArgumentException("Invalid JSON index.");
                steps.Add(new(null, index));
                pos = close + 1;
            }
            else throw new ArgumentException("Invalid JSON path.");
        }
        return new(path, strict, append, steps.ToArray());
    }

    static BoundScalar BindJson(string op, BoundScalar[] operands, bool fragment)
    {
        if (op == "ISJSON")
            return new(new("", CeType.Int, 4, 0, true), row =>
            {
                object input = operands[0].Read(row);
                if (input is DBNull) return DBNull.Value;
                if (input is not string text) return 0;
                try
                {
                    using var document = JsonDocument.Parse(text);
                    var kind = document.RootElement.ValueKind;
                    bool valid = (operands.Length == 1 ? "" : (string)operands[1].Read(row)) switch
                    {
                        "VALUE" => true,
                        "SCALAR" => kind is JsonValueKind.String or JsonValueKind.Number,
                        "OBJECT" => kind == JsonValueKind.Object,
                        "ARRAY" => kind == JsonValueKind.Array,
                        _ => kind is JsonValueKind.Object or JsonValueKind.Array
                    };
                    return valid ? 1 : 0;
                }
                catch (JsonException) { return 0; }
            });

        // Cache only the latest path. Parameter and column paths can vary per row.
        JsonPath? last = null;
        object Evaluate(object[] row)
        {
            object input = operands[0].Read(row);
            object pathValue = operands.Length > 1 ? operands[1].Read(row) : "$";
            if (input is DBNull || pathValue is DBNull) return DBNull.Value;
            if (input is not string text || pathValue is not string path)
                throw new ArgumentException("Expected JSON text and a path.");
            var route = last?.Text == path ? last : last = ParseJsonPath(path, op);
            if (op == "JSON_MODIFY") return ModifyJson(text, route, operands[2].Read(row), fragment);
            using var document = JsonDocument.Parse(text);
            var current = document.RootElement;
            object Missing() => route.Strict ? throw new JsonException("Required JSON value was missing or had the wrong type.") : DBNull.Value;
            foreach (var step in route.Steps)
            {
                if (step.Property is string property)
                {
                    if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(property, out current))
                        return Missing();
                }
                else
                {
                    if (current.ValueKind != JsonValueKind.Array || step.Index >= current.GetArrayLength()) return Missing();
                    current = current[step.Index];
                }
            }
            bool compound = current.ValueKind is JsonValueKind.Object or JsonValueKind.Array;
            if (op == "JSON_QUERY") return compound ? current.GetRawText() : Missing();
            if (current.ValueKind == JsonValueKind.Null) return DBNull.Value;
            if (op == "JSON_VALUE" && compound) return Missing();
            string value = current.ValueKind == JsonValueKind.String ? current.GetString()! : current.GetRawText();
            return op == "JSON_VALUE" && value.Length > 4000 ? Missing() : value;
        }
        return new(new("", op == "JSON_VALUE" ? CeType.NVarChar : CeType.NText, 8000, 0, true), Evaluate);
    }

    static string ModifyJson(string text, JsonPath route, object value, bool fragment)
    {
        JsonNode? replacement = value switch
        {
            DBNull => null,
            string s when fragment => JsonNode.Parse(s),
            SqlTypes.SqlDecimal n => JsonNode.Parse(n.ToString()),
            _ => JsonSerializer.SerializeToNode(value)
        };
        var root = JsonNode.Parse(text);
        if (!route.Append && route.Steps.Length == 0) return replacement?.ToJsonString() ?? "null";
        var parent = root;
        int depth = route.Steps.Length - (route.Append ? 0 : 1);
        for (int i = 0; i < depth; i++)
        {
            var step = route.Steps[i];
            parent = parent switch
            {
                JsonObject obj when step.Property != null => obj[step.Property],
                JsonArray array when step.Index >= 0 && step.Index < array.Count => array[step.Index],
                _ => null
            };
        }
        if (route.Append)
        {
            if (parent is not JsonArray list) throw new JsonException("Append requires an existing array.");
            list.Add(replacement);
        }
        else if (parent is JsonObject obj && route.Steps[^1].Property is string key)
        {
            if (route.Strict && !obj.ContainsKey(key)) throw new JsonException("Missing JSON property.");
            if (!route.Strict && value is DBNull) obj.Remove(key);
            else obj[key] = replacement;
        }
        else if (parent is JsonArray array && route.Steps[^1].Index is >= 0 and var index && index < array.Count)
            array[index] = replacement;
        else if (value is not DBNull || route.Strict) throw new JsonException("Missing JSON parent or array element.");
        return root?.ToJsonString() ?? "null";
    }
}

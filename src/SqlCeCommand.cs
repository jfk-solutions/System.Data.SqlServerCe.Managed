using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace System.Data.SqlServerCe;

public sealed class SqlCeCommand : DbCommand
{
    public SqlCeCommand() { }
    public SqlCeCommand(string text) => CommandText = text;
    public SqlCeCommand(string text, SqlCeConnection? connection) : this(text) => Connection = connection;
    public SqlCeCommand(string text, SqlCeConnection? connection, SqlCeTransaction? transaction)
        : this(text, connection) => Transaction = transaction;

    [AllowNull] public override string CommandText { get; set; } = "";
    public override int CommandTimeout { get; set; }
    public override CommandType CommandType { get; set; } = CommandType.Text;
    public override bool DesignTimeVisible { get; set; }
    public override UpdateRowSource UpdatedRowSource { get; set; } = UpdateRowSource.Both;
    public new SqlCeConnection? Connection { get; set; }
    public new SqlCeTransaction? Transaction { get; set; }
    public new SqlCeParameterCollection Parameters { get; } = new();
    public new SqlCeParameter CreateParameter() => new();
    protected override DbConnection? DbConnection { get => Connection; set => Connection = (SqlCeConnection?)value; }
    protected override DbTransaction? DbTransaction { get => Transaction; set => Transaction = (SqlCeTransaction?)value; }
    protected override DbParameterCollection DbParameterCollection => Parameters;
    protected override DbParameter CreateDbParameter() => CreateParameter();
    public override void Cancel() => throw new NotSupportedException();
    public override void Prepare() => _ = new Statement(this);
    public override int ExecuteNonQuery() => new Statement(this).Run().Affected;
    public override object? ExecuteScalar()
    {
        using var reader = ExecuteReader();
        return reader.Read() ? reader[0] : null;
    }
    public SqlCeResultSet ExecuteResultSet(ResultSetOptions options)
    {
        if ((options & ~(ResultSetOptions.Updatable | ResultSetOptions.Scrollable |
            ResultSetOptions.Sensitive | ResultSetOptions.Insensitive)) != 0 ||
            (options.HasFlag(ResultSetOptions.Sensitive) && options.HasFlag(ResultSetOptions.Insensitive)))
            throw new ArgumentOutOfRangeException(nameof(options));
        var statement = new Statement(this);
        var result = statement.Run(forResultSet: true);
        return new SqlCeResultSet(this, result.Result, options);
    }

    public new SqlCeDataReader ExecuteReader() => ExecuteReader(CommandBehavior.Default);
    public new SqlCeDataReader ExecuteReader(CommandBehavior behavior) => (SqlCeDataReader)ExecuteDbDataReader(behavior);
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
    {
        if ((behavior & ~(CommandBehavior.CloseConnection | CommandBehavior.SingleResult | CommandBehavior.SingleRow | CommandBehavior.SchemaOnly | CommandBehavior.SequentialAccess)) != 0)
            throw new NotSupportedException();
        var (result, affected) = new Statement(this).Run(behavior);
        return new SqlCeDataReader(result, affected,
            behavior.HasFlag(CommandBehavior.CloseConnection) ? Connection : null);
    }
}

internal sealed class Statement
{
    static readonly Regex Token = new(
        @"\G\s*(N?'(?:''|[^'])*'|\[[^\]]+\]|@?[\p{L}_][\w]*|[-+]?\d+(?:\.\d+)?|[(),*=;])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    readonly List<string> tokens = [];
    readonly SqlCeCommand command;
    int position;

    internal Statement(SqlCeCommand command)
    {
        this.command = command;
        if (command.CommandType == CommandType.TableDirect)
        {
            string table = command.CommandText.Trim();
            if (table.StartsWith('[') && table.EndsWith(']')) table = table[1..^1];
            tokens.AddRange(["SELECT", "*", "FROM", "[" + table + "]"]);
            return;
        }
        if (command.CommandType != CommandType.Text) throw new NotSupportedException();
        string text = command.CommandText.Trim();
        for (int i = 0; i < text.Length;)
        {
            var match = Token.Match(text, i);
            if (!match.Success) throw Syntax();
            tokens.Add(match.Groups[1].Value);
            i += match.Length;
        }
    }

    static Exception Syntax() => new NotSupportedException("Unsupported SQL statement.");
    string Next() => position < tokens.Count ? tokens[position++] : throw Syntax();
    bool Take(string token)
    {
        if (position == tokens.Count || !tokens[position].Equals(token, StringComparison.OrdinalIgnoreCase)) return false;
        position++;
        return true;
    }
    void Require(string token) { if (!Take(token)) throw Syntax(); }
    string Identifier()
    {
        string name = Next();
        if (name[0] == '[') return name[1..^1];
        return char.IsLetter(name[0]) || name[0] == '_' ? name : throw Syntax();
    }
    List<string> Names()
    {
        var names = new List<string>();
        do names.Add(Identifier()); while (Take(","));
        return names;
    }

    object Value(Column column)
    {
        if (Take("NULL")) return DBNull.Value;
        string token = Next();
        object value;
        if (token[0] == '@') value = command.Parameters[token].Value ?? throw new InvalidOperationException(token);
        else if (token.EndsWith('\'')) value = token[(token.IndexOf('\'') + 1)..^1].Replace("''", "'");
        else if (char.IsDigit(token[0]) || token[0] is '-' or '+') value = token;
        else throw Syntax();
        if (value is DBNull || column.Type.IsInstanceOfType(value)) return value;
        if (column.Bit && value is "0" or "1") return (string)value == "1";
        if (column.Type == typeof(Guid)) return Guid.Parse((string)value);
        return Convert.ChangeType(value, column.Type, CultureInfo.InvariantCulture);
    }

    int Number(int max)
    {
        if (!int.TryParse(Next(), NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n > max)
            throw Syntax();
        return n;
    }

    KeyDefinition? Key(string? column)
    {
        string? name = Take("CONSTRAINT") ? Identifier() : null;
        bool primary = Take("PRIMARY");
        if (primary) Require("KEY");
        else if (!Take("UNIQUE"))
        {
            if (name != null) throw Syntax();
            return null;
        }
        if (column != null) return new(name, primary, [column]);
        Require("(");
        var columns = Names();
        Require(")");
        return new(name, primary, columns);
    }

    ForeignKeyDefinition? ForeignKey()
    {
        int before = position;
        string? name = Take("CONSTRAINT") ? Identifier() : null;
        if (!Take("FOREIGN")) { position = before; return null; }
        Require("KEY");
        Require("(");
        var columns = Names();
        Require(")");
        Require("REFERENCES");
        string parent = Identifier();
        Require("(");
        var targets = Names();
        Require(")");
        bool cascade = false;
        if (Take("ON"))
        {
            Require("DELETE");
            if (Take("CASCADE")) cascade = true;
            else { Require("NO"); Require("ACTION"); }
        }
        return new(name, columns, parent, targets, cascade);
    }

    void CreateTable(SqlCeConnection connection)
    {
        Require("TABLE");
        string table = Identifier();
        Require("(");
        var columns = new List<Column>();
        var keys = new List<KeyDefinition>();
        var references = new List<ForeignKeyDefinition>();
        int bits = 0, variables = 0, fixedBytes = 0;
        do
        {
            if (ForeignKey() is { } fk)
            {
                references.Add(fk);
                continue;
            }
            if (Key(null) is { } constraint)
            {
                keys.Add(constraint);
                continue;
            }
            string name = Identifier();
            string type = Next().ToUpperInvariant();
            if (type == "INTEGER") type = "INT";
            if (type == "DECIMAL") type = "NUMERIC";
            if (!char.IsLetter(type[0]) || !Enum.TryParse<CeType>(type, true, out var code)) throw Syntax();
            byte precision = 0, scale = 0;
            int size;
            if (code is CeType.NChar or CeType.NVarChar or CeType.Binary or CeType.VarBinary)
            {
                Require("(");
                bool text = code is CeType.NChar or CeType.NVarChar;
                size = Number(text ? 4000 : 8000) * (text ? 2 : 1);
                if (size == 0) throw Syntax();
                Require(")");
            }
            else if (code == CeType.Numeric)
            {
                precision = 18;
                if (Take("("))
                {
                    precision = (byte)Number(38);
                    if (precision == 0) throw Syntax();
                    if (Take(",")) scale = (byte)Number(precision);
                    Require(")");
                }
                size = 19;
            }
            else size = code switch
            {
                CeType.TinyInt => 1,
                CeType.SmallInt or CeType.Bit => 2,
                CeType.Int or CeType.Real => 4,
                CeType.Float or CeType.Money or CeType.BigInt or CeType.DateTime => 8,
                CeType.UniqueIdentifier => 16,
                CeType.Image or CeType.NText => 8000,
                _ => throw Syntax()
            };
            bool nullable = !Take("NOT");
            if (nullable) Take("NULL"); else Require("NULL");
            if (Key(name) is { } inline) keys.Add(inline);
            int offset;
            if (code == CeType.Bit) offset = bits++;
            else if (code is CeType.NVarChar or CeType.VarBinary or CeType.Image or CeType.NText) offset = variables++;
            else { offset = fixedBytes; fixedBytes += size; }
            columns.Add(new Column(name, code, size, offset, nullable, precision, scale));
        } while (Take(","));
        Require(")");
        Take(";");
        if (position != tokens.Count || columns.Sum(c => c.Long ? 256 : c.Size) > 8000) throw Syntax();
        var db = connection.Snapshot(command.Transaction, true);
        db.CreateTable(table, columns, keys, references);
        connection.Apply(db);
    }

    internal (DataTable Result, int Affected) Run(CommandBehavior behavior = CommandBehavior.Default, bool forResultSet = false)
    {
        var connection = command.Connection ?? throw new InvalidOperationException();
        string verb = Next().ToUpperInvariant();
        bool schemaOnly = behavior.HasFlag(CommandBehavior.SchemaOnly);
        if ((schemaOnly || forResultSet) && verb != "SELECT") throw new NotSupportedException();
        List<string>? names = null;
        bool count = false;
        switch (verb)
        {
            case "CREATE":
                CreateTable(connection);
                return (new DataTable(), -1);
            case "SELECT":
                if (Take("COUNT")) { Require("("); Require("*"); Require(")"); count = true; }
                else if (!Take("*")) names = Names();
                Require("FROM");
                break;
            case "INSERT": Require("INTO"); break;
            case "UPDATE": break;
            case "DELETE": Require("FROM"); break;
            default: throw Syntax();
        }
        bool write = verb != "SELECT";
        var db = connection.Snapshot(command.Transaction, write);
        string tableName = Identifier();
        var heap = db.Table(tableName, write);
        var changes = new Dictionary<int, object>();
        if (verb == "INSERT")
        {
            if (Take("(")) { names = Names(); Require(")"); }
            Require("VALUES");
            Require("(");
            foreach (int i in names?.Select(heap.Index) ?? Enumerable.Range(0, heap.Columns.Length))
            {
                if (changes.Count > 0) Require(",");
                changes.Add(i, Value(heap.Columns[i]));
            }
            Require(")");
        }
        if (verb == "UPDATE")
        {
            Require("SET");
            do
            {
                int i = heap.Index(Identifier());
                Require("=");
                changes.Add(i, Value(heap.Columns[i]));
            } while (Take(","));
        }
        Func<object[], bool> matches = _ => true;
        if (verb != "INSERT" && Take("WHERE"))
        {
            int i = heap.Index(Identifier());
            Require("=");
            object value = Value(heap.Columns[i]);
            matches = row => value != DBNull.Value && Equals(row[i], value);
        }
        Take(";");
        if (position != tokens.Count) throw Syntax();

        var result = new DataTable();
        if (!write)
        {
            var rows = heap.Rows.Select((bytes, index) => (Values: heap.Decode(bytes), Index: index))
                .Where(row => matches(row.Values));
            if (count)
            {
                result.Columns.Add("", typeof(int)).ExtendedProperties["Column"] =
                    new Column("", CeType.Int, 4, 0, false);
                if (!schemaOnly) result.Rows.Add(rows.Count());
            }
            else
            {
                var indices = (names?.Select(heap.Index) ?? Enumerable.Range(0, heap.Columns.Length)).ToArray();
                result.TableName = tableName;
                foreach (var i in indices)
                {
                    var column = heap.Columns[i];
                    result.Columns.Add(column.Name, column.Type).ExtendedProperties["Column"] = column;
                }
                if (schemaOnly) return (result, -1);
                if (behavior.HasFlag(CommandBehavior.SingleRow)) rows = rows.Take(1);
                RowBinding? binding = forResultSet ? new(indices, heap.Columns) : null;
                if (binding != null) result.ExtendedProperties["Binding"] = binding;
                foreach (var row in rows)
                {
                    binding?.Rows.Add(new SourceRow(row.Index, heap.Rows[row.Index]));
                    result.Rows.Add(indices.Select(i => row.Values[i]).ToArray());
                }
            }
            return (result, -1);
        }

        int affected = 0;
        if (verb == "INSERT")
        {
            var row = Enumerable.Repeat<object>(DBNull.Value, heap.Columns.Length).ToArray();
            foreach (var (index, value) in changes) row[index] = value;
            heap.Rows.Add(heap.Encode(row));
            affected++;
        }
        else
        {
            for (int i = heap.Rows.Count - 1; i >= 0; i--)
            {
                var row = heap.Decode(heap.Rows[i]);
                if (!matches(row)) continue;
                if (verb == "DELETE") heap.Rows.RemoveAt(i);
                else
                {
                    foreach (var (index, value) in changes) row[index] = value;
                    heap.Rows[i] = heap.Encode(row);
                }
                affected++;
            }
        }
        if (affected != 0)
        {
            db.Save(heap, verb == "DELETE");
            connection.Apply(db);
        }
        return (result, affected);
    }
}

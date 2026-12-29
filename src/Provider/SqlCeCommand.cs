using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace System.Data.SqlServerCe;

public sealed class SqlCeCommand : DbCommand, ICloneable
{
    public SqlCeCommand() { }
    public SqlCeCommand(string commandText) => CommandText = commandText;
    public SqlCeCommand(string commandText, SqlCeConnection? connection) : this(commandText) => Connection = connection;
    public SqlCeCommand(string commandText, SqlCeConnection? connection, SqlCeTransaction? transaction)
        : this(commandText, connection) => Transaction = transaction;

    string text = "";
    string? indexName;
    CommandType type = CommandType.Text;
    UpdateRowSource rowSource = UpdateRowSource.Both;
    IReadOnlyList<string>? tokens;
    internal Statement.InsertPlan? PreparedInsert;
    bool disposed;

    [AllowNull]
    public override string CommandText
    {
        get => text;
        set
        {
            value ??= "";
            bindings = null;
            if (text == value) return;
            text = value;
            tokens = null;
            PreparedInsert = null;
        }
    }

    public string? IndexName
    {
        get => indexName;
        set => indexName = string.IsNullOrEmpty(value) ? null : value;
    }
    internal KeyRange? Range { get; private set; }
    public void SetRange(DbRangeOptions dbRangeOptions, object[]? startData, object[]? endData) =>
        Range = new(dbRangeOptions, startData, endData);

    public override int CommandTimeout
    {
        get => 0;
        set
        {
            if (value != 0) throw new ArgumentException("SqlCeCommand.CommandTimeout does not support non-zero values.");
        }
    }

    public override CommandType CommandType
    {
        get => type;
        set
        {
            if (value is not (CommandType.Text or CommandType.TableDirect))
                throw new ArgumentException($"The CommandType enumeration value, {value}, is invalid.");
            if (type == value) return;
            bindings = null;
            type = value;
            tokens = null;
            PreparedInsert = null;
        }
    }
    public override bool DesignTimeVisible
    {
        get => false;
        set { if (value) throw new NotSupportedException(nameof(DesignTimeVisible)); }
    }

    object ICloneable.Clone()
    {
        // CE keeps the connection and transaction, but starts a fresh
        // command without the original table cursor or index selection.
        var clone = new SqlCeCommand(CommandText, Connection, Transaction)
        {
            CommandType = CommandType,
            UpdatedRowSource = UpdatedRowSource
        };
        foreach (SqlCeParameter parameter in Parameters)
            clone.Parameters.Add((SqlCeParameter)((ICloneable)parameter).Clone());
        return clone;
    }

    public override UpdateRowSource UpdatedRowSource
    {
        get => rowSource;
        set
        {
            if (!Enum.IsDefined(value))
                throw new ArgumentException($"The UpdateRowSource enumeration value, {(int)value}, is invalid.");
            rowSource = value;
        }
    }
    SqlCeConnection? connection;
    public new SqlCeConnection? Connection
    {
        get => connection;
        set
        {
            if (connection != value) bindings = null;
            connection = value;
        }
    }

    // CE retains the SQL declaration on first execution, even if a parameter
    // object is replaced. Never retain the caller's value or a connection session.
    readonly record struct Binding(SqlDbType Type, int Size, byte Precision, byte Scale, int InputLimit = -1, bool NullDecimal = false)
    {
        internal static Binding From(SqlCeParameter p) => p.SqlDbType == SqlDbType.Decimal
            ? p.Value is DBNull or System.Data.SqlTypes.INullable { IsNull: true }
                ? new(p.SqlDbType, p.Size, 38, 0, NullDecimal: true)
                : new(p.SqlDbType, p.Size, p.Precision, p.Scale)
            : new(p.SqlDbType, p.Size, 0, 0, (p.SqlDbType, p.Size, p.Value) switch
            {
                (SqlDbType.NChar, 0, string text) => text.Length,
                (SqlDbType.Binary, 0, byte[] bytes) => bytes.Length,
                _ => -1
            });

        internal bool NeedsExpansion(Binding next)
        {
            if (next.Type != SqlDbType.Decimal || next.NullDecimal) return false;
            // A smaller decimal declaration continues to use the prepared scale.
            var (precision, scale) = Type switch
            {
                SqlDbType.Decimal => ((int)Precision, (int)Scale),
                SqlDbType.TinyInt => (3, 0),
                SqlDbType.SmallInt => (5, 0),
                SqlDbType.Int => (10, 0),
                SqlDbType.BigInt => (19, 0),
                SqlDbType.Money => (19, 4),
                _ => (0, 0)
            };
            return next.Precision - next.Scale > precision - scale || next.Scale > scale;
        }
    }
    Dictionary<string, Binding>? bindings;
    int bindingGeneration;
    bool positionalBindings;

    void CheckDecimalBindings()
    {
        // Growing either part of a decimal causes CE to reprepare the whole
        // command. Check before consuming any value, including earlier fields
        // in a repeated INSERT and parameters used to choose row locks.
        if (bindings is not { Count: > 1 }) return;
        for (int i = 0; i < Parameters.Count; i++)
        {
            var parameter = Parameters[i];
            if (!parameter.HasDeclaredType || parameter.SqlDbType != SqlDbType.Decimal) continue;
            string key = positionalBindings ? i.ToString(CultureInfo.InvariantCulture) :
                parameter.ParameterName.StartsWith('@') ? parameter.ParameterName : "@" + parameter.ParameterName;
            if (bindings.TryGetValue(key, out var initial) && initial.NeedsExpansion(Binding.From(parameter)))
            {
                bindings.Clear();
                return;
            }
        }
    }

    internal SqlCeParameter BindParameter(string token, int ordinal = -1)
    {
        var parameter = ordinal < 0 ? Parameters[token] : Parameters[ordinal];
        if (!parameter.HasDeclaredType || connection == null) return parameter;
        if (bindingGeneration != connection.OpenGeneration)
        {
            bindingGeneration = connection.OpenGeneration;
            bindings = null;
        }
        if (bindings == null)
        {
            bindings = new(StringComparer.OrdinalIgnoreCase);
            positionalBindings = ordinal >= 0;
        }
        string key = ordinal < 0 ? token : ordinal.ToString(CultureInfo.InvariantCulture);
        var current = Binding.From(parameter);
        if (!bindings.TryGetValue(key, out var initial) || initial.NeedsExpansion(current))
        {
            bindings[key] = current;
            return parameter;
        }
        if (current == initial || current.NullDecimal) return parameter;
        // An unsized fixed-width parameter keeps the first input buffer
        // length separately from its padded SQL result width.
        if (initial.Type == current.Type && initial.InputLimit >= 0 && current.InputLimit >= 0)
        {
            if (current.InputLimit > initial.InputLimit) parameter.ThrowTruncation(initial.InputLimit, current.InputLimit);
            return parameter;
        }
        return parameter.Rebind(initial.Type, initial.Size, initial.Precision, initial.Scale);
    }
    SqlCeTransaction? transaction;
    internal readonly System.Runtime.CompilerServices.ConditionalWeakTable<SqlCeDataReader, object> Cursors = new();
    internal static InvalidOperationException PendingCursors() =>
        new("The transaction context of this command can not be changed because there are pending cursors created on this command. " +
            "Make sure all data readers / result sets are explicitly closed before changing the Transaction property.");

    public new SqlCeTransaction? Transaction
    {
        get => transaction?.ActiveSession == null ? null : transaction;
        set
        {
            if (value != Transaction && Cursors.Any()) throw PendingCursors();
            value?.EnsureActive();
            transaction = value;
        }
    }
    internal SqlCeConnection ExecutionConnection
    {
        get
        {
            ThrowIfDisposed();
            var connection = Connection ?? throw new InvalidOperationException();
            if (Transaction is not { } tx) return connection;
            if (tx.Connection != connection) throw new InvalidOperationException("Transaction belongs to another connection.");
            return tx.ActiveSession ?? throw new InvalidOperationException();
        }
    }
    internal SqlCeTransaction? EffectiveTransaction => Transaction ?? Connection?.EnlistedTransaction;
    public new SqlCeParameterCollection Parameters { get; } = new();
    public new SqlCeParameter CreateParameter() => new();
    protected override DbConnection? DbConnection { get => Connection; set => Connection = (SqlCeConnection?)value; }
    protected override DbTransaction? DbTransaction { get => Transaction; set => Transaction = (SqlCeTransaction?)value; }
    protected override DbParameterCollection DbParameterCollection => Parameters;
    protected override DbParameter CreateDbParameter() => CreateParameter();
    public override void Cancel() => throw new NotSupportedException(nameof(Cancel));

    void ThrowIfDisposed()
    {
        if (disposed) throw new ObjectDisposedException(nameof(SqlCeCommand));
    }

    public override void Prepare()
    {
        ThrowIfDisposed();
        if (Connection == null) throw new InvalidOperationException("Prepare: Connection property has not been initialized.");
        if (Connection.State != ConnectionState.Open)
            throw new InvalidOperationException($"Prepare requires an open and available Connection. The connection's current state is {Connection.State}.");
        bindings = null;
        // CE defers SQL validation, including mixed parameter styles, until execution.
    }

    internal IReadOnlyList<string> Tokens()
    {
        ThrowIfDisposed();
        CheckDecimalBindings();
        return tokens ??= Statement.Tokenize(text, type);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            Connection = null;
            transaction = null;
            Parameters.Clear();
            text = "";
            tokens = null;
            PreparedInsert = null;
            indexName = null;
            Range = null;
        }
        base.Dispose(disposing);
    }

    public override int ExecuteNonQuery()
    {
        if (PreparedInsert is { } plan && EffectiveTransaction is { } tx)
        {
            var session = ExecutionConnection;
            lock (session.TransactionGate)
                if (Statement.RepeatInsert(this, session, tx, plan)) return 1;
        }
        return new Statement(this).Run().Affected;
    }
    public override object? ExecuteScalar()
    {
        if (tokens is { Count: 8 or 9 } && tokens[0].Equals("SELECT", StringComparison.OrdinalIgnoreCase) &&
            CommandType == CommandType.Text && Range == null && EffectiveTransaction == null)
        {
            var session = ExecutionConnection;
            lock (session.TransactionGate)
                if (Statement.TryPointScalar(this, session, tokens, out var result)) return result;
        }
        using var reader = ExecuteReader();
        return reader.Read() ? reader[0] : null;
    }
    public SqlCeResultSet ExecuteResultSet(ResultSetOptions options) => ExecuteResultSet(options, null);

    public SqlCeResultSet ExecuteResultSet(ResultSetOptions options, SqlCeResultSet? resultSet)
    {
        if ((options & ~(ResultSetOptions.Updatable | ResultSetOptions.Scrollable |
            ResultSetOptions.Sensitive | ResultSetOptions.Insensitive)) != 0)
            throw new ArgumentOutOfRangeException(nameof(options));
        if (options.HasFlag(ResultSetOptions.Insensitive))
        {
            if (options.HasFlag(ResultSetOptions.Sensitive))
                throw new InvalidOperationException("Conflicting result set sensitivity options.");
            if (options.HasFlag(ResultSetOptions.Updatable))
            {
                var error = new SqlCeError(25590, -2147217900,
                    $"The combination of cursor options is not valid. [ Options specified = {(int)options} ]",
                    ["", "", ""]);
                error.NumericErrorParameters[0] = (int)options;
                throw new SqlCeException(error);
            }
        }
        resultSet?.FlushBeforeReuse();
        var connection = ExecutionConnection;
        lock (connection.TransactionGate)
        {
            var result = new Statement(this).Run(CommandBehavior.KeyInfo, forResultSet: true).Result ?? throw new InvalidOperationException();
            if (resultSet == null) resultSet = new SqlCeResultSet(this, result, options);
            else resultSet.Rebind(this, result, options);
            resultSet.Attach(connection, this);
            return resultSet;
        }
    }

    public new SqlCeDataReader ExecuteReader() => ExecuteReader(CommandBehavior.Default);
    public new SqlCeDataReader ExecuteReader(CommandBehavior behavior) => (SqlCeDataReader)ExecuteDbDataReader(behavior);
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
    {
        // CE checks the recognized bits independently and ignores unknown flags.
        var connection = ExecutionConnection;
        lock (connection.TransactionGate)
        {
            var (result, affected) = new Statement(this, forwardReader: true).Run(behavior);
            var reader = new SqlCeDataReader(result ?? new DataTable(), affected,
                behavior.HasFlag(CommandBehavior.CloseConnection) ? Connection : null, behavior);
            reader.Attach(connection, this);
            return reader;
        }
    }
}

internal sealed partial class Statement
{
    [GeneratedRegex(
        @"\A(?:N?'(?:''|[^'])*'|\[(?:\]\]|[^\]])+\]|""(?:""""|[^""])+""|@@IDENTITY|[@#]?[\p{L}_][\w]*|0x[0-9a-f]*|[-+]?(?!0x)(?:\d+(?:\.\d*)?|\.\d+)(?:E[+-]?\d*)?|<>|!=|<=|>=|[.(),*=;<>?/%&|^~+-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex TokenPattern();
    readonly IReadOnlyList<string> tokens;
    readonly SqlCeCommand command;
    int position, parameterIndex;
    DateTime? timestamp;

    readonly bool forwardReader;
    bool readStatement;
    bool schemaOnly;
    internal Statement(SqlCeCommand command, bool forwardReader = false)
    {
        this.forwardReader = forwardReader;
        this.command = command;
        tokens = command.Tokens();
        if (command.CommandType == CommandType.Text && tokens.Count >= 4 && Same(tokens[0], "SELECT"))
        {
            int end = tokens.Count - (tokens[^1] == ";" ? 1 : 0);
            int tail = Same(tokens[end - 1], "NOWAIT") ? 1 :
                Same(tokens[end - 2], "SKIP") && Same(tokens[end - 1], "LOCKED") ? 2 : 0;
            int start = end - tail - 2;
            if (start > 0 && Same(tokens[start], "FOR") && Same(tokens[start + 1], "UPDATE"))
            {
                tokens = tokens.Take(start).ToArray();
                if (tokens.Contains("WITH", StringComparer.OrdinalIgnoreCase)) throw Syntax();
                SetRowRequest(true, tail == 1, tail == 2);
            }
        }
    }

    // Parameter values and timestamps always belong to the current execution.
    internal static IReadOnlyList<string> Tokenize(string sql, CommandType type)
    {
        string text = sql.Trim();
        if (type == CommandType.TableDirect)
        {
            string table = text;
            if (table.StartsWith('[') && table.EndsWith(']')) table = table[1..^1];
            return ["SELECT", "*", "FROM", "[" + table + "]"];
        }
        var tokens = new List<string>();
        for (int i = 0; i < text.Length;)
        {
            if (char.IsWhiteSpace(text[i])) { i++; continue; }
            if (text.AsSpan(i).StartsWith("--"))
            {
                i = text.IndexOfAny(['\r', '\n'], i + 2);
                if (i < 0) break;
                continue;
            }
            if (text.AsSpan(i).StartsWith("/*"))
            {
                int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) throw Syntax();
                i = end + 2;
                continue;
            }
            var matches = TokenPattern().EnumerateMatches(text.AsSpan(i));
            if (!matches.MoveNext()) throw Syntax();
            int length = matches.Current.Length;
            string token = text.Substring(i, length);
            // Keep signed literals intact except after an operand in arithmetic expressions.
            if (token.Length > 1 && token[0] is '+' or '-' && tokens.Count != 0 &&
                (char.IsDigit(tokens[^1][^1]) || tokens[^1][0] is '@' or '?' or ')'))
            {
                tokens.Add(token[..1]);
                token = token[1..];
            }
            tokens.Add(token);
            i += length;
        }
        if (tokens.Contains("?") && tokens.Any(t => t.StartsWith('@')))
            throw new SqlCeException(new SqlCeError(25573, -2147217900,
                "Query cannot use both named and unnamed parameters at the same time.", ["", "", ""]));
        return tokens;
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
    string Identifier() => DecodeIdentifier(Next()) ?? throw Syntax();
    internal static bool ReferencesName(string sql, string name) =>
        Tokenize(sql, CommandType.Text).Any(t => DecodeIdentifier(t) is { } id && Same(id, name));
    static string? DecodeIdentifier(string name)
    {
        if (name[0] == '[') return name[1..^1].Replace("]]", "]");
        if (name[0] == '"') return name[1..^1].Replace("\"\"", "\"");
        return char.IsLetter(name[0]) || name[0] is '_' or '#' ? name : null;
    }
    List<string> Names()
    {
        var names = new List<string>();
        do names.Add(Identifier()); while (Take(","));
        return names;
    }

    object ParameterValue(string token) => QueryParameter(ReadParameter(token));

    SqlCeParameter ReadParameter(string token) => ReadParameter(command, token, schemaOnly, ref parameterIndex);

    static SqlCeParameter ReadParameter(SqlCeCommand command, string token, bool schemaOnly, ref int parameterIndex)
    {
        if (schemaOnly && (token == "?" ? parameterIndex >= command.Parameters.Count : !command.Parameters.Contains(token)))
        {
            if (token == "?") parameterIndex++;
            return new SqlCeParameter(token, DBNull.Value);
        }
        if (command.Parameters.Count == 0)
        {
            var error = new SqlCeError(25950, -2147217904,
                "A parameter is missing. [ Parameter ordinal = 1 ]", ["", "", ""]);
            error.NumericErrorParameters[0] = 1;
            throw new SqlCeException(error);
        }
        return command.BindParameter(token, token == "?" ? parameterIndex++ : -1);
    }

    object Value(Column column)
    {
        if (Take("NULL")) return DBNull.Value;
        if (Take("NEWID"))
        {
            Require("(");
            Require(")");
            if (column.Code != CeType.UniqueIdentifier) throw Syntax();
            return Guid.NewGuid();
        }
        if (Take("GETDATE"))
        {
            Require("(");
            Require(")");
            if (column.Code != CeType.DateTime) throw Syntax();
            return timestamp ??= new SqlTypes.SqlDateTime(DateTime.Now).Value;
        }
        string token = Next();
        object value;
        if (token[0] is '@' or '?') value = ParameterValue(token);
        else if (token.EndsWith('\'')) value = token[(token.IndexOf('\'') + 1)..^1].Replace("''", "'");
        else if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            var bytes = HexLiteral(token);
            return column.Type == typeof(byte[]) ? bytes : BinaryValue(bytes, column);
        }
        else if (IsNumericToken(token))
        {
            if (token.Contains('E', StringComparison.OrdinalIgnoreCase))
                return AssignmentValue(FloatLiteral(token), column);
            if (token.Contains('.') && column.Code is CeType.TinyInt or CeType.SmallInt or CeType.Int or CeType.BigInt)
                return AssignmentValue(decimal.Parse(token, CultureInfo.InvariantCulture), column);
            value = token;
        }
        else throw Syntax();
        return ConvertValue(value, column);
    }

    static object ConvertValue(object value, Column column)
    {
        if (column.WideNumeric && value is string literal) return SqlTypes.SqlDecimal.Parse(literal);
        if (column.Code == CeType.Numeric && value is SqlTypes.SqlDecimal { IsNull: false } number)
            return NumericValue(number, column);
        value = RecordValues.Unwrap(value) ?? DBNull.Value;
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
        if (!Take(")")) throw TokenError(position);
        return new(name, primary, columns);
    }

    ForeignKeyDefinition? ForeignKey(string? column = null)
    {
        int before = position;
        string? name = Take("CONSTRAINT") ? Identifier() : null;
        List<string> columns;
        if (column == null)
        {
            if (!Take("FOREIGN")) { position = before; return null; }
            Require("KEY");
            Require("(");
            columns = Names();
            Require(")");
            Require("REFERENCES");
        }
        else
        {
            if (!Take("REFERENCES")) { position = before; return null; }
            columns = [column];
        }
        string parent = Identifier();
        if (temporaryTarget != (tokens[position - 1][0] == '#')) throw Syntax();
        Require("(");
        var targets = Names();
        Require(")");
        ReferenceAction? delete = null, update = null;
        while (Take("ON"))
        {
            bool deleting = Take("DELETE");
            if (!deleting) Require("UPDATE");
            if ((deleting ? delete : update) != null) throw Syntax();
            ReferenceAction action;
            if (Take("CASCADE")) action = ReferenceAction.Cascade;
            else if (Take("SET"))
            {
                if (Take("NULL")) action = ReferenceAction.SetNull;
                else { Require("DEFAULT"); action = ReferenceAction.SetDefault; }
            }
            else { Require("NO"); Require("ACTION"); action = ReferenceAction.NoAction; }
            if (deleting) delete = action;
            else update = action;
        }
        return new(name, columns, parent, targets, delete ?? ReferenceAction.NoAction, update ?? ReferenceAction.NoAction);
    }

    void DefineTable(SqlCeConnection connection, bool alter)
    {
        Require("TABLE");
        bool ifMissing = !alter && position + 1 < tokens.Count && Same(tokens[position + 1], "NOT") && Take("IF");
        if (ifMissing) { Require("NOT"); Require("EXISTS"); }
        string table = TargetIdentifier();
        if (alter && Take("CHECK"))
        {
            Require("CONSTRAINT");
            string? check = Take("ALL") ? null : Identifier();
            Take(";");
            if (position != tokens.Count) throw Syntax();
            if (schemaOnly) return;
            var source = temporaryTarget ? TemporaryDatabase(connection) : connection.Snapshot(command.EffectiveTransaction, false);
            source.ValidateChecks(table, check);
            return;
        }
        if (alter && Take("RENAME"))
        {
            string? oldName = Take("COLUMN") ? Identifier() : null;
            Require("TO");
            string replacement = Identifier();
            if (oldName == null && temporaryTarget != (tokens[position - 1][0] == '#')) throw Syntax();
            Take(";");
            if (position != tokens.Count) throw Syntax();
            if (schemaOnly) return;
            using var write = SchemaWrite(connection, table);
            var snapshot = TargetSnapshot(connection);
            if (oldName == null) snapshot.RenameTable(table, replacement);
            else
            {
                snapshot.GuardCheckedColumns(table, oldName);
                snapshot.GuardComputedColumn(table, replacement, adding: true);
                snapshot.RenameColumn(table, oldName, replacement);
            }
            ApplyTarget(connection, snapshot);
            return;
        }
        if (alter && Take("ALTER"))
        {
            Require("COLUMN");
            string target = Identifier();
            Column? type = null;
            bool? nullable = null;
            string? expression = null;
            var identity = ReadIdentity();
            if (identity == null)
            {
                bool set = Take("SET");
                if (set || Take("DROP"))
                {
                    Require("DEFAULT");
                    if (set) expression = DefaultExpression();
                }
                else
                {
                    type = ReadSqlType(conversion: false);
                    if (Take("NOT")) { Require("NULL"); nullable = false; }
                    else if (Take("NULL")) nullable = true;
                }
            }
            Take(";");
            if (position != tokens.Count) throw Syntax();
            if (schemaOnly) return;
            using var write = SchemaWrite(connection, table);
            var snapshot = TargetSnapshot(connection);
            if (identity != null && temporaryTarget) throw Syntax();
            if (identity != null)
                connection.Reseed(snapshot, table, target, identity);
            else
            {
                if (type != null) snapshot.GuardCheckedColumns(table, target);
                snapshot.AlterColumn(table, target, type, nullable, expression);
                ApplyTarget(connection, snapshot);
            }
            return;
        }
        if (alter && Take("DROP"))
        {
            bool column = Take("COLUMN");
            if (!column) Take("CONSTRAINT");
            string target = Identifier();
            Take(";");
            if (position != tokens.Count) throw Syntax();
            if (schemaOnly) return;
            using var drop = SchemaWrite(connection, table);
            var snapshot = TargetSnapshot(connection);
            if (column && !snapshot.DropComputedColumn(table, target))
            {
                snapshot.GuardCheckedColumns(table, target);
                snapshot.DropColumn(table, target);
            }
            else if (!column) snapshot.DropConstraint(table, target);
            ApplyTarget(connection, snapshot);
            return;
        }
        Require(alter ? "ADD" : "(");
        var columns = new List<Column>();
        var keys = new List<KeyDefinition>();
        var checks = new List<(string? Name, string Sql)>();
        var computed = new List<(string Name, string Sql)>();
        var references = new List<ForeignKeyDefinition>();
        var defaults = new List<(string? Name, string Column, string Expression)>();
        var explicitNulls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int bits = 0, variables = 0, fixedBytes = 0;
        do
        {
            int start = position;
            string? defaultName = Take("CONSTRAINT") ? Identifier() : null;
            if (Take("DEFAULT"))
            {
                string value = DefaultExpression();
                Require("FOR");
                defaults.Add((defaultName, Identifier(), value));
                continue;
            }
            position = start;
            if (ReadCheck(checks)) continue;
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
            if (Take("AS"))
            {
                computed.Add((name, ParenthesizedSql()));
                continue;
            }
            var definition = ReadSqlType(conversion: false);
            var code = definition.Code;
            bool rowGuid = code == CeType.UniqueIdentifier && Take("ROWGUIDCOL");
            bool required = Take("NOT");
            if (required) Require("NULL");
            var identity = ReadIdentity();
            string? expression = ColumnDefault();
            bool nullable = !Take("NOT");
            if (!nullable) Require("NULL");
            else if (Take("NULL"))
            {
                explicitNulls.Add(name);
                if (identity != null)
                    throw new SqlCeException(new SqlCeError(25075, -2147467259,
                        "Nullable columns cannot be identity columns.", ["", "", ""]));
            }
            expression ??= ColumnDefault();
            if (identity != null || required || code == CeType.RowVersion && !explicitNulls.Contains(name)) nullable = false;
            while (ReadCheck(checks)) { }
            if (ForeignKey(name) is { } reference) references.Add(reference);
            else if (Key(name) is { } inline)
            {
                keys.Add(inline);
                if (ForeignKey(name) is { } foreign) references.Add(foreign);
            }
            while (ReadCheck(checks)) { }
            int offset;
            if (code == CeType.Bit) offset = bits++;
            else if (code is CeType.NVarChar or CeType.VarBinary or CeType.Image or CeType.NText) offset = variables++;
            else { offset = fixedBytes; fixedBytes += definition.Size; }
            columns.Add(definition with { Name = name, Position = offset, Nullable = nullable,
                Identity = identity, Default = expression, RowGuid = rowGuid });
        } while (Take(","));
        if (!alter) Require(")");
        Take(";");
        if (position != tokens.Count) throw Syntax();
        if (schemaOnly) return;
        using var ddlWrite = SchemaWrite(connection, table);
        var db = TargetSnapshot(connection);
        if (alter)
        {
            // All additions share the private statement snapshot. Publish
            // only after the final key has validated the existing rows.
            foreach (var column in columns) db.GuardComputedColumn(table, column.Name, adding: true);
            if (columns.Count != 0)
                db.AppendColumns(table, columns, primary: keys.FirstOrDefault(k => k.Primary),
                    explicitNulls: explicitNulls, generated: connection.RecordIdentity);
            foreach (var key in keys) db.CreateIndex(table, key);
            foreach (var reference in references) db.CreateForeignKey(table, reference);
        }
        else
        {
            if (ifMissing && db.HasTable(table)) return;
            if (db.Definitions().Any(d => Same(d.Name, table)))
                throw new InvalidOperationException("Duplicate SQL object name.");
            db.CreateTable(table, columns, keys, references);
        }
        // Table defaults apply to future inserts, even when the target
        // column was added by this statement to a populated table.
        foreach (var item in defaults)
            db.AlterColumn(table, item.Column, null, null, item.Expression, item.Name);
        if (checks.Count > 0 && !temporaryTarget && !db.HasTable(Sdf.ObjectTable) &&
            !(AppContext.TryGetSwitch("System.Data.SqlServerCe.Managed.CreateCheckMetadata", out bool enabled) && enabled))
            throw new NotSupportedException("Set System.Data.SqlServerCe.Managed.CreateCheckMetadata to allow CHECK to create SqlCeManagedDefinitions.");
        foreach (var check in checks) db.AddCheck(table, check.Name, check.Sql);
        if (computed.Count > 0)
        {
            if (!temporaryTarget && !db.HasTable(Sdf.ObjectTable) &&
                !(AppContext.TryGetSwitch("System.Data.SqlServerCe.Managed.CreateComputedMetadata", out bool allow) && allow))
                throw new NotSupportedException("Set System.Data.SqlServerCe.Managed.CreateComputedMetadata to allow computed columns to create SqlCeManagedDefinitions.");
            foreach (var item in computed) AddComputed(db, table, item.Name, item.Sql);
            BindComputed(db, table, table, db.Table(table, false, indexOnly: true).Columns);
        }
        ApplyTarget(connection, db);
    }

    List<(Heap Heap, IndexCursor Cursor)>? statisticsCandidates;

    void AddStatistics(Heap heap, IndexCursor cursor)
    {
        statisticsCandidates ??= [];
        foreach (var existing in statisticsCandidates)
            if (existing.Heap.StatisticsOwner == heap.StatisticsOwner && Same(existing.Cursor.Name, cursor.Name)) return;
        statisticsCandidates.Add((heap, cursor));
    }

    // Some predicates are evaluated by scanning rows, but CE still refreshes
    // the column histogram. Do not select a new access path for maintenance.
    void ScanStatistics(Sdf db, Heap heap, int ordinal)
    {
        foreach (var cursor in db.ColumnStatistics(heap, ordinal)) AddStatistics(heap, cursor);
    }

    internal (DataTable? Result, int Affected) Run(CommandBehavior behavior = CommandBehavior.Default, bool forResultSet = false)
    {
        var connection = command.ExecutionConnection;
        lock (connection.TransactionGate) return Execute(connection, behavior, forResultSet);
    }

    (DataTable? Result, int Affected) Execute(SqlCeConnection connection, CommandBehavior behavior, bool forResultSet)
    {
        if (command.CommandText.Length == 0)
            throw new InvalidOperationException("Prepare: CommandText property has not been initialized");
        string verb = Next().ToUpperInvariant();
        schemaOnly = behavior.HasFlag(CommandBehavior.SchemaOnly);
        if (forResultSet && verb is not ("SELECT" or "WITH" or "(")) throw new NotSupportedException();
        if (schemaOnly && verb is not ("SELECT" or "WITH" or "("))
        {
            // Validate connection state even for DDL whose targets CE resolves
            // only at execution time. Never enter transaction-control commands.
            if (triggerFrame == null) connection.Snapshot(command.EffectiveTransaction, false);
            if (verb is "SAVEPOINT" or "RELEASE" or "ROLLBACK") throw new NotSupportedException();
        }
        List<string>? names = null;

        switch (verb)
        {
            case "MERGE": return (null, Merge(connection));
            case "EXPLAIN": return (Explain(connection), -1);
            case "SAVEPOINT":
            case "ROLLBACK":
            case "RELEASE":
            {
                if (verb == "ROLLBACK") Require("TO");
                if (verb != "SAVEPOINT") Take("SAVEPOINT");
                string point = Identifier();
                Take(";");
                if (position != tokens.Count) throw Syntax();
                connection.ExecuteSavepoint(command.EffectiveTransaction, verb, point);
                return (null, -1);
            }
            case "SET":
                Require("IDENTITY_INSERT");
                if (position < tokens.Count && tokens[position][0] == '#') throw Syntax();
                string target = Identifier();
                bool enabled = Take("ON");
                if (!enabled) Require("OFF");
                Take(";");
                if (position != tokens.Count) throw Syntax();
                if (schemaOnly) return (null, -1);
                connection.SetIdentityInsert(command.EffectiveTransaction, target, enabled);
                return (null, -1);
            case "CREATE" or "DROP" when position < tokens.Count && tokens[position].ToUpperInvariant() is "VIEW" or "TRIGGER":
                if (tokens.Any(t => t[0] == '#')) throw Syntax();
                if (schemaOnly) throw new NotSupportedException();
                SqlObject(connection, verb == "CREATE");
                return (null, -1);
            case "CREATE":
            {
                bool unique = Take("UNIQUE");
                if (!unique && !Take("INDEX"))
                {
                    DefineTable(connection, false);
                    return (null, -1);
                }
                if (unique) Require("INDEX");
                string index = Identifier();
                Require("ON");
                string owner = TargetIdentifier();
                Require("(");
                if (ExtendedIndex())
                {
                    CreateManagedIndex(connection, owner, index, unique);
                    return (null, -1);
                }
                var columns = new List<string>();
                var descending = new List<bool>();
                do
                {
                    columns.Add(Identifier());
                    descending.Add(!Take("ASC") && Take("DESC"));
                } while (Take(","));
                Require(")");
                Take(";");
                if (position != tokens.Count) throw Syntax();
                if (schemaOnly) return (null, -1);
                using var createWrite = SchemaWrite(connection, owner);
                var indexed = TargetSnapshot(connection);
                if (indexed.HasDefinitionTable && indexed.ManagedIndexes(owner).Any(d => Same(d.Name, index)))
                    throw new ArgumentException("Duplicate index name.");
                indexed.CreateIndex(owner, new(index, false, columns, unique, descending, Constraint: false));
                ApplyTarget(connection, indexed);
                return (null, -1);
            }
            case "ALTER":
                DefineTable(connection, true);
                return (null, -1);
            case "DROP":
            {
                bool dropIndex = Take("INDEX");
                if (!dropIndex) Require("TABLE");
                bool ifPresent = !dropIndex && position + 1 < tokens.Count && Same(tokens[position + 1], "EXISTS") && Take("IF");
                if (ifPresent) Require("EXISTS");
                string dropped = TargetIdentifier();
                string? indexName = null;
                if (dropIndex)
                {
                    Require(".");
                    indexName = Identifier();
                }
                Take(";");
                if (position != tokens.Count) throw Syntax();
                if (schemaOnly) return (null, -1);
                using var dropWrite = SchemaWrite(connection, dropped);
                var snapshot = TargetSnapshot(connection);
                if (ifPresent && !snapshot.HasTable(dropped)) return (null, -1);
                if (indexName == null) snapshot.DropTable(dropped);
                else if (!snapshot.DropManagedIndex(dropped, indexName)) snapshot.DropIndex(dropped, indexName);
                ApplyTarget(connection, snapshot);
                return (null, -1);
            }
            case "SELECT" when Take("@@IDENTITY"):
                connection.Snapshot(command.EffectiveTransaction, false);
                string label = Take("AS") ? Identifier() : "";
                Take(";");
                if (position != tokens.Count) throw Syntax();
                var result = new DataTable();
                result.Columns.Add(label, typeof(decimal)).ExtendedProperties["Column"] =
                    new Column(label, CeType.Numeric, 19, 0, true, 38);
                if (!schemaOnly) result.Rows.Add(connection.LastIdentity);
                return (result, -1);
            case "WITH":
            case "(":
            case "SELECT":
                if (verb != "(" && FindInto() is { } destination)
                    return SelectInto(connection, destination, forResultSet);
                readStatement = true;
                position = 0;
                while (true)
                {
                    try
                    {
                        var source = connection.Snapshot(command.EffectiveTransaction, false);
                        if (forwardReader && behavior == CommandBehavior.Default && tokens.Count >= 12 &&
                            command.CommandType == CommandType.Text && command.Range == null &&
                            command.EffectiveTransaction == null && RepeatRange(source, connection) is { } repeated)
                            return (repeated, -1);
                        if (Take("WITH")) ReadCommonTables(source, schemaOnly);
                        statisticsCandidates = null;
                        var query = Select(source, behavior, forResultSet);
                        Take(";");
                        if (position != tokens.Count) throw Syntax();
                        if (statisticsCandidates != null)
                            connection.RefreshStatistics(source, statisticsCandidates);
                        return (query, -1);
                    }
                    catch (RefreshQueryException)
                    {
                        position = 0;
                        parameterIndex = 0;
                    }
                }
            case "INSERT": Take("INTO"); break;
            case "UPDATE": break;
            case "DELETE": break;
            default:
                if (tokens.Count == 1 && (char.IsLetter(tokens[0][0]) || tokens[0][0] == '_'))
                    throw new SqlCeException(new SqlCeError(25618, -2147217900,
                        $"Invalid stored procedure name. [ Stored Proc Name = {tokens[0]} ]", [tokens[0], "", ""]));
                throw Syntax();
        }
        int changeLimit = verb != "INSERT" && position + 1 < tokens.Count && tokens[position + 1] == "(" && Take("TOP")
            ? RowCount(CountClause.Top) : int.MaxValue;
        if (verb == "DELETE") Take("FROM");
        string tableName = TargetIdentifier();
        var change = verb == "INSERT" ? null : FindChangeSource(tableName);
        if (change != null)
        {
            bool local = tokens[change.Start + 1][0] == '#';
            if (Same(tableName, change.Table) && temporaryTarget != local) throw Syntax();
            tableName = change.Table;
            temporaryTarget = local;
        }
        bool tableLock = verb == "UPDATE" && Take("WITH");
        if (tableLock)
        {
            Require("(");
            Require("TABLOCK");
            Require(")");
        }
        if (verb == "INSERT" && !StartsQuery() && Take("(")) { names = Names(); Require(")"); }
        bool copy = verb == "INSERT" && StartsQuery();
        bool conflict = false;
        bool extended = verb == "INSERT" && !copy && ExtendedInsert(out conflict);
        if (temporaryTarget)
        {
            if (triggerFrame != null) throw Syntax();
            if (verb == "INSERT" && !copy) extended = true;
        }
        if (triggerFrame != null)
        {
            if (Same(tableName, Sdf.ObjectTable) || tableName.StartsWith("__", StringComparison.Ordinal)) throw Syntax();
            if (!schemaOnly) connection.LockTriggerTarget(tableName, verb == "DELETE");
            if (verb == "INSERT" && !copy) extended = true;
        }
        var writeKey = schemaOnly || temporaryTarget || triggerFrame != null || tableLock || verb == "INSERT" || change != null ? null : WritePoint(verb == "DELETE");
        using SqlCeConnection.WriteScope? write = schemaOnly || temporaryTarget || triggerFrame != null ? null : connection.BeginWrite(command.EffectiveTransaction, tableName,
            insert: verb == "INSERT" && !conflict, delete: verb == "DELETE",
            point: writeKey, singleInsert: verb == "INSERT" && !copy && !extended);
        Sdf.Definition[]? triggers = null;
        if (!schemaOnly && !temporaryTarget && verb == "INSERT")
        {
            var current = triggerFrame?.Database ?? connection.Snapshot(command.EffectiveTransaction, false);
            triggers = current.Triggers(tableName, verb);
            if (triggers != null) extended = true;
        }
        // A multi-row insert must be discardable independently of earlier transaction writes.
        bool batch = !schemaOnly && verb == "INSERT" && !copy && !extended && command.EffectiveTransaction != null;
        var db = temporaryTarget ? TemporaryDatabase(connection) : triggerFrame?.Database ?? (batch ? connection.ForInsert(command.EffectiveTransaction) :
            connection.Snapshot(command.EffectiveTransaction, !schemaOnly));
        if (!schemaOnly && verb != "INSERT") triggers = db.Triggers(tableName, verb);
        scalarDatabase = db;
        bool virtualTarget = verb != "INSERT" && db.HasDefinitionTable && db.ComputedColumns(tableName).Any();
        var heap = schemaOnly ? db.Table(tableName, false, indexOnly: true) :
            batch || copy || extended && !conflict ? db.InsertTable(tableName) :
            db.Table(tableName, true, indexOnly: !virtualTarget && !temporaryTarget && change == null && verb != "INSERT" && connection.PointWriter,
                pointWrite: !virtualTarget && !temporaryTarget && change == null && !conflict && triggers == null && triggerFrame == null);
        int valuesPosition = position;
        // A null marker requests the column default. SQL NULL is DBNull.Value.
        var changes = new Dictionary<int, object?>();
        Dictionary<int, Func<object[], object>>? assignments = null;
        int TargetColumn(string name)
        {
            int index = Array.FindIndex(heap.Columns, c => Same(c.Name, name));
            if (index < 0) throw InvalidColumn(new(null, name), verb == "INSERT");
            if (changes.ContainsKey(index) || assignments?.ContainsKey(index) == true)
                throw new SqlCeException(new SqlCeError(25530, -2147217900,
                    $"A column with the same name has already been specified. [ Name of duplicate column = {name} ]",
                    [name, "", ""]));
            return index;
        }
        if (verb == "INSERT")
        {
            if (copy)
            {
                var targets = new List<int>();
                foreach (int i in names?.Select(TargetColumn) ?? Enumerable.Range(0, heap.Columns.Length))
                {
                    changes.Add(i, null);
                    targets.Add(i);
                }
                return (null, InsertFromQuery(connection, db, heap, targets, names != null, triggers));
            }
            if (Take("DEFAULT")) throw TokenError(position - 1);
            var inserted = ReadOutput(heap, verb);
            Require("VALUES");
            List<Dictionary<int, object?>>? tuples = extended ? [] : null;
            do
            {
                if (tuples is { Count: > 0 }) changes = [];
                Require("(");
                foreach (int i in names?.Select(TargetColumn) ?? Enumerable.Range(0, heap.Columns.Length))
                {
                    if (changes.Count > 0 && !Take(","))
                    {
                        if (Take(")")) throw InsertCount(names != null, names?.Count ?? heap.Columns.Length, changes.Count);
                        throw Syntax();
                    }
                    if (Take("DEFAULT")) changes.Add(i, null);
                    else if (schemaOnly)
                    {
                        BindScalar(ReadScalar(1), []);
                        changes.Add(i, null);
                    }
                    else if (position + 1 < tokens.Count && tokens[position + 1] is "," or ")" &&
                             tokens[position][0] is '@' or '?')
                        changes.Add(i, ParameterAssignment(ReadParameter(Next()), heap.Columns[i]));
                    else
                    {
                        var expression = BindScalar(ReadScalar(1), []);
                        ValidateMoneyAssignment(expression.Column, heap.Columns[i], false);
                        changes.Add(i, AssignmentValue(expression.Read([]), heap.Columns[i], source: expression.Column));
                    }
                }
                if (Take(","))
                {
                    int count = changes.Count;
                    do
                    {
                        if (!Take("DEFAULT")) ReadScalar(1);
                        count++;
                    } while (Take(","));
                    Require(")");
                    throw InsertCount(names != null, changes.Count, count);
                }
                Require(")");
                tuples?.Add(changes);
            } while (tuples != null && Take(","));
            if (tuples != null) return InsertRows(connection, db, heap, tuples, triggers, inserted);
        }
        var joined = change == null ? default : ChangeJoin(db, heap, change);
        var virtuals = virtualTarget && change == null ? BindComputed(db, tableName, tableName, heap.Columns) : null;
        bool[]? required = virtuals == null && triggers == null && change == null && verb != "INSERT" && heap.LongValues != null ? new bool[heap.Columns.Length] : null;
        Field[] ChangeFields(Sdf? source = null)
        {
            if (virtuals != null) return virtuals.Fields;
            var fields = Fields(tableName, heap.Columns, source);
            if (required != null)
                for (int i = 0; i < fields.Length; i++)
                {
                    if (!fields[i].Column.Long) continue;
                    int ordinal = i;
                    fields[i] = fields[i] with { OnResolve = () => required[ordinal] = true };
                }
            return fields;
        }
        if (verb == "UPDATE")
        {
            assignments = [];
            var fields = joined.Source?.Fields ?? ChangeFields();
            Require("SET");
            do
            {
                string target = Identifier();
                if (change != null && Take("."))
                {
                    if (!Same(target, change.Alias)) throw Syntax();
                    target = Identifier();
                }
                int i = TargetColumn(target);
                if (heap.Columns[i].Identity != null || i == heap.RowVersionOrdinal || heap.Columns[i].SystemColumn) throw Identity.ReadOnly(heap.Columns[i], true);
                Require("=");
                var column = heap.Columns[i];
                if (Take("DEFAULT")) assignments.Add(i, _ => DefaultValue(column));
                else if (position < tokens.Count && tokens[position][0] is '@' or '?' && !HasArithmetic)
                {
                    var value = ParameterAssignment(ReadParameter(Next()), column, update: true);
                    assignments.Add(i, _ => value);
                }
                else
                {
                    Scalar assignment;
                    readingAssignment = true;
                    try { assignment = ReadScalar(1); }
                    finally { readingAssignment = false; }
                    var expression = BindScalar(assignment, fields);
                    ValidateMoneyAssignment(expression.Column, column, true);
                    assignments.Add(i, row => AssignmentValue(expression.Read(row), column, expression.Parameter, expression.Column));
                }
            } while (Take(","));
        }
        var output = verb == "INSERT" ? null : ReadOutput(heap, verb, required);
        if (change != null)
        {
            if (position != change.Start) throw Syntax();
            (position, parameterIndex) = (joined.End, joined.Parameters);
        }
        Func<object[], bool> matches = _ => true;
        IndexCursor? lookup = null;
        statisticsCandidates = null;
        if (verb != "INSERT" && Take("WHERE"))
        {
            bool refresh = !schemaOnly && !temporaryTarget && !virtualTarget && change == null &&
                triggers == null && triggerFrame == null && db.MayNeedStatistics(heap);
            bool first = true;
            void BindChange(int ordinal, KeyRange range)
            {
                bool sample = refresh && Sdf.FixedStatisticsType(heap.Columns[ordinal].Code);
                // Later terms can refresh other indexes without changing the
                // point plan or the lock acquired for the first predicate.
                bool point = first && heap.IndexOwner != null && range.Options == DbRangeOptions.Match;
                first = false;
                if (!sample && !point) return;
                var cursor = db.Lookup(heap, ordinal, range, allowRange: sample);
                if (point && cursor?.SingleLookup == true && heap.Columns[ordinal].Code is not (CeType.Money or CeType.DateTime or CeType.Numeric))
                    lookup = cursor;
                if (sample && cursor?.Parts.Length == 1) AddStatistics(heap, cursor);
                else if (sample && cursor == null) ScanStatistics(db, heap, ordinal);
            }
            matches = Predicate(db, joined.Source?.Fields ?? ChangeFields(db),
                lookup: !temporaryTarget && change == null && (heap.IndexOwner != null || refresh) ? BindChange : null,
                considerLaterKeys: refresh);
        }
        if (!virtualTarget && connection.PointWriter && writeKey?.Encoded?.Cursor is { } primary) lookup = primary;
        if (verb != "INSERT") output ??= Returning(heap, required);
        Take(";");
        if (position != tokens.Count) throw Syntax();

        if (schemaOnly) return (output?.Result, -1);
        if (changeLimit == 0) return (output?.Result, 0);
        int affected = 0;
        List<Transition>? transitions = triggers == null ? null : [];
        if (verb == "INSERT")
        {
            var row = new object[heap.Columns.Length];
            for (int i = 0; i < row.Length; i++)
                row[i] = changes.GetValueOrDefault(i) ?? DefaultValue(heap.Columns[i]);
            if (batch) PrepareInsert(tableName, heap.Columns, names, valuesPosition);
            return AppendRow(connection, db, heap, row, batch, changes);
        }
        else
        {
            bool refreshed = false;
            if (statisticsCandidates != null && connection.WriteStatistics(db, statisticsCandidates) is { } updatedCatalog)
            {
                db = scalarDatabase = updatedCatalog;
                heap = db.Table(tableName, true, indexOnly: heap.IndexOwner != null);
                refreshed = true;
            }
            byte[] Update(object[] original, byte[] previous, object[]? input = null)
            {
                // All assignments, including swaps, see the original row.
                var row = (object[])original.Clone();
                foreach (var (index, evaluate) in assignments!) row[index] = evaluate(input ?? original);
                db.Stamp(heap, row, false);
                return heap.Encode(row, previous, original);
            }
            if (lookup != null)
            {
                var hit = db.ScanIndex(heap, lookup, bookmarks: verb == "DELETE").SingleOrDefault();
                if (hit.Values == null || !matches(hit.Values))
                {
                    if (refreshed) connection.ApplyStatistics(db);
                    return (output?.Result, 0);
                }
                byte[]? updated = null;
                if (verb == "DELETE")
                {
                    output?.Add(hit.Values);
                    if (connection.CheckSecondary && heap.Indexes.Length > 1 &&
                        connection.ReserveIndexes(tableName, db.SecondaryLocks(heap, hit.Values)))
                    {
                        db = connection.Snapshot(command.EffectiveTransaction, true);
                        db.Replay(new PointEdit(tableName, writeKey!.Value, hit.Record, null));
                    }
                    else db.SaveIndexedDelete(heap, hit.Pointer, hit.Index, hit.Values);
                }
                else
                {
                    updated = Update(hit.Values, hit.Record);
                    output?.Add(heap.Decode(updated), hit.Values);
                    bool changed = db.ChangedIndexes(heap, hit.Values, updated, connection.PointWriter, out var locks);
                    bool refresh = locks != null && connection.ProtectCascade(tableName, writeKey!.Value, heap, updated, locks);
                    if (refresh) db = connection.Snapshot(command.EffectiveTransaction, true);
                    connection.ProtectParents(db, heap, updated, hit.Values);
                    if ((locks != null && connection.PointWriter && connection.ReserveIndexes(tableName, locks)) ||
                        refresh || connection.ParentChanged)
                    {
                        // A prior owner may have committed while we waited.
                        // Validate uniqueness on its image using the evaluated row.
                        db = connection.Snapshot(command.EffectiveTransaction, true);
                        db.Replay(new PointEdit(tableName, writeKey!.Value, hit.Record, updated));
                    }
                    else db.SaveIndexedUpdate(heap, hit.Pointer, updated, changed);
                }
                connection.Apply(db, connection.PointWriter ? new PointEdit(tableName, writeKey!.Value, hit.Record, updated) : null);
                return (output?.Result, 1);
            }
            if (heap.IndexOwner != null) heap = db.Table(tableName, true);
            var selected = joined.Source == null ? null : ChangeMatches(joined.Source, matches, verb == "UPDATE");
            var removed = new HashSet<int>();
            for (int i = heap.Rows.Count - 1; i >= 0 && affected < changeLimit; i--)
            {
                object[]? input = null;
                if (selected != null && !selected.TryGetValue(i, out input)) continue;
                var row = heap.DecodeForChange(heap.Rows[i], required);
                if (virtuals != null) input = virtuals.Expand(row);
                if (selected == null && !matches(input ?? row)) continue;
                if (verb == "DELETE") removed.Add(i);
                else db.ReplaceRow(heap, i, Update(row, heap.Rows[i], input));
                transitions?.Add(new(row, verb == "DELETE" ? null : heap.DecodeStorage(heap.Rows[i])));
                output?.Add(verb == "DELETE" ? row : heap.Decode(heap.Rows[i]), row);
                affected++;
            }
            db.DeleteRows(heap, removed);
            if (affected == 0 && refreshed) connection.ApplyStatistics(db);
        }
        if (affected != 0)
        {
            db.Save(heap, verb == "DELETE", updating: verb == "UPDATE");
            if (transitions != null)
                foreach (var row in transitions) FireTriggers(db, connection, heap, triggers!, row);
            if (triggerFrame == null) ApplyTarget(connection, db);
        }
        return (output?.Result, affected);
    }

    // Cache only a validated, single VALUES tuple. The command discards the
    // plan with its tokens. Rebinding after DDL requires the new column array.
    internal sealed record InsertPlan(string Table, int Values, Column[] Columns, int[] Targets)
    {
        internal object[]? Buffer;
    }

    void PrepareInsert(string table, Column[] columns, List<string>? names, int start)
    {
        int count = names?.Count ?? columns.Length;
        for (int i = 0; i < count; i++)
        {
            int token = start + 2 + i * 2;
            if (tokens[token][0] is not ('@' or '?') || tokens[token + 1] is not ("," or ")")) return;
        }
        var targets = new int[count];
        for (int i = 0; i < count; i++)
        {
            int ordinal = names == null ? i : Array.FindIndex(columns, c => Same(c.Name, names[i]));
            // Explicit identity values depend on the session's IDENTITY_INSERT setting.
            if (columns[ordinal].Identity != null) return;
            targets[i] = ordinal;
        }
        command.PreparedInsert = new(table, start, columns, targets);
    }

    // Only the original append batch can reuse the resolved schema. Any
    // barrier, DDL, trigger definition or savepoint restore forces a rebind.
    internal static bool RepeatInsert(SqlCeCommand command, SqlCeConnection session, SqlCeTransaction tx, InsertPlan plan)
    {
        var current = session.Snapshot(tx, false);
        if (!current.HasInsertBatch(plan.Table, plan.Columns)) return false;
        using var write = session.BeginWrite(tx, plan.Table, insert: true, singleInsert: true);
        var db = session.ForInsert(tx);
        // Acquiring the write lock may have replayed edits on a newer image.
        if (db != current) return false;
        var heap = db.InsertTable(plan.Table);
        var tokens = command.Tokens();
        // A repeated INSERT retains only encoded bytes. Lend its command a
        // value buffer for the synchronous bind and clear it even on failure.
        var values = Interlocked.Exchange(ref plan.Buffer, null) ?? new object[plan.Columns.Length];
        try
        {
            int token = plan.Values + 2, parameter = 0;
            foreach (int i in plan.Targets)
            {
                values[i] = ParameterAssignment(ReadParameter(command, tokens[token], false, ref parameter), plan.Columns[i]);
                token += 2;
            }
            for (int i = 0; i < values.Length; i++)
                values[i] ??= DefaultValue(plan.Columns[i]);
            AppendRow(session, db, heap, values, true, null);
            return true;
        }
        finally
        {
            Array.Clear(values);
            plan.Buffer = values;
        }
    }

    static (DataTable? Result, int Affected) AppendRow(SqlCeConnection connection, Sdf db, Heap heap,
        object[] row, bool batch, Dictionary<int, object?>? changes)
    {
        using var allocations = batch ? heap.LongValues?.BeginInsert() : null;
        using var reservation = connection.GenerateIdentity(db, heap, row);
        if (reservation != null && changes != null)
            foreach (int i in changes.Keys)
                if (heap.Columns[i].Identity != null) throw Identity.ReadOnly(heap.Columns[i], false);
        db.Stamp(heap, row, true);
        var encoded = heap.Encode(row, batch: batch);
        connection.ProtectParents(db, heap, encoded);
        connection.Insert(db, heap, encoded, null);
        reservation?.Accept();
        allocations?.Accept();
        return (null, 1);
    }
}

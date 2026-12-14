using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace System.Data.SqlServerCe;

public sealed class SqlCeCommandBuilder : DbCommandBuilder
{
    public SqlCeCommandBuilder() : this(null) { }
    public SqlCeCommandBuilder(SqlCeDataAdapter? adapter)
    {
        QuotePrefix = "[";
        QuoteSuffix = "]";
        DataAdapter = adapter;
    }

    public new SqlCeDataAdapter? DataAdapter
    {
        get => (SqlCeDataAdapter?)base.DataAdapter;
        set => base.DataAdapter = value;
    }

    public override CatalogLocation CatalogLocation
    {
        get => CatalogLocation.Start;
        set { if (value != CatalogLocation.Start) throw new ArgumentException(nameof(CatalogLocation)); }
    }

    [AllowNull]
    public override string CatalogSeparator
    {
        get => ".";
        set { if (value != ".") throw new ArgumentException(nameof(CatalogSeparator)); }
    }

    [AllowNull]
    public override string SchemaSeparator
    {
        get => ".";
        set { if (value != ".") throw new ArgumentException(nameof(SchemaSeparator)); }
    }

    public override ConflictOption ConflictOption
    {
        get => base.ConflictOption;
        set
        {
            // CE starts in this mode but rejects an explicit assignment.
            if (value == ConflictOption.CompareAllSearchableValues)
                throw new NotSupportedException();
            base.ConflictOption = value;
        }
    }

    [AllowNull]
    public override string QuotePrefix
    {
        get => base.QuotePrefix;
        set => base.QuotePrefix = value is "[" or "\"" or "" ? value : throw new ArgumentException(nameof(QuotePrefix));
    }

    [AllowNull]
    public override string QuoteSuffix
    {
        get => base.QuoteSuffix;
        set => base.QuoteSuffix = value is "]" or "\"" or "" ? value : throw new ArgumentException(nameof(QuoteSuffix));
    }

    void ValidateQuotes()
    {
        if ((QuotePrefix == "[" && QuoteSuffix != "]") || (QuotePrefix == "\"" && QuoteSuffix != "\""))
            throw new ArgumentException("Quote prefix and suffix do not match.");
    }

    public override string QuoteIdentifier(string unquotedIdentifier)
    {
        ArgumentNullException.ThrowIfNull(unquotedIdentifier);
        ValidateQuotes();
        if (QuoteSuffix.Length == 0) return unquotedIdentifier;
        return QuotePrefix + unquotedIdentifier.Replace(QuoteSuffix, QuoteSuffix + QuoteSuffix) + QuoteSuffix;
    }

    public override string UnquoteIdentifier(string quotedIdentifier)
    {
        ArgumentNullException.ThrowIfNull(quotedIdentifier);
        ValidateQuotes();
        if (QuoteSuffix.Length == 0 || quotedIdentifier.Length < QuotePrefix.Length + QuoteSuffix.Length ||
            !quotedIdentifier.StartsWith(QuotePrefix, StringComparison.Ordinal) ||
            !quotedIdentifier.EndsWith(QuoteSuffix, StringComparison.Ordinal)) return quotedIdentifier;
        return quotedIdentifier[QuotePrefix.Length..^QuoteSuffix.Length].Replace(QuoteSuffix + QuoteSuffix, QuoteSuffix);
    }

    public new SqlCeCommand GetInsertCommand() => (SqlCeCommand)base.GetInsertCommand();
    public new SqlCeCommand GetUpdateCommand() => (SqlCeCommand)base.GetUpdateCommand();
    public new SqlCeCommand GetDeleteCommand() => (SqlCeCommand)base.GetDeleteCommand();

    protected override string GetParameterName(int parameterOrdinal) =>
        "@p" + parameterOrdinal.ToString(CultureInfo.InvariantCulture);
    protected override string GetParameterName(string parameterName) => "@" + parameterName;
    protected override string GetParameterPlaceholder(int parameterOrdinal) => GetParameterName(parameterOrdinal);

    protected override void ApplyParameterInfo(DbParameter parameter, DataRow row, StatementType statementType,
        bool whereClause)
    {
        var p = (SqlCeParameter)parameter;
        p.IsNullable = (bool)row["AllowDBNull"];
        p.SqlDbType = ((SqlCeType)row["ProviderType"]).SqlDbType;
        if (row["NumericPrecision"] is short precision) p.Precision = checked((byte)precision);
        if (row["NumericScale"] is short scale) p.Scale = checked((byte)scale);
    }

    void Updating(object sender, SqlCeRowUpdatingEventArgs e) => RowUpdatingHandler(e);

    protected override void SetRowUpdatingHandler(DbDataAdapter adapter)
    {
        var typed = (SqlCeDataAdapter)adapter;
        if (typed == DataAdapter) typed.RowUpdating -= Updating;
        else typed.RowUpdating += Updating;
    }
}

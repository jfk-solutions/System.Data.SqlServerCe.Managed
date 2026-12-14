using System.Data.Common;

namespace System.Data.SqlServerCe;

public sealed class SqlCeDataAdapter : DbDataAdapter
{
    public event SqlCeRowUpdatingEventHandler? RowUpdating;
    public event SqlCeRowUpdatedEventHandler? RowUpdated;

    protected override RowUpdatingEventArgs CreateRowUpdatingEvent(DataRow row, IDbCommand? command,
        StatementType statementType, DataTableMapping tableMapping) =>
        new SqlCeRowUpdatingEventArgs(row, command, statementType, tableMapping);

    protected override RowUpdatedEventArgs CreateRowUpdatedEvent(DataRow row, IDbCommand? command,
        StatementType statementType, DataTableMapping tableMapping) =>
        new SqlCeRowUpdatedEventArgs(row, command, statementType, tableMapping);

    protected override void OnRowUpdating(RowUpdatingEventArgs value)
    {
        if (value is SqlCeRowUpdatingEventArgs args) RowUpdating?.Invoke(this, args);
        base.OnRowUpdating(value);
    }

    protected override void OnRowUpdated(RowUpdatedEventArgs value)
    {
        if (value is SqlCeRowUpdatedEventArgs args) RowUpdated?.Invoke(this, args);
        base.OnRowUpdated(value);
    }

    public new void Dispose() => base.Dispose();

    public SqlCeDataAdapter() { }
    public SqlCeDataAdapter(SqlCeCommand selectCommand) => SelectCommand = selectCommand;
    public SqlCeDataAdapter(string selectCommandText, SqlCeConnection selectConnection)
        : this(new SqlCeCommand(selectCommandText, selectConnection)) { }
    public SqlCeDataAdapter(string selectCommandText, string selectConnectionString)
        : this(selectCommandText, new SqlCeConnection(selectConnectionString)) { }

    public new SqlCeCommand? SelectCommand
    {
        get => (SqlCeCommand?)base.SelectCommand;
        set => base.SelectCommand = value;
    }
    public new SqlCeCommand? UpdateCommand
    {
        get => (SqlCeCommand?)base.UpdateCommand;
        set => base.UpdateCommand = value;
    }
    public new SqlCeCommand? InsertCommand
    {
        get => (SqlCeCommand?)base.InsertCommand;
        set => base.InsertCommand = value;
    }
    public new SqlCeCommand? DeleteCommand
    {
        get => (SqlCeCommand?)base.DeleteCommand;
        set => base.DeleteCommand = value;
    }
}

public delegate void SqlCeRowUpdatingEventHandler(object sender, SqlCeRowUpdatingEventArgs e);
public delegate void SqlCeRowUpdatedEventHandler(object sender, SqlCeRowUpdatedEventArgs e);

public sealed class SqlCeRowUpdatingEventArgs : RowUpdatingEventArgs
{
    public SqlCeRowUpdatingEventArgs(DataRow dataRow, IDbCommand? command, StatementType statementType,
        DataTableMapping tableMapping) : base(dataRow, command, statementType, tableMapping) { }

    public new SqlCeCommand? Command
    {
        get => (SqlCeCommand?)base.Command;
        set => base.Command = value;
    }
}

public sealed class SqlCeRowUpdatedEventArgs : RowUpdatedEventArgs
{
    public SqlCeRowUpdatedEventArgs(DataRow dataRow, IDbCommand? command, StatementType statementType,
        DataTableMapping tableMapping) : base(dataRow, command, statementType, tableMapping) { }

    public new SqlCeCommand? Command => (SqlCeCommand?)base.Command;
}

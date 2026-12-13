using System.Data.Common;

namespace System.Data.SqlServerCe;

public sealed class SqlCeDataAdapter : DbDataAdapter
{
    public SqlCeDataAdapter() { }
    public SqlCeDataAdapter(SqlCeCommand selectCommand) => SelectCommand = selectCommand;
    public SqlCeDataAdapter(string selectCommandText, SqlCeConnection connection)
        : this(new SqlCeCommand(selectCommandText, connection)) { }
    public SqlCeDataAdapter(string selectCommandText, string connectionString)
        : this(selectCommandText, new SqlCeConnection(connectionString)) { }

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

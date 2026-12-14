using System.ComponentModel;
using System.Data.SqlServerCe;

static class BindingTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    internal static void Run(SqlCeConnection db)
    {
        using var tx = db.BeginTransaction();
        using var cmd = new SqlCeCommand("SELECT Id,GroupId,Score FROM Ranks ORDER BY Id", db, tx);
        using var cursor = cmd.ExecuteResultSet(ResultSetOptions.Scrollable | ResultSetOptions.Updatable);
        using var view = cursor.ResultSetView;
        var list = (IBindingList)view;
        var events = new List<ListChangedType>();
        view.ListChanged += (_, e) => events.Add(e.ListChangedType);
        Check(list.Count == 4 && list.AllowEdit && list.AllowNew && list.AllowRemove &&
            !list.SupportsSorting && !list.SupportsSearching, "Binding capabilities.");
        view.Columns = ["Score", "Id"];
        Check(view.Ordinals.SequenceEqual(new[] { 2, 0 }), "Binding ordinals.");
        var fields = ((ITypedList)view).GetItemProperties(null);
        var score = fields[0];
        Check(fields.Count == 2 && score.Name == "Score" && score.PropertyType == typeof(int), "Binding projection.");
        var row = (RowView)list[0]!;
        using var other = (ResultSetView)((IListSource)cursor).GetList();
        Check(other != view && row.Equals(((IBindingList)other)[0]), "Equivalent bound rows.");
        var edit = (IEditableObject)row;
        edit.BeginEdit();
        score.SetValue(row, 23);
        edit.CancelEdit();
        Check((int)score.GetValue(row)! == 5, "Cancel bound edit.");
        var competing = (RowView)((IBindingList)other)[0]!;
        competing.UpdatableRecord.SetInt32(2, 35);
        score.SetValue(row, 25);
        edit.EndEdit();
        try { ((IEditableObject)competing).EndEdit(); throw new Exception("Stale edit accepted."); }
        catch (System.Data.DBConcurrencyException) { ((IEditableObject)competing).CancelEdit(); }
        using var query = new SqlCeCommand("SELECT Score FROM Ranks WHERE Id=1", db, tx);
        Check((int)query.ExecuteScalar()! == 25, "Persist bound edit.");
        var added = (RowView)list.AddNew()!;
        ((IEditableObject)added).CancelEdit();
        Check(list.Count == 4, "Cancel bound insertion.");
        added = (RowView)list.AddNew()!;
        added.UpdatableRecord.SetValues(new object[] { 99, 3, 41 });
        ((IEditableObject)added).EndEdit();
        query.CommandText = "SELECT COUNT(*) FROM Ranks";
        Check((int)query.ExecuteScalar()! == 5 && list.Count == 5, "Persist bound insert.");
        list.Remove(added);
        Check((int)query.ExecuteScalar()! == 4 && list.Count == 4, "Persist bound delete.");
        Check(events.SequenceEqual(new[] { ListChangedType.Reset, ListChangedType.ItemAdded,
            ListChangedType.ItemDeleted, ListChangedType.ItemAdded, ListChangedType.ItemDeleted }),
            "Binding notifications.");
        var originalSchema = cursor.GetSchemaTable();
        cmd.CommandText = "SELECT Id FROM Ranks";
        cmd.ExecuteResultSet(ResultSetOptions.Scrollable, cursor);
        var reboundSchema = cursor.GetSchemaTable();
        Check(originalSchema.Rows.Count == 3 && reboundSchema.Rows.Count == 1 &&
            (string)reboundSchema.Rows[0]["ColumnName"] == "Id", "Rebound cursor retained old metadata.");
        try { list.RemoveAt(0); throw new Exception("Stale binding accepted."); }
        catch (InvalidOperationException) { }
        using var read = cursor.ResultSetView;
        var readOnly = (IBindingList)read;
        Check(readOnly.IsReadOnly && readOnly.IsFixedSize && !readOnly.AllowNew, "Read-only binding.");
        try { readOnly.AddNew(); throw new Exception("Read-only insert accepted."); }
        catch (InvalidOperationException) { }
        try { tx.Rollback(); throw new Exception("Rebound cursor did not block rollback."); }
        catch (InvalidOperationException) { }
        cursor.Close();
        tx.Rollback();

        // Managed-only regression. The native runtime is unstable when a
        // closed result set is reused in another transaction.
        using var next = db.BeginTransaction();
        cmd.Transaction = next;
        Check(ReferenceEquals(cursor, cmd.ExecuteResultSet(ResultSetOptions.Scrollable, cursor)) &&
            !cursor.IsClosed && cursor.Read(), "Reopen a closed cursor on a new transaction.");
        try { next.Commit(); throw new Exception("Reopened cursor did not block commit."); }
        catch (InvalidOperationException) { }
        cursor.Close();
        next.Commit();
    }
}

using System.Collections;
using System.ComponentModel;

namespace System.Data.SqlServerCe;

public partial class SqlCeResultSet : IListSource
{
    protected bool ContainsListCollection => false;
    protected IList GetList() => ResultSetView;
    bool IListSource.ContainsListCollection => ContainsListCollection;
    IList IListSource.GetList() => GetList();
    public ResultSetView ResultSetView
    {
        get
        {
            if (IsClosed || !Scrollable) throw new InvalidOperationException("An open scrollable cursor is required.");
            FlushBeforeReuse();
            FetchUnionThrough(int.MaxValue);
            return new(this, table);
        }
    }

    internal void CheckView(DataTable source)
    {
        if (IsClosed || source != table) throw new InvalidOperationException("The view no longer has an active cursor.");
    }

    internal void DeleteViewRow() => SaveRow(delete: true, checkOriginal: true);

    internal DataRow? SaveViewRow(DataRow? row, SqlCeUpdatableRecord record)
    {
        if (row == null) Insert(record, DbInsertOptions.PositionOnInsertedRow);
        else
        {
            int index = table.Rows.IndexOf(row);
            if (index < 0 || !Move(index)) throw new DBConcurrencyException();
            int count = table.Rows.Count;
            edit = record;
            try { SaveRow(delete: false, checkOriginal: true); }
            finally { edit = null; }
            // An updated key can leave the active index range.
            if (table.Rows.Count < count) return null;
        }
        return position < 0 ? null : table.Rows[position];
    }
}

public sealed class ResultSetView : ITypedList, IBindingList, IDisposable
{
    readonly SqlCeResultSet cursor;
    readonly DataTable table;
    readonly List<RowView> rows = [];
    int[] ordinals;
    RowView? pending;
    bool disposed;

    internal ResultSetView(SqlCeResultSet cursor, DataTable table)
    {
        this.cursor = cursor;
        this.table = table;
        ordinals = Enumerable.Range(0, table.Columns.Count).ToArray();
        foreach (DataRow row in table.Rows) rows.Add(new(this, row));
    }

    void Check(bool write = false)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cursor.CheckView(table);
        if (write && !cursor.Updatable) throw new InvalidOperationException("The view is read-only.");
    }

    public int[] Ordinals
    {
        get => (int[])ordinals.Clone();
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Any(i => i < 0 || i >= table.Columns.Count)) throw new IndexOutOfRangeException();
            ordinals = (int[])value.Clone();
        }
    }

    public string[] Columns
    {
        get => ordinals.Select(i => table.Columns[i].ColumnName).ToArray();
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            Ordinals = value.Select(name => table.Columns.IndexOf(name)).ToArray();
        }
    }

    public event ListChangedEventHandler? ListChanged;
    void Notify(ListChangedType type, int index) => ListChanged?.Invoke(this, new(type, index));

    internal SqlCeUpdatableRecord Fetch(DataRow? row)
    {
        Check();
        var record = new SqlCeUpdatableRecord(table);
        if (row != null)
        {
            if (row.RowState == DataRowState.Detached) throw new DBConcurrencyException();
            for (int i = 0; i < table.Columns.Count; i++)
                record.SetValue(i, row[i] is byte[] bytes ? bytes.ToArray() : row[i]);
        }
        return record;
    }

    internal void Save(RowView item)
    {
        Check(true);
        int index = rows.IndexOf(item);
        if (index < 0) throw new DBConcurrencyException();
        bool adding = pending == item;
        var saved = cursor.SaveViewRow(item.Row, item.UpdatableRecord);
        if (adding) pending = null;
        rows.RemoveAt(index);
        item.Refresh(saved);
        if (saved == null) Notify(ListChangedType.ItemDeleted, index);
        else
        {
            int target = Math.Min(table.Rows.IndexOf(saved), rows.Count);
            rows.Insert(target, item);
            if (!adding || index != target) Notify(ListChangedType.Reset, target);
        }
    }

    internal void Cancel(RowView item)
    {
        if (item != pending) return;
        int index = rows.IndexOf(item);
        pending = null;
        rows.RemoveAt(index);
        Notify(ListChangedType.ItemDeleted, index);
    }

    object IBindingList.AddNew()
    {
        Check(true);
        if (pending != null) ((IEditableObject)pending).EndEdit();
        pending = new(this, null);
        rows.Add(pending);
        Notify(ListChangedType.ItemAdded, rows.Count - 1);
        return pending;
    }

    void IList.RemoveAt(int index)
    {
        Check(true);
        var item = rows[index];
        if (pending == item) { Cancel(item); return; }
        int position = table.Rows.IndexOf(item.Row!);
        if (position < 0 || !cursor.Move(position)) throw new DBConcurrencyException();
        cursor.DeleteViewRow();
        rows.RemoveAt(index);
        Notify(ListChangedType.ItemDeleted, index);
    }

    void IList.Remove(object? value)
    {
        int index = ((IList)this).IndexOf(value);
        if (index >= 0) ((IList)this).RemoveAt(index);
    }

    string ITypedList.GetListName(PropertyDescriptor[]? accessors) => "";
    PropertyDescriptorCollection ITypedList.GetItemProperties(PropertyDescriptor[]? accessors) =>
        new(ordinals.Select(i => new Field(table.Columns[i])).ToArray(), true);

    sealed class Field(DataColumn column) : PropertyDescriptor(column.ColumnName, null)
    {
        public override Type ComponentType => typeof(RowView);
        public override Type PropertyType => column.DataType;
        public override bool IsReadOnly => false;
        public override object? GetValue(object? component) => ((RowView)component!).UpdatableRecord[column.Ordinal];
        public override void SetValue(object? component, object? value)
        {
            ((RowView)component!).UpdatableRecord.SetValue(column.Ordinal, value ?? DBNull.Value);
            OnValueChanged(component, EventArgs.Empty);
        }
        public override bool CanResetValue(object component) => false;
        public override void ResetValue(object component) => ((RowView)component).UpdatableRecord.SetDefault(column.Ordinal);
        public override bool ShouldSerializeValue(object component) => false;
    }

    bool IBindingList.AllowNew => cursor.Updatable;
    bool IBindingList.AllowEdit => cursor.Updatable;
    bool IBindingList.AllowRemove => cursor.Updatable;
    bool IBindingList.SupportsChangeNotification => true;
    bool IBindingList.SupportsSorting => false;
    bool IBindingList.SupportsSearching => false;
    bool IBindingList.IsSorted => throw new NotSupportedException();
    PropertyDescriptor? IBindingList.SortProperty => throw new NotSupportedException();
    ListSortDirection IBindingList.SortDirection => throw new NotSupportedException();
    void IBindingList.AddIndex(PropertyDescriptor property) => throw new NotSupportedException();
    void IBindingList.RemoveIndex(PropertyDescriptor property) => throw new NotSupportedException();
    void IBindingList.ApplySort(PropertyDescriptor property, ListSortDirection direction) => throw new NotSupportedException();
    void IBindingList.RemoveSort() => throw new NotSupportedException();
    int IBindingList.Find(PropertyDescriptor property, object key) => throw new NotSupportedException();
    int ICollection.Count { get { Check(); return rows.Count; } }
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => this;
    void ICollection.CopyTo(Array array, int index) => ((ICollection)rows).CopyTo(array, index);
    IEnumerator IEnumerable.GetEnumerator() => rows.GetEnumerator();
    bool IList.IsFixedSize => !cursor.Updatable;
    bool IList.IsReadOnly => !cursor.Updatable;
    object? IList.this[int index]
    {
        get { Check(); return rows[index]; }
        set => throw new NotSupportedException();
    }
    int IList.IndexOf(object? value) => value is RowView item ? rows.IndexOf(item) : -1;
    bool IList.Contains(object? value) => ((IList)this).IndexOf(value) >= 0;
    int IList.Add(object? value) => throw new NotSupportedException();
    void IList.Insert(int index, object? value) => throw new NotSupportedException();
    void IList.Clear() => throw new NotSupportedException();
    void IDisposable.Dispose()
    {
        disposed = true;
        rows.Clear();
        pending = null;
        ListChanged = null;
    }
}

public sealed class RowView : IEditableObject, IDataErrorInfo, IDisposable
{
    readonly ResultSetView view;
    SqlCeUpdatableRecord? record;
    object?[]? original;
    internal DataRow? Row { get; private set; }

    internal RowView(ResultSetView view, DataRow? row)
    {
        this.view = view;
        Row = row;
    }

    internal void Refresh(DataRow? row)
    {
        Row = row;
        record = null;
        original = null;
    }

    public SqlCeUpdatableRecord UpdatableRecord
    {
        get
        {
            if (record != null) return record;
            record = view.Fetch(Row);
            original = Row?.ItemArray;
            return record;
        }
    }
    void IEditableObject.BeginEdit() => _ = UpdatableRecord;
    void IEditableObject.CancelEdit()
    {
        Refresh(Row);
        view.Cancel(this);
    }
    void IEditableObject.EndEdit()
    {
        if (Row != null)
        {
            if (record == null) return;
            var comparer = StructuralComparisons.StructuralEqualityComparer;
            bool changed = false;
            for (int i = 0; i < original!.Length; i++)
                if (record.IsSetAsDefault(i) || !comparer.Equals(original[i], record.Stored(i)))
                    changed = true;
            if (!changed) { Refresh(Row); return; }
            if (Row.RowState == DataRowState.Detached || !comparer.Equals(original, Row.ItemArray))
                throw new DBConcurrencyException("Another view changed the row.");
        }
        view.Save(this);
    }
    string IDataErrorInfo.Error => "";
    string IDataErrorInfo.this[string columnName] => "";
    public override bool Equals(object? other) => ReferenceEquals(this, other) ||
        Row != null && other is RowView view && Row == view.Row;
    public override int GetHashCode() => Row?.GetHashCode() ?? base.GetHashCode();
    public void Dispose() => Refresh(Row);
}

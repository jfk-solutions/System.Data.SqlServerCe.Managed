namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    internal PageImage EmptyTemporary(SqlCeConnectionStringBuilder options) =>
        Empty(pages.Locale, options, pages.CaseSensitive);
}

public sealed partial class SqlCeConnection
{
    // The public connection owns an immutable, memory-only CE image. Each
    // explicit transaction stages a private version until its durable commit.
    sealed record TemporaryChange(PageImage? Original, PageImage Next);
    volatile PageImage? temporary;
    TemporaryChange? temporaryChange;
    readonly object temporaryGate = new();

    internal PageImage? TemporaryImage => temporaryChange?.Next ?? (parent ?? this).temporary;

    internal void ApplyTemporary(PageImage? original, Sdf db)
    {
        var image = db.Image;
        image.Seal();
        var owner = parent ?? this;
        lock (owner.temporaryGate)
        {
            if (TemporaryImage != original) throw new DBConcurrencyException("Temporary tables changed concurrently.");
            if (transaction == null) temporary = image;
            else temporaryChange = new(temporaryChange == null ? original : temporaryChange.Original, image);
        }
    }

    void CommitWithTemporaryTables(SqlCeTransaction tx, CommitMode mode, TemporaryChange change)
    {
        var owner = parent ?? this;
        lock (owner.temporaryGate)
        {
            if (owner.temporary != change.Original)
                throw new DBConcurrencyException("Temporary tables changed since the transaction's first write.");
            FinishDatabase(tx, true, mode);
            owner.temporary = change.Next;
        }
    }
}

internal sealed partial class Statement
{
    Sdf? temporaryDb;
    PageImage? temporaryBase;
    bool temporaryTarget;

    Sdf TemporaryDatabase(SqlCeConnection connection)
    {
        if (temporaryDb != null) return temporaryDb;
        var main = connection.Snapshot(command.EffectiveTransaction, false);
        var options = new SqlCeConnectionStringBuilder();
        temporaryBase = connection.TemporaryImage;
        var working = temporaryBase?.Fork() ?? main.EmptyTemporary(options);
        return temporaryDb = new Sdf(working, options, writable: true);
    }

    // Quoted identifiers such as [#Items] can name existing permanent tables.
    string TargetIdentifier()
    {
        string name = Identifier();
        temporaryTarget = tokens[position - 1][0] == '#';
        return name;
    }

    Sdf TargetSnapshot(SqlCeConnection connection) =>
        temporaryTarget ? TemporaryDatabase(connection) : connection.Snapshot(command.EffectiveTransaction, true);

    SqlCeConnection.WriteScope? SchemaWrite(SqlCeConnection connection, string table) =>
        temporaryTarget ? null : connection.BeginWrite(command.EffectiveTransaction, table, ddl: true);

    void ApplyTarget(SqlCeConnection connection, Sdf db)
    {
        if (temporaryTarget) connection.ApplyTemporary(temporaryBase, db);
        else connection.Apply(db);
    }

    SqlCeConnection.Reservation? InsertIdentity(SqlCeConnection connection, Sdf db, Heap heap,
        object[] values, IEnumerable<int> supplied)
    {
        if (!temporaryTarget) return connection.GenerateIdentity(db, heap, values);
        int i = Array.FindIndex(heap.Columns, c => c.Identity != null);
        if (i < 0) return null;
        var column = heap.Columns[i];
        if (supplied.Contains(i)) throw Identity.ReadOnly(column, false);
        // Object identifiers in a private catalog can overlap permanent IDs.
        // Never put this counter in the durable transaction's reservation map.
        var counter = IdentityCounter.Read(heap.Root!, column.Code);
        counter.Advance(column.Identity!.Increment).Write(heap.Root!);
        values[i] = column.Code == CeType.Int ? (object)checked((int)counter.Value) : counter.Value;
        connection.RecordIdentity(counter.Value);
        return null;
    }

    Source OtherStoreSource(string name, bool temporary, bool forResultSet)
    {
        if (forResultSet || rowRequest != null || triggerFrame != null) throw Syntax();
        var connection = command.ExecutionConnection;
        var remote = temporary ? TemporaryDatabase(connection) : connection.Snapshot(command.EffectiveTransaction, false);
        if (!temporary && !connection.ProtectRead(name)) throw new DBConcurrencyException("Source changed during temporary table write.");
        string alias = Alias() ?? name;
        if (remote.HasDefinitionTable && position < tokens.Count && Same(tokens[position], "WHERE") &&
            ManagedSource(remote, remote.Table(name, false, indexOnly: true), alias) is { } managed) return managed;
        var heap = remote.Table(name, false, indexOnly: schemaOnly);
        var rows = heap.Rows.Select((record, i) => new Row(heap.Decode(record), i));
        if (BindComputed(remote, name, alias, heap.Columns) is { } virtuals) return virtuals.Project(rows);
        var fields = Fields(alias, heap.Columns, remote, name);
        // Never pass a page or index owner to the other database.
        return new(fields, rows, null);
    }
}

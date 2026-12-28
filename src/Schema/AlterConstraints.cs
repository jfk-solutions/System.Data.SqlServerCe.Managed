namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    void CheckConstraintName(string table, string? name)
    {
        if (name != null && catalog.Any(r => Short(r, 15) is 2 or 8 &&
            Same(Name(r, 0), table) && Same(Name(r, 1), name)))
            throw new SqlCeException(new SqlCeError(0, -2147217767,
                $"Constraint already exists. [ {name} ]", [name, "", ""]));
    }

    void ValidateNewKey(string table, Heap heap, KeyDefinition key)
    {
        if (key.Primary && Tracking(table)?.Type == TrackingKeyType.PrimaryKey)
            throw TrackedDdl(table);
        CheckConstraintName(table, key.Name);
        if (key.Primary && heap.Indexes.Any(ix => ix.Primary))
            throw new SqlCeException(new SqlCeError(25085, -2147217767,
                "The table already has a primary key.", ["", "", ""]));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in key.Columns)
        {
            if (!seen.Add(name))
                throw new SqlCeException(new SqlCeError(0, -2147217858,
                    "A column ID occurred more than once in the specification.", ["", "", ""]));
            var column = heap.Columns.FirstOrDefault(c => Same(c.Name, name)) ??
                throw new SqlCeException(new SqlCeError(0, -2147217903, $"Invalid column ID. [ {name} ]", ["", name, ""]));
            if (key.Primary && column.Nullable)
                throw new SqlCeException(new SqlCeError(25072, -2147467259,
                    $"Primary keys cannot be created on columns that support null values. [ Column name = {name} ]",
                    [name, "", ""]));
        }
    }

    internal void CreateForeignKey(string table, ForeignKeyDefinition key)
    {
        ValidateCatalog();
        var heap = Table(table, true);
        string name = Name(catalog.Single(r => Short(r, 15) == 1 && Same(Name(r, 1), table)), 1);
        CheckConstraintName(name, key.Name);
        int objectId = Int(pages[0], 24);
        AddForeignKey(name, heap.Columns.ToList(), key, ref objectId);
        CheckReferences(name, false, new(StringComparer.OrdinalIgnoreCase));
        SaveCatalog(objectId);
    }

    internal void DropConstraint(string table, string name)
    {
        if (HasTable(ObjectTable) && Checks(table).Any(d => Same(d.Name, name)))
        {
            DropDefinition(name, "CHECK");
            return;
        }
        ValidateCatalog();
        var heap = Table(table, true);
        var constraint = catalog.SingleOrDefault(r => Short(r, 15) == 8 &&
            Same(Name(r, 0), table) && Same(Name(r, 1), name)) ??
            throw new SqlCeException(new SqlCeError(25060, -2147217781,
                $"The foreign key constraint does not exist. [ {name} ]", [name, "", ""]));
        int kind = Int(constraint, 61);
        if (kind == 3)
        {
            AlterColumn(table, Name(constraint, 9), null, null, null);
            return;
        }
        if (kind == 2)
        {
            catalog.Remove(constraint);
            SaveCatalog(Int(pages[0], 24));
            return;
        }
        if (kind is not (0 or 1)) throw new NotSupportedException("Unsupported constraint type.");
        string indexName = Name(constraint, 5);
        if (catalog.Any(r => Short(r, 15) == 8 && Int(r, 61) == 2 &&
            Same(Name(r, 7), table) && Same(Name(r, 6), indexName)))
            throw new SqlCeException(new SqlCeError(25077, -2147467259,
                $"The constraint cannot be removed because it is referenced by another constraint. [ Constraint name = {name} ]",
                [name, "", ""]));
        if (kind == 0 && Tracking(table)?.Type == TrackingKeyType.PrimaryKey)
            throw TrackedDdl(table);
        var index = heap.Indexes.Single(i => Same(i.Name, indexName));
        var row = catalog.Single(r => Short(r, 15) == 2 && Same(Name(r, 0), table) && Same(Name(r, 1), indexName));
        if (!index.Unique || index.Primary != (kind == 0) || row[14] == 0)
            throw new NotSupportedException("Unsupported constraint index.");
        catalog.Remove(constraint);
        RemoveIndex(table, heap, index, row);
    }
}

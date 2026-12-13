using System.Data.Common;
using System.Globalization;

namespace System.Data.SqlServerCe;

public sealed partial class SqlCeConnection
{
    public string? DatabaseIdentifier { get; private set; }

    Sdf MetadataSnapshot()
    {
        if (file == null) throw new InvalidOperationException("The connection is closed.");
        return Snapshot(transaction, false);
    }

    public List<KeyValuePair<string, string>> GetDatabaseInfo() => MetadataSnapshot().DatabaseInfo();
    public override DataTable GetSchema() => GetSchema(DbMetaDataCollectionNames.MetaDataCollections);
    public override DataTable GetSchema(string collectionName) => GetSchema(collectionName, null);
    public override DataTable GetSchema(string collectionName, string?[]? restrictionValues) =>
        SchemaCollections.Read(MetadataSnapshot(), collectionName, restrictionValues ?? []);
}

internal sealed partial class Sdf
{
    internal List<KeyValuePair<string, string>> DatabaseInfo() =>
    [
        new("Locale Identifier", Int(pages[0], 40).ToString(CultureInfo.InvariantCulture)),
        new("Encryption Mode", cipher == null ? "" : "Platform Default"),
        new("Case Sensitive", bool.FalseString)
    ];
}

internal static class SchemaCollections
{
    sealed record Collection(string Name, int Parts, string? View = null, string Fields = "",
        params (string Name, string Field)[] Restrictions);

    const string Table = "TABLE_CATALOG TABLE_SCHEMA TABLE_NAME ";
    const string Index = Table + "INDEX_CATALOG INDEX_SCHEMA INDEX_NAME";
    static readonly Collection[] Collections =
    [
        new("MetaDataCollections", 0), new("DataSourceInformation", 0), new("DataTypes", 0),
        new("Restrictions", 0), new("ReservedWords", 0),
        new("Tables", 1, "TABLES", Table + "TABLE_TYPE",
            ("Catalog", "TABLE_CATALOG"), ("Owner", "TABLE_SCHEMA"), ("Table", "TABLE_NAME"), ("TableType", "TABLE_TYPE")),
        new("Columns", 2, "COLUMNS", Table + "COLUMN_NAME ORDINAL_POSITION COLUMN_DEFAULT IS_NULLABLE DATA_TYPE " +
            "CHARACTER_MAXIMUM_LENGTH CHARACTER_OCTET_LENGTH NUMERIC_PRECISION NUMERIC_SCALE DATETIME_PRECISION " +
            "CHARACTER_SET_CATALOG CHARACTER_SET_SCHEMA CHARACTER_SET_NAME COLLATION_CATALOG",
            ("Catalog", "TABLE_CATALOG"), ("Owner", "TABLE_SCHEMA"), ("Table", "TABLE_NAME"), ("Column", "COLUMN_NAME")),
        new("Indexes", 2, "INDEXES", Index,
            ("Catalog", "INDEX_CATALOG"), ("Owner", "INDEX_SCHEMA"), ("Table", "TABLE_NAME"), ("Name", "INDEX_NAME")),
        new("IndexColumns", 3, "INDEXES", Index + " COLUMN_NAME ORDINAL_POSITION",
            ("Catalog", "INDEX_CATALOG"), ("Owner", "INDEX_SCHEMA"), ("Table", "TABLE_NAME"),
            ("Index", "INDEX_NAME"), ("Column", "COLUMN_NAME")),
        new("ForeignKeys", 2, "TABLE_CONSTRAINTS", "CONSTRAINT_CATALOG CONSTRAINT_SCHEMA CONSTRAINT_NAME " + Table +
            "CONSTRAINT_TYPE IS_DEFERRABLE INITIALLY_DEFERRED",
            ("Catalog", "CONSTRAINT_CATALOG"), ("Owner", "CONSTRAINT_SCHEMA"), ("Table", "TABLE_NAME"),
            ("Constraint", "CONSTRAINT_NAME"))
    ];

    static DataTable Define(string name, string fields, params Type[] types)
    {
        var result = new DataTable(name) { Locale = CultureInfo.InvariantCulture };
        foreach (var field in fields.Split(' '))
            result.Columns.Add(field, types[result.Columns.Count]);
        return result;
    }

    internal static DataTable Read(Sdf db, string name, string?[] filters)
    {
        var collection = Collections.SingleOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"The requested collection ({name}) is not defined.");
        if (filters.Length > collection.Restrictions.Length)
            throw new ArgumentException($"Too many restrictions for {collection.Name}.");
        switch (collection.Name)
        {
            case "MetaDataCollections":
                var meta = Define(collection.Name, "CollectionName NumberOfRestrictions NumberOfIdentifierParts",
                    typeof(string), typeof(int), typeof(int));
                foreach (var c in Collections) meta.Rows.Add(c.Name, c.Restrictions.Length, c.Parts);
                return meta;
            case "Restrictions":
                var restrictions = Define(collection.Name,
                    "CollectionName RestrictionName ParameterName RestrictionDefault RestrictionNumber",
                    typeof(string), typeof(string), typeof(string), typeof(string), typeof(int));
                foreach (var c in Collections)
                    for (int i = 0; i < c.Restrictions.Length; i++)
                    {
                        var r = c.Restrictions[i];
                        restrictions.Rows.Add(c.Name, r.Name, "@" + r.Name, r.Field, i + 1);
                    }
                return restrictions;
            case "DataTypes": return DataTypes();
            case "DataSourceInformation": return SourceInformation();
            case "ReservedWords":
                var words = Define(collection.Name, "ReservedWord", typeof(string));
                foreach (string word in Reserved.Split(' ')) words.Rows.Add(word);
                return words;
        }

        var (columns, rows) = db.SchemaView(collection.View!);
        var ordinals = columns.Select((c, i) => (c.Name, i)).ToDictionary(x => x.Name, x => x.i);
        var fields = collection.Fields.Split(' ').Select(f => ordinals[f]).ToArray();
        var result = new DataTable(collection.Name);
        foreach (int i in fields)
        {
            var c = columns[i];
            result.Columns.Add(c.Name, c.Bit ? typeof(string) : c.Type);
        }
        bool Matches(object[] row)
        {
            for (int i = 0; i < filters.Length; i++)
                if (filters[i] is { } filter && !filter.Equals(row[ordinals[collection.Restrictions[i].Field]] as string,
                    StringComparison.OrdinalIgnoreCase)) return false;
            return collection.Name switch
            {
                "Indexes" => (int)row[ordinals["ORDINAL_POSITION"]] == 1,
                "ForeignKeys" => (string)row[ordinals["CONSTRAINT_TYPE"]] == "FOREIGN KEY",
                _ => true
            };
        }
        var selected = rows.Where(Matches);
        if (collection.Name == "Columns")
            selected = selected.OrderBy(row => (string)row[ordinals["TABLE_NAME"]], StringComparer.OrdinalIgnoreCase)
                .ThenBy(row => (string)row[ordinals["COLUMN_NAME"]], StringComparer.OrdinalIgnoreCase);
        foreach (var row in selected)
            result.Rows.Add(fields.Select(i => row[i] is bool flag ? flag ? "YES" : "NO" : row[i]).ToArray());
        result.AcceptChanges();
        return result;
    }

    static DataTable SourceInformation()
    {
        var result = Define("DataSourceInformation", "CompositeIdentifierSeparatorPattern DataSourceProductName " +
            "DataSourceProductVersion DataSourceProductVersionNormalized GroupByBehavior IdentifierPattern IdentifierCase " +
            "OrderByColumnsInSelect ParameterMarkerFormat ParameterMarkerPattern ParameterNameMaxLength ParameterNamePattern " +
            "QuotedIdentifierPattern QuotedIdentifierCase StatementSeparatorPattern StringLiteralPattern SupportedJoinOperators",
            typeof(string), typeof(string), typeof(string), typeof(string), typeof(GroupByBehavior), typeof(string),
            typeof(IdentifierCase), typeof(bool), typeof(string), typeof(string), typeof(int), typeof(string),
            typeof(string), typeof(IdentifierCase), typeof(string), typeof(string), typeof(SupportedJoinOperators));
        const string parameter = @"[\p{Lo}\p{Lu}\p{Ll}\p{Lm}_@#][\p{Lo}\p{Lu}\p{Ll}\p{Lm}\p{Nd}\uff3f_#\$]*|(\?\s*$)";
        const string identifier = """(^[\p{Lo}\p{Lu}\p{Ll}_@#][\p{Lo}\p{Lu}\p{Ll}\p{Nd}@$#_]*$)|(^\[([^\]\0]|\]\])+\]$)|(^\"([^\"\0]|\"\")+\"$)""";
        result.Rows.Add(".", "Microsoft® SQL Server® Compact", "4.0.8876.1", "04.00.8876.01", 2, identifier,
            1, false, "{0}", "@" + parameter, 128, parameter, @"(([^\]]|\]\])*)", 1, "", "'(([^']|'')*)'", 7);
        return result;
    }

    const string Reserved =
        "ADD ALL ALTER AND ANY APPLY AS ASC AUTHORIZATION BACKUP BEGIN BETWEEN BREAK BROWSE BULK BY CASCADE CASE CAST " +
        "CHECK CHECKPOINT CLOSE CLUSTERED COALESCE COLLATE COLUMN COMMIT COMPUTE CONSTRAINT CONTAINS CONTAINSTABLE " +
        "CONTINUE CONVERT CREATE CROSS CURRENT CURRENT_DATE CURRENT_TIME CURRENT_TIMESTAMP CURRENT_USER CURSOR DATABASE " +
        "DBCC DEALLOCATE DECLARE DEFAULT DELETE DENY DESC DISK DISTINCT DISTRIBUTED DOUBLE DROP DUMP ELSE END ERRLVL " +
        "ESCAPE EXCEPT EXEC EXECUTE EXISTS EXIT EXTERNAL FETCH FILE FILLFACTOR FIRST FOR FOREIGN FREETEXT FREETEXTTABLE " +
        "FROM FULL FUNCTION GOTO GRANT GROUP HAVING HOLDLOCK IDENTITY IDENTITY_INSERT IDENTITYCOL IF IN INDEX INNER " +
        "INSERT INTERSECT INTO IS JOIN KEY KILL LEFT LIKE LINENO LOAD NATIONAL NEXT NOCHECK NONCLUSTERED NOT NULL " +
        "NULLIF OF OFF OFFSET OFFSETS ON ONLY OPEN OPENDATASOURCE OPENQUERY OPENROWSET OPENXML OPTION OR ORDER OUTER " +
        "OVER PERCENT PIVOT PLAN PRIMARY PRINT PROC PROCEDURE PUBLIC RAISERROR READ READTEXT RECONFIGURE REFERENCES " +
        "REPLICATION RESTORE RESTRICT RETURN REVERT REVOKE RIGHT ROLLBACK ROW ROWCOUNT ROWGUIDCOL ROWS RULE SAVE SCHEMA " +
        "SELECT SESSION_USER SET SETUSER SHUTDOWN SOME STATISTICS SYSTEM_USER TABLE TEXTSIZE THEN TO TOP TRAN TRANSACTION " +
        "TRIGGER TRUNCATE TSEQUAL UNION UNIQUE UNPIVOT UPDATE UPDATETEXT USE USER VALUES VARYING VIEW WAITFOR WHEN " +
        "WHERE WHILE WITH WRITETEXT XMLUNNEST";

    static DataTable DataTypes()
    {
        var result = Define("DataTypes", "TypeName ProviderDbType ColumnSize CreateFormat CreateParameters DataType " +
            "IsAutoincrementable IsBestMatch IsCaseSensitive IsFixedLength IsFixedPrecisionScale IsLong IsNullable " +
            "IsSearchable IsSearchableWithLike IsUnsigned MaximumScale MinimumScale IsConcurrencyType IsLiteralsSupported " +
            "LiteralPrefix LiteralSuffix NativeDataType", typeof(string), typeof(int), typeof(int), typeof(string),
            typeof(string), typeof(string), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool),
            typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(short), typeof(short),
            typeof(bool), typeof(bool), typeof(string), typeof(string), typeof(string));

        void Add(string name, int id, int size, Type type)
        {
            bool variable = name is "nvarchar" or "varbinary";
            bool sized = variable || name is "nchar" or "binary";
            bool large = name is "image" or "ntext";
            bool timestamp = name == "rowversion";
            bool number = name == "numeric";
            bool exact = number || name is "smallint" or "int" or "tinyint" or "bigint" or "money";
            string format = timestamp ? "timestamp" : number ? "numeric({0}, {1})" : sized ? name + "({0})" : name;
            string? parameters = number ? "precision,scale" : variable ? "max length" : sized ? "length" : null;
            bool quoted = name is "uniqueidentifier" or "datetime" || id == 130;
            string? prefix = id == 130 ? "N'" : quoted ? "'" : id == 128 ? "0x" : name == "money" ? "$" : null;
            result.Rows.Add(name, id, size, format, parameters, type.FullName, timestamp || name is "int" or "bigint",
                !large && (!sized || variable), false, !variable && !large, exact, large, !timestamp, !large,
                name != "image", exact || name is "float" or "real" ? name == "tinyint" : DBNull.Value,
                number ? 38 : DBNull.Value, number ? 0 : DBNull.Value, timestamp, DBNull.Value,
                prefix, quoted ? "'" : null, DBNull.Value);
        }

        Add("smallint", 2, 5, typeof(short));
        Add("int", 3, 10, typeof(int));
        Add("real", 4, 7, typeof(float));
        Add("float", 5, 15, typeof(double));
        Add("money", 6, 19, typeof(decimal));
        Add("bit", 11, 2, typeof(bool));
        Add("tinyint", 17, 3, typeof(sbyte));
        Add("bigint", 20, 19, typeof(long));
        Add("uniqueidentifier", 72, 16, typeof(Guid));
        Add("varbinary", 128, 8000, typeof(byte[]));
        Add("binary", 128, 8000, typeof(byte[]));
        Add("image", 128, 1073741823, typeof(byte[]));
        Add("nvarchar", 130, 4000, typeof(string));
        Add("nchar", 130, 4000, typeof(string));
        Add("ntext", 130, 536870911, typeof(string));
        Add("numeric", 131, 38, typeof(decimal));
        Add("datetime", 135, 23, typeof(DateTime));
        Add("rowversion", 128, 8, typeof(byte[]));
        return result;
    }
}

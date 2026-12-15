using System.Collections;
using System.Runtime.Serialization;
using System.Data.Common;

namespace System.Data.SqlServerCe;

[Serializable]
public class SqlCeException : DbException
{
    const string ErrorField = "__Errors__";

    internal SqlCeException(SqlCeError error) : this(new SqlCeErrorCollection([error])) { }
    internal SqlCeException(SqlCeErrorCollection errors)
        : base(errors.Count == 0 ? "" : errors[0].Message, errors.Count == 0 ? -1 : errors[0].HResult) =>
        Errors = errors;

    internal static SqlCeException Capacity(int required)
    {
        var error = new SqlCeError(25104, -2147467259,
            "The database file is larger than the configured maximum database size. " +
            "This setting takes effect on the first concurrent database connection only. " +
            $"[ Required Max Database Size (in MB; 0 if unknown) = {required} ]", ["", "", ""]);
        error.NumericErrorParameters[0] = required;
        return new SqlCeException(error);
    }

    internal static SqlCeException CreateException(SqlCeErrorCollection errors) => errors[0].NativeError switch
    {
        25090 => new SqlCeLockTimeoutException(errors),
        25126 => new SqlCeTransactionInProgressException(errors),
        25138 => new SqlCeInvalidDatabaseFormatException(errors),
        _ => new SqlCeException(errors)
    };

    internal static SqlCeException FromError(SqlCeError error) => CreateException(new SqlCeErrorCollection([error]));

    [Obsolete("Formatter-based serialization is obsolete.")]
    protected SqlCeException(SerializationInfo info, StreamingContext context) : base(info, context)
    {
        // Earlier managed previews stored the collection under the property name.
        var fields = info.GetEnumerator();
        SqlCeErrorCollection? previous = null;
        while (fields.MoveNext())
        {
            if (fields.Name == ErrorField && fields.Value is SqlCeErrorCollection errors)
            {
                Errors = errors;
                return;
            }
            if (fields.Name == nameof(Errors)) previous = fields.Value as SqlCeErrorCollection;
        }
        Errors = previous ?? throw new SerializationException("Missing error collection.");
    }

    [Obsolete("Formatter-based serialization is obsolete.")]
    public override void GetObjectData(SerializationInfo info, StreamingContext context)
    {
        base.GetObjectData(info, context);
        info.AddValue(ErrorField, Errors);
    }

    public SqlCeErrorCollection Errors { get; }
    public int NativeError => Errors.Count == 0 ? -1 : Errors[0].NativeError;
    public new int HResult => Errors.Count == 0 ? -1 : Errors[0].HResult;
    public override string Message => Errors.Count == 1 ? Errors[0].Message :
        string.Join("; ", Errors.Cast<SqlCeError>().Select(e => e.Message));
    public override string Source => Errors.Count == 0 ? "" : Errors[0].Source;

    internal static SqlCeException Duplicate(string table, string index, int hresult = -2147217873) => new(new SqlCeError(
        25016, hresult, "A duplicate value cannot be inserted into a unique index. " +
        $"[ Table name = {table},Constraint name = {index} ]", [table, index, ""]));
}

[Serializable]
public class SqlCeInvalidDatabaseFormatException : SqlCeException
{
    internal SqlCeInvalidDatabaseFormatException(SqlCeErrorCollection errors) : base(errors) { }

    [Obsolete("Formatter-based serialization is obsolete.")]
    protected SqlCeInvalidDatabaseFormatException(SerializationInfo info, StreamingContext context)
        : base(info, context) { }

    [Obsolete("Formatter-based serialization is obsolete.")]
    public override void GetObjectData(SerializationInfo info, StreamingContext context) =>
        base.GetObjectData(info, context);
}

[Serializable]
public class SqlCeTransactionInProgressException : SqlCeException
{
    internal SqlCeTransactionInProgressException(SqlCeErrorCollection errors) : base(errors) { }

    [Obsolete("Formatter-based serialization is obsolete.")]
    protected SqlCeTransactionInProgressException(SerializationInfo info, StreamingContext context)
        : base(info, context) { }

    [Obsolete("Formatter-based serialization is obsolete.")]
    public override void GetObjectData(SerializationInfo info, StreamingContext context) =>
        base.GetObjectData(info, context);
}

[Serializable]
public sealed class SqlCeError
{
    internal SqlCeError(int code, int result, string message, string[] parameters)
    {
        NativeError = code;
        HResult = result;
        Message = message;
        ErrorParameters = parameters;
    }

    public int NativeError { get; }
    public int HResult { get; }
    public string Message { get; }
    public string Source { get; internal init; } = "SQL Server Compact ADO.NET Data Provider";
    public string[] ErrorParameters { get; }
    public int[] NumericErrorParameters { get; } = new int[3];
    public override string ToString() => Message;
}

[Serializable]
public sealed class SqlCeErrorCollection : ICollection
{
    readonly SqlCeError[] errors;
    internal SqlCeErrorCollection(SqlCeError[] errors) => this.errors = errors;
    public int Count => errors.Length;
    public SqlCeError this[int index] => errors[index];
    public IEnumerator GetEnumerator() => errors.GetEnumerator();
    public void CopyTo(Array array, int index) => errors.CopyTo(array, index);
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => this;
}

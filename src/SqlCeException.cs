using System.Collections;
using System.Runtime.Serialization;
using System.Data.Common;

namespace System.Data.SqlServerCe;

[Serializable]
public class SqlCeException : DbException
{
    internal SqlCeException(SqlCeError error) : base(error.Message, error.HResult)
    {
        Errors = new SqlCeErrorCollection([error]);
    }

    [Obsolete("Formatter-based serialization is obsolete.")]
    protected SqlCeException(SerializationInfo info, StreamingContext context) : base(info, context)
    {
        Errors = (SqlCeErrorCollection?)info.GetValue(nameof(Errors), typeof(SqlCeErrorCollection))
            ?? throw new SerializationException("Missing error collection.");
    }

    [Obsolete("Formatter-based serialization is obsolete.")]
    public override void GetObjectData(SerializationInfo info, StreamingContext context)
    {
        base.GetObjectData(info, context);
        info.AddValue(nameof(Errors), Errors);
    }

    public SqlCeErrorCollection Errors { get; }
    public int NativeError => Errors[0].NativeError;
    public new int HResult => Errors[0].HResult;
    public override string Message => Errors[0].Message;
    public override string Source => Errors[0].Source;

    internal static SqlCeException Duplicate(string table, string index) => new(new SqlCeError(
        25016, -2147217873, "A duplicate value cannot be inserted into a unique index. " +
        $"[ Table name = {table},Constraint name = {index} ]", [table, index, ""]));
}

[Serializable]
public class SqlCeInvalidDatabaseFormatException : SqlCeException
{
    internal SqlCeInvalidDatabaseFormatException(SqlCeError error) : base(error) { }

    [Obsolete("Formatter-based serialization is obsolete.")]
    protected SqlCeInvalidDatabaseFormatException(SerializationInfo info, StreamingContext context)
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
    public string Source => "SQL Server Compact ADO.NET Data Provider";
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

using System.Collections;
using System.Data.Common;

namespace System.Data.SqlServerCe;

public class SqlCeException : DbException
{
    internal SqlCeException(SqlCeError error) : base(error.Message, error.HResult)
    {
        Errors = new SqlCeErrorCollection([error]);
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

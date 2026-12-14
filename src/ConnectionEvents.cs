namespace System.Data.SqlServerCe;

public delegate void SqlCeInfoMessageEventHandler(object sender, SqlCeInfoMessageEventArgs e);
public delegate void SqlCeFlushFailureEventHandler(object sender, SqlCeFlushFailureEventArgs e);

public sealed class SqlCeInfoMessageEventArgs : EventArgs
{
    internal SqlCeInfoMessageEventArgs(SqlCeErrorCollection errors) => Errors = errors;
    public SqlCeErrorCollection Errors { get; }
    public string Message => Errors[0].Message;
    public override string ToString() => Message;
}

public sealed class SqlCeFlushFailureEventArgs : EventArgs
{
    internal SqlCeFlushFailureEventArgs(SqlCeErrorCollection errors) => Errors = errors;
    public SqlCeErrorCollection Errors { get; }
    public string Message => Errors[0].Message;
    public override string ToString() => Message;
}

public sealed partial class SqlCeConnection
{
    public event SqlCeInfoMessageEventHandler? InfoMessage;
    public event SqlCeFlushFailureEventHandler? FlushFailure;

    void ReportWrite(Exception error, bool recovered)
    {
        if (parent != null)
        {
            parent.ReportWrite(error, recovered);
            return;
        }
        if (recovered ? InfoMessage == null : FlushFailure == null) return;
        string message = recovered ? "Database replacement succeeded after retry. " + error.Message : error.Message;
        var errors = new SqlCeErrorCollection([new SqlCeError(0, error.HResult, message, [target, "", ""])]);
        // A diagnostic callback must not turn a published commit into an apparent
        // failure or replace the original exception when a write did fail.
        try
        {
            if (recovered) InfoMessage?.Invoke(this, new(errors));
            else FlushFailure?.Invoke(this, new(errors));
        }
        catch (Exception callbackError)
        {
            System.Diagnostics.Trace.TraceError("Database event handler failed: {0}", callbackError.GetType());
        }
    }
}

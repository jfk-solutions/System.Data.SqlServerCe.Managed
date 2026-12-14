using System;
using System.Data.SqlServerCe;

public static class RemoteAccessTests
{
    static void Check(bool ok)
    {
        if (!ok) throw new Exception("Remote access configuration mismatch.");
    }

    static void Invalid(Action operation, params string[] missing)
    {
        try { operation(); }
        catch (SqlCeException ex)
        {
            Check(ex.HResult == -2147024809 && ex.Errors.Count == missing.Length + 1);
            for (int i = 0; i < missing.Length; i++)
                Check(ex.Errors[i].NativeError == 28644 && ex.Errors[i].ErrorParameters[0] == missing[i]);
            Check(ex.Errors[missing.Length].NativeError == 28582);
            return;
        }
        throw new Exception("Missing remote access validation.");
    }

    public static void Run()
    {
        using (var r = new SqlCeRemoteDataAccess())
        {
            Check(r.LocalConnectionString == null && r.InternetUrl == null && r.InternetLogin == null &&
                r.InternetPassword == null && !r.ConnectionManager && r.ReceiveTimeout == 60000 &&
                r.SendTimeout == 0 && r.ConnectTimeout == 0 && r.ConnectionRetryTimeout == 120 &&
                r.CompressionLevel == 1);
            Invalid(() => r.Push("Items", "server=test"), "SubscriberConnectionString", "InternetURL");
        }
        using (var r = new SqlCeRemoteDataAccess())
            Invalid(() => r.Pull("Items", "SELECT 1", "server=test", RdaTrackOption.TrackingOn, "Errors"),
                "SubscriberConnectionString", "InternetURL");
        using (var r = new SqlCeRemoteDataAccess())
            Invalid(() => r.SubmitSql("SELECT 1", "server=test"), "InternetURL");
        using (var r = new SqlCeRemoteDataAccess())
            Invalid(() => r.SubmitSql("", "server=test"));

        const string cs = "Password=example;Max Database Size=200;Data Source=test.sdf;Mode=Read Only";
        using (var r = new SqlCeRemoteDataAccess("invalid", "user", "example", cs))
        {
            Check(r.InternetUrl == "invalid" && r.InternetLogin == "user" && r.InternetPassword == "example");
            Check(r.LocalConnectionString == "data source=test.sdf;ssce:mode=Read Only;ssce:max database size=200;ssce:database password=example;");
            var builder = new SqlCeConnectionStringBuilder(r.LocalConnectionString ?? "");
            Check(builder.MaxDatabaseSize == 200 && builder.Password == "example" && builder.FileMode == "Read Only");
            r.CompressionLevel = 10;
            r.ConnectionRetryTimeout = -1;
            r.InternetProxyServer = "proxy";
            Check(r.CompressionLevel == 10 && r.ConnectionRetryTimeout == -1 && r.InternetProxyServer == "proxy");
            r.ConnectTimeout = 360001;
            r.SendTimeout = -2;
            r.ReceiveTimeout = 360002;
            try { r.SubmitSql("SELECT 1", "server=test"); throw new Exception("Invalid options accepted."); }
            catch (SqlCeException e)
            {
                string[] names = { "ConnectionRetryTimeout", "CompressionLevel", "ConnectTimeout", "SendTimeout", "ReceiveTimeout" };
                int[] values = { -1, 10, 360001, -2, 360002 };
                Check(e.Errors.Count == 6 && e.Errors[5].NativeError == 28582);
                for (int i = 0; i < names.Length; i++)
                    Check(e.Errors[i].NativeError == (i < 2 ? 28644 : 28645) && e.Errors[i].NumericErrorParameters[0] == values[i] &&
                        e.Errors[i].ErrorParameters[0] == "InetTransOpts." + names[i]);
            }
        }
        using (var r = new SqlCeRemoteDataAccess("invalid", cs))
        {
            r.CompressionLevel = 6;
            r.ConnectionRetryTimeout = 900;
            r.ConnectTimeout = r.SendTimeout = r.ReceiveTimeout = 360000;
            try { r.SubmitSql("SELECT 1", "server=test"); throw new Exception("Invalid URL accepted."); }
            catch (SqlCeException e) { Check(e.NativeError == 28033 && e.HResult == -2147012890); }
            r.Dispose();
            try { r.SendTimeout = 1; throw new Exception("Disposed instance accepted a timeout."); }
            catch (ObjectDisposedException e) { Check(e.ObjectName == "SqlCeRemoteDataAccess"); }
        }
    }
}

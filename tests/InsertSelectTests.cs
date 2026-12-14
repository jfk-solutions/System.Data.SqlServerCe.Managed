using System;
using System.Data.SqlServerCe;

// Compiled unchanged against both providers.
public static class InsertSelectTests
{
    static string Connection(string path) { return "Data Source=" + path + ";Password=sample;Encrypt Database=True"; }

    static void Execute(SqlCeCommand command, string sql, int count)
    {
        command.CommandText = sql;
        int actual = command.ExecuteNonQuery();
        if (actual != count) throw new Exception(sql + " affected " + actual + " instead of " + count);
    }

    static void Scalar(SqlCeCommand command, string sql, object expected)
    {
        command.CommandText = sql;
        var actual = command.ExecuteScalar();
        if (!object.Equals(actual, expected)) throw new Exception(sql + " returned " + actual + " instead of " + expected);
    }

    static void Error(SqlCeCommand command, string sql, int code, int first = 0, int second = 0)
    {
        command.CommandText = sql;
        try { command.ExecuteNonQuery(); }
        catch (SqlCeException e)
        {
            if (e.NativeError != code) throw;
            if (code == 25502 || code == 25558)
            {
                var numbers = e.Errors[0].NumericErrorParameters;
                if (e.HResult != -2147217900 || numbers[0] != first || numbers[1] != second) throw;
            }
            return;
        }
        throw new Exception("Expected error " + code + " for " + sql);
    }

    static byte[] Payload()
    {
        var bytes = new byte[17003];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i * 13 + 7);
        return bytes;
    }

    public static void Create(string path)
    {
        string cs = Connection(path);
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            Execute(q, "CREATE TABLE Inputs (Id int PRIMARY KEY, V int)", -1);
            Execute(q, "CREATE TABLE Copies (Id int PRIMARY KEY, V int, Marker int DEFAULT 77)", -1);
            Execute(q, "CREATE TABLE Generated (K int IDENTITY(5,2) PRIMARY KEY, V int UNIQUE)", -1);
            Execute(q, "INSERT Inputs SELECT 1, NULL", 1);
            Execute(q, "INSERT INTO Inputs VALUES (2,20)", 1);
            Execute(q, "INSERT INTO Inputs VALUES (3,30)", 1);
            Execute(q, "CREATE TABLE Attachments (Id int PRIMARY KEY, RefId int, Payload image, " +
                "CONSTRAINT FK_Inputs FOREIGN KEY (RefId) REFERENCES Inputs(Id))", -1);
            q.Parameters.Add("@data", System.Data.SqlDbType.Image).Value = Payload();
            Execute(q, "INSERT INTO Attachments VALUES (1,1,@data)", 1);
            q.Parameters.Clear();
            Error(q, "INSERT Attachments SELECT i.Id+10,i.Id+1,a.Payload FROM Inputs i, Attachments a ORDER BY i.Id", 25026);
            Scalar(q, "SELECT COUNT(*) FROM Attachments", 1);
            Execute(q, "INSERT Attachments SELECT Id+1,RefId+1,Payload FROM Attachments", 1);
            Execute(q, "DELETE FROM Attachments WHERE Id=1", 1);
            Execute(q, "INSERT INTO Copies (V,Id) SELECT V,Id FROM Inputs", 3);
            Execute(q, "INSERT Copies SELECT Id+10,V,Marker FROM Copies", 3);
            Scalar(q, "SELECT COUNT(*) FROM Copies WHERE Marker=77 AND V IS NULL", 2);
            Error(q, "INSERT Copies SELECT Id FROM Inputs", 25558, 1, 3);
            Error(q, "INSERT Copies (Id,V) SELECT Id FROM Inputs WHERE Id=99", 25502, 2, 1);
            Error(q, "INSERT Copies (Id) SELECT Id,V FROM Inputs", 25502, 1, 2);
            Error(q, "INSERT Copies (Id) VALUES (10,12)", 25502, 1, 2);
            Error(q, "INSERT Copies VALUES (10)", 25558, 1, 3);
            Error(q, "INSERT Generated (V) SELECT 100 FROM Inputs", 25016);
            Scalar(q, "SELECT COUNT(*) FROM Generated", 0);
            Scalar(q, "SELECT @@IDENTITY", 7m);
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                Execute(q, "INSERT Generated (V) VALUES (9)", 1);
                Error(q, "INSERT Generated (V) SELECT 10 FROM Inputs", 25016);
                Scalar(q, "SELECT @@IDENTITY", 13m);
                Scalar(q, "SELECT COUNT(*) FROM Generated", 1);
                q.Parameters.AddWithValue("@min", 2);
                Execute(q, "INSERT Generated (V) SELECT Id FROM Inputs WHERE Id>=@min ORDER BY Id DESC", 2);
                q.Parameters.Clear();
                Scalar(q, "SELECT @@IDENTITY", 17m);
                Execute(q, "INSERT Generated (V) SELECT Id FROM Inputs WHERE Id=99", 0);
                Scalar(q, "SELECT @@IDENTITY", 17m);
                tx.Commit();
            }
            q.Transaction = null;
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                Execute(q, "INSERT Copies (Id,V) SELECT Id+20,Id FROM Inputs", 3);
                Scalar(q, "SELECT COUNT(*) FROM Copies", 9);
                tx.Rollback();
            }
        }
        Verify(path);
    }

    public static void Verify(string path)
    {
        string cs = Connection(path);
        using (var engine = new SqlCeEngine(cs))
            if (!engine.Verify()) throw new Exception("Copied database did not verify.");
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            Scalar(q, "SELECT COUNT(*) FROM Copies WHERE Marker=77", 6);
            Scalar(q, "SELECT SUM(V) FROM Copies", 100);
            q.CommandText = "SELECT Payload FROM Attachments WHERE Id=2 AND RefId=2";
            var actual = q.ExecuteScalar() as byte[];
            var expected = Payload();
            if (actual == null || actual.Length != expected.Length) throw new Exception("Copied image length.");
            for (int i = 0; i < expected.Length; i++)
                if (actual[i] != expected[i]) throw new Exception("Copied image differs at byte " + i);
            Scalar(q, "SELECT V FROM Generated WHERE K=9", 9);
            Scalar(q, "SELECT V FROM Generated WHERE K=15", 3);
            Scalar(q, "SELECT V FROM Generated WHERE K=17", 2);
            Scalar(q, "SELECT COUNT(*) FROM Generated", 3);
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                Execute(q, "INSERT Copies (Id,V) SELECT Id+100,Id FROM Inputs", 3);
                Execute(q, "INSERT Copies (Id,V) SELECT Id+200,Id+200 FROM Inputs", 3);
                Execute(q, "INSERT Copies (Id,V) SELECT Id+300,Id FROM Inputs ORDER BY Id OFFSET 1 ROWS", 2);
                Execute(q, "INSERT Copies SELECT Id+400,Id,Id FROM Inputs", 3);
                Scalar(q, "SELECT COUNT(*) FROM Copies", 17);
                tx.Rollback();
            }
        }
    }
}

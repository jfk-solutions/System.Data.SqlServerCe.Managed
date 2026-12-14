using System;
using System.Data.SqlServerCe;

public static class ArithmeticTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    static void Execute(SqlCeCommand q, string sql, int count)
    {
        q.CommandText = sql;
        Check(q.ExecuteNonQuery() == count, sql);
    }

    static void Row(SqlCeCommand q, string sql, params object[] expected)
    {
        q.CommandText = sql;
        using (var r = q.ExecuteReader())
        {
            Check(r.Read() && r.FieldCount == expected.Length, sql);
            for (int i = 0; i < expected.Length; i++)
            {
                object value = r.GetValue(i);
                Check(object.Equals(value, expected[i]), sql + " field " + i + " got " + value + " " + value.GetType());
            }
            Check(!r.Read(), sql);
        }
    }

    static void Error(SqlCeCommand q, string sql, int code, int hresult = -2147467259)
    {
        q.CommandText = sql;
        try { q.ExecuteScalar(); }
        catch (SqlCeException e)
        {
            Check(e.NativeError == code && e.HResult == hresult, sql + " " + e.NativeError);
            return;
        }
        throw new Exception("Expected error " + code + " for " + sql);
    }

    public static void Run(string cs)
    {
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            using (var tx = db.BeginTransaction())
            using (var q = db.CreateCommand())
            {
                q.Transaction = tx;
                Row(q, "SELECT 2+3*4, (2+3)*4, -5/2, -5%2, 9-3-1, 1+NULL, 'ab'+'cd'",
                    14, 20, -2, -1, 5, DBNull.Value, "abcd");
                Row(q, "SELECT 1.5+2, 2.5/2, 2/1.2, 1.25*2, 2.1/2.3",
                    3.5m, 1.25m, 1.66666666666m, 2.5m, 0.913043m);
                Error(q, "SELECT 1/0", 25901);
                Error(q, "SELECT 2147483647+1", 25901);
                Error(q, "SELECT 1.2%1", 25914);
                Error(q, "SELECT 1+'abc'", 26306);
                Execute(q, "CREATE TABLE Calc (Id int PRIMARY KEY, A int, B int, Caption nvarchar(32), N bigint, S smallint, T tinyint, D numeric(12,2))", -1);
                Execute(q, "INSERT INTO Calc VALUES(1,1+2,2*5,'a'+'b',5000000000,4,3,1.52)", 1);
                Execute(q, "INSERT INTO Calc (Id,A,B) VALUES (2,2147483647,0)", 1);
                Execute(q, "INSERT INTO Calc (Id,A,B) VALUES (3,7,NULL)", 1);
                Row(q, "SELECT A+1, B-2*3, (B-A)*2, N+1, S+S, T+T, -T, D*D, Caption+'!' FROM Calc WHERE Id=1",
                    4, 4, 14, 5000000001L, (short)8, (byte)6, (short)-3, 2.3104m, "ab!");
                Row(q, "SELECT Id FROM Calc WHERE (B-A)>1 AND (A*2= B-4 OR B IS NULL)", 1);
                Row(q, "SELECT TOP (1) Id FROM Calc ORDER BY B-A DESC", 1);
                Row(q, "SELECT B+1 FROM Calc WHERE Id=3", DBNull.Value);
                Error(q, "UPDATE Calc SET A=A+1", 25901);
                Error(q, "UPDATE Calc SET A=A/B", 25901);
                Row(q, "SELECT COUNT(*) FROM Calc WHERE A IN (3,2147483647,7)", 3);
                Execute(q, "UPDATE Calc SET A=B, B=A, Caption=UPPER(Caption)+'!' WHERE Id=1", 1);
                Row(q, "SELECT A,B,Caption FROM Calc WHERE Id=1", 10, 3, "AB!");
                q.Parameters.AddWithValue("@step", 2);
                Row(q, "SELECT A+@step, @step+1 FROM Calc WHERE Id=1", 12d, 3d);
                Execute(q, "UPDATE Calc SET B=-B/@step, D=D/3 WHERE Id=1", 1);
                Row(q, "SELECT B,D FROM Calc WHERE Id=1", -1, 0.51m);
                Error(q, "UPDATE Calc SET A=A+2147483647.0 WHERE Id=1", 25901, -2147217900);
                Execute(q, "UPDATE Calc SET A=A+@step WHERE Id=1", 1);
                q.Parameters.Clear();
                q.Parameters.AddWithValue("@step", 4);
                q.Parameters.AddWithValue("@id", 1);
                Execute(q, "UPDATE Calc SET A=A-? WHERE Id=?", 1);
                q.Parameters.Clear();
                Row(q, "SELECT A FROM Calc WHERE Id=1", 8);
                Execute(q, "DELETE FROM Calc WHERE Id%2=0", 1);
                Row(q, "SELECT COUNT(*) FROM Calc", 2);
                tx.Rollback();
            }
        }
    }
}

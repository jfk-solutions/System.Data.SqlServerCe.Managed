#if RANDOM_DML
using System;
using System.Data;
using System.Data.SqlServerCe;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

// Compile once against CE 4. Replay the same instructions under both runtimes.
public sealed class RandomDml
{
    uint state;
    int step;

    int Next(int limit)
    {
        // Keep the stream independent of the runtime's System.Random implementation.
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return (int)(state % (uint)limit);
    }

    void Change(SqlCeConnection db, SqlCeTransaction tx)
    {
        using (var q = db.CreateCommand())
        {
            q.Transaction = tx;
            int id = Next(192) - 32;
            int op = Next(10);
            q.Parameters.Add("@id", SqlDbType.Int).Value = id;
            if (op < 7)
            {
                q.CommandText = op < 4
                    ? "INSERT INTO Records VALUES (@id,@amount,@title,@payload,@stamp)"
                    : "UPDATE Records SET Amount=@amount, Title=@title, Payload=@payload, Stamp=@stamp WHERE Id=@id";
                var amount = q.Parameters.Add("@amount", SqlDbType.Decimal);
                amount.Precision = 16;
                amount.Scale = 3;
                amount.Value = (Next(2000000) - 1000000) / 1000m;
                string[] words = { "Caf\u00e9", "Stra\u00dfe", "\u0414\u043e\u043c", "a.b", "O'Brien", "" };
                q.Parameters.Add("@title", SqlDbType.NVarChar, 48).Value =
                    Next(5) == 0 ? (object)DBNull.Value : words[Next(words.Length)] + new string('x', Next(39));
                var bytes = new byte[Next(257)];
                for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)Next(256);
                q.Parameters.Add("@payload", SqlDbType.VarBinary, 256).Value =
                    Next(5) == 0 ? (object)DBNull.Value : bytes;
                q.Parameters.Add("@stamp", SqlDbType.DateTime).Value =
                    new DateTime(2000, 1, 1).AddSeconds(Next(100000000));
            }
            else if (op < 9)
                q.CommandText = "DELETE FROM Records WHERE Id=@id";
            else
                q.CommandText = "UPDATE Records SET Amount=Amount+1 WHERE Id BETWEEN @id AND @id+7";

            string result;
            try { result = q.ExecuteNonQuery().ToString(); }
            catch (SqlCeException e)
            {
                if (op >= 4 || e.NativeError != 25016) throw;
                result = "duplicate";
            }
            Console.WriteLine("{0} op={1} id={2} result={3}", ++step, op, id, result);
        }
    }

    static string Snapshot(SqlCeConnection db, SqlCeTransaction tx)
    {
        using (var q = new SqlCeCommand("SELECT Id,Amount,Title,Payload,Stamp FROM Records ORDER BY Id", db, tx))
        using (var reader = q.ExecuteReader())
        using (var buffer = new MemoryStream())
        using (var writer = new BinaryWriter(buffer))
        using (var hash = SHA256.Create())
        {
            int rows = 0;
            while (reader.Read())
            {
                rows++;
                writer.Write(reader.GetInt32(0));
                writer.Write(decimal.ToInt64(reader.GetDecimal(1) * 1000));
                writer.Write(reader.IsDBNull(2));
                if (!reader.IsDBNull(2)) writer.Write(reader.GetString(2));
                var bytes = reader.IsDBNull(3) ? null : (byte[])reader.GetValue(3);
                writer.Write(bytes == null ? -1 : bytes.Length);
                if (bytes != null) writer.Write(bytes);
                writer.Write(reader.GetDateTime(4).Ticks);
            }
            return rows + " " + Convert.ToBase64String(hash.ComputeHash(buffer.ToArray()));
        }
    }

    void Run(SqlCeConnection db, int count)
    {
        using (var q = db.CreateCommand())
        {
            q.CommandText = "CREATE TABLE Records (Id int PRIMARY KEY, Amount numeric(16,3) NOT NULL, " +
                "Title nvarchar(48), Payload varbinary(256), Stamp datetime NOT NULL)";
            q.ExecuteNonQuery();
            q.CommandText = "CREATE INDEX IXTitle ON Records(Title, Id DESC)";
            q.ExecuteNonQuery();
        }

        string committed = Snapshot(db, null);
        int batch = 0;
        while (step < count)
        {
            int length = Math.Min(1 + Next(24), count - step);
            int mode = Next(4);
            var isolation = (batch % 2 == 0) ? IsolationLevel.ReadCommitted : IsolationLevel.Serializable;
            using (var tx = mode == 0 ? null : db.BeginTransaction(isolation))
            {
                for (int i = 0; i < length; i++) Change(db, tx);
                string pending = Snapshot(db, tx);
                Console.WriteLine("pending {0} {1}", mode, pending);
                if (mode == 1) tx.Rollback();
                else
                {
                    if (mode != 0) tx.Commit(mode == 2 ? CommitMode.Immediate : CommitMode.Deferred);
                    committed = pending;
                }
            }
            if (++batch % 5 == 0)
            {
                db.Close();
                db.Open();
            }
            string observed = Snapshot(db, null);
            if (observed != committed) throw new Exception("Transaction visibility mismatch at step " + step);
            Console.WriteLine("visible " + observed);
        }
    }

    public static void Main(string[] args)
    {
        Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
        string cs = "Data Source=" + args[0];
        using (var engine = new SqlCeEngine(cs))
        {
            if (args.Length == 3)
            {
                using (var creator = new SqlCeEngine(cs + ";Locale Identifier=1033")) creator.CreateDatabase();
                using (var db = new SqlCeConnection(cs))
                {
                    db.Open();
                    new RandomDml { state = uint.Parse(args[1]) }.Run(db, int.Parse(args[2]));
                }
            }
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Enhanced verification failed.");
            using (var db = new SqlCeConnection(cs))
            {
                db.Open();
                Console.WriteLine("final " + Snapshot(db, null));
            }
        }
    }
}
#endif

using System;
using System.Collections.Generic;
using System.Data.SqlServerCe;
using System.Globalization;
using System.IO;

public static class DateConversionMatrix
{
    static IEnumerable<string> Expressions()
    {
        foreach (var value in new[] {
            "490101","500101","000101","290229","240229","991231","240101 12:23:34",
            "20240229","17530101","17521231","000000","12345","1234567","202412011","2024","99",
            "12/31/49","12/31/50","2/3/04","2/3/2024","24/12/31","31/12/2024",
            "24-02-03","31-12-24","12-31-24","12.31.2024","2024.02.03","03.02.2024",
            "Feb 3 2024","February 3, 2024","03 Feb 24","3 February 2024","2024 Feb 03","Mar  4 2020  3:16PM",
            "2024-2-29","2024-02-30","2024-02-03T04:05:06","2024-02-03T04:05:06.1","2024-02-03T04:05:06Z",
            "2024-02-03 04:05:06.1234","2024-02-03 04:05:06.0000","2024-02-03 4:5:6",
            "2024-02-03 12:01 AM","2024-02-03 12:01 PM","2024-02-03 1:15:30PM",
            "12:01 AM","12:01 PM","1:12PM","1:12:34 PM","1:2","4:5:6","24:00:00","23:59:59.999",
            "10:20:30.1","10:20:30.01","10:20:30.001","10:20:30:1","10:20:30:01","10:20:30:001",
            "10:20:30.1234","10:20:30:1234","10:20:30.999","2024-01-31 23:59:59.999",
            "11:00.1","12:12.123","10:11:12.","10:11:12:","10:11:12.12.3","10:11:12:12:3",
            "10:11:12.12345","10:11:12.123456","10:11:12.1234567","12:30:45.123 PM",
            "1 PM","0:01PM","00:00 AM","13:00AM","23:59PM","7:60","7:01:60",
            "31 Oct 2024","October 2, 1949","Jan 15, 49","Jan 15, 50","Sep 5 2050 12:45:56:009AM",
            "01-Jan-00","2024-Jan-01","02/29/00","2/29/1900","0001-01-01","0000-01-01",
            "2024-02-29 01:02:03.123Z","2024-02-29T01:02:03.123Z","2024-02-29T01:02:03.123+01:00",
            "20200203T01:02:03","2020-2-3T01:02:03","02/03/2020T01:02:03","2020/02/03T01:02:03",
            "2020-02-03T1:2:3","2020-02-03T01:02:03.123","2020-02-03T01:02:03:01",
            "2020-02-03T12:00:00PM","2024-01-01T04:05","2024-01-02t03:04:05",
            "9999-12-31 23:59:59.997","9999-12-31 23:59:59.999","bad","", "  ", "2024-02-29  12:00:00"
        }) yield return "CAST('" + value + "' AS datetime)";
        foreach (var value in new[] { "0.500000000","0.500000001","0.500000019","0.500000020","0.250000000",
            "1.500000000","10000.500000000","0.333333333","0.999999999","-0.999999999","-0.000000001",
            "0.000000019","0.000000020","0.000000039" })
            yield return "CAST(" + value + " AS datetime)";
        for (int scale = 0; scale <= 38; scale++)
            foreach (var value in new[] { "0.5","-0.5","0.01","0.000000001","1","0.999999999","-0.000000001","0.333333333" })
                yield return "CAST(CAST(" + value + " AS numeric(38," + scale + ")) AS datetime)";
        foreach (var style in new[] { 0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,20,21,22,23,24,25,
            100,101,102,103,104,105,106,107,108,109,110,111,112,113,114,120,121,126,127 })
        {
            foreach (var value in new[] { "03/04/49","03/04/50","03/04/2005","2024-02-03","31/12/2024",
                "20240229","03.04.2005","03-04-05","Feb 3 2024","15:10:20.123","2024-02-03T04:05:06",
                "02/03/04 1:23PM","31/12/49","49/12/31","2005/03/04","2/3/04","1/1/1","03/04/005",
                "010203","03 Feb 49","March 4, 1950","2020-03-04 15:16:17.123" })
                yield return "CONVERT(datetime,'" + value + "'," + style + ")";
            yield return "CONVERT(nvarchar(50),CAST('2049-02-03 14:05:06.007' AS datetime)," + style + ")";
        }
        foreach (var style in new[] {
            "103.9", "103.9E0", "CAST(103.9 AS numeric(38,30))", "CAST(103 AS numeric(38,0))",
            "CAST(103.9 AS money)", "CAST(102.5 AS money)", "CAST(103 AS binary(4))", "0x67",
            "'103'", "'103.0'", "'x'", "CAST(2147483648 AS bigint)", "CAST(-2147483649 AS numeric(38,0))",
            "CAST(NULL AS numeric(38,0))", "CAST('20240229' AS datetime)", "CAST('103' AS ntext)",
            "CAST('11223344-5566-7788-9900-aabbccddeeff' AS uniqueidentifier)" })
        {
            yield return "CONVERT(nvarchar(50),CAST('20240229' AS datetime)," + style + ")";
            yield return "CONVERT(datetime,'29/02/2024'," + style + ")";
        }
        foreach (var value in new[] { "0.0001","0.1","0.1234","0.5","0.9999","1.5","-0.0001","-1.0001","-0.1","-0.5","-0.9999","-53690","-53689","-53689.0001","2958463","2958463.9999","2958464","922337203685477.5807","-922337203685477.5808"})
            yield return "CAST(CAST('" + value + "' AS money) AS datetime)";
    }

    // The same source runs under CE 4 on .NET Framework and on all managed platforms.
    public static void Verify(string reference)
    {
        var expected = File.ReadAllLines(reference);
        var actual = Run();
        if (expected.Length != actual.Length) throw new Exception("Incomplete Datetime reference");
        for (int i = 0; i < actual.Length; i++)
            if (actual[i] != expected[i])
                throw new Exception("Datetime expected " + expected[i] + ", got " + actual[i]);
        Console.WriteLine("Datetime matched {0} reference conversions.", actual.Length);
    }

    public static string[] Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        var results = new List<string>();
        try
        {
            string cs = "Data Source=" + path;
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var q = db.CreateCommand())
            {
                db.Open();
                foreach (var expression in Expressions())
                {
                    q.CommandText = "SELECT " + expression;
                    string result;
                    try
                    {
                        object value = q.ExecuteScalar() ?? DBNull.Value;
                        result = value is DateTime ? ((DateTime)value).ToString("O", CultureInfo.InvariantCulture)
                            : "'" + value + "'";
                    }
                    catch (SqlCeException e) { result = e.NativeError + "/" + e.HResult; }
                    results.Add(expression + "|" + result);
                }
            }
        }
        finally { File.Delete(path); }
        return results.ToArray();
    }
}

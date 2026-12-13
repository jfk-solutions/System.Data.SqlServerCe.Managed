using System.Data.SqlServerCe;

var data = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Items.sdf"));
var db = new Sdf(data);
var table = db.Table("Items", true);
if (!table.Decode(table.Rows[0]).SequenceEqual(new object[] { 42, "hello", 13, "東京" }) ||
    !table.Decode(table.Rows[1]).SequenceEqual(new object[] { 5, "Grüße", DBNull.Value, DBNull.Value }))
    throw new Exception("Native fixture mismatch.");
table.Rows.Add(table.Encode([6, "世界", 7, "abc"]));
db.Save(table);
var copy = new Sdf(data).Table("Items", false);
if (!copy.Decode(copy.Rows[2]).SequenceEqual(new object[] { 6, "世界", 7, "abc" }))
    throw new Exception("Row round trip failed.");
if (args.Length != 0) File.WriteAllBytes(args[0], data);
Console.WriteLine("SDF round trip passed.");

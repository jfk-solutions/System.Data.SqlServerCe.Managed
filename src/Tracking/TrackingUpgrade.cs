namespace System.Data.SqlServerCe;

public sealed partial class SqlCeChangeTracking
{
    public static bool UpgradePublicTracking(string connectionString)
    {
        using var connection = new SqlCeConnection();
        try
        {
            connection.ConnectionString = connectionString;
            connection.Open();
        }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidOperationException
            or SqlCeException or UnauthorizedAccessException or InvalidDataException)
        {
            // CE 4 reports a NullReferenceException if the initial open fails.
            throw new NullReferenceException();
        }

        lock (connection.TransactionGate)
        {
            var tx = connection.EnlistedTransaction;
            if (!connection.Snapshot(tx, false).HasLegacyPublicTracking()) return true;
            try
            {
                using var write = connection.BeginWrite(tx, Sdf.TrackingTable, maintenance: true);
                var db = connection.Snapshot(tx, true);
                if (db.UpgradeTrackingRegistry()) connection.Apply(db);
                return true;
            }
            catch (Exception error) when (error is SqlCeException or IOException or UnauthorizedAccessException
                or DBConcurrencyException)
            {
                return false;
            }
        }
    }
}

internal sealed partial class Sdf
{
    // Public V1 tracking used all four low bits. Other legacy combinations
    // belong to different tracking modes and must remain intact.
    const int LegacyPublicOptions = 15;

    internal bool HasLegacyPublicTracking()
    {
        if (!HasTable(TrackingTable)) return false;
        var registry = Table(TrackingTable, false);
        return registry.Rows.Any(row => registry.Decode(row)[1] is LegacyPublicOptions);
    }

    internal void RequireCurrentTracking()
    {
        if (!HasTable(TrackingTable)) return;
        var registry = Table(TrackingTable, false);
        if (registry.Rows.Count > 0 && registry.Rows.All(row => registry.Decode(row)[1] is int flags && flags < 16))
            throw new InvalidOperationException("The specified change tracking operation is not supported. " +
                "To carry out this operation on the table, disable the change tracking on the table, and enable the change tracking.");
    }

    internal bool UpgradeTrackingRegistry()
    {
        if (!HasTable(TrackingTable)) return false;
        var registry = Table(TrackingTable, true);
        bool changed = false;
        for (int i = 0; i < registry.Rows.Count; i++)
        {
            var values = registry.Decode(registry.Rows[i]);
            if (values[1] is not LegacyPublicOptions) continue;
            values[1] = (int)TrackingOptions.All << 4;
            registry.Rows[i] = registry.Encode(values);
            changed = true;
        }
        if (!changed) return false;
        Save(registry);
        TrackingDirty = true;
        return true;
    }
}

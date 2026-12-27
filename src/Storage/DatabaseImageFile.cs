using System.Security.AccessControl;

namespace System.Data.SqlServerCe;

// Stage the image beside its destination. Capture permissions from the open
// source handle before the first byte is written to a replacement file.
internal sealed class DatabaseImageFile : IDisposable
{
    const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    const UnixFileMode AccessBits = Private | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    readonly string target, temp;
    readonly FileVersion expected;
    readonly string? access;
    readonly string? stagedAccess;
    readonly UnixFileMode mode;
    bool pending;

    internal DatabaseImageFile(string target, FileVersion image, FileStream? original = null)
    {
        this.target = target;
        expected = image;
        temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        FileStream output;
        if (OperatingSystem.IsWindows() && original != null)
        {
            var security = original.GetAccessControl();
            access = security.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            var permissions = new FileSecurity();
            permissions.SetSecurityDescriptorBinaryForm(security.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
            output = new FileInfo(temp).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.ReadPermissions, FileShare.None,
                4096, FileOptions.None, permissions);
        }
        else
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = Private;
                mode = original == null ? Private : File.GetUnixFileMode(original.SafeFileHandle) & AccessBits;
            }
            output = new FileStream(temp, options);
        }

        pending = true;
        try
        {
            using (output)
            {
                // Inherited rules on the new file can differ from the source.
                // Capture them from the creation handle before writing any data.
                if (OperatingSystem.IsWindows())
                    stagedAccess = output.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
                else if (original == null)
                    mode = File.GetUnixFileMode(output.SafeFileHandle) & AccessBits;
                foreach (var segment in image.Segments()) output.Write(segment.Span);
                if (!OperatingSystem.IsWindows() && original != null)
                    File.SetUnixFileMode(output.SafeFileHandle, mode);
                output.Flush(true);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    bool SameAccess(FileStream current, string? expectedAccess) => OperatingSystem.IsWindows()
        ? current.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access) == expectedAccess
        : (File.GetUnixFileMode(current.SafeFileHandle) & AccessBits) == mode;

    internal void Publish(FileVersion? original = null)
    {
        // The temporary path may have been modified while waiting to publish.
        // On Windows keep the verified file open without write sharing through
        // the rename. Unix file sharing remains advisory.
        using var check = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        void VerifyStage()
        {
            if (new FileInfo(temp).LinkTarget != null || !SqlCeConnection.MatchesImage(check, expected))
                throw new DBConcurrencyException("Staged database changed before publication.");
        }

        // Both Windows handles deny writes. Hold them together while checking
        // independent immutable images. Unix sharing is advisory, so check the
        // destination last there. Repeat both checks on every rename attempt.
        bool overlap = OperatingSystem.IsWindows() && original != null && Environment.ProcessorCount > 1 &&
            expected.Base.Length >= 4 * 1024 * 1024;
        if (!overlap) VerifyStage();
        if (original != null)
        {
            using var current = OperatingSystem.IsWindows()
                ? new FileInfo(target).Create(FileMode.Open, FileSystemRights.Read | FileSystemRights.Delete,
                    FileShare.Read, 4096, FileOptions.None, null)
                : new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
            var stage = overlap ? Task.Run(VerifyStage) : null;
            bool matches;
            try { matches = SqlCeConnection.MatchesImage(current, original); }
            finally { stage?.GetAwaiter().GetResult(); }
            if (!matches || new FileInfo(target).LinkTarget != null || !SameAccess(current, access))
                throw new DBConcurrencyException("Database changed during replacement.");
        }
        if (!SameAccess(check, stagedAccess))
            throw new DBConcurrencyException("Staged database permissions changed before publication.");
        File.Move(temp, target, original != null);
        pending = false;
    }

    public void Dispose()
    {
        if (pending) File.Delete(temp);
    }
}

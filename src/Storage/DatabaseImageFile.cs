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
            output = new FileInfo(temp).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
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

    bool SameAccess(FileStream current) => OperatingSystem.IsWindows()
        ? current.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access) == access
        : (File.GetUnixFileMode(current.SafeFileHandle) & AccessBits) == mode;

    internal void Publish(FileVersion? original = null)
    {
        // The temporary path may have been modified while waiting to publish.
        // On Windows keep the verified file open without write sharing through
        // the rename. Unix file sharing remains advisory.
        using var check = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (new FileInfo(temp).LinkTarget != null || !SqlCeConnection.MatchesImage(check, expected))
            throw new DBConcurrencyException("Staged database changed before publication.");
        // Windows requires closing the destination before replacing it.
        // Keep this check last to minimize the gap before the rename.
        if (original != null)
        {
            // Request delete access before checking bytes and permissions. A reader
            // that blocks replacement must also block this validation attempt.
            // Otherwise a delayed rename could use a check made before that
            // reader released the file and a competing writer changed it.
            using var current = OperatingSystem.IsWindows()
                ? new FileInfo(target).Create(FileMode.Open, FileSystemRights.Read | FileSystemRights.Delete,
                    FileShare.Read, 4096, FileOptions.None, null)
                : new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (new FileInfo(target).LinkTarget != null || !SameAccess(current) || !SqlCeConnection.MatchesImage(current, original))
                throw new DBConcurrencyException("Database changed during replacement.");
        }
        File.Move(temp, target, original != null);
        pending = false;
    }

    public void Dispose()
    {
        if (pending) File.Delete(temp);
    }
}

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
    readonly string? access;
    readonly UnixFileMode mode;
    bool pending;

    internal DatabaseImageFile(string target, byte[] image, FileStream? original = null)
    {
        this.target = target;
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
                output.Write(image);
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

    internal bool SameAccess(FileStream current) => OperatingSystem.IsWindows()
        ? current.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access) == access
        : (File.GetUnixFileMode(current.SafeFileHandle) & AccessBits) == mode;

    internal void Publish(bool replace)
    {
        File.Move(temp, target, replace);
        pending = false;
    }

    public void Dispose()
    {
        if (pending) File.Delete(temp);
    }
}

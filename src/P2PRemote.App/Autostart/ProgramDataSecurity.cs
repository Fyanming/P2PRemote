using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace P2PRemote.App.Autostart;

/// <summary>
/// %ProgramData%\P2PRemote 显式 ACL：SYSTEM/Administrators 完全控制，普通用户只读；禁止继承与重解析点。
/// 防止普通用户篡改 SYSTEM 助手读取的恢复日志/服务元数据/日志/回退锁目录。
/// </summary>
internal static class ProgramDataSecurity
{
    public static string RootDirectory
    {
        get
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (string.IsNullOrWhiteSpace(root))
            {
                root = Path.Combine(Path.GetTempPath(), "P2PRemote");
            }
            return Path.Combine(root, "P2PRemote");
        }
    }

    public static void EnsureRoot(string? ownerSid = null)
    {
        EnsureDirectory(RootDirectory, ownerSid, allowOwnerWriteToDirectory: false);
    }

    public static void EnsureSubdirectory(string name, string? ownerSid = null, bool allowOwnerWriteToDirectory = false)
    {
        EnsureDirectory(Path.Combine(RootDirectory, name), ownerSid, allowOwnerWriteToDirectory);
    }

    public static void EnsureDirectory(string path, string? ownerSid = null, bool allowOwnerWriteToDirectory = false)
    {
        try
        {
            if (File.Exists(path))
            {
                return;
            }
            Directory.CreateDirectory(path);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException($"拒绝使用重解析点目录: {path}");
            }
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            AddDirectoryRule(security, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl);
            AddDirectoryRule(security, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl);
            AddDirectoryRule(security, new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute);
            if (allowOwnerWriteToDirectory)
            {
                SecurityIdentifier? owner = TrySid(ownerSid) ?? TryCurrentUserSid();
                if (owner is not null)
                {
                    AddDirectoryRule(security, owner, FileSystemRights.Modify);
                }
            }
            new DirectoryInfo(path).SetAccessControl(security);
        }
        catch (UnauthorizedAccessException)
        {
            // 非提权进程无权修改已有目录 ACL：不覆盖，交由 Broker/服务创建时加固。
        }
    }

    public static void SecureFile(string path, string? ownerSid = null, bool allowOwnerWrite = false)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                throw new InvalidOperationException($"拒绝使用重解析点文件: {path}");
            }
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            AddFileRule(security, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl);
            AddFileRule(security, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl);
            AddFileRule(security, new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute);
            if (allowOwnerWrite)
            {
                SecurityIdentifier? owner = TrySid(ownerSid) ?? TryCurrentUserSid();
                if (owner is not null)
                {
                    AddFileRule(security, owner, FileSystemRights.Modify);
                }
            }
            new FileInfo(path).SetAccessControl(security);
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public static bool IsFileSafeForSystemRead(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }
            var info = new FileInfo(path);
            FileSecurity security = info.GetAccessControl();
            SecurityIdentifier? owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner is not null && !IsPrivilegedSid(owner) && !IsCurrentUserSid(owner))
            {
                return false;
            }
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow)
                {
                    continue;
                }
                if ((rule.FileSystemRights & (FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles)) == 0)
                {
                    continue;
                }
                if (rule.IdentityReference is SecurityIdentifier sid && !IsPrivilegedSid(sid))
                {
                    return false;
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsPathReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static void AddDirectoryRule(DirectorySecurity security, SecurityIdentifier sid, FileSystemRights rights)
    {
        security.AddAccessRule(new FileSystemAccessRule(sid, rights,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
    }

    private static void AddFileRule(FileSecurity security, SecurityIdentifier sid, FileSystemRights rights)
    {
        security.AddAccessRule(new FileSystemAccessRule(sid, rights, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
    }

    private static SecurityIdentifier? TrySid(string? sid)
    {
        if (string.IsNullOrWhiteSpace(sid) || !sid.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        try
        {
            return new SecurityIdentifier(sid);
        }
        catch
        {
            return null;
        }
    }

    private static SecurityIdentifier? TryCurrentUserSid()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return identity.User;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsPrivilegedSid(SecurityIdentifier sid)
    {
        return sid.IsWellKnown(WellKnownSidType.LocalSystemSid)
            || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);
    }

    private static bool IsCurrentUserSid(SecurityIdentifier sid)
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return identity.User is not null && sid.Equals(identity.User);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsDirectoryAdminOnlyWritable(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return false;
            }
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }
            var info = new DirectoryInfo(directory);
            DirectorySecurity security = info.GetAccessControl();
            SecurityIdentifier? owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner is not null && !IsPrivilegedSid(owner) && !IsCurrentUserSid(owner))
            {
                return false;
            }
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow)
                {
                    continue;
                }
                if ((rule.FileSystemRights & (FileSystemRights.WriteData | FileSystemRights.CreateFiles | FileSystemRights.AppendData | FileSystemRights.CreateDirectories | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles)) == 0)
                {
                    continue;
                }
                if (rule.IdentityReference is SecurityIdentifier sid && !IsPrivilegedSid(sid))
                {
                    return false;
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }
}

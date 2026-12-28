using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace P2PRemote.Media.Windows.Desktop;

/// <summary>
/// 显示恢复日志文件/目录 ACL 加固：SYSTEM/Administrators 完全控制，普通用户只读；拒绝重解析点与不可信所有者/可写 ACE。
/// </summary>
internal static class DisplayJournalSecurity
{
    public static void EnsureDirectory(string path)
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
            security.SetAccessRuleProtection(true, false);
            AddDir(security, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl);
            AddDir(security, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl);
            AddDir(security, new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute);
            new DirectoryInfo(path).SetAccessControl(security);
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public static void SecureFile(string path)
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
            security.SetAccessRuleProtection(true, false);
            AddFile(security, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl);
            AddFile(security, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl);
            AddFile(security, new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute);
            new FileInfo(path).SetAccessControl(security);
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public static bool IsFileTrusted(string path)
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
            if (owner is not null && !IsPrivileged(owner))
            {
                return false;
            }
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow)
                {
                    continue;
                }
                if ((rule.FileSystemRights & (FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | FileSystemRights.Delete)) == 0)
                {
                    continue;
                }
                if (rule.IdentityReference is SecurityIdentifier sid && !IsPrivileged(sid))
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

    private static void AddDir(DirectorySecurity security, SecurityIdentifier sid, FileSystemRights rights)
    {
        security.AddAccessRule(new FileSystemAccessRule(sid, rights,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
    }

    private static void AddFile(FileSecurity security, SecurityIdentifier sid, FileSystemRights rights)
    {
        security.AddAccessRule(new FileSystemAccessRule(sid, rights, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
    }

    private static bool IsPrivileged(SecurityIdentifier sid)
    {
        return sid.IsWellKnown(WellKnownSidType.LocalSystemSid)
            || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);
    }
}

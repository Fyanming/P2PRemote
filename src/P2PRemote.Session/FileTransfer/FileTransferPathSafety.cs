namespace P2PRemote.Session.FileTransfer;

/// <summary>
/// 文件传输路径安全：拒绝绝对路径、盘符/UNC、'..'/'.' 段、异常字符、过深路径，
/// 并逐段检查符号链接/重解析点，确保最终路径严格位于根目录内。
/// </summary>
public static class FileTransferPathSafety
{
    public static bool TryResolve(
        string rootDirectory,
        string? relativePath,
        int maxDepth,
        out string fullPath,
        out string errorCode)
    {
        fullPath = string.Empty;
        errorCode = string.Empty;
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            errorCode = "no_root";
            return false;
        }

        string root;
        try
        {
            root = Path.GetFullPath(rootDirectory);
        }
        catch
        {
            errorCode = "invalid_root";
            return false;
        }
        if (!Directory.Exists(root))
        {
            errorCode = "root_missing";
            return false;
        }

        string relative = (relativePath ?? string.Empty).Replace('\\', '/');
        if (relative.IndexOf('\0') >= 0)
        {
            errorCode = "invalid_path";
            return false;
        }
        if (relative.StartsWith('/'))
        {
            errorCode = "absolute_path";
            return false;
        }
        if (relative.Contains(':'))
        {
            // 阻止 Windows 盘符（C:）与 NTFS ADS。
            errorCode = "invalid_path";
            return false;
        }
        if (relative.Length == 0)
        {
            fullPath = root;
            return true;
        }

        string[] segments = relative.Split('/');
        if (segments.Length > Math.Max(1, maxDepth))
        {
            errorCode = "path_too_deep";
            return false;
        }

        string current = root;
        foreach (string segment in segments)
        {
            if (segment.Length == 0 || segment == "." || segment == "..")
            {
                errorCode = segment == ".." ? "path_traversal" : "invalid_segment";
                return false;
            }
            if (segment.Length > FileTransferLimits.MaxFileNameBytes)
            {
                errorCode = "segment_too_long";
                return false;
            }
            if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                errorCode = "invalid_segment";
                return false;
            }
            current = Path.Combine(current, segment);
            if (IsSymbolicLinkOrReparsePoint(current))
            {
                errorCode = "symlink_not_allowed";
                return false;
            }
        }

        string resolved;
        try
        {
            resolved = Path.GetFullPath(current);
        }
        catch
        {
            errorCode = "invalid_path";
            return false;
        }
        string prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(resolved, root, comparison) && !resolved.StartsWith(prefix, comparison))
        {
            errorCode = "path_escape";
            return false;
        }

        fullPath = resolved;
        return true;
    }

    public static bool IsSymbolicLinkOrReparsePoint(string path)
    {
        try
        {
            if (new FileInfo(path).LinkTarget is not null)
            {
                return true;
            }
            if (new DirectoryInfo(path).LinkTarget is not null)
            {
                return true;
            }
        }
        catch
        {
            // 继续尝试属性检查。
        }

        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            return (attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }
}

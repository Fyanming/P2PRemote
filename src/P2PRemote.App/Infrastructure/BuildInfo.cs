using System.Reflection;

namespace P2PRemote.App.Infrastructure;

/// <summary>版本号由 P2PRemote.App.csproj 的 &lt;Version&gt; 生成并注入程序集元数据，运行时统一读取。</summary>
public static class BuildInfo
{
    public static string Version { get; } = ResolveVersion();

    private static string ResolveVersion()
    {
        Assembly assembly = typeof(BuildInfo).Assembly;
        string? metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => string.Equals(a.Key, "P2PRemote.App.Version", StringComparison.Ordinal))
            ?.Value;
        if (!string.IsNullOrWhiteSpace(metadata))
        {
            return metadata.Trim().TrimStart('v', 'V');
        }
        Version? name = assembly.GetName().Version;
        return name is null ? "0.0.0" : name.ToString(3);
    }
}

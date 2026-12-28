using System.Reflection;

namespace P2PRemote.App.Services;

/// <summary>客户端版本标识：优先读取 AssemblyInformationalVersion（诊断版可构建为 0.2.4-diag，不改仓库正式版本号）。</summary>
public static class AppVersionInfo
{
    public static string Display { get; } = Resolve();

    private static string Resolve()
    {
        try
        {
            string? info = typeof(AppVersionInfo).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                int plus = info.IndexOf('+');
                string trimmed = (plus > 0 ? info[..plus] : info).Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    return trimmed;
                }
            }
        }
        catch
        {
        }
        return typeof(AppVersionInfo).Assembly.GetName().Version?.ToString(3) ?? "0.2.4";
    }
}

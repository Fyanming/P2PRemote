using P2PRemote.Update;

namespace P2PRemote.App.Services;

/// <summary>更新配置解析：环境变量 &gt; 命令行 &gt; 持久化配置 &gt; 默认值；清单基址必须为 HTTPS。</summary>
public static class UpdateConfiguration
{
    public const string DefaultManifestBaseUrl = UpdateTrustConfig.DefaultManifestBaseUrl;
    public const string DefaultChannel = "stable";

    public static Uri ResolveManifestBaseUri(string? cliValue, string? persistedValue)
    {
        string? env = Environment.GetEnvironmentVariable("P2PREMOTE_UPDATE_BASE");
        string value = FirstNonEmpty(env, cliValue, persistedValue) ?? DefaultManifestBaseUrl;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out Uri? uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            // 配置非法时回退默认 HTTPS 地址，绝不降级为明文 HTTP。
            return new Uri(DefaultManifestBaseUrl);
        }
        return uri;
    }

    public static string ResolveChannel(string? cliValue, string? persistedValue)
    {
        string? env = Environment.GetEnvironmentVariable("P2PREMOTE_UPDATE_CHANNEL");
        string value = FirstNonEmpty(env, cliValue, persistedValue) ?? DefaultChannel;
        return value.Trim().ToLowerInvariant();
    }

    public static bool ResolveAutoCheck(bool? cliDisabled, bool persistedValue)
    {
        string? env = Environment.GetEnvironmentVariable("P2PREMOTE_UPDATE_AUTO_CHECK");
        if (!string.IsNullOrWhiteSpace(env))
        {
            string normalized = env.Trim().ToLowerInvariant();
            if (normalized is "0" or "false" or "off" or "no")
            {
                return false;
            }
            if (normalized is "1" or "true" or "on" or "yes")
            {
                return true;
            }
        }
        if (cliDisabled == true)
        {
            return false;
        }
        return persistedValue;
    }

    public static TimeSpan ResolveStartupDelay()
    {
        string? env = Environment.GetEnvironmentVariable("P2PREMOTE_UPDATE_STARTUP_DELAY_MS");
        if (int.TryParse(env, out int ms) && ms >= 0 && ms <= 600000)
        {
            return TimeSpan.FromMilliseconds(ms);
        }
        return TimeSpan.FromSeconds(4);
    }

    public static TimeSpan ResolveCheckInterval()
    {
        string? env = Environment.GetEnvironmentVariable("P2PREMOTE_UPDATE_INTERVAL_SECONDS");
        if (int.TryParse(env, out int seconds) && seconds >= 5 && seconds <= 7 * 24 * 3600)
        {
            return TimeSpan.FromSeconds(seconds);
        }
        return TimeSpan.FromHours(6);
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (string? value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }
        return null;
    }
}

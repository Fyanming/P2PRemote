using P2PRemote.Session.Diagnostics;

namespace P2PRemote.App.Services;

/// <summary>CLI 入口 --export-diagnostics &lt;path&gt;（与设置页按钮共用 DiagnosticsExporter）。</summary>
public static class DiagnosticsCommand
{
    public static int Run(string? outputPath, string? configPath)
    {
        try
        {
            var options = new DiagnosticsExportOptions
            {
                OutputPath = string.IsNullOrWhiteSpace(outputPath) ? null : outputPath,
                ConfigPath = string.IsNullOrWhiteSpace(configPath) ? null : configPath,
                AppVersion = AppVersionInfo.Display,
                OnProgress = message =>
                {
                    try
                    {
                        Console.WriteLine(message);
                    }
                    catch
                    {
                    }
                },
            };
            DiagnosticsExportResult result = DiagnosticsExporter.ExportAsync(options).GetAwaiter().GetResult();
            try
            {
                Console.WriteLine(result.ToDisplayText());
            }
            catch
            {
            }
            return 0;
        }
        catch (Exception ex)
        {
            try
            {
                Console.Error.WriteLine($"[export-diagnostics] 失败: {ex.GetType().Name}: {ex.Message}");
            }
            catch
            {
            }
            return 1;
        }
    }
}

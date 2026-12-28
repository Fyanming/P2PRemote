using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using P2PRemote.App.Services;
using P2PRemote.Update;
using UpdateInstallResult = P2PRemote.Update.UpdateInstallResult;

namespace P2PRemote.SelfTest;

/// <summary>自动更新扩展自测：清单解析/HTTPS 强制、SHA-256 校验与失败重试、协调器流程、单文件自替换与回滚。</summary>
internal static class UpdateTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private sealed class FakeUpdateHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage>? Responder { get; set; }
        public List<Uri> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
            {
                Requests.Add(request.RequestUri!);
            }
            Func<HttpRequestMessage, HttpResponseMessage> responder = Responder
                ?? throw new InvalidOperationException("FakeUpdateHandler 未配置响应");
            return Task.FromResult(responder(request));
        }

        public static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

        public static HttpResponseMessage Bytes(byte[] payload) => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload),
        };
    }

    private static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static readonly byte[] TestSeed = Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
    private static string TestPublicKeyBase64 => Convert.ToBase64String(Ed25519.GetPublicKey(TestSeed));
    private static string FutureExpires => DateTimeOffset.UtcNow.AddMinutes(10).ToString("O");

    private static UpdateTrustConfig TestTrust(string baseUrl = "https://updates.test/", string keyId = "test-key") => new()
    {
        ManifestBaseUri = new Uri(baseUrl),
        SpkiSha256Pins = new[] { Convert.ToBase64String(new byte[32]) },
        Ed25519PublicKeys = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [keyId] = TestPublicKeyBase64,
        },
    };

    private static HttpResponseMessage SignedJson(string json, string keyId = "test-key")
    {
        byte[] body = Encoding.UTF8.GetBytes(json);
        string signature = Convert.ToBase64String(Ed25519.Sign(TestSeed, body));
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(body),
        };
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        response.Headers.TryAddWithoutValidation("X-P2P-Signature", "ed25519:" + signature);
        response.Headers.TryAddWithoutValidation("X-P2P-Key-Id", keyId);
        return response;
    }

    public static async Task TestManifestParsingAndHttpsOnly()
    {
        UpdateManifest latest = UpdateClient.ParseManifest(
            """{"ok":true,"status":"latest","gray_miss":true,"version":"0.2.4"}""", "0.2.4");
        Assert(!latest.UpdateAvailable && latest.GrayMiss, "latest/gray_miss 解析错误");
        Assert(latest.Version == "0.2.4", "latest 版本号回退错误");

        string payloadHash = Sha256Hex("payload"u8.ToArray());
        UpdateManifest update = UpdateClient.ParseManifest(
            $$"""
            {"ok":true,"update_available":true,"version":"0.10.0","release_notes":"修复问题",
             "download_url":"https://cdn.example.test/P2PRemote.App.exe",
             "sha256":"{{payloadHash}}","size_bytes":12345,"mandatory":true,
             "min_compatible_version":"9.0.0","channel":"stable","platform":"win-x64"}
            """, "0.2.4");
        Assert(update.UpdateAvailable && update.Version == "0.10.0", "update 清单版本解析错误");
        Assert(update.Notes == "修复问题" && update.Url.EndsWith("P2PRemote.App.exe", StringComparison.Ordinal), "别名/下载地址解析错误");
        Assert(update.SizeBytes == 12345 && update.Force, "size/mandatory 解析错误");
        Assert(update.Force, "最低兼容版本高于当前版本时应判定强制更新");

        UpdateManifest nonForce = UpdateClient.ParseManifest(
            $$"""{"ok":true,"update_available":true,"version":"0.3.0","url":"https://cdn.example.test/a.exe","sha256":"{{payloadHash}}","min_compatible_version":"0.2.0"}""",
            "0.2.4");
        Assert(nonForce.UpdateAvailable && !nonForce.Force, "兼容范围内不应强制更新");

        // 架构契约 schema v1：release 嵌套对象 / latest_version / mandatory / reason
        UpdateManifest schemaV1 = UpdateClient.ParseManifest(
            """
            {"ok":true,"schema_version":1,"channel":"stable","platform":"win-x64",
             "current_version":"0.2.4","latest_version":"0.2.5","min_compatible_version":"0.2.0",
             "update_available":true,"mandatory":false,"forced_reason":null,"reason":"update_available",
             "rollout":{"eligible":true,"mode":"percent","percent":20,"bucket":17,"salt_version":1},
             "release":{"release_id":"win-x64-stable-0.2.5","version":"0.2.5",
               "published_at":"2026-12-28T10:00:00Z",
               "download_url":"https://github.com/Fyanming/P2PRemote/releases/download/v0.2.5/P2PRemote.App-0.2.5-win-x64.exe",
               "size_bytes":78643200,"sha256":"__SHA__","notes":"## v0.2.5\n- 修复","mandatory":false}}
            """.Replace("__SHA__", payloadHash), "0.2.4");
        Assert(schemaV1.UpdateAvailable && schemaV1.Version == "0.2.5" && !schemaV1.Force, "schema v1 嵌套 release 解析错误");
        Assert(schemaV1.Url.EndsWith("P2PRemote.App-0.2.5-win-x64.exe", StringComparison.Ordinal) && schemaV1.Sha256 == payloadHash, "schema v1 release 下载字段错误");
        Assert(schemaV1.SizeBytes == 78643200 && schemaV1.Notes.Contains("修复", StringComparison.Ordinal) && schemaV1.ReleaseId == "win-x64-stable-0.2.5", "schema v1 release 字段解析错误");

        UpdateManifest gray = UpdateClient.ParseManifest(
            """
            {"ok":true,"schema_version":1,"channel":"stable","platform":"win-x64",
             "current_version":"0.2.4","latest_version":"0.2.5","min_compatible_version":"0.2.0",
             "update_available":false,"mandatory":false,"reason":"not_in_rollout",
             "rollout":{"eligible":false,"mode":"percent","percent":20,"bucket":73},"release":null}
            """, "0.2.4");
        Assert(!gray.UpdateAvailable && gray.GrayMiss && gray.Version == "0.2.5", "灰度未命中解析错误");

        UpdateManifest schemaMandatory = UpdateClient.ParseManifest(
            """
            {"ok":true,"schema_version":1,"update_available":true,"mandatory":true,"forced_reason":"below_min_compatible",
             "latest_version":"0.3.0","min_compatible_version":"0.3.0",
             "release":{"version":"0.3.0","download_url":"https://github.com/x/P2PRemote.App.exe","size_bytes":100,"sha256":"__SHA__","notes":"安全更新","mandatory":false}}
            """.Replace("__SHA__", payloadHash), "0.2.4");
        Assert(schemaMandatory.UpdateAvailable && schemaMandatory.Force && schemaMandatory.ForcedReason == "below_min_compatible",
            "低于最低兼容版本应强制更新");

        // 明文 HTTP 清单基址必须被拒绝
        bool rejectedBase = false;
        try
        {
            using var httpClient = new UpdateClient(TestTrust("http://updates.example.test/"));
            await httpClient.FetchManifestAsync("iid", "stable", "win-x64", "0.2.4");
        }
        catch (Exception ex) when (ex is UpdateServiceException or UpdateSecurityException)
        {
            rejectedBase = ex.Message.Contains("HTTPS", StringComparison.OrdinalIgnoreCase);
        }
        Assert(rejectedBase, "HTTP 清单基址未被拒绝");

        bool rejectedHttpDownload = false;
        try
        {
            UpdateClient.ParseManifest(
                $$"""{"ok":true,"update_available":true,"version":"0.3.0","url":"http://cdn.example.test/a.exe","sha256":"{{payloadHash}}"}""",
                "0.2.4");
        }
        catch (UpdateServiceException ex)
        {
            rejectedHttpDownload = ex.Message.Contains("HTTPS", StringComparison.OrdinalIgnoreCase);
        }
        Assert(rejectedHttpDownload, "HTTP 下载地址未被拒绝");

        bool rejectedBadSha = false;
        try
        {
            UpdateClient.ParseManifest(
                """{"ok":true,"update_available":true,"version":"0.3.0","url":"https://cdn.example.test/a.exe","sha256":"not-a-sha"}""",
                "0.2.4");
        }
        catch (UpdateServiceException)
        {
            rejectedBadSha = true;
        }
        Assert(rejectedBadSha, "非法 SHA-256 未被拒绝");

        // 服务端回滚清单/同版本不视为更新
        UpdateManifest sameVersion = UpdateClient.ParseManifest(
            $$"""{"ok":true,"update_available":true,"version":"0.2.4","url":"https://cdn.example.test/a.exe","sha256":"{{payloadHash}}"}""",
            "0.2.4");
        Assert(!sameVersion.UpdateAvailable, "同版本不应判定为可用更新");

        Assert(UpdateVersionUtil.IsNewer("0.10.0", "0.2.4"), "SemVer 数值比较错误");
        Assert(!UpdateVersionUtil.IsNewer("0.2.4-beta.1", "0.2.4"), "预发布版本应低于正式版");
        Assert(UpdateVersionUtil.IsNewer("0.2.4", "0.2.4-beta.1"), "正式版应高于预发布版本");
        using var client = new UpdateClient(TestTrust("https://updates.example.test/"));
        Uri manifestUri = client.BuildManifestUri("install123", "beta", "win-x64", "0.2.4");
        Assert(manifestUri.Scheme == "https" && manifestUri.AbsolutePath == "/api/update/manifest", "清单地址拼接错误");
        Assert(manifestUri.Query.Contains("install_id=install123", StringComparison.Ordinal)
            && manifestUri.Query.Contains("channel=beta", StringComparison.Ordinal)
            && manifestUri.Query.Contains("platform=win-x64", StringComparison.Ordinal)
            && manifestUri.Query.Contains("current_version=0.2.4", StringComparison.Ordinal), "清单查询参数错误");
        client.Dispose();
    }

    public static async Task TestClientDownloadVerifyAndFailure()
    {
        byte[] payload = new byte[300_000];
        new Random(7).NextBytes(payload);
        string correctSha = Sha256Hex(payload);
        string manifestJson = $$"""
            {"ok":true,"update_available":true,"version":"0.3.0","notes":"测试更新","expires_at":"{{FutureExpires}}",
             "url":"https://updates.test/P2PRemote.App.exe","sha256":"{{correctSha}}","size_bytes":{{payload.Length}}}
            """;
        byte[] tampered = (byte[])payload.Clone();
        tampered[100] ^= 0xFF;
        var handler = new FakeUpdateHandler();
        handler.Responder = request =>
            request.RequestUri!.AbsolutePath.EndsWith("/api/update/manifest", StringComparison.Ordinal)
                ? SignedJson(manifestJson)
                : FakeUpdateHandler.Bytes(tampered);
        using var client = new UpdateClient(TestTrust(), handler);

        UpdateManifest manifest = await client.FetchManifestAsync("iid-abc", "stable", "win-x64", "0.2.4");
        Assert(manifest.UpdateAvailable && manifest.Version == "0.3.0", "清单获取失败");
        Assert(handler.Requests[0].Query.Contains("install_id=iid-abc", StringComparison.Ordinal), "未上报匿名 install_id");

        string dir = Path.Combine(Path.GetTempPath(), "p2p-update-client-" + Guid.NewGuid().ToString("N"));
        string dest = Path.Combine(dir, "P2PRemote.App.exe");
        try
        {
            bool verifyFailed = false;
            try
            {
                await client.DownloadAsync(manifest, dest);
            }
            catch (UpdateVerificationException ex)
            {
                verifyFailed = ex.Message.Contains("SHA-256", StringComparison.OrdinalIgnoreCase);
            }
            Assert(verifyFailed, "篡改的更新包未被 SHA-256 校验拒绝");
            Assert(!File.Exists(dest) && !File.Exists(dest + ".part"), "校验失败后不应留下可执行文件或临时文件");

            // 修复下载内容后可重试成功
            handler.Responder = request =>
                request.RequestUri!.AbsolutePath.EndsWith("/api/update/manifest", StringComparison.Ordinal)
                    ? SignedJson(manifestJson)
                    : FakeUpdateHandler.Bytes(payload);
            double lastProgress = 0;
            await client.DownloadAsync(manifest, dest, new SyncProgress(p => lastProgress = p));
            Assert(File.Exists(dest) && new FileInfo(dest).Length == payload.Length, "重试下载后文件不完整");
            Assert(UpdateClient.ComputeFileSha256(dest) == correctSha, "重试下载后 SHA-256 不一致");
            Assert(lastProgress >= 99.9, $"下载进度未到 100%: {lastProgress}");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private sealed class SyncProgress : IProgress<double>
    {
        private readonly Action<double> _report;
        public SyncProgress(Action<double> report) => _report = report;
        public void Report(double value) => _report(value);
    }

    public static async Task TestCoordinatorDownloadRetryAndInstallHook()
    {
        string dir = Path.Combine(Path.GetTempPath(), "p2p-update-coord-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string targetExe = Path.Combine(dir, "P2PRemote.App.exe");
        await File.WriteAllBytesAsync(targetExe, "current-exe"u8.ToArray());
        byte[] payload = new byte[200_000];
        new Random(11).NextBytes(payload);
        string goodSha = Sha256Hex(payload);
        string manifestJson = $$"""
            {"ok":true,"update_available":true,"version":"0.3.0","notes":"测试说明","expires_at":"{{FutureExpires}}",
             "url":"https://updates.test/P2PRemote.App.exe","sha256":"{{goodSha}}","size_bytes":{{payload.Length}},"force":false}
            """;
        byte[] badPayload = (byte[])payload.Clone();
        badPayload[10] ^= 0x55;
        var handler = new FakeUpdateHandler();
        bool deliverBad = true;
        handler.Responder = request =>
            request.RequestUri!.AbsolutePath.EndsWith("/api/update/manifest", StringComparison.Ordinal)
                ? SignedJson(manifestJson)
                : FakeUpdateHandler.Bytes(deliverBad ? badPayload : payload);
        UpdateJob? capturedJob = null;
        bool exitCalled = false;
        int prepareCalls = 0;
        int resumeCalls = 0;
        try
        {
            var coordinator = new UpdateCoordinator(new UpdateCoordinatorOptions
            {
                DataDirectory = dir,
                CurrentVersion = "0.2.4",
                TrustConfig = TestTrust(),
                AutoCheck = false,
                AutoDownload = true,
                AutoInstallForced = false,
                ExecutablePath = targetExe,
                RestartArguments = new[] { "host", "--headless", "--update-health-file", "old", "--update-health-token", "oldtok", "--config", "host.json" },
                HttpMessageHandler = handler,
                HelperLauncher = (job, _) =>
                {
                    capturedJob = job;
                    return Task.FromResult(true);
                },
                ExitForInstall = () => exitCalled = true,
            });
            coordinator.ExitForInstall = () => exitCalled = true;
            using IDisposable hook = coordinator.RegisterInstallHook(
                _ =>
                {
                    prepareCalls++;
                    return Task.CompletedTask;
                },
                _ =>
                {
                    resumeCalls++;
                    return Task.CompletedTask;
                });

            // 1) 首次下载哈希不匹配：不替换、进入 Failed、可重试
            await coordinator.CheckNowAsync(UpdateCheckTrigger.Manual);
            Assert(coordinator.Phase == UpdatePhase.Failed, $"哈希不匹配应进入 Failed，实际 {coordinator.Phase}");
            Assert(coordinator.ErrorText.Contains("SHA-256", StringComparison.OrdinalIgnoreCase), "错误文案未指出 SHA-256 校验失败");
            Assert(!File.Exists(coordinator.Paths.StagedExePath("0.3.0")), "校验失败后不应保留暂存 exe");
            Assert(File.ReadAllText(targetExe) == "current-exe", "校验失败不应替换当前 exe");
            Assert(!exitCalled && capturedJob is null, "校验失败不应启动替换");

            // 2) 重试成功并进入 Ready
            deliverBad = false;
            await coordinator.CheckNowAsync(UpdateCheckTrigger.Manual);
            Assert(coordinator.Phase == UpdatePhase.Ready, $"重试后应 Ready，实际 {coordinator.Phase}: {coordinator.ErrorText}");
            Assert(File.Exists(coordinator.Paths.StagedExePath("0.3.0")), "下载成功未落盘暂存 exe");
            Assert(coordinator.DownloadProgress >= 99, "下载进度未更新");

            // 3) 安装：钩子先暂停、任务文件字段正确、重启参数剥离健康参数、触发退出
            bool ok = await coordinator.InstallAsync();
            Assert(ok && coordinator.Phase == UpdatePhase.Installing, "安装提交失败");
            Assert(prepareCalls == 1 && resumeCalls == 0, "安装前钩子调用次数错误");
            Assert(exitCalled, "安装提交后未触发退出回调");
            Assert(capturedJob is not null, "未提交辅助替换任务");
            UpdateJob job = capturedJob!;
            Assert(job.TargetExe == targetExe && job.StagedExe == coordinator.Paths.StagedExePath("0.3.0"), "任务文件路径错误");
            Assert(job.ExpectedSha256 == goodSha && job.FromVersion == "0.2.4" && job.ToVersion == "0.3.0", "任务文件哈希/版本错误");
            Assert(job.ParentPid == Environment.ProcessId && !string.IsNullOrEmpty(job.HealthToken) && !string.IsNullOrEmpty(job.HealthFile), "任务文件健康确认字段缺失");
            Assert(job.RestartArgs.Contains("--config") && !job.RestartArgs.Contains("--update-health-file")
                && !job.RestartArgs.Contains("--update-health-token"), "重启参数未剥离健康确认参数");
            Assert(File.Exists(coordinator.Paths.ResultFile) == false, "安装提交前不应写入安装结果");
            await coordinator.DisposeAsync();

            // 4) 辅助进程启动失败 → Failed 并调用恢复钩子（session.resume）
            var failing = new UpdateCoordinator(new UpdateCoordinatorOptions
            {
                DataDirectory = dir,
                CurrentVersion = "0.2.4",
                TrustConfig = TestTrust(),
                AutoCheck = false,
                AutoDownload = true,
                AutoInstallForced = false,
                ExecutablePath = targetExe,
                HttpMessageHandler = handler,
                HelperLauncher = (_, _) => Task.FromResult(false),
            });
            int failPrepare = 0;
            int failResume = 0;
            using IDisposable failHook = failing.RegisterInstallHook(
                _ => { failPrepare++; return Task.CompletedTask; },
                _ => { failResume++; return Task.CompletedTask; });
            await failing.CheckNowAsync(UpdateCheckTrigger.Manual);
            Assert(failing.Phase == UpdatePhase.Ready, "失败场景准备阶段应 Ready");
            bool failOk = await failing.InstallAsync();
            Assert(!failOk && failing.Phase == UpdatePhase.Failed, "辅助进程启动失败应返回失败并进入 Failed");
            Assert(failPrepare == 1 && failResume == 1, $"安装失败后应恢复会话钩子: prepare={failPrepare} resume={failResume}");
            await failing.DisposeAsync();
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    public static async Task TestCoordinatorServiceUpdaterIntegration()
    {
        string dir = Path.Combine(Path.GetTempPath(), "p2p-update-svc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string targetExe = Path.Combine(dir, "P2PRemote.App.exe");
        await File.WriteAllBytesAsync(targetExe, "current-exe"u8.ToArray());
        byte[] payload = new byte[120_000];
        new Random(17).NextBytes(payload);
        string goodSha = Sha256Hex(payload);
        string manifestJson = $$"""
            {"ok":true,"update_available":true,"version":"0.3.0","notes":"服务联动","expires_at":"{{FutureExpires}}",
             "url":"https://updates.test/P2PRemote.App.exe","sha256":"{{goodSha}}","size_bytes":{{payload.Length}},"force":false}
            """;
        var handler = new FakeUpdateHandler();
        handler.Responder = request =>
            request.RequestUri!.AbsolutePath.EndsWith("/api/update/manifest", StringComparison.Ordinal)
                ? SignedJson(manifestJson)
                : FakeUpdateHandler.Bytes(payload);
        try
        {
            // 1) 服务更新失败：不得启动 GUI 自替换，调用 resume 钩子并保留当前 exe
            var events = new List<string>();
            int resume = 0;
            bool launched = false;
            string? updaterPackage = null;
            string? updaterVersion = null;
            string? updaterSha = null;
            var failing = new UpdateCoordinator(new UpdateCoordinatorOptions
            {
                DataDirectory = dir,
                CurrentVersion = "0.2.4",
                TrustConfig = TestTrust(),
                AutoCheck = false,
                AutoDownload = true,
                AutoInstallForced = false,
                ExecutablePath = targetExe,
                HttpMessageHandler = handler,
                ServiceUpdater = (staged, version, sha, _) =>
                {
                    updaterPackage = staged;
                    updaterVersion = version;
                    updaterSha = sha;
                    events.Add("service");
                    return Task.FromResult(new UpdateServiceResult(true, false, false, "service start failed"));
                },
                HelperLauncher = (_, _) => { launched = true; events.Add("launch"); return Task.FromResult(true); },
            });
            using IDisposable hook1 = failing.RegisterInstallHook(
                _ => { events.Add("prepare"); return Task.CompletedTask; },
                _ => { resume++; events.Add("resume"); return Task.CompletedTask; });
            await failing.CheckNowAsync(UpdateCheckTrigger.Manual);
            Assert(failing.Phase == UpdatePhase.Ready, $"准备阶段应 Ready，实际 {failing.Phase}");
            bool failOk = await failing.InstallAsync();
            Assert(!failOk && failing.Phase == UpdatePhase.Failed, "服务更新失败应返回失败");
            Assert(failing.ErrorText.Contains("服务版本更新失败", StringComparison.Ordinal) && failing.ErrorText.Contains("service start failed", StringComparison.Ordinal),
                $"错误文案未包含服务失败原因: {failing.ErrorText}");
            Assert(!launched, "服务更新失败后不得启动 GUI 自替换");
            Assert(resume == 1 && events.Contains("resume"), "服务更新失败后应调用恢复钩子");
            Assert(updaterVersion == "0.3.0" && updaterSha == goodSha && updaterPackage is not null && updaterPackage.EndsWith(Path.Combine("0.3.0", "P2PRemote.App.exe"), StringComparison.OrdinalIgnoreCase),
                $"服务更新入参错误: {updaterPackage} {updaterVersion} {updaterSha}");
            Assert(File.ReadAllText(targetExe) == "current-exe", "服务更新失败不应替换 GUI exe");
            await failing.DisposeAsync();

            // 2) 服务更新成功：先更新服务，再启动 GUI 自替换（最终同版本）
            events.Clear();
            resume = 0;
            launched = false;
            var okCoordinator = new UpdateCoordinator(new UpdateCoordinatorOptions
            {
                DataDirectory = dir,
                CurrentVersion = "0.2.4",
                TrustConfig = TestTrust(),
                AutoCheck = false,
                AutoDownload = true,
                AutoInstallForced = false,
                ExecutablePath = targetExe,
                HttpMessageHandler = handler,
                ServiceUpdater = (staged, version, sha, _) =>
                {
                    Assert(File.Exists(staged), "服务更新时暂存 exe 应存在");
                    events.Add("service");
                    return Task.FromResult(new UpdateServiceResult(true, true));
                },
                HelperLauncher = (job, _) => { launched = true; events.Add("launch"); return Task.FromResult(true); },
            });
            using IDisposable hook2 = okCoordinator.RegisterInstallHook(
                _ => { events.Add("prepare"); return Task.CompletedTask; },
                _ => { resume++; events.Add("resume"); return Task.CompletedTask; });
            await okCoordinator.CheckNowAsync(UpdateCheckTrigger.Manual);
            bool ok = await okCoordinator.InstallAsync();
            Assert(ok && okCoordinator.Phase == UpdatePhase.Installing, $"服务+GUI 联动更新应成功: {okCoordinator.ErrorText}");
            Assert(launched && events.IndexOf("service") >= 0 && events.IndexOf("service") < events.IndexOf("launch"),
                $"服务更新应先于 GUI 自替换: {string.Join(",", events)}");
            Assert(resume == 0, "成功安装不应调用 resume 钩子");
            await okCoordinator.DisposeAsync();
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    public static async Task TestCoordinatorForcedAutoInstallAndInstallId()
    {
        string dir = Path.Combine(Path.GetTempPath(), "p2p-update-forced-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string targetExe = Path.Combine(dir, "P2PRemote.App.exe");
        await File.WriteAllBytesAsync(targetExe, "current-exe"u8.ToArray());
        byte[] payload = "new-exe-payload"u8.ToArray();
        string sha = Sha256Hex(payload);
        string manifestJson = $$"""
            {"ok":true,"update_available":true,"version":"0.4.0","notes":"强制","expires_at":"{{FutureExpires}}",
             "url":"https://updates.test/P2PRemote.App.exe","sha256":"{{sha}}","force":true}
            """;
        var handler = new FakeUpdateHandler
        {
            Responder = request => request.RequestUri!.AbsolutePath.EndsWith("/api/update/manifest", StringComparison.Ordinal)
                ? SignedJson(manifestJson)
                : FakeUpdateHandler.Bytes(payload),
        };
        try
        {
            var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int prepareCalls = 0;
            var events = new List<string>();
            void Record(string evt)
            {
                lock (events)
                {
                    events.Add(evt);
                }
            }
            var coordinator = new UpdateCoordinator(new UpdateCoordinatorOptions
            {
                DataDirectory = dir,
                CurrentVersion = "0.2.4",
                TrustConfig = TestTrust(),
                AutoCheck = false,
                AutoDownload = true,
                AutoInstallForced = true,
                ExecutablePath = targetExe,
                HttpMessageHandler = handler,
                HelperLauncher = (_, _) =>
                {
                    Record("launch");
                    return Task.FromResult(true);
                },
            });
            coordinator.ExitForInstall = () =>
            {
                Record("exit");
                exited.TrySetResult(true);
            };
            coordinator.RegisterInstallHook(
                prepare: _ => { Interlocked.Increment(ref prepareCalls); Record("prepare"); return Task.CompletedTask; },
                resume: _ => { Record("resume"); return Task.CompletedTask; },
                isActive: () => true,
                reportProgress: (_, pct, _) => { Record($"progress:{pct}"); return Task.CompletedTask; },
                applying: _ => { Record("applying"); return Task.CompletedTask; },
                finalize: _ => { Record("finalize"); return Task.CompletedTask; });
            await coordinator.CheckNowAsync(UpdateCheckTrigger.Manual);
            Assert(coordinator.IsForced, "强制标记丢失");
            Task winner = await Task.WhenAny(exited.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert(ReferenceEquals(winner, exited.Task), "强制更新未自动进入安装流程");
            Assert(coordinator.Phase == UpdatePhase.Installing && Volatile.Read(ref prepareCalls) == 1, "强制更新自动安装状态错误");
            string[] order;
            lock (events)
            {
                order = events.ToArray();
            }
            int iPrepare = Array.IndexOf(order, "prepare");
            int iProgress = Array.FindIndex(order, e => e.StartsWith("progress:", StringComparison.Ordinal));
            int iApplying = Array.IndexOf(order, "applying");
            int iLaunch = Array.IndexOf(order, "launch");
            int iFinalize = Array.IndexOf(order, "finalize");
            int iExit = Array.IndexOf(order, "exit");
            Assert(iPrepare >= 0 && iProgress > iPrepare, $"强制更新应先暂停再下载并广播 downloading 进度: {string.Join(",", order)}");
            Assert(order.Any(e => e == "progress:0") || order.Any(e => e.StartsWith("progress:", StringComparison.Ordinal)), "下载阶段未广播 session.updating(downloading, progress)");
            Assert(iApplying > iProgress && iLaunch > iApplying && iFinalize > iLaunch && iExit > iFinalize,
                $"更新状态顺序应为 暂停→下载进度→applying→启动辅助进程→bye(updating)→exit: {string.Join(",", order)}");
            string installId1 = coordinator.InstallId;
            Assert(installId1.Length == 36 && installId1 == installId1.ToLowerInvariant() && Guid.TryParse(installId1, out _),
                "匿名 install_id 应为小写 UUIDv4 格式");
            await coordinator.DisposeAsync();

            // 同一数据目录重建协调器：install_id 保持持久化、匿名（不随账号/设备变化）
            var second = new UpdateCoordinator(new UpdateCoordinatorOptions
            {
                DataDirectory = dir,
                CurrentVersion = "0.2.4",
                TrustConfig = TestTrust(),
                AutoCheck = false,
                ExecutablePath = targetExe,
                HttpMessageHandler = handler,
            });
            Assert(second.InstallId == installId1, "install_id 未持久化");
            await second.DisposeAsync();
            // 更新偏好独立存放于 update/preferences.json（不写入 host.json/settings.json）
            var prefStore = new UpdatePreferencesStore(dir);
            UpdatePreferences prefs = prefStore.LoadOrCreate();
            Assert(prefs.Channel == "stable" && prefs.AutoCheck && prefs.ManifestBaseUrl.StartsWith("https://", StringComparison.Ordinal),
                "更新偏好默认值错误");
            Assert(File.Exists(Path.Combine(dir, "update", "preferences.json")), "更新偏好未写入 update/preferences.json");
            prefs.Channel = "beta";
            prefs.AutoCheck = false;
            prefStore.Save(prefs);
            UpdatePreferences reloaded = prefStore.LoadOrCreate();
            Assert(reloaded.Channel == "beta" && !reloaded.AutoCheck, "更新偏好持久化失败");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    public static async Task TestForcedDownloadFailureRestoresSession()
    {
        string dir = Path.Combine(Path.GetTempPath(), "p2p-update-forced-fail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string targetExe = Path.Combine(dir, "P2PRemote.App.exe");
        await File.WriteAllBytesAsync(targetExe, "current-exe"u8.ToArray());
        byte[] payload = new byte[200_000];
        new Random(5).NextBytes(payload);
        string sha = Sha256Hex(payload);
        byte[] tampered = (byte[])payload.Clone();
        tampered[20] ^= 0x44;
        string manifestJson = $$"""
            {"ok":true,"update_available":true,"version":"0.4.0","notes":"强制失败场景","expires_at":"{{FutureExpires}}",
             "url":"https://updates.test/P2PRemote.App.exe","sha256":"{{sha}}","size_bytes":{{payload.Length}},"force":true}
            """;
        var handler = new FakeUpdateHandler
        {
            Responder = request => request.RequestUri!.AbsolutePath.EndsWith("/api/update/manifest", StringComparison.Ordinal)
                ? SignedJson(manifestJson)
                : FakeUpdateHandler.Bytes(tampered),
        };
        try
        {
            var events = new List<string>();
            var coordinator = new UpdateCoordinator(new UpdateCoordinatorOptions
            {
                DataDirectory = dir,
                CurrentVersion = "0.2.4",
                TrustConfig = TestTrust(),
                AutoCheck = false,
                AutoDownload = true,
                AutoInstallForced = true,
                ExecutablePath = targetExe,
                HttpMessageHandler = handler,
                HelperLauncher = (_, _) => { lock (events) events.Add("launch"); return Task.FromResult(true); },
            });
            coordinator.ExitForInstall = () => { lock (events) events.Add("exit"); };
            coordinator.RegisterInstallHook(
                prepare: _ => { lock (events) events.Add("prepare"); return Task.CompletedTask; },
                resume: _ => { lock (events) events.Add("resume"); return Task.CompletedTask; },
                isActive: () => true,
                reportProgress: (_, pct, _) => { lock (events) events.Add($"progress:{pct}"); return Task.CompletedTask; });
            await coordinator.CheckNowAsync(UpdateCheckTrigger.Manual);
            Assert(coordinator.Phase == UpdatePhase.Failed, "强制下载校验失败应进入 Failed");
            Assert(coordinator.ErrorText.Contains("SHA-256", StringComparison.OrdinalIgnoreCase), "强制下载校验失败文案缺少 SHA-256");
            Assert(coordinator.ErrorText.Contains("已恢复远控会话", StringComparison.Ordinal), "强制下载失败后未提示恢复远控会话");
            string[] order;
            lock (events)
            {
                order = events.ToArray();
            }
            Assert(Array.IndexOf(order, "prepare") >= 0 && Array.IndexOf(order, "resume") > Array.IndexOf(order, "prepare"),
                $"强制下载失败前应先暂停、失败后恢复: {string.Join(",", order)}");
            Assert(!order.Contains("launch") && !order.Contains("exit"), "强制下载校验失败不应启动替换或退出");
            await coordinator.DisposeAsync();
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    public static async Task TestSelfReplaceEngineHealthyAndRollback()
    {
        string dir = Path.Combine(Path.GetTempPath(), "p2p-update-engine-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string target = Path.Combine(dir, "P2PRemote.App.exe");
            string staged = Path.Combine(dir, "staged.exe");
            string resultFile = Path.Combine(dir, "result.json");
            string healthFile = Path.Combine(dir, "health.txt");
            byte[] oldBytes = "old-version-exe"u8.ToArray();
            byte[] newBytes = "new-version-exe"u8.ToArray();
            string newSha = Sha256Hex(newBytes);

            // 1) 新版本健康确认通过：换位成功、保留新版本、清理 .old
            await File.WriteAllBytesAsync(target, oldBytes);
            await File.WriteAllBytesAsync(staged, newBytes);
            var healthyControl = new FakeProcessControl
            {
                ParentAliveChecksRemaining = 2,
                OnStart = (file, args) =>
                {
                    if (args.Contains("--update-health-file"))
                    {
                        string hf = args[args.ToList().IndexOf("--update-health-file") + 1];
                        string tok = args[args.ToList().IndexOf("--update-health-token") + 1];
                        File.WriteAllText(hf, tok);
                    }
                    return new FakeLaunchedProcess(exited: false);
                },
            };
            var healthyJob = new UpdateJob
            {
                TargetExe = target,
                StagedExe = staged,
                ExpectedSha256 = newSha,
                FromVersion = "0.2.4",
                ToVersion = "0.3.0",
                ParentPid = 12345,
                WaitParentExitMs = 2000,
                RestartArgs = new List<string> { "--minimized" },
                RestartWorkingDir = dir,
                HealthToken = "tok-healthy",
                HealthFile = healthFile,
                HealthTimeoutMs = 2000,
                ResultFile = resultFile,
            };
            UpdateInstallResult okResult = await SelfReplaceEngine.RunAsync(healthyJob, healthyControl);
            Assert(okResult.Ok && !okResult.RolledBack, $"健康更新应成功: {okResult.Error}");
            Assert(await File.ReadAllBytesAsync(target) is var actualNew && actualNew.SequenceEqual(newBytes), "目标 exe 未替换为新版本");
            Assert(!File.Exists(target + ".old") && !File.Exists(target + ".new"), "更新成功未清理 .old/.new");
            Assert(healthyControl.IsAliveCalls >= 2, "未等待父进程退出");
            Assert(healthyControl.Starts.Count == 1, "健康更新应只启动一次新版本");
            Assert(healthyControl.Starts[0].Args.Contains("--update-health-token"), "启动新版本未附带健康确认参数");

            // 2) 健康确认超时/进程退出：自动回滚并重启旧版本
            await File.WriteAllBytesAsync(target, oldBytes);
            await File.WriteAllBytesAsync(staged, newBytes);
            var failingControl = new FakeProcessControl
            {
                OnStart = (file, args) => new FakeLaunchedProcess(exited: true),
            };
            var failingJob = new UpdateJob
            {
                TargetExe = target,
                StagedExe = staged,
                ExpectedSha256 = newSha,
                FromVersion = "0.2.4",
                ToVersion = "0.3.0",
                ParentPid = 0,
                RestartArgs = new List<string> { "--headless" },
                RestartWorkingDir = dir,
                HealthToken = "tok-fail",
                HealthFile = healthFile + ".fail",
                HealthTimeoutMs = 500,
                ResultFile = resultFile,
            };
            UpdateInstallResult failResult = await SelfReplaceEngine.RunAsync(failingJob, failingControl);
            Assert(!failResult.Ok && failResult.RolledBack, $"健康确认失败应回滚: ok={failResult.Ok} rolledBack={failResult.RolledBack}");
            Assert((await File.ReadAllBytesAsync(target)).SequenceEqual(oldBytes), "回滚后目标 exe 未恢复旧版本");
            Assert(failResult.Error is not null && failResult.Error.Contains("健康确认", StringComparison.Ordinal), "失败结果缺少健康确认原因");
            Assert(failingControl.Starts.Count >= 2 && !failingControl.Starts[^1].Args.Contains("--update-health-file"), "回滚后未重启旧版本（不带健康确认参数）");
            string resultJson = await File.ReadAllTextAsync(resultFile);
            UpdateInstallResult? persisted = JsonSerializer.Deserialize<UpdateInstallResult>(resultJson);
            Assert(persisted is { Ok: false, RolledBack: true }, "结果文件未记录回滚结果");

            // 3) 暂存包被篡改：校验失败不替换、不换位
            await File.WriteAllBytesAsync(target, oldBytes);
            byte[] tampered = (byte[])newBytes.Clone();
            tampered[0] ^= 0xFF;
            await File.WriteAllBytesAsync(staged, tampered);
            var tamperControl = new FakeProcessControl();
            var tamperJob = new UpdateJob
            {
                TargetExe = target,
                StagedExe = staged,
                ExpectedSha256 = newSha,
                FromVersion = "0.2.4",
                ToVersion = "0.3.0",
                ParentPid = 0,
                RestartArgs = new List<string> { "--minimized" },
                RestartWorkingDir = dir,
                HealthToken = "tok-tamper",
                HealthFile = healthFile + ".tamper",
                HealthTimeoutMs = 500,
                ResultFile = resultFile + ".tamper",
            };
            UpdateInstallResult tamperResult = await SelfReplaceEngine.RunAsync(tamperJob, tamperControl, null, CancellationToken.None);
            Assert((await File.ReadAllBytesAsync(target)).SequenceEqual(oldBytes), "篡改包不应替换目标 exe");
            Assert(!tamperResult.Ok && !tamperResult.RolledBack, "篡改包应被拒绝且未发生换位");
            Assert(tamperResult.Error is not null && tamperResult.Error.Contains("SHA-256", StringComparison.OrdinalIgnoreCase), "篡改包错误文案错误");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    public static async Task TestHealthArguments()
    {
        string dir = Path.Combine(Path.GetTempPath(), "p2p-update-health-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string file = Path.Combine(dir, "health.txt");
            UpdateHealth.ReportIfRequested(new[] { "host", "--config", "x.json", "--update-health-file", file, "--update-health-token", "token-123" });
            Assert(File.Exists(file) && File.ReadAllText(file).Contains("token-123", StringComparison.Ordinal), "健康标记未写入");
            IReadOnlyList<string> stripped = UpdateHealth.StripHealthArguments(new[] { "host", "--update-health-file", file, "--update-health-token", "token-123", "--headless" });
            Assert(stripped.Count == 2 && stripped[0] == "host" && stripped[1] == "--headless", "健康参数未正确剥离");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
        await Task.CompletedTask;
    }

    private sealed class FakeLaunchedProcess : ILaunchedProcess
    {
        public FakeLaunchedProcess(bool exited)
        {
            HasExited = exited;
        }

        public int Id => 4242;
        public bool HasExited { get; private set; }
        public Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken ct = default) => Task.FromResult(HasExited);
        public void Kill() => HasExited = true;
        public void Dispose()
        {
        }
    }

    private sealed class FakeProcessControl : IProcessControl
    {
        public int ParentAliveChecksRemaining { get; set; }
        public int IsAliveCalls { get; private set; }
        public List<(string File, List<string> Args)> Starts { get; } = new();
        public Func<string, IReadOnlyList<string>, ILaunchedProcess>? OnStart { get; set; }

        public bool IsProcessAlive(int pid)
        {
            IsAliveCalls++;
            if (ParentAliveChecksRemaining > 0)
            {
                ParentAliveChecksRemaining--;
                return true;
            }
            return false;
        }

        public ILaunchedProcess Start(string fileName, IReadOnlyList<string> args, string? workingDirectory)
        {
            Starts.Add((fileName, args.ToList()));
            return OnStart?.Invoke(fileName, args) ?? new FakeLaunchedProcess(exited: false);
        }
    }
}

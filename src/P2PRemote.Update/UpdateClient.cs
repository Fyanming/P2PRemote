using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace P2PRemote.Update;

/// <summary>
/// 更新服务客户端：仅信任 HTTPS 清单与 HTTPS 下载地址，清单主机执行 SPKI SHA-256 固定校验，
/// 清单响应必须带 Ed25519 签名（签名对象为原样响应体字节）与有效 expires_at，下载后必须通过 SHA-256 校验。
/// 请求上报匿名 install_id、渠道、平台、当前版本；灰度/强制/最低兼容版本由服务端判定。
/// </summary>
public sealed class UpdateClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Uri _baseUri;
    private readonly UpdateTrustConfig _trust;
    private static readonly TimeSpan ManifestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DownloadIdleTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DownloadTotalTimeout = TimeSpan.FromMinutes(20);

    public UpdateClient(UpdateTrustConfig? trust = null, HttpMessageHandler? httpHandler = null)
    {
        _trust = trust ?? UpdateTrustConfig.Default;
        _baseUri = _trust.ManifestBaseUri;
        RequireHttps(_baseUri, "更新清单基址");
        _http = httpHandler is null
            ? new HttpClient(_trust.CreateHttpClientHandler()) { Timeout = Timeout.InfiniteTimeSpan }
            : new HttpClient(httpHandler) { Timeout = Timeout.InfiniteTimeSpan };
        _ownsHttp = true;
    }

    public Uri BaseUri => _baseUri;

    public UpdateTrustConfig Trust => _trust;

    public Uri BuildManifestUri(string installId, string channel, string platform, string currentVersion)
    {
        RequireHttps(_baseUri, "更新服务地址");
        string basePath = _baseUri.AbsolutePath.TrimEnd('/');
        string path = basePath.EndsWith("/api/update/manifest", StringComparison.OrdinalIgnoreCase)
            ? basePath
            : basePath + "/api/update/manifest";
        var builder = new UriBuilder(_baseUri)
        {
            Path = path,
            Query = $"install_id={Uri.EscapeDataString(installId)}"
                + $"&channel={Uri.EscapeDataString(channel)}"
                + $"&platform={Uri.EscapeDataString(platform)}"
                + $"&current_version={Uri.EscapeDataString(currentVersion)}",
        };
        return builder.Uri;
    }

    public async Task<UpdateManifest> FetchManifestAsync(
        string installId,
        string channel,
        string platform,
        string currentVersion,
        CancellationToken ct = default)
    {
        if (_trust.HasPlaceholderValues())
        {
            throw new UpdateSecurityException("更新信任配置未内置真实值（需替换 SPKI SHA-256 指纹与 Ed25519 公钥，fail closed）");
        }
        Uri uri = BuildManifestUri(installId, channel, platform, currentVersion);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ManifestTimeout);
        CancellationToken requestCt = timeoutCts.Token;
        HttpResponseMessage response;
        try
        {
            response = await SendGetWithRedirectsAsync(uri, request =>
            {
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                request.Headers.UserAgent.ParseAdd($"P2PRemote/{currentVersion} ({platform}; {channel})");
            }, HttpCompletionOption.ResponseHeadersRead, requestCt, hop =>
            {
                // 清单重定向仅允许留在配置的清单主机（SPKI 固定只对该主机生效）。
                if (!string.Equals(hop.Host, _baseUri.Host, StringComparison.OrdinalIgnoreCase))
                {
                    throw new UpdateSecurityException($"更新清单重定向到非清单主机：{hop.Host}（fail closed）");
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new UpdateServiceException($"更新清单请求超时（{ManifestTimeout.TotalSeconds:F0} 秒）", null, null, ex);
        }
        catch (UpdateSecurityException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new UpdateServiceException($"无法连接更新服务：{ex.Message}", null, null, ex);
        }
        using (response)
        {
            try
            {
                if (!response.IsSuccessStatusCode)
                {
                    throw BuildStatusException(response, "更新服务");
                }
                byte[] body = await response.Content.ReadAsByteArrayAsync(requestCt).ConfigureAwait(false);
                if (body.Length > 64 * 1024)
                {
                    throw new UpdateSecurityException("更新清单超过 64 KiB 上限（fail closed）");
                }
                // 先验签原样响应体字节，再校验 expires_at，最后才反序列化使用。
                VerifyManifestSignature(response, body);
                ValidateExpiresAt(body);
                string json = Encoding.UTF8.GetString(body);
                UpdateManifest manifest = ParseManifest(json, currentVersion);
                manifest.Channel ??= channel;
                manifest.Platform ??= platform;
                if (manifest.UpdateAvailable && !string.IsNullOrWhiteSpace(manifest.Url))
                {
                    if (!Uri.TryCreate(manifest.Url, UriKind.Absolute, out Uri? downloadUri))
                    {
                        throw new UpdateServiceException("更新清单缺少合法下载地址");
                    }
                    EnsureDownloadHostAllowed(downloadUri);
                }
                return manifest;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                throw new UpdateServiceException($"更新清单响应读取超时（{ManifestTimeout.TotalSeconds:F0} 秒）", null, null, ex);
            }
        }
    }

    private void EnsureDownloadHostAllowed(Uri downloadUri)
    {
        string host = downloadUri.Host;
        bool allowed = string.Equals(host, _baseUri.Host, StringComparison.OrdinalIgnoreCase)
            || _trust.AllowedDownloadHosts.Any(h => string.Equals(h, host, StringComparison.OrdinalIgnoreCase));
        if (!allowed)
        {
            throw new UpdateSecurityException($"更新包下载地址主机不在白名单：{host}（fail closed）");
        }
    }

    private async Task<HttpResponseMessage> SendGetWithRedirectsAsync(
        Uri initialUri,
        Action<HttpRequestMessage> configure,
        HttpCompletionOption completionOption,
        CancellationToken ct,
        Action<Uri>? validateHop = null)
    {
        Uri current = initialUri;
        for (int hop = 0; hop <= 5; hop++)
        {
            RequireHttps(current, "更新请求地址");
            validateHop?.Invoke(current);
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            configure(request);
            HttpResponseMessage response = await _http.SendAsync(request, completionOption, ct).ConfigureAwait(false);
            int code = (int)response.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308)
            {
                Uri? location = response.Headers.Location;
                if (location is null)
                {
                    return response;
                }
                Uri next = location.IsAbsoluteUri ? location : new Uri(current, location);
                RequireHttps(next, "更新请求重定向地址");
                validateHop?.Invoke(next);
                response.Dispose();
                current = next;
                continue;
            }
            return response;
        }
        throw new UpdateServiceException("更新请求重定向次数超过上限（5）");
    }

    private static UpdateServiceException BuildStatusException(HttpResponseMessage response, string label)
    {
        TimeSpan? retryAfter = response.Headers.RetryAfter?.Delta;
        if (retryAfter is null && response.Headers.RetryAfter?.Date is DateTimeOffset date)
        {
            retryAfter = date - DateTimeOffset.UtcNow;
        }
        string message = response.StatusCode switch
        {
            HttpStatusCode.NotFound => $"{label}未部署（404）",
            HttpStatusCode.TooManyRequests => $"{label}请求过于频繁，请稍后重试",
            _ => $"{label}返回 HTTP {(int)response.StatusCode}",
        };
        return new UpdateServiceException(message, response.StatusCode, retryAfter);
    }

    private void VerifyManifestSignature(HttpResponseMessage response, byte[] body)
    {
        string? signatureHeader = GetHeader(response, "X-P2P-Signature");
        string? keyId = GetHeader(response, "X-P2P-Key-Id")?.Trim();
        if (string.IsNullOrWhiteSpace(signatureHeader))
        {
            throw new UpdateSecurityException("更新清单缺少 X-P2P-Signature 签名（fail closed）");
        }
        if (string.IsNullOrWhiteSpace(keyId))
        {
            throw new UpdateSecurityException("更新清单缺少 X-P2P-Key-Id（fail closed）");
        }
        string signatureText = signatureHeader.Trim();
        const string prefix = "ed25519:";
        if (!signatureText.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new UpdateSecurityException("不支持的清单签名算法（仅支持 ed25519，fail closed）");
        }
        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(signatureText[prefix.Length..].Trim());
        }
        catch (FormatException)
        {
            throw new UpdateSecurityException("清单 Ed25519 签名 base64 非法（fail closed）");
        }
        if (signature.Length != Ed25519.SignatureSize)
        {
            throw new UpdateSecurityException($"清单 Ed25519 签名长度非法（{signature.Length}，期望 {Ed25519.SignatureSize}）");
        }
        if (!_trust.Ed25519PublicKeys.TryGetValue(keyId, out string? publicKeyText)
            || string.IsNullOrWhiteSpace(publicKeyText))
        {
            throw new UpdateSecurityException($"未知的清单签名 key_id：{keyId}（fail closed）");
        }
        if (!UpdateTrustConfig.TryDecodeEd25519PublicKey(publicKeyText, out byte[] publicKey))
        {
            throw new UpdateSecurityException($"key_id={keyId} 内置 Ed25519 公钥格式非法（fail closed）");
        }
        bool valid;
        try
        {
            valid = Ed25519.Verify(publicKey, body, signature);
        }
        catch (Exception ex)
        {
            throw new UpdateSecurityException($"Ed25519 验签不可用或异常（fail closed）：{ex.Message}");
        }
        if (!valid)
        {
            throw new UpdateSecurityException($"更新清单 Ed25519 签名校验失败（key_id={keyId}，fail closed）");
        }
    }

    private static void ValidateExpiresAt(byte[] body)
    {
        DateTimeOffset expires;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new UpdateSecurityException("更新清单格式错误（fail closed）");
            }
            if (root.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.Object
                && !root.TryGetProperty("expires_at", out _))
            {
                root = data;
            }
            if (!root.TryGetProperty("expires_at", out JsonElement expiresElement))
            {
                throw new UpdateSecurityException("更新清单缺少 expires_at（防重放校验失败，fail closed）");
            }
            if (expiresElement.ValueKind == JsonValueKind.String)
            {
                if (!DateTimeOffset.TryParse(
                        expiresElement.GetString(),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out expires))
                {
                    throw new UpdateSecurityException("更新清单 expires_at 时间格式非法（fail closed）");
                }
            }
            else if (expiresElement.ValueKind == JsonValueKind.Number && expiresElement.TryGetInt64(out long raw))
            {
                expires = raw > 100_000_000_000L
                    ? DateTimeOffset.FromUnixTimeMilliseconds(raw)
                    : DateTimeOffset.FromUnixTimeSeconds(raw);
            }
            else
            {
                throw new UpdateSecurityException("更新清单 expires_at 字段类型非法（fail closed）");
            }
        }
        catch (JsonException ex)
        {
            throw new UpdateServiceException("更新清单不是合法 JSON：" + ex.Message, null, null, ex);
        }
        if (expires <= DateTimeOffset.UtcNow)
        {
            throw new UpdateSecurityException($"更新清单已过期（expires_at={expires:O}，拒绝重放）");
        }
    }

    private static string? GetHeader(HttpResponseMessage response, string name)
    {
        if (response.Headers.TryGetValues(name, out IEnumerable<string>? values))
        {
            return values.FirstOrDefault();
        }
        if (response.Content.Headers.TryGetValues(name, out IEnumerable<string>? contentValues))
        {
            return contentValues.FirstOrDefault();
        }
        return null;
    }

    public static UpdateManifest ParseManifest(string json, string currentVersion)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new UpdateServiceException("更新服务返回空响应");
        }
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new UpdateServiceException("更新清单不是合法 JSON：" + ex.Message, null, null, ex);
        }
        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new UpdateServiceException("更新清单格式错误");
            }
            if (root.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.Object && !root.TryGetProperty("version", out _))
            {
                root = data;
            }
            if (TryGetBool(root, "ok", out bool ok) && !ok)
            {
                string err = GetString(root, "error", "message") ?? "更新服务拒绝请求";
                throw new UpdateServiceException(err);
            }

            bool grayMiss = TryGetBool(root, "gray_miss", out bool gm) && gm;
            string? reason = GetString(root, "reason")?.Trim().ToLowerInvariant();
            string? status = GetString(root, "status")?.Trim().ToLowerInvariant();
            if (reason is "not_in_rollout" or "gray_miss")
            {
                grayMiss = true;
            }
            bool available;
            if (reason is "up_to_date" or "latest" or "no_release" or "not_in_rollout" or "gray_miss")
            {
                available = false;
            }
            else if (reason is "update_available" or "update" or "available")
            {
                available = true;
            }
            else if (status is "latest" or "up_to_date" or "uptodate" or "no_update" or "gray_miss")
            {
                available = false;
                if (status == "gray_miss")
                {
                    grayMiss = true;
                }
            }
            else if (status is "update" or "available" or "update_available")
            {
                available = true;
            }
            else if (TryGetBool(root, "update_available", out bool ua))
            {
                available = ua;
            }
            else
            {
                string? v = GetString(root, "latest_version", "version");
                available = !string.IsNullOrWhiteSpace(v) && UpdateVersionUtil.IsNewer(v, currentVersion);
            }

            // 服务端契约 schema v1：release 为嵌套对象；同时兼容扁平字段以便本地联调/旧桩。
            JsonElement release = default;
            bool hasRelease = root.TryGetProperty("release", out release) && release.ValueKind == JsonValueKind.Object;
            string version = (hasRelease ? GetString(release, "version") : null)
                ?? GetString(root, "latest_version", "version")
                ?? string.Empty;
            version = version.Trim().TrimStart('v', 'V');
            string notes = (hasRelease ? GetString(release, "notes", "release_notes", "changelog") : null)
                ?? GetString(root, "notes", "release_notes", "changelog")
                ?? string.Empty;
            string url = (hasRelease ? GetString(release, "download_url", "url") : null)
                ?? GetString(root, "download_url", "url")
                ?? string.Empty;
            string sha = (hasRelease ? GetString(release, "sha256", "sha256_hex") : null)
                ?? GetString(root, "sha256", "sha256_hex")
                ?? string.Empty;
            bool force = (TryGetBool(root, "force", out bool flatForce) && flatForce)
                || (TryGetBool(root, "mandatory", out bool mandatory) && mandatory)
                || (hasRelease && TryGetBool(release, "mandatory", out bool releaseMandatory) && releaseMandatory);
            string? publishedAt = (hasRelease ? GetString(release, "published_at") : null)
                ?? GetString(root, "published_at");
            string? releaseId = hasRelease ? GetString(release, "release_id") : null;

            var manifest = new UpdateManifest
            {
                Ok = true,
                GrayMiss = grayMiss,
                UpdateAvailable = available,
                Version = version,
                Notes = notes,
                Url = url,
                Sha256 = sha.Trim().ToLowerInvariant(),
                Force = force,
                MinCompatibleVersion = GetString(root, "min_compatible_version", "min_version")?.Trim().TrimStart('v', 'V'),
                Channel = GetString(root, "channel"),
                Platform = GetString(root, "platform"),
                PublishedAt = publishedAt,
                Message = GetString(root, "message"),
                Reason = reason ?? status,
                ForcedReason = GetString(root, "forced_reason"),
                ReleaseId = releaseId,
            };
            long? size = null;
            if (hasRelease && TryGetLong(release, "size_bytes", out long releaseSize))
            {
                size = releaseSize;
            }
            else if (TryGetLong(root, "size_bytes", out long flatSize) || TryGetLong(root, "size", out flatSize))
            {
                size = flatSize;
            }
            if (size is not null)
            {
                if (size.Value <= 0 || size.Value > 512L * 1024 * 1024)
                {
                    throw new UpdateServiceException("更新清单 size_bytes 超出允许范围（1..512MiB）");
                }
                manifest.SizeBytes = size;
            }
            if (manifest.Notes.Length > 16 * 1024)
            {
                throw new UpdateServiceException("更新清单 notes 超过 16 KiB 上限");
            }
            if (manifest.Url.Length > 2048)
            {
                throw new UpdateServiceException("更新清单 download_url 超过长度上限");
            }

            if (manifest.MinCompatibleVersion is not null && UpdateVersionUtil.IsValid(manifest.MinCompatibleVersion)
                && UpdateVersionUtil.Compare(currentVersion, manifest.MinCompatibleVersion) < 0)
            {
                manifest.Force = true;
                manifest.ForcedReason ??= "below_min_compatible";
            }

            if (manifest.UpdateAvailable)
            {
                if (string.IsNullOrWhiteSpace(manifest.Version) || !UpdateVersionUtil.IsValid(manifest.Version))
                {
                    throw new UpdateServiceException("更新清单缺少合法版本号");
                }
                // 防御：服务端声称有更新但版本不高于当前版本（或已回滚清单）时按已是最新处理。
                if (!UpdateVersionUtil.IsNewer(manifest.Version, currentVersion))
                {
                    manifest.UpdateAvailable = false;
                }
                else
                {
                    if (!Uri.TryCreate(manifest.Url, UriKind.Absolute, out Uri? downloadUri))
                    {
                        throw new UpdateServiceException("更新清单缺少合法下载地址");
                    }
                    RequireHttps(downloadUri, "更新包下载地址");
                    if (!IsSha256Hex(manifest.Sha256))
                    {
                        throw new UpdateServiceException("更新清单缺少合法 SHA-256");
                    }
                }
            }
            else if (string.IsNullOrEmpty(manifest.Version))
            {
                manifest.Version = currentVersion;
            }
            return manifest;
        }
    }

    /// <summary>下载更新包到目标路径并按 SHA-256 校验；校验失败删除临时文件并抛出 UpdateVerificationException，不触碰当前安装。</summary>
    public Task DownloadAsync(
        UpdateManifest manifest,
        string destinationPath,
        IProgress<double>? progress = null,
        CancellationToken ct = default) =>
        DownloadCoreAsync(manifest, destinationPath, progress, null, ct);

    /// <summary>带异步进度回调的下载（供下载阶段定时广播 session.updating downloading 进度）。</summary>
    public Task DownloadAsync(
        UpdateManifest manifest,
        string destinationPath,
        Func<double, CancellationToken, Task> progressAsync,
        CancellationToken ct = default) =>
        DownloadCoreAsync(manifest, destinationPath, null, progressAsync, ct);

    private async Task DownloadCoreAsync(
        UpdateManifest manifest,
        string destinationPath,
        IProgress<double>? progress,
        Func<double, CancellationToken, Task>? progressAsync,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!Uri.TryCreate(manifest.Url, UriKind.Absolute, out Uri? downloadUri))
        {
            throw new UpdateServiceException("更新包下载地址无效");
        }
        RequireHttps(downloadUri, "更新包下载地址");
        EnsureDownloadHostAllowed(downloadUri);
        if (!IsSha256Hex(manifest.Sha256))
        {
            throw new UpdateVerificationException("更新清单 SHA-256 格式错误");
        }
        string fullDestination = Path.GetFullPath(destinationPath);
        string partPath = fullDestination + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(fullDestination)!);
        TryDelete(partPath);
        long totalBytes = 0;
        async Task ReportAsync(double percent)
        {
            if (progressAsync is not null)
            {
                await progressAsync(percent, ct).ConfigureAwait(false);
            }
            else
            {
                progress?.Report(percent);
            }
        }
        using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        totalCts.CancelAfter(DownloadTotalTimeout);
        CancellationToken totalCt = totalCts.Token;
        try
        {
            await ReportAsync(0).ConfigureAwait(false);
            using HttpResponseMessage response = await SendGetWithRedirectsAsync(downloadUri, request =>
            {
                request.Headers.UserAgent.ParseAdd("P2PRemote-Updater/1.0");
            }, HttpCompletionOption.ResponseHeadersRead, totalCt, EnsureDownloadHostAllowed).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw BuildStatusException(response, "下载更新包");
            }
            long? contentLength = response.Content.Headers.ContentLength ?? manifest.SizeBytes;
            await using Stream input = await response.Content.ReadAsStreamAsync(totalCt).ConfigureAwait(false);
            await using (var output = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[81920];
                long lastReport = 0;
                double lastPercent = -1;
                while (true)
                {
                    int read;
                    using (var idleCts = CancellationTokenSource.CreateLinkedTokenSource(totalCt))
                    {
                        idleCts.CancelAfter(DownloadIdleTimeout);
                        try
                        {
                            read = await input.ReadAsync(buffer, idleCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !totalCt.IsCancellationRequested)
                        {
                            throw new TimeoutException($"读取更新包超时（{DownloadIdleTimeout.TotalSeconds:F0} 秒无数据）");
                        }
                    }
                    if (read <= 0)
                    {
                        break;
                    }
                    await output.WriteAsync(buffer.AsMemory(0, read), totalCt).ConfigureAwait(false);
                    hasher.AppendData(buffer, 0, read);
                    totalBytes += read;
                    if (totalBytes - lastReport >= 262144)
                    {
                        lastReport = totalBytes;
                        if (contentLength is > 0)
                        {
                            double percent = Math.Clamp(totalBytes * 100.0 / contentLength.Value, 0, 99.9);
                            if (percent - lastPercent >= 0.5)
                            {
                                lastPercent = percent;
                                await ReportAsync(percent).ConfigureAwait(false);
                            }
                        }
                    }
                }
                if (manifest.SizeBytes is > 0 && totalBytes != manifest.SizeBytes.Value)
                {
                    throw new UpdateVerificationException($"更新包大小不匹配（期望 {manifest.SizeBytes.Value}，实际 {totalBytes}）");
                }
                string actual = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                if (!string.Equals(actual, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new UpdateVerificationException($"更新包 SHA-256 校验失败（期望 {manifest.Sha256}，实际 {actual}）");
                }
                await output.FlushAsync(totalCt).ConfigureAwait(false);
            }
            File.Move(partPath, fullDestination, overwrite: true);
            await ReportAsync(100).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDelete(partPath);
            throw;
        }
        catch (OperationCanceledException ex)
        {
            TryDelete(partPath);
            throw new TimeoutException($"下载更新包超时（总时限 {DownloadTotalTimeout.TotalMinutes:F0} 分钟）", ex);
        }
        catch
        {
            TryDelete(partPath);
            throw;
        }
    }

    public static string ComputeFileSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    public static bool IsSha256Hex(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 64)
        {
            return false;
        }
        foreach (char c in value)
        {
            if (!Uri.IsHexDigit(c))
            {
                return false;
            }
        }
        return true;
    }

    private static void RequireHttps(Uri uri, string label)
    {
        if (!uri.IsAbsoluteUri)
        {
            throw new UpdateServiceException($"{label}必须为绝对 HTTPS 地址");
        }
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new UpdateServiceException($"{label}必须为 HTTPS（拒绝降级为 {uri.Scheme}）");
        }
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new UpdateServiceException($"{label}不允许携带用户信息");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static string? GetString(JsonElement element, params string[] names)
    {
        foreach (string name in names)
        {
            if (element.TryGetProperty(name, out JsonElement value))
            {
                return value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.Number => value.GetRawText(),
                    _ => null,
                };
            }
        }
        return null;
    }

    private static bool TryGetBool(JsonElement element, string name, out bool value)
    {
        value = false;
        if (!element.TryGetProperty(name, out JsonElement prop))
        {
            return false;
        }
        if (prop.ValueKind == JsonValueKind.True)
        {
            value = true;
            return true;
        }
        if (prop.ValueKind == JsonValueKind.False)
        {
            value = false;
            return true;
        }
        return false;
    }

    private static bool TryGetLong(JsonElement element, string name, out long value)
    {
        value = 0;
        if (!element.TryGetProperty(name, out JsonElement prop))
        {
            return false;
        }
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out value))
        {
            return true;
        }
        if (prop.ValueKind == JsonValueKind.String && long.TryParse(prop.GetString(), out value))
        {
            return true;
        }
        return false;
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}

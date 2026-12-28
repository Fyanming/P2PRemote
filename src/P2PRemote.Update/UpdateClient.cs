using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace P2PRemote.Update;

/// <summary>
/// 更新服务客户端：仅信任 HTTPS 清单与 HTTPS 下载地址，下载后必须通过 SHA-256 校验。
/// 请求上报匿名 install_id、渠道、平台、当前版本；灰度/强制/最低兼容版本由服务端判定。
/// </summary>
public sealed class UpdateClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Uri _baseUri;

    public UpdateClient(Uri baseUri, HttpClient? http = null)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        _baseUri = baseUri;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _ownsHttp = http is null;
    }

    public Uri BaseUri => _baseUri;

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
        Uri uri = BuildManifestUri(installId, channel, platform, currentVersion);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.UserAgent.ParseAdd($"P2PRemote/{currentVersion} ({platform}; {channel})");
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new UpdateServiceException($"无法连接更新服务：{ex.Message}", null, null, ex);
        }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                TimeSpan? retryAfter = response.Headers.RetryAfter?.Delta;
                if (retryAfter is null && response.Headers.RetryAfter?.Date is DateTimeOffset date)
                {
                    retryAfter = date - DateTimeOffset.UtcNow;
                }
                string message = response.StatusCode switch
                {
                    HttpStatusCode.NotFound => "更新服务未部署（404）",
                    HttpStatusCode.TooManyRequests => "更新检查过于频繁，请稍后重试",
                    _ => $"更新服务返回 HTTP {(int)response.StatusCode}",
                };
                throw new UpdateServiceException(message, response.StatusCode, retryAfter);
            }
            string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            UpdateManifest manifest = ParseManifest(json, currentVersion);
            manifest.Channel ??= channel;
            manifest.Platform ??= platform;
            return manifest;
        }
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
    public async Task DownloadAsync(
        UpdateManifest manifest,
        string destinationPath,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!Uri.TryCreate(manifest.Url, UriKind.Absolute, out Uri? downloadUri))
        {
            throw new UpdateServiceException("更新包下载地址无效");
        }
        RequireHttps(downloadUri, "更新包下载地址");
        if (!IsSha256Hex(manifest.Sha256))
        {
            throw new UpdateVerificationException("更新清单 SHA-256 格式错误");
        }
        string fullDestination = Path.GetFullPath(destinationPath);
        string partPath = fullDestination + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(fullDestination)!);
        TryDelete(partPath);
        long totalBytes = 0;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, downloadUri);
            request.Headers.UserAgent.ParseAdd("P2PRemote-Updater/1.0");
            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new UpdateServiceException($"下载更新包失败：HTTP {(int)response.StatusCode}", response.StatusCode);
            }
            long? contentLength = response.Content.Headers.ContentLength ?? manifest.SizeBytes;
            await using Stream input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (var output = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[81920];
                long lastReport = 0;
                double lastPercent = -1;
                while (true)
                {
                    int read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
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
                                progress?.Report(percent);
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
                await output.FlushAsync(ct).ConfigureAwait(false);
            }
            File.Move(partPath, fullDestination, overwrite: true);
            progress?.Report(100);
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

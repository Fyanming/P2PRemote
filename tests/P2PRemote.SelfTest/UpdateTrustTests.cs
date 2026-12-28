using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using P2PRemote.Update;

namespace P2PRemote.SelfTest;

/// <summary>
/// 信任方案自测：本地自签名 HTTPS 测试服务（自生成证书与 Ed25519 密钥），覆盖
/// SPKI 指纹匹配/不匹配（base64/hex）、清单签名正确/篡改/未知 key/多 key 轮换、expires_at 过期 fail closed。
/// </summary>
internal static class UpdateTrustTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private static readonly byte[] ServerSeed = Convert.FromHexString("9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60");
    private const string ServerKeyId = "p2p-test-key-1";

    private sealed class HttpReply
    {
        public required byte[] Body { get; init; }
        public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public int StatusCode { get; init; } = 200;
    }

    private sealed class SelfSignedHttpsUpdateServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly X509Certificate2 _certificate;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;

        public SelfSignedHttpsUpdateServer()
        {
            using ECDsa ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=127.0.0.1", ecdsa, HashAlgorithmName.SHA256);
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            san.AddDnsName("localhost");
            request.CertificateExtensions.Add(san.Build());
            using X509Certificate2 generated = request.CreateSelfSigned(
                DateTimeOffset.UtcNow.AddDays(-1),
                DateTimeOffset.UtcNow.AddDays(7));
            // Linux/Windows 统一：导出 PFX 再加载，确保 SslStream 可访问持久私钥
            byte[] pfx = generated.Export(X509ContentType.Pfx, string.Empty);
            _certificate = X509CertificateLoader.LoadPkcs12(
                pfx,
                null,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        public int Port { get; }
        public string BaseUrl => $"https://127.0.0.1:{Port}/";
        public string SpkiPinBase64 => Convert.ToBase64String(UpdateTrustConfig.ComputeSpkiSha256(_certificate));
        public string SpkiPinHex => UpdateTrustConfig.ComputeSpkiSha256Hex(_certificate);
        public Func<string, HttpReply>? Responder { get; set; }

        public static HttpReply SignedReply(
            string json,
            string keyId = ServerKeyId,
            byte[]? signedBytesOverride = null,
            bool includeSignature = true,
            bool includeKeyId = true,
            string? signatureOverride = null)
        {
            byte[] body = Encoding.UTF8.GetBytes(json);
            byte[] signedBytes = signedBytesOverride ?? body;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (includeSignature)
            {
                string signature = signatureOverride ?? Convert.ToBase64String(Ed25519.Sign(ServerSeed, signedBytes));
                headers["X-P2P-Signature"] = "ed25519:" + signature;
            }
            if (includeKeyId)
            {
                headers["X-P2P-Key-Id"] = keyId;
            }
            return new HttpReply { Body = body, Headers = headers };
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }
                _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                try
                {
                    await using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _certificate,
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    }, ct).ConfigureAwait(false);
                    var received = new List<byte>();
                    byte[] buffer = new byte[4096];
                    while (!ContainsHeaderEnd(received))
                    {
                        int read = await ssl.ReadAsync(buffer, ct).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            return;
                        }
                        for (int i = 0; i < read; i++)
                        {
                            received.Add(buffer[i]);
                        }
                        if (received.Count > 64 * 1024)
                        {
                            return;
                        }
                    }
                    string text = Encoding.ASCII.GetString(received.ToArray());
                    string firstLine = text.Split("\r\n")[0];
                    string[] parts = firstLine.Split(' ');
                    string target = parts.Length >= 2 ? parts[1] : "/";
                    HttpReply reply = Responder?.Invoke(target)
                        ?? throw new InvalidOperationException("测试服务未配置响应");
                    var head = new StringBuilder();
                    head.Append($"HTTP/1.1 {reply.StatusCode} {(reply.StatusCode == 200 ? "OK" : "Error")}\r\n");
                    head.Append("Content-Type: application/json; charset=utf-8\r\n");
                    head.Append($"Content-Length: {reply.Body.Length}\r\n");
                    head.Append("Connection: close\r\n");
                    foreach ((string key, string value) in reply.Headers)
                    {
                        head.Append($"{key}: {value}\r\n");
                    }
                    head.Append("\r\n");
                    byte[] headBytes = Encoding.ASCII.GetBytes(head.ToString());
                    await ssl.WriteAsync(headBytes, ct).ConfigureAwait(false);
                    await ssl.WriteAsync(reply.Body, ct).ConfigureAwait(false);
                    await ssl.FlushAsync(ct).ConfigureAwait(false);
                }
                catch
                {
                    // 指纹不匹配/握手失败等由客户端断言，服务端静默关闭连接
                }
            }
        }

        private static bool ContainsHeaderEnd(List<byte> data)
        {
            for (int i = 0; i + 3 < data.Count; i++)
            {
                if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                {
                    return true;
                }
            }
            return false;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                _cts.Cancel();
            }
            catch
            {
            }
            try
            {
                _listener.Stop();
            }
            catch
            {
            }
            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
            _cts.Dispose();
            _certificate.Dispose();
        }
    }

    private static string ManifestJson(string sha, string expiresAt, string notes = "信任方案自测") =>
        """
        {"ok":true,"schema_version":1,"channel":"stable","platform":"win-x64",
         "current_version":"0.2.4","latest_version":"0.3.0","min_compatible_version":"0.2.0",
         "update_available":true,"mandatory":false,"forced_reason":null,"reason":"update_available",
         "expires_at":"__EXPIRES__",
         "release":{"release_id":"win-x64-stable-0.3.0","version":"0.3.0",
           "published_at":"2026-12-28T10:00:00Z",
           "download_url":"https://github.com/Fyanming/P2PRemote/releases/download/v0.3.0/P2PRemote.App-0.3.0-win-x64.exe",
           "size_bytes":1024,"sha256":"__SHA__","notes":"__NOTES__","mandatory":false}}
        """
        .Replace("__EXPIRES__", expiresAt)
        .Replace("__SHA__", sha)
        .Replace("__NOTES__", notes);

    private static UpdateTrustConfig TrustFor(SelfSignedHttpsUpdateServer server, string pin, params string[] keyIds)
    {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        string publicKey = Convert.ToBase64String(Ed25519.GetPublicKey(ServerSeed));
        foreach (string keyId in keyIds.Length == 0 ? new[] { ServerKeyId } : keyIds)
        {
            keys[keyId] = publicKey;
        }
        return new UpdateTrustConfig
        {
            ManifestBaseUri = new Uri(server.BaseUrl),
            SpkiSha256Pins = new[] { pin },
            Ed25519PublicKeys = keys,
            // 测试清单下载地址指向 github.com（仅测试配置放行；生产默认仅允许清单基址主机）
            AllowedDownloadHosts = new[] { "github.com" },
        };
    }

    public static async Task TestTlsPinningSelfSignedHttps()
    {
        const string sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        byte[] signedBytes = Encoding.UTF8.GetBytes(ManifestJson(sha, DateTimeOffset.UtcNow.AddMinutes(10).ToString("O")));
        var server = new SelfSignedHttpsUpdateServer
        {
            Responder = _ => SelfSignedHttpsUpdateServer.SignedReply(Encoding.UTF8.GetString(signedBytes)),
        };
        await using (server)
        {
            // base64 指纹匹配
            using (var client = new UpdateClient(TrustFor(server, server.SpkiPinBase64)))
            {
                UpdateManifest manifest = await client.FetchManifestAsync("install-1", "stable", "win-x64", "0.2.4");
                Assert(manifest.UpdateAvailable && manifest.Version == "0.3.0", "SPKI base64 指纹匹配时清单获取失败");
            }

            // hex 指纹（含冒号/大写）统一归一化后匹配
            string hexColon = string.Join(":", Enumerable.Range(0, server.SpkiPinHex.Length / 2)
                .Select(i => server.SpkiPinHex.Substring(i * 2, 2).ToUpperInvariant()));
            Assert(UpdateTrustConfig.TryDecodeSpkiPin(server.SpkiPinBase64, out byte[] pinBase64), "base64 SPKI 指纹解析失败");
            Assert(UpdateTrustConfig.TryDecodeSpkiPin(hexColon, out byte[] pinHex), "hex SPKI 指纹解析失败");
            Assert(pinBase64.SequenceEqual(pinHex), "base64/hex SPKI 指纹归一化不一致");
            using (var client = new UpdateClient(TrustFor(server, hexColon)))
            {
                UpdateManifest manifest = await client.FetchManifestAsync("install-2", "stable", "win-x64", "0.2.4");
                Assert(manifest.UpdateAvailable, "SPKI hex 指纹匹配时清单获取失败");
            }

            // 指纹不匹配必须失败（仅对配置的清单主生效，不放宽 TLS）
            bool mismatchRejected = false;
            try
            {
                using var client = new UpdateClient(TrustFor(server, Convert.ToBase64String(new byte[32])));
                await client.FetchManifestAsync("install-3", "stable", "win-x64", "0.2.4");
            }
            catch (Exception ex)
            {
                mismatchRejected = ex is UpdateServiceException or UpdateSecurityException or HttpRequestException
                    || !string.IsNullOrEmpty(ex.Message);
            }
            Assert(mismatchRejected, "SPKI 指纹不匹配未被拒绝");

            // 另一张自签名证书的指纹同样必须失败
            await using var otherServer = new SelfSignedHttpsUpdateServer();
            bool otherCertRejected = false;
            try
            {
                using var client = new UpdateClient(TrustFor(server, otherServer.SpkiPinBase64));
                await client.FetchManifestAsync("install-4", "stable", "win-x64", "0.2.4");
            }
            catch (Exception)
            {
                otherCertRejected = true;
            }
            Assert(otherCertRejected, "其他证书 SPKI 指纹未被拒绝");

            // 发布默认信任配置必须内置真实且可解析的值（占位值应可识别）；测试用占位配置仍须 fail closed
            Assert(!UpdateTrustConfig.Default.HasPlaceholderValues(), "默认信任配置不应仍是占位值");
            Assert(UpdateTrustConfig.Default.SpkiSha256Pins.Any(pin => UpdateTrustConfig.TryDecodeSpkiPin(pin, out _)),
                "默认内置 SPKI 指纹无法解析");
            Assert(UpdateTrustConfig.Default.Ed25519PublicKeys.Count > 0
                && UpdateTrustConfig.Default.Ed25519PublicKeys.All(kv => UpdateTrustConfig.TryDecodeEd25519PublicKey(kv.Value, out _)),
                "默认内置 Ed25519 公钥无法解析");
            var placeholderTrust = new UpdateTrustConfig
            {
                ManifestBaseUri = new Uri(server.BaseUrl),
                SpkiSha256Pins = new[] { "REPLACE_WITH_ACTUAL_SPKI_SHA256_BASE64" },
                Ed25519PublicKeys = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["REPLACE_WITH_ACTUAL_KEY_ID"] = "REPLACE_WITH_ACTUAL_ED25519_PUBLIC_KEY_BASE64",
                },
            };
            Assert(placeholderTrust.HasPlaceholderValues(), "占位信任配置应可识别");
            bool placeholderRejected = false;
            try
            {
                using var client = new UpdateClient(placeholderTrust);
                await client.FetchManifestAsync("install-5", "stable", "win-x64", "0.2.4");
            }
            catch (UpdateSecurityException ex)
            {
                placeholderRejected = ex.Message.Contains("未内置", StringComparison.Ordinal);
            }
            Assert(placeholderRejected, "占位信任配置未 fail closed");
        }
    }

    public static async Task TestManifestSignatureAndExpiry()
    {
        const string sha = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        string expires = DateTimeOffset.UtcNow.AddMinutes(10).ToString("O");
        string json = ManifestJson(sha, expires);
        byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
        var server = new SelfSignedHttpsUpdateServer();
        server.Responder = _ => SelfSignedHttpsUpdateServer.SignedReply(json);
        await using (server)
        {
            var goodTrust = TrustFor(server, server.SpkiPinBase64);

            // 1) 签名正确（含非规范化 JSON 空白，证明按原样响应体字节验签）
            string spacedJson = "{\n  \"ok\": true,\n  \"expires_at\": \"" + DateTimeOffset.UtcNow.AddMinutes(10).ToString("O") + "\",\n  \"update_available\": false,\n  \"reason\": \"up_to_date\",\n  \"latest_version\": \"0.2.4\",\n  \"release\": null\n}";
            server.Responder = _ => SelfSignedHttpsUpdateServer.SignedReply(spacedJson);
            using (var client = new UpdateClient(goodTrust))
            {
                UpdateManifest latest = await client.FetchManifestAsync("iid-sig", "stable", "win-x64", "0.2.4");
                Assert(!latest.UpdateAvailable && latest.Version == "0.2.4", "原始字节验签的正确签名清单解析失败");
            }

            // 2) 响应体被篡改（签名针对原响应体）→ fail closed
            server.Responder = _ => SelfSignedHttpsUpdateServer.SignedReply(
                json.Replace("信任方案自测", "信任方案被篡改", StringComparison.Ordinal),
                signedBytesOverride: jsonBytes);
            using (var client = new UpdateClient(goodTrust))
            {
                bool tamperedRejected = false;
                try
                {
                    await client.FetchManifestAsync("iid-tamper", "stable", "win-x64", "0.2.4");
                }
                catch (UpdateSecurityException ex)
                {
                    tamperedRejected = ex.Message.Contains("签名", StringComparison.Ordinal);
                }
                Assert(tamperedRejected, "篡改响应体未触发签名校验失败");
            }

            // 3) 签名值被篡改 → fail closed
            byte[] badSig = Ed25519.Sign(ServerSeed, jsonBytes);
            badSig[0] ^= 0x01;
            server.Responder = _ => SelfSignedHttpsUpdateServer.SignedReply(
                json,
                signatureOverride: Convert.ToBase64String(badSig));
            using (var client = new UpdateClient(goodTrust))
            {
                bool badSigRejected = false;
                try
                {
                    await client.FetchManifestAsync("iid-badsig", "stable", "win-x64", "0.2.4");
                }
                catch (UpdateSecurityException ex)
                {
                    badSigRejected = ex.Message.Contains("签名", StringComparison.Ordinal);
                }
                Assert(badSigRejected, "篡改签名未触发校验失败");
            }

            // 4) 未知 key_id → fail closed
            server.Responder = _ => SelfSignedHttpsUpdateServer.SignedReply(json, keyId: "unknown-key");
            using (var client = new UpdateClient(goodTrust))
            {
                bool unknownKeyRejected = false;
                try
                {
                    await client.FetchManifestAsync("iid-unknown", "stable", "win-x64", "0.2.4");
                }
                catch (UpdateSecurityException ex)
                {
                    unknownKeyRejected = ex.Message.Contains("key_id", StringComparison.Ordinal);
                }
                Assert(unknownKeyRejected, "未知 key_id 未 fail closed");
            }

            // 5) 缺少签名头 / 非法内置公钥 → fail closed
            server.Responder = _ => SelfSignedHttpsUpdateServer.SignedReply(json, includeSignature: false);
            using (var client = new UpdateClient(goodTrust))
            {
                bool missingSigRejected = false;
                try
                {
                    await client.FetchManifestAsync("iid-nosig", "stable", "win-x64", "0.2.4");
                }
                catch (UpdateSecurityException ex)
                {
                    missingSigRejected = ex.Message.Contains("X-P2P-Signature", StringComparison.Ordinal);
                }
                Assert(missingSigRejected, "缺少签名头未 fail closed");
            }
            var badKeyTrust = new UpdateTrustConfig
            {
                ManifestBaseUri = new Uri(server.BaseUrl),
                SpkiSha256Pins = new[] { server.SpkiPinBase64 },
                Ed25519PublicKeys = new Dictionary<string, string>(StringComparer.Ordinal) { [ServerKeyId] = "not-a-valid-key" },
            };
            server.Responder = _ => SelfSignedHttpsUpdateServer.SignedReply(json);
            using (var client = new UpdateClient(badKeyTrust))
            {
                bool badKeyRejected = false;
                try
                {
                    await client.FetchManifestAsync("iid-badkey", "stable", "win-x64", "0.2.4");
                }
                catch (UpdateSecurityException ex)
                {
                    badKeyRejected = ex.Message.Contains("公钥", StringComparison.Ordinal);
                }
                Assert(badKeyRejected, "非法内置公钥未 fail closed");
            }

            // 6) 多把公钥轮换：旧 key + 新 key 同时存在，新 key 签名成功
            string oldPublicKey = Convert.ToBase64String(Ed25519.GetPublicKey(RandomNumberGenerator.GetBytes(32)));
            var rotationTrust = new UpdateTrustConfig
            {
                ManifestBaseUri = new Uri(server.BaseUrl),
                SpkiSha256Pins = new[] { server.SpkiPinBase64 },
                Ed25519PublicKeys = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["old-key"] = oldPublicKey,
                    [ServerKeyId] = Convert.ToBase64String(Ed25519.GetPublicKey(ServerSeed)),
                },
                AllowedDownloadHosts = new[] { "github.com" },
            };
            using (var client = new UpdateClient(rotationTrust))
            {
                UpdateManifest manifest = await client.FetchManifestAsync("iid-rotate", "stable", "win-x64", "0.2.4");
                Assert(manifest.UpdateAvailable && manifest.Version == "0.3.0", "多公钥轮换场景验签失败");
            }

            // 7) expires_at 过期 → 拒绝重放 fail closed
            string expiredJson = ManifestJson(sha, DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"));
            server.Responder = _ => SelfSignedHttpsUpdateServer.SignedReply(expiredJson);
            using (var client = new UpdateClient(goodTrust))
            {
                bool expiredRejected = false;
                try
                {
                    await client.FetchManifestAsync("iid-expired", "stable", "win-x64", "0.2.4");
                }
                catch (UpdateSecurityException ex)
                {
                    expiredRejected = ex.Message.Contains("过期", StringComparison.Ordinal);
                }
                Assert(expiredRejected, "过期清单未 fail closed");
            }

            // 8) 缺少 expires_at → fail closed
            string noExpiryJson = """{"ok":true,"update_available":false,"reason":"up_to_date","latest_version":"0.2.4","release":null}""";
            server.Responder = _ => SelfSignedHttpsUpdateServer.SignedReply(noExpiryJson);
            using (var client = new UpdateClient(goodTrust))
            {
                bool missingExpiryRejected = false;
                try
                {
                    await client.FetchManifestAsync("iid-noexp", "stable", "win-x64", "0.2.4");
                }
                catch (UpdateSecurityException ex)
                {
                    missingExpiryRejected = ex.Message.Contains("expires_at", StringComparison.Ordinal);
                }
                Assert(missingExpiryRejected, "缺少 expires_at 未 fail closed");
            }
        }
    }
}

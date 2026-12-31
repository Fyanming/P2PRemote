using System.Text;
using System.Text.Json;
using P2PRemote.App.Models;
using P2PRemote.App.Services;

namespace P2PRemote.SelfTest;

/// <summary>客户端 UI 支撑组件（跨平台可测部分）：组合键模型、设备本地持久化、扩展 API 客户端。</summary>
internal static class UiSupportTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    public static Task TestShortcutGesture()
    {
        var g = ShortcutGesture.Parse("ctrl+alt+f");
        Assert(g.Ctrl && g.Alt && !g.Shift && !g.Win, "Ctrl+Alt+F 解析修饰键错误");
        Assert(g.Serialize() == "Ctrl+Alt+F", "序列化应规范化键名: " + g.Serialize());
        Assert(g.IsValid, "含 Ctrl 修饰的组合键应有效");

        var g2 = ShortcutGesture.Parse("Ctrl+Alt+Right");
        Assert(g2.Display == "Ctrl+Alt+Right", "方向键名应保留: " + g2.Display);
        Assert(!ShortcutGesture.Parse("F").IsValid, "无修饰键的组合键应无效");
        Assert(!ShortcutGesture.Parse("Shift+F").IsValid, "仅 Shift 应视为无效（避免拦截输入）");
        Assert(ReferenceEquals(ShortcutGesture.Parse(""), ShortcutGesture.Empty), "空串应解析为 Empty");

        var map = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["全屏 / 退出全屏"] = "Ctrl+Alt+F",
            ["静音 / 取消静音"] = "Ctrl+Alt+M",
        };
        Assert(ShortcutGesture.FindConflict("Ctrl+Alt+M", map, "切换显示屏") == "静音 / 取消静音", "应检测到冲突动作");
        Assert(ShortcutGesture.FindConflict("ctrl+alt+m", map, "切换显示屏") == "静音 / 取消静音", "冲突检测应忽略大小写");
        Assert(ShortcutGesture.FindConflict("Ctrl+Alt+M", map, "静音 / 取消静音") is null, "自身动作不算冲突");
        Assert(ShortcutGesture.FindConflict("Ctrl+Alt+X", map, "切换显示屏") is null, "无冲突手势应返回 null");

        Assert(ShortcutGesture.Parse("Ctrl+Alt+→").Display == "Ctrl+Alt+→", "箭头键显示名保留");
        Assert(ShortcutGesture.NormalizeKeyName("f") == "F", "单字母键名应大写");
        return Task.CompletedTask;
    }

    public static Task TestDeviceLocalStore()
    {
        string dir = Path.Combine(Path.GetTempPath(), "p2p-local-store-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new DeviceLocalStore(dir);
            Assert(store.GetName("111111111").Length == 0, "初始名称应为空");
            Assert(!store.IsFavorite("111111111"), "初始收藏应为否");

            store.SetName("111111111", "办公机");
            store.SetFavorite("111111111", true);
            store.SetFavorite("222222222", true);
            store.SetFavorite("222222222", false);
            store.AppendHistory("111111111", "connect", 1767168000000L);
            store.AppendHistory("222222222", "assist-connect", 1767168060000L);
            store.SetHidden("333333333", true);

            // 重新加载：数据应从 devices.json 恢复
            var reloaded = new DeviceLocalStore(dir);
            Assert(reloaded.GetName("111111111") == "办公机", "名称应持久化");
            Assert(reloaded.IsFavorite("111111111"), "收藏应持久化");
            Assert(!reloaded.IsFavorite("222222222"), "取消收藏应生效");
            Assert(reloaded.IsHidden("333333333"), "本地隐藏应持久化");
            var history = reloaded.GetHistory();
            Assert(history.Count == 2, "历史应持久化 2 条");
            Assert(history[0].DeviceId == "222222222", "历史应按时间倒序");
            Assert(history[0].Action == "assist-connect", "历史动作应保留");
            Assert(File.Exists(reloaded.FilePath), "devices.json 应存在");

            reloaded.SetName("111111111", "");
            Assert(reloaded.GetName("111111111").Length == 0, "空名称应删除条目");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
        return Task.CompletedTask;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public string? LastPath;
        public string? LastMethod;
        public string? LastAuth;
        public string? LastBody;
        public Func<HttpRequestMessage, HttpResponseMessage> Respond = _ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json"),
            };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastPath = request.RequestUri?.PathAndQuery;
            LastMethod = request.Method.Method;
            LastAuth = request.Headers.Authorization?.ToString();
            LastBody = request.Content is null ? null : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            return Task.FromResult(Respond(request));
        }
    }

    public static async Task TestApiClient()
    {
        var handler = new StubHandler();
        var api = new ApiClient("http://stub.local/", handler);

        // 鉴权头：Bearer token
        var rename = await api.RenameDeviceAsync("tok123", "123456789", "办公机");
        Assert(rename.Ok, "rename 应成功");
        Assert(handler.LastAuth == "Bearer tok123", "应携带 Bearer token: " + handler.LastAuth);
        Assert(handler.LastPath == "/api/device/123456789/rename", "rename 路径错误: " + handler.LastPath);
        Assert(handler.LastBody is not null && handler.LastBody.Contains("\"name\"", StringComparison.Ordinal)
               && (handler.LastBody.Contains("办公机", StringComparison.Ordinal) || handler.LastBody.Contains("\\u", StringComparison.Ordinal)),
               "rename 应携带 name 字段");

        var remove = await api.RemoveDeviceAsync("tok123", "123456789");
        Assert(remove.Ok && handler.LastPath == "/api/device/123456789/remove", "remove 路径错误");

        var fav = await api.SetFavoriteAsync("tok123", "123456789", true);
        Assert(fav.Ok && handler.LastPath == "/api/device/123456789/favorite", "favorite 路径错误");
        Assert(handler.LastBody is not null && handler.LastBody.Contains("\"on\":true", StringComparison.Ordinal), "favorite 应携带 on 字段");

        // 收藏列表解析（服务端契约：{ok, devices:[{device_id,name,created,has_wallpaper}]}）
        handler.Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("{\"ok\":true,\"devices\":[{\"device_id\":\"123456789\",\"name\":\"办公机\",\"created\":0,\"has_wallpaper\":false},{\"device_id\":\"987654321\",\"name\":\"\",\"created\":0,\"has_wallpaper\":false}]}", Encoding.UTF8, "application/json"),
        };
        var favorites = await api.GetFavoritesAsync("tok123");
        Assert(favorites.Ok && favorites.DeviceIds.Count == 2 && favorites.DeviceIds[0] == "123456789", "favorites 解析错误");

        // 历史与通知解析（服务端契约：history items 为 {device_id,action,ts}）
        handler.Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"ok\":true,\"items\":[{\"device_id\":\"123456789\",\"action\":\"connect\",\"ts\":1767168000000}],\"total\":1}",
                Encoding.UTF8, "application/json"),
        };
        var history = await api.GetHistoryAsync("tok123");
        Assert(history.Ok && history.Items.Count == 1 && history.Items[0].DeviceId == "123456789"
               && history.Items[0].TimestampUnixMs == 1767168000000L, "history 解析错误");

        handler.Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"ok\":true,\"items\":[{\"id\":\"n1\",\"title\":\"维护公告\",\"body\":\"今晚升级\",\"ts\":1767168000000,\"read\":false}]}",
                Encoding.UTF8, "application/json"),
        };
        var notifications = await api.GetNotificationsAsync("tok123");
        Assert(notifications.Ok && notifications.Items.Count == 1
               && notifications.Items[0].Id == "n1" && !notifications.Items[0].Read, "notifications 解析错误");
        Assert(handler.LastPath == "/api/notifications", "notifications 路径错误");

        var markRead = await api.MarkNotificationsReadAsync("tok123", new[] { "n1", "n2" });
        Assert(markRead.Ok && handler.LastPath == "/api/notifications/read", "notifications/read 路径错误");
        Assert(handler.LastBody is not null && handler.LastBody.Contains("n1", StringComparison.Ordinal), "notifications/read 应携带 ids");

        // 找回密码两步
        handler.Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("{\"ok\":true,\"resetTokenSent\":true}", Encoding.UTF8, "application/json"),
        };
        var reset = await api.PasswordResetRequestAsync("laofei");
        Assert(reset.Ok && reset.ResetTokenSent && handler.LastPath == "/api/account/password-reset-request", "password-reset-request 错误");
        Assert(handler.LastBody is not null && handler.LastBody.Contains("laofei", StringComparison.Ordinal), "password-reset-request 应携带 account");

        handler.Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("{\"ok\":false,\"error\":\"token 无效\"}", Encoding.UTF8, "application/json"),
        };
        var confirm = await api.PasswordResetConfirmAsync("laofei", "bad-token", "NewPass#1");
        Assert(!confirm.Ok && !confirm.Offline && confirm.Error == "token 无效", "password-reset-confirm 错误处理");
        Assert(handler.LastPath == "/api/account/password-reset-confirm", "password-reset-confirm 路径错误");
        Assert(handler.LastBody is not null && handler.LastBody.Contains("newPassword", StringComparison.Ordinal), "confirm 应携带 newPassword");

        // 服务端不可达 → Offline 标记（供调用方降级本地持久化）
        var offlineApi = new ApiClient("http://127.0.0.1:1/");
        var offline = await offlineApi.RenameDeviceAsync("tok", "123456789", "x");
        Assert(!offline.Ok && offline.Offline, "连接失败应标记 Offline");

        // 非 2xx 且无 error 字段 → 默认错误信息
        handler.Respond = _ => new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("boom", Encoding.UTF8, "text/plain"),
        };
        var failed = await api.RemoveDeviceAsync("tok123", "1");
        Assert(!failed.Ok && failed.Error is not null && failed.Error.Contains("500", StringComparison.Ordinal), "非 JSON 错误应给出 HTTP 状态信息");
    }
}

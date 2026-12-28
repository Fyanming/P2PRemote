using System.Net;
using System.Net.Sockets;
using System.Text;
using P2PRemote.Session.Input;
using P2PRemote.Transport;

namespace P2PRemote.SelfTest;

/// <summary>输入事件协议 / 信道 2 / 控制端闸门与合并限速 / 被控端注入会话自测（跨平台）。</summary>
internal static class InputTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    private sealed class ArqPair : IAsyncDisposable
    {
        public required ArqConnection A;
        public required ArqConnection B;

        public static async Task<ArqPair> CreateAsync()
        {
            var linkA = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0));
            var linkB = new UdpDatagramLink(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)linkA.LocalEndPoint!);
            Task<ArqConnection> acceptTask = ArqConnection.AcceptAsync(linkA);
            ArqConnection a = await ArqConnection.ConnectAsync(linkB);
            ArqConnection b = await acceptTask;
            return new ArqPair { A = a, B = b };
        }

        public async ValueTask DisposeAsync()
        {
            try { await A.DisposeAsync(); } catch { }
            try { await B.DisposeAsync(); } catch { }
        }
    }

    private sealed class RecordingInjector : IInputInjector
    {
        public bool Available { get; set; } = true;
        public string? UnavailableReason => Available ? null : "测试不可用";
        public bool IsAvailable => Available;
        public string Name => "RecordingInjector";
        public List<InputEvent> Events { get; } = new();

        public bool TryInject(in InputEvent inputEvent, out string? error)
        {
            if (!Available)
            {
                error = "不可用";
                return false;
            }
            Events.Add(inputEvent);
            error = null;
            return true;
        }

        public void Dispose()
        {
        }
    }

    public static Task TestInputEventValidation()
    {
        // 往返序列化：所有事件类型
        InputEvent[] samples =
        {
            InputEvent.MouseMove(1234, 56789),
            InputEvent.MouseButtonEvent(MouseButton.Left, down: true, 100, 200),
            InputEvent.MouseButtonEvent(MouseButton.X2, down: false, 65535, 0),
            InputEvent.MouseWheelEvent(-240, 32768, 32768),
            InputEvent.KeyEvent(down: true, virtualKey: 0x41, scanCode: 0x1E),
            InputEvent.KeyEvent(down: false, virtualKey: 0xA3, scanCode: 0x1D, extended: true),
        };
        foreach (InputEvent sample in samples)
        {
            byte[] bytes = sample.Serialize();
            Assert(bytes.Length == InputEvent.WireSize, $"序列化长度应为 {InputEvent.WireSize}");
            InputEvent round = InputEvent.Deserialize(bytes);
            Assert(round == sample, $"输入事件往返不一致: {sample} -> {round}");
        }

        // 键值打包：低 16 位扫描码、高 16 位虚拟键码
        InputEvent key = InputEvent.KeyEvent(true, 0xA3, 0x1D, extended: true);
        Assert(key.ScanCode16 == 0x1D, "扫描码解析错误");
        Assert(key.VirtualKey == 0xA3, "虚拟键码解析错误");
        Assert(key.IsExtendedKey, "扩展键标志丢失");
        Assert(InputEvent.PackKey(0x1D, 0xA3) == key.ScanCode, "PackKey 与 KeyEvent 不一致");

        // 消息边界/字段校验
        Assert(!InputEvent.TryDeserialize(Array.Empty<byte>(), out _, out _), "空消息应拒绝");
        byte[] valid = InputEvent.MouseMove(1, 2).Serialize();
        Assert(!InputEvent.TryDeserialize(valid.AsSpan(0, 19), out _, out _), "19 字节应拒绝");
        byte[] tooLong = new byte[21];
        valid.CopyTo(tooLong, 0);
        Assert(!InputEvent.TryDeserialize(tooLong, out _, out _), "21 字节应拒绝");

        byte[] badType = (byte[])valid.Clone();
        badType[0] = 0;
        Assert(!InputEvent.TryDeserialize(badType, out _, out _), "非法类型 0 应拒绝");
        badType[0] = 6;
        Assert(!InputEvent.TryDeserialize(badType, out _, out _), "非法类型 6 应拒绝");

        byte[] badButton = InputEvent.MouseButtonEvent(MouseButton.Left, true, 1, 2).Serialize();
        badButton[1] = 0;
        Assert(!InputEvent.TryDeserialize(badButton, out _, out _), "非法按键 0 应拒绝");
        badButton[1] = 6;
        Assert(!InputEvent.TryDeserialize(badButton, out _, out _), "非法按键 6 应拒绝");

        byte[] badCoord = valid.ToArray();
        BitConverter.GetBytes(65536).CopyTo(badCoord, 4);
        Assert(!InputEvent.TryDeserialize(badCoord, out _, out _), "坐标 65536 应拒绝");
        BitConverter.GetBytes(-1).CopyTo(badCoord, 4);
        Assert(!InputEvent.TryDeserialize(badCoord, out _, out _), "坐标 -1 应拒绝");

        byte[] zeroWheel = InputEvent.MouseWheelEvent(120, 1, 2).Serialize();
        BitConverter.GetBytes(0).CopyTo(zeroWheel, 12);
        Assert(!InputEvent.TryDeserialize(zeroWheel, out _, out _), "滚轮 0 应拒绝");
        BitConverter.GetBytes(InputEvent.MaxWheelDelta + 1).CopyTo(zeroWheel, 12);
        Assert(!InputEvent.TryDeserialize(zeroWheel, out _, out _), "滚轮超限应拒绝");

        byte[] emptyKey = InputEvent.KeyEvent(true, 0x41, 0x1E).Serialize();
        BitConverter.GetBytes(0u).CopyTo(emptyKey, 16);
        Assert(!InputEvent.TryDeserialize(emptyKey, out _, out _), "空键盘事件应拒绝");

        byte[] badFlags = valid.ToArray();
        badFlags[2] = 0x80;
        Assert(!InputEvent.TryDeserialize(badFlags, out _, out _), "未知标志位应拒绝");

        bool threw = false;
        try
        {
            _ = new InputEvent { Type = InputEventType.MouseMove, X = 70000 }.Serialize();
        }
        catch (ArgumentException)
        {
            threw = true;
        }
        Assert(threw, "非法事件 Serialize 应抛出 ArgumentException");
        return Task.CompletedTask;
    }

    public static async Task TestInputChannelEndToEnd()
    {
        await using ArqPair pair = await ArqPair.CreateAsync();
        var sender = new InputChannel(pair.A);
        var receiver = new InputChannel(pair.B);

        InputEvent[] events =
        {
            InputEvent.MouseMove(100, 200),
            InputEvent.MouseButtonEvent(MouseButton.Right, true, 100, 200),
            InputEvent.MouseWheelEvent(120, 100, 200),
            InputEvent.KeyEvent(true, 0x41, 0x1E),
            InputEvent.KeyEvent(false, 0x41, 0x1E),
            InputEvent.MouseButtonEvent(MouseButton.Right, false, 100, 200),
        };
        foreach (InputEvent ev in events)
        {
            await sender.SendAsync(ev);
        }
        for (int i = 0; i < events.Length; i++)
        {
            InputEvent? received = await ReceiveAsync(receiver, 3000);
            Assert(received is not null, $"第 {i} 条输入事件未收到");
            Assert(received!.Value == events[i], $"第 {i} 条输入事件内容不一致");
        }

        // 非法消息边界：19 字节 / 21 字节 / 非法类型都应抛 InvalidDataException，且不破坏后续合法事件。
        await pair.A.SendMessageAsync(MuxChannelIds.Input, new byte[19]);
        await ExpectInvalidAsync(receiver, "19 字节消息未拒绝");
        await pair.A.SendMessageAsync(MuxChannelIds.Input, new byte[21]);
        await ExpectInvalidAsync(receiver, "21 字节消息未拒绝");
        byte[] badType = InputEvent.MouseMove(1, 1).Serialize();
        badType[0] = 99;
        await pair.A.SendMessageAsync(MuxChannelIds.Input, badType);
        await ExpectInvalidAsync(receiver, "非法类型消息未拒绝");

        InputEvent valid = InputEvent.MouseMove(54321, 12345);
        await sender.SendAsync(valid);
        InputEvent? afterBad = await ReceiveAsync(receiver, 3000);
        Assert(afterBad is not null && afterBad.Value == valid, "非法消息后合法事件未正确恢复");
    }

    public static async Task TestInputSenderCoalescing()
    {
        await using ArqPair pair = await ArqPair.CreateAsync();
        var channel = new InputChannel(pair.A);
        var sender = new InputSender(channel, moveIntervalMs: 10);
        using var cts = new CancellationTokenSource();
        Task runTask = Task.Run(() => sender.RunAsync(cts.Token));
        try
        {
            const int moves = 100;
            for (int i = 0; i < moves; i++)
            {
                sender.Post(InputEvent.MouseMove(i * 500, i * 300));
            }
            sender.Post(InputEvent.MouseButtonEvent(MouseButton.Left, true, 49500, 29700));
            sender.Post(InputEvent.MouseButtonEvent(MouseButton.Left, false, 49500, 29700));
            Assert(await sender.WaitForIdleAsync(TimeSpan.FromSeconds(2)), "发送队列未在超时内清空");

            var receiver = new InputChannel(pair.B);
            var received = new List<InputEvent>();
            using var readCts = new CancellationTokenSource(3000);
            while (true)
            {
                InputEvent? ev = await receiver.ReceiveAsync(readCts.Token);
                Assert(ev is not null, "接收通道提前关闭");
                received.Add(ev!.Value);
                if (ev.Value.Type == InputEventType.MouseButton && !ev.Value.IsButtonDown)
                {
                    break;
                }
            }

            var receivedMoves = received.Where(e => e.Type == InputEventType.MouseMove).ToList();
            Assert(receivedMoves.Count is > 0 and < moves, $"移动事件未合并: {receivedMoves.Count}/{moves}");
            Assert(receivedMoves[^1].X == 49500 && receivedMoves[^1].Y == 29700, "合并后最终位置不是最新移动");
            int lastMoveIndex = received.FindLastIndex(e => e.Type == InputEventType.MouseMove);
            int firstButtonIndex = received.FindIndex(e => e.Type == InputEventType.MouseButton);
            Assert(firstButtonIndex > lastMoveIndex, "按键事件应先于/错序于移动事件");
            Assert(sender.Posted == moves + 2, $"Posted 计数错误: {sender.Posted}");
            Assert(sender.Coalesced > 0, "Coalesced 计数应大于 0");
            Assert(sender.Sent == received.Count, $"Sent 计数 {sender.Sent} 与接收 {received.Count} 不一致");
            Assert(sender.Dropped == 0, "不应丢弃事件");
        }
        finally
        {
            cts.Cancel();
            try { await runTask; } catch { }
        }
    }

    public static async Task TestInputControllerGateAndRelease()
    {
        await using ArqPair pair = await ArqPair.CreateAsync();
        var receiver = new InputChannel(pair.B);
        var controller = new InputController(pair.A, moveIntervalMs: 5);
        using var cts = new CancellationTokenSource();
        Task runTask = Task.Run(() => controller.RunAsync(cts.Token));
        try
        {
            // 初始未启用：事件被闸门丢弃
            controller.SetEnabled(false);
            controller.SendKey(true, 0x41, 0x1E, false);
            controller.SendMouseMove(100, 100);
            Assert(await ReceiveAsync(receiver, 150) is null, "未启用时不应发送事件");

            // 启用后按键按下 + 鼠标按下 + 移动
            controller.SetEnabled(true);
            controller.SendKey(true, 0x41, 0x1E, false);
            controller.SendMouseButton(MouseButton.Left, true, 1000, 2000);
            controller.SendMouseMove(3000, 4000);
            Assert(await controller.WaitForIdleAsync(TimeSpan.FromSeconds(2)), "控制器队列未清空");
            var batch = new List<InputEvent>();
            for (int i = 0; i < 3; i++)
            {
                InputEvent? ev = await ReceiveAsync(receiver, 2000);
                Assert(ev is not null, "启用后事件缺失");
                batch.Add(ev!.Value);
            }
            Assert(batch.Any(e => e.Type == InputEventType.KeyDown && e.VirtualKey == 0x41), "缺少 KeyDown");
            Assert(batch.Any(e => e.Type == InputEventType.MouseButton && e.IsButtonDown), "缺少鼠标按下");
            Assert(batch.Any(e => e.Type == InputEventType.MouseMove && e.X == 3000 && e.Y == 4000), "缺少鼠标移动");

            // 暂停：自动释放按下的键鼠
            controller.SetPaused(true);
            Assert(await controller.WaitForIdleAsync(TimeSpan.FromSeconds(2)), "暂停释放队列未清空");
            var releases = new List<InputEvent>();
            for (int i = 0; i < 2; i++)
            {
                InputEvent? ev = await ReceiveAsync(receiver, 2000);
                Assert(ev is not null, "暂停未释放按下的键鼠");
                releases.Add(ev!.Value);
            }
            Assert(releases.Any(e => e.Type == InputEventType.KeyUp && e.VirtualKey == 0x41), "暂停缺少 KeyUp");
            Assert(releases.Any(e => e.Type == InputEventType.MouseButton && !e.IsButtonDown && e.Button == (byte)MouseButton.Left), "暂停缺少鼠标抬起");
            Assert(controller.PressedKeyCount == 0 && controller.PressedButtonCount == 0, "暂停后按下集合未清空");

            // 暂停期间事件丢弃
            controller.SendKey(true, 0x42, 0x30, false);
            controller.SendMouseWheel(120, 1, 1);
            Assert(await ReceiveAsync(receiver, 150) is null, "暂停期间不应发送事件");

            // 恢复后正常发送；关闭闸门释放按键
            controller.SetPaused(false);
            controller.SendKey(true, 0x41, 0x1E, false);
            controller.SetEnabled(false);
            Assert(await controller.WaitForIdleAsync(TimeSpan.FromSeconds(2)), "关闭闸门释放队列未清空");
            InputEvent? down = await ReceiveAsync(receiver, 2000);
            InputEvent? up = await ReceiveAsync(receiver, 2000);
            Assert(down is not null && down.Value.Type == InputEventType.KeyDown, "恢复后缺少 KeyDown");
            Assert(up is not null && up.Value.Type == InputEventType.KeyUp, "关闭闸门未释放 KeyUp");

            // 快捷键开关：关闭时不转发 Ctrl 组合键，普通字符仍可发送
            controller.SetEnabled(true);
            controller.AllowShortcuts = false;
            controller.SendKey(true, InputKeyMap.VkControl, 0x1D, false);
            controller.SendKey(true, 0x43, 0x2E, false);
            controller.SendKey(false, 0x43, 0x2E, false);
            controller.SendKey(false, InputKeyMap.VkControl, 0x1D, false);
            Assert(await ReceiveAsync(receiver, 150) is null, "关闭快捷键后不应转发 Ctrl 组合键");
            controller.SendKey(true, 0x41, 0x1E, false);
            controller.SendKey(false, 0x41, 0x1E, false);
            Assert((await ReceiveAsync(receiver, 2000))?.Type == InputEventType.KeyDown, "关闭快捷键后普通字符 KeyDown 丢失");
            Assert((await ReceiveAsync(receiver, 2000))?.Type == InputEventType.KeyUp, "关闭快捷键后普通字符 KeyUp 丢失");

            controller.AllowShortcuts = true;
            controller.SendKey(true, InputKeyMap.VkControl, 0x1D, false);
            controller.SendKey(true, 0x43, 0x2E, false);
            controller.SendKey(false, 0x43, 0x2E, false);
            controller.SendKey(false, InputKeyMap.VkControl, 0x1D, false);
            var combo = new List<InputEvent>();
            for (int i = 0; i < 4; i++)
            {
                InputEvent? ev = await ReceiveAsync(receiver, 2000);
                Assert(ev is not null, "开启快捷键后组合键事件缺失");
                combo.Add(ev!.Value);
            }
            Assert(combo.Any(e => e.VirtualKey == InputKeyMap.VkControl) && combo.Any(e => e.VirtualKey == 0x43), "组合键未转发");
        }
        finally
        {
            cts.Cancel();
            try { await runTask; } catch { }
        }
    }

    public static async Task TestInputHostSession()
    {
        await using ArqPair pair = await ArqPair.CreateAsync();
        var sender = new InputChannel(pair.A);
        var injector = new RecordingInjector();
        var logs = new List<string>();
        var host = new InputHostSession(pair.B, injector, new InputHostOptions { MaxEventsPerSecond = 1000 }, logs.Add);
        using var cts = new CancellationTokenSource();
        Task hostTask = Task.Run(() => host.RunAsync(cts.Token));
        try
        {
            await sender.SendAsync(InputEvent.MouseMove(100, 200));
            await sender.SendAsync(InputEvent.KeyEvent(true, 0x41, 0x1E));
            await sender.SendAsync(InputEvent.MouseWheelEvent(120, 100, 200));
            await WaitUntilAsync(() => host.Stats.EventsInjected == 3, 2000, "主机未注入前 3 条事件");
            Assert(injector.Events.Count == 3, "注入器收到事件数错误");
            Assert(injector.Events[1].Type == InputEventType.KeyDown && injector.Events[1].VirtualKey == 0x41, "注入事件内容错误");

            // 非法消息被计数并丢弃，不中断后续事件
            await pair.A.SendMessageAsync(MuxChannelIds.Input, new byte[19]);
            await pair.A.SendMessageAsync(MuxChannelIds.Input, new byte[21]);
            await sender.SendAsync(InputEvent.MouseMove(300, 400));
            await WaitUntilAsync(() => host.Stats.EventsInjected == 4 && host.Stats.MalformedMessages == 2, 2000, "非法消息未按边界拒绝/丢弃");
            Assert(injector.Events.Count == 4, "非法消息不应注入");

            // 暂停：主动释放此前按下的 0x41（避免卡键），暂停期间新事件被忽略
            host.Paused = true;
            Assert(injector.Events.Count == 5, "暂停时应主动释放已按下按键");
            Assert(injector.Events[^1].Type == InputEventType.KeyUp && injector.Events[^1].VirtualKey == 0x41,
                "暂停释放事件应为 KeyUp 0x41");
            await sender.SendAsync(InputEvent.KeyEvent(true, 0x42, 0x30));
            await sender.SendAsync(InputEvent.KeyEvent(false, 0x41, 0x1E));
            await WaitUntilAsync(() => host.Stats.EventsIgnored >= 2, 2000, "暂停期间未忽略事件（含晚到 KeyUp）");
            Assert(injector.Events.Count == 5, "暂停期间不应注入（晚到 KeyUp 也不回放）");
            host.Paused = false;

            // 权限关闭：忽略事件
            host.Enabled = false;
            await sender.SendAsync(InputEvent.KeyEvent(true, 0x43, 0x2E));
            await WaitUntilAsync(() => host.Stats.EventsIgnored >= 3, 2000, "权限关闭未忽略事件");
            Assert(injector.Events.Count == 5, "权限关闭不应注入");
            host.Enabled = true;

            // 注入器不可用：忽略事件
            injector.Available = false;
            await sender.SendAsync(InputEvent.KeyEvent(true, 0x44, 0x20));
            await WaitUntilAsync(() => host.Stats.EventsIgnored >= 4, 2000, "注入器不可用未忽略事件");
            Assert(injector.Events.Count == 5, "注入器不可用不应注入");
            injector.Available = true;

            await sender.SendAsync(InputEvent.KeyEvent(false, 0x41, 0x1E));
            await WaitUntilAsync(() => host.Stats.EventsInjected == 5, 2000, "恢复后未继续注入");
            Assert(injector.Events.Count == 6, "恢复后应正常注入 KeyUp");

            InputHostStats stats = host.Stats;
            Assert(stats.EventsReceived == 9, $"收到事件计数错误: {stats.EventsReceived}");
            Assert(stats.EventsInjected == 5, $"注入事件计数错误: {stats.EventsInjected}");
            Assert(stats.EventsIgnored == 4, $"忽略事件计数错误: {stats.EventsIgnored}");
            Assert(stats.MalformedMessages == 2, $"非法消息计数错误: {stats.MalformedMessages}");
            Assert(stats.InjectErrors == 0, $"注入失败计数错误: {stats.InjectErrors}");

            // 日志不记录按键内容/坐标明细
            string joined = string.Join("\n", logs);
            Assert(!joined.Contains("KeyDown", StringComparison.OrdinalIgnoreCase) &&
                   !joined.Contains("ScanCode", StringComparison.OrdinalIgnoreCase) &&
                   !joined.Contains("0x1E", StringComparison.OrdinalIgnoreCase) &&
                   !joined.Contains("(100,200)", StringComparison.Ordinal),
                "主机日志不应记录按键/坐标内容");
        }
        finally
        {
            cts.Cancel();
            try { await hostTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
    }

    public static async Task TestInputHostPauseReleasesMouseAndLateKeyUp()
    {
        await using ArqPair pair = await ArqPair.CreateAsync();
        var sender = new InputChannel(pair.A);
        var injector = new RecordingInjector();
        var host = new InputHostSession(pair.B, injector, new InputHostOptions { MaxEventsPerSecond = 1000 });
        using var cts = new CancellationTokenSource();
        Task hostTask = Task.Run(() => host.RunAsync(cts.Token));
        try
        {
            await sender.SendAsync(InputEvent.KeyEvent(true, 0x41, 0x1E));
            await sender.SendAsync(InputEvent.MouseButtonEvent(MouseButton.Left, true, 100, 200));
            await WaitUntilAsync(() => host.Stats.EventsInjected == 2, 2000, "前 2 条按下事件未注入");
            Assert(injector.Events.Count == 2, "按下事件计数错误");

            // 暂停主动释放按下的键盘与鼠标键
            host.Paused = true;
            Assert(injector.Events.Count == 4, $"暂停应释放键盘和鼠标按下事件: {injector.Events.Count}");
            Assert(injector.Events.Skip(2).Any(e => e.Type == InputEventType.KeyUp && e.VirtualKey == 0x41),
                "暂停缺少 KeyUp 释放");
            Assert(injector.Events.Skip(2).Any(e => e.Type == InputEventType.MouseButton && !e.IsButtonDown && e.Button == (byte)MouseButton.Left),
                "暂停缺少鼠标抬起释放");

            // 晚到 keyup 在暂停期间不回放、不延迟到恢复后
            await sender.SendAsync(InputEvent.KeyEvent(false, 0x41, 0x1E));
            await WaitUntilAsync(() => host.Stats.EventsIgnored == 1, 2000, "晚到 keyup 未忽略");
            Assert(injector.Events.Count == 4, "晚到 keyup 不应重复注入");

            // 恢复后输入状态一致：新的 KeyDown/KeyUp 正常注入
            host.Paused = false;
            await sender.SendAsync(InputEvent.KeyEvent(true, 0x41, 0x1E));
            await sender.SendAsync(InputEvent.KeyEvent(false, 0x41, 0x1E));
            await WaitUntilAsync(() => host.Stats.EventsInjected == 4, 2000, "恢复后输入未继续注入");
            Assert(injector.Events[^2].Type == InputEventType.KeyDown && injector.Events[^1].Type == InputEventType.KeyUp,
                "恢复后键序不一致");
        }
        finally
        {
            cts.Cancel();
            try { await hostTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
    }

    private static async Task<InputEvent?> ReceiveAsync(InputChannel channel, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            return await channel.ReceiveAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task ExpectInvalidAsync(InputChannel channel, string message)
    {
        using var cts = new CancellationTokenSource(3000);
        bool threw = false;
        try
        {
            await channel.ReceiveAsync(cts.Token);
        }
        catch (InvalidDataException)
        {
            threw = true;
        }
        Assert(threw, message);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs, string message)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition())
            {
                return;
            }
            await Task.Delay(5);
        }
        Assert(condition(), message);
    }
}

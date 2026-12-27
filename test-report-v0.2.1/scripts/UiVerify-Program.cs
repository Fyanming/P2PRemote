using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using P2PRemote.App.Infrastructure;
using P2PRemote.App.Models;
using P2PRemote.App.Services;
using P2PRemote.App.ViewModels;
using P2PRemote.App.Views;
using P2PRemote.Session.Auth;
using WpfPath = System.Windows.Shapes.Path;
using IOPath = System.IO.Path;

namespace UiVerify;

/// <summary>
/// 独立 UI 复测程序（不修改产品代码）：在交互桌面 Session 1 以离屏/不激活窗口方式
/// 实例化登录页、注册页、设备页与跨账号弹窗，做控件几何 + 实际渲染像素测量并保存 PNG 截图。
/// </summary>
internal static class Program
{
    private static readonly StringBuilder Report = new();
    private static readonly List<string> Failures = new();
    private static int _pass;
    private static int _fail;
    private static string _outDir = "";
    private static string _shotDir = "";
    private static string _logPath = "";

    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint dwThreadId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr hObj, int nIndex, StringBuilder pvInfo, int nLength, out int lpnLengthNeeded);

    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        _outDir = args.Length > 0 ? IOPath.GetFullPath(args[0]) : IOPath.Combine(AppContext.BaseDirectory, "out");
        _shotDir = IOPath.Combine(_outDir, "screenshots");
        Directory.CreateDirectory(_shotDir);
        _logPath = IOPath.Combine(_outDir, "ui-verify-report.txt");
        try
        {
            LogEnvironment();
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            LoadResources(app);
            Run("T0 环境（交互会话 Session 1 / laofei）", TestEnvironment);
            Run("T1 登录/注册密码框：占位、掩码、眼睛显隐、一致性校验", TestLoginPasswordBoxes);
            Run("T2 设备页本机密码框与跨账号弹窗临时密码框", TestDevicePasswordBoxes);
            Run("T3 「使用设备码连接」按钮与「跨账号」徽标布局", TestAssistButtonLayout);
        }
        catch (Exception ex)
        {
            _fail++;
            Failures.Add("fatal: " + ex);
            Log("[FAIL] fatal: " + ex);
        }
        Log("");
        Log($"SUMMARY pass={_pass} fail={_fail}");
        if (_fail == 0)
        {
            Log("UI_VERIFY PASS");
        }
        else
        {
            Log("UI_VERIFY FAIL");
            foreach (string f in Failures)
            {
                Log("  - " + f);
            }
        }
        try { File.WriteAllText(_logPath, Report.ToString(), Encoding.UTF8); } catch { }
        return _fail == 0 ? 0 : 1;
    }

    // ================= 基础设施 =================

    private static void Log(string s)
    {
        Report.AppendLine(s);
        Console.WriteLine(s);
    }

    private static void Check(string id, bool condition, string detail)
    {
        if (condition)
        {
            _pass++;
            Log($"  [PASS] {id}: {detail}");
        }
        else
        {
            _fail++;
            Failures.Add($"{id}: {detail}");
            Log($"  [FAIL] {id}: {detail}");
        }
    }

    private static void Run(string name, Action test)
    {
        Log("");
        Log("=== " + name + " ===");
        var sw = Stopwatch.StartNew();
        int failBefore = _fail;
        try
        {
            test();
        }
        catch (Exception ex)
        {
            _fail++;
            Failures.Add(name + " 异常: " + ex.Message);
            Log($"  [FAIL] {name} 异常: {ex}");
        }
        Log($"=== {name} 完成 ({sw.ElapsedMilliseconds} ms) 新增失败={_fail - failBefore} ===");
    }

    private static void LogEnvironment()
    {
        Log("P2PRemote v0.2.1 UI 独立复测（UiVerify）");
        Log($"time={DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        Log($"os={RuntimeInformation.OSDescription}");
        Log($"framework={RuntimeInformation.FrameworkDescription}");
        Log($"session={Process.GetCurrentProcess().SessionId} user={WindowsIdentity.GetCurrent().Name} interactive={Environment.UserInteractive} desktop={GetDesktopName()}");
        Log($"primaryScreenDip={SystemParameters.PrimaryScreenWidth}x{SystemParameters.PrimaryScreenHeight} workArea={SystemParameters.WorkArea}");
    }

    private static string GetDesktopName()
    {
        try
        {
            IntPtr h = GetThreadDesktop(GetCurrentThreadId());
            var sb = new StringBuilder(256);
            if (GetUserObjectInformation(h, 2, sb, sb.Capacity * 2, out _))
            {
                return sb.ToString();
            }
        }
        catch
        {
        }
        return "?";
    }

    private static void TestEnvironment()
    {
        int session = Process.GetCurrentProcess().SessionId;
        string user = WindowsIdentity.GetCurrent().Name;
        bool interactive = Environment.UserInteractive;
        string desktop = GetDesktopName();
        Log($"  session={session} user={user} interactive={interactive} desktop={desktop}");
        Check("T0.1", session == 1, $"进程运行于 Session {session}（要求 Session 1 交互会话）");
        Check("T0.2", user.EndsWith("\\laofei", StringComparison.OrdinalIgnoreCase), $"运行用户 {user}（要求 DESKTOP-N24G7E3\\laofei）");
        Check("T0.3", interactive, $"UserInteractive={interactive}");
    }

    private static void LoadResources(Application app)
    {
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/P2PRemote.App;component/Resources/Tokens.xaml"),
        });
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/P2PRemote.App;component/Resources/Icons.xaml"),
        });
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/P2PRemote.App;component/Resources/Controls.xaml"),
        });
        app.Resources["BoolToVis"] = new BoolToVisibilityConverter();
        app.Resources["InvBoolToVis"] = new BoolToVisibilityConverter { Invert = true };
        app.Resources["InverseBool"] = new InverseBoolConverter();
        app.Resources["NullOrEmptyToVis"] = new NullOrEmptyToVisibilityConverter();
        app.Resources["NotNullToVis"] = new NullOrEmptyToVisibilityConverter { Invert = true };
        app.Resources["StringEquals"] = new StringEqualsToBoolConverter();
        app.Resources["StringEqualsToVis"] = new StringEqualsToVisibilityConverter();
        app.Resources["IntEquals"] = new IntEqualsToBoolConverter();
        app.Resources["NumberEquals"] = new NumberEqualsToBoolConverter();
        app.Resources["EnumEquals"] = new EnumEqualsToBoolConverter();
    }

    private static Window ShowOffscreen(UIElement content, double w, double h)
    {
        var window = new Window
        {
            Content = content,
            Width = w,
            Height = h,
            Left = -4000,
            Top = -4000,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Background = Brushes.White,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
        };
        TextOptions.SetTextRenderingMode(window, TextRenderingMode.Grayscale);
        window.Show();
        WaitMs(600);
        Pump();
        if (content is FrameworkElement fe)
        {
            fe.UpdateLayout();
        }
        Pump();
        return window;
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void WaitMs(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
            Thread.Sleep(8);
        }
        Pump();
    }

    private static void Click(Button button, int waitMs = 180)
    {
        if (button is null)
        {
            throw new Exception("Click: button=null");
        }
        if (!button.IsEnabled)
        {
            throw new Exception($"Click: 按钮不可用 name={button.Name} content={button.Content}");
        }
        var peer = new ButtonAutomationPeer(button);
        if (peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
        {
            throw new Exception("Click: 按钮不支持 InvokePattern");
        }
        invoke.Invoke();
        WaitMs(waitMs);
        Pump();
    }

    private static bool TypeInto(PasswordBox box, string text, Func<string> getVm)
    {
        foreach (char ch in text)
        {
            box.Password += ch;
            Pump();
            if (!string.Equals(getVm(), box.Password, StringComparison.Ordinal))
            {
                Log($"  [SYNC-MISMATCH] box.Password='{box.Password}' vm='{getVm()}'");
                return false;
            }
        }
        Pump();
        return string.Equals(getVm(), box.Password, StringComparison.Ordinal);
    }

    private static string Shot(string name) => IOPath.Combine(_shotDir, name);

    // ================= T1 登录 / 注册 =================

    private static void TestLoginPasswordBoxes()
    {
        string tempDir = IOPath.Combine(IOPath.GetTempPath(), "p2p-uiverify-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var store = new SessionStore(tempDir);
        var settings = new SettingsService(store);
        var auth = new AuthService(store);
        var toast = new ToastService();
        var vm = new LoginViewModel(auth, toast, _ => { }, () => { });
        var view = new LoginView { DataContext = vm };
        Window window = null;
        try
        {
            window = ShowOffscreen(view, 1240, 790);
            var dpi = VisualTreeHelper.GetDpi(window);
            Log($"  window={window.ActualWidth:F1}x{window.ActualHeight:F1} view={view.ActualWidth:F1}x{view.ActualHeight:F1} dpi={dpi.PixelsPerInchX:F1} scale={dpi.DpiScaleX:F2}");

            PasswordBox pwdBox = FindBoundPassword(view, "Password");
            PasswordBox confirmBox = FindBoundPassword(view, "ConfirmPassword");
            TextBox pwdText = FindBoundTextBox(view, "Password");
            TextBlock pwdPh = FindOverlayText(view, "请输入密码");
            TextBlock confirmPh = FindOverlayText(view, "请再次输入密码");

            pwdBox.ApplyTemplate();
            var pwdHost = pwdBox.Template.FindName("PART_ContentHost", pwdBox) as ScrollViewer;
            Check("T1.1", pwdHost != null && pwdHost.Margin == new Thickness(0),
                $"PasswordBox PART_ContentHost.Margin={(pwdHost == null ? "null" : pwdHost.Margin.ToString())}（应为 0，模板不重复叠加 Padding）");
            pwdText.ApplyTemplate();
            var textHost = pwdText.Template.FindName("PART_ContentHost", pwdText) as ScrollViewer;
            Check("T1.2", textHost != null && textHost.Margin == new Thickness(0),
                $"TextBox PART_ContentHost.Margin={(textHost == null ? "null" : textHost.Margin.ToString())}（应为 0）");
            var textPhTemplate = pwdText.Template.FindName("Placeholder", pwdText) as TextBlock;
            Check("T1.3", textPhTemplate != null && textPhTemplate.Margin == pwdText.Padding,
                $"TextBox 模板 Placeholder.Margin={(textPhTemplate == null ? "null" : textPhTemplate.Margin.ToString())} 应等于 Padding={pwdText.Padding}");

            Rect boxRect = RectIn(pwdBox, view);
            Log($"  [GEOM] 登录密码框 rect={Fmt(boxRect)} Padding={pwdBox.Padding} 占位.Margin={pwdPh.Margin} 占位.Visibility={pwdPh.Visibility} 明文框.Padding={pwdText.Padding}");
            Check("T1.4", boxRect.X >= -0.5 && boxRect.Y >= -0.5 && boxRect.Right <= view.ActualWidth + 0.5 && boxRect.Bottom <= view.ActualHeight + 0.5,
                $"登录密码框完整位于视口内: {Fmt(boxRect)} view={view.ActualWidth:F1}x{view.ActualHeight:F1}");
            Check("T1.5", vm.Password == "" && pwdBox.Password == "" && pwdText.Text == "",
                $"初始密码为空: vm='{vm.Password}' box='{pwdBox.Password}' text='{pwdText.Text}'");
            Check("T1.6", pwdPh.Visibility == Visibility.Visible && pwdPh.Margin == new Thickness(40, 0, 44, 0) && pwdBox.Padding == new Thickness(40, 0, 44, 0),
                $"空值占位可见且对齐: Visibility={pwdPh.Visibility} Margin={pwdPh.Margin} Padding={pwdBox.Padding}");

            Img full0 = RenderRoot(view, Shot("01-login-empty.png"));
            Img crop0 = CropFull(full0, boxRect, "T1-空态");
            Stats st0 = Analyze(crop0, 34, crop0.W - 46, 4, crop0.H - 4, 100);
            Log($"  [PIX] 登录密码框空态({crop0.W}x{crop0.H}): {st0.Describe()}");
            Check("T1.7", st0.PhCount > 20 && st0.DarkCount == 0, $"空态：占位像素={st0.PhCount}(>20)，墨色圆点像素={st0.DarkCount}(==0)");
            Check("T1.8", st0.PhMinX >= 39 && st0.PhMinX <= 50, $"占位起始 x={st0.PhMinX} 应≈Padding.Left=40（双倍 Padding 会≈80）");
            Check("T1.9", Math.Abs((st0.PhMinY + st0.PhMaxY) / 2.0 - crop0.H / 2.0) <= 4,
                $"占位垂直居中: 中心={(st0.PhMinY + st0.PhMaxY) / 2.0:F1} 控件中心={crop0.H / 2.0:F1}");

            // 输入短密码 abc（3 个圆点），占位文本远长于圆点；若占位残留会在圆点右侧暴露
            bool sync1 = TypeInto(pwdBox, "abc", () => vm.Password);
            Check("T1.10", sync1 && vm.Password == "abc" && pwdBox.Password == "abc",
                $"逐字符输入 'abc' 实时写回 VM: vm='{vm.Password}' box='{pwdBox.Password}'");
            Check("T1.11", pwdText.Text == "abc", $"隐藏的明文 TextBox 同步: '{pwdText.Text}'");
            Check("T1.12", pwdPh.Visibility == Visibility.Collapsed && !IsEffectivelyVisible(pwdPh), $"有输入后占位折叠: Visibility={pwdPh.Visibility}");
            Img full1 = RenderRoot(view, Shot("02-login-masked-abc.png"));
            Img crop1 = CropFull(full1, boxRect, "T1-掩码");
            Stats st1 = Analyze(crop1, 34, crop1.W - 46, 4, crop1.H - 4, 100);
            Log($"  [PIX] 登录密码框掩码态 'abc': {st1.Describe()}");
            Check("T1.13", st1.DarkCount > 15 && st1.PhCount == 0,
                $"掩码态：圆点墨色像素={st1.DarkCount}(>15)，占位色像素={st1.PhCount}(==0)，占位与圆点不重叠");
            Check("T1.14", st1.DarkMinX >= 39 && st1.DarkMinX <= 48 && st1.DarkMinX < 40 * 1.6,
                $"圆点起始 x={st1.DarkMinX} 应≈Padding.Left=40（双倍 Padding 会≈80）");
            // 圆点字形（●）自带 1-2px 侧留白，且墨色阈值只统计圆点深色核心；起始格同为 Padding.Left=40，允许字形留白 ≤6px
            Check("T1.15", st1.DarkMinX >= st0.PhMinX - 2 && st1.DarkMinX <= st0.PhMinX + 6,
                $"圆点与占位同起始格（字形留白内）: 圆点墨色 x={st1.DarkMinX}，占位 x={st0.PhMinX}（差 {st1.DarkMinX - st0.PhMinX}px，双倍 Padding 会≈80）");
            Check("T1.16", Math.Abs((st1.DarkMinY + st1.DarkMaxY) / 2.0 - crop1.H / 2.0) <= 4,
                $"圆点垂直居中: 中心={(st1.DarkMinY + st1.DarkMaxY) / 2.0:F1} 控件中心={crop1.H / 2.0:F1}");

            // 眼睛图标：切明文
            Button eyeBtn = FindButtonByToolTip(view, "显示 / 隐藏密码");
            var eyePaths = CollectLogical<WpfPath>(eyeBtn).ToList();
            string eyeBefore = string.Join(",", eyePaths.Select(p => p.Visibility.ToString()));
            Log($"  [GEOM] 眼睛按钮 rect={Fmt(RectIn(eyeBtn, view))} Path数={eyePaths.Count} Visibility=[{eyeBefore}]");
            Check("T1.17", eyePaths.Count == 2 && eyePaths.Count(p => p.Visibility == Visibility.Visible) == 1,
                $"眼睛按钮含两个图标且仅一个可见: [{eyeBefore}]");
            Click(eyeBtn, 200);
            Check("T1.18", vm.IsPasswordVisible && !vm.IsPasswordHidden, $"点击眼睛后 IsPasswordVisible={vm.IsPasswordVisible}");
            Check("T1.19", IsEffectivelyVisible(pwdText) && !IsEffectivelyVisible(pwdBox),
                $"明文 TextBox 显示、PasswordBox 隐藏: textVisible={IsEffectivelyVisible(pwdText)} boxVisible={IsEffectivelyVisible(pwdBox)}");
            Check("T1.20", pwdText.Text == "abc" && vm.Password == "abc", $"切明文显示实际内容: text='{pwdText.Text}' vm='{vm.Password}'");
            Check("T1.21", textPhTemplate != null && textPhTemplate.Visibility == Visibility.Collapsed, $"明文 TextBox 模板占位已折叠: {textPhTemplate?.Visibility}");
            string eyeAfter = string.Join(",", eyePaths.Select(p => p.Visibility.ToString()));
            Check("T1.22", eyeBefore != eyeAfter, $"眼睛图标状态切换: [{eyeBefore}] -> [{eyeAfter}]");
            Rect textRect = RectIn(pwdText, view);
            Img full2 = RenderRoot(view, Shot("03-login-password-visible.png"));
            Img crop2 = CropFull(full2, textRect, "T1-明文");
            Stats st2 = Analyze(crop2, 34, crop2.W - 46, 4, crop2.H - 4, 100);
            Log($"  [PIX] 登录密码明文态 'abc': {st2.Describe()}");
            Check("T1.23", st2.DarkCount > 10 && st2.PhCount == 0, $"明文态：实际文字像素={st2.DarkCount}(>10)，占位色像素={st2.PhCount}(==0)");
            Check("T1.24", st2.DarkMinX >= 39 && st2.DarkMinX <= 48 && st2.DarkMinX < 40 * 1.6, $"明文起始 x={st2.DarkMinX} 应≈Padding.Left=40");
            int glyphDiff = DiffRegion(crop1, crop2, 34, Math.Min(crop1.W - 46, 34 + 16), 4, crop1.H - 4, 40);
            Check("T1.25", glyphDiff > 15, $"首字符像素差异={glyphDiff}(>15)：明文渲染为实际字符而非掩码圆点/占位");
            Check("T1.25b", Math.Abs(st2.DarkMinX - st1.DarkMinX) <= 2,
                $"明文与掩码圆点起始一致: 明文 x={st2.DarkMinX}，圆点 x={st1.DarkMinX}（差 {Math.Abs(st2.DarkMinX - st1.DarkMinX)}px）");

            // 眼睛图标：切回掩码
            Click(eyeBtn, 200);
            Check("T1.26", !vm.IsPasswordVisible && IsEffectivelyVisible(pwdBox) && !IsEffectivelyVisible(pwdText),
                $"切回掩码：boxVisible={IsEffectivelyVisible(pwdBox)} textVisible={IsEffectivelyVisible(pwdText)}");
            Check("T1.27", pwdBox.Password == "abc" && vm.Password == "abc" && pwdText.Text == "abc",
                $"切回掩码内容不丢: box='{pwdBox.Password}' vm='{vm.Password}' text='{pwdText.Text}'");
            Img full3 = RenderRoot(view, Shot("04-login-masked-back.png"));
            Img crop3 = CropFull(full3, boxRect, "T1-切回掩码");
            Stats st3 = Analyze(crop3, 34, crop3.W - 46, 4, crop3.H - 4, 100);
            int backDiff = DiffPixels(crop1, crop3);
            Log($"  [PIX] 登录密码框切回掩码: {st3.Describe()} 与切换前diff={backDiff}");
            Check("T1.28", st3.DarkCount > 15 && st3.PhCount == 0 && backDiff <= 4,
                $"切回掩码渲染与切换前一致: diff像素={backDiff}(<=4) dark={st3.DarkCount} ph={st3.PhCount}");

            // 继续输入 + 清空
            bool sync2 = TypeInto(pwdBox, "def", () => vm.Password);
            Check("T1.29", sync2 && vm.Password == "abcdef" && pwdBox.Password == "abcdef", $"继续输入 'def' 同步: vm='{vm.Password}'");
            pwdBox.Password = string.Empty;
            Pump();
            Check("T1.30", vm.Password == "" && vm.IsPasswordEmpty && pwdText.Text == "" && pwdPh.Visibility == Visibility.Visible,
                $"清空后 VM/明文框为空且占位恢复: vm='{vm.Password}' text='{pwdText.Text}' ph={pwdPh.Visibility}");
            Img full4 = RenderRoot(view, Shot("05-login-password-cleared.png"));
            Img crop4 = CropFull(full4, boxRect, "T1-清空");
            Stats st4 = Analyze(crop4, 34, crop4.W - 46, 4, crop4.H - 4, 100);
            int clearDiff = DiffPixels(crop0, crop4);
            Log($"  [PIX] 登录密码框清空: {st4.Describe()} 与空态基线diff={clearDiff}");
            Check("T1.31", st4.PhCount > 20 && st4.DarkCount == 0 && clearDiff <= 4,
                $"清空后占位恢复且渲染与空态基线一致: ph={st4.PhCount} dark={st4.DarkCount} diff={clearDiff}(<=4)");

            // VM 驱动双向同步
            vm.Password = "vm-driven";
            Pump();
            Check("T1.32", pwdBox.Password == "vm-driven" && pwdText.Text == "vm-driven",
                $"VM→控件同步: box='{pwdBox.Password}' text='{pwdText.Text}'");
            vm.Password = string.Empty;
            Pump();
            Check("T1.33", pwdBox.Password == "" && pwdPh.Visibility == Visibility.Visible,
                $"VM 清空→控件清空且占位恢复: box='{pwdBox.Password}' ph={pwdPh.Visibility}");

            // ===== 注册模式 =====
            Button toggleBtn = FindButtonByCommand(view, vm.ToggleModeCommand);
            Click(toggleBtn, 350);
            Check("T1.34", vm.IsRegisterMode, $"点击「立即注册」切换注册模式: IsRegisterMode={vm.IsRegisterMode}");
            Check("T1.35", IsEffectivelyVisible(confirmBox) && IsEffectivelyVisible(confirmPh),
                $"确认密码框与占位可见: box={IsEffectivelyVisible(confirmBox)} ph={IsEffectivelyVisible(confirmPh)}");
            Check("T1.36", pwdPh.Visibility == Visibility.Visible && vm.IsPasswordEmpty, "注册模式密码框空值占位可见");
            EnsureInView(confirmBox, view);
            WaitMs(120);
            Pump();
            confirmBox.ApplyTemplate();
            var confirmHost = confirmBox.Template.FindName("PART_ContentHost", confirmBox) as ScrollViewer;
            Check("T1.37", confirmHost != null && confirmHost.Margin == new Thickness(0),
                $"确认密码框 PART_ContentHost.Margin={(confirmHost == null ? "null" : confirmHost.Margin.ToString())}（应为 0）");
            Check("T1.38", confirmBox.Padding == new Thickness(40, 0, 14, 0) && confirmPh.Margin == new Thickness(40, 0, 14, 0),
                $"确认密码框对齐: Padding={confirmBox.Padding} 占位.Margin={confirmPh.Margin}");
            Rect confirmRect = RectIn(confirmBox, view);
            Log($"  [GEOM] 注册确认密码框 rect={Fmt(confirmRect)} Padding={confirmBox.Padding} 占位.Margin={confirmPh.Margin} 占位.Visibility={confirmPh.Visibility}");
            Img full5 = RenderRoot(view, Shot("06-register-empty.png"));
            Img ccrop0 = CropFull(full5, confirmRect, "T1-确认空态");
            Stats cst0 = Analyze(ccrop0, 34, ccrop0.W - 6, 4, ccrop0.H - 4, 100);
            Log($"  [PIX] 确认密码框空态({ccrop0.W}x{ccrop0.H}): {cst0.Describe()}");
            Check("T1.39", cst0.PhCount > 20 && cst0.DarkCount == 0, $"确认密码空态：占位像素={cst0.PhCount}(>20) 圆点像素={cst0.DarkCount}(==0)");
            Check("T1.40", cst0.PhMinX >= 39 && cst0.PhMinX <= 50, $"确认密码占位起始 x={cst0.PhMinX} 应≈Padding.Left=40");

            bool s1 = TypeInto(pwdBox, "Passw0rd!", () => vm.Password);
            Check("T1.41", s1 && vm.Password == "Passw0rd!", $"注册密码逐字符输入同步: vm='{vm.Password}'");
            EnsureInView(confirmBox, view);
            WaitMs(100);
            Pump();
            bool s2 = TypeInto(confirmBox, "Passw0rd!", () => vm.ConfirmPassword);
            Check("T1.42", s2 && vm.ConfirmPassword == "Passw0rd!" && vm.Password == "Passw0rd!",
                $"确认密码逐字符输入同步: confirm='{vm.ConfirmPassword}' password='{vm.Password}'");
            Check("T1.43", confirmPh.Visibility == Visibility.Collapsed && pwdPh.Visibility == Visibility.Collapsed,
                $"两个密码框有输入后占位均折叠: confirm={confirmPh.Visibility} pwd={pwdPh.Visibility}");
            Rect confirmRect2 = RectIn(confirmBox, view);
            Img full6 = RenderRoot(view, Shot("07-register-both-typed.png"));
            Img ccrop1 = CropFull(full6, confirmRect2, "T1-确认掩码");
            Stats cst1 = Analyze(ccrop1, 34, ccrop1.W - 6, 4, ccrop1.H - 4, 100);
            Log($"  [PIX] 确认密码框掩码态 'Passw0rd!': {cst1.Describe()}");
            Check("T1.44", cst1.DarkCount > 40 && cst1.PhCount == 0, $"确认密码掩码态：圆点像素={cst1.DarkCount}(>40) 占位色像素={cst1.PhCount}(==0)");
            Check("T1.45", cst1.DarkMinX >= 39 && cst1.DarkMinX <= 48 && cst1.DarkMinX < 40 * 1.6, $"确认密码圆点起始 x={cst1.DarkMinX} 应≈Padding.Left=40");

            // 相同密码提交：不应提示不一致（用户名置为非法值以阻止真实网络请求）
            vm.Username = "ab";
            Pump();
            Button submitBtn = FindButtonByCommand(view, vm.SubmitCommand);
            Click(submitBtn, 450);
            Check("T1.46", !vm.HasConfirmPasswordError && vm.ConfirmPasswordError == "",
                $"两次输入相同密码提交：不报不一致（ConfirmPasswordError='{vm.ConfirmPasswordError}'）");
            Check("T1.47", vm.HasUsernameError && vm.UsernameError != "",
                $"（用于阻止网络请求的）账号校验错误出现: UsernameError='{vm.UsernameError}'");
            TextBlock mismatchSame = FindTextBlock(view, "两次输入的密码不一致");
            Check("T1.48", mismatchSame == null || !IsEffectivelyVisible(mismatchSame) || mismatchSame.ActualWidth == 0,
                "相同密码时不一致错误文案未显示");
            Img full7 = RenderRoot(view, Shot("08-register-same-password.png"));

            // 不同密码提交：应提示不一致
            confirmBox.Password = string.Empty;
            Pump();
            bool s3 = TypeInto(confirmBox, "Passw0rd?", () => vm.ConfirmPassword);
            Check("T1.49", s3 && vm.ConfirmPassword == "Passw0rd?" && !vm.HasConfirmPasswordError,
                $"修改确认密码为不同值并实时同步: confirm='{vm.ConfirmPassword}' HasError={vm.HasConfirmPasswordError}");
            Click(submitBtn, 450);
            Check("T1.50", vm.HasConfirmPasswordError && vm.ConfirmPasswordError == "两次输入的密码不一致",
                $"两次输入不同密码提交：提示不一致（ConfirmPasswordError='{vm.ConfirmPasswordError}'）");
            TextBlock mismatch = FindTextBlock(view, "两次输入的密码不一致");
            Check("T1.51", mismatch != null && IsEffectivelyVisible(mismatch) && mismatch.ActualWidth > 20,
                $"不一致错误文案可见: visible={mismatch != null && IsEffectivelyVisible(mismatch)} width={mismatch?.ActualWidth:F1}");
            if (mismatch != null)
            {
                EnsureInView(mismatch, view);
                WaitMs(120);
                Pump();
                var errPanel = mismatch.Parent as FrameworkElement;
                Rect errRect = errPanel != null ? RectIn(errPanel, view) : RectIn(mismatch, view);
                Img full8 = RenderRoot(view, Shot("09-register-mismatch-error.png"));
                Img errCrop = CropFull(full8, Inflate(errRect, 4), "T1-不一致错误行");
                int redCount = CountReddish(errCrop);
                Log($"  [PIX] 不一致错误行 rect={Fmt(errRect)} 红色警示像素={redCount}");
                Check("T1.52", redCount > 5, $"错误行渲染红色警示像素={redCount}(>5)");
            }

            // 改回相同密码：错误清除且再次提交不报不一致
            confirmBox.Password = string.Empty;
            Pump();
            bool s4 = TypeInto(confirmBox, "Passw0rd!", () => vm.ConfirmPassword);
            Check("T1.53", s4 && vm.ConfirmPassword == "Passw0rd!" && !vm.HasConfirmPasswordError,
                $"改回相同密码后错误清除: confirm='{vm.ConfirmPassword}' HasError={vm.HasConfirmPasswordError}");
            Click(submitBtn, 450);
            Check("T1.54", !vm.HasConfirmPasswordError, $"改回相同密码再次提交不报不一致: HasError={vm.HasConfirmPasswordError}");
            Img full9 = RenderRoot(view, Shot("10-register-mismatch-fixed.png"));

            // 切回登录模式
            Button toggleBtn2 = FindButtonByCommand(view, vm.ToggleModeCommand);
            Click(toggleBtn2, 350);
            Check("T1.55", !vm.IsRegisterMode && !IsEffectivelyVisible(confirmBox), $"切回登录模式且确认密码框隐藏: IsRegisterMode={vm.IsRegisterMode}");
            pwdBox.Password = string.Empty;
            Pump();
            Check("T1.56", vm.Password == "" && pwdPh.Visibility == Visibility.Visible, $"切回登录模式清空后占位恢复: ph={pwdPh.Visibility}");
        }
        finally
        {
            try { window?.Close(); } catch { }
            Pump();
            try { auth.DisposeAsync().AsTask().Wait(2000); } catch { }
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    // ================= T2 设备页 =================

    private static void TestDevicePasswordBoxes()
    {
        string tempDir = IOPath.Combine(IOPath.GetTempPath(), "p2p-uiverify-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var store = new SessionStore(tempDir);
        var settings = new SettingsService(store);
        var auth = new AuthService(store);
        var toast = new ToastService();
        var session = new AccountSession
        {
            Token = "verify-token",
            Username = "verify_user",
            DeviceId = "123456789",
            DeviceSecret = "verify-secret",
            Remember = false,
        };
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var infos = new List<DeviceInfo> { new() { DeviceId = "987654321", Created = now } };
        var vm = new DevicesViewModel(auth, settings, toast, session, infos, _ => { });
        var view = new DevicesView { DataContext = vm };
        Window window = null;
        try
        {
            window = ShowOffscreen(view, 1280, 860);
            WaitMs(300);
            Pump();

            PasswordBox localBox = FindBoundPassword(view, "LocalPasswordInput");
            TextBlock localPh = FindOverlayText(view, "设置连接密码（6-128 位）");
            EnsureInView(localBox, view);
            WaitMs(150);
            Pump();
            localBox.ApplyTemplate();
            var localHost = localBox.Template.FindName("PART_ContentHost", localBox) as ScrollViewer;
            Check("T2.1", localHost != null && localHost.Margin == new Thickness(0),
                $"本机密码框 PART_ContentHost.Margin={(localHost == null ? "null" : localHost.Margin.ToString())}（应为 0）");
            Check("T2.2", localBox.IsEnabled && localBox.Padding == new Thickness(12, 0, 12, 0) && localPh.Margin == new Thickness(12, 0, 12, 0),
                $"本机密码框可用且对齐: enabled={localBox.IsEnabled} Padding={localBox.Padding} 占位.Margin={localPh.Margin}");
            Check("T2.3", localPh.Visibility == Visibility.Visible && vm.IsLocalPasswordEmpty,
                $"本机密码空值占位可见: ph={localPh.Visibility} empty={vm.IsLocalPasswordEmpty}");
            Rect localRect = RectIn(localBox, view);
            Log($"  [GEOM] 本机连接密码框 rect={Fmt(localRect)} Padding={localBox.Padding} 占位.Margin={localPh.Margin}");
            Img full0 = RenderRoot(view, Shot("11-devices-local-empty.png"));
            Img lcrop0 = CropFull(full0, localRect, "T2-本机空态");
            Stats ls0 = Analyze(lcrop0, 6, lcrop0.W - 6, 4, lcrop0.H - 4, 100);
            Log($"  [PIX] 本机密码框空态({lcrop0.W}x{lcrop0.H}): {ls0.Describe()}");
            Check("T2.4", ls0.PhCount > 20 && ls0.DarkCount == 0, $"本机密码空态：占位像素={ls0.PhCount}(>20) 墨色像素={ls0.DarkCount}(==0)");
            Check("T2.5", ls0.PhMinX >= 11 && ls0.PhMinX <= 22, $"本机密码占位起始 x={ls0.PhMinX} 应≈Padding.Left=12");

            bool sync1 = TypeInto(localBox, "Local#9", () => vm.LocalPasswordInput);
            Check("T2.6", sync1 && vm.LocalPasswordInput == "Local#9", $"本机密码逐字符输入同步: vm='{vm.LocalPasswordInput}'");
            Check("T2.7", localPh.Visibility == Visibility.Collapsed, $"本机密码有输入后占位折叠: {localPh.Visibility}");
            Img full1 = RenderRoot(view, Shot("12-devices-local-typed.png"));
            Img lcrop1 = CropFull(full1, localRect, "T2-本机掩码");
            Stats ls1 = Analyze(lcrop1, 6, lcrop1.W - 6, 4, lcrop1.H - 4, 100);
            Log($"  [PIX] 本机密码框掩码态 'Local#9': {ls1.Describe()}");
            Check("T2.8", ls1.DarkCount > 30 && ls1.PhCount == 0, $"本机密码掩码态：圆点像素={ls1.DarkCount}(>30) 占位色像素={ls1.PhCount}(==0)");
            Check("T2.9", ls1.DarkMinX >= 11 && ls1.DarkMinX <= 20 && ls1.DarkMinX < 12 * 1.6, $"本机密码圆点起始 x={ls1.DarkMinX} 应≈Padding.Left=12");

            localBox.Password = string.Empty;
            Pump();
            Check("T2.10", vm.LocalPasswordInput == "" && localPh.Visibility == Visibility.Visible,
                $"本机密码清空后占位恢复: vm='{vm.LocalPasswordInput}' ph={localPh.Visibility}");
            Img full2 = RenderRoot(view, Shot("13-devices-local-cleared.png"));
            Img lcrop2 = CropFull(full2, localRect, "T2-本机清空");
            Stats ls2 = Analyze(lcrop2, 6, lcrop2.W - 6, 4, lcrop2.H - 4, 100);
            int ldiff = DiffPixels(lcrop0, lcrop2);
            Log($"  [PIX] 本机密码框清空: {ls2.Describe()} 与空态基线diff={ldiff}");
            Check("T2.11", ls2.PhCount > 20 && ls2.DarkCount == 0 && ldiff <= 4,
                $"本机密码清空后渲染与空态基线一致: ph={ls2.PhCount} dark={ls2.DarkCount} diff={ldiff}(<=4)");

            // 回到顶部并点击页头「设备码连接」打开跨账号弹窗
            ScrollViewer sv = CollectLogical<ScrollViewer>(view).FirstOrDefault();
            if (sv != null)
            {
                sv.ScrollToVerticalOffset(0);
                WaitMs(180);
                Pump();
            }
            var connectBtns = CollectLogical<Button>(view)
                .Where(b => b.Content is DependencyObject c && CollectLogical<TextBlock>(c).Any(t => t.Text == "设备码连接"))
                .Where(IsEffectivelyVisible)
                .ToList();
            Log($"  [INFO] 可见「设备码连接」按钮数={connectBtns.Count}");
            Button headerBtn = connectBtns.OrderBy(b => RectIn(b, view).Y).First();
            Click(headerBtn, 600);
            Check("T2.12", vm.IsConnectDialogOpen, $"点击页头「设备码连接」打开弹窗: IsConnectDialogOpen={vm.IsConnectDialogOpen}");
            var overlay = view.FindName("ConnectOverlay") as FrameworkElement;
            var dialog = view.FindName("ConnectDialog") as Border;
            Check("T2.13", overlay != null && overlay.IsVisible && dialog != null && dialog.IsVisible,
                $"ConnectOverlay/ConnectDialog 可见: overlay={overlay?.IsVisible} dialog={dialog?.IsVisible}");

            PasswordBox connectBox = FindBoundPassword(dialog, "ConnectPassword");
            TextBox connectText = FindBoundTextBox(dialog, "ConnectPassword");
            TextBlock connectPh = FindOverlayText(dialog, "请输入对方提供的临时密码");
            Button eyeBtn = FindButtonByToolTip(dialog, "显示 / 隐藏密码");
            connectBox.ApplyTemplate();
            var connectHost = connectBox.Template.FindName("PART_ContentHost", connectBox) as ScrollViewer;
            Check("T2.14", connectHost != null && connectHost.Margin == new Thickness(0),
                $"临时密码框 PART_ContentHost.Margin={(connectHost == null ? "null" : connectHost.Margin.ToString())}（应为 0）");
            Check("T2.15", connectBox.Padding == new Thickness(14, 0, 44, 0) && connectPh.Margin == new Thickness(14, 0, 44, 0),
                $"临时密码框对齐: Padding={connectBox.Padding} 占位.Margin={connectPh.Margin}");
            Check("T2.16", connectPh.Visibility == Visibility.Visible && connectBox.IsVisible && !connectText.IsVisible && vm.IsConnectPasswordEmpty,
                $"临时密码空值占位可见: ph={connectPh.Visibility} boxVisible={connectBox.IsVisible} textVisible={connectText.IsVisible}");
            Rect cRect = RectIn(connectBox, view);
            Log($"  [GEOM] 跨账号弹窗={Fmt(RectIn(dialog, view))} 临时密码框 rect={Fmt(cRect)} Padding={connectBox.Padding} 占位.Margin={connectPh.Margin}");
            Img full3 = RenderRoot(view, Shot("14-devices-connect-empty.png"));
            Img ccrop0 = CropFull(full3, cRect, "T2-弹窗空态");
            Stats cs0 = Analyze(ccrop0, 6, ccrop0.W - 46, 4, ccrop0.H - 4, 100);
            Log($"  [PIX] 临时密码框空态({ccrop0.W}x{ccrop0.H}): {cs0.Describe()}");
            Check("T2.17", cs0.PhCount > 20 && cs0.DarkCount == 0, $"临时密码空态：占位像素={cs0.PhCount}(>20) 墨色像素={cs0.DarkCount}(==0)");
            Check("T2.18", cs0.PhMinX >= 13 && cs0.PhMinX <= 24, $"临时密码占位起始 x={cs0.PhMinX} 应≈Padding.Left=14");

            bool sync2 = TypeInto(connectBox, "Temp#2026", () => vm.ConnectPassword);
            Check("T2.19", sync2 && vm.ConnectPassword == "Temp#2026" && connectText.Text == "Temp#2026",
                $"临时密码逐字符输入同步: vm='{vm.ConnectPassword}' text='{connectText.Text}'");
            Check("T2.20", connectPh.Visibility == Visibility.Collapsed, $"临时密码有输入后占位折叠: {connectPh.Visibility}");
            Img full4 = RenderRoot(view, Shot("15-devices-connect-masked.png"));
            Img ccrop1 = CropFull(full4, cRect, "T2-弹窗掩码");
            Stats cs1 = Analyze(ccrop1, 6, ccrop1.W - 46, 4, ccrop1.H - 4, 100);
            Log($"  [PIX] 临时密码框掩码态 'Temp#2026': {cs1.Describe()}");
            Check("T2.21", cs1.DarkCount > 40 && cs1.PhCount == 0, $"临时密码掩码态：圆点像素={cs1.DarkCount}(>40) 占位色像素={cs1.PhCount}(==0)");
            Check("T2.22", cs1.DarkMinX >= 13 && cs1.DarkMinX <= 22 && cs1.DarkMinX < 14 * 1.6, $"临时密码圆点起始 x={cs1.DarkMinX} 应≈Padding.Left=14");

            Click(eyeBtn, 200);
            Check("T2.23", vm.ConnectPasswordVisible && connectText.IsVisible && !connectBox.IsVisible,
                $"临时密码眼睛切明文: visible={vm.ConnectPasswordVisible} text={connectText.IsVisible} box={connectBox.IsVisible}");
            Check("T2.24", connectText.Text == "Temp#2026" && vm.ConnectPassword == "Temp#2026",
                $"切明文显示实际内容: text='{connectText.Text}' vm='{vm.ConnectPassword}'");
            Rect tRect = RectIn(connectText, view);
            Img full5 = RenderRoot(view, Shot("16-devices-connect-visible.png"));
            Img ccrop2 = CropFull(full5, tRect, "T2-弹窗明文");
            Stats cs2 = Analyze(ccrop2, 6, ccrop2.W - 46, 4, ccrop2.H - 4, 100);
            Log($"  [PIX] 临时密码明文态 'Temp#2026': {cs2.Describe()}");
            Check("T2.25", cs2.DarkCount > 30 && cs2.PhCount == 0, $"临时密码明文态：实际文字像素={cs2.DarkCount}(>30) 占位色像素={cs2.PhCount}(==0)");
            Check("T2.26", cs2.DarkMinX >= 13 && cs2.DarkMinX <= 22, $"临时密码明文起始 x={cs2.DarkMinX} 应≈Padding.Left=14");
            int gdiff = DiffRegion(ccrop1, ccrop2, 6, Math.Min(ccrop1.W - 46, 6 + 16), 4, ccrop1.H - 4, 40);
            Check("T2.27", gdiff > 15, $"临时密码首字符像素差异={gdiff}(>15)：明文渲染为实际字符");

            Click(eyeBtn, 200);
            Check("T2.28", !vm.ConnectPasswordVisible && connectBox.IsVisible && !connectText.IsVisible && connectBox.Password == "Temp#2026",
                $"切回掩码内容不丢: box='{connectBox.Password}' vm='{vm.ConnectPassword}'");
            Img full6 = RenderRoot(view, Shot("17-devices-connect-back-masked.png"));
            Img ccrop3 = CropFull(full6, cRect, "T2-弹窗切回掩码");
            Stats cs3 = Analyze(ccrop3, 6, ccrop3.W - 46, 4, ccrop3.H - 4, 100);
            int cdiff = DiffPixels(ccrop1, ccrop3);
            Log($"  [PIX] 临时密码框切回掩码: {cs3.Describe()} 与切换前diff={cdiff}");
            Check("T2.29", cs3.DarkCount > 40 && cs3.PhCount == 0 && cdiff <= 4,
                $"临时密码切回掩码渲染与切换前一致: diff={cdiff}(<=4) dark={cs3.DarkCount} ph={cs3.PhCount}");

            connectBox.Password = string.Empty;
            Pump();
            Check("T2.30", vm.ConnectPassword == "" && connectPh.Visibility == Visibility.Visible,
                $"临时密码清空后占位恢复: vm='{vm.ConnectPassword}' ph={connectPh.Visibility}");
            Img full7 = RenderRoot(view, Shot("18-devices-connect-cleared.png"));
            Img ccrop4 = CropFull(full7, cRect, "T2-弹窗清空");
            Stats cs4 = Analyze(ccrop4, 6, ccrop4.W - 46, 4, ccrop4.H - 4, 100);
            int cdiff2 = DiffPixels(ccrop0, ccrop4);
            Log($"  [PIX] 临时密码框清空: {cs4.Describe()} 与空态基线diff={cdiff2}");
            Check("T2.31", cs4.PhCount > 20 && cs4.DarkCount == 0 && cdiff2 <= 4,
                $"临时密码清空后渲染与空态基线一致: ph={cs4.PhCount} dark={cs4.DarkCount} diff={cdiff2}(<=4)");

            // 同弹窗内设备码输入框（InputBox 模板）回归
            TextBox codeBox = FindBoundTextBox(dialog, "ConnectDeviceCodeDisplay");
            codeBox.ApplyTemplate();
            var codePh = codeBox.Template.FindName("Placeholder", codeBox) as TextBlock;
            Check("T2.32", codePh != null && codePh.Text == "000 000 000" && codePh.Visibility == Visibility.Visible,
                $"设备码输入框空值模板占位可见: text='{codePh?.Text}' vis={codePh?.Visibility}");
            codeBox.Text = "123456789";
            Pump();
            Check("T2.33", vm.ConnectDeviceCodeDisplay == "123 456 789" && codePh != null && codePh.Visibility == Visibility.Collapsed,
                $"设备码输入与格式化正常且占位折叠: display='{vm.ConnectDeviceCodeDisplay}' ph={codePh?.Visibility}");
        }
        finally
        {
            try { window?.Close(); } catch { }
            Pump();
            try { auth.DisposeAsync().AsTask().Wait(2000); } catch { }
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    // ================= T3 按钮布局 =================

    private static void TestAssistButtonLayout()
    {
        string tempDir = IOPath.Combine(IOPath.GetTempPath(), "p2p-uiverify-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var store = new SessionStore(tempDir);
        var settings = new SettingsService(store);
        var auth = new AuthService(store);
        var toast = new ToastService();
        var vm = new LoginViewModel(auth, toast, _ => { }, () => { });
        var view = new LoginView { DataContext = vm };
        Window window = null;
        try
        {
            window = ShowOffscreen(view, 1240, 790);
            Button assist = FindButtonWithContentText(view, "使用设备码连接");
            EnsureInView(assist, view);
            WaitMs(150);
            Pump();
            CheckAssist("T3.A", view, assist, "默认 1240x790");

            window.Width = 1000;
            window.Height = 640;
            WaitMs(300);
            Pump();
            EnsureInView(assist, view);
            WaitMs(150);
            Pump();
            CheckAssist("T3.B", view, assist, "最小 1000x640");
        }
        finally
        {
            try { window?.Close(); } catch { }
            Pump();
            try { auth.DisposeAsync().AsTask().Wait(2000); } catch { }
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void CheckAssist(string id, FrameworkElement view, Button btn, string label)
    {
        Rect btnRect = RectIn(btn, view);
        var contentGrid = (FrameworkElement)btn.Content;
        TextBlock textLabel = CollectLogical<TextBlock>(contentGrid).First(t => t.Text == "使用设备码连接");
        Border badge = CollectLogical<Border>(contentGrid).First(b => CollectLogical<TextBlock>(b).Any(t => t.Text == "跨账号"));
        TextBlock badgeText = CollectLogical<TextBlock>(badge).First(t => t.Text == "跨账号");
        WpfPath icon = CollectLogical<WpfPath>(contentGrid).FirstOrDefault();
        Rect gridRect = RectIn(contentGrid, btn);
        Rect labelRect = RectIn(textLabel, btn);
        Rect badgeRect = RectIn(badge, btn);
        Rect? iconRect = icon != null ? RectIn(icon, btn) : null;
        Log($"  [{label}] 按钮 rect={Fmt(btnRect)} HAlign={btn.HorizontalContentAlignment} Padding={btn.Padding}");
        Log($"    contentGrid={Fmt(gridRect)} label={Fmt(labelRect)} badge={Fmt(badgeRect)} icon={(iconRect.HasValue ? Fmt(iconRect.Value) : "n/a")}");
        Check(id + ".1", btn.HorizontalContentAlignment == HorizontalAlignment.Stretch,
            $"按钮内容横向拉伸: HorizontalContentAlignment={btn.HorizontalContentAlignment}");
        Check(id + ".2", textLabel.ActualWidth > 0 && textLabel.ActualHeight > 0 && badge.ActualWidth > 0 && badge.ActualHeight > 0,
            $"文字与徽标均已完成布局: label={textLabel.ActualWidth:F1}x{textLabel.ActualHeight:F1} badge={badge.ActualWidth:F1}x{badge.ActualHeight:F1}");
        Check(id + ".3", labelRect.Right <= badgeRect.Left - 0.5,
            $"文字与徽标不重叠: label.Right={labelRect.Right:F1} <= badge.Left={badgeRect.Left:F1}（水平间距={badgeRect.Left - labelRect.Right:F1}px）");
        Check(id + ".4", labelRect.Left >= -0.5 && labelRect.Top >= -0.5 && labelRect.Bottom <= btn.ActualHeight + 0.5 && labelRect.Right <= btn.ActualWidth + 0.5,
            $"文字未被裁切且在按钮内: label=({labelRect.Left:F1},{labelRect.Top:F1})-({labelRect.Right:F1},{labelRect.Bottom:F1}) 按钮={btn.ActualWidth:F1}x{btn.ActualHeight:F1}");
        Check(id + ".5", badgeRect.Left >= -0.5 && badgeRect.Top >= -0.5 && badgeRect.Right <= btn.ActualWidth + 0.5 && badgeRect.Bottom <= btn.ActualHeight + 0.5,
            $"徽标未被裁切且在按钮内: badge=({badgeRect.Left:F1},{badgeRect.Top:F1})-({badgeRect.Right:F1},{badgeRect.Bottom:F1})");
        Check(id + ".6", gridRect.Width >= btn.ActualWidth - btn.Padding.Left - btn.Padding.Right - 2,
            $"内容区横向拉伸: contentGrid.Width={gridRect.Width:F1} 按钮宽={btn.ActualWidth:F1} 水平Padding={btn.Padding.Left}+{btn.Padding.Right}");
        Rect r = RectIn(btn, view);
        Check(id + ".7", r.X >= -0.5 && r.Y >= -0.5 && r.Right <= view.ActualWidth + 0.5 && r.Bottom <= view.ActualHeight + 0.5,
            $"按钮完整位于视口内（像素取证）: {Fmt(r)} view={view.ActualWidth:F1}x{view.ActualHeight:F1}");
        Img full = RenderRoot(view);
        Img crop = Crop(full, r);
        Stats st = Analyze(crop, 0, crop.W, 0, crop.H, 80);
        Log($"    [PIX] 按钮 {crop.W}x{crop.H}: dark<80={st.DarkCount} bbox=({st.DarkMinX},{st.DarkMinY})-({st.DarkMaxX},{st.DarkMaxY})");
        Check(id + ".8", st.DarkCount > 30, $"按钮文字/图标像素已渲染: dark<80 像素={st.DarkCount}(>30)");
        Check(id + ".9", st.DarkMaxX < badgeRect.Left - 0.5,
            $"像素级：文字/图标最右 x={st.DarkMaxX} < 徽标左边界 x={badgeRect.Left:F1}（无遮挡）");
        Check(id + ".10", st.DarkMinX >= 0 && st.DarkMaxX <= crop.W - 1 && st.DarkMinY >= 0 && st.DarkMaxY <= crop.H - 1,
            $"像素级：文字未被裁切 dark bbox=({st.DarkMinX},{st.DarkMinY})-({st.DarkMaxX},{st.DarkMaxY}) 按钮={crop.W}x{crop.H}");
        int bx0 = (int)Math.Floor(badgeRect.Left), bx1 = (int)Math.Ceiling(badgeRect.Right), by0 = (int)Math.Floor(badgeRect.Top), by1 = (int)Math.Ceiling(badgeRect.Bottom);
        Stats bstat = Analyze(crop, bx0 + 1, bx1 - 1, by0 + 1, by1 - 1, 80);
        Check(id + ".11", bstat.DarkCount == 0, $"徽标区域内无文字墨色像素（无遮挡）: dark={bstat.DarkCount}");
        int blue = CountBlue(crop, bx0, bx1, by0, by1);
        Check(id + ".12", blue > 5, $"「跨账号」徽标文字像素已渲染: blue={blue}");
        int lx0 = (int)Math.Floor(labelRect.Left) - 2, lx1 = (int)Math.Ceiling(labelRect.Right) + 2, ly0 = (int)Math.Floor(labelRect.Top) - 2, ly1 = (int)Math.Ceiling(labelRect.Bottom) + 2;
        Stats lstat = Analyze(crop, lx0, lx1, ly0, ly1, 80);
        Check(id + ".13", lstat.DarkCount > 20, $"「使用设备码连接」文字像素已渲染: dark={lstat.DarkCount}(>20)");

        Img annotated = crop.Clone();
        DrawRect(annotated, labelRect, 0, 0, 255);   // 红框 = 文字区域
        DrawRect(annotated, badgeRect, 0, 170, 0);   // 绿框 = 徽标区域
        SavePng(annotated, Shot($"{id}-assist-button-annotated.png"));
    }

    // ================= 元素查找 / 布局 =================

    private static string GetBindingPath(DependencyObject obj, DependencyProperty dp)
        => BindingOperations.GetBindingExpression(obj, dp)?.ParentBinding?.Path?.Path;

    private static PasswordBox FindBoundPassword(DependencyObject root, string path)
    {
        PasswordBox box = CollectLogical<PasswordBox>(root)
            .FirstOrDefault(b => GetBindingPath(b, PasswordBoxHelper.BoundPasswordProperty) == path);
        if (box == null)
        {
            throw new Exception($"未找到绑定 {path} 的 PasswordBox");
        }
        return box;
    }

    private static TextBox FindBoundTextBox(DependencyObject root, string path)
    {
        TextBox box = CollectLogical<TextBox>(root)
            .FirstOrDefault(b => GetBindingPath(b, TextBox.TextProperty) == path);
        if (box == null)
        {
            throw new Exception($"未找到绑定 {path} 的 TextBox");
        }
        return box;
    }

    private static TextBlock FindOverlayText(DependencyObject root, string text)
    {
        TextBlock block = CollectLogical<TextBlock>(root)
            .FirstOrDefault(t => t.Text == text && t.TemplatedParent == null);
        if (block == null)
        {
            throw new Exception($"未找到占位文本「{text}」");
        }
        return block;
    }

    private static TextBlock FindTextBlock(DependencyObject root, string text)
        => CollectLogical<TextBlock>(root).FirstOrDefault(t => t.Text == text && t.TemplatedParent == null);

    private static Button FindButtonByToolTip(DependencyObject root, string tip)
    {
        Button button = CollectLogical<Button>(root)
            .FirstOrDefault(b => string.Equals(b.ToolTip as string, tip, StringComparison.Ordinal));
        if (button == null)
        {
            throw new Exception($"未找到 ToolTip=「{tip}」的按钮");
        }
        return button;
    }

    private static Button FindButtonByCommand(DependencyObject root, System.Windows.Input.ICommand command)
    {
        Button button = CollectLogical<Button>(root)
            .FirstOrDefault(b => ReferenceEquals(b.Command, command));
        if (button == null)
        {
            throw new Exception("未找到绑定指定 Command 的按钮");
        }
        return button;
    }

    private static Button FindButtonWithContentText(DependencyObject root, string text)
    {
        foreach (Button b in CollectLogical<Button>(root))
        {
            if (b.Content is DependencyObject c && CollectLogical<TextBlock>(c).Any(t => t.Text == text))
            {
                return b;
            }
        }
        throw new Exception($"未找到包含文字「{text}」的按钮");
    }

    private static List<T> CollectLogical<T>(DependencyObject root) where T : DependencyObject
    {
        var result = new List<T>();
        var seen = new HashSet<DependencyObject>();
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            DependencyObject current = stack.Pop();
            if (!seen.Add(current))
            {
                continue;
            }
            if (current is T match)
            {
                result.Add(match);
            }
            foreach (object child in LogicalTreeHelper.GetChildren(current))
            {
                if (child is DependencyObject d)
                {
                    stack.Push(d);
                }
                else if (child is IEnumerable enumerable && child is not string)
                {
                    foreach (object item in enumerable)
                    {
                        if (item is DependencyObject dd)
                        {
                            stack.Push(dd);
                        }
                    }
                }
            }
            if (current is Visual)
            {
                int visualCount = VisualTreeHelper.GetChildrenCount(current);
                for (int i = 0; i < visualCount; i++)
                {
                    stack.Push(VisualTreeHelper.GetChild(current, i));
                }
            }
        }
        return result;
    }

    private static Rect RectIn(FrameworkElement element, Visual ancestor)
        => element.TransformToAncestor(ancestor).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));

    private static Rect Inflate(Rect r, double d) => new(r.X - d, r.Y - d, r.Width + 2 * d, r.Height + 2 * d);

    private static string Fmt(Rect r) => $"({r.X:F1},{r.Y:F1}) {r.Width:F1}x{r.Height:F1}";

    private static void EnsureInView(FrameworkElement el, FrameworkElement view)
    {
        DependencyObject cur = VisualTreeHelper.GetParent(el);
        while (cur != null && !ReferenceEquals(cur, view))
        {
            if (cur is ScrollViewer sv)
            {
                Rect r = el.TransformToAncestor(sv).TransformBounds(new Rect(0, 0, el.ActualWidth, el.ActualHeight));
                if (r.Top < 0 || r.Bottom > sv.ViewportHeight)
                {
                    double target = sv.VerticalOffset + (r.Top < 0 ? r.Top - 12 : r.Bottom - sv.ViewportHeight + 12);
                    sv.ScrollToVerticalOffset(Math.Max(0, Math.Min(sv.ScrollableHeight, target)));
                    WaitMs(150);
                    Pump();
                }
                return;
            }
            cur = VisualTreeHelper.GetParent(cur);
        }
    }

    private static bool IsEffectivelyVisible(DependencyObject element)
    {
        DependencyObject cur = element;
        while (cur != null)
        {
            if (cur is Window)
            {
                break;
            }
            if (cur is UIElement ui && ui.Visibility != Visibility.Visible)
            {
                return false;
            }
            DependencyObject parent = LogicalTreeHelper.GetParent(cur);
            if (parent == null && cur is Visual)
            {
                parent = VisualTreeHelper.GetParent(cur);
            }
            cur = parent;
        }
        return true;
    }

    // ================= 渲染 / 像素分析 =================

    private static Img RenderRoot(FrameworkElement root, string savePath = null)
    {
        root.UpdateLayout();
        Pump();
        int w = Math.Max(1, (int)Math.Round(root.ActualWidth));
        int h = Math.Max(1, (int)Math.Round(root.ActualHeight));
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(root);
        var img = new Img(w, h);
        rtb.CopyPixels(img.Px, w * 4, 0);
        if (savePath != null)
        {
            SavePng(img, savePath);
        }
        return img;
    }

    private static Img CropFull(Img full, Rect r, string name)
    {
        bool inside = r.X >= -0.5 && r.Y >= -0.5 && r.Right <= full.W + 0.5 && r.Bottom <= full.H + 0.5;
        if (!inside)
        {
            Check(name + ".视口", false, $"取证区域超出视口: {Fmt(r)} view={full.W}x{full.H}");
        }
        return Crop(full, r);
    }

    private static Img Crop(Img src, Rect r)
    {
        int x0 = (int)Math.Round(r.X);
        int y0 = (int)Math.Round(r.Y);
        int x1 = (int)Math.Round(r.X + r.Width);
        int y1 = (int)Math.Round(r.Y + r.Height);
        x0 = Math.Max(0, x0);
        y0 = Math.Max(0, y0);
        x1 = Math.Min(src.W, Math.Max(x0 + 1, x1));
        y1 = Math.Min(src.H, Math.Max(y0 + 1, y1));
        int w = x1 - x0;
        int h = y1 - y0;
        var dst = new Img(w, h);
        for (int y = 0; y < h; y++)
        {
            Buffer.BlockCopy(src.Px, ((y0 + y) * src.W + x0) * 4, dst.Px, y * w * 4, w * 4);
        }
        return dst;
    }

    private static double Lum(byte b, byte g, byte r) => 0.299 * r + 0.587 * g + 0.114 * b;

    private sealed class Stats
    {
        public int DarkCount;
        public int PhCount;
        public int NonWhiteCount;
        public int DarkMinX = int.MaxValue, DarkMaxX = -1, DarkMinY = int.MaxValue, DarkMaxY = -1;
        public int PhMinX = int.MaxValue, PhMaxX = -1, PhMinY = int.MaxValue, PhMaxY = -1;

        public string Describe()
        {
            string dark = DarkCount > 0 ? $"dark={DarkCount} bbox=({DarkMinX},{DarkMinY})-({DarkMaxX},{DarkMaxY})" : "dark=0";
            string ph = PhCount > 0 ? $"ph={PhCount} bbox=({PhMinX},{PhMinY})-({PhMaxX},{PhMaxY})" : "ph=0";
            return $"{dark} {ph} nonWhite={NonWhiteCount}";
        }
    }

    private static Stats Analyze(Img img, int x0, int x1, int y0, int y1, int darkThreshold)
    {
        var s = new Stats();
        x0 = Math.Max(0, x0);
        y0 = Math.Max(0, y0);
        x1 = Math.Min(img.W, x1);
        y1 = Math.Min(img.H, y1);
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int i = (y * img.W + x) * 4;
                int b = img.Px[i], g = img.Px[i + 1], r = img.Px[i + 2], a = img.Px[i + 3];
                if (a < 255)
                {
                    int inv = 255 - a;
                    r = Math.Min(255, r + inv);
                    g = Math.Min(255, g + inv);
                    b = Math.Min(255, b + inv);
                }
                double lum = Lum((byte)b, (byte)g, (byte)r);
                if (lum < 242)
                {
                    s.NonWhiteCount++;
                }
                if (lum < darkThreshold)
                {
                    s.DarkCount++;
                    if (x < s.DarkMinX) s.DarkMinX = x;
                    if (x > s.DarkMaxX) s.DarkMaxX = x;
                    if (y < s.DarkMinY) s.DarkMinY = y;
                    if (y > s.DarkMaxY) s.DarkMaxY = y;
                }
                int bmr = b - r, gmr = g - r;
                // 占位色 Brush.Placeholder #9AA5AF（及向白色的抗锯齿过渡）呈蓝灰色调：B-R≈21t、G-R≈11t
                if (bmr >= 8 && bmr <= 30 && gmr >= 4 && gmr <= 18 && lum >= 125 && lum <= 242 && r < 246)
                {
                    s.PhCount++;
                    if (x < s.PhMinX) s.PhMinX = x;
                    if (x > s.PhMaxX) s.PhMaxX = x;
                    if (y < s.PhMinY) s.PhMinY = y;
                    if (y > s.PhMaxY) s.PhMaxY = y;
                }
            }
        }
        return s;
    }

    private static int DiffPixels(Img a, Img b, int threshold = 16)
    {
        if (a.W != b.W || a.H != b.H)
        {
            return int.MaxValue;
        }
        int count = 0;
        for (int i = 0; i < a.Px.Length; i += 4)
        {
            int d = Math.Abs(a.Px[i] - b.Px[i]) + Math.Abs(a.Px[i + 1] - b.Px[i + 1]) + Math.Abs(a.Px[i + 2] - b.Px[i + 2]);
            if (d > threshold * 3)
            {
                count++;
            }
        }
        return count;
    }

    private static int DiffRegion(Img a, Img b, int x0, int x1, int y0, int y1, double lumThreshold)
    {
        int w = Math.Min(a.W, b.W);
        int h = Math.Min(a.H, b.H);
        x0 = Math.Max(0, x0);
        y0 = Math.Max(0, y0);
        x1 = Math.Min(w, x1);
        y1 = Math.Min(h, y1);
        int count = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int i = (y * w + x) * 4;
                double la = Lum(a.Px[i], a.Px[i + 1], a.Px[i + 2]);
                double lb = Lum(b.Px[i], b.Px[i + 1], b.Px[i + 2]);
                if (Math.Abs(la - lb) > lumThreshold)
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static int CountReddish(Img img, int x0 = 0, int x1 = -1, int y0 = 0, int y1 = -1)
    {
        x1 = x1 < 0 ? img.W : Math.Min(x1, img.W);
        y1 = y1 < 0 ? img.H : Math.Min(y1, img.H);
        int count = 0;
        for (int y = Math.Max(0, y0); y < y1; y++)
        {
            for (int x = Math.Max(0, x0); x < x1; x++)
            {
                int i = (y * img.W + x) * 4;
                int b = img.Px[i], g = img.Px[i + 1], r = img.Px[i + 2];
                if (r - b > 60 && r - g > 60 && r > 150)
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static int CountBlue(Img img, int x0, int x1, int y0, int y1)
    {
        x0 = Math.Max(0, x0);
        y0 = Math.Max(0, y0);
        x1 = Math.Min(img.W, x1);
        y1 = Math.Min(img.H, y1);
        int count = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int i = (y * img.W + x) * 4;
                int b = img.Px[i], g = img.Px[i + 1], r = img.Px[i + 2];
                if (b - r > 80 && b > 150 && r < 140)
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static void DrawRect(Img img, Rect r, byte b, byte g, byte red)
    {
        int x0 = (int)Math.Round(r.X), y0 = (int)Math.Round(r.Y);
        int x1 = (int)Math.Round(r.X + r.Width), y1 = (int)Math.Round(r.Y + r.Height);
        for (int x = x0; x <= x1; x++)
        {
            SetPx(img, x, y0, b, g, red);
            SetPx(img, x, y1, b, g, red);
        }
        for (int y = y0; y <= y1; y++)
        {
            SetPx(img, x0, y, b, g, red);
            SetPx(img, x1, y, b, g, red);
        }
    }

    private static void SetPx(Img img, int x, int y, byte b, byte g, byte red)
    {
        if (x < 0 || y < 0 || x >= img.W || y >= img.H)
        {
            return;
        }
        int i = (y * img.W + x) * 4;
        img.Px[i] = b;
        img.Px[i + 1] = g;
        img.Px[i + 2] = red;
        img.Px[i + 3] = 255;
    }

    private static void SavePng(Img img, string path)
    {
        var bmp = BitmapSource.Create(img.W, img.H, 96, 96, PixelFormats.Bgra32, null, img.Px, img.W * 4);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using (FileStream fs = File.Create(path))
        {
            enc.Save(fs);
        }
    }

    private sealed class Img
    {
        public int W;
        public int H;
        public byte[] Px;

        public Img(int w, int h)
        {
            W = w;
            H = h;
            Px = new byte[w * h * 4];
        }

        public Img Clone()
        {
            var c = new Img(W, H);
            Buffer.BlockCopy(Px, 0, c.Px, 0, Px.Length);
            return c;
        }
    }
}

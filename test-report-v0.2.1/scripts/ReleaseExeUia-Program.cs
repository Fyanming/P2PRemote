using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Automation;

namespace ReleaseExeUia;

/// <summary>
/// 对发布产物 P2PRemote.App.exe 本身做 UI Automation 验证：
/// 在 Session 1 启动实际 exe，立即将窗口移到屏幕外（不激活、不接管键鼠），
/// 用 UIA 读取占位/密码框/眼睛按钮/按钮与徽标几何，验证 4 个 UI 缺陷修复在实际二进制中生效。
/// </summary>
internal static class Program
{
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private static readonly StringBuilder Report = new();
    private static readonly List<string> Failures = new();
    private static int _pass;
    private static int _fail;
    private static string _logPath = "";

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        string exe = args.Length > 0 ? args[0] : @"C:\tmp\p2p-verify\P2PRemote.App.exe";
        string outDir = args.Length > 1 ? args[1] : @"C:\tmp\p2p-verify\out";
        Directory.CreateDirectory(outDir);
        _logPath = Path.Combine(outDir, "release-exe-uia-report.txt");
        int session = Process.GetCurrentProcess().SessionId;
        string user = WindowsIdentity.GetCurrent().Name;
        Log($"time={DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        Log($"exe={exe}");
        Log($"session={session} user={user} interactive={Environment.UserInteractive}");
        Check("UIA.0", session == 1, $"UIA 驱动进程运行于 Session {session}（要求 Session 1）");
        Check("UIA.0b", user.EndsWith("\\laofei", StringComparison.OrdinalIgnoreCase), $"运行用户 {user}");

        Process proc = null;
        try
        {
            Process[] existing = Process.GetProcessesByName("P2PRemote.App");
            Check("UIA.1", existing.Length == 0, $"启动前无残留 P2PRemote.App 进程（数量={existing.Length}）");
            if (existing.Length > 0)
            {
                throw new Exception("存在残留 P2PRemote.App 进程，停止测试以免干扰");
            }
            proc = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe),
            });
            if (proc == null)
            {
                throw new Exception("Process.Start 返回 null");
            }
            IntPtr hwnd = IntPtr.Zero;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 15000)
            {
                proc.Refresh();
                if (proc.MainWindowHandle != IntPtr.Zero)
                {
                    hwnd = proc.MainWindowHandle;
                    break;
                }
                Thread.Sleep(20);
            }
            if (hwnd == IntPtr.Zero)
            {
                throw new Exception("15s 内未获得主窗口句柄");
            }
            // 立即移到屏幕外，不激活
            SetWindowPos(hwnd, IntPtr.Zero, -4000, -4000, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            Thread.Sleep(1800);
            SetWindowPos(hwnd, IntPtr.Zero, -4000, -4000, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            Log($"window handle=0x{hwnd.ToInt64():X} movedOffscreen=(-4000,-4000)");

            AutomationElement root = AutomationElement.FromHandle(hwnd);
            Log($"window name='{root.Current.Name}' class='{root.Current.ClassName}' rect={root.Current.BoundingRectangle}");

            // ===== 1. 登录页密码框占位 =====
            List<AutomationElement> pwEdits = FindAllByType(root, ControlType.Edit).Where(e => e.Current.IsPassword).ToList();
            Check("UIA.2", pwEdits.Count == 1, $"登录模式密码框数量={pwEdits.Count}（期望 1）");
            AutomationElement edit = pwEdits[0];
            System.Windows.Rect editRect = edit.Current.BoundingRectangle;
            double scale = editRect.Height / 46.0;
            Log($"password edit rect={editRect} scale={scale:F2}");
            AutomationElement ph = FindText(root, "请输入密码");
            Check("UIA.3", ph != null, "空值时占位「请输入密码」存在于 UIA 可见树");
            if (ph != null)
            {
                System.Windows.Rect phr = ph.Current.BoundingRectangle;
                double leftOffset = (phr.Left - editRect.Left) / scale;
                double centerOffset = ((phr.Top + phr.Bottom) / 2 - (editRect.Top + editRect.Bottom) / 2) / scale;
                Log($"placeholder rect={phr} leftOffset={leftOffset:F1}dip centerOffset={centerOffset:F1}dip");
                Check("UIA.4", Math.Abs(leftOffset - 40) <= 8, $"占位左内边距≈40dip（实际 {leftOffset:F1}dip）");
                Check("UIA.5", Math.Abs(centerOffset) <= 4, $"占位垂直居中（偏移 {centerOffset:F1}dip）");
            }

            // ===== 2. 输入密码：占位消失 =====
            string setErr;
            bool setOk = TrySetValue(edit, "abc", out setErr);
            Check("UIA.6", setOk, $"UIA ValuePattern 输入密码 'abc'（{setErr}）");
            Thread.Sleep(450);
            Check("UIA.7", FindText(root, "请输入密码") == null, "有输入后占位「请输入密码」从可见树消失（不重叠）");

            // ===== 3. 眼睛图标切明文 / 切回 =====
            AutomationElement eye = FindAllByType(root, ControlType.Button)
                .FirstOrDefault(b => (b.Current.HelpText ?? "") == "显示 / 隐藏密码" || (b.Current.Name ?? "") == "显示 / 隐藏密码");
            Check("UIA.8", eye != null, "找到眼睛按钮（Name/HelpText=「显示 / 隐藏密码」）");
            if (eye != null)
            {
                Invoke(eye);
                Thread.Sleep(450);
            }
            List<AutomationElement> plainEdits = FindAllByType(root, ControlType.Edit).Where(e => !e.Current.IsPassword).ToList();
            AutomationElement visiblePwd = plainEdits.FirstOrDefault(e => TryGetValue(e, out string v) && v == "abc");
            Check("UIA.9", visiblePwd != null, $"切明文后出现非密码输入框且值='abc'（显示实际内容），非密码框数={plainEdits.Count}");
            Check("UIA.10", FindText(root, "请输入密码") == null, "明文态不显示占位");
            if (eye != null)
            {
                Invoke(eye);
                Thread.Sleep(450);
            }
            List<AutomationElement> pwAgain = FindAllByType(root, ControlType.Edit).Where(e => e.Current.IsPassword).ToList();
            bool plainStillHasAbc = FindAllByType(root, ControlType.Edit).Where(e => !e.Current.IsPassword)
                .Any(e => TryGetValue(e, out string v) && v == "abc");
            Check("UIA.11", pwAgain.Count == 1 && !plainStillHasAbc, $"切回掩码：密码框数={pwAgain.Count}，明文框仍含 abc={plainStillHasAbc}");
            Check("UIA.12", FindText(root, "请输入密码") == null, "切回掩码后占位仍隐藏（内容未丢）");

            // ===== 4. 「使用设备码连接」+「跨账号」徽标 =====
            AutomationElement assist = null;
            foreach (AutomationElement b in FindAllByType(root, ControlType.Button))
            {
                List<AutomationElement> texts = FindAllByType(b, ControlType.Text);
                if (texts.Any(t => t.Current.Name == "使用设备码连接") && texts.Any(t => t.Current.Name == "跨账号"))
                {
                    assist = b;
                    break;
                }
            }
            Check("UIA.13", assist != null, "找到「使用设备码连接」按钮（含「跨账号」徽标）");
            if (assist != null)
            {
                System.Windows.Rect br = assist.Current.BoundingRectangle;
                List<AutomationElement> texts = FindAllByType(assist, ControlType.Text);
                System.Windows.Rect lr = texts.First(t => t.Current.Name == "使用设备码连接").Current.BoundingRectangle;
                System.Windows.Rect gr = texts.First(t => t.Current.Name == "跨账号").Current.BoundingRectangle;
                Log($"assist btn={br} label={lr} badge={gr}");
                Check("UIA.14", lr.Right <= gr.Left + 0.5,
                    $"实际 exe：文字右边界 {lr.Right:F1} <= 徽标左边界 {gr.Left:F1}（间距 {(gr.Left - lr.Right) / scale:F1}dip，不重叠）");
                Check("UIA.15", lr.Left >= br.Left - 0.5 && gr.Right <= br.Right + 0.5 && lr.Top >= br.Top - 0.5 && lr.Bottom <= br.Bottom + 0.5 && gr.Top >= br.Top - 0.5 && gr.Bottom <= br.Bottom + 0.5,
                    $"实际 exe：文字与徽标均在按钮边界内（未裁切） btn={br} label={lr} badge={gr}");
            }

            // ===== 5. 注册模式：确认密码占位 + 相同/不同密码一致性 =====
            AutomationElement regBtn = FindAllByType(root, ControlType.Button)
                .FirstOrDefault(b => (b.Current.Name ?? "").Contains("立即注册"));
            Check("UIA.16", regBtn != null, "找到「立即注册」按钮");
            if (regBtn != null)
            {
                Invoke(regBtn);
                Thread.Sleep(700);
            }
            List<AutomationElement> pw2 = FindAllByType(root, ControlType.Edit).Where(e => e.Current.IsPassword)
                .OrderBy(e => e.Current.BoundingRectangle.Top).ToList();
            Check("UIA.17", pw2.Count == 2, $"注册模式出现 2 个密码框（密码+确认密码），实际={pw2.Count}");
            AutomationElement confirmPh = FindText(root, "请再次输入密码");
            Check("UIA.18", confirmPh != null, "确认密码空值占位「请再次输入密码」可见");
            if (pw2.Count == 2 && confirmPh != null)
            {
                System.Windows.Rect cr = pw2[1].Current.BoundingRectangle;
                System.Windows.Rect cpr = confirmPh.Current.BoundingRectangle;
                double off = (cpr.Left - cr.Left) / scale;
                Log($"confirm edit rect={cr} placeholder rect={cpr} leftOffset={off:F1}dip");
                Check("UIA.19", Math.Abs(off - 40) <= 8, $"确认密码占位左内边距≈40dip（实际 {off:F1}dip）");
            }
            if (pw2.Count == 2)
            {
                TrySetValue(pw2[0], "Passw0rd!", out _);
                TrySetValue(pw2[1], "Passw0rd!", out _);
                Thread.Sleep(450);
                Check("UIA.20", FindText(root, "请输入密码") == null && FindText(root, "请再次输入密码") == null,
                    "注册模式两个密码框有输入后占位均消失");

                AutomationElement submit = FindAllByType(root, ControlType.Button)
                    .FirstOrDefault(b => (b.Current.Name ?? "").Contains("注册并登录"));
                Check("UIA.21", submit != null, "找到「注册并登录」提交按钮");
                if (submit != null)
                {
                    Invoke(submit);
                    Thread.Sleep(700);
                    bool mismatchShown = FindText(root, "两次输入的密码不一致") != null;
                    bool usernameErrShown = FindText(root, "请输入账号") != null;
                    Check("UIA.22", !mismatchShown, $"实际 exe：两次输入相同密码提交不提示不一致（mismatch={mismatchShown}）");
                    Check("UIA.23", usernameErrShown, $"提交校验已执行（出现「请输入账号」以阻止网络请求，usernameErr={usernameErrShown}）");

                    TrySetValue(pw2[1], "Passw0rd?", out _);
                    Thread.Sleep(450);
                    Invoke(submit);
                    Thread.Sleep(700);
                    AutomationElement mismatch = FindText(root, "两次输入的密码不一致");
                    Check("UIA.24", mismatch != null, "实际 exe：两次输入不同密码提交提示「两次输入的密码不一致」");
                    if (mismatch != null)
                    {
                        Log($"mismatch text rect={mismatch.Current.BoundingRectangle}");
                    }

                    TrySetValue(pw2[1], "Passw0rd!", out _);
                    Thread.Sleep(450);
                    Invoke(submit);
                    Thread.Sleep(700);
                    Check("UIA.25", FindText(root, "两次输入的密码不一致") == null, "实际 exe：改回相同密码后不再提示不一致");
                }
            }
        }
        catch (Exception ex)
        {
            _fail++;
            Failures.Add("异常: " + ex.Message);
            Log("[FAIL] 异常: " + ex);
        }
        finally
        {
            try
            {
                if (proc != null && !proc.HasExited)
                {
                    proc.Kill();
                    proc.WaitForExit(3000);
                }
            }
            catch (Exception ex)
            {
                Log($"kill warn: {ex.Message}");
            }
            Thread.Sleep(400);
            int remain = Process.GetProcessesByName("P2PRemote.App").Length;
            Log($"残留 P2PRemote.App 进程数={remain}");
        }

        Log("");
        Log($"SUMMARY pass={_pass} fail={_fail}");
        if (_fail == 0)
        {
            Log("RELEASE_EXE_UIA PASS");
        }
        else
        {
            Log("RELEASE_EXE_UIA FAIL");
            foreach (string f in Failures)
            {
                Log("  - " + f);
            }
        }
        try { File.WriteAllText(_logPath, Report.ToString(), Encoding.UTF8); } catch { }
        return _fail == 0 ? 0 : 1;
    }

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

    private static List<AutomationElement> FindAllByType(AutomationElement root, ControlType type)
    {
        var list = new List<AutomationElement>();
        try
        {
            AutomationElementCollection col = root.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, type));
            foreach (AutomationElement e in col)
            {
                list.Add(e);
            }
        }
        catch
        {
        }
        return list;
    }

    private static AutomationElement FindText(AutomationElement root, string name)
    {
        try
        {
            return root.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text),
                new PropertyCondition(AutomationElement.NameProperty, name)));
        }
        catch
        {
            return null;
        }
    }

    private static bool TrySetValue(AutomationElement el, string value, out string error)
    {
        error = "";
        try
        {
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out object p) && p is ValuePattern vp)
            {
                vp.SetValue(value);
                return true;
            }
            error = "ValuePattern 不可用";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryGetValue(AutomationElement el, out string value)
    {
        value = "";
        try
        {
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out object p) && p is ValuePattern vp)
            {
                value = vp.Current.Value ?? "";
                return true;
            }
        }
        catch
        {
        }
        return false;
    }

    private static void Invoke(AutomationElement el)
    {
        try
        {
            if (el.TryGetCurrentPattern(InvokePattern.Pattern, out object p) && p is InvokePattern ip)
            {
                ip.Invoke();
            }
        }
        catch (Exception ex)
        {
            Log($"invoke warn: {ex.Message}");
        }
    }
}

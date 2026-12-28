using System.Runtime.InteropServices;

namespace P2PRemote.App.Autostart;

/// <summary>
/// 原生 Windows 服务入口（StartServiceCtrlDispatcherW/RegisterServiceCtrlHandlerExW/SetServiceStatus）：
/// 不依赖 ServiceBase 包；CanHandleSessionChange；OnStop 5 秒内清理助手并退出；不阻塞 SCM 启动。
/// </summary>
internal static class AutostartServiceBase
{
    private const uint ServiceWin32OwnProcess = 0x00000010;
    private const uint ServiceAcceptStop = 0x00000001;
    private const uint ServiceAcceptShutdown = 0x00000004;
    private const uint ServiceAcceptSessionChange = 0x00000080;
    private const uint ServiceAcceptPreShutdown = 0x00000100;
    private const uint ControlStop = 1;
    private const uint ControlInterrogate = 4;
    private const uint ControlShutdown = 5;
    private const uint ControlSessionChange = 0x0000000E;
    private const uint ControlPreShutdown = 0x0000000F;
    private const uint StateStartPending = 2;
    private const uint StateStopPending = 3;
    private const uint StateRunning = 4;
    private const uint StateStopped = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceTableEntry
    {
        public string? ServiceName;
        public IntPtr ServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ServiceMainDelegate(int argc, IntPtr argv);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint HandlerExDelegate(uint control, uint eventType, IntPtr eventData, IntPtr context);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceCtrlDispatcherW([In] ServiceTableEntry[] serviceTable);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterServiceCtrlHandlerExW(string serviceName, HandlerExDelegate handler, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(IntPtr statusHandle, ref ServiceStatus status);

    private static AutostartArguments? _args;
    private static ServiceLog? _log;
    private static ServiceHostRuntime? _runtime;
    private static IntPtr _statusHandle;
    private static ManualResetEventSlim? _stopEvent;
    private static ServiceMainDelegate? _serviceMainDelegate;
    private static HandlerExDelegate? _handlerDelegate;
    private static ServiceTableEntry[]? _table;
    private static uint _currentState = StateStopped;
    private static uint _controlsAccepted;
    private static int _stopInitiated;

    public static int Run(AutostartArguments args)
    {
        if (!OperatingSystem.IsWindows())
        {
            return 2;
        }
        _args = args;
        _log = ServiceLog.Create("service.log");
        _serviceMainDelegate = ServiceMain;
        _handlerDelegate = HandlerEx;
        _table = new ServiceTableEntry[2];
        _table[0] = new ServiceTableEntry
        {
            ServiceName = ServiceConstants.ServiceName,
            ServiceProc = Marshal.GetFunctionPointerForDelegate(_serviceMainDelegate),
        };
        _table[1] = new ServiceTableEntry { ServiceName = null, ServiceProc = IntPtr.Zero };
        bool ok = StartServiceCtrlDispatcherW(_table);
        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();
            _log?.Write($"[service] StartServiceCtrlDispatcher 失败 Win32={err}（非 SCM 启动时属预期；服务由 SCM 启动）");
            return 1;
        }
        return 0;
    }

    private static void ServiceMain(int argc, IntPtr argv)
    {
        try
        {
            _statusHandle = RegisterServiceCtrlHandlerExW(ServiceConstants.ServiceName, _handlerDelegate!, IntPtr.Zero);
            if (_statusHandle == IntPtr.Zero)
            {
                return;
            }
            SetState(StateStartPending, 0, 3000);
            _stopEvent = new ManualResetEventSlim(false);
            _runtime = new ServiceHostRuntime(_args!, _log!);
            _runtime.Start();
            _controlsAccepted = ServiceAcceptStop | ServiceAcceptShutdown | ServiceAcceptSessionChange | ServiceAcceptPreShutdown;
            SetState(StateRunning, 0, 0);
            _stopEvent.Wait();
        }
        catch (Exception ex)
        {
            _log?.Write($"[service] ServiceMain 异常: {ex.GetType().Name}: {ex.Message}");
            SetState(StateStopped, 1, 0);
            _stopEvent?.Set();
        }
    }

    private static uint HandlerEx(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case ControlStop:
            case ControlShutdown:
            case ControlPreShutdown:
                if (Interlocked.Exchange(ref _stopInitiated, 1) != 0)
                {
                    // 重复 Stop/Shutdown/PreShutdown：等待同一清理任务，绝不提前上报 STOPPED。
                    return 0;
                }
                _controlsAccepted = 0;
                SetState(StateStopPending, 0, 5000);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        ServiceHostRuntime? runtime = _runtime;
                        if (runtime is not null)
                        {
                            await runtime.StopAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex)
                    {
                        _log?.Write($"[service] 停止清理异常: {ex.Message}");
                    }
                    finally
                    {
                        SetState(StateStopped, 0, 0);
                        _stopEvent?.Set();
                    }
                });
                return 0;
            case ControlInterrogate:
                SetState(_currentState, 0, 0);
                return 0;
            case ControlSessionChange:
            {
                int sessionId = 0;
                if (eventData != IntPtr.Zero)
                {
                    sessionId = Marshal.ReadInt32(eventData, 4);
                }
                try
                {
                    _runtime?.OnSessionChange((int)eventType, sessionId);
                }
                catch (Exception ex)
                {
                    _log?.Write($"[service] SESSIONCHANGE 处理异常: {ex.Message}");
                }
                return 0;
            }
            default:
                return 0;
        }
    }

    private static void SetState(uint state, uint win32ExitCode, uint waitHint)
    {
        _currentState = state;
        if (_statusHandle == IntPtr.Zero)
        {
            return;
        }
        var status = new ServiceStatus
        {
            ServiceType = ServiceWin32OwnProcess,
            CurrentState = state,
            ControlsAccepted = state == StateRunning ? _controlsAccepted : 0,
            Win32ExitCode = win32ExitCode,
            ServiceSpecificExitCode = 0,
            CheckPoint = 0,
            WaitHint = waitHint,
        };
        SetServiceStatus(_statusHandle, ref status);
    }
}

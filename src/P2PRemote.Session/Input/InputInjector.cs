namespace P2PRemote.Session.Input;

/// <summary>平台输入注入器抽象：Windows 上由 SendInput 实现，其他平台/测试使用桩实现。</summary>
public interface IInputInjector : IDisposable
{
    /// <summary>当前进程/会话是否允许注入（Windows 上要求交互式桌面会话，非 Session 0）。</summary>
    bool IsAvailable { get; }

    /// <summary>不可用原因（仅用于状态/日志，不包含输入内容）。</summary>
    string? UnavailableReason { get; }

    string Name { get; }

    /// <summary>注入一条已校验的输入事件。失败时返回 false 并通过 error 给出系统错误原因（不含按键内容）。</summary>
    bool TryInject(in InputEvent inputEvent, out string? error);
}

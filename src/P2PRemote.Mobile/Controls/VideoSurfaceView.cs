using Microsoft.Maui.Controls;
using Microsoft.Maui.Controls.Handlers.Compatibility;

namespace P2PRemote.Mobile.Controls;

/// <summary>
/// 跨平台视频表面控件：Android 上承载 SurfaceView（MediaCodec 硬解码直渲）。
/// 通过事件把 Surface 生命周期与触摸手势抛给页面层。
/// </summary>
public class VideoSurfaceView : Microsoft.Maui.Controls.View
{
    /// <summary>Surface 就绪（可安全创建解码器）。</summary>
    public event Action<object>? SurfaceCreated;
    public event Action? SurfaceDestroyed;
    /// <summary>原始 Android 触摸事件（仅 Android 平台触发）。</summary>
    public event Action<object>? TouchReceived;

    public static readonly BindableProperty KeepScreenOnProperty =
        BindableProperty.Create(nameof(KeepScreenOn), typeof(bool), typeof(VideoSurfaceView), false,
            propertyChanged: (b, o, n) => ((VideoSurfaceView)b).KeepScreenOnChanged?.Invoke(b, (bool)n!));

    public bool KeepScreenOn
    {
        get => (bool)GetValue(KeepScreenOnProperty);
        set => SetValue(KeepScreenOnProperty, value);
    }

    public event EventHandler<bool>? KeepScreenOnChanged;

    /// <summary>Android 平台视图引用（RemoteSurfaceView，用于 PixelCopy 截图）。</summary>
    public object? PlatformViewRef { get; set; }

    public void RaiseSurfaceCreated(object surface) => SurfaceCreated?.Invoke(surface);

    public void RaiseSurfaceDestroyed() => SurfaceDestroyed?.Invoke();

    public void RaiseTouch(object motionEvent) => TouchReceived?.Invoke(motionEvent);
}

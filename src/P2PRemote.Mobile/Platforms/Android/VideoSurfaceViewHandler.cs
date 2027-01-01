using Microsoft.Maui.Handlers;
using P2PRemote.Mobile.Controls;

namespace P2PRemote.Mobile.Platforms.Android;

/// <summary>
/// VideoSurface 的 Android 处理器：承载 SurfaceView，MediaCodec 直接向其 Surface 解码渲染。
/// 触摸事件在 RemoteSurfaceView（自定义 SurfaceView 子类）里捕获并回调给页面层。
/// </summary>
public class VideoSurfaceViewHandler : ViewHandler<VideoSurfaceView, RemoteSurfaceView>
{
    public static readonly IPropertyMapper<VideoSurfaceView, VideoSurfaceViewHandler> Mapper =
        new PropertyMapper<VideoSurfaceView, VideoSurfaceViewHandler>(ViewMapper)
        {
            [nameof(VideoSurfaceView.KeepScreenOn)] = MapKeepScreenOn,
        };

    public VideoSurfaceViewHandler()
        : base(Mapper)
    {
    }

    public VideoSurfaceViewHandler(IPropertyMapper mapper)
        : base(mapper)
    {
    }

    private static void MapKeepScreenOn(VideoSurfaceViewHandler handler, VideoSurfaceView view)
    {
        handler.PlatformView.KeepScreenOn = view.KeepScreenOn;
    }

    protected override RemoteSurfaceView CreatePlatformView()
    {
        var view = VirtualView ?? throw new InvalidOperationException("VirtualView 为空");
        return new RemoteSurfaceView(Context, view.RaiseTouch);
    }

    protected override void ConnectHandler(RemoteSurfaceView platformView)
    {
        base.ConnectHandler(platformView);
        if (VirtualView is not null)
        {
            VirtualView.PlatformViewRef = platformView;
        }
        platformView.KeepScreenOn = VirtualView?.KeepScreenOn ?? false;
        // Surface 创建/销毁通知
        platformView.Holder.AddCallback(new SurfaceCallback(this));
        if (platformView.Holder.Surface is not null)
        {
            VirtualView?.RaiseSurfaceCreated(platformView.Holder.Surface);
        }
    }

    protected override void DisconnectHandler(RemoteSurfaceView platformView)
    {
        if (VirtualView is not null)
        {
            VirtualView.PlatformViewRef = null;
        }
        VirtualView?.RaiseSurfaceDestroyed();
        base.DisconnectHandler(platformView);
    }

    private sealed class SurfaceCallback : Java.Lang.Object, global::Android.Views.ISurfaceHolderCallback2
    {
        private readonly VideoSurfaceViewHandler _handler;
        public SurfaceCallback(VideoSurfaceViewHandler handler) => _handler = handler;

        public void SurfaceCreated(global::Android.Views.ISurfaceHolder holder) =>
            _handler.VirtualView?.RaiseSurfaceCreated(holder.Surface);

        public void SurfaceChanged(global::Android.Views.ISurfaceHolder holder, global::Android.Graphics.Format format, int width, int height)
        {
        }

        public void SurfaceDestroyed(global::Android.Views.ISurfaceHolder holder) =>
            _handler.VirtualView?.RaiseSurfaceDestroyed();

        public void SurfaceRedrawNeeded(global::Android.Views.ISurfaceHolder holder)
        {
        }
    }
}

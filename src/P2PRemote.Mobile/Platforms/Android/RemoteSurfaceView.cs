namespace P2PRemote.Mobile.Platforms.Android;

/// <summary>Android 平台视图：捕获触摸手势并转发给页面层。</summary>
public class RemoteSurfaceView : global::Android.Views.SurfaceView
{
    private readonly Action<global::Android.Views.MotionEvent>? _onTouch;

    public RemoteSurfaceView(global::Android.Content.Context context, Action<global::Android.Views.MotionEvent>? onTouch)
        : base(context)
    {
        _onTouch = onTouch;
    }

    public override bool OnTouchEvent(global::Android.Views.MotionEvent? e)
    {
        if (e is not null)
        {
            _onTouch?.Invoke(e);
            return true;
        }
        return base.OnTouchEvent(e);
    }
}

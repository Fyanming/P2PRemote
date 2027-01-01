using global::Android.Graphics;

namespace P2PRemote.Mobile.Platforms.Android;

/// <summary>
/// PixelCopy 从 SurfaceView/Surface 截图保存为 JPEG（设备卡片壁纸）。
/// Android 8.0+（PixelCopy.request(View,...)），minSdk 24 需运行时判断。
/// </summary>
public static class AndroidSurfaceCapture
{
    public static void Capture(object platformView, string savePath, Action? onSaved)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(26) &&
            platformView is global::Android.Views.SurfaceView surfaceView &&
            surfaceView.Holder?.Surface is { IsValid: true } surface)
        {
            var width = surfaceView.Width;
            var height = surfaceView.Height;
            if (width <= 0 || height <= 0)
            {
                return;
            }
            var bmp = Bitmap.CreateBitmap(width, height, Bitmap.Config.Argb8888!);
            if (bmp is null)
            {
                return;
            }
            try
            {
                    global::Android.Views.PixelCopy.Request(surface, (global::Android.Graphics.Rect?)null, bmp, new CopyListener(bmp, savePath, onSaved), new global::Android.OS.Handler(global::Android.OS.Looper.MainLooper!));
            }
            catch
            {
                bmp.Recycle();
            }
        }
    }

    private sealed class CopyListener : Java.Lang.Object, global::Android.Views.PixelCopy.IOnPixelCopyFinishedListener
    {
        private readonly Bitmap _bmp;
        private readonly string _path;
        private readonly Action? _onSaved;

        public CopyListener(Bitmap bmp, string path, Action? onSaved)
        {
            _bmp = bmp;
            _path = path;
            _onSaved = onSaved;
        }

        public void OnPixelCopyFinished(int result)
        {
            try
            {
                if (result == 0) // PixelCopySuccess
                {
                    using var stream = File.Open(_path, FileMode.Create, FileAccess.Write);
                    _bmp.Compress(Bitmap.CompressFormat.Jpeg, 82, stream);
                    _onSaved?.Invoke();
                }
            }
            catch
            {
            }
            finally
            {
                _bmp.Recycle();
            }
        }
    }
}

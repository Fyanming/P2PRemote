using System.Runtime.InteropServices;

namespace P2PRemote.App.Infrastructure;

public static class NativeScreen
{
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    public static (int Width, int Height)? PrimaryScreenSize
    {
        get
        {
            try
            {
                int width = GetSystemMetrics(0);
                int height = GetSystemMetrics(1);
                if (width > 0 && height > 0)
                {
                    return (width, height);
                }
            }
            catch
            {
            }
            return null;
        }
    }
}

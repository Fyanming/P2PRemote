
using P2PRemote.Mobile.Controls;
using P2PRemote.Mobile.Platforms.Android;

namespace P2PRemote.Mobile;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .ConfigureMauiHandlers(handlers =>
            {
                handlers.AddHandler<VideoSurfaceView, VideoSurfaceViewHandler>();
            });

        return builder.Build();
    }
}

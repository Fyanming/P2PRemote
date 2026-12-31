using System.Runtime.InteropServices;
using P2PRemote.Session.Audio;

namespace P2PRemote.Media.Windows;

/// <summary>
/// 被控端主输出静音控制：IAudioEndpointVolume.SetMute/GetMute（默认输出端点 eRender/eConsole）。
/// 待实机验证。
/// </summary>
public sealed class WindowsAudioEndpointControl : IHostAudioControl
{
    private static readonly Guid EventContextNone = Guid.Empty;

    public async Task<AudioMuteResult> GetMuteAsync(CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            try
            {
                IAudioEndpointVolume endpoint = WasapiInterop.ActivateDefaultEndpoint<IAudioEndpointVolume>(WasapiInterop.IID_IAudioEndpointVolume);
                WasapiInterop.ThrowIfFailed(endpoint.GetMute(out bool muted), "读取静音状态");
                return new AudioMuteResult(true, muted, null);
            }
            catch (Exception ex)
            {
                return new AudioMuteResult(false, null, ex.Message);
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task<AudioMuteResult> SetMuteAsync(bool muted, CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            try
            {
                IAudioEndpointVolume endpoint = WasapiInterop.ActivateDefaultEndpoint<IAudioEndpointVolume>(WasapiInterop.IID_IAudioEndpointVolume);
                Guid context = EventContextNone;
                WasapiInterop.ThrowIfFailed(endpoint.SetMute(muted, ref context), "设置静音");
                WasapiInterop.ThrowIfFailed(endpoint.GetMute(out bool actual), "回读静音状态");
                if (actual != muted)
                {
                    return new AudioMuteResult(false, actual, "静音设置未生效（端点可能被其它程序占用）");
                }
                return new AudioMuteResult(true, actual, null);
            }
            catch (Exception ex)
            {
                return new AudioMuteResult(false, null, ex.Message);
            }
        }, ct).ConfigureAwait(false);
    }
}

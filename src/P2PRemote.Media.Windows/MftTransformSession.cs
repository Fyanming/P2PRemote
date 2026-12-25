using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.Direct3D11;
using Vortice.MediaFoundation;
using MfResultCode = Vortice.MediaFoundation.ResultCode;

namespace P2PRemote.Media.Windows;

internal sealed class MftEventSignal
{
    private readonly object _gate = new();
    private long _version;

    public long Version => Interlocked.Read(ref _version);

    public void Pulse()
    {
        lock (_gate)
        {
            _version++;
            Monitor.PulseAll(_gate);
        }
    }

    public bool Wait(long seenVersion, int timeoutMs)
    {
        lock (_gate)
        {
            if (_version != seenVersion)
            {
                return true;
            }
            Monitor.Wait(_gate, Math.Max(1, timeoutMs));
            return _version != seenVersion;
        }
    }
}

internal enum MftOutputKind
{
    Output,
    NeedMoreInput,
    StreamChange,
}

internal readonly record struct MftProcessOutputResult(MftOutputKind Kind, IMFSample? Sample);

/// <summary>
/// MFT 通用会话：激活、异步事件专用线程、事件计数缓存、ProcessInput/ProcessOutput 封装。
///
/// 踩坑规避：
/// - 异步 MFT 事件由专用后台线程调用阻塞 GetEvent(0) 接收（不使用 NO_WAIT 轮询，避免死锁）。
/// - NeedInput / HaveOutput 事件计数使用 Interlocked 缓存，避免事件在忙时被丢弃。
/// - ProcessOutput 时对提供输出的 MFT 传 pSample = NULL（由 MFT 分配输出样本）。
/// </summary>
internal sealed class MftTransformSession : IDisposable
{
    private readonly IMFMediaEventGenerator? _eventGenerator;
    private readonly Thread? _eventThread;
    private readonly MftEventSignal _signal = new();
    private volatile bool _stopping;
    private volatile string? _pumpError;
    private int _needInputCount;
    private int _haveOutputCount;
    private int _disposed;

    public IMFTransform Transform { get; }
    public IMFActivate? Activate { get; }
    public bool IsAsync { get; }
    public string Name { get; }
    public OutputStreamInfo OutputInfo { get; private set; }
    public InputStreamInfo InputInfo { get; private set; }
    public bool ProvidesSamples { get; private set; }

    private MftTransformSession(IMFTransform transform, IMFActivate? activate, string name, bool isAsync)
    {
        Transform = transform;
        Activate = activate;
        Name = name;
        IsAsync = isAsync;

        if (isAsync)
        {
            _eventGenerator = transform.QueryInterface<IMFMediaEventGenerator>();
            _eventThread = new Thread(EventThreadMain)
            {
                IsBackground = true,
                Name = "MftEventPump-" + name,
            };
            _eventThread.Start();
        }
    }

    public static MftTransformSession ActivateTransform(IMFActivate activate, string name)
    {
        IMFTransform? transform = null;
        try
        {
            try
            {
                activate.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u);
            }
            catch
            {
            }

            transform = activate.ActivateObject<IMFTransform>();

            bool isAsync = false;
            try
            {
                if (transform.Attributes.GetUInt32(TransformAttributeKeys.TransformAsync, out uint asyncFlag).Success && asyncFlag != 0)
                {
                    isAsync = true;
                }
            }
            catch
            {
            }

            if (isAsync)
            {
                try
                {
                    transform.Attributes.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u);
                }
                catch
                {
                }
            }

            var session = new MftTransformSession(transform, activate, name, isAsync);
            session.RefreshStreamInfo();
            return session;
        }
        catch
        {
            transform?.Dispose();
            throw;
        }
    }

    public void RefreshStreamInfo()
    {
        try
        {
            InputInfo = Transform.GetInputStreamInfo(0);
        }
        catch
        {
            InputInfo = default;
        }
        OutputInfo = Transform.GetOutputStreamInfo(0);
        ProvidesSamples = (OutputInfo.Flags & (int)OutputStreamInfoFlags.OutputStreamProvidesSamples) != 0 || IsAsync;
    }

    public string ReadFriendlyName()
    {
        try
        {
            if (Activate is not null)
            {
                if (Activate.GetString(TransformAttributeKeys.MftFriendlyNameAttribute) is { Length: > 0 } s)
                {
                    return s;
                }
            }
        }
        catch
        {
        }
        return Name;
    }

    private void EventThreadMain()
    {
        try
        {
            while (!_stopping)
            {
                IMFMediaEvent? ev = null;
                try
                {
                    // flags=0：阻塞等待事件（专用线程），不要使用 NO_WAIT 轮询。
                    ev = _eventGenerator!.GetEvent(0);
                }
                catch (Exception ex)
                {
                    if (!_stopping)
                    {
                        _pumpError = ex.Message;
                    }
                    break;
                }

                using (ev)
                {
                    switch (ev.EventType)
                    {
                        case MediaEventTypes.TransformNeedInput:
                            Interlocked.Increment(ref _needInputCount);
                            _signal.Pulse();
                            break;
                        case MediaEventTypes.TransformHaveOutput:
                            Interlocked.Increment(ref _haveOutputCount);
                            _signal.Pulse();
                            break;
                        case MediaEventTypes.Error:
                            _pumpError = $"MFT Error 事件: {ev.Status}";
                            _signal.Pulse();
                            break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _pumpError = ex.Message;
        }
        finally
        {
            _signal.Pulse();
        }
    }

    public int NeedInputCount => Volatile.Read(ref _needInputCount);
    public int HaveOutputCount => Volatile.Read(ref _haveOutputCount);

    public void ResetCounts()
    {
        Interlocked.Exchange(ref _needInputCount, 0);
        Interlocked.Exchange(ref _haveOutputCount, 0);
    }

    public bool WaitForNeedInput(CancellationToken ct, int timeoutMs = 200)
    {
        if (!IsAsync)
        {
            return true;
        }
        long deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _needInputCount) > 0)
            {
                return true;
            }
            ThrowIfPumpFailed();
            long version = _signal.Version;
            int remaining = (int)(deadline - Environment.TickCount64);
            if (remaining <= 0)
            {
                return false;
            }
            _signal.Wait(version, Math.Min(remaining, 50));
        }
    }

    public bool WaitForHaveOutput(CancellationToken ct, int timeoutMs = 200)
    {
        if (!IsAsync)
        {
            return true;
        }
        long deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _haveOutputCount) > 0)
            {
                return true;
            }
            ThrowIfPumpFailed();
            long version = _signal.Version;
            int remaining = (int)(deadline - Environment.TickCount64);
            if (remaining <= 0)
            {
                return false;
            }
            _signal.Wait(version, Math.Min(remaining, 50));
        }
    }

    private void ThrowIfPumpFailed()
    {
        var error = _pumpError;
        if (error is not null)
        {
            throw new InvalidOperationException($"MFT 事件线程异常: {error}");
        }
    }

    public void ConsumeNeedInput()
    {
        if (IsAsync && Volatile.Read(ref _needInputCount) > 0)
        {
            Interlocked.Decrement(ref _needInputCount);
        }
    }

    public void ConsumeHaveOutput()
    {
        if (IsAsync && Volatile.Read(ref _haveOutputCount) > 0)
        {
            Interlocked.Decrement(ref _haveOutputCount);
        }
    }

    public void ProcessMessage(TMessageType message, nuint param = 0)
    {
        Transform.ProcessMessage(message, param);
    }

    public bool TryProcessMessage(TMessageType message, nuint param = 0)
    {
        try
        {
            Transform.ProcessMessage(message, param);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void ProcessInput(IMFSample sample)
    {
        Transform.ProcessInput(0, sample, 0);
    }

    /// <summary>
    /// 调用 ProcessOutput。对提供输出样本的 MFT 传 pSample = NULL（由 MFT 分配）。
    /// 调用方需先按输出流信息决定是否需要传入自备样本。
    /// </summary>
    public MftProcessOutputResult ProcessOutput(IMFSample? providedSample)
    {
        var buffer = new OutputDataBuffer
        {
            StreamID = 0,
            Sample = providedSample,
        };
        var result = Transform.ProcessOutput(ProcessOutputFlags.None, 1, ref buffer, out _);

        if (providedSample is not null)
        {
            // 调用方自备样本时，Vortice 会把同一 COM 指针再次包装进 buffer.Sample；
            // 抑制该重复包装对象的终结释放，由 providedSample 唯一负责 Release，避免双重释放。
            if (buffer.Sample is not null && !ReferenceEquals(buffer.Sample, providedSample))
            {
                GC.SuppressFinalize(buffer.Sample);
            }
            if (buffer.Events is not null)
            {
                GC.SuppressFinalize(buffer.Events);
            }
        }

        if (result.Code == MfResultCode.TransformNeedMoreInput.Code)
        {
            return new MftProcessOutputResult(MftOutputKind.NeedMoreInput, null);
        }
        if (result.Code == MfResultCode.TransformStreamChange.Code)
        {
            return new MftProcessOutputResult(MftOutputKind.StreamChange, null);
        }
        if (result.Failure)
        {
            result.CheckError();
        }
        return new MftProcessOutputResult(MftOutputKind.Output, providedSample ?? buffer.Sample);
    }

    public List<IMFMediaType> GetAvailableInputTypes()
    {
        var list = new List<IMFMediaType>();
        for (int i = 0; i < 64; i++)
        {
            try
            {
                var type = Transform.GetInputAvailableType(0, i);
                if (type is null)
                {
                    break;
                }
                list.Add(type);
            }
            catch
            {
                break;
            }
        }
        return list;
    }

    public List<IMFMediaType> GetAvailableOutputTypes()
    {
        var list = new List<IMFMediaType>();
        for (int i = 0; i < 64; i++)
        {
            try
            {
                var type = Transform.GetOutputAvailableType(0, i);
                if (type is null)
                {
                    break;
                }
                list.Add(type);
            }
            catch
            {
                break;
            }
        }
        return list;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _stopping = true;

        // 结束异步 MFT 的事件线程：ShutdownObject 会让阻塞中的 GetEvent 返回 MF_E_SHUTDOWN。
        try
        {
            Activate?.ShutdownObject();
        }
        catch
        {
        }
        try
        {
            Transform.ProcessMessage(TMessageType.MessageNotifyEndStreaming, 0);
        }
        catch
        {
        }
        _signal.Pulse();
        if (_eventThread is not null && _eventThread.IsAlive)
        {
            _eventThread.Join(1000);
        }
        _eventGenerator?.Dispose();
        Transform.Dispose();
        Activate?.Dispose();
    }
}

internal static class MftSampleHelper
{
    public static IMFSample CreateSampleFromBytes(byte[] data, long sampleTimeHns, long sampleDurationHns)
    {
        var sample = MediaFactory.MFCreateSample();
        var buffer = MediaFactory.MFCreateMemoryBuffer(Math.Max(1, data.Length));
        try
        {
            buffer.Lock(out IntPtr ptr, out int maxLength, out int currentLength);
            try
            {
                if (data.Length > 0)
                {
                    Marshal.Copy(data, 0, ptr, data.Length);
                }
            }
            finally
            {
                buffer.Unlock();
            }
            buffer.CurrentLength = data.Length;
            sample.AddBuffer(buffer);
            sample.SampleTime = sampleTimeHns;
            sample.SampleDuration = sampleDurationHns;
        }
        finally
        {
            buffer.Dispose();
        }
        return sample;
    }

    public static IMFSample CreateSampleFromDxgiTexture(ID3D11Texture2D texture, long sampleTimeHns, long sampleDurationHns)
    {
        var sample = MediaFactory.MFCreateSample();
        var buffer = MediaFactory.MFCreateDXGISurfaceBuffer(MftConstants.IidTexture2D, texture, 0, false);
        try
        {
            sample.AddBuffer(buffer);
            sample.SampleTime = sampleTimeHns;
            sample.SampleDuration = sampleDurationHns;
        }
        finally
        {
            buffer.Dispose();
        }
        return sample;
    }

    public static IMFSample CreateOutputSample(int bufferSize)
    {
        var sample = MediaFactory.MFCreateSample();
        var buffer = MediaFactory.MFCreateMemoryBuffer(Math.Max(1, bufferSize));
        sample.AddBuffer(buffer);
        buffer.Dispose();
        return sample;
    }

    public static byte[] ReadSampleBytes(IMFSample sample)
    {
        using var contiguous = sample.ConvertToContiguousBuffer();
        contiguous.Lock(out IntPtr ptr, out int maxLength, out int currentLength);
        try
        {
            int length = currentLength > 0 ? currentLength : maxLength;
            var data = new byte[length];
            if (length > 0)
            {
                Marshal.Copy(ptr, data, 0, length);
            }
            return data;
        }
        finally
        {
            contiguous.Unlock();
        }
    }
}

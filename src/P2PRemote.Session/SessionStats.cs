namespace P2PRemote.Session;

public sealed record HostSessionStats
{
    public int FramesCaptured { get; init; }
    public int FramesEncoded { get; init; }
    public int KeyFrames { get; init; }
    public long EncodedBytes { get; init; }
    public double ElapsedSeconds { get; init; }
    public double Fps { get; init; }
    public double BitrateMbps { get; init; }
    public string Encoder { get; init; } = string.Empty;
    public bool HardwareEncoder { get; init; }
    public string? FallbackReason { get; init; }
}

public sealed record ControllerSessionStats
{
    public int FramesReceived { get; init; }
    public int FramesDecoded { get; init; }
    public int FramesRendered { get; init; }
    public int DecodeErrors { get; init; }
    public long ReceivedBytes { get; init; }
    public double ElapsedSeconds { get; init; }
    public double Fps { get; init; }
    public double BitrateMbps { get; init; }
    public double AverageDecodeMs { get; init; }
    public double AverageRenderMs { get; init; }
    public string Decoder { get; init; } = string.Empty;
    public bool HardwareDecoder { get; init; }
    public string? FallbackReason { get; init; }
    public string? LastError { get; init; }
}

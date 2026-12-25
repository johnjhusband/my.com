// Abstraction over the default Windows capture device (WASAPI), so recording can be tested without hardware.
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MyDot;

/// <summary>A microphone capture session: the audio input plus its Windows endpoint volume and mute state.</summary>
internal interface IMicrophoneEndpoint : IDisposable
{
    /// <summary>The capture stream that raises audio data events.</summary>
    IWaveIn Input { get; }
    /// <summary>Friendly device name.</summary>
    string Name { get; }
    /// <summary>Windows endpoint input level as a scalar from 0 to 1.</summary>
    float Level { get; set; }
    /// <summary>True when the endpoint is muted in Windows.</summary>
    bool Muted { get; }
}

/// <summary>The default Windows console capture device, recording 16 kHz, 16-bit, mono.</summary>
internal sealed class MicrophoneEndpoint : IMicrophoneEndpoint
{
    private readonly MMDevice device;
    /// <inheritdoc/>
    public IWaveIn Input { get; }
    /// <inheritdoc/>
    public string Name { get; }
    /// <inheritdoc/>
    public float Level
    {
        get => device.AudioEndpointVolume.MasterVolumeLevelScalar;
        set => device.AudioEndpointVolume.MasterVolumeLevelScalar = value;
    }
    /// <inheritdoc/>
    public bool Muted => device.AudioEndpointVolume.Mute;

    public MicrophoneEndpoint()
    {
        using var devices = new MMDeviceEnumerator();
        device = devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
        try
        {
            Name = device.FriendlyName;
            Input = new WasapiCapture(device) { WaveFormat = new WaveFormat(16000, 16, 1) };
        }
        catch { device.Dispose(); throw; }
    }

    public void Dispose()
    {
        try { Input.Dispose(); }
        finally { device.Dispose(); }
    }
}

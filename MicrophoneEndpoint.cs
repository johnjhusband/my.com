using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace MyDot;

internal interface IMicrophoneEndpoint : IDisposable
{
    IWaveIn Input { get; }
    string Name { get; }
    float Level { get; set; }
    bool Muted { get; }
}

internal sealed class MicrophoneEndpoint : IMicrophoneEndpoint
{
    private readonly MMDevice device;
    public IWaveIn Input { get; }
    public string Name { get; }
    public float Level
    {
        get => device.AudioEndpointVolume.MasterVolumeLevelScalar;
        set => device.AudioEndpointVolume.MasterVolumeLevelScalar = value;
    }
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

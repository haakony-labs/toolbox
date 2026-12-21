using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

// WasapiCapture/WasapiLoopbackCapture are marked obsolete in NAudio 3 in favour of WasapiRecorder,
// but they are still supported and give the simple push model used here.
#pragma warning disable CS0618

namespace HaakonyToolbox.Transcription;

/// <summary>A headset or phone adapter: its microphone and its output (see <see cref="AudioSource.ListPhones"/>).</summary>
internal sealed record PhoneDevice(string Name, string MicrophoneId, string OutputId)
{
    public override string ToString() => Name;
}

/// <summary>A microphone, or everything the PC plays (WASAPI loopback), delivered as mono at the chosen rate (16 kHz by default).</summary>
internal sealed class AudioSource : IDisposable
{
    private static readonly Guid FloatSubtype = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid PcmSubtype = new("00000001-0000-0010-8000-00aa00389b71");

    private readonly WasapiCapture _capture;
    private readonly Stopwatch _clock;
    private readonly Resampler _resampler;
    private readonly int _channels;
    private readonly int _bytesPerSample;
    private readonly bool _isFloat;

    /// <summary>Mono samples at the chosen rate and the session time of the first one. Raised on a capture thread.</summary>
    public event Action<float[], TimeSpan>? SamplesAvailable;
    /// <summary>Recording ended on its own, e.g. the device was unplugged (null when stopped normally).</summary>
    public event Action<Exception?>? Stopped;

    public string DeviceName { get; }

    private AudioSource(WasapiCapture capture, string deviceName, Stopwatch clock, int rate)
    {
        _capture = capture;
        _clock = clock;
        DeviceName = deviceName;

        var format = capture.WaveFormat;
        _channels = Math.Max(1, format.Channels);
        _bytesPerSample = format.BitsPerSample / 8;
        _isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat
                   || (format is WaveFormatExtensible ext && ext.SubFormat == FloatSubtype);
        bool isPcm = format.Encoding == WaveFormatEncoding.Pcm
                     || (format is WaveFormatExtensible ext2 && ext2.SubFormat == PcmSubtype);
        if (!(_isFloat && _bytesPerSample == 4) && !(isPcm && _bytesPerSample is 2 or 3 or 4))
            throw new NotSupportedException($"{deviceName} uses an audio format this app can't read ({format}).");
        _resampler = new Resampler(format.SampleRate, rate);

        capture.DataAvailable += OnData;
        capture.RecordingStopped += (_, e) => Stopped?.Invoke(e.Exception);
    }

    /// <summary>The chosen microphone, or the default communications microphone when <paramref name="deviceId"/> is empty or gone.</summary>
    public static AudioSource Microphone(string? deviceId, Stopwatch clock, int rate = Resampler.TargetRate)
    {
        using var enumerator = new MMDeviceEnumerator();
        MMDevice? device = null;
        if (!string.IsNullOrEmpty(deviceId))
        {
            try
            {
                device = enumerator.GetDevice(deviceId);
                if (device.State != DeviceState.Active) device = null;
            }
            catch (COMException)
            {
                device = null;
            }
        }
        device ??= enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)
            ? enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications)
            : throw new InvalidOperationException("No microphone found. Connect one, or check Windows sound settings.");
        return new AudioSource(new WasapiCapture(device, useEventSync: true, 100), device.FriendlyName, clock, rate);
    }

    /// <summary>What the speakers/headphones play: the other side of a call, a video… <paramref name="deviceId"/>
    /// picks an output (a headset or phone adapter); empty or gone means the default one.</summary>
    public static AudioSource ComputerAudio(Stopwatch clock, int rate = Resampler.TargetRate, string? deviceId = null)
    {
        using var enumerator = new MMDeviceEnumerator();
        var device = string.IsNullOrEmpty(deviceId) ? null : ActiveDevice(enumerator, deviceId);
        if (device == null && !enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
            throw new InvalidOperationException("No speakers or headphones found to record computer audio from.");
        device ??= enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        return new AudioSource(new WasapiLoopbackCapture(device), device.FriendlyName, clock, rate);
    }

    private static MMDevice? ActiveDevice(MMDeviceEnumerator enumerator, string id)
    {
        try
        {
            var device = enumerator.GetDevice(id);
            return device.State == DeviceState.Active ? device : null;
        }
        catch (COMException)
        {
            return null;
        }
    }

    /// <summary>Active microphones for Settings: (id, name).</summary>
    public static List<(string Id, string Name)> ListMicrophones() => ListEndpoints(DataFlow.Capture);

    /// <summary>Active speakers and headphones for Settings: (id, name).</summary>
    public static List<(string Id, string Name)> ListOutputs() => ListEndpoints(DataFlow.Render);

    private static List<(string Id, string Name)> ListEndpoints(DataFlow flow)
    {
        var result = new List<(string, string)>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
                using (device)
                    result.Add((device.ID, device.FriendlyName));
        }
        catch (COMException)
        {
            // no audio service; Settings just shows the default entry
        }
        return result;
    }

    // PKEY_Device_ContainerId: the same for every endpoint of one physical device (a headset's mic and earphones).
    private static readonly PropertyKey ContainerId = new(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);

    /// <summary>Headsets, phone adapters and other devices with both a microphone and an output, for a phone
    /// setup: its microphone is the agent and what it plays is the caller. The PC's own sound chip is left out
    /// (that's what "Windows default" is for).</summary>
    public static List<PhoneDevice> ListPhones()
    {
        var phones = new List<PhoneDevice>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var outputs = Grouped(enumerator, DataFlow.Render);
            foreach (var (key, (micId, micName, name)) in Grouped(enumerator, DataFlow.Capture))
                if (outputs.TryGetValue(key, out var output))
                    phones.Add(new PhoneDevice(name.Length > 0 ? name : micName, micId, output.Id));
        }
        catch (COMException)
        {
        }
        return phones;
    }

    // The container of everything built into the PC (its sound chip, HDMI audio…), not one device.
    private static readonly Guid BuiltIn = new("00000000-0000-0000-ffff-ffffffffffff");

    /// <summary>One active endpoint per physical device, by container (or adapter name when Windows doesn't say).
    /// A Bluetooth headset has two outputs (stereo and hands-free); the one Windows uses for calls wins.</summary>
    private static Dictionary<string, (string Id, string Name, string Device)> Grouped(MMDeviceEnumerator enumerator, DataFlow flow)
    {
        string calls = "";
        try
        {
            if (enumerator.HasDefaultAudioEndpoint(flow, Role.Communications))
                using (var device = enumerator.GetDefaultAudioEndpoint(flow, Role.Communications))
                    calls = device.ID;
        }
        catch (COMException)
        {
        }

        var result = new Dictionary<string, (string, string, string)>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            using (device)
            {
                string adapter = "";
                string key = "";
                try
                {
                    adapter = device.DeviceFriendlyName ?? "";
                    if (device.Properties.Contains(ContainerId) && device.Properties[ContainerId].Value is Guid container && container != Guid.Empty)
                    {
                        if (container == BuiltIn) continue;
                        key = container.ToString();
                    }
                }
                catch (Exception ex) when (ex is COMException or KeyNotFoundException or InvalidCastException or NotImplementedException)
                {
                }
                if (key.Length == 0) key = "name:" + adapter;
                if (key == "name:") continue;
                if (device.ID == calls) result[key] = (device.ID, device.FriendlyName, adapter);
                else result.TryAdd(key, (device.ID, device.FriendlyName, adapter));
            }
        return result;
    }

    public void Start() => _capture.StartRecording();

    public void Stop()
    {
        try
        {
            _capture.StopRecording();
        }
        catch (COMException)
        {
        }
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        int frames = e.BytesRecorded / (_bytesPerSample * _channels);
        if (frames == 0) return;
        var mono = new float[frames];
        var data = e.Buffer.AsSpan(0, e.BytesRecorded);
        for (int f = 0; f < frames; f++)
        {
            float sum = 0;
            for (int c = 0; c < _channels; c++) sum += ReadSample(data, (f * _channels + c) * _bytesPerSample);
            mono[f] = sum / _channels;
        }
        // The buffer ends roughly now, so it started its own length ago.
        var start = _clock.Elapsed - TimeSpan.FromSeconds(frames / (double)_resampler.InputRate);
        var resampled = _resampler.Process(mono);
        if (resampled.Length > 0) SamplesAvailable?.Invoke(resampled, start < TimeSpan.Zero ? TimeSpan.Zero : start);
    }

    private float ReadSample(Span<byte> data, int offset)
    {
        if (_isFloat) return BitConverter.ToSingle(data[offset..]);
        return _bytesPerSample switch
        {
            2 => BitConverter.ToInt16(data[offset..]) / 32768f,
            3 => ((data[offset] << 8) | (data[offset + 1] << 16) | (data[offset + 2] << 24)) / 2147483648f,
            _ => BitConverter.ToInt32(data[offset..]) / 2147483648f,
        };
    }

    public void Dispose()
    {
        _capture.DataAvailable -= OnData;
        _capture.Dispose();
    }
}

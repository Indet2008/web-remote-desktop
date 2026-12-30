using System.Collections.Concurrent;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Remote;

internal sealed class AudioCapture : IDisposable
{
    private sealed class QuickLoopback(MMDevice device) : WasapiCapture(device, false, 30)
    {
        protected override AudioClientStreamFlags GetAudioClientStreamFlags() => AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
    }

    private readonly AudioMixer _mixer;

    private WasapiCapture _capture;
    private MMDevice _device;
    private volatile bool _stopped;

    public AudioCapture(Action<byte[]> onChunk, bool hiFi)
    {
        _mixer = new AudioMixer(onChunk, hiFi);
    }

    public void Start()
    {
        using (MMDeviceEnumerator devices = new())
            _device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        try
        {
            _capture = _mixer.HiFi ? new QuickLoopback(_device) : new WasapiLoopbackCapture(_device);
            _capture.DataAvailable += OnData;
            _capture.RecordingStopped += OnStopped;
            _capture.StartRecording();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void OnStopped(object sender, StoppedEventArgs e) => _stopped = true;

    public bool Stale()
    {
        try
        {
            using MMDeviceEnumerator devices = new();
            if (!devices.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
                return false;
            using MMDevice now = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            return _stopped || now.ID != _device?.ID;
        }
        catch
        {
            return false;
        }
    }

    private void OnData(object sender, WaveInEventArgs e)
    {
        WaveFormat f = _capture.WaveFormat;
        bool isFloat = f.Encoding == WaveFormatEncoding.IeeeFloat || (f.Encoding == WaveFormatEncoding.Extensible && f.BitsPerSample == 32);
        _mixer.Add(e.Buffer.AsSpan(0, e.BytesRecorded), f.SampleRate, Math.Max(1, f.Channels), f.BitsPerSample / 8, isFloat);
    }

    public void Dispose()
    {
        try
        {
            if (_capture != null)
            {
                _capture.DataAvailable -= OnData;
                _capture.RecordingStopped -= OnStopped;
                _capture.StopRecording();
                _capture.Dispose();
            }
        }
        catch
        {
        }
        _capture = null;
        try { _device?.Dispose(); } catch { }
        _device = null;
    }
}

using NAudio.CoreAudioApi;
using NAudio.MediaFoundation;
using NAudio.Wave;

namespace AudioMixer;

public sealed class InputChannel : IDisposable
{
    private readonly BufferedWaveProvider _inputBuffer;
    private readonly IWaveProvider _source;
    private readonly MediaFoundationResampler? _resampler;
    private readonly WasapiCapture? _capture;
    private readonly WasapiLoopbackCapture? _loopback;

    public InputChannel(MMDevice device, bool loopback, WaveFormat targetFormat)
    {
        MediaFoundationApi.Startup();

        if (loopback)
        {
            _loopback = new WasapiLoopbackCapture(device);
            _inputBuffer = new BufferedWaveProvider(_loopback.WaveFormat)
            {
                DiscardOnBufferOverflow = true,
                BufferDuration = TimeSpan.FromMilliseconds(800)
            };
            _loopback.DataAvailable += OnDataAvailable;
            _loopback.StartRecording();
        }
        else
        {
            _capture = new WasapiCapture(device, true, 30);
            _inputBuffer = new BufferedWaveProvider(_capture.WaveFormat)
            {
                DiscardOnBufferOverflow = true,
                BufferDuration = TimeSpan.FromMilliseconds(800)
            };
            _capture.DataAvailable += OnDataAvailable;
            _capture.StartRecording();
        }

        if (_inputBuffer.WaveFormat.Equals(targetFormat))
        {
            _source = _inputBuffer;
        }
        else
        {
            _resampler = new MediaFoundationResampler(_inputBuffer, targetFormat)
            {
                ResamplerQuality = 60
            };
            _source = _resampler;
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        try
        {
            if (e.BytesRecorded > 0)
                _inputBuffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
        }
        catch
        {
        }
    }

    public int Read(byte[] buffer, int offset, int count) => _source.Read(buffer, offset, count);

    public WaveFormat SourceFormat => _inputBuffer.WaveFormat;

    public void Dispose()
    {
        try
        {
            _loopback?.StopRecording();
        }
        catch
        {
        }
        try
        {
            _capture?.StopRecording();
        }
        catch
        {
        }
        _loopback?.Dispose();
        _capture?.Dispose();
        _resampler?.Dispose();
    }
}
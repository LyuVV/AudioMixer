using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AudioMixer;

public sealed class MixFormatInfo
{
    private static readonly Guid KsDataFormatSubtypeIeeeFloat =
        new("00000003-0000-0010-8000-00aa00389b71");

    public int SampleRate { get; }
    public int Channels { get; }
    public bool IsFloat { get; }
    public int BytesPerSample { get; }
    public WaveFormat MixFormat { get; }
    public WaveFormat FloatFormat { get; }

    public MixFormatInfo(MMDevice device)
    {
        WaveFormat mix = device.AudioClient.MixFormat;
        SampleRate = mix.SampleRate;
        Channels = mix.Channels;

        IsFloat = mix.Encoding == WaveFormatEncoding.IeeeFloat
                  || mix is WaveFormatExtensible { } we && we.SubFormat == KsDataFormatSubtypeIeeeFloat;

        if (!IsFloat && mix.BitsPerSample != 16 && mix.BitsPerSample != 24 && mix.BitsPerSample != 32)
            throw new NotSupportedException($"Format {mix.SampleRate}/{mix.BitsPerSample}-bit is not supported for output.");

        BytesPerSample = mix.BitsPerSample / 8;
        MixFormat = IsFloat
            ? WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels)
            : new WaveFormat(SampleRate, Channels, mix.BitsPerSample);
        FloatFormat = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, Channels);
    }
}

public sealed class MixingEngine : IDisposable
{
    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uMilliseconds);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uMilliseconds);

    private sealed class ChannelState(InputChannel channel, DeviceRow row)
    {
        public InputChannel Channel { get; } = channel;
        public DeviceRow Row { get; } = row;
    }

    private const int BlockMilliseconds = 20;
    private const long CycleTicks = TimeSpan.TicksPerMillisecond * BlockMilliseconds / 2;

    private readonly MixFormatInfo _formatInfo;
    private readonly int _floatBlockBytes;
    private readonly int _mixBlockBytes;
    private readonly int _sampleCount;
    private readonly List<ChannelState> _channels = new();
    private readonly BufferedWaveProvider _outputBuffer;
    private readonly WasapiOut _output;
    private readonly object _sync = new();
    private Thread? _thread;
    private volatile bool _running;
    private volatile float _masterVolume = 1f;
    private volatile float _masterPeak;
    private long _underruns;

    public event Action<DeviceRow>? ChannelFailed;

    public float MasterVolume
    {
        get => _masterVolume;
        set => _masterVolume = value;
    }

    public long Underruns => Interlocked.Read(ref _underruns);

    public float MasterPeak => _masterPeak;

    public MixingEngine(MMDevice outputDevice, MixFormatInfo formatInfo, IEnumerable<(InputChannel Channel, DeviceRow Row)> channels)
    {
        _formatInfo = formatInfo;
        _floatBlockBytes = formatInfo.SampleRate * formatInfo.Channels * 4 * BlockMilliseconds / 1000;
        _mixBlockBytes = formatInfo.SampleRate * formatInfo.Channels * formatInfo.BytesPerSample * BlockMilliseconds / 1000;
        _sampleCount = _floatBlockBytes / 4;
        _channels.AddRange(channels.Select(c => new ChannelState(c.Channel, c.Row)));

        _outputBuffer = new BufferedWaveProvider(formatInfo.MixFormat)
        {
            DiscardOnBufferOverflow = true,
            BufferDuration = TimeSpan.FromMilliseconds(400)
        };
        _output = new WasapiOut(outputDevice, AudioClientShareMode.Shared, true, 120);
        _output.Init(_outputBuffer);
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_running) return;
            _running = true;
            _thread = new Thread(MixLoop) { IsBackground = true, Priority = ThreadPriority.Highest };
            _thread.Start();

            while (_outputBuffer.BufferedBytes < _outputBuffer.BufferLength / 2 && _running)
                Thread.Sleep(5);

            _output.Play();
        }
    }

    private void MixLoop()
    {
        timeBeginPeriod(1);
        try
        {
            var inBytes = new byte[_floatBlockBytes];
            var slice = new float[_sampleCount];
            var mix = new float[_sampleCount];
            var outBytes = new byte[_mixBlockBytes];

            var sw = Stopwatch.StartNew();
            long next = 0;

            while (_running)
            {
                ProduceBlock(inBytes, slice, mix, outBytes);

                double fill = (double)_outputBuffer.BufferedBytes / _outputBuffer.BufferLength;
                long cycle = fill > 0.7 ? CycleTicks * 2 : fill < 0.5 ? CycleTicks / 2 : CycleTicks;
                next = sw.ElapsedTicks + cycle;

                long waitTicks = next - sw.ElapsedTicks;
                if (waitTicks <= 0)
                    Thread.Sleep(0);
                else
                    Thread.Sleep((int)(waitTicks / TimeSpan.TicksPerMillisecond));
            }
        }
        finally
        {
            timeEndPeriod(1);
        }
    }

    private void ProduceBlock(byte[] inBytes, float[] slice, float[] mix, byte[] outBytes)
    {
        Array.Clear(mix, 0, _sampleCount);
        float master = _masterVolume;

        for (int i = _channels.Count - 1; i >= 0; i--)
        {
            var state = _channels[i];
            if (!state.Row.IsEnabled)
            {
                state.Row.SetLevelRaw(0f);
                continue;
            }

            int read = 0;
            try
            {
                while (read < _floatBlockBytes)
                {
                    int n = state.Channel.Read(inBytes, read, _floatBlockBytes - read);
                    if (n <= 0) break;
                    read += n;
                }
            }
            catch
            {
                _channels.RemoveAt(i);
                ChannelFailed?.Invoke(state.Row);
                continue;
            }

            if (read == 0)
            {
                Interlocked.Increment(ref state.Row.StarvedBlocks);
                state.Row.SetLevelRaw(0f);
                continue;
            }

            Buffer.BlockCopy(inBytes, 0, slice, 0, read);
            float gain = state.Row.Volume;
            float peak = 0f;
            for (int k = 0; k < read / 4; k++)
            {
                float v = slice[k] * gain;
                mix[k] += v;
                float a = Math.Abs(v);
                if (a > peak) peak = a;
            }
            state.Row.SetLevelRaw(peak);
        }

        float masterPeak = 0f;
        for (int i = 0; i < _sampleCount; i++)
        {
            float v = mix[i] * master;
            v = Math.Clamp(v, -1f, 1f);
            mix[i] = v;
            float a = Math.Abs(v);
            if (a > masterPeak) masterPeak = a;
        }
        _masterPeak = masterPeak;

        if (_formatInfo.IsFloat)
        {
            Buffer.BlockCopy(mix, 0, outBytes, 0, _mixBlockBytes);
        }
        else
        {
            switch (_formatInfo.BytesPerSample)
            {
                case 2:
                    for (int i = 0; i < _sampleCount; i++)
                    {
                        int v = (int)(mix[i] * 32767f);
                        v = Math.Clamp(v, short.MinValue, short.MaxValue);
                        outBytes[i * 2] = (byte)(v & 0xFF);
                        outBytes[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
                    }
                    break;
                case 3:
                    for (int i = 0; i < _sampleCount; i++)
                    {
                        int v = (int)(mix[i] * 8388607f);
                        v = Math.Clamp(v, -8388608, 8388607);
                        outBytes[i * 3] = (byte)(v & 0xFF);
                        outBytes[i * 3 + 1] = (byte)((v >> 8) & 0xFF);
                        outBytes[i * 3 + 2] = (byte)((v >> 16) & 0xFF);
                    }
                    break;
                case 4:
                    for (int i = 0; i < _sampleCount; i++)
                    {
                        long l = (long)Math.Round((double)mix[i] * 2147483647.0);
                        int v = (int)Math.Clamp(l, int.MinValue, int.MaxValue);
                        outBytes[i * 4] = (byte)(v & 0xFF);
                        outBytes[i * 4 + 1] = (byte)((v >> 8) & 0xFF);
                        outBytes[i * 4 + 2] = (byte)((v >> 16) & 0xFF);
                        outBytes[i * 4 + 3] = (byte)((v >> 24) & 0xFF);
                    }
                    break;
            }
        }

        if (_outputBuffer.BufferedBytes == 0)
            Interlocked.Increment(ref _underruns);

        _outputBuffer.AddSamples(outBytes, 0, _mixBlockBytes);
    }

    public void Stop()
    {
        lock (_sync)
        {
            _running = false;
            _thread?.Join(2000);
            _thread = null;
            try
            {
                _output.Stop();
            }
            catch
            {
            }
        }
    }

    public void Dispose()
    {
        Stop();
        _output.Dispose();
        foreach (var state in _channels)
        {
            try
            {
                state.Channel.Dispose();
            }
            catch
            {
            }
        }
        _channels.Clear();
    }
}
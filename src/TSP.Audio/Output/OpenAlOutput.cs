using System.Runtime.InteropServices;
using Brutal.OpenAlApi;

namespace TSP.Audio.Output;

/// <summary>
///     OpenAL Soft output: one streaming source fed from a ring of buffers. Stereo, float32, 48 kHz — the
///     mixer's native format — so nothing is converted here.
/// </summary>
public sealed class OpenAlOutput : IAudioOutput
{
    private const int BufferCount = 4;

    private readonly Device _device;
    private readonly Context _context;
    private readonly AlSource _source;
    private readonly AlBuffer[] _buffers;
    private readonly AlBuffer[] _oneBuffer = new AlBuffer[1];
    private readonly AlSource[] _oneSource = new AlSource[1];

    private int _nextFill;
    private int _dequeue;
    private int _queued;
    private bool _started;
    private bool _disposed;

    public OpenAlOutput()
    {
        _device = Alc.OpenDevice();
        try
        {
            _context = _device.CreateContext();
            _context.MakeCurrent();
            _source = Al.GenSource();
            _buffers = Al.GenBuffers(BufferCount);

            // The mixer already did all panning/attenuation; the source just plays the stereo stream as-is.
            _source.SourceRelative = true;
            _source.Position = default;
            _source.Gain = 1f;
            Description = $"OpenAL ({_device.Specifier ?? "default"})";
        }
        catch
        {
            _device.Dispose();
            throw;
        }
    }

    public string Description { get; } = "OpenAL";

    public void Submit(float[] samples, int frames)
    {
        if (_disposed)
            return;

        int processed = _source.BuffersProcessed;
        for (int i = 0; i < processed && _queued > 0; i++)
        {
            _oneBuffer[0] = _buffers[_dequeue];
            _source.UnqueueBuffers(_oneBuffer);
            _dequeue = (_dequeue + 1) % BufferCount;
            _queued--;
        }

        if (_queued >= BufferCount)
        {
            // Device has not released a buffer yet: wait briefly (one block is ~10.7 ms).
            int spins = 0;
            while (_source.BuffersProcessed <= 0 && !_disposed)
            {
                Thread.Sleep(1);
                if (++spins > 2000)
                    return; // device is gone; drop the block instead of hanging the thread
            }

            if (_disposed)
                return;
            processed = _source.BuffersProcessed;
            for (int i = 0; i < processed && _queued > 0; i++)
            {
                _oneBuffer[0] = _buffers[_dequeue];
                _source.UnqueueBuffers(_oneBuffer);
                _dequeue = (_dequeue + 1) % BufferCount;
                _queued--;
            }
        }

        AlBuffer target = _buffers[_nextFill];
        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(samples.AsSpan(0, frames * AudioFormat.Channels));
        target.SetData(AlFormat.StereoFloat32, bytes, AudioFormat.SampleRate);

        _oneBuffer[0] = target;
        _source.QueueBuffers(_oneBuffer);
        _nextFill = (_nextFill + 1) % BufferCount;
        _queued++;

        if (!_started || _source.State != AlSourceState.Playing)
        {
            _source.Play();
            _started = true;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            _context.MakeCurrent();
            _source.Stop();
            _oneSource[0] = _source;
            Al.DeleteSources(_oneSource);
            Al.DeleteBuffers(_buffers);
            Context.MakeCurrent(null);
            _context.Dispose();
            _device.Dispose();
        }
        catch
        {
            // Best-effort teardown; nothing useful to do if the device already went away.
        }
    }
}

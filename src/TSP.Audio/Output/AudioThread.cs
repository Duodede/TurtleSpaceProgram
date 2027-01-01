namespace TSP.Audio.Output;

/// <summary>Dedicated realtime thread: pull a block from the mixer, push it to the output. Nothing else.</summary>
internal sealed class AudioThread
{
    private readonly Thread _thread;
    private readonly Action<float[], int> _render;
    private readonly IAudioOutput _output;
    private readonly float[] _buffer = new float[AudioFormat.BlockFrames * AudioFormat.Channels];
    private volatile bool _stop;

    public AudioThread(Action<float[], int> render, IAudioOutput output, Action<string> log)
    {
        _render = render;
        _output = output;
        _thread = new Thread(() => Run(log))
        {
            IsBackground = true,
            Name = "TSP.Audio",
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
    }

    private void Run(Action<string> log)
    {
        try
        {
            while (!_stop)
            {
                _render(_buffer, AudioFormat.BlockFrames);
                if (_stop)
                    break;
                _output.Submit(_buffer, AudioFormat.BlockFrames);
            }
        }
        catch (Exception ex)
        {
            log($"[audio] audio thread stopped: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public void StopAndJoin(int timeoutMs = 1500)
    {
        _stop = true;
        _thread.Join(timeoutMs);
    }
}

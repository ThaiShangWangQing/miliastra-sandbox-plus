using System.Threading.Channels;

// Never wait for disk IO on a WPF dispatcher. Bound both the number of
// queued records and the retained UTF-16 data, including exception logs.
internal sealed class EditorEventBuffer(int capacity = 8192, int byteLimit = 8 * 1024 * 1024)
{
    private readonly Channel<string> lines = Channel.CreateBounded<string>(
        new BoundedChannelOptions(capacity) { SingleReader = true, AllowSynchronousContinuations = false });
    private long retained;
    private long dropped;
    internal long QueuedBytes => Interlocked.Read(ref retained);
    internal long TakeDropped() => Interlocked.Exchange(ref dropped, 0);
    internal void Complete() => lines.Writer.TryComplete();
    internal ValueTask<bool> WaitAsync() => lines.Reader.WaitToReadAsync();

    internal bool TryWrite(string line)
    {
        long bytes = 2L * line.Length;
        if (Interlocked.Add(ref retained, bytes) <= byteLimit && lines.Writer.TryWrite(line)) return true;
        Interlocked.Add(ref retained, -bytes);
        Interlocked.Increment(ref dropped);
        return false;
    }

    internal bool TryRead(out string line)
    {
        if (!lines.Reader.TryRead(out line!)) return false;
        Interlocked.Add(ref retained, -2L * line.Length);
        return true;
    }
}

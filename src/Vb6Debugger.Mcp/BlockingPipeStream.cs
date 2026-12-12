namespace Vb6Debugger.Mcp;

/// <summary>
/// One direction of the in-memory link between the MCP server and the hosted DAP adapter.
///
/// Writes never block (the buffer is unbounded), so neither side can deadlock on a full pipe
/// while the other is busy. Reads block until data arrives or the writer calls
/// <see cref="CompleteWriting"/>, which the reader sees as end of stream. That is the only
/// reliable way to end the adapter's blocking read loop.
/// </summary>
internal sealed class BlockingPipeStream : Stream
{
    private readonly object _gate = new();
    private readonly Queue<byte[]> _chunks = new();
    private byte[]? _current;
    private int _offset;
    private bool _completed;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <summary>Signals end of stream to the reader. Further writes fail.</summary>
    public void CompleteWriting()
    {
        lock (_gate)
        {
            _completed = true;
            Monitor.PulseAll(_gate);
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (count == 0) return;
        var copy = new byte[count];
        Buffer.BlockCopy(buffer, offset, copy, 0, count);
        lock (_gate)
        {
            if (_completed) throw new IOException("pipe is closed");
            _chunks.Enqueue(copy);
            Monitor.PulseAll(_gate);
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (count == 0) return 0;
        lock (_gate)
        {
            while (true)
            {
                if (_current == null && _chunks.Count > 0)
                {
                    _current = _chunks.Dequeue();
                    _offset = 0;
                }
                if (_current != null)
                {
                    int n = Math.Min(count, _current.Length - _offset);
                    Buffer.BlockCopy(_current, _offset, buffer, offset, n);
                    _offset += n;
                    if (_offset >= _current.Length) _current = null;
                    return n;
                }
                if (_completed) return 0;
                Monitor.Wait(_gate);
            }
        }
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

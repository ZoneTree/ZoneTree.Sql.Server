using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Server;

/// <summary>
/// The rest of a query's rows, as PureGate.Socket's pull stream reads them: each read produces the next batch
/// only when the previous one has been taken, so the client's reading paces the statement. Each message is its
/// kind, the int32 length of its body, then the body:
/// <code>
/// batch = 1 batch
/// end   = 2 flags:u8 changes:varint lastInsertRowid:zigzag state:u8
/// error = 3 error
/// </code>
/// </summary>
sealed class CursorStream(ServerSession session, ServerStatement entry, int batchBytes) : Stream
{
  readonly WireBuffer buffer = new(4096);
  int read;
  bool more = true;

  public override bool CanRead => true;

  public override bool CanSeek => false;

  public override bool CanWrite => false;

  public override long Length => throw new NotSupportedException();

  public override long Position
  {
    get => throw new NotSupportedException();
    set => throw new NotSupportedException();
  }

  public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
  {
    if (destination.Length == 0)
      return 0;
    if (read >= buffer.Length)
    {
      if (!more)
        return 0;
      more = await session.NextCursorMessageAsync(entry, batchBytes, buffer, cancellationToken).ConfigureAwait(false);
      read = 0;
    }
    var count = Math.Min(destination.Length, buffer.Length - read);
    buffer.WrittenSpan.Slice(read, count).CopyTo(destination.Span);
    read += count;
    return count;
  }

  public override Task<int> ReadAsync(byte[] destination, int offset, int count, CancellationToken cancellationToken) =>
      ReadAsync(destination.AsMemory(offset, count), cancellationToken).AsTask();

  public override int Read(byte[] destination, int offset, int count) =>
      ReadAsync(destination.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

  public override void Flush()
  {
  }

  public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

  public override void SetLength(long value) => throw new NotSupportedException();

  public override void Write(byte[] source, int offset, int count) => throw new NotSupportedException();
}

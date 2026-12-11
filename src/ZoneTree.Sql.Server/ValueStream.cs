using System.Buffers.Binary;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Server;

/// <summary>
/// The bytes of a large value of the row a cursor stays on (value.stream), from an offset, as PureGate.Socket's
/// pull stream reads them: its flow control paces the reads, and each read takes the session's gate, so the
/// cursor stays on the row while it reads. Each message is its kind, the int32 length of its body, then the body:
/// <code>
/// bytes = 4 the value's next bytes
/// error = 3 error
/// </code>
/// The stream ends after the last bytes asked for, or after an error.
/// </summary>
sealed class ValueStream(ServerSession session, int number, int column, long start, long length) : Stream
{
  const int Header = 5;

  // A message the destination of a read could not take whole: an error, or bytes for a destination too small.
  byte[] pending;
  int pendingAt;
  int pendingEnd;

  /// <summary>The statement number whose cursor holds the row.</summary>
  public int Number => number;

  /// <summary>The value's column.</summary>
  public int Column => column;

  /// <summary>The cursor's <see cref="ServerStatement.SentRow"/> the stream reads from; 0 before the first read.</summary>
  public long Row { get; private set; }

  /// <summary>The stream has written its last message.</summary>
  public bool Finished { get; private set; }

  long position;
  long end;

  /// <summary>
  /// The first read found the row: the bytes run from the start for the length asked (0 for the rest), within the
  /// value's length.
  /// </summary>
  public void Start(long row, long valueLength)
  {
    Row = row;
    position = Math.Min(start, valueLength);
    end = length == 0 || length > valueLength - position ? valueLength : position + length;
    Finished = position >= end;
  }

  /// <summary>Writes the value's next bytes as a message; returns the bytes written.</summary>
  public int Write(ZoneTreeSqlStatement statement, Memory<byte> destination)
  {
    // PureGate.Socket reads in chunks of 64 KiB by default, so a message fits the destination.
    var direct = destination.Length > Header;
    var target = direct ? destination.Span : Pending(Header + (int)Math.Min(end - position, 64 * 1024));
    var n = (int)Math.Min(target.Length - Header, end - position);
    n = statement.ReadBytes(column, position, target.Slice(Header, n));
    if (n == 0)
    {
      // The value ended early: the client finds its bytes missing.
      Finished = true;
      return 0;
    }
    target[0] = (byte)StreamMessage.Bytes;
    BinaryPrimitives.WriteInt32LittleEndian(target[1..], n);
    position += n;
    Finished = position >= end;
    if (direct)
      return Header + n;
    pendingEnd = Header + n;
    return CopyPending(destination);
  }

  /// <summary>Writes an error as the stream's last message; returns the bytes written.</summary>
  public int Fail(Memory<byte> destination, Exception exception)
  {
    var output = new WireBuffer(128);
    output.WriteByte((byte)StreamMessage.Error);
    var lengthAt = output.Reserve(4);
    WireError.Write(output, exception);
    output.PatchInt32(lengthAt, output.Length - lengthAt - 4);
    pending = output.Array;
    pendingAt = 0;
    pendingEnd = output.Length;
    Finished = true;
    return CopyPending(destination);
  }

  Span<byte> Pending(int size)
  {
    if (pending == null || pending.Length < size)
      pending = new byte[size];
    pendingAt = 0;
    pendingEnd = 0;
    return pending.AsSpan(0, size);
  }

  int CopyPending(Memory<byte> destination)
  {
    var n = Math.Min(destination.Length, pendingEnd - pendingAt);
    pending.AsSpan(pendingAt, n).CopyTo(destination.Span);
    pendingAt += n;
    return n;
  }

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
    if (pendingAt < pendingEnd)
      return CopyPending(destination);
    if (Finished)
      return 0;
    return await session.NextValueMessageAsync(this, destination, cancellationToken).ConfigureAwait(false);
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

using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Text;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Client;

/// <summary>
/// A large value of the current row that the server sent as a reference (docs/protocol.md): the row holds its
/// length, and its bytes come through value.stream while the server's cursor stays on the row. The getters that
/// return a whole value read it once, into an array of its length, as the embedded API reads a value stored out of
/// row; ReadBytes, and the ADO.NET reader's GetBytes, GetChars and GetStream, read only the parts they ask for.
/// Once the reader leaves the row, reading it fails with <see cref="ZoneTreeSqlErrorCode.Misuse"/>, except through
/// a GetStream stream still open, which got the whole value as the reader left.
/// </summary>
sealed class RemoteValue(ClientExecution execution, int column, long length, int load)
{
  byte[] whole;
  ValueSource parts;
  RemoteText text;
  List<RemoteValueStream> streams;

  public int Column => column;

  public long Length => length;

  /// <summary>The whole value, once a getter read it; null before.</summary>
  public byte[] Whole => whole;

  // The reader is leaving the row and the server still holds it: the value is read whole for open streams.
  bool keeping;

  /// <summary>True while the reader is on the value's row, or leaving it with streams to keep.</summary>
  public bool IsCurrent => keeping || execution.IsOnRow(load);

  /// <summary>Reads the whole value, once; a getter's later calls take the same array.</summary>
  public byte[] ReadAll(CancellationToken cancellationToken)
  {
    if (whole != null)
      return whole;
    if (length > Array.MaxLength)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.TooBig, "string or blob too big");
    var array = GC.AllocateUninitializedArray<byte>((int)length);
    if (Wait(Parts.ReadAsync(0, array, cancellationToken)) != array.Length)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Protocol, "A large value ended before its length.");
    return whole = array;
  }

  /// <summary>True while a stream GetStream opened over the value is not disposed.</summary>
  public bool HasOpenStreams
  {
    get
    {
      if (streams == null)
        return false;
      foreach (var stream in streams)
      {
        if (!stream.IsDisposed)
          return true;
      }
      return false;
    }
  }

  /// <summary>
  /// The reader is leaving the row while streams over the value are open: they get the whole value now, as an
  /// embedded reader's open stream reads the rest of its value before the reader moves on, and read on from memory.
  /// </summary>
  public async ValueTask KeepStreamsAsync(CancellationToken cancellationToken)
  {
    if (!HasOpenStreams)
      return;
    if (whole == null)
    {
      keeping = true;
      try
      {
        if (length > Array.MaxLength)
          throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.TooBig, "string or blob too big");
        var array = GC.AllocateUninitializedArray<byte>((int)length);
        if (await Parts.ReadAsync(0, array, cancellationToken).ConfigureAwait(false) != array.Length)
          throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Protocol, "A large value ended before its length.");
        whole = array;
      }
      catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
      {
        // The streams cannot read on: a read reports why. A canceled move leaves the reader on the row instead.
        var failure = ExceptionDispatchInfo.Capture(e);
        foreach (var stream in streams)
          stream.Fail(failure);
        throw;
      }
      finally
      {
        keeping = false;
      }
    }
    foreach (var stream in streams)
      stream.Keep(whole);
  }

  /// <summary>Copies bytes from an offset, as GetBytes and ReadBytes do: sequential calls go on in one stream.</summary>
  public ValueTask<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken) =>
      Parts.ReadAsync(offset, destination, cancellationToken);

  /// <summary>The value's text, for GetChars: sequential calls decode it once.</summary>
  public RemoteText Text => text ??= new RemoteText(new ValueSource(execution, this), length);

  /// <summary>A stream over the value, reading apart from GetBytes and other streams.</summary>
  public Stream OpenStream()
  {
    var stream = new RemoteValueStream(new ValueSource(execution, this), length);
    (streams ??= []).Add(stream);
    return stream;
  }

  ValueSource Parts => parts ??= new ValueSource(execution, this);

  /// <summary>The reader leaves the row: the value's streams from the server close.</summary>
  public void Release()
  {
    parts?.Close();
    text?.Close();
    if (streams != null)
    {
      foreach (var stream in streams)
        stream.Release();
    }
  }

  /// <summary>Waits for a read, for the synchronous getters; the transport does not need the waiting thread.</summary>
  public static T Wait<T>(ValueTask<T> task) => task.IsCompletedSuccessfully ? task.Result : task.AsTask().GetAwaiter().GetResult();
}

/// <summary>
/// Reads a large value's bytes through value.stream, whose messages are a kind, an int32 length and a body: the
/// value's next bytes, or an error. A read that goes on where the last one ended goes on in its stream, or past
/// that stream's end in a stream to the value's end; any other read opens a stream for the bytes it asks for. So a
/// read of a part transfers that part, and sequential reads take two streams, paced by the transport's flow control.
/// </summary>
sealed class ValueSource(ClientExecution execution, RemoteValue value)
{
  readonly byte[] header = new byte[5];
  Stream stream;
  // The next byte the open stream holds, and where it ends.
  long position;
  long end;
  // The bytes left of the stream's current message.
  int left;

  public async ValueTask<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(offset);
    var count = (int)Math.Clamp(value.Length - offset, 0, destination.Length);
    if (count == 0)
      return 0;
    if (!value.IsCurrent)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Misuse, "The value's row is no longer current: the reader moved on.");
    var done = 0;
    try
    {
      while (done < count)
      {
        var at = offset + done;
        if (stream == null || at != position || position == end)
        {
          var to = stream != null && at == position ? value.Length : at + (count - done);
          Close();
          stream = await execution.OpenValueStreamAsync(value.Column, at, to - at, cancellationToken).ConfigureAwait(false);
          position = at;
          end = to;
        }
        if (left == 0)
          left = await ReadHeaderAsync(cancellationToken).ConfigureAwait(false);
        var n = (int)Math.Min(Math.Min(left, count - done), end - position);
        await stream.ReadExactlyAsync(destination.Slice(done, n), cancellationToken).ConfigureAwait(false);
        left -= n;
        position += n;
        done += n;
      }
    }
    catch (Exception e) when (e is not ZoneTreeSqlException and not OperationCanceledException)
    {
      Close();
      throw execution.ValueStreamFailed(e, cancellationToken);
    }
    catch
    {
      Close();
      throw;
    }
    return done;
  }

  /// <summary>Reads the header of the stream's next message; returns the length of the bytes it carries.</summary>
  async ValueTask<int> ReadHeaderAsync(CancellationToken cancellationToken)
  {
    await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
    var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
    switch ((StreamMessage)header[0])
    {
      case StreamMessage.Bytes when length > 0:
        return length;
      case StreamMessage.Error when length >= 0:
        {
          var body = new byte[length];
          await stream.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
          var reader = new WireReader(body);
          throw WireError.Read(ref reader);
        }
      default:
        throw new WireFormatException($"A value stream holds a malformed message of kind {header[0]}.");
    }
  }

  /// <summary>Closes the open stream: the server stops sending.</summary>
  public void Close()
  {
    var s = stream;
    stream = null;
    left = 0;
    s?.Dispose();
  }
}

/// <summary>
/// The characters of a large TEXT value by position, for GetChars, as ZoneTree.Sql's reader decodes text stored out
/// of row: its UTF-8 is decoded in blocks from the start, and a read at or after the end of the last one goes on
/// from there, so sequential reads decode the text once and transfer only the bytes up to the last character asked.
/// </summary>
sealed class RemoteText(ValueSource source, long length)
{
  const int BlockBytes = 64 * 1024;

  readonly Decoder decoder = new UTF8Encoding(false, false).GetDecoder();

  readonly byte[] bytes = new byte[BlockBytes];

  char[] block = new char[BlockBytes + 2];

  // The position of block[0] in the text, in UTF-16 units.
  long blockStart;

  int blockLength;

  // The next byte to decode.
  long nextByte;

  long totalChars = -1;

  /// <summary>Decodes the next block; false at the end of the text.</summary>
  bool NextBlock(CancellationToken cancellationToken)
  {
    if (nextByte >= length)
      return false;
    var n = (int)Math.Min(BlockBytes, length - nextByte);
    Fill(nextByte, bytes.AsMemory(0, n), cancellationToken);
    nextByte += n;
    var flush = nextByte >= length;
    var needed = decoder.GetCharCount(bytes, 0, n, flush: false) + 2;
    if (block.Length < needed)
      block = new char[needed];
    blockStart += blockLength;
    blockLength = decoder.GetChars(bytes, 0, n, block, 0, flush);
    return true;
  }

  void Fill(long offset, Memory<byte> destination, CancellationToken cancellationToken)
  {
    if (RemoteValue.Wait(source.ReadAsync(offset, destination, cancellationToken)) != destination.Length)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Protocol, "A large value ended before its length.");
  }

  void Restart()
  {
    decoder.Reset();
    blockStart = 0;
    blockLength = 0;
    nextByte = 0;
  }

  /// <summary>The length of the text in UTF-16 units: reads and decodes all of it, once.</summary>
  public long CharCount(CancellationToken cancellationToken)
  {
    if (totalChars >= 0)
      return totalChars;
    // Decoded, not counted: Decoder.GetCharCount keeps no state, so it would count a character that a block
    // boundary splits as invalid bytes on both sides.
    var counter = new UTF8Encoding(false, false).GetDecoder();
    var buffer = new byte[BlockBytes];
    var chars = new char[BlockBytes + 4];
    long count = 0;
    for (long at = 0; at < length; at += BlockBytes)
    {
      var n = (int)Math.Min(BlockBytes, length - at);
      Fill(at, buffer.AsMemory(0, n), cancellationToken);
      count += counter.GetChars(buffer, 0, n, chars, 0, flush: at + n >= length);
    }
    return totalChars = count;
  }

  /// <summary>Copies up to destination.Length characters from a position; returns how many.</summary>
  public int Read(long position, Span<char> destination, CancellationToken cancellationToken)
  {
    if (position < blockStart)
      Restart();
    var copied = 0;
    while (copied < destination.Length)
    {
      var at = position + copied;
      if (at >= blockStart + blockLength)
      {
        if (!NextBlock(cancellationToken))
          break;
        continue;
      }
      var within = (int)(at - blockStart);
      var n = Math.Min(destination.Length - copied, blockLength - within);
      block.AsSpan(within, n).CopyTo(destination[copied..]);
      copied += n;
    }
    return copied;
  }

  public void Close() => source.Close();
}

/// <summary>
/// A read-only, seekable stream over a large value, for GetStream: it reads from the server as it is read, in a
/// stream of its own. When the reader leaves the value's row with the stream open, the stream gets the whole value
/// first and reads on from memory, as an embedded reader's does.
/// </summary>
sealed class RemoteValueStream(ValueSource source, long length) : Stream
{
  long position;
  bool disposed;
  byte[] kept;
  ExceptionDispatchInfo failure;

  public bool IsDisposed => disposed;

  /// <summary>The stream reads on from the whole value: the reader left its row.</summary>
  public void Keep(byte[] whole) => kept ??= whole;

  /// <summary>Reading the whole value failed as the reader left its row: reads report why.</summary>
  public void Fail(ExceptionDispatchInfo failure) => this.failure ??= failure;

  public override bool CanRead => !disposed;

  public override bool CanSeek => !disposed;

  public override bool CanWrite => false;

  public override long Length => length;

  public override long Position
  {
    get => position;
    set
    {
      ArgumentOutOfRangeException.ThrowIfNegative(value);
      position = value;
    }
  }

  public override int Read(byte[] buffer, int offset, int count) =>
      RemoteValue.Wait(ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None));

  public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
  {
    ObjectDisposedException.ThrowIf(disposed, this);
    failure?.Throw();
    int n;
    if (kept != null)
    {
      n = (int)Math.Clamp(kept.LongLength - position, 0, buffer.Length);
      if (n > 0)
        kept.AsSpan((int)position, n).CopyTo(buffer.Span);
    }
    else
      n = await source.ReadAsync(position, buffer, cancellationToken).ConfigureAwait(false);
    position += n;
    return n;
  }

  public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
      ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

  public override long Seek(long offset, SeekOrigin origin)
  {
    Position = origin switch
    {
      SeekOrigin.Begin => offset,
      SeekOrigin.Current => position + offset,
      _ => length + offset,
    };
    return position;
  }

  public override void Flush()
  {
  }

  public override void SetLength(long value) => throw new NotSupportedException("The stream is read-only.");

  public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("The stream is read-only.");

  /// <summary>The reader left the value's row: the stream from the server closes, and reading fails from now on.</summary>
  public void Release() => source.Close();

  protected override void Dispose(bool disposing)
  {
    disposed = true;
    source.Close();
    base.Dispose(disposing);
  }
}

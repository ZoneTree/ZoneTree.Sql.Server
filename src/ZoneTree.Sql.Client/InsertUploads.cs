using System.Collections.Concurrent;
using System.Text;
using PureGate.Socket.Handling;
using PureGate.Socket.Protocol;
using PureGate.Socket.Transport;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Client;

public sealed partial class ZoneTreeSqlClientSession
{
  /// <summary>
  /// Streams consecutive single-line INSERTs without RETURNING in the current transaction.
  /// The callback supplies one statement, or null for end of input.
  /// It can be read ahead on a transport worker. The result gives the successfully executed
  /// prefix and the error of the next statement, if any. Transport failures throw and must
  /// never be retried blindly. The caller owns commit and rollback.
  /// </summary>
  public ValueTask<(long Completed, ZoneTreeSqlException Error)> ImportInsertsAsync(
      Func<string> readLine, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(readLine);
    return ImportInsertLinesAsync(() => readLine()?.AsMemory(), cancellationToken);
  }

  /// <summary>
  /// Streams INSERTs like <see cref="ImportInsertsAsync"/>. The callback may reuse the
  /// returned memory on its next invocation. Return null at the end of the stream.
  /// </summary>
  public async ValueTask<(long Completed, ZoneTreeSqlException Error)> ImportInsertLinesAsync(
      Func<ReadOnlyMemory<char>?> readLine, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(readLine);
    if (!InTransaction || ResetPending)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Misuse, "Streaming inserts requires an open transaction.");
    var request = BeginRequest();
    try
    {
      using var upload = new InsertUpload(readLine);
      var id = Client.Uploads.Register(Peer, upload);
      try
      {
        request.WriteVarint(id);
        var result = await ZoneTreeSqlClient.RequestAsync(Peer, WireProtocol.Service, WireProtocol.ImportInserts,
            request, cancellationToken).ConfigureAwait(false);
        var reader = ZoneTreeSqlClient.OpenResponse(result.Payload.Span);
        var state = reader.ReadByte();
        var changes = (long)reader.ReadVarint();
        var rowid = reader.ReadZigzag();
        var completed = (long)reader.ReadVarint();
        var failed = reader.ReadByte();
        var error = failed == 0 ? null : WireError.Read(ref reader);
        if (failed > 1 || !reader.End || completed < 0 || !upload.Matches(completed, error != null))
          throw new WireFormatException("Invalid insert stream response.");
        InTransaction = (state & (byte)SessionState.InTransaction) != 0;
        Changes = changes;
        LastInsertRowid = rowid;
        return (completed, error);
      }
      finally
      {
        Client.Uploads.Remove(Peer, id);
      }
    }
    catch (WireFormatException e)
    {
      Failed(e);
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Protocol, e.Message, e);
    }
    catch (Exception e)
    {
      Failed(e);
      throw;
    }
    finally
    {
      EndRequest();
    }
  }
}

/// <summary>One-shot streams. A server can only pull the offer on its own peer, never open a client path.</summary>
sealed class InsertUploads : ISocketPeerHandler
{
  readonly ConcurrentDictionary<(SocketPeer, ulong), InsertUpload> offers = new();
  long nextId;

  public ulong Register(SocketPeer peer, InsertUpload upload)
  {
    var id = (ulong)Interlocked.Increment(ref nextId);
    offers[(peer, id)] = upload;
    return id;
  }

  public void Remove(SocketPeer peer, ulong id) => offers.TryRemove((peer, id), out _);

  public ValueTask<SocketResponse> HandleRequestAsync(SocketPeer peer, SocketRequest request, CancellationToken cancellationToken) =>
      ValueTask.FromResult(SocketResponse.Failed(SocketProtocolError.UnsupportedOperation, "Unsupported client request."));

  public ValueTask<SocketStreamResponse> HandleStreamAsync(SocketPeer peer, SocketStreamRequest request, CancellationToken cancellationToken)
  {
    if (request.Service == WireProtocol.Service && request.Operation == WireProtocol.InsertStream)
    {
      var reader = new WireReader(request.Payload.Span);
      var id = reader.ReadVarint();
      if (reader.End && offers.TryRemove((peer, id), out var upload))
        return ValueTask.FromResult(SocketStreamResponse.Success(upload));
    }
    return ValueTask.FromResult(SocketStreamResponse.Failed(SocketProtocolError.UnsupportedOperation, "Unknown insert stream."));
  }
}

/// <summary>Encode into the transport's own buffer. Only a line crossing a frame needs a second buffer.</summary>
sealed class InsertUpload(Func<ReadOnlyMemory<char>?> readLine) : Stream
{
  readonly Lock gate = new();
  ReadOnlyMemory<char> pending;
  byte[] split;
  int start;
  int end;
  long lines;
  bool eof;
  bool closed;

  public bool Matches(long completed, bool failed)
  {
    lock (gate)
      return failed ? completed < lines : eof && completed == lines;
  }

  public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
  {
    cancellationToken.ThrowIfCancellationRequested();
    return ValueTask.FromResult(Read(buffer.Span));
  }

  public override int Read(Span<byte> buffer)
  {
    lock (gate)
    {
      if (closed || eof)
        return 0;
      var written = 0;
      while (written < buffer.Length)
      {
        if (start < end)
        {
          var take = Math.Min(end - start, buffer.Length - written);
          split.AsSpan(start, take).CopyTo(buffer[written..]);
          written += take;
          start += take;
          continue;
        }
        if (pending.IsEmpty)
        {
          var input = readLine();
          if (!input.HasValue)
          {
            eof = true;
            break;
          }
          var line = input.Value;
          if (line.IsEmpty || line.Span.ContainsAny('\r', '\n'))
            throw new ArgumentException("Expected a single nonempty INSERT line.");
          ++lines;
          if (line.Length <= (buffer.Length - written - 1) / 3)
          {
            written += Encoding.UTF8.GetBytes(line.Span, buffer[written..]);
            buffer[written++] = (byte)'\n';
            continue;
          }
          pending = line;
        }

        // Encode a long line in bounded chunks, keeping surrogate pairs together.
        const int chunk = 4096;
        split ??= new byte[3 * chunk + 1];
        var count = Math.Min(pending.Length, chunk);
        if (count < pending.Length && char.IsHighSurrogate(pending.Span[count - 1]))
          --count;
        start = 0;
        end = Encoding.UTF8.GetBytes(pending.Span[..count], split);
        pending = pending[count..];
        if (pending.IsEmpty)
        {
          pending = default;
          split[end++] = (byte)'\n';
        }
      }
      return written;
    }
  }

  protected override void Dispose(bool disposing)
  {
    // A cancelled server request can finish before the producer. Stop reads before
    // returning the file to the caller, including a callback currently in progress.
    lock (gate)
      closed = true;
    base.Dispose(disposing);
  }

  public override bool CanRead => true;
  public override bool CanSeek => false;
  public override bool CanWrite => false;
  public override long Length => throw new NotSupportedException();
  public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
  public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
  public override void Flush() { }
  public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
  public override void SetLength(long value) => throw new NotSupportedException();
  public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

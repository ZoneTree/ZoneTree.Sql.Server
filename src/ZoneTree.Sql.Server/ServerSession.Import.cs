using System.Buffers;
using System.Diagnostics;
using System.Text;
using PureGate.Socket.Protocol;
using ZoneTree.Sql.Execution;
using ZoneTree.Sql.Parsing;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Server;

sealed partial class ServerSession
{
  static readonly UTF8Encoding StrictUtf8 = new(false, true);
  volatile CancellationTokenSource importCancellation;

  void CancelImport()
  {
    // KILL SESSION must also stop a blocked read, where Sql.Interrupt alone has no effect.
    try { importCancellation?.Cancel(); }
    catch (ObjectDisposedException) { }
  }

  public async ValueTask<SocketResponse> ImportInsertsAsync(ulong upload, CancellationToken cancellationToken)
  {
    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
      importCancellation = stop;
      if (closed)
        throw Ended();
      if (!Sql.InTransaction)
        throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Misuse, "Streaming inserts requires an open transaction.");

      runningSince = Stopwatch.GetTimestamp();
      runningSql = "INSERT (stream)";
      rowsSent = statementsRun = 0;
      failure = null;
      var request = new WireBuffer(16);
      request.WriteVarint(upload);
      stop.CancelAfter(TimeSpan.FromSeconds(30));
      await using var stream = await Connection.Peer.OpenStreamAsync(WireProtocol.Service,
          WireProtocol.InsertStream, request, stop.Token).ConfigureAwait(false);
      using var interrupt = stop.Token.Register(static s => ((ZoneTreeSqlSession)s).Interrupt(), Sql);
      var error = await ReadInsertsAsync(stream, stop).ConfigureAwait(false);
      if (closed)
        throw Ended();
      if (!Sql.InTransaction)
        transactionSince = 0;
      var result = new WireBuffer(64);
      result.WriteByte((byte)WireStatus.Ok);
      result.WriteByte((byte)(Sql.InTransaction ? SessionState.InTransaction : SessionState.None));
      result.WriteVarint(Sql.Changes);
      result.WriteZigzag(Sql.LastInsertRowid);
      result.WriteVarint(statementsRun);
      result.WriteByte(error == null ? (byte)0 : (byte)1);
      if (error != null)
      {
        Failed(error);
        WireError.Write(result, error);
        ++statementsRun;
      }
      return SocketResponse.Success(SqlWireCodec.Instance, result);
    }
    catch (Exception e)
    {
      Failed(e);
      return ServerConnection.Failure(closed ? Ended() : e);
    }
    finally
    {
      importCancellation = null;
      if (runningSql != null)
        Report();
      runningSql = null;
      gate.Release();
    }
  }

  async ValueTask<ZoneTreeSqlException> ReadInsertsAsync(Stream stream, CancellationTokenSource stop)
  {
    var token = stop.Token;
    using var inserts = new InsertBatch();
    void Flush()
    {
      if (inserts.Count == 0)
        return;
      var prepared = inserts.PrepareStreamBatch(Sql);
      for (var i = 0; i < inserts.Count; i++)
      {
        token.ThrowIfCancellationRequested();
        if (inserts.TryBind(i, prepared))
          prepared.Execute();
        else
        {
          ref var row = ref inserts.Rows[i];
          using var statement = row.Syntax == null ? Sql.Prepare(row.Sql) : new ZoneTreeSqlStatement(Sql, row.Sql, row.Syntax);
          if (statement.Syntax is not InsertStatement { Returning: null })
            throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Misuse, "Expected one INSERT without RETURNING.");
          statement.Execute();
        }
        ++statementsRun;
      }
      inserts.Clear();
    }

    var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
    try
    {
      // Only a record crossing a read needs assembly. Scan each byte once, even
      // when a single value spans many frames or a UTF-8 character is split.
      var pending = new WireBuffer();
      while (true)
      {
        stop.CancelAfter(TimeSpan.FromSeconds(30));
        var n = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
        stop.CancelAfter(Timeout.InfiniteTimeSpan);
        if (n == 0)
        {
          if (pending.Length != 0)
            throw new WireFormatException("Truncated INSERT line.");
          Flush();
          return null;
        }
        var input = buffer.AsSpan(0, n);
        int length;
        while ((length = input.IndexOf((byte)'\n')) >= 0)
        {
          if (pending.Length != 0)
          {
            pending.WriteBytes(input[..length]);
            inserts.Add(StrictUtf8.GetString(pending.WrittenSpan));
            pending.Clear();
          }
          else
          {
            if (length == 0)
              throw new WireFormatException("Empty INSERT line.");
            inserts.Add(StrictUtf8.GetString(input[..length]));
          }
          if (inserts.Full)
            Flush();
          input = input[(length + 1)..];
        }
        pending.WriteBytes(input);
      }
    }
    catch (ZoneTreeSqlException e)
    {
      return e;
    }
    catch (DecoderFallbackException)
    {
      throw new WireFormatException("Invalid UTF-8 in INSERT stream.");
    }
    finally
    {
      ArrayPool<byte>.Shared.Return(buffer);
    }
  }
}

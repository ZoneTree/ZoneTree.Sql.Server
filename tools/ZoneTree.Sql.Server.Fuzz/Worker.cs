using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using PureGate.Socket.Protocol;
using PureGate.Socket.Transport;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Server.Fuzz;

readonly record struct Reply(bool Succeeded, string ErrorCode, string ErrorMessage, byte[] Payload);

readonly record struct StreamReply(bool Succeeded, string ErrorCode, string ErrorMessage, Stream Stream);

/// <summary>Where a worker's frames go: the server's request handler itself, or a PureGate.Socket connection.</summary>
abstract class Target
{
  public abstract ValueTask<Reply> RequestAsync(string service, string operation, byte[] payload, TimeSpan timeout, CancellationToken cancellationToken);

  public abstract ValueTask<StreamReply> OpenStreamAsync(string service, string operation, byte[] payload, TimeSpan timeout, CancellationToken cancellationToken);

  public abstract ValueTask DisposeAsync();

  protected static byte[] Array(ReadOnlyMemory<byte> payload) =>
      MemoryMarshal.TryGetArray(payload, out var segment) && segment.Offset == 0 && segment.Count == segment.Array.Length
          ? segment.Array
          : payload.ToArray();
}

/// <summary>
/// The server's handler of one connection, called directly: no transport, so frames cost what the server's own code
/// costs. The connection is real (a SCRAM login over loopback TCP) and stays open and idle.
/// </summary>
sealed class HandlerTarget(ServerConnection connection, SocketPeer peer) : Target
{
  long ids;

  public override async ValueTask<Reply> RequestAsync(string service, string operation, byte[] payload, TimeSpan timeout, CancellationToken cancellationToken)
  {
    var response = await connection.HandleRequestAsync(new SocketRequest(Interlocked.Increment(ref ids), service, operation, payload), cancellationToken);
    // A response's payload is read now, as PureGate.Socket reads it once the handler returns.
    return new Reply(response.Succeeded, response.ErrorCode, response.ErrorMessage, response.Succeeded ? Array(response.Payload) : null);
  }

  public override async ValueTask<StreamReply> OpenStreamAsync(string service, string operation, byte[] payload, TimeSpan timeout, CancellationToken cancellationToken)
  {
    var response = await connection.HandleStreamAsync(new SocketStreamRequest(Interlocked.Increment(ref ids), service, operation, payload), cancellationToken);
    return new StreamReply(response.Succeeded, response.ErrorCode, response.ErrorMessage, response.Stream);
  }

  public override ValueTask DisposeAsync() => peer.DisposeAsync();
}

/// <summary>A PureGate.Socket connection to the server, over TCP or the Unix socket.</summary>
sealed class SocketTarget(SocketPeer peer) : Target
{
  public SocketPeer Peer => peer;

  public override async ValueTask<Reply> RequestAsync(string service, string operation, byte[] payload, TimeSpan timeout, CancellationToken cancellationToken)
  {
    try
    {
      var result = await peer.RequestAsync(service, operation, payload, timeout, null, cancellationToken);
      return new Reply(result.Succeeded, result.ErrorCode, result.ErrorMessage, result.Succeeded ? Array(result.Payload) : null);
    }
    catch (SocketProtocolException e)
    {
      return new Reply(false, e.ErrorCode, e.Message, null);
    }
  }

  public override async ValueTask<StreamReply> OpenStreamAsync(string service, string operation, byte[] payload, TimeSpan timeout, CancellationToken cancellationToken)
  {
    try
    {
      return new StreamReply(true, null, null, await peer.OpenStreamAsync(service, operation, payload, timeout, cancellationToken));
    }
    catch (SocketProtocolException e)
    {
      return new StreamReply(false, e.ErrorCode, e.Message, null);
    }
  }

  public override ValueTask DisposeAsync() => peer.DisposeAsync();
}

/// <summary>
/// A fuzzing worker: its own connections (one as its user, one as an administrator), its own client model, its own
/// random numbers from the run's seed, so that its frames are the same in every run with that seed.
/// </summary>
sealed class Worker
{
  static readonly HashSet<(string, string)> KnownRequests =
  [
    (WireProtocol.Service, WireProtocol.Hello), (WireProtocol.Service, WireProtocol.OpenSession), (WireProtocol.Service, WireProtocol.Execute),
    (WireProtocol.ControlService, WireProtocol.CloseSession), (WireProtocol.ControlService, WireProtocol.CloseCursor),
    .. Requests.AdminOperations.Where(o => o != "admin.nope" && o != "admin.").Select(o => (WireProtocol.ControlService, o)),
  ];

  static readonly HashSet<(string, string)> KnownStreams = [(WireProtocol.Service, WireProtocol.CursorStream), (WireProtocol.Service, WireProtocol.ValueStream)];

  public readonly int Index;
  readonly Run run;
  readonly FuzzServer fuzz;
  readonly Rng rng;
  readonly FuzzClient client;
  readonly bool socket;
  readonly string user;
  readonly Dictionary<string, long> tally = [];
  public readonly Slot[] Slots = [new(), new()];
  public readonly FrameLog Log = new();
  Target sql;
  Target admin;
  // A disconnect the worker made on purpose: the failures of the requests it cut are expected.
  bool cutting;
  long frames;
  // With --trace, every frame the worker sends, and its answer; with --replay, the frames it sends instead of its own.
  readonly StreamWriter trace;
  readonly Queue<Frame> replay;
  readonly Dictionary<long, long> sessionMap = [];

  public Worker(int index, Run run, FuzzServer fuzz, bool socket)
  {
    Index = index;
    this.run = run;
    this.fuzz = fuzz;
    this.socket = socket;
    rng = new Rng(Rng.Derive(run.Options.Seed, index));
    user = FuzzServer.WorkerUsers[index % FuzzServer.WorkerUsers.Length];
    // SHUTDOWN only from a user that is never an administrator, so the server refuses it.
    client = new FuzzClient(rng, new SqlCorpus(index, run.Options.MaxNesting, shutdown: user is "writer" or "reader" or "owner"));
    if (run.Options.Trace)
      trace = new StreamWriter(Path.Combine(run.Directory, $"trace-{run.Options.Seed}-{(socket ? "socket" : "handler")}-w{index}.txt"));
    if (run.Options.Replay != null)
      replay = new Queue<Frame>(ReadTrace(run.Options.Replay));
  }

  /// <summary>The frames of a trace, as --trace wrote them: tab-separated fields, the payload in hex.</summary>
  static IEnumerable<Frame> ReadTrace(string path)
  {
    foreach (var line in File.ReadLines(path))
    {
      var f = line.Split('\t');
      if (f.Length < 7)
        continue;
      yield return new Frame
      {
        Kind = KindOf(f[2]),
        Service = f[1],
        Operation = f[2],
        Stream = f[3].Contains('S'),
        Admin = f[3].Contains('A'),
        Valid = f[3].Contains('V'),
        ReadChunk = int.Parse(f[4]),
        ReadLimit = int.Parse(f[5]),
        Payload = Convert.FromHexString(f[6]),
        Recorded = f.Length > 7 && f[7].StartsWith("ok session ", StringComparison.Ordinal) ? long.Parse(f[7]["ok session ".Length..]) : 0,
      };
    }
  }

  static FrameKind KindOf(string operation) => operation switch
  {
    WireProtocol.Hello => FrameKind.Hello,
    WireProtocol.OpenSession => FrameKind.Open,
    WireProtocol.Execute => FrameKind.Execute,
    WireProtocol.CloseSession => FrameKind.CloseSession,
    WireProtocol.CloseCursor => FrameKind.CloseCursor,
    WireProtocol.CursorStream => FrameKind.CursorStream,
    WireProtocol.ValueStream => FrameKind.ValueStream,
    _ => operation.StartsWith(WireProtocol.AdminPrefix, StringComparison.Ordinal) ? FrameKind.Admin : FrameKind.Unknown,
  };

  public async Task ConnectAsync()
  {
    sql = await ConnectAsync(user);
    admin = await ConnectAsync("admin");
  }

  async Task<Target> ConnectAsync(string name)
  {
    try
    {
      return await ConnectAsUserAsync(name);
    }
    catch (Exception) when (name.StartsWith('u'))
    {
      // An administrator removed the user, or gave it another password: the worker logs in as a writer instead.
      return await ConnectAsUserAsync("writer");
    }
  }

  async Task<Target> ConnectAsUserAsync(string name)
  {
    if (!socket)
    {
      var (connection, peer) = await fuzz.ConnectHandlerAsync(name);
      return new HandlerTarget(connection, peer);
    }
    EndPoint endpoint = (Index + name.Length) % 2 == 0 ? fuzz.Tcp : fuzz.Unix;
    return new SocketTarget(await new PureGate.Socket.Transport.SocketConnector(FuzzServer.ClientFabric(name)).ConnectAsync(endpoint, handler: null));
  }

  public async Task DisposeAsync()
  {
    if (trace != null)
      await trace.DisposeAsync();
    if (sql != null)
      await sql.DisposeAsync();
    if (admin != null)
      await admin.DisposeAsync();
  }

  void Count(string key)
  {
    lock (tally)
      tally[key] = tally.GetValueOrDefault(key) + 1;
  }

  public async Task RunAsync()
  {
    try
    {
      while (true)
      {
        if (replay != null)
        {
          if (!replay.TryDequeue(out var next) || !run.Take(1, out _))
            break;
          Remap(next);
          await SendAsync(next, frames++, 0, check: true, Timeout.InfiniteTimeSpan, default);
          Interlocked.Increment(ref run.Done);
          continue;
        }
        var pair = rng.Chance(3);
        if (!run.Take(pair ? 2 : 1, out _))
          break;
        // The worker's own frame number: a run of this worker alone, with the same seed, makes the same frames.
        var iteration = frames;
        frames += pair ? 2 : 1;
        if (socket && await ChaosAsync(iteration))
        {
          if (pair)
            await SendAsync(client.Next(), iteration + 1, 0, check: true, Timeout.InfiniteTimeSpan, default);
        }
        else if (pair)
        {
          var first = client.Next();
          var second = client.Beside(first);
          // Two executions of one session at once break the protocol's order (one request at a time per session):
          // the server must survive it, but each response may be the other's.
          var check = !(first.Kind == FrameKind.Execute && second.Kind == FrameKind.Execute && first.Session == second.Session);
          await Task.WhenAll(SendAsync(first, iteration, 0, check, Timeout.InfiniteTimeSpan, default),
              SendAsync(second, iteration + 1, 1, check, Timeout.InfiniteTimeSpan, default));
        }
        else
          await SendAsync(client.Next(), iteration, 0, check: true, Timeout.InfiniteTimeSpan, default);
        Interlocked.Add(ref run.Done, pair ? 2 : 1);
        if (client.FailedOpens >= 20 && client.Sessions.Count == 0)
        {
          // The user can open no session: the worker connects again, as a writer when its own user is gone.
          await sql.DisposeAsync();
          sql = await ConnectAsync(user);
          client.FailedOpens = 0;
          Count("connected again: no session would open");
        }
      }
    }
    catch (Exception e)
    {
      run.Fail("worker failed", e.ToString(), Index, -1, null, Log);
    }
    finally
    {
      run.Merge(tally);
    }
  }

  async Task SendAsync(Frame frame, long iteration, int slotIndex, bool check, TimeSpan deadline, CancellationToken cancel)
  {
    var target = frame.Admin ? admin : sql;
    Log.Add(iteration, frame);
    var slot = Slots[slotIndex];
    slot.Begin(frame, iteration);
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
    timeout.CancelAfter(run.Options.SoftTimeoutMs);
    var witness = new Unexpected.Witness();
    Unexpected.Current.Value = witness;
    var started = Environment.TickCount64;
    string result;
    try
    {
      result = frame.Stream
          ? await StreamAsync(target, frame, check, deadline, timeout.Token)
          : await RequestAsync(target, frame, check, deadline, timeout.Token);
    }
    catch (Violation e) when (e.Message.StartsWith("an Internal error", StringComparison.Ordinal)
        && (socket ? KnownBugs.Take(e.Message) : KnownBugs.Find(witness)) is { } known)
    {
      result = "known: " + e.Message;
      Count("known " + known);
    }
    catch (Violation e)
    {
      result = "violation: " + e.Message;
      run.Fail("malformed response", e.Message, Index, iteration, frame, Log);
    }
    catch (OperationCanceledException) when (timeout.IsCancellationRequested)
    {
      result = "cancelled";
      Count(cancel.IsCancellationRequested ? "cancelled by the client" : "cancelled at the soft timeout");
      Uncertain(frame);
    }
    catch (Exception e) when (socket && cutting)
    {
      result = e.GetType().Name;
      Count("cut: " + e.GetType().Name);
    }
    catch (Exception e)
    {
      result = e.GetType().Name;
      run.Fail(socket ? "transport failure" : "handler threw", $"{e.GetType().Name}: {e.Message}\n{e}", Index, iteration, frame, Log);
      Uncertain(frame);
    }
    finally
    {
      slot.End();
    }
    var elapsed = Environment.TickCount64 - started;
    if (elapsed >= 1000)
    {
      // Which statements are slow under the load, by their text's start.
      var sql = frame.Items?.Find(i => i.Sql != null)?.Sql;
      Count($"slow frame (1 s or more): {frame.Operation} {sql?[..Math.Min(60, sql.Length)]}");
    }
    else if (elapsed >= 100)
      Count($"slow frame (100 ms or more): {frame.Operation}");
    Log.Result(frame, result);
    if (trace != null)
    {
      lock (trace)
      {
        trace.WriteLine($"{iteration}\t{frame.Service}\t{frame.Operation}\t{(frame.Stream ? "S" : "")}{(frame.Admin ? "A" : "")}{(frame.Valid ? "V" : "")}\t"
            + $"{frame.ReadChunk}\t{frame.ReadLimit}\t{Convert.ToHexString(frame.Payload)}\t{result}");
      }
    }
  }

  /// <summary>A frame whose effect the client cannot know: its session is closed next, as a client closes one it lost track of.</summary>
  void Uncertain(Frame frame)
  {
    lock (client)
    {
      if (frame.Session != null)
        frame.Session.Ended = true;
    }
  }

  static bool Known(Frame frame) => frame.Stream ? KnownStreams.Contains((frame.Service, frame.Operation)) : KnownRequests.Contains((frame.Service, frame.Operation));

  static bool AdminLike(Frame frame) =>
      !frame.Stream && frame.Service == WireProtocol.ControlService && frame.Operation.StartsWith(WireProtocol.AdminPrefix, StringComparison.Ordinal);

  /// <summary>The transport's errors a socket client may get without the server failing: its own cancels and deadlines, and memory it was refused.</summary>
  bool Expected(string code, TimeSpan deadline, CancellationToken cancellationToken) =>
      socket && (code == SocketProtocolError.Overloaded
          || code is SocketProtocolError.Cancelled or SocketProtocolError.Timeout && (deadline != Timeout.InfiniteTimeSpan || cancellationToken.IsCancellationRequested)
          || cutting && code == SocketProtocolError.ConnectionClosed);

  async Task<string> RequestAsync(Target target, Frame frame, bool check, TimeSpan deadline, CancellationToken cancellationToken)
  {
    var reply = await target.RequestAsync(frame.Service, frame.Operation, frame.Payload, deadline, cancellationToken);
    if (!reply.Succeeded)
    {
      Count($"refused: {reply.ErrorCode}");
      if (reply.ErrorCode == SocketProtocolError.UnsupportedOperation && (!Known(frame) || AdminLike(frame)))
        return reply.ErrorCode;
      if (Expected(reply.ErrorCode, deadline, cancellationToken))
      {
        Uncertain(frame);
        return reply.ErrorCode;
      }
      if (socket && reply.ErrorCode == SocketProtocolError.ConnectionClosed)
        await ReconnectAsync(frame);
      throw new Violation($"{frame.Service}.{frame.Operation} failed in the transport: {reply.ErrorCode}: {reply.ErrorMessage}");
    }
    if (!Known(frame) && !AdminLike(frame))
      throw new Violation($"the unknown operation {frame.Service}.{frame.Operation} succeeded");
    // Two executions of one session at once share the session's response buffer: neither response can be checked.
    if (!check)
      return "unchecked";
    var outcome = Checks.Response(frame.Service, frame.Operation, reply.Payload);
    var kind = outcome.Error is { } code ? $"error {code}" : "ok";
    Count($"{frame.Operation}: {kind}");
    lock (client)
      client.Observe(frame, outcome);
    if (frame.Kind == FrameKind.Open && outcome.Ok)
    {
      // A replay maps the sessions of the trace to its own; the trace says which session each open made.
      if (frame.Recorded > 0)
        sessionMap[frame.Recorded] = outcome.Session;
      return $"ok session {outcome.Session}";
    }
    return kind;
  }

  async Task<string> StreamAsync(Target target, Frame frame, bool check, TimeSpan deadline, CancellationToken cancellationToken)
  {
    var reply = await target.OpenStreamAsync(frame.Service, frame.Operation, frame.Payload, deadline, cancellationToken);
    if (!reply.Succeeded)
    {
      Count($"stream refused: {reply.ErrorCode}");
      // A stream cannot carry its error before it starts: the server refuses it as failed, with the error's message.
      var expected = Known(frame) ? reply.ErrorCode == SocketProtocolError.HandlerFailed : reply.ErrorCode == SocketProtocolError.UnsupportedOperation;
      if (!expected && !Expected(reply.ErrorCode, deadline, cancellationToken))
      {
        if (socket && reply.ErrorCode == SocketProtocolError.ConnectionClosed)
          await ReconnectAsync(frame);
        throw new Violation($"stream {frame.Service}.{frame.Operation} refused: {reply.ErrorCode}: {reply.ErrorMessage}");
      }
      lock (client)
        client.Refused(frame);
      return reply.ErrorCode;
    }
    if (!Known(frame))
      throw new Violation($"the unknown stream {frame.Service}.{frame.Operation} opened");
    var stream = reply.Stream;
    var buffer = ArrayPool<byte>.Shared.Rent(frame.ReadChunk);
    var data = new ArrayBufferWriter<byte>();
    var ended = false;
    try
    {
      while (true)
      {
        var n = await stream.ReadAsync(buffer.AsMemory(0, frame.ReadChunk), cancellationToken);
        if (n == 0)
        {
          ended = true;
          break;
        }
        data.Write(buffer.AsSpan(0, n));
        // The client stops reading: what it read must still be well-formed.
        if (frame.ReadLimit > 0 && data.WrittenCount >= frame.ReadLimit || data.WrittenCount > 16 << 20)
          break;
      }
    }
    catch (SocketProtocolException e) when (Expected(e.ErrorCode, deadline, cancellationToken))
    {
      Count($"stream cut: {e.ErrorCode}");
      lock (client)
        client.Refused(frame);
      return e.ErrorCode;
    }
    finally
    {
      ArrayPool<byte>.Shared.Return(buffer);
      await stream.DisposeAsync();
    }
    var outcome = frame.Kind == FrameKind.ValueStream
        ? Checks.ValueStream(data.WrittenSpan, ended, CountAsked(frame.Payload))
        : Checks.CursorStream(data.WrittenSpan, ended);
    var kind = outcome.Error is { } code ? $"error {code}" : ended ? "ok" : "stopped";
    Count($"{frame.Operation}: {kind}");
    if (check)
    {
      lock (client)
        client.Observe(frame, outcome);
    }
    return kind;
  }

  /// <summary>
  /// A replayed frame that starts with a session id of the trace's server gets the id of the session the replay
  /// opened in its place: the requests on sessions, and a kill.
  /// </summary>
  void Remap(Frame frame)
  {
    if (frame.Kind is not (FrameKind.Execute or FrameKind.CloseSession or FrameKind.CloseCursor or FrameKind.CursorStream or FrameKind.ValueStream)
        && frame.Operation != WireProtocol.KillSession)
      return;
    try
    {
      var reader = new WireReader(frame.Payload);
      var id = (long)reader.ReadVarint();
      if (!sessionMap.TryGetValue(id, out var mapped) || mapped == id)
        return;
      var output = new WireBuffer(frame.Payload.Length + 8);
      output.WriteVarint((ulong)mapped);
      output.WriteBytes(frame.Payload.AsSpan(reader.Position));
      frame.Payload = output.WrittenSpan.ToArray();
    }
    catch (WireFormatException)
    {
    }
  }

  /// <summary>The bytes a value stream's request asks for, as the server read it: a mutated request's own.</summary>
  static ulong CountAsked(byte[] payload)
  {
    var reader = new WireReader(payload);
    for (var i = 0; i < 4; ++i)
      reader.ReadVarint();
    return reader.ReadVarint();
  }

  async Task ReconnectAsync(Frame frame)
  {
    var lost = frame.Admin ? admin : sql;
    await lost.DisposeAsync();
    if (frame.Admin)
      admin = await ConnectAsync("admin");
    else
    {
      sql = await ConnectAsync(user);
      lock (client)
        client.Forget();
    }
  }

  // ───────────────────────────── Sockets ─────────────────────────────

  /// <summary>
  /// Over sockets, some frames break the connection's rules: a cancel or a deadline that cuts a request, a connection
  /// closed while a request runs, bytes that are no PureGate.Socket frame before or after the handshake. True when
  /// the frame was one of those.
  /// </summary>
  async Task<bool> ChaosAsync(long iteration)
  {
    var pick = rng.Next(1000);
    if (pick < 20)
    {
      await RawAsync(handshake: false);
      Count("raw bytes before the handshake");
      return true;
    }
    if (pick < 24)
    {
      await RawAsync(handshake: true);
      Count("raw bytes after the handshake");
      return true;
    }
    if (pick < 29)
    {
      await CutAsync(iteration);
      return true;
    }
    if (pick < 49)
    {
      // A deadline the request may not meet.
      await SendAsync(client.Next(), iteration, 0, check: true, TimeSpan.FromMilliseconds(rng.Range(1, 6)), default);
      return true;
    }
    if (pick < 69)
    {
      // A cancel, sent as PureGate.Socket's cancel frame, at any point of the request.
      using var cancel = new CancellationTokenSource();
      cancel.CancelAfter(rng.Range(0, 4));
      await SendAsync(client.Next(), iteration, 0, check: true, Timeout.InfiniteTimeSpan, cancel.Token);
      return true;
    }
    return false;
  }

  /// <summary>Closes the connection while a request runs on it, then connects again.</summary>
  async Task CutAsync(long iteration)
  {
    var frame = client.Next();
    frame.Admin = false;
    cutting = true;
    try
    {
      var running = SendAsync(frame, iteration, 0, check: true, Timeout.InfiniteTimeSpan, default);
      await Task.Delay(rng.Range(0, 3));
      await sql.DisposeAsync();
      await running;
    }
    finally
    {
      cutting = false;
    }
    sql = await ConnectAsync(user);
    lock (client)
      client.Forget();
    Count("connection cut");
  }

  /// <summary>
  /// Bytes that are not the protocol, on a raw connection: before the handshake (random bytes, frames of any length, a
  /// hello whose JSON is malformed), or after a handshake that passed. The server must close or ignore the connection,
  /// and stay up.
  /// </summary>
  async Task RawAsync(bool handshake)
  {
    var unix = rng.OneIn(2);
    var socket = unix ? new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) : new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
    SocketPeer peer = null;
    try
    {
      await socket.ConnectAsync(unix ? fuzz.Unix : fuzz.Tcp);
      if (handshake)
        peer = await new PureGate.Socket.Transport.SocketConnector(FuzzServer.ClientFabric("writer")).ConnectAsync(socket, handler: null);
      var bytes = Garbage(rng, handshake);
      using var timeout = new CancellationTokenSource(2000);
      try
      {
        await socket.SendAsync(bytes, SocketFlags.None, timeout.Token);
        if (rng.Chance(30) && peer == null)
        {
          // What the server answers, if anything, until it closes the connection or the wait ends.
          var answer = new byte[4096];
          timeout.CancelAfter(rng.Range(1, 200));
          while (await socket.ReceiveAsync(answer, SocketFlags.None, timeout.Token) > 0)
          {
          }
        }
      }
      catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException)
      {
      }
    }
    catch (Exception e) when (e is SocketException or IOException or SocketProtocolException or OperationCanceledException)
    {
      Count($"raw: {e.GetType().Name}");
    }
    finally
    {
      if (peer != null)
        await peer.DisposeAsync();
      socket.Dispose();
    }
  }

  static byte[] Garbage(Rng rng, bool handshake)
  {
    var output = new List<byte>();
    switch (rng.Next(6))
    {
      case 0:
        output.AddRange(rng.Bytes(1 + rng.Size(4096)));
        break;
      case 1:
        // A frame longer than any limit, or with a length its bytes never reach.
        output.AddRange(rng.Chance(50) ? [0xFF, 0xFF, 0xFF, 0xFF] : BitConverter.GetBytes((uint)rng.Next()));
        output.AddRange(rng.Bytes(rng.Size(64)));
        break;
      case 2:
        output.AddRange(Frame(rng, 3, Hello(rng)));
        break;
      case 3:
        for (var i = rng.Range(1, 8); i > 0; --i)
        {
          var body = rng.Bytes(2 + rng.Size(30));
          output.AddRange([0, 0, 0, (byte)body.Length]);
          output.AddRange(body);
        }
        break;
      case 4:
        output.AddRange(Frame(rng, handshake ? (byte)rng.Range(1, 16) : (byte)3, handshake ? rng.Bytes(rng.Size(256)) : Hello(rng)));
        output.AddRange(rng.Bytes(rng.Size(64)));
        break;
      default:
        {
          // Every flag set, the fields they announce cut short.
          var body = new List<byte> { (byte)rng.Range(1, 16), 0xFF };
          body.AddRange(rng.Bytes(rng.Size(16)));
          output.AddRange([0, 0, 0, (byte)body.Count]);
          output.AddRange(body);
          break;
        }
    }
    return [.. output];
  }

  /// <summary>A PureGate.Socket frame: its big-endian length, kind, flags (a method follows), id, the method's names, the payload.</summary>
  static byte[] Frame(Rng rng, byte kind, byte[] payload)
  {
    var body = new List<byte> { kind, 1 << 3, 2, 0 };
    var service = rng.Chance(90) ? "socket"u8.ToArray() : rng.Bytes(rng.Size(16));
    var operation = rng.Chance(90) ? "hello"u8.ToArray() : rng.Bytes(rng.Size(16));
    body.Add((byte)service.Length);
    body.AddRange(service);
    body.Add((byte)operation.Length);
    body.AddRange(operation);
    body.AddRange(payload);
    var length = body.Count;
    return [(byte)(length >> 24), (byte)(length >> 16), (byte)(length >> 8), (byte)length, .. body];
  }

  /// <summary>A handshake hello's JSON, mostly malformed: other versions, odd ids, missing fields, deep nesting, cut short.</summary>
  static byte[] Hello(Rng rng)
  {
    var version = rng.Next(6) switch { 0 => "1", 1 => "0", 2 => "2", 3 => "-1", 4 => "\"1\"", _ => "99999999999999999999" };
    var node = rng.Next(5) switch { 0 => "\"writer\"", 1 => "null", 2 => $"\"{new string('n', rng.Size(20000))}\"", 3 => "\"\\u0000\"", _ => "\"nobody-here\"" };
    var json = rng.Next(5) switch
    {
      0 => $"{{\"version\":{version},\"nodeId\":{node},\"nonce\":\"abc\"}}",
      1 => $"{{\"version\":{version},\"nodeId\":{node}}}",
      2 => new string('[', 1 + rng.Size(4096)) + new string(']', rng.Size(4096)),
      3 => $"{{\"version\":{version},\"nodeId\":{node},\"nonce\":",
      _ => "{\"version\":1,\"nodeId\":\"writer\",\"nonce\":\"abc\",\"extra\":" + new string('{', rng.Size(200)),
    };
    return Encoding.UTF8.GetBytes(json);
  }
}

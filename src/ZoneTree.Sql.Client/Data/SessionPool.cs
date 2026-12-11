using System.Collections.Concurrent;

namespace ZoneTree.Sql.Client;

/// <summary>
/// The sessions of one connection string, process-wide: one <see cref="ZoneTreeSqlClient"/> (one connection to the
/// server, which carries every session), and the sessions closed ADO.NET connections left for the next open. A
/// session from the pool is reset on the server with its next request. With Pooling off the client is still
/// shared, and each close ends its session.
/// </summary>
sealed class SessionPool
{
  static readonly ConcurrentDictionary<string, SessionPool> Pools = new(StringComparer.Ordinal);

  readonly string connectionString;
  readonly Lock sync = new();
  readonly Stack<ZoneTreeSqlClientSession> idle = new();
  // Sessions out of the pool and in it, at most Max Sessions; null without pooling.
  readonly SemaphoreSlim slots;
  Task<ZoneTreeSqlClient> client;
  int busy;
  bool cleared;

  SessionPool(string connectionString)
  {
    var builder = new ZoneTreeSqlClientConnectionStringBuilder(connectionString);
    if (builder.MaxSessions < 1)
      throw new ArgumentException("Max Sessions must be at least 1.", nameof(connectionString));
    this.connectionString = connectionString;
    Options = builder.ToOptions();
    Pooling = builder.Pooling;
    MaxSessions = builder.MaxSessions;
    if (Pooling)
      slots = new SemaphoreSlim(MaxSessions, MaxSessions);
  }

  public ZoneTreeSqlClientOptions Options { get; }

  public bool Pooling { get; }

  public int MaxSessions { get; }

  /// <summary>The pool of a connection string; made at its first use, which validates the string.</summary>
  public static SessionPool Get(string connectionString) =>
      Pools.TryGetValue(connectionString, out var pool) ? pool : Pools.GetOrAdd(connectionString, static s => new SessionPool(s));

  /// <summary>
  /// A session for a connection: an idle one of the pool, or a new one. With every one of Max Sessions in use,
  /// it waits for one to come back, up to Connect Timeout.
  /// </summary>
  public async Task<ZoneTreeSqlClientSession> RentAsync(CancellationToken cancellationToken)
  {
    if (slots != null && !slots.Wait(0)
        && !await slots.WaitAsync(Options.ConnectTimeout, cancellationToken).ConfigureAwait(false))
    {
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.Busy,
          $"All {MaxSessions} sessions of the pool are in use, and none came back within {Options.ConnectTimeout.TotalSeconds:0.###} s.");
    }
    var redirect = false;
    try
    {
      while (true)
      {
        ZoneTreeSqlClientSession session;
        lock (sync)
        {
          // Cleared after the caller found it: the connection string's next pool serves the caller.
          redirect = cleared;
          if (redirect || !idle.TryPop(out session))
            break;
        }
        if (!session.IsDead)
        {
          lock (sync)
            ++busy;
          return session;
        }
        // Its connection is gone, and the session with it; the client connects again for new sessions.
        await session.DisposeAsync().ConfigureAwait(false);
      }
      if (!redirect)
      {
        var opened = await (await ClientAsync(cancellationToken).ConfigureAwait(false)).OpenSessionAsync(cancellationToken).ConfigureAwait(false);
        lock (sync)
          ++busy;
        return opened;
      }
    }
    catch
    {
      slots?.Release();
      throw;
    }
    slots?.Release();
    return await Get(connectionString).RentAsync(cancellationToken).ConfigureAwait(false);
  }

  Task<ZoneTreeSqlClient> ClientAsync(CancellationToken cancellationToken)
  {
    Task<ZoneTreeSqlClient> task;
    lock (sync)
    {
      task = client;
      // One connect for every open that needs it; a failed one is tried again by the next open.
      if (task == null || task.IsFaulted || task.IsCanceled)
        client = task = ZoneTreeSqlClient.ConnectAsync(Options, CancellationToken.None).AsTask();
    }
    return task.IsCompletedSuccessfully ? task : task.WaitAsync(cancellationToken);
  }

  /// <summary>
  /// Takes back a closed connection's session: into the pool, readied for its next user; or, without pooling,
  /// for a cleared pool, or when its connection was lost, it ends.
  /// </summary>
  public async ValueTask ReturnAsync(ZoneTreeSqlClientSession session)
  {
    var kept = false;
    if (Pooling && !session.IsDead)
      session.Recycle();
    lock (sync)
    {
      --busy;
      if (Pooling && !cleared && !session.IsDead)
      {
        idle.Push(session);
        kept = true;
      }
    }
    slots?.Release();
    if (kept)
      return;
    await session.DisposeAsync().ConfigureAwait(false);
    await DisposeClientWhenDoneAsync().ConfigureAwait(false);
  }

  /// <summary>Ends the idle sessions of every pool; sessions in use end when their connections close.</summary>
  public static void ClearAll()
  {
    foreach (var key in Pools.Keys)
      Clear(key);
  }

  /// <summary>Ends the idle sessions of a connection string's pool; its sessions in use end when their connections close.</summary>
  public static void Clear(string connectionString)
  {
    if (connectionString != null && Pools.TryRemove(connectionString, out var pool))
      pool.ClearAsync().GetAwaiter().GetResult();
  }

  async Task ClearAsync()
  {
    ZoneTreeSqlClientSession[] sessions;
    lock (sync)
    {
      cleared = true;
      sessions = idle.ToArray();
      idle.Clear();
    }
    foreach (var session in sessions)
      await session.DisposeAsync().ConfigureAwait(false);
    await DisposeClientWhenDoneAsync().ConfigureAwait(false);
  }

  /// <summary>A cleared pool's connection closes with its last session.</summary>
  async ValueTask DisposeClientWhenDoneAsync()
  {
    Task<ZoneTreeSqlClient> task;
    lock (sync)
    {
      if (!cleared || busy > 0 || client == null)
        return;
      task = client;
      client = null;
    }
    try
    {
      await (await task.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);
    }
    catch (ZoneTreeSqlException)
    {
      // It never connected.
    }
  }
}

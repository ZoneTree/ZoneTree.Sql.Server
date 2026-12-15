using PureGate.Socket.Protocol;
using ZoneTree.Sql.Protocol;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>
/// The server's own path allocates nothing in steady state: decoding a request, binding, executing, encoding the
/// response. PureGate.Socket's transport is left out; it is used as it is. The engine's own allocations, if any,
/// are measured on an embedded statement doing the same work and allowed.
/// </summary>
public sealed class AllocationTests
{
  const int Warmup = 2_000;
  const int Runs = 20_000;

  ZoneTreeSqlDatabase database;

  [SetUp]
  public void Open()
  {
    database = ZoneTreeSqlDatabase.OpenInMemory();
    using var session = database.OpenSession();
    session.Execute("CREATE TABLE users (id INTEGER PRIMARY KEY, email TEXT NOT NULL, score REAL, joined TIMESTAMP)");
    for (var i = 1; i <= 1000; ++i)
      session.Execute("INSERT INTO users (email, score, joined) VALUES (?1, ?2, ?3)", $"user{i}@example.com", i * 0.5, new DateTime(2026, 1, 1).AddDays(i));
  }

  [TearDown]
  public void Close() => database.Dispose();

  [Test]
  public async Task PendingReplySurvivesTheNextExecutionOnTheSession()
  {
    const string sql = "SELECT email FROM users WHERE id = ?1";
    var options = new ZoneTreeSqlServerOptions();
    options.Databases["main"] = database;
    var session = new ServerSession(1, new ServerConnection(new ServerCore(options), null), database.OpenSession());
    try
    {
      SocketRequest ExecuteRequest(int id, bool define) =>
          new(id, WireProtocol.Service, WireProtocol.Execute, Request(sql, id, define).WrittenMemory);

      // Hold the first reply as if the transport were still waiting for write capacity.
      var first = await session.ExecuteAsync(ExecuteRequest(1, define: true), 0, default);
      var saved = first.Payload.ToArray();
      Assert.That(saved[0], Is.EqualTo((byte)WireStatus.Ok));
      var second = await session.ExecuteAsync(ExecuteRequest(2, define: false), 0, default);
      Assert.That(second.Payload.ToArray(), Is.Not.EqualTo(saved));
      Assert.That(first.Payload.ToArray(), Is.EqualTo(saved));
    }
    finally
    {
      await session.CloseAsync();
    }
  }

  [Test]
  public async Task PointSelectAllocatesNoMoreThanTheEngine()
  {
    const string sql = "SELECT email, score, joined FROM users WHERE id = ?1";

    using var embedded = database.OpenSession();
    using var statement = embedded.Prepare(sql);
    long Embedded(int i)
    {
      statement.Reset();
      statement.Bind(1, SqlValue.Integer(i % 1000 + 1));
      long checksum = 0;
      while (statement.Step())
        checksum += statement.GetValue(0).Span.Length + statement.GetValue(2).Int64;
      return checksum;
    }
    for (var i = 0; i < Warmup; ++i)
      Embedded(i);
    var before = GC.GetAllocatedBytesForCurrentThread();
    for (var i = 0; i < Runs; ++i)
      Embedded(i);
    var engine = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)Runs;

    var options = new ZoneTreeSqlServerOptions();
    options.Databases["main"] = database;
    var core = new ServerCore(options);
    var session = new ServerSession(1, new ServerConnection(core, null), database.OpenSession());
    var first = Request(sql, 1, define: true);
    await session.ExecuteCoreAsync(first.WrittenMemory, 0, default);
    Assert.That(session.Response.Array[0], Is.EqualTo((byte)WireStatus.Ok));
    var requests = Enumerable.Range(1, 1000).Select(id => Request(sql, id, define: false)).ToArray();
    for (var i = 0; i < Warmup; ++i)
      await session.ExecuteCoreAsync(requests[i % 1000].WrittenMemory, 0, default);
    var waited = 0;
    before = GC.GetAllocatedBytesForCurrentThread();
    for (var i = 0; i < Runs; ++i)
    {
      if (!session.ExecuteCoreAsync(requests[i % 1000].WrittenMemory, 0, default).IsCompletedSuccessfully)
        ++waited;
    }
    var server = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)Runs;
    Assert.That(waited, Is.Zero, "A read completes without waiting.");
    await session.CloseAsync();

    TestContext.Out.WriteLine($"engine: {engine:0.0} B/op, server: {server:0.0} B/op");
    Assert.That(server, Is.LessThanOrEqualTo(engine + 1), "The server's own path allocates nothing beyond the engine.");
  }

  [Test]
  public async Task RowsOfAResultAllocateNoMoreThanTheEngine()
  {
    // 200 rows of four columns in the response's batch, staged by copying the chunk's columns.
    const string sql = "SELECT id, email, score, joined FROM users WHERE id >= ?1 LIMIT 200";

    using var embedded = database.OpenSession();
    using var statement = embedded.Prepare(sql);
    long Embedded(int i)
    {
      statement.Reset();
      statement.Bind(1, SqlValue.Integer(i % 800 + 1));
      long checksum = 0;
      while (statement.Step())
      {
        for (var c = 0; c < 4; ++c)
          checksum += statement.GetValue(c).Int64;
      }
      return checksum;
    }
    for (var i = 0; i < Warmup; ++i)
      Embedded(i);
    var before = GC.GetAllocatedBytesForCurrentThread();
    for (var i = 0; i < Runs; ++i)
      Embedded(i);
    var engine = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)Runs;

    var options = new ZoneTreeSqlServerOptions();
    options.Databases["main"] = database;
    var session = new ServerSession(1, new ServerConnection(new ServerCore(options), null), database.OpenSession());
    await session.ExecuteCoreAsync(Request(sql, 1, define: true).WrittenMemory, 0, default);
    Assert.That(session.Response.Array[0], Is.EqualTo((byte)WireStatus.Ok));
    var requests = Enumerable.Range(0, 800).Select(i => Request(sql, i + 1, define: false)).ToArray();
    for (var i = 0; i < Warmup; ++i)
      await session.ExecuteCoreAsync(requests[i % 800].WrittenMemory, 0, default);
    before = GC.GetAllocatedBytesForCurrentThread();
    for (var i = 0; i < Runs; ++i)
      await session.ExecuteCoreAsync(requests[i % 800].WrittenMemory, 0, default);
    var server = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)Runs;
    await session.CloseAsync();

    TestContext.Out.WriteLine($"engine: {engine:0.0} B/op, server: {server:0.0} B/op");
    Assert.That(server, Is.LessThanOrEqualTo(engine + 1), "The server's own path allocates nothing beyond the engine.");
  }

  [Test]
  public async Task StreamingRowsAllocatesNothingPerRow()
  {
    // The first batch takes a few rows, and a cursor stream the rest, in batches of a few hundred bytes.
    const string sql = "SELECT id, email, score, joined FROM users WHERE id >= ?1";
    var options = new ZoneTreeSqlServerOptions();
    options.Databases["main"] = database;
    var session = new ServerSession(1, new ServerConnection(new ServerCore(options), null), database.OpenSession());
    await session.ExecuteCoreAsync(Request(sql, 1, define: true, budget: 300).WrittenMemory, 0, default);
    var request = Request(sql, 1, define: false, budget: 300);
    var buffer = new byte[1 << 16];
    long rows = 0;
    long streamed = 0;
    for (var run = 0; run < 60; ++run)
    {
      await session.ExecuteCoreAsync(request.WrittenMemory, 0, default);
      Assert.That(session.Response.Array[0], Is.EqualTo((byte)WireStatus.Ok));
      var stream = session.OpenCursorStream(1, 500);
      // The stream's own objects are the stream's; its reads are measured.
      var before = GC.GetAllocatedBytesForCurrentThread();
      long bytes = 0;
      for (int n; (n = await stream.ReadAsync(buffer)) > 0;)
        bytes += n;
      var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
      Assert.That(bytes, Is.GreaterThan(20_000), "the rows came through the stream");
      // The first runs warm up.
      if (run >= 10)
      {
        streamed += allocated;
        rows += 1000;
      }
    }
    await session.CloseAsync();

    TestContext.Out.WriteLine($"streaming: {streamed / (double)rows:0.000} B/row");
    Assert.That(streamed / (double)rows, Is.LessThan(1), "Streaming a result allocates nothing per row.");
  }

  /// <summary>An execute request after its session id: one item, statement 1, one integer parameter by index.</summary>
  static WireBuffer Request(string sql, long id, bool define, int budget = 0)
  {
    var request = new WireBuffer();
    request.WriteVarint(0UL); // flags
    request.WriteVarint(0UL); // timeout
    request.WriteVarint((ulong)budget); // first batch budget
    request.WriteVarint(1UL); // items
    var flags = define ? ItemFlags.HasText | ItemFlags.HasKeys : ItemFlags.None;
    request.WriteVarint((1UL << 3) | (ulong)flags);
    if (define)
      request.WriteString(sql);
    request.WriteVarint(1UL);
    if (define)
      request.WriteVarint(1UL);
    WireValue.Write(request, SqlValue.Integer(id));
    return request;
  }
}

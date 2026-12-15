using System.Buffers.Binary;
using PureGate.Socket.Protocol;
using ZoneTree.Sql.Protocol;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>
/// Requests the protocol fuzzer (tools/ZoneTree.Sql.Server.Fuzz) found the server mishandling, sent to a connection's
/// request handler as PureGate.Socket would: each gets a response, with the protocol's error, never an exception that
/// fails the request in the transport, and never an allocation the request's bytes do not pay for.
/// </summary>
public sealed class MalformedRequestTests
{
  ZoneTreeSqlDatabase database;
  ServerConnection connection;
  long ids;

  [SetUp]
  public void Open()
  {
    database = ZoneTreeSqlDatabase.OpenInMemory();
    var options = new ZoneTreeSqlServerOptions();
    options.Databases["main"] = database;
    connection = new ServerConnection(new ServerCore(options), null);
  }

  [TearDown]
  public async Task Close()
  {
    await connection.CloseAsync();
    database.Dispose();
  }

  /// <summary>Sends a request to the handler; the response must be one, with a payload that starts with a status.</summary>
  async Task<byte[]> Request(string service, string operation, WireBuffer payload)
  {
    var response = await connection.HandleRequestAsync(new SocketRequest(++ids, service, operation, payload.WrittenSpan.ToArray()), default);
    Assert.That(response.Succeeded, Is.True, $"{service}.{operation} failed in the transport: {response.ErrorCode} {response.ErrorMessage}");
    return response.Payload.ToArray();
  }

  /// <summary>The error of a response, or null for an ok one.</summary>
  static ZoneTreeSqlException ErrorOf(byte[] payload)
  {
    var reader = new WireReader(payload);
    if (reader.ReadByte() == (byte)WireStatus.Ok)
      return null;
    return WireError.Read(ref reader);
  }

  async Task<long> OpenSession()
  {
    var request = new WireBuffer();
    request.WriteString("main");
    request.WriteVarint(0UL);
    var payload = await Request(WireProtocol.Service, WireProtocol.OpenSession, request);
    var reader = new WireReader(payload);
    Assert.That(reader.ReadByte(), Is.EqualTo((byte)WireStatus.Ok));
    return (long)reader.ReadVarint();
  }

  /// <summary>An execute request of one item: flags, timeout and budget 0, then the item as <paramref name="item"/> writes it.</summary>
  static WireBuffer Execute(long session, Action<WireBuffer> item, ExecuteFlags flags = ExecuteFlags.None, ulong timeoutMs = 0)
  {
    var request = new WireBuffer();
    request.WriteVarint((ulong)session);
    request.WriteVarint((ulong)flags);
    if ((flags & ExecuteFlags.Atomic) != 0)
      request.WriteVarint(1UL);
    request.WriteVarint(timeoutMs);
    request.WriteVarint(0UL);
    request.WriteVarint(1UL);
    item(request);
    return request;
  }

  /// <summary>An item that defines statement <paramref name="number"/> with its text and keys by index, and its values.</summary>
  static Action<WireBuffer> Define(ulong number, string sql, params SqlValue[] values) => request =>
  {
    request.WriteVarint((number << 3) | (ulong)(ItemFlags.HasText | ItemFlags.HasKeys));
    request.WriteString(sql);
    request.WriteVarint((ulong)values.Length);
    for (var i = 0; i < values.Length; ++i)
      request.WriteVarint((ulong)i + 1);
    foreach (var value in values)
      WireValue.Write(request, value);
  };

  /// <summary>The first value of the first result of an ok execute response.</summary>
  static SqlValue FirstValue(byte[] payload)
  {
    var reader = new WireReader(payload);
    Assert.That(reader.ReadByte(), Is.EqualTo((byte)WireStatus.Ok));
    Assert.That(reader.ReadInt32(), Is.GreaterThan(0));
    var flags = (ResultFlags)reader.ReadByte();
    Assert.That(flags & ResultFlags.HasRows, Is.EqualTo(ResultFlags.HasRows), "The result has rows.");
    if ((flags & ResultFlags.HasColumns) != 0)
    {
      for (var c = reader.ReadCount(); c > 0; --c)
      {
        reader.ReadString();
        reader.ReadByte();
        reader.ReadString();
      }
    }
    var batch = new BatchView();
    batch.Load(payload, reader.Position, payload.Length);
    return batch.GetValue(0, 0);
  }

  [Test]
  public async Task AMalformedSessionOpenIsAProtocolError()
  {
    // Nothing, a name cut short, flags past an int: each read failed in the open's task, which failed the request.
    foreach (var bytes in new byte[][] { [], [5, (byte)'m'], [5, (byte)'m', (byte)'a', (byte)'i', (byte)'n', 0xFF, 0xFF, 0xFF, 0xFF, 0x0F] })
    {
      var request = new WireBuffer();
      request.WriteBytes(bytes);
      var error = ErrorOf(await Request(WireProtocol.Service, WireProtocol.OpenSession, request));
      Assert.That(error?.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Protocol), Convert.ToHexString(bytes));
    }
    Assert.That(await OpenSession(), Is.GreaterThan(0), "The connection opens sessions after them.");
  }

  [Test]
  public async Task ATimeoutPastTheLongestTimeSpanIsAProtocolError()
  {
    var session = await OpenSession();
    // A TimeSpan of ulong.MaxValue milliseconds overflowed, outside the errors the request handler answers.
    var error = ErrorOf(await Request(WireProtocol.Service, WireProtocol.Execute, Execute(session, Define(1, "SELECT 1"), timeoutMs: ulong.MaxValue)));
    Assert.That(error?.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Protocol));
    Assert.That(error.Message, Does.Contain("timeout"));
    // The longest one is a limit no statement reaches.
    var longest = (ulong)(long.MaxValue / TimeSpan.TicksPerMillisecond);
    Assert.That(FirstValue(await Request(WireProtocol.Service, WireProtocol.Execute, Execute(session, Define(1, "SELECT 1"), timeoutMs: longest))).Int64, Is.EqualTo(1));
  }

  [Test]
  public async Task ADrainTimeoutPastTheLongestTimeSpanIsAProtocolError()
  {
    var request = new WireBuffer();
    request.WriteVarint((ulong)long.MaxValue);
    var error = ErrorOf(await Request(WireProtocol.ControlService, WireProtocol.Drain, request));
    Assert.That(error?.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Protocol), "Not an Internal error, and no drain.");
    Assert.That(connection.Core.IsDraining, Is.False);
  }

  [Test]
  public async Task AnAtomicExecutionInAnOpenTransactionIsMisuse()
  {
    var session = await OpenSession();
    Assert.That(ErrorOf(await Request(WireProtocol.Service, WireProtocol.Execute, Execute(session, Define(1, "BEGIN")))), Is.Null);
    // ZoneTree.Sql refuses a transaction in a transaction with InvalidOperationException, which failed the request.
    var payload = await Request(WireProtocol.Service, WireProtocol.Execute, Execute(session, Define(2, "SELECT 1"), ExecuteFlags.Atomic));
    var error = ErrorOf(payload);
    Assert.That(error?.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Misuse));
    Assert.That(error.Message, Does.Contain("transaction"));
    // The session's transaction goes on, and ends as the client ends it.
    var commit = await Request(WireProtocol.Service, WireProtocol.Execute, Execute(session, Define(3, "COMMIT")));
    Assert.That(ErrorOf(commit), Is.Null);
    Assert.That(commit[^1], Is.EqualTo((byte)SessionState.None));
  }

  [Test]
  public async Task AStatementNumberCostsOnlyItsStatement()
  {
    var session = await OpenSession();
    // The session kept its statements in a list as long as the largest number: this one took 512 MB, 2^31 - 1 took 16 GB.
    const ulong number = 1 << 26;
    var before = GC.GetTotalAllocatedBytes(precise: true);
    var payload = await Request(WireProtocol.Service, WireProtocol.Execute, Execute(session, Define(number, "SELECT 7")));
    Assert.That(GC.GetTotalAllocatedBytes(precise: true) - before, Is.LessThan(4L << 20));
    Assert.That(FirstValue(payload).Int64, Is.EqualTo(7));
    // The number runs again without its text.
    var again = Execute(session, request =>
    {
      request.WriteVarint(number << 3);
      request.WriteVarint(0UL);
    });
    Assert.That(FirstValue(await Request(WireProtocol.Service, WireProtocol.Execute, again)).Int64, Is.EqualTo(7));
    Assert.That(connection.Core.Sessions[session].StatementCount, Is.EqualTo(1));
  }

  [Test]
  public async Task SingleItemRejectsAStatementNumberThatWouldAliasAPreparedStatement()
  {
    var session = await OpenSession();
    Task<byte[]> Send(Action<WireBuffer> item) =>
        Request(WireProtocol.Service, WireProtocol.Execute, Execute(session, item));

    Assert.That(FirstValue(await Send(Define(1, "SELECT ?1", SqlValue.Integer(7)))).Int64, Is.EqualTo(7));
    const ulong oversized = (1UL << 32) + 1;
    var bad = await Send(Define(oversized, "SELECT 42"));
    Assert.That(ErrorOf(bad)?.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Protocol));

    Action<WireBuffer> Reuse(ulong number) => item =>
    {
      item.WriteVarint(number << 3);
      item.WriteVarint(1UL);
      WireValue.Write(item, SqlValue.Integer(9));
    };
    Assert.That(ErrorOf(await Send(Reuse(oversized)))?.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Protocol));
    Assert.That(FirstValue(await Send(Reuse(1))).Int64, Is.EqualTo(9));
  }

  [Test]
  public async Task ASessionHoldsABoundedNumberOfStatements()
  {
    var session = await OpenSession();
    Assert.That(ErrorOf(await Request(WireProtocol.Service, WireProtocol.Execute, Execute(session, Define(0, "SELECT 1"))))?.Code,
        Is.EqualTo(ZoneTreeSqlErrorCode.Protocol), "Numbers start at 1.");
    for (var n = 1UL; n <= WireProtocol.MaxSessionStatements; ++n)
      Assert.That(ErrorOf(await Request(WireProtocol.Service, WireProtocol.Execute, Execute(session, Define(n * 7919, "SELECT 1")))), Is.Null);
    var error = ErrorOf(await Request(WireProtocol.Service, WireProtocol.Execute, Execute(session, Define(1, "SELECT 1"))));
    Assert.That(error?.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Protocol));
    Assert.That(error.Message, Does.Contain("at most"));
    // A number the session holds takes a new text.
    Assert.That(FirstValue(await Request(WireProtocol.Service, WireProtocol.Execute, Execute(session, Define(7919, "SELECT 8")))).Int64, Is.EqualTo(8));
    Assert.That(connection.Core.Sessions[session].StatementCount, Is.EqualTo(WireProtocol.MaxSessionStatements));
  }

  [Test]
  public async Task AKeyCountPastTheRequestIsAProtocolError()
  {
    var session = await OpenSession();
    // The keys' arrays were made as long as the count before the keys were read: int.MaxValue failed the request.
    var request = Execute(session, item =>
    {
      item.WriteVarint((1UL << 3) | (ulong)(ItemFlags.HasText | ItemFlags.HasKeys));
      item.WriteString("SELECT ?1");
      item.WriteVarint((ulong)int.MaxValue);
      item.WriteVarint(1UL);
    });
    var before = GC.GetTotalAllocatedBytes(precise: true);
    var error = ErrorOf(await Request(WireProtocol.Service, WireProtocol.Execute, request));
    Assert.That(error?.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Protocol));
    Assert.That(GC.GetTotalAllocatedBytes(precise: true) - before, Is.LessThan(4L << 20));
  }

  [Test]
  public async Task KeysCutShortLeaveTheStatementWithoutKeys()
  {
    var session = await OpenSession();
    Assert.That(FirstValue(await Request(WireProtocol.Service, WireProtocol.Execute, Execute(session, Define(1, "SELECT ?1", SqlValue.Integer(5))))).Int64, Is.EqualTo(5));
    // New keys for statement 1: a name key whose name is cut short. The key's index was kept without its name.
    var cut = Execute(session, item =>
    {
      item.WriteVarint((1UL << 3) | (ulong)ItemFlags.HasKeys);
      item.WriteVarint(1UL);
      item.WriteVarint(0UL);
      item.WriteVarint(10UL);
      item.WriteBytes("ab"u8);
    });
    Assert.That(ErrorOf(await Request(WireProtocol.Service, WireProtocol.Execute, cut))?.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Protocol));
    // The statement runs again with the keys it holds: none, so a value is one too many, which the binding plan, made of
    // an index without its name, failed with NullReferenceException.
    var run = Execute(session, item =>
    {
      item.WriteVarint(1UL << 3);
      item.WriteVarint(1UL);
      WireValue.Write(item, SqlValue.Integer(6));
    });
    var error = ErrorOf(await Request(WireProtocol.Service, WireProtocol.Execute, run));
    Assert.That(error?.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Protocol));
    Assert.That(error.Message, Does.Contain("0 parameter keys"));
    Assert.That(FirstValue(await Request(WireProtocol.Service, WireProtocol.Execute, Execute(session, Define(1, "SELECT ?1", SqlValue.Integer(8))))).Int64, Is.EqualTo(8));
  }

  [Test]
  public async Task DatesAndTimesOutOfTheirRangesAreProtocolErrors()
  {
    var session = await OpenSession();
    // ZoneTree.Sql converts them to .NET dates and times, which threw ArgumentOutOfRangeException: an Internal error.
    (SqlType Type, long Value)[] invalid =
    [
      (SqlType.Date, -1), (SqlType.Date, DateOnly.MaxValue.DayNumber + 1L), (SqlType.Time, -1), (SqlType.Time, TimeOnly.MaxValue.Ticks + 1),
      (SqlType.Timestamp, -1), (SqlType.Timestamp, DateTime.MaxValue.Ticks + 1), (SqlType.Timestamp, long.MinValue),
    ];
    foreach (var (type, value) in invalid)
    {
      var error = ErrorOf(await Request(WireProtocol.Service, WireProtocol.Execute, Execute(session, Define(1, "SELECT CAST(?1 AS TEXT)", SqlValue.FromInt64(type, value)))));
      Assert.That(error?.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Protocol), $"{type} {value}");
    }
    (SqlType Type, long Value)[] edges =
    [
      (SqlType.Date, 0), (SqlType.Date, DateOnly.MaxValue.DayNumber), (SqlType.Time, 0), (SqlType.Time, TimeOnly.MaxValue.Ticks),
      (SqlType.Timestamp, 0), (SqlType.Timestamp, DateTime.MaxValue.Ticks),
    ];
    foreach (var (type, value) in edges)
    {
      var payload = await Request(WireProtocol.Service, WireProtocol.Execute, Execute(session, Define(1, "SELECT ?1", SqlValue.FromInt64(type, value))));
      Assert.That(FirstValue(payload).Int64, Is.EqualTo(value), $"{type} {value}");
    }
    // A DECIMAL whose flags hold more than its sign and scale is malformed too.
    var decimalRequest = Execute(session, item =>
    {
      item.WriteVarint((1UL << 3) | (ulong)(ItemFlags.HasText | ItemFlags.HasKeys));
      item.WriteString("SELECT ?1");
      item.WriteVarint(1UL);
      item.WriteVarint(1UL);
      item.WriteByte((byte)SqlType.Decimal);
      var bits = item.GetSpan(16);
      bits.Clear();
      BinaryPrimitives.WriteInt32LittleEndian(bits[12..], 29 << 16);
      item.Advance(16);
    });
    Assert.That(ErrorOf(await Request(WireProtocol.Service, WireProtocol.Execute, decimalRequest))?.Code, Is.EqualTo(ZoneTreeSqlErrorCode.Protocol));
  }

  [Test]
  public async Task AScriptOfManyStatementsBindsManyKeysInLittleMemory()
  {
    var session = await OpenSession();
    const int statements = 2000;
    var script = string.Concat(Enumerable.Repeat("SELECT ?1, :a;", statements));
    // Keys: ?1 and :a over and over; each statement takes the last of each.
    Action<WireBuffer> Item(ulong number, int keys) => item =>
    {
      item.WriteVarint((number << 3) | (ulong)(ItemFlags.HasText | ItemFlags.HasKeys));
      item.WriteString(script);
      item.WriteVarint((ulong)keys);
      for (var i = 0; i < keys; ++i)
      {
        if (i % 2 == 0)
          item.WriteVarint(1UL);
        else
        {
          item.WriteVarint(0UL);
          item.WriteString(":a");
        }
      }
      for (var i = 0; i < keys; ++i)
        WireValue.Write(item, SqlValue.Integer(i));
    };
    // The plan was a key's parameter for each statement and each key: 2,000 statements and 4,000 keys took 32 MB.
    var before = GC.GetTotalAllocatedBytes(precise: true);
    Assert.That(ErrorOf(await Request(WireProtocol.Service, WireProtocol.Execute, Execute(session, Item(1, 2), ExecuteFlags.Discard))), Is.Null);
    var few = GC.GetTotalAllocatedBytes(precise: true) - before;
    before = GC.GetTotalAllocatedBytes(precise: true);
    Assert.That(ErrorOf(await Request(WireProtocol.Service, WireProtocol.Execute, Execute(session, Item(2, 4000), ExecuteFlags.Discard))), Is.Null);
    var many = GC.GetTotalAllocatedBytes(precise: true) - before;
    Assert.That(many - few, Is.LessThan(4L << 20), $"{few} bytes with 2 keys, {many} with 4,000");
  }

  [Test]
  public async Task KeysBindAsTheAdoNetCommandBindsThem()
  {
    var session = await OpenSession();
    // By index and by name, with the prefix the SQL writes, another prefix, or none; the last key of a parameter wins.
    var request = Execute(session, item =>
    {
      item.WriteVarint((1UL << 3) | (ulong)(ItemFlags.HasText | ItemFlags.HasKeys));
      // :a is parameter 2, as the next number after ?1.
      item.WriteString("SELECT ?1 || ',' || :a || ',' || ?3");
      string[] keys = ["?1", ":a", "?1", "$a", "?3", "@b"];
      item.WriteVarint((ulong)keys.Length);
      foreach (var key in keys)
      {
        if (key[0] == '?')
          item.WriteVarint(ulong.Parse(key[1..]));
        else
        {
          item.WriteVarint(0UL);
          item.WriteString(key);
        }
      }
      foreach (var value in new[] { "x1", "a1", "x2", "a2", "y", "b" })
        WireValue.Write(item, SqlValue.Text(value));
    });
    Assert.That(FirstValue(await Request(WireProtocol.Service, WireProtocol.Execute, request)).ToObject(), Is.EqualTo("x2,a2,y"));
  }

  [Test]
  public async Task AnUnexpectedFailureOfAnAtomicExecutionIsAnErrorResponse()
  {
    var session = await OpenSession();
    // ZoneTree.Sql's JSON functions throw ArgumentOutOfRangeException for an INTEGER argument; in an atomic execution the
    // exception escaped the request handler, and failed the request in the transport.
    var payload = await Request(WireProtocol.Service, WireProtocol.Execute, Execute(session, Define(1, "SELECT json_extract(214, '$.a')"), ExecuteFlags.Atomic));
    Assert.That(payload[0], Is.EqualTo((byte)WireStatus.Ok).Or.EqualTo((byte)WireStatus.Error));
    Assert.That(FirstValue(await Request(WireProtocol.Service, WireProtocol.Execute, Execute(session, Define(2, "SELECT 9")))).Int64, Is.EqualTo(9));
  }
}

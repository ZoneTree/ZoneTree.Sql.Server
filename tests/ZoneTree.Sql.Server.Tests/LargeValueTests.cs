using System.Text;
using Dapper;
using ZoneTree.Sql.Client;
using ZoneTree.Sql.Protocol;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>
/// TEXT and BLOB values past the server's LargeValueBytes travel as references and are read through value.stream,
/// whole by the getters that return them whole and in parts by ReadBytes, GetBytes, GetChars and GetStream.
/// </summary>
public sealed class LargeValueTests : AdoNetTestBase
{
  const int Limit = 4096;

  // A value stored out of row in many 64 KiB chunks, with a last chunk of a few bytes.
  const int Huge = 3 * 1024 * 1024 + 17;

  protected override void Configure(ZoneTreeSqlServerOptions options) => options.LargeValueBytes = Limit;

  static byte[] Bytes(int length, int seed)
  {
    var bytes = new byte[length];
    new Random(seed).NextBytes(bytes);
    return bytes;
  }

  /// <summary>ASCII text of exactly <paramref name="length"/> UTF-8 bytes.</summary>
  static string Text(int length, int seed)
  {
    var random = new Random(seed);
    return string.Create(length, random, static (span, r) =>
    {
      for (var i = 0; i < span.Length; ++i)
        span[i] = (char)('a' + r.Next(26));
    });
  }

  /// <summary>Text of 1-, 2-, 3- and 4-byte UTF-8 characters, so decoding blocks split characters.</summary>
  static string WideText(int chars, int seed)
  {
    string[] pieces = ["a", "ç", "€", "𝄞"];
    var random = new Random(seed);
    var text = new StringBuilder(chars + 2);
    while (text.Length < chars)
      text.Append(pieces[random.Next(pieces.Length)]);
    return text.ToString();
  }

  [Test]
  public void BatchesWithoutReferencesKeepTheirBytes()
  {
    var writer = new BatchWriter();
    writer.Begin(2);
    writer.BeginRow();
    writer.Add(0, SqlValue.Integer(1));
    writer.Add(1, SqlValue.Text("a"));
    writer.CommitRow();
    writer.BeginRow();
    writer.Add(0, SqlValue.Null);
    writer.Add(1, SqlValue.Text("bc"));
    writer.CommitRow();
    var output = new WireBuffer();
    writer.WriteTo(output);
    Assert.That(writer.HasReferences, Is.False);
    Assert.That(output.WrittenSpan.ToArray(), Is.EqualTo(new byte[]
    {
      2, 2,
      0x81, 0b10, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
      3, 1, 0, 0, 0, 3, 0, 0, 0, (byte)'a', (byte)'b', (byte)'c',
    }));
  }

  [Test]
  public void AReferenceTravelsAsATagBitAndALength()
  {
    var writer = new BatchWriter();
    writer.Begin(3);
    writer.BeginRow();
    writer.Add(0, SqlValue.Text("x"));
    writer.Add(1, SqlValue.Null);
    writer.Add(2, SqlValue.Integer(7));
    writer.CommitRow();
    writer.BeginRow();
    Assert.That(writer.AddReference(0, SqlType.Text, 5_000_000), Is.True);
    Assert.That(writer.AddReference(1, SqlType.Blob, 300), Is.True);
    writer.Add(2, SqlValue.Integer(8));
    writer.CommitRow();
    Assert.That(writer.HasReferences, Is.True);
    var output = new WireBuffer();
    writer.WriteTo(output);
    var bytes = output.WrittenSpan.ToArray();
    Assert.That(bytes[2], Is.EqualTo((byte)SqlType.Text | WireValue.ReferenceBit));

    var view = new BatchView();
    Assert.That(view.Load(bytes, 0, bytes.Length), Is.EqualTo(bytes.Length));
    Assert.That(view.HasReferences, Is.True);
    Assert.That(view.IsReference(0, 0), Is.False);
    Assert.That(view.GetValue(0, 0).TextValue, Is.EqualTo("x"));
    Assert.That((view.IsReference(0, 1), view.ReferenceLength(0)), Is.EqualTo((true, 5_000_000L)));
    Assert.That((view.IsNull(1, 0), view.IsReference(1, 1), view.ReferenceLength(1)), Is.EqualTo((true, true, 300L)));
    Assert.That(view.ColumnType(1), Is.EqualTo(SqlType.Blob));
    Assert.That((view.IsReference(2, 1), view.GetInt64(2, 1)), Is.EqualTo((false, 8L)));

    // A reference in a column of a fixed-width type is malformed.
    bytes[^17] |= WireValue.ReferenceBit;
    Assert.Throws<WireFormatException>(() => view.Load(bytes, 0, bytes.Length));
  }

  /// <summary>Every byte a server stream gives, read <paramref name="chunk"/> bytes at a time.</summary>
  static async Task<byte[]> Drain(Stream stream, int chunk)
  {
    var output = new MemoryStream();
    var buffer = new byte[chunk];
    for (int n; (n = await stream.ReadAsync(buffer)) > 0;)
      output.Write(buffer, 0, n);
    return output.ToArray();
  }

  /// <summary>A value stream's messages, as (kind, body).</summary>
  static List<(StreamMessage Kind, byte[] Body)> Messages(byte[] bytes)
  {
    var messages = new List<(StreamMessage, byte[])>();
    for (var at = 0; at < bytes.Length;)
    {
      var length = BitConverter.ToInt32(bytes, at + 1);
      messages.Add(((StreamMessage)bytes[at], bytes[(at + 5)..(at + 5 + length)]));
      at += 5 + length;
    }
    return messages;
  }

  [Test]
  public async Task AValueStreamReadsTheRowItsCursorHoldsAndNoOther()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using (var setup = database.OpenSession())
    {
      setup.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB)");
      setup.Execute("INSERT INTO t VALUES (1, ?1), (2, ?2)", Bytes(100_000, 1), Bytes(100_000, 2));
    }
    var options = new ZoneTreeSqlServerOptions { LargeValueBytes = Limit };
    options.Databases["main"] = database;
    var session = new ServerSession(1, new ServerConnection(new ServerCore(options), null), database.OpenSession());
    var request = new WireBuffer();
    request.WriteVarint(0UL); // flags
    request.WriteVarint(0UL); // timeout
    request.WriteVarint(0UL); // first batch budget
    request.WriteVarint(1UL); // items
    request.WriteVarint((1UL << 3) | (ulong)(ItemFlags.HasText | ItemFlags.HasKeys));
    request.WriteString("SELECT b FROM t ORDER BY id");
    request.WriteVarint(0UL); // parameters
    await session.ExecuteCoreAsync(request.WrittenMemory, 0, default);
    Assert.That(session.Response.Array[0], Is.EqualTo((byte)WireStatus.Ok));

    // The first row is held: its bytes, from an offset, for a count, in messages of what each read can take.
    var part = Messages(await Drain(session.OpenValueStream(1, 0, 65_530, 20), 64 * 1024));
    Assert.That(part.Select(m => m.Kind), Is.EqualTo(new[] { StreamMessage.Bytes }));
    Assert.That(part[0].Body, Is.EqualTo(Bytes(100_000, 1)[65_530..65_550]));
    var rest = Messages(await Drain(session.OpenValueStream(1, 0, 1, 0), 3));
    Assert.That(rest.SelectMany(m => m.Body).ToArray(), Is.EqualTo(Bytes(100_000, 1)[1..]));
    Assert.That(Messages(await Drain(session.OpenValueStream(1, 0, 100_000, 0), 64)), Is.Empty);

    // A cursor stream steps past the row and holds the next one; a value stream then reads that one.
    var cursor = Messages(await Drain(session.OpenCursorStream(1, 0), 64 * 1024));
    Assert.That(cursor.Select(m => m.Kind), Is.EqualTo(new[] { StreamMessage.Batch }), "the stream ends after a batch with references");
    var whole = Messages(await Drain(session.OpenValueStream(1, 0, 0, 0), 64 * 1024));
    Assert.That(whole.SelectMany(m => m.Body).ToArray(), Is.EqualTo(Bytes(100_000, 2)));

    // A stream that started on the row fails once the cursor moves on, and so does one that starts after.
    var started = session.OpenValueStream(1, 0, 0, 0);
    var buffer = new byte[64 * 1024];
    Assert.That(await started.ReadAsync(buffer), Is.GreaterThan(5));
    await session.CloseCursorAsync(1);
    foreach (var stream in new[] { started, session.OpenValueStream(1, 0, 0, 0) })
    {
      var messages = Messages(await Drain(stream, 64 * 1024));
      Assert.That(messages.Select(m => m.Kind), Is.EqualTo(new[] { StreamMessage.Error }));
      var reader = new WireReader(messages[0].Body);
      Assert.That(WireError.Read(ref reader).Code, Is.EqualTo(ZoneTreeSqlErrorCode.Misuse));
    }
    await session.CloseAsync();
  }

  /// <summary>Runs an execute request of items that define and run statement texts; asserts it succeeded.</summary>
  static async Task Execute(ServerSession session, params (int Number, string Sql)[] items)
  {
    var request = new WireBuffer();
    request.WriteVarint(0UL); // flags
    request.WriteVarint(0UL); // timeout
    request.WriteVarint(0UL); // first batch budget
    request.WriteVarint((ulong)items.Length);
    foreach (var (number, sql) in items)
    {
      request.WriteVarint(((ulong)number << 3) | (ulong)(ItemFlags.HasText | ItemFlags.HasKeys));
      request.WriteString(sql);
      request.WriteVarint(0UL); // parameters
    }
    await session.ExecuteCoreAsync(request.WrittenMemory, 0, default);
    Assert.That(session.Response.Array[0], Is.EqualTo((byte)WireStatus.Ok));
  }

  [Test]
  public async Task ACursorOfAReadOnlyTransactionReadsOnAfterItEnds()
  {
    using var database = ZoneTreeSqlDatabase.OpenInMemory();
    using (var setup = database.OpenSession())
    {
      setup.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB)");
      setup.Execute("INSERT INTO t VALUES (1, ?1), (2, ?2)", Bytes(100_000, 1), Bytes(100_000, 2));
    }
    var options = new ZoneTreeSqlServerOptions { LargeValueBytes = Limit };
    options.Databases["main"] = database;
    var sql = database.OpenSession();
    sql.ReadOnly = true;
    var session = new ServerSession(1, new ServerConnection(new ServerCore(options), null), sql, readOnly: true);

    // A read-only session's transaction: its query holds the first row, then the transaction commits.
    await Execute(session, (1, "BEGIN"), (2, "SELECT b FROM t"));
    await Execute(session, (3, "COMMIT"));

    // The cursor reads on in the transaction's snapshot: the row's value, then the next row and its value.
    var first = Messages(await Drain(session.OpenValueStream(2, 0, 0, 0), 64 * 1024));
    Assert.That(first.Select(m => m.Kind).Distinct(), Is.EqualTo(new[] { StreamMessage.Bytes }));
    Assert.That(first.SelectMany(m => m.Body).ToArray(), Is.EqualTo(Bytes(100_000, 1)));
    var cursor = Messages(await Drain(session.OpenCursorStream(2, 0), 64 * 1024));
    Assert.That(cursor.Select(m => m.Kind), Is.EqualTo(new[] { StreamMessage.Batch }));
    var second = Messages(await Drain(session.OpenValueStream(2, 0, 0, 0), 64 * 1024));
    Assert.That(second.Select(m => m.Kind).Distinct(), Is.EqualTo(new[] { StreamMessage.Bytes }));
    Assert.That(second.SelectMany(m => m.Body).ToArray(), Is.EqualTo(Bytes(100_000, 2)));
    var end = Messages(await Drain(session.OpenCursorStream(2, 0), 64 * 1024));
    Assert.That(end.Select(m => m.Kind), Is.EqualTo(new[] { StreamMessage.End }));
    await session.CloseAsync();
  }

  [Test]
  public async Task ValuesJustUnderAndOverTheLimitRoundTrip()
  {
    await Session.ExecuteAsync("CREATE TABLE t (id INTEGER PRIMARY KEY, s TEXT, b BLOB, n INTEGER)");
    int[] lengths = [0, 1, Limit - 1, Limit, Limit + 1, 3 * Limit, 200_000];
    for (var i = 0; i < lengths.Length; ++i)
      await Session.ExecuteAsync("INSERT INTO t VALUES (?1, ?2, ?3, ?4)", i, Text(lengths[i], i), Bytes(lengths[i], i), i);
    await Session.ExecuteAsync("INSERT INTO t VALUES (?1, NULL, NULL, NULL)", lengths.Length);

    var statement = Session.Prepare("SELECT id, s, b, n FROM t ORDER BY id");
    var rows = 0;
    while (await statement.StepAsync())
    {
      var id = statement.GetInt32(0);
      Assert.That(id, Is.EqualTo(rows++));
      if (id == lengths.Length)
      {
        Assert.That((statement.IsNull(1), statement.IsNull(2), statement.GetLength(1), statement.GetLength(2)), Is.EqualTo((true, true, -1L, -1L)));
        Assert.That((statement.GetString(1), statement.GetBlob(2)), Is.EqualTo(((string)null, (byte[])null)));
        continue;
      }
      var length = lengths[id];
      var text = Text(length, id);
      var bytes = Bytes(length, id);
      // The lengths come with the row.
      Assert.That((statement.GetLength(1), statement.GetLength(2)), Is.EqualTo(((long)length, (long)length)));
      Assert.That(statement.IsNull(1) || statement.IsNull(2), Is.False);
      Assert.That(statement.GetString(1), Is.EqualTo(text));
      Assert.That(statement.GetUtf8(1).ToArray(), Is.EqualTo(Encoding.UTF8.GetBytes(text)));
      Assert.That(statement.GetValue(1).TextValue, Is.EqualTo(text));
      Assert.That(statement.GetBlob(2), Is.EqualTo(bytes));
      Assert.That(statement.GetValue(2).Span.ToArray(), Is.EqualTo(bytes));
      Assert.That(statement.GetValue(2).Type, Is.EqualTo(SqlType.Blob));
      Assert.That(statement.GetInt64(3), Is.EqualTo(id));
      // A part, from the middle.
      var part = new byte[7];
      var n = statement.ReadBytes(2, length / 2, part);
      Assert.That(part[..n], Is.EqualTo(bytes.AsSpan(length / 2, Math.Min(7, length - length / 2)).ToArray()));
    }
    Assert.That(rows, Is.EqualTo(lengths.Length + 1));
  }

  [Test]
  public void OnlyValuesPastTheLimitTravelAsReferences()
  {
    using var c = Open();
    c.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, s TEXT, b BLOB)");
    c.Execute("INSERT INTO t VALUES (1, @s, @b)", new { s = Text(Limit, 1), b = Bytes(Limit, 1) });
    c.Execute("INSERT INTO t VALUES (2, @s, @b)", new { s = Text(Limit + 1, 2), b = Bytes(Limit + 1, 2) });
    c.Execute("INSERT INTO t VALUES (3, 'small', x'00')");

    using var command = c.CreateCommand();
    command.CommandText = "SELECT s, b FROM t ORDER BY id";
    using var reader = command.ExecuteReader();
    var streams = new List<(Stream Text, Stream Bytes)>();
    while (reader.Read())
      streams.Add((reader.GetStream(0), reader.GetStream(1)));
    Assert.That(streams, Has.Count.EqualTo(3));

    // A value at the limit came with its row, and its stream reads after the reader moved on.
    var copy = new MemoryStream();
    streams[0].Bytes.CopyTo(copy);
    Assert.That(copy.ToArray(), Is.EqualTo(Bytes(Limit, 1)));
    Assert.That(new StreamReader(streams[0].Text).ReadToEnd(), Is.EqualTo(Text(Limit, 1)));

    // One past it came as a reference: when the reader moved on, its open streams read the rest of the value
    // from the server, as embedded's do, and read on from memory.
    Assert.That((streams[1].Text.Length, streams[1].Bytes.Length), Is.EqualTo(((long)Limit + 1, (long)Limit + 1)));
    copy = new MemoryStream();
    streams[1].Bytes.CopyTo(copy);
    Assert.That(copy.ToArray(), Is.EqualTo(Bytes(Limit + 1, 2)));
    Assert.That(new StreamReader(streams[1].Text).ReadToEnd(), Is.EqualTo(Text(Limit + 1, 2)));
  }

  [Test]
  public async Task SeveralLargeColumnsOfARowBesideNullsAndEmptyValues()
  {
    await Session.ExecuteAsync("CREATE TABLE w (id INTEGER PRIMARY KEY, a TEXT, b BLOB, c TEXT, d BLOB, e TEXT, f INTEGER)");
    await Session.ExecuteAsync("INSERT INTO w VALUES (1, ?1, ?2, NULL, x'', 'small', 7)", Text(10_000, 1), Bytes(20_000, 2));
    await Session.ExecuteAsync("INSERT INTO w VALUES (2, '', NULL, ?1, ?2, NULL, NULL)", Text(5_000, 3), Bytes(9_000, 4));
    await Session.ExecuteAsync("INSERT INTO w VALUES (3, 'x', x'01', 'y', x'02', 'z', 9)");
    var expected = new[]
    {
      new object[] { 1L, Text(10_000, 1), Bytes(20_000, 2), DBNull.Value, Array.Empty<byte>(), "small", 7L },
      new object[] { 2L, "", DBNull.Value, Text(5_000, 3), Bytes(9_000, 4), DBNull.Value, DBNull.Value },
      new object[] { 3L, "x", new byte[] { 1 }, "y", new byte[] { 2 }, "z", 9L },
    };

    // Native: every column, read from the last to the first, and twice.
    var statement = Session.Prepare("SELECT * FROM w ORDER BY id");
    var row = 0;
    while (await statement.StepAsync())
    {
      for (var pass = 0; pass < 2; ++pass)
      {
        for (var col = 6; col >= 0; --col)
          Assert.That(statement.GetValue(col).ToObject(), Is.EqualTo(expected[row][col]), $"row {row}, column {col}");
      }
      ++row;
    }
    Assert.That(row, Is.EqualTo(3));

    // ADO.NET: two large values of a row read a part at a time, in turn, each going on where it left off.
    using var c = Open();
    using var command = c.CreateCommand();
    command.CommandText = "SELECT a, b, c, d FROM w WHERE id = 1";
    using var reader = command.ExecuteReader();
    Assert.That(reader.Read(), Is.True);
    Assert.That((reader.GetBytes(0, 0, null, 0, 0), reader.GetBytes(1, 0, null, 0, 0)), Is.EqualTo((10_000L, 20_000L)));
    Assert.That((reader.IsDBNull(2), reader.GetBytes(3, 0, null, 0, 0)), Is.EqualTo((true, 0L)));
    var a = new MemoryStream();
    var b = new MemoryStream();
    var buffer = new byte[999];
    long at = 0;
    while (true)
    {
      var na = reader.GetBytes(0, at, buffer, 0, buffer.Length);
      a.Write(buffer, 0, (int)na);
      var nb = reader.GetBytes(1, at, buffer, 0, buffer.Length);
      b.Write(buffer, 0, (int)nb);
      if (na == 0 && nb == 0)
        break;
      at += buffer.Length;
    }
    Assert.That(Encoding.UTF8.GetString(a.ToArray()), Is.EqualTo(Text(10_000, 1)));
    Assert.That(b.ToArray(), Is.EqualTo(Bytes(20_000, 2)));
    Assert.That(reader.GetString(0), Is.EqualTo(Text(10_000, 1)));
    Assert.That(reader.Read(), Is.False);
  }

  [Test]
  public async Task LargeValuesInConsecutiveRowsAndInTheMiddleOfAStream()
  {
    await Session.ExecuteAsync("CREATE TABLE s (id INTEGER PRIMARY KEY, v BLOB, t TEXT)");
    var large = new HashSet<int> { 0, 1, 2, 150, 151, 152, 300, 397, 399 };
    byte[] Value(int i) => large.Contains(i) ? Bytes(Limit + 1 + i, i) : Bytes(i % 50, i);
    string Words(int i) => large.Contains(i) && i % 2 == 0 ? Text(2 * Limit + i, i) : $"row {i}";
    var insert = Session.CreateBatch();
    for (var i = 0; i < 400; ++i)
      insert.Add("INSERT INTO s VALUES (?1, ?2, ?3)", i, Value(i), Words(i));
    await insert.ExecuteAsync();

    // Small batches: the first rows ride in the response, the rest stream, and each large value's row ends a batch.
    Session.FetchBytes = 1024;
    var statement = Session.Prepare("SELECT id, v, t FROM s ORDER BY id");
    var next = 0;
    while (await statement.StepAsync())
    {
      var id = statement.GetInt32(0);
      Assert.That(id, Is.EqualTo(next++));
      // Some rows' large values are read, others are left unread.
      if (id % 3 != 1)
      {
        Assert.That(statement.GetBlob(1), Is.EqualTo(Value(id)), $"row {id}");
        Assert.That(statement.GetString(2), Is.EqualTo(Words(id)), $"row {id}");
      }
      else
        Assert.That(statement.GetLength(1), Is.EqualTo(Value(id).Length));
    }
    Assert.That(next, Is.EqualTo(400));

    // The same through ADO.NET, with the rows after a large value's row in a stream opened again.
    using var c = Open("Fetch Size=1024");
    Assert.That(c.Query<(long Id, byte[] V, string T)>("SELECT id, v, t FROM s ORDER BY id").Select(r => (r.Id, r.V.Length, r.T)),
        Is.EqualTo(Enumerable.Range(0, 400).Select(i => ((long)i, Value(i).Length, Words(i)))));
  }

  [Test]
  public async Task PartialReadsOfAValueStoredOutOfRowStopAtChunkEdges()
  {
    var blob = Bytes(Huge, 7);
    var text = WideText(1024 * 1024, 8);
    await Session.ExecuteAsync("CREATE TABLE big (id INTEGER PRIMARY KEY, b BLOB, t TEXT)");
    await Session.ExecuteAsync("INSERT INTO big VALUES (1, ?1, ?2)", blob, text);
    var utf8 = Encoding.UTF8.GetBytes(text);

    using var c = Open();
    using var command = c.CreateCommand();
    command.CommandText = "SELECT b, t FROM big";
    using var reader = command.ExecuteReader();
    Assert.That(reader.Read(), Is.True);

    // GetBytes at the edges of the 64 KiB chunks, and past the end.
    Assert.That(reader.GetBytes(0, 0, null, 0, 0), Is.EqualTo(Huge));
    var buffer = new byte[10];
    foreach (long offset in new long[] { 0, 65_535, 65_536, 65_537, 131_071, 131_072, 655_355, Huge - 10, Huge - 3, Huge - 1, Huge, Huge + 100 })
    {
      var n = reader.GetBytes(0, offset, buffer, 0, buffer.Length);
      var expected = (int)Math.Clamp(Huge - offset, 0, buffer.Length);
      Assert.That(n, Is.EqualTo(expected), $"offset {offset}");
      Assert.That(buffer[..(int)n], Is.EqualTo(blob.AsSpan((int)Math.Min(offset, Huge), expected).ToArray()), $"offset {offset}");
    }

    // Sequential GetBytes with a buffer that never meets a chunk edge.
    var copy = new MemoryStream();
    var chunk = new byte[10_007];
    long at = 0;
    for (long n; (n = reader.GetBytes(0, at, chunk, 3, chunk.Length - 3)) > 0; at += n)
      copy.Write(chunk, 3, (int)n);
    Assert.That(copy.ToArray(), Is.EqualTo(blob));

    // A stream that seeks across an edge, then reads all of it.
    using (var stream = reader.GetStream(0))
    {
      Assert.That((stream.CanSeek, stream.Length), Is.EqualTo((true, (long)Huge)));
      stream.Seek(65_536 - 3, SeekOrigin.Begin);
      var six = new byte[6];
      stream.ReadExactly(six);
      Assert.That(six, Is.EqualTo(blob.AsSpan(65_533, 6).ToArray()));
      stream.Position = 0;
      var all = new MemoryStream();
      await stream.CopyToAsync(all);
      Assert.That(all.ToArray(), Is.EqualTo(blob));
    }

    // GetChars: the length, sequential reads, then reads at chosen places.
    Assert.That(reader.GetBytes(1, 0, null, 0, 0), Is.EqualTo(utf8.Length));
    Assert.That(reader.GetChars(1, 0, null, 0, 0), Is.EqualTo(text.Length));
    var chars = new StringBuilder();
    var block = new char[4_099];
    long position = 0;
    for (long n; (n = reader.GetChars(1, position, block, 0, block.Length)) > 0; position += n)
      chars.Append(block, 0, (int)n);
    Assert.That(chars.ToString(), Is.EqualTo(text));
    foreach (var p in new[] { text.Length - 3, 10, 70_000 })
    {
      var n = reader.GetChars(1, p, block, 1, 3);
      Assert.That(new string(block, 1, (int)n), Is.EqualTo(text.Substring(p, Math.Min(3, text.Length - p))));
    }
    Assert.That(reader.GetTextReader(1).ReadToEnd(), Is.EqualTo(text));
    Assert.That(reader.GetFieldValue<string>(1), Is.EqualTo(text));
    Assert.That(reader.Read(), Is.False);

    // The native API reads the same parts, and the whole value.
    var statement = Session.Prepare("SELECT b, t FROM big");
    Assert.That(await statement.StepAsync(), Is.True);
    Assert.That((statement.GetLength(0), statement.GetLength(1)), Is.EqualTo(((long)Huge, (long)utf8.Length)));
    var part = new byte[5];
    Assert.That(statement.ReadBytes(0, 65_534, part), Is.EqualTo(5));
    Assert.That(part, Is.EqualTo(blob.AsSpan(65_534, 5).ToArray()));
    Assert.That(await statement.ReadBytesAsync(0, Huge - 2, part), Is.EqualTo(2));
    Assert.That(part[..2], Is.EqualTo(blob.AsSpan(Huge - 2, 2).ToArray()));
    Assert.That(statement.ReadBytes(0, Huge, part), Is.Zero);
    Assert.That(statement.GetValue(0).Span.SequenceEqual(blob), Is.True);
    Assert.That(statement.GetString(1), Is.EqualTo(text));
    // Once read whole, parts come from the copy in hand.
    Assert.That(await statement.ReadBytesAsync(1, 1, part), Is.EqualTo(5));
    Assert.That(part, Is.EqualTo(utf8.AsSpan(1, 5).ToArray()));
    Assert.That(await statement.StepAsync(), Is.False);
  }

  [Test]
  public void AnOpenStreamReadsOnAfterTheReaderMovedOn()
  {
    using var c = Open();
    c.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB, s TEXT)");
    c.Execute("INSERT INTO t VALUES (1, @b, @s), (2, @b, @s)", new { b = Bytes(3 * Limit, 1), s = Text(3 * Limit, 1) });
    using var command = c.CreateCommand();
    command.CommandText = "SELECT b, s FROM t ORDER BY id";
    using var reader = command.ExecuteReader();
    Assert.That(reader.Read(), Is.True);
    var stream = reader.GetStream(0);
    var text = reader.GetTextReader(1);
    var first = new byte[100];
    stream.ReadExactly(first);
    Assert.That(first, Is.EqualTo(Bytes(3 * Limit, 1)[..100]));
    Assert.That(text.Read(), Is.EqualTo(Text(3 * Limit, 1)[0]));

    // Moving on reads the rest of each open stream's value: they go on where they were, as embedded's do.
    Assert.That(reader.Read(), Is.True);
    var rest = new MemoryStream();
    stream.CopyTo(rest);
    Assert.That(rest.ToArray(), Is.EqualTo(Bytes(3 * Limit, 1)[100..]));
    Assert.That(text.ReadToEnd(), Is.EqualTo(Text(3 * Limit, 1)[1..]));
    // The next row's values read as they should.
    Assert.That(reader.GetFieldValue<byte[]>(0), Is.EqualTo(Bytes(3 * Limit, 1)));
    // A stream opened on the last row is kept when the reader passes it, and one not yet read from too.
    var held = reader.GetStream(0);
    var unread = reader.GetStream(1);
    Assert.That(held.ReadByte(), Is.EqualTo(Bytes(3 * Limit, 1)[0]));
    Assert.That(reader.Read(), Is.False);
    rest = new MemoryStream();
    held.CopyTo(rest);
    Assert.That(rest.ToArray(), Is.EqualTo(Bytes(3 * Limit, 1)[1..]));
    Assert.That(new StreamReader(unread).ReadToEnd(), Is.EqualTo(Text(3 * Limit, 1)));
    reader.Close();
    Assert.That(c.ExecuteScalar<long>("SELECT count(*) FROM t"), Is.EqualTo(2), "the connection goes on");
  }

  [Test]
  public async Task AScriptGoesOnAfterALargeValuesRow()
  {
    await Session.ExecuteAsync("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT); CREATE TABLE log (n INTEGER)");
    await Session.ExecuteAsync("INSERT INTO t VALUES (1, ?1), (2, 'two')", Text(50_000, 1));
    const string script = "SELECT id, v FROM t ORDER BY id; SELECT 42; INSERT INTO log VALUES (1); SELECT count(*) FROM log";

    // Native: the large value is read, then the script goes on.
    var rows = await Rows(Session.Prepare(script));
    Assert.That(rows, Is.EqualTo(new[]
    {
      new object[] { 1L, Text(50_000, 1) },
      new object[] { 2L, "two" },
      new object[] { 42L },
      new object[] { 1L },
    }));

    // ADO.NET: the large value is left unread, part read, then the reader moves to the next results.
    using var c = Open();
    using var command = c.CreateCommand();
    command.CommandText = script;
    using (var reader = command.ExecuteReader())
    {
      Assert.That(reader.Read(), Is.True);
      var part = new char[5];
      Assert.That(reader.GetChars(1, 2, part, 0, 5), Is.EqualTo(5));
      Assert.That(new string(part), Is.EqualTo(Text(50_000, 1).Substring(2, 5)));
      Assert.That(reader.NextResult(), Is.True);
      Assert.That((reader.Read(), reader.GetInt64(0)), Is.EqualTo((true, 42L)));
      Assert.That(reader.NextResult(), Is.True);
      Assert.That((reader.Read(), reader.GetInt64(0)), Is.EqualTo((true, 2L)));
      Assert.That(reader.NextResult(), Is.False);
    }

    // A large value's row as the only row of a statement, then the next statement's result.
    const string two = "SELECT v FROM t WHERE id = 1; SELECT count(*) FROM log";
    Assert.That(c.Query<string>(two).Single(), Has.Length.EqualTo(50_000));
    using var multi = await c.QueryMultipleAsync(two);
    Assert.That(await multi.ReadSingleAsync<string>(), Is.EqualTo(Text(50_000, 1)));
    Assert.That(await multi.ReadSingleAsync<long>(), Is.EqualTo(2));
  }

  public sealed class Document
  {
    public long Id { get; set; }
    public string Body { get; set; }
    public byte[] Data { get; set; }
  }

  [Test]
  public async Task DapperReadsLargeValues()
  {
    await using var c = Open();
    await c.ExecuteAsync("CREATE TABLE docs (id INTEGER PRIMARY KEY, body TEXT, data BLOB)");
    for (var i = 1; i <= 5; ++i)
      await c.ExecuteAsync("INSERT INTO docs VALUES (@id, @body, @data)", new { id = i, body = WideText(i * 3_000, i), data = Bytes(i * 2_000, i) });

    var documents = (await c.QueryAsync<Document>("SELECT id, body, data FROM docs ORDER BY id")).ToList();
    Assert.That(documents.Select(d => (d.Id, d.Body, d.Data)),
        Is.EqualTo(Enumerable.Range(1, 5).Select(i => ((long)i, WideText(i * 3_000, i), Bytes(i * 2_000, i)))));
    Assert.That(c.QuerySingle<Document>("SELECT id, body, data FROM docs WHERE id = 4").Data, Is.EqualTo(Bytes(8_000, 4)));
    Assert.That(await c.ExecuteScalarAsync<string>("SELECT body FROM docs WHERE id = 5"), Is.EqualTo(WideText(15_000, 5)));
    Assert.That(c.Query<byte[]>("SELECT data FROM docs ORDER BY id").Select(d => d.Length), Is.EqualTo(new[] { 2_000, 4_000, 6_000, 8_000, 10_000 }));
  }

  [Test]
  public async Task RemoteRowsAreEmbeddedRows()
  {
    const string schema = "CREATE TABLE m (id INTEGER PRIMARY KEY, t TEXT, b BLOB, j JSON, n REAL)";
    string[] queries =
    [
      "SELECT * FROM m ORDER BY id",
      "SELECT id, length(t), b, t FROM m WHERE id % 3 = 0 ORDER BY id",
      "SELECT t || '!', upper(t), substr(b, 2, 3), zeroblob(5000), length(zeroblob(9000)) FROM m WHERE id < 12 ORDER BY id",
      "SELECT j ->> '$.k', typeof(b), b IS NULL FROM m ORDER BY id DESC",
      "SELECT group_concat(t, '|') FROM m WHERE id < 8",
      "SELECT t FROM m ORDER BY length(t) DESC, id LIMIT 7",
    ];
    using var embeddedDatabase = ZoneTreeSqlDatabase.OpenInMemory();
    using var embedded = embeddedDatabase.OpenSession();
    embedded.Execute(schema);
    await Session.ExecuteAsync(schema);
    for (var i = 1; i <= 40; ++i)
    {
      var length = i % 4 == 0 ? Limit + i * 97 : i * 37;
      object[] values = [i, i % 7 == 0 ? null : WideText(length, i), i % 5 == 0 ? null : Bytes(length * 2, i), $"{{\"k\": \"{Text(length, -i)}\"}}", i / 2.0];
      embedded.Execute("INSERT INTO m VALUES (?1, ?2, ?3, ?4, ?5)", values);
      await Session.ExecuteAsync("INSERT INTO m VALUES (?1, ?2, ?3, ?4, ?5)", values);
    }

    Session.FetchBytes = 2048;
    foreach (var sql in queries)
    {
      using var statement = embedded.Prepare(sql);
      Assert.That(await Rows(Session.Prepare(sql)), Is.EqualTo(Rows(statement)), sql);
    }
  }

  [Test]
  public async Task AtomicBatchesSendLargeValuesWithTheirRows()
  {
    await using var c = Open();
    await c.ExecuteAsync("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB)");
    await c.ExecuteAsync("INSERT INTO t VALUES (1, @b), (2, @c)", new { b = Bytes(Limit * 5, 1), c = Bytes(Limit * 2, 2) });
    await using var batch = c.CreateBatch();
    batch.Atomic = true;
    batch.BatchCommands.Add(new ZoneTreeSqlClientBatchCommand { CommandText = "SELECT id, b FROM t ORDER BY id" });
    batch.BatchCommands.Add(new ZoneTreeSqlClientBatchCommand { CommandText = "UPDATE t SET b = x'00' WHERE id = 2" });
    await using var reader = await batch.ExecuteReaderAsync();
    Assert.That(reader.Read(), Is.True);
    var stream = reader.GetStream(1);
    Assert.That(reader.Read(), Is.True);
    Assert.That(reader.GetFieldValue<byte[]>(1), Is.EqualTo(Bytes(Limit * 2, 2)));
    Assert.That(reader.Read(), Is.False);
    // The values came with their rows, read inside the transaction, so a stream reads on after the reader moved.
    var copy = new MemoryStream();
    stream.CopyTo(copy);
    Assert.That(copy.ToArray(), Is.EqualTo(Bytes(Limit * 5, 1)));
  }

  [Test]
  public async Task ParametersPastTheMessageLimitAreRefusedBeforeTheySail()
  {
    await Session.ExecuteAsync("CREATE TABLE t (id INTEGER PRIMARY KEY, b BLOB)");
    var e = Assert.ThrowsAsync<ZoneTreeSqlException>(async () =>
        await Session.ExecuteAsync("INSERT INTO t VALUES (1, ?1)", new byte[WireProtocol.MaxPayloadBytes]));
    Assert.That(e.Code, Is.EqualTo(ZoneTreeSqlErrorCode.TooBig));
    // The connection and its session go on, and a large value within the limit travels.
    var large = Bytes(5 * 1024 * 1024, 3);
    await Session.ExecuteAsync("INSERT INTO t VALUES (2, ?1)", large);
    var statement = Session.Prepare("SELECT b FROM t");
    Assert.That(await statement.StepAsync(), Is.True);
    Assert.That(statement.GetBlob(0), Is.EqualTo(large));
    await statement.ResetAsync();
  }
}

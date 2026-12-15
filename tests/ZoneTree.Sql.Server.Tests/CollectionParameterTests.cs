using ZoneTree.Sql.Protocol;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Server.Tests;

public sealed class CollectionParameterTests : AdoNetTestBase
{
  [Test]
  public async Task PackedValuesRoundTripWithNullsAndDifferentTypes()
  {
    await using var q = Session.Prepare("SELECT ?1 IN @items, ?1 NOT IN @items");
    async Task Check<T>(T value, T other) where T : struct
    {
      q.Bind(1, value);
      q.BindList("items", new T?[] { other, null, value });
      Assert.That(await q.StepAsync() && q.GetBoolean(0) && !q.GetBoolean(1), Is.True, typeof(T).Name);
      await q.ResetAsync();
      q.BindList(2, new T?[] { other, null });
      Assert.That(q.Step() && q.IsNull(0) && q.IsNull(1), Is.True, typeof(T).Name);
      await q.ResetAsync();
      q.BindList(2, Array.Empty<T>());
      Assert.That(q.Step() && !q.GetBoolean(0) && q.GetBoolean(1), Is.True);
      await q.ResetAsync();
      q.ClearBindings();
    }
    await Check(long.MinValue, long.MaxValue);
    await Check(1.25, 0.125);
    await Check(true, false);
    await Check(decimal.MaxValue, decimal.MinValue);
    await Check(Guid.NewGuid(), Guid.Empty);
    await Check(DateOnly.MaxValue, DateOnly.MinValue);
    await Check(TimeOnly.MaxValue, TimeOnly.MinValue);
    await Check(DateTime.MaxValue, DateTime.MinValue);
    q.Bind(1, "ᚠλ");
    q.BindList(2, new string[] { "", null, "ᚠλ" });
    Assert.That(q.Step() && q.GetBoolean(0), Is.True);
    await q.ResetAsync();
    q.Bind(1, new byte[] { 0, 1, 0 });
    q.BindList(2, new byte[][] { null, [], [0, 1, 0] });
    Assert.That(q.Step() && q.GetBoolean(0), Is.True);
  }

  [TestCase(true)]
  [TestCase(false)]
  public async Task BatchesKeepTheirOwnValues(bool atomic)
  {
    await Session.ExecuteAsync("CREATE TABLE t(id INTEGER PRIMARY KEY); INSERT INTO t VALUES (1),(2),(3),(4)");
    var batch = Session.CreateBatch();
    batch.Atomic = atomic;
    const string sql = "DELETE FROM t WHERE id IN @ids";
    batch.Add(sql).BindList("ids", new long?[] { null, 2, 2 });
    batch.Add(sql).BindList("ids", new long[] { 1, 4 });
    Assert.That(await batch.ExecuteAsync(), Is.EqualTo(3));
    Assert.That(await Session.ExecuteScalarAsync("SELECT id FROM t"), Is.EqualTo(3));
  }

  [Test]
  public async Task CursorAndScriptKeepInputUntilTheLastRow()
  {
    Session.FetchBytes = 128;
    await using var q = Session.Prepare("SELECT value FROM generate_series(1, 4000) WHERE value IN ?1; SELECT 10 IN ?1");
    q.BindList(1, Enumerable.Range(1, 100_000).Select(i => (long)i).ToArray());
    Assert.That(await q.NextResultAsync(), Is.True);
    long rows = 0;
    while (await q.ReadResultAsync())
      Assert.That(q.GetInt64(0), Is.EqualTo(++rows));
    Assert.That(rows, Is.EqualTo(4_000));
    Assert.That(await q.NextResultAsync(), Is.True);
    Assert.That(await q.ReadResultAsync() && q.GetBoolean(0), Is.True);
    Assert.That(await q.NextResultAsync(), Is.False);
    await q.ResetAsync();
    q.ClearBindings();
    Assert.ThrowsAsync<ZoneTreeSqlException>(async () => await q.StepAsync());
  }

  [Test]
  public void AdoNetRebindsWithTheSameKey()
  {
    using var c = Open();
    using var command = c.CreateCommand();
    command.CommandText = "SELECT 'a' COLLATE NOCASE IN @items";
    var parameter = command.Parameters.AddWithValue("items", new[] { "A", "B" });
    Assert.That(command.ExecuteScalar(), Is.EqualTo(true));
    parameter.Value = new List<string> { "B" };
    Assert.That(command.ExecuteScalar(), Is.EqualTo(false));
    parameter.Value = new int[] { 1 };
    Assert.Throws<ZoneTreeSqlException>(() => command.ExecuteScalar());
    parameter.Value = new string[] { "a" };
    Assert.That(command.ExecuteScalar(), Is.EqualTo(true));
  }
}

public sealed class WireListTests
{
  [Test]
  public void Int32AndInt64ArraysHaveIdenticalWireValues()
  {
    var narrow = new WireBuffer();
    var wide = new WireBuffer();
    WireList.Write(narrow, SqlList.From(new int[] { int.MinValue, -1, 0, int.MaxValue }));
    WireList.Write(wide, SqlList.From(new long[] { int.MinValue, -1, 0, int.MaxValue }));
    Assert.That(narrow.WrittenSpan.SequenceEqual(wide.WrittenSpan), Is.True);
  }

  [Test]
  public void IntegerArrayHasOneTagAndOneCount()
  {
    var output = new WireBuffer();
    WireList.Write(output, SqlList.From(new long[] { 42, -1, 500 }));
    Assert.That(output.Length, Is.EqualTo(1 + 4 + 1 + 3 * sizeof(long)));
    var reader = new WireReader(output.WrittenSpan);
    Assert.That(reader.ReadByte(), Is.EqualTo(WireList.ListBit | (byte)SqlType.Integer));
    Assert.That(reader.ReadInt32(), Is.EqualTo(25));
    Assert.That(reader.ReadCount(), Is.EqualTo(3));
    Assert.That(reader.ReadInt64(), Is.EqualTo(42));
    Assert.That(reader.ReadInt64(), Is.EqualTo(-1));
    Assert.That(reader.ReadInt64(), Is.EqualTo(500));
    Assert.That(reader.End, Is.True);
  }

  [Test]
  public void RejectsBadLengthsTagsAndImpossibleValues()
  {
    static void Reject(byte tag, params byte[] body)
    {
      var output = new WireBuffer();
      output.WriteInt32(body.Length);
      output.WriteBytes(body);
      Assert.Throws<WireFormatException>(() =>
      {
        long budget = WireProtocol.MaxPayloadBytes;
        var reader = new WireReader(output.WrittenSpan);
        WireList.Read((byte)(WireList.ListBit | tag), ref reader, ref budget);
      });
    }
    Reject(0, 0);
    Reject(15, 0);
    Reject((byte)SqlType.Integer, 255, 255, 255, 255, 7);
    Reject((byte)SqlType.Integer, 1, 0);
    Reject((byte)SqlType.Boolean, 1, 2);
    Reject((byte)SqlType.Boolean | WireValue.NullBit, 1, 2, 0);
    Reject((byte)SqlType.Text, 1, 2, 65);
    Reject((byte)SqlType.Text, 0, 0);
    Reject((byte)SqlType.Date, 1, 255, 255, 255, 255);
  }
}

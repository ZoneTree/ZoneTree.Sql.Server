using System.Buffers.Binary;
using System.Text;
using ZoneTree.Sql.Protocol;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Server.Fuzz;

/// <summary>An item of an execute request: a statement number, maybe its text, keys and start, and its values.</summary>
sealed class Item
{
  public int Number;
  public string Sql;
  public bool HasKeys;
  public int Start = -1;
  public string[] Keys = [];
  public int Values;
}

/// <summary>Builds the requests of docs/protocol.md, field by field.</summary>
static class Requests
{
  /// <summary>hello; without features, as a hello that leaves them out.</summary>
  public static Message Hello(ulong version, string application, ulong? features)
  {
    var message = new Message().Varint(version, FieldRole.Number).String(application, FieldRole.Name);
    return features is { } bits ? message.Varint(bits, FieldRole.Flags) : message;
  }

  public static Message OpenSession(string database, ulong flags) =>
      new Message().String(database, FieldRole.Name).Varint(flags, FieldRole.Flags);

  public static Message Session(long session) => new Message().Varint((ulong)session, FieldRole.Session);

  public static Message CloseCursor(long session, ulong number) =>
      new Message().Varint((ulong)session, FieldRole.Session).Varint(number, FieldRole.Number);

  public static Message CursorStream(long session, ulong number, ulong batchBytes) =>
      new Message().Varint((ulong)session, FieldRole.Session).Varint(number, FieldRole.Number).Varint(batchBytes, FieldRole.Count);

  public static Message ValueStream(long session, ulong number, ulong column, ulong offset, ulong count) =>
      new Message().Varint((ulong)session, FieldRole.Session).Varint(number, FieldRole.Number).Varint(column, FieldRole.Number)
          .Varint(offset, FieldRole.Count).Varint(count, FieldRole.Count);

  public static Message Execute(Rng rng, long session, ExecuteFlags flags, ulong attempts, ulong timeoutMs, ulong budget, List<Item> items)
  {
    var m = new Message().Varint((ulong)session, FieldRole.Session).Varint((ulong)flags, FieldRole.Flags);
    if ((flags & ExecuteFlags.Atomic) != 0)
      m.Varint(attempts, FieldRole.Count);
    m.Varint(timeoutMs, FieldRole.Number).Varint(budget, FieldRole.Count).Varint((ulong)items.Count, FieldRole.Count);
    foreach (var item in items)
    {
      var head = (ulong)item.Number << 3;
      if (item.Sql != null)
        head |= (ulong)ItemFlags.HasText;
      if (item.HasKeys)
        head |= (ulong)ItemFlags.HasKeys;
      if (item.Start >= 0)
        head |= (ulong)ItemFlags.HasStart;
      m.Varint(head, FieldRole.Head);
      if (item.Sql != null)
        m.String(item.Sql, FieldRole.Sql);
      if (item.Start >= 0)
        m.Varint((ulong)item.Start, FieldRole.Number);
      m.Varint((ulong)item.Values, FieldRole.Count);
      if (item.HasKeys)
      {
        foreach (var key in item.Keys)
        {
          if (key.StartsWith('?') && int.TryParse(key.AsSpan(1), out var index))
            m.Varint((ulong)index, FieldRole.Number);
          else
            m.Varint(0, FieldRole.Number).String(key, FieldRole.Name);
        }
      }
      for (var v = 0; v < item.Values; ++v)
        Value(m, rng);
    }
    return m;
  }

  /// <summary>A parameter value of any type, mostly small integers and short text, sometimes at an edge.</summary>
  public static void Value(Message m, Rng rng)
  {
    var pick = rng.Next(100);
    if (pick < 35)
    {
      m.Byte((byte)SqlType.Integer, FieldRole.Tag).Raw(Int64(rng.Chance(80) ? rng.Range(-5, 400) : (long)rng.Interesting()));
      return;
    }
    if (pick < 60)
    {
      m.Byte((byte)SqlType.Text, FieldRole.Tag).Bytes(Text(rng));
      return;
    }
    if (pick < 70)
    {
      var value = rng.Next(8) switch
      {
        0 => double.NaN,
        1 => double.PositiveInfinity,
        2 => -0.0,
        3 => double.Epsilon,
        4 => double.MaxValue,
        _ => rng.Range(-1000, 1000) / 8.0,
      };
      var bytes = new byte[8];
      BinaryPrimitives.WriteDoubleLittleEndian(bytes, value);
      m.Byte((byte)SqlType.Real, FieldRole.Tag).Raw(bytes);
      return;
    }
    if (pick < 80)
    {
      m.Byte((byte)(WireValue.NullBit | rng.Next(11)), FieldRole.Tag);
      return;
    }
    if (pick < 88)
    {
      m.Byte((byte)SqlType.Blob, FieldRole.Tag).Bytes(rng.Bytes(rng.Size(rng.Chance(5) ? 4096 : 64)));
      return;
    }
    var type = rng.Pick(OtherTypes);
    m.Byte((byte)type, FieldRole.Tag);
    switch (type)
    {
      case SqlType.Boolean:
        m.Raw(Int64(rng.Chance(80) ? rng.Next(2) : (long)rng.Interesting()));
        break;
      case SqlType.Decimal:
        {
          var bytes = new byte[16];
          if (rng.Chance(70))
            WireValue.WriteDecimal(bytes, rng.Range(-100000, 100000) / 100m);
          else
            rng.Fill(bytes);
          m.Raw(bytes);
          break;
        }
      case SqlType.Uuid:
        m.Raw(rng.Bytes(16));
        break;
      default:
        m.Raw(Int64(rng.Chance(70) ? rng.Range(-1000000, 1000000) : (long)rng.Interesting()));
        break;
    }
  }

  static readonly SqlType[] OtherTypes = [SqlType.Boolean, SqlType.Decimal, SqlType.Date, SqlType.Time, SqlType.Timestamp, SqlType.Uuid];

  static byte[] Text(Rng rng)
  {
    switch (rng.Next(10))
    {
      case 0:
        return [];
      case 1:
        return Encoding.UTF8.GetBytes(new string('L', rng.Range(200, 2000)));
      case 2:
        return rng.Bytes(rng.Size(32));
      case 3:
        return "{\"a\": [1, 2, {\"b\": null}], \"c\": \"é\"}"u8.ToArray();
      case 4:
        return "%a%"u8.ToArray();
      default:
        return Encoding.UTF8.GetBytes("v" + rng.Next(1000));
    }
  }

  static byte[] Int64(long value)
  {
    var bytes = new byte[8];
    BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
    return bytes;
  }

  // ───────────────────────────── Administration ─────────────────────────────

  /// <summary>
  /// The databases the fuzzer's administrators create, drop and back up. Never main or control, which the run checks at
  /// its end and the control session uses: main only where it is created again (and exists) or backed up.
  /// </summary>
  public static readonly string[] Databases = ["fz0", "fz1", "fz2", "fz3", "FZ1", "nope", "", ".bad", "a/b", new string('d', 129)];

  public static readonly string[] Copies = [.. Databases, "main"];

  /// <summary>
  /// The users the administrators set and remove: u0 to u3, as which some fuzzing connections log in, and names that
  /// are not valid. Never the users of the run's other connections.
  /// </summary>
  public static readonly string[] Users = ["u0", "u1", "u2", "u3", "", "bad\nname", new string('u', 129)];

  public static Message Admin(Rng rng, string operation, long ownSession)
  {
    var m = new Message();
    switch (operation)
    {
      case WireProtocol.CreateDatabase:
        m.String(rng.Pick(Copies), FieldRole.Name).Varint((ulong)rng.Next(3), FieldRole.Flags);
        break;
      case WireProtocol.DropDatabase:
        m.String(rng.Pick(Databases), FieldRole.Name);
        break;
      case WireProtocol.SetDatabaseState:
        m.String(rng.Pick(Databases), FieldRole.Name).Varint((ulong)rng.Next(3), FieldRole.Flags);
        break;
      case WireProtocol.Backup:
        m.String(rng.Pick(Copies), FieldRole.Name).String(rng.Chance(50) ? null : rng.Pick(Databases), FieldRole.Name)
            .Varint((ulong)rng.Next(4), FieldRole.Flags);
        break;
      case WireProtocol.SetUser:
        {
          var flags = (SetUserFlags)rng.Next(8);
          m.String(rng.Pick(Users), FieldRole.Name).Varint((ulong)flags, FieldRole.Flags);
          if ((flags & SetUserFlags.HasCredential) != 0)
          {
            m.Bytes(rng.Bytes(rng.Chance(90) ? 16 : rng.Size(2048)), FieldRole.Other)
                .Varint(rng.Chance(90) ? 4096 : rng.Interesting(), FieldRole.Count)
                .Bytes(rng.Bytes(rng.Chance(90) ? 32 : rng.Size(64)))
                .Bytes(rng.Bytes(rng.Chance(90) ? 32 : rng.Size(64)));
          }
          var roles = rng.Size(4);
          m.Varint((ulong)roles, FieldRole.Count);
          for (var i = 0; i < roles; ++i)
            m.String(rng.Chance(30) ? "*" : rng.Pick(Databases), FieldRole.Name).Byte((byte)rng.Next(5), FieldRole.Tag);
          break;
        }
      case WireProtocol.RemoveUser:
        m.String(rng.Pick(Users), FieldRole.Name);
        break;
      case WireProtocol.KillSession:
        m.Varint(rng.Chance(80) && ownSession > 0 ? (ulong)ownSession : rng.Interesting(), FieldRole.Session);
        break;
    }
    return m;
  }

  /// <summary>The administration operations a fuzzing administrator sends. Not admin.drain: the run drains at its end.</summary>
  public static readonly string[] AdminOperations =
  [
    WireProtocol.ListDatabases, WireProtocol.CreateDatabase, WireProtocol.DropDatabase, WireProtocol.SetDatabaseState, WireProtocol.Backup,
    WireProtocol.ListUsers, WireProtocol.SetUser, WireProtocol.RemoveUser, WireProtocol.ListSessions, WireProtocol.KillSession, "admin.nope", "admin.",
  ];
}

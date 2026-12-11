using System.Text;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Server.Fuzz;

enum FieldKind : byte
{
  /// <summary>A u8.</summary>
  Byte,

  /// <summary>An unsigned LEB128 varint.</summary>
  Varint,

  /// <summary>A string: a varint of the byte length plus one, then the bytes; null is 0.</summary>
  String,

  /// <summary>A varint byte length, then the bytes.</summary>
  Bytes,

  /// <summary>Bytes as they are: a fixed-width value.</summary>
  Raw,
}

/// <summary>What a field means in its request, so that mutations aim at the fields a reader trusts.</summary>
enum FieldRole : byte
{
  Other,
  Session,
  Flags,
  Count,
  Head,
  Sql,
  Tag,
  Name,
  Number,
}

/// <summary>One field of a request, as docs/protocol.md lays the request out.</summary>
struct Field
{
  public FieldKind Kind;
  public FieldRole Role;
  public ulong Number;
  public byte[] Data;
  // Encoding faults, set by mutation: a varint written longer than it needs, a length that is not the data's.
  public byte Overlong;
  public int LengthDelta;
}

/// <summary>
/// A request as a list of fields. A valid request is built field by field; a mutation changes fields (their values,
/// their kinds, their order, their encoding) and then the encoded bytes, so that most mutated requests get past the
/// first fields and reach the reader's deeper checks.
/// </summary>
sealed class Message
{
  public readonly List<Field> Fields = [];

  public Message Byte(byte value, FieldRole role = FieldRole.Other)
  {
    Fields.Add(new Field { Kind = FieldKind.Byte, Role = role, Number = value });
    return this;
  }

  public Message Varint(ulong value, FieldRole role = FieldRole.Other)
  {
    Fields.Add(new Field { Kind = FieldKind.Varint, Role = role, Number = value });
    return this;
  }

  public Message String(string value, FieldRole role = FieldRole.Other) =>
      Utf8(value == null ? null : Encoding.UTF8.GetBytes(value), role);

  public Message Utf8(byte[] value, FieldRole role = FieldRole.Other)
  {
    Fields.Add(new Field { Kind = FieldKind.String, Role = role, Data = value });
    return this;
  }

  public Message Bytes(byte[] value, FieldRole role = FieldRole.Other)
  {
    Fields.Add(new Field { Kind = FieldKind.Bytes, Role = role, Data = value });
    return this;
  }

  public Message Raw(byte[] value, FieldRole role = FieldRole.Other)
  {
    Fields.Add(new Field { Kind = FieldKind.Raw, Role = role, Data = value });
    return this;
  }

  public byte[] Encode()
  {
    var output = new WireBuffer(256);
    foreach (var field in Fields)
      Write(output, field);
    return output.WrittenSpan.ToArray();
  }

  static void Write(WireBuffer output, in Field field)
  {
    switch (field.Kind)
    {
      case FieldKind.Byte:
        output.WriteByte((byte)field.Number);
        break;
      case FieldKind.Varint:
        WriteVarint(output, field.Number, field.Overlong);
        break;
      case FieldKind.String:
        if (field.Data == null)
          WriteVarint(output, (ulong)(long)field.LengthDelta, field.Overlong);
        else
        {
          WriteVarint(output, (ulong)((long)field.Data.Length + 1 + field.LengthDelta), field.Overlong);
          output.WriteBytes(field.Data);
        }
        break;
      case FieldKind.Bytes:
        WriteVarint(output, (ulong)((long)(field.Data?.Length ?? 0) + field.LengthDelta), field.Overlong);
        output.WriteBytes(field.Data);
        break;
      case FieldKind.Raw:
        output.WriteBytes(field.Data);
        break;
    }
  }

  /// <summary>A varint, with <paramref name="overlong"/> extra bytes of continuation that add nothing.</summary>
  static void WriteVarint(WireBuffer output, ulong value, int overlong)
  {
    if (overlong == 0)
    {
      output.WriteVarint(value);
      return;
    }
    do
    {
      var b = (byte)(value & 0x7F);
      value >>= 7;
      output.WriteByte((byte)(b | 0x80));
    }
    while (value != 0);
    for (var i = 1; i < overlong; ++i)
      output.WriteByte(0x80);
    output.WriteByte(0);
  }

  /// <summary>Changes one to four fields: values, kinds, order and encoding.</summary>
  public void Mutate(Rng rng, Func<string, string> mutateSql)
  {
    var count = 1 + rng.Size(3);
    for (var m = 0; m < count; ++m)
    {
      if (Fields.Count == 0)
      {
        Varint(rng.Interesting());
        continue;
      }
      var i = PickField(rng);
      var field = Fields[i];
      switch (rng.Next(14))
      {
        case 0:
        case 1:
        case 2:
          // A value at the edge of what a reader casts it to.
          if (field.Kind is FieldKind.Varint or FieldKind.Byte)
            field.Number = field.Kind == FieldKind.Byte ? (byte)rng.Interesting() : rng.Interesting();
          else
            field.LengthDelta = rng.Pick(LengthDeltas);
          break;
        case 3:
          // Near the value it had.
          field.Number = (ulong)((long)field.Number + rng.Range(-3, 4));
          if (field.Kind == FieldKind.Byte)
            field.Number &= 0xFF;
          break;
        case 4:
          if (field.Kind == FieldKind.Byte)
            field.Number = rng.Next(3) switch { 0 => field.Number ^ WireValue.NullBit, 1 => field.Number ^ WireValue.ReferenceBit, _ => (ulong)rng.Next(256) };
          else if (field.Kind == FieldKind.String && field.Role == FieldRole.Sql && field.Data != null)
            field.Data = Encoding.UTF8.GetBytes(mutateSql(Encoding.UTF8.GetString(field.Data)));
          else
            field.Data = MutateData(rng, field.Data);
          break;
        case 5:
          Fields.RemoveAt(i);
          continue;
        case 6:
          Fields.Insert(i, field);
          break;
        case 7:
          {
            var j = rng.Next(Fields.Count);
            (Fields[i], Fields[j]) = (Fields[j], Fields[i]);
            continue;
          }
        case 8:
          Fields.Insert(i, RandomField(rng));
          continue;
        case 9:
          Fields.RemoveRange(i, Fields.Count - i);
          continue;
        case 10:
          field.Overlong = (byte)rng.Range(1, 12);
          break;
        case 11:
          // Another kind of field in its place: a string where a varint was, a varint where a value was.
          field.Kind = (FieldKind)rng.Next(5);
          field.Data ??= rng.Bytes(rng.Size(16));
          break;
        case 12:
          // A string's length that is not its data's: past the end, or short of it.
          field.LengthDelta = rng.Pick(LengthDeltas);
          if (field.Kind is not (FieldKind.String or FieldKind.Bytes))
            field.Number = rng.Interesting();
          break;
        default:
          field.Number = rng.Next();
          field.Data = field.Data == null ? null : rng.Bytes(field.Data.Length);
          break;
      }
      Fields[i] = field;
    }
  }

  static readonly int[] LengthDeltas = [-2, -1, 1, 2, 7, 64, 1 << 20, int.MaxValue / 2, -1000];

  /// <summary>A field, mostly one a reader looks at closely: a count, a number, a head, a tag, a session.</summary>
  int PickField(Rng rng)
  {
    if (rng.Chance(50))
    {
      for (var attempt = 0; attempt < 4; ++attempt)
      {
        var i = rng.Next(Fields.Count);
        if (Fields[i].Role != FieldRole.Other)
          return i;
      }
    }
    return rng.Next(Fields.Count);
  }

  static Field RandomField(Rng rng)
  {
    var kind = (FieldKind)rng.Next(5);
    return new Field
    {
      Kind = kind,
      Number = kind == FieldKind.Byte ? (byte)rng.Next() : rng.Interesting(),
      Data = kind is FieldKind.String or FieldKind.Bytes or FieldKind.Raw ? rng.Bytes(rng.Size(64)) : null,
    };
  }

  static byte[] MutateData(Rng rng, byte[] data)
  {
    switch (rng.Next(6))
    {
      case 0:
        return null;
      case 1:
        return [];
      case 2:
        // Not UTF-8: lone continuation bytes, an overlong form, a surrogate.
        return rng.Pick(BadUtf8);
      case 3:
        return rng.Bytes(rng.Size(4096));
      case 4:
        return Encoding.UTF8.GetBytes(new string('x', rng.Pick(LongLengths)));
      default:
        if (data == null || data.Length == 0)
          return rng.Bytes(1);
        var copy = (byte[])data.Clone();
        copy[rng.Next(copy.Length)] ^= (byte)(1 << rng.Next(8));
        return copy;
    }
  }

  static readonly byte[][] BadUtf8 = [[0x80], [0xC0, 0x80], [0xED, 0xA0, 0x80], [0xF8, 0x88, 0x80, 0x80, 0x80], [0xFF, 0xFE], [0xE2, 0x82], [0x61, 0x00, 0x62]];

  static readonly int[] LongLengths = [127, 128, 1024, 65536, 1 << 20];

  /// <summary>Changes the encoded bytes: flips, overwrites, inserts, deletes, truncates, appends, repeats.</summary>
  public static byte[] MutateBytes(Rng rng, byte[] data)
  {
    var bytes = new List<byte>(data);
    var count = 1 + rng.Size(7);
    for (var m = 0; m < count; ++m)
    {
      var at = bytes.Count == 0 ? 0 : rng.Next(bytes.Count);
      switch (rng.Next(8))
      {
        case 0:
          if (bytes.Count > 0)
            bytes[at] ^= (byte)(1 << rng.Next(8));
          break;
        case 1:
          if (bytes.Count > 0)
            bytes[at] = rng.Pick(InterestingBytes);
          break;
        case 2:
          bytes.InsertRange(at, rng.Bytes(1 + rng.Size(16)));
          break;
        case 3:
          if (bytes.Count > 0)
            bytes.RemoveRange(at, Math.Min(bytes.Count - at, 1 + rng.Size(8)));
          break;
        case 4:
          bytes.RemoveRange(at, bytes.Count - at);
          break;
        case 5:
          bytes.AddRange(rng.Bytes(1 + rng.Size(64)));
          break;
        case 6:
          if (bytes.Count > 0)
          {
            var length = Math.Min(bytes.Count - at, 1 + rng.Size(32));
            var slice = bytes.GetRange(at, length);
            var repeat = 1 + rng.Size(8);
            for (var r = 0; r < repeat; ++r)
              bytes.InsertRange(at, slice);
          }
          break;
        default:
          if (bytes.Count > 0)
            bytes[at] = (byte)rng.Next();
          break;
      }
    }
    return [.. bytes];
  }

  static readonly byte[] InterestingBytes = [0x00, 0x01, 0x07, 0x7F, 0x80, 0x81, 0xBF, 0xC0, 0xFE, 0xFF, 0x40, 0x3F];
}

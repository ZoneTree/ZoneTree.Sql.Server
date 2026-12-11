using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Protocol;

/// <summary>
/// Single values: a tag byte, the <see cref="SqlType"/> with <see cref="NullBit"/> for a NULL of that type, then
/// the value: 8 bytes for the 64-bit types (INTEGER, BOOLEAN, DATE, TIME, TIMESTAMP, as their 64-bit form) and
/// REAL, 16 for DECIMAL and UUID, a varint length and the bytes for TEXT and BLOB; nothing for a NULL.
/// </summary>
static class WireValue
{
  public const byte NullBit = 0x80;

  /// <summary>In a batch column's tag: the batch's last row holds a reference to a large value in the column.</summary>
  public const byte ReferenceBit = 0x40;

  const int TypeCount = 11;

  /// <summary>The width of a type's values in a batch column; -1 for TEXT and BLOB, 0 for the NULL type.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public static int BatchWidth(SqlType type) => type switch
  {
    SqlType.Integer or SqlType.Real or SqlType.Time or SqlType.Timestamp => 8,
    SqlType.Boolean => 1,
    SqlType.Date => 4,
    SqlType.Decimal or SqlType.Uuid => 16,
    SqlType.Text or SqlType.Blob => -1,
    _ => 0,
  };

  public static SqlType ReadType(byte tag)
  {
    var type = tag & ~NullBit;
    if (type >= TypeCount)
      throw new WireFormatException($"Unknown value type {type}.");
    return (SqlType)type;
  }

  public static void Write(WireBuffer output, in SqlValue value)
  {
    var type = value.Type;
    if (value.IsNull)
    {
      output.WriteByte((byte)((byte)type | NullBit));
      return;
    }
    output.WriteByte((byte)type);
    switch (type)
    {
      case SqlType.Integer:
      case SqlType.Boolean:
      case SqlType.Date:
      case SqlType.Time:
      case SqlType.Timestamp:
        output.WriteInt64(value.Int64);
        break;
      case SqlType.Real:
        output.WriteDouble(value.Double);
        break;
      case SqlType.Decimal:
        output.WriteDecimal(value.DecimalValue);
        break;
      case SqlType.Uuid:
        output.WriteGuid(value.Guid);
        break;
      case SqlType.Text:
      case SqlType.Blob:
        output.WriteLengthPrefixed(value.Span);
        break;
    }
  }

  /// <summary>
  /// Reads a value. TEXT and BLOB bytes are copied into <paramref name="arena"/>, whose arrays the value then
  /// references, so it stays valid after the message's buffer is reused.
  /// </summary>
  public static SqlValue Read(ref WireReader reader, ByteArena arena)
  {
    var tag = reader.ReadByte();
    var type = ReadType(tag);
    if ((tag & NullBit) != 0)
      return type == SqlType.Null ? SqlValue.Null : SqlValue.NullOf(type);
    switch (type)
    {
      case SqlType.Integer:
        return SqlValue.Integer(reader.ReadInt64());
      case SqlType.Boolean:
        return SqlValue.FromInt64(type, reader.ReadInt64());
      case SqlType.Date:
      case SqlType.Time:
      case SqlType.Timestamp:
        {
          // A value its type cannot hold would fail wherever it is converted, as a .NET date or time.
          var value = reader.ReadInt64();
          if ((ulong)value > (ulong)MaxOf(type))
            throw new WireFormatException($"A {type.ToString().ToUpperInvariant()} value is out of range.");
          return SqlValue.FromInt64(type, value);
        }
      case SqlType.Real:
        return SqlValue.Real(reader.ReadDouble());
      case SqlType.Decimal:
        return SqlValue.Decimal(reader.ReadDecimal());
      case SqlType.Uuid:
        return SqlValue.Uuid(reader.ReadGuid());
      case SqlType.Text:
      case SqlType.Blob:
        {
          var bytes = reader.ReadLengthPrefixed();
          var array = arena.Append(bytes, out var offset);
          return type == SqlType.Text ? SqlValue.Text(array, offset, bytes.Length) : SqlValue.Blob(array, offset, bytes.Length);
        }
      default:
        return SqlValue.Null;
    }
  }

  /// <summary>The largest 64-bit form of a DATE (a day number), a TIME (ticks of the day) or a TIMESTAMP (ticks); the least is 0.</summary>
  static long MaxOf(SqlType type) => type switch
  {
    SqlType.Date => DateOnly.MaxValue.DayNumber,
    SqlType.Time => TimeOnly.MaxValue.Ticks,
    _ => DateTime.MaxValue.Ticks,
  };

  public static void WriteDecimal(Span<byte> destination, decimal value)
  {
    Span<int> bits = stackalloc int[4];
    decimal.GetBits(value, bits);
    BinaryPrimitives.WriteInt32LittleEndian(destination, bits[0]);
    BinaryPrimitives.WriteInt32LittleEndian(destination[4..], bits[1]);
    BinaryPrimitives.WriteInt32LittleEndian(destination[8..], bits[2]);
    BinaryPrimitives.WriteInt32LittleEndian(destination[12..], bits[3]);
  }

  public static decimal ReadDecimal(ReadOnlySpan<byte> source)
  {
    // The fourth int32 holds the sign and the scale, at most 28, and nothing else, as decimal's constructor checks.
    var flags = BinaryPrimitives.ReadInt32LittleEndian(source[12..]);
    var scale = (flags >> 16) & 0xFF;
    if ((flags & 0x7F00FFFF) != 0 || scale > 28)
      throw new WireFormatException("A DECIMAL value is malformed.");
    return new decimal(BinaryPrimitives.ReadInt32LittleEndian(source), BinaryPrimitives.ReadInt32LittleEndian(source[4..]),
        BinaryPrimitives.ReadInt32LittleEndian(source[8..]), flags < 0, (byte)scale);
  }
}

/// <summary>
/// Bytes that values reference: appended for one use (a statement's parameters), then reused. An array that
/// fills up is replaced, never overwritten, so values made before stay valid.
/// </summary>
sealed class ByteArena
{
  byte[] buffer;
  int used;

  public ByteArena(int capacity = 256) => buffer = new byte[capacity];

  public void Reset() => used = 0;

  public byte[] Append(ReadOnlySpan<byte> bytes, out int offset)
  {
    if (buffer.Length - used < bytes.Length)
    {
      buffer = new byte[Math.Max(buffer.Length * 2, bytes.Length + 256)];
      used = 0;
    }
    offset = used;
    bytes.CopyTo(buffer.AsSpan(used));
    used += bytes.Length;
    return buffer;
  }
}

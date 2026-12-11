using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

namespace ZoneTree.Sql.Protocol;

/// <summary>
/// A growable byte buffer that messages are written into, reused message after message by its owner (a session,
/// a statement, a stream). Integers are little-endian; lengths and counts are unsigned LEB128 varints.
/// </summary>
sealed class WireBuffer
{
  /// <summary>Past this capacity, <see cref="Clear"/> lets the array go, so one large message does not keep its memory.</summary>
  const int RetainedCapacity = 1024 * 1024;

  readonly int initialCapacity;
  byte[] buffer;
  int length;

  public WireBuffer(int initialCapacity = 512)
  {
    this.initialCapacity = initialCapacity;
    buffer = new byte[initialCapacity];
  }

  public int Length => length;

  public byte[] Array => buffer;

  public ReadOnlySpan<byte> WrittenSpan => buffer.AsSpan(0, length);

  public ReadOnlyMemory<byte> WrittenMemory => buffer.AsMemory(0, length);

  public void Clear()
  {
    length = 0;
    if (buffer.Length > RetainedCapacity)
      buffer = new byte[initialCapacity];
  }

  /// <summary>Drops what was written after <paramref name="position"/>.</summary>
  public void Truncate(int position) => length = position;

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public Span<byte> GetSpan(int size)
  {
    if (buffer.Length - length < size)
      Grow(size);
    return buffer.AsSpan(length, size);
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public void Advance(int count) => length += count;

  void Grow(int size)
  {
    var needed = (long)length + size;
    if (needed > System.Array.MaxLength)
      throw new InsufficientMemoryException("A message is larger than an array can hold.");
    var capacity = Math.Max(buffer.Length * 2L, needed);
    var next = new byte[Math.Min(capacity, System.Array.MaxLength)];
    buffer.AsSpan(0, length).CopyTo(next);
    buffer = next;
  }

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public void WriteByte(byte value)
  {
    if (length == buffer.Length)
      Grow(1);
    buffer[length++] = value;
  }

  public void WriteVarint(ulong value)
  {
    var span = GetSpan(10);
    var i = 0;
    while (value >= 0x80)
    {
      span[i++] = (byte)(value | 0x80);
      value >>= 7;
    }
    span[i++] = (byte)value;
    length += i;
  }

  public void WriteVarint(long value) => WriteVarint((ulong)value);

  public void WriteZigzag(long value) => WriteVarint((ulong)((value << 1) ^ (value >> 63)));

  public void WriteInt32(int value)
  {
    BinaryPrimitives.WriteInt32LittleEndian(GetSpan(4), value);
    length += 4;
  }

  public void WriteInt64(long value)
  {
    BinaryPrimitives.WriteInt64LittleEndian(GetSpan(8), value);
    length += 8;
  }

  public void WriteDouble(double value)
  {
    BinaryPrimitives.WriteDoubleLittleEndian(GetSpan(8), value);
    length += 8;
  }

  public void WriteDecimal(decimal value)
  {
    WireValue.WriteDecimal(GetSpan(16), value);
    length += 16;
  }

  public void WriteGuid(Guid value)
  {
    value.TryWriteBytes(GetSpan(16));
    length += 16;
  }

  public void WriteBytes(ReadOnlySpan<byte> value)
  {
    value.CopyTo(GetSpan(value.Length));
    length += value.Length;
  }

  /// <summary>A varint byte length, then the bytes.</summary>
  public void WriteLengthPrefixed(ReadOnlySpan<byte> value)
  {
    WriteVarint((ulong)value.Length);
    WriteBytes(value);
  }

  /// <summary>A varint of the UTF-8 length plus one, then the UTF-8 bytes; 0 for null.</summary>
  public void WriteString(string value)
  {
    if (value == null)
    {
      WriteByte(0);
      return;
    }
    var max = Encoding.UTF8.GetMaxByteCount(value.Length);
    if (max < 128)
    {
      // One byte of length is enough: write the text after it, then the length.
      var span = GetSpan(1 + max);
      var count = Encoding.UTF8.GetBytes(value, span[1..]);
      span[0] = (byte)(count + 1);
      length += 1 + count;
      return;
    }
    var bytes = Encoding.UTF8.GetByteCount(value);
    WriteVarint((ulong)bytes + 1);
    Encoding.UTF8.GetBytes(value, GetSpan(bytes));
    length += bytes;
  }

  /// <summary>Reserves <paramref name="size"/> bytes to fill in later; returns their position.</summary>
  public int Reserve(int size)
  {
    GetSpan(size);
    var position = length;
    length += size;
    return position;
  }

  public void PatchInt32(int position, int value) =>
      BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(position, 4), value);
}

/// <summary>Reads a message written by <see cref="WireBuffer"/>; a malformed message throws <see cref="WireFormatException"/>.</summary>
ref struct WireReader
{
  readonly ReadOnlySpan<byte> data;
  int position;

  public WireReader(ReadOnlySpan<byte> data, int position = 0)
  {
    this.data = data;
    this.position = position;
  }

  public readonly int Position => position;

  public readonly int Remaining => data.Length - position;

  public readonly bool End => position >= data.Length;

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public byte ReadByte()
  {
    if (position >= data.Length)
      throw Truncated();
    return data[position++];
  }

  public ulong ReadVarint()
  {
    ulong value = 0;
    for (var shift = 0; shift < 70; shift += 7)
    {
      var b = ReadByte();
      value |= (ulong)(b & 0x7F) << shift;
      if (b < 0x80)
        return value;
    }
    throw new WireFormatException("A varint is longer than 10 bytes.");
  }

  /// <summary>A varint that must fit an int, such as a count or a length.</summary>
  public int ReadCount()
  {
    var value = ReadVarint();
    if (value > int.MaxValue)
      throw new WireFormatException("A count is out of range.");
    return (int)value;
  }

  public long ReadZigzag()
  {
    var value = ReadVarint();
    return (long)(value >> 1) ^ -(long)(value & 1);
  }

  public int ReadInt32()
  {
    var value = BinaryPrimitives.ReadInt32LittleEndian(Take(4));
    return value;
  }

  public long ReadInt64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

  public double ReadDouble() => BinaryPrimitives.ReadDoubleLittleEndian(Take(8));

  public decimal ReadDecimal() => WireValue.ReadDecimal(Take(16));

  public Guid ReadGuid() => new(Take(16));

  public ReadOnlySpan<byte> ReadBytes(int count) => Take(count);

  /// <summary>A varint byte length, then the bytes.</summary>
  public ReadOnlySpan<byte> ReadLengthPrefixed() => Take(ReadCount());

  /// <summary>Like <see cref="ReadLengthPrefixed()"/>, returning where the bytes start in the message.</summary>
  public int ReadLengthPrefixed(out int length)
  {
    length = ReadCount();
    var start = position;
    Take(length);
    return start;
  }

  public string ReadString()
  {
    var count = ReadVarint();
    if (count == 0)
      return null;
    if (count - 1 > (ulong)Remaining)
      throw Truncated();
    return Encoding.UTF8.GetString(Take((int)(count - 1)));
  }

  /// <summary>A string's UTF-8 bytes without making the string; empty for null.</summary>
  public ReadOnlySpan<byte> ReadStringBytes(out bool isNull)
  {
    var count = ReadVarint();
    isNull = count == 0;
    if (isNull)
      return default;
    if (count - 1 > (ulong)Remaining)
      throw Truncated();
    return Take((int)(count - 1));
  }

  public void Skip(int count) => Take(count);

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  ReadOnlySpan<byte> Take(int count)
  {
    if ((uint)count > (uint)(data.Length - position))
      throw Truncated();
    var span = data.Slice(position, count);
    position += count;
    return span;
  }

  static WireFormatException Truncated() => new("A message ends before its last field.");
}

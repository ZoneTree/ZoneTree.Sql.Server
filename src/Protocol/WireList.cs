using System.Runtime.InteropServices;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Protocol;

/// <summary>
/// A parameter column. A length frame lets the batch definition pass skip the
/// complete column without decoding each element. Fixed widths match result batches.
/// </summary>
static class WireList
{
  public const byte ListBit = 0x20;

  public static void Write(WireBuffer output, in SqlList list)
  {
    var count = list.Count;
    var type = list.Type;
    var width = WireValue.BatchWidth(type);
    if ((long)count * Math.Max(1, width) > WireProtocol.MaxPayloadBytes - output.Length ||
        Size(count, width) > WireProtocol.MaxPayloadBytes)
      throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.TooBig, "Collection parameter exceeds the request limit.");
    output.WriteByte((byte)(ListBit | (byte)type | (list.Nulls == null ? 0 : WireValue.NullBit)));
    var length = output.Reserve(4);
    output.WriteVarint((ulong)count);
    if (list.Nulls != null)
      output.WriteBytes(list.Nulls);
    if (BitConverter.IsLittleEndian && width == 8 && list.Data is long[] numbers)
      output.WriteBytes(MemoryMarshal.AsBytes(numbers.AsSpan()));
    else if (BitConverter.IsLittleEndian && list.Data is double[] reals)
      output.WriteBytes(MemoryMarshal.AsBytes(reals.AsSpan()));
    else if (list.Data is int[] integers)
    {
      foreach (var value in integers)
        output.WriteInt64(value);
    }
    else
    {
      for (var i = 0; i < count; ++i)
      {
        switch (type)
        {
          case SqlType.Boolean: output.WriteByte((byte)((long[])list.Data)[i]); break;
          case SqlType.Date: output.WriteInt32((int)((long[])list.Data)[i]); break;
          case SqlType.Real: output.WriteDouble(((double[])list.Data)[i]); break;
          case SqlType.Uuid: output.WriteGuid(((Guid[])list.Data)[i]); break;
          case SqlType.Decimal: output.WriteDecimal(((decimal[])list.Data)[i]); break;
          case SqlType.Text:
          case SqlType.Blob:
            var bytes = ((BytesRef[])list.Data)[i].Span;
            if (bytes.Length > WireProtocol.MaxPayloadBytes - output.Length)
              throw new ZoneTreeSqlException(ZoneTreeSqlErrorCode.TooBig, "Collection parameter exceeds the request limit.");
            output.WriteLengthPrefixed(bytes);
            break;
          default: output.WriteInt64(((long[])list.Data)[i]); break;
        }
      }
    }
    output.PatchInt32(length, output.Length - length - 4);
  }

  // BOOLEAN and DATE expand to long, and variable-width values need a BytesRef.
  static long Size(int count, int width) => (long)count * (width < 0 ? 16 : Math.Max(8, width));

  public static SqlList Read(byte tag, ref WireReader input, ref long remaining)
  {
    var type = WireValue.ReadType((byte)(tag & ~ListBit));
    var width = WireValue.BatchWidth(type);
    if (width == 0)
      throw new WireFormatException("A collection must have a concrete element type.");
    var reader = new WireReader(input.ReadBytes(input.ReadInt32()));
    var count = reader.ReadCount();
    var bitmap = (tag & WireValue.NullBit) == 0 ? 0 : (int)((count + 7L) >> 3);
    var required = (long)count * Math.Max(1, width) + bitmap;
    remaining -= Size(count, width) + bitmap;
    if (remaining < 0 || required > reader.Remaining || width >= 0 && required != reader.Remaining)
      throw new WireFormatException("Invalid collection length.");
    byte[] nulls = null;
    if (bitmap > 0)
    {
      var bits = reader.ReadBytes(bitmap);
      if ((count & 7) != 0 && (bits[^1] >> (count & 7)) != 0)
        throw new WireFormatException("Invalid collection null bitmap.");
      if (bits.ContainsAnyExcept((byte)0))
        nulls = bits.ToArray();
    }
    Array data;
    switch (type)
    {
      case SqlType.Text:
      case SqlType.Blob:
        // Keep one owned buffer for all slices. A cursor can outlive the request.
        var payload = reader.ReadBytes(reader.Remaining).ToArray();
        var body = new WireReader(payload);
        var values = new BytesRef[count];
        for (var i = 0; i < count; ++i)
        {
          var offset = body.ReadLengthPrefixed(out var length);
          values[i] = new BytesRef(payload, offset, length);
        }
        if (!body.End)
          throw new WireFormatException("Trailing collection bytes.");
        data = values;
        break;
      case SqlType.Uuid:
        var guids = new Guid[count];
        for (var i = 0; i < count; ++i)
          guids[i] = reader.ReadGuid();
        data = guids;
        break;
      case SqlType.Decimal:
        var decimals = new decimal[count];
        for (var i = 0; i < count; ++i)
          decimals[i] = reader.ReadDecimal();
        data = decimals;
        break;
      case SqlType.Real:
        var reals = new double[count];
        for (var i = 0; i < count; ++i)
        {
          reals[i] = reader.ReadDouble();
          if (double.IsNaN(reals[i]))
          {
            nulls ??= new byte[(count + 7) >> 3];
            nulls[i >> 3] |= (byte)(1 << (i & 7));
          }
        }
        data = reals;
        break;
      default:
        var numbers = new long[count];
        if (type == SqlType.Integer && BitConverter.IsLittleEndian)
          reader.ReadBytes(count * 8).CopyTo(MemoryMarshal.AsBytes(numbers.AsSpan()));
        else
        {
          var max = type == SqlType.Boolean ? 1 : WireValue.MaxOf(type);
          for (var i = 0; i < count; ++i)
          {
            var n = width == 1 ? reader.ReadByte() : width == 4 ? reader.ReadInt32() : reader.ReadInt64();
            if (type != SqlType.Integer && (ulong)n > (ulong)max)
              throw new WireFormatException($"A {type} collection value is out of range.");
            numbers[i] = n;
          }
        }
        data = numbers;
        break;
    }
    return new SqlList(type, data, nulls);
  }
}

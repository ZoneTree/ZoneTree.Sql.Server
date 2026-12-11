using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Protocol;

/// <summary>
/// Builds a batch of result rows, column by column:
/// <code>
/// batch  = rows:varint columns:varint column*
/// column = tag:u8 [length:varint] [nulls] data
///   tag  = the column's SqlType in this batch, with 0x80 when some row is NULL; type NULL: every row is NULL;
///          with 0x40 when the batch's last row holds a reference to a large TEXT or BLOB value, whose length follows
///   nulls = ceil(rows / 8) bytes, bit (row % 8) of byte (row / 8) set for a NULL row
///   data  = fixed-width types: rows values of WireValue.BatchWidth bytes, little-endian (zero under a NULL)
///           TEXT and BLOB: rows int32 end offsets, then the bytes; a reference's value is empty
/// </code>
/// A column has one type in a batch. A row whose value has another type does not fit: the batch ends before it. A
/// row with references ends the batch: the server's cursor stays on it while the client reads its large values.
/// </summary>
sealed class BatchWriter
{
  ColumnStager[] columns = [];
  int columnCount;
  int rows;
  bool references;

  public int Rows => rows;

  /// <summary>The batch's last row holds references to large values: the batch ends with it.</summary>
  public bool HasReferences => references;

  /// <summary>The bytes the batch takes so far, about.</summary>
  public long Bytes
  {
    get
    {
      long bytes = 0;
      for (var i = 0; i < columnCount; ++i)
        bytes += columns[i].Bytes;
      return bytes;
    }
  }

  public void Begin(int columnCount)
  {
    if (columns.Length < columnCount)
    {
      var next = new ColumnStager[columnCount];
      columns.AsSpan().CopyTo(next);
      for (var i = columns.Length; i < columnCount; ++i)
        next[i] = new ColumnStager();
      columns = next;
    }
    this.columnCount = columnCount;
    rows = 0;
    references = false;
    for (var i = 0; i < columnCount; ++i)
      columns[i].Clear();
  }

  public void BeginRow()
  {
    for (var i = 0; i < columnCount; ++i)
      columns[i].Save();
  }

  /// <summary>Adds the current row's value of a column; false when the value's type does not fit the column.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public bool Add(int column, in SqlValue value) => columns[column].Add(rows, value);

  /// <summary>
  /// Adds a reference to the current row's large TEXT or BLOB value of a column, which the client reads through
  /// value.stream; false when the type does not fit the column. The row must be the batch's last.
  /// </summary>
  public bool AddReference(int column, SqlType type, long length)
  {
    if (!columns[column].AddReference(rows, type, length))
      return false;
    references = true;
    return true;
  }

  public void CommitRow() => ++rows;

  /// <summary>Undoes the values the current row added.</summary>
  public void RollbackRow()
  {
    references = false;
    for (var i = 0; i < columnCount; ++i)
      columns[i].Restore(rows);
  }

  public void WriteTo(WireBuffer output)
  {
    output.WriteVarint((ulong)rows);
    output.WriteVarint((ulong)columnCount);
    for (var i = 0; i < columnCount; ++i)
      columns[i].WriteTo(output, rows);
  }
}

sealed class ColumnStager
{
  readonly WireBuffer data = new(256);
  readonly WireBuffer offsets = new(64);
  readonly WireBuffer nulls = new(16);
  SqlType type;
  int width;
  bool hasNulls;
  // The length of the large value the last row references; -1 for none.
  long reference = -1;

  SqlType savedType;
  int savedWidth;
  bool savedHasNulls;
  int savedData;
  int savedOffsets;

  public long Bytes => data.Length + offsets.Length + nulls.Length;

  public void Clear()
  {
    data.Clear();
    offsets.Clear();
    nulls.Clear();
    type = SqlType.Null;
    width = 0;
    hasNulls = false;
    reference = -1;
  }

  public void Save()
  {
    savedType = type;
    savedWidth = width;
    savedHasNulls = hasNulls;
    savedData = data.Length;
    savedOffsets = offsets.Length;
  }

  public void Restore(int row)
  {
    type = savedType;
    width = savedWidth;
    hasNulls = savedHasNulls;
    // Only the row being added can hold a reference: a row with one ends the batch.
    reference = -1;
    data.Truncate(savedData);
    offsets.Truncate(savedOffsets);
    if (nulls.Length > row >> 3)
      nulls.Array[row >> 3] &= (byte)~(1 << (row & 7));
  }

  public bool Add(int row, in SqlValue value)
  {
    // A value of the NULL type carries no value, whatever its flag says.
    if (value.IsNull || value.Type == SqlType.Null)
    {
      SetNull(row);
      if (type != SqlType.Null)
        AppendPlaceholder();
      return true;
    }
    var valueType = value.Type;
    if (valueType != type && !Retype(valueType, row))
      return false;
    switch (width)
    {
      case 8:
        if (valueType == SqlType.Real)
          data.WriteDouble(value.Double);
        else
          data.WriteInt64(value.Int64);
        break;
      case 1:
        data.WriteByte(value.Int64 != 0 ? (byte)1 : (byte)0);
        break;
      case 4:
        data.WriteInt32((int)value.Int64);
        break;
      case 16:
        if (valueType == SqlType.Decimal)
          data.WriteDecimal(value.DecimalValue);
        else
          data.WriteGuid(value.Guid);
        break;
      default:
        data.WriteBytes(value.Span);
        offsets.WriteInt32(data.Length);
        break;
    }
    return true;
  }

  /// <summary>
  /// The column's first value has a type, after rows that were all NULL, which get placeholders now; false when the
  /// column has a type already.
  /// </summary>
  bool Retype(SqlType valueType, int row)
  {
    if (type != SqlType.Null)
      return false;
    type = valueType;
    width = WireValue.BatchWidth(valueType);
    for (var i = 0; i < row; ++i)
      AppendPlaceholder();
    return true;
  }

  /// <summary>A reference to the row's large TEXT or BLOB value: an empty value in the data, and its length.</summary>
  public bool AddReference(int row, SqlType valueType, long length)
  {
    if (valueType != type && !Retype(valueType, row))
      return false;
    offsets.WriteInt32(data.Length);
    reference = length;
    return true;
  }

  void AppendPlaceholder()
  {
    if (width > 0)
    {
      data.GetSpan(width)[..width].Clear();
      data.Advance(width);
    }
    else
      offsets.WriteInt32(data.Length);
  }

  void SetNull(int row)
  {
    hasNulls = true;
    var index = row >> 3;
    while (nulls.Length <= index)
      nulls.WriteByte(0);
    nulls.Array[index] |= (byte)(1 << (row & 7));
  }

  public void WriteTo(WireBuffer output, int rows)
  {
    if (type == SqlType.Null)
    {
      output.WriteByte((byte)SqlType.Null);
      return;
    }
    output.WriteByte((byte)((byte)type | (hasNulls ? WireValue.NullBit : 0) | (reference >= 0 ? WireValue.ReferenceBit : 0)));
    if (reference >= 0)
      output.WriteVarint((ulong)reference);
    if (hasNulls)
    {
      var bytes = (rows + 7) >> 3;
      var span = output.GetSpan(bytes);
      span.Clear();
      nulls.WrittenSpan[..Math.Min(nulls.Length, bytes)].CopyTo(span);
      output.Advance(bytes);
    }
    if (width < 0)
      output.WriteBytes(offsets.WrittenSpan);
    output.WriteBytes(data.WrittenSpan);
  }
}

/// <summary>
/// Reads a batch in place, in the array that holds the message: the client keeps the array while it reads the
/// rows, and TEXT and BLOB values reference it without a copy. A large value of the last row may be a reference,
/// whose length the batch holds and whose bytes the client reads through value.stream.
/// </summary>
sealed class BatchView
{
  struct Column
  {
    public SqlType Type;
    public int Width;
    public int Nulls;
    public int Offsets;
    public int Data;
    // The length of the large value the last row references; -1 for none.
    public long Reference;
  }

  Column[] columns = [];
  byte[] array;
  int rows;
  int columnCount;
  bool references;

  public int Rows => rows;

  /// <summary>The batch's last row holds references to large values.</summary>
  public bool HasReferences => references;

  public int ColumnCount => columnCount;

  public byte[] Array => array;

  /// <summary>Reads the batch that starts at <paramref name="position"/> of the array; returns where it ends.</summary>
  public int Load(byte[] array, int position, int end)
  {
    this.array = array;
    references = false;
    var reader = new WireReader(array.AsSpan(position, end - position));
    rows = reader.ReadCount();
    columnCount = reader.ReadCount();
    if (columns.Length < columnCount)
      columns = new Column[columnCount];
    for (var i = 0; i < columnCount; ++i)
    {
      ref var c = ref columns[i];
      var tag = reader.ReadByte();
      c.Type = WireValue.ReadType((byte)(tag & ~WireValue.ReferenceBit));
      c.Width = WireValue.BatchWidth(c.Type);
      c.Nulls = -1;
      c.Offsets = -1;
      c.Reference = -1;
      if ((tag & WireValue.ReferenceBit) != 0)
      {
        var length = reader.ReadVarint();
        if (c.Width >= 0 || rows == 0 || length > long.MaxValue)
          throw new WireFormatException("A batch column holds a reference it cannot hold.");
        c.Reference = (long)length;
        references = true;
      }
      if (c.Type == SqlType.Null)
      {
        c.Data = -1;
        continue;
      }
      if ((tag & WireValue.NullBit) != 0)
      {
        c.Nulls = position + reader.Position;
        reader.Skip((rows + 7) >> 3);
      }
      if (c.Width < 0)
      {
        c.Offsets = position + reader.Position;
        var offsets = reader.ReadBytes(checked(rows * 4));
        var total = rows == 0 ? 0 : BinaryPrimitives.ReadInt32LittleEndian(offsets[^4..]);
        c.Data = position + reader.Position;
        reader.Skip(total);
        // Offsets must not decrease, so every value lies inside the column's data.
        var previous = 0;
        for (var r = 0; r < rows; ++r)
        {
          var o = BinaryPrimitives.ReadInt32LittleEndian(offsets[(r * 4)..]);
          if (o < previous || o > total)
            throw new WireFormatException("A batch's offsets are out of order.");
          previous = o;
        }
      }
      else
      {
        c.Data = position + reader.Position;
        reader.Skip(checked(rows * c.Width));
      }
    }
    return position + reader.Position;
  }

  public SqlType ColumnType(int column) => columns[column].Type;

  /// <summary>True when the value is a reference to a large value: its bytes are not in the batch.</summary>
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public bool IsReference(int column, int row) => references && row == rows - 1 && columns[column].Reference >= 0;

  /// <summary>The length of the large value a column's last row references.</summary>
  public long ReferenceLength(int column) => columns[column].Reference;

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public bool IsNull(int column, int row)
  {
    ref var c = ref columns[column];
    if (c.Type == SqlType.Null)
      return true;
    return c.Nulls >= 0 && (array[c.Nulls + (row >> 3)] & (1 << (row & 7))) != 0;
  }

  /// <summary>The 64-bit form of an INTEGER, BOOLEAN, DATE, TIME or TIMESTAMP value; a REAL truncated.</summary>
  public long GetInt64(int column, int row)
  {
    ref var c = ref columns[column];
    var at = c.Data + row * c.Width;
    return c.Width switch
    {
      8 => c.Type == SqlType.Real
          ? (long)BinaryPrimitives.ReadDoubleLittleEndian(array.AsSpan(at, 8))
          : BinaryPrimitives.ReadInt64LittleEndian(array.AsSpan(at, 8)),
      1 => array[at],
      4 => BinaryPrimitives.ReadInt32LittleEndian(array.AsSpan(at, 4)),
      _ => 0,
    };
  }

  public double GetDouble(int column, int row)
  {
    ref var c = ref columns[column];
    return BinaryPrimitives.ReadDoubleLittleEndian(array.AsSpan(c.Data + row * 8, 8));
  }

  public decimal GetDecimal(int column, int row)
  {
    ref var c = ref columns[column];
    return WireValue.ReadDecimal(array.AsSpan(c.Data + row * 16, 16));
  }

  public Guid GetGuid(int column, int row)
  {
    ref var c = ref columns[column];
    return new Guid(array.AsSpan(c.Data + row * 16, 16));
  }

  /// <summary>Where a TEXT or BLOB value lies in <see cref="Array"/>.</summary>
  public int GetBytes(int column, int row, out int length)
  {
    ref var c = ref columns[column];
    var end = BinaryPrimitives.ReadInt32LittleEndian(array.AsSpan(c.Offsets + row * 4, 4));
    var start = row == 0 ? 0 : BinaryPrimitives.ReadInt32LittleEndian(array.AsSpan(c.Offsets + (row - 1) * 4, 4));
    length = end - start;
    return c.Data + start;
  }

  public ReadOnlySpan<byte> GetSpan(int column, int row)
  {
    var offset = GetBytes(column, row, out var length);
    return array.AsSpan(offset, length);
  }

  /// <summary>The value; TEXT and BLOB reference the batch's array.</summary>
  public SqlValue GetValue(int column, int row)
  {
    ref var c = ref columns[column];
    if (IsNull(column, row))
      return c.Type == SqlType.Null ? SqlValue.Null : SqlValue.NullOf(c.Type);
    switch (c.Type)
    {
      case SqlType.Integer:
        return SqlValue.Integer(GetInt64(column, row));
      case SqlType.Real:
        return SqlValue.Real(GetDouble(column, row));
      case SqlType.Decimal:
        return SqlValue.Decimal(GetDecimal(column, row));
      case SqlType.Uuid:
        return SqlValue.Uuid(GetGuid(column, row));
      case SqlType.Text:
      case SqlType.Blob:
        {
          var offset = GetBytes(column, row, out var length);
          return c.Type == SqlType.Text ? SqlValue.Text(array, offset, length) : SqlValue.Blob(array, offset, length);
        }
      default:
        return SqlValue.FromInt64(c.Type, GetInt64(column, row));
    }
  }
}

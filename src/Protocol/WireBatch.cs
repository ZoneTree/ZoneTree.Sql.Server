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
/// Rows go in one at a time (<see cref="BeginRow"/>, <see cref="Add"/>, <see cref="CommitRow"/>), or many at once from
/// the columns of a statement's chunk (<see cref="AddRows"/>, <see cref="CommitRows"/>), with the same bytes.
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

  /// <summary>
  /// True when <see cref="AddRows"/> adds the first <paramref name="count"/> rows of a chunk's column as <see cref="Add"/>
  /// would add each row's value (<see cref="ColumnStager.CanAddRows"/>).
  /// </summary>
  public bool CanAddRows(int column, ZoneTreeSqlChunkColumn values, int count) => columns[column].CanAddRows(values, count);

  /// <summary>
  /// Measures what the first rows of a chunk's column would add to <see cref="Bytes"/> after the batch's rows
  /// (<see cref="ColumnStager.MeasureRows"/>).
  /// </summary>
  public int MeasureRows(int column, ZoneTreeSqlChunkColumn values, int count, long large, Span<long> rowBytes, ref long perRow) =>
      columns[column].MeasureRows(rows, values, count, large, rowBytes, ref perRow);

  /// <summary>
  /// Adds the first <paramref name="count"/> rows of a chunk's column after the batch's rows, as <see cref="Add"/> adds each
  /// row's value; <see cref="CanAddRows"/> was true for them. Every column adds them, then <see cref="CommitRows"/>.
  /// </summary>
  public void AddRows(int column, ZoneTreeSqlChunkColumn values, int count) => columns[column].AddRows(rows, values, count);

  public void CommitRows(int count) => rows += count;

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

  /// <summary>
  /// True when <see cref="AddRows"/> adds the first <paramref name="count"/> rows of a chunk's column as <see cref="Add"/>
  /// adds each row's value: values of the NULL type, which carry none; values of the column's type, or of any type while
  /// the column has none; and no REAL value is NaN, which <see cref="ZoneTreeSqlStatement.GetValue"/> reads as NULL. The
  /// caller adds other rows one at a time, where a value of another type does not fit.
  /// </summary>
  public bool CanAddRows(ZoneTreeSqlChunkColumn values, int count)
  {
    var valueType = values.Type;
    if (valueType == SqlType.Null)
      return true;
    if (type != SqlType.Null && valueType != type)
      return false;
    if (valueType == SqlType.Real)
    {
      var doubles = values.Doubles;
      for (var i = 0; i < doubles.Length && i < count; ++i)
      {
        if (double.IsNaN(doubles[i]) && !values.IsNull(i))
          return false;
      }
    }
    return true;
  }

  /// <summary>
  /// Measures the first <paramref name="count"/> rows of a chunk's column as <see cref="AddRows"/> would add them after the
  /// batch's <paramref name="row"/> rows: what every row adds alike goes to <paramref name="perRow"/>, and what a row adds
  /// beyond that to its element of <paramref name="rowBytes"/>, so that <see cref="Bytes"/> would grow by their sum. Returns
  /// how many rows it measured: <paramref name="count"/>, or fewer, up to the first row whose TEXT or BLOB value is longer
  /// than <paramref name="large"/>.
  /// </summary>
  public int MeasureRows(int row, ZoneTreeSqlChunkColumn values, int count, long large, Span<long> rowBytes, ref long perRow)
  {
    var nullsLength = nulls.Length;
    if (AllNull(values))
    {
      // Each row sets its bit, and a column with a type holds a placeholder for it.
      if (type != SqlType.Null)
        perRow += Unit(width);
      for (var i = 0; i < count; ++i)
        CountNull(row + i, ref nullsLength, ref rowBytes[i]);
      return count;
    }
    var valueWidth = WireValue.BatchWidth(values.Type);
    var unit = Unit(valueWidth);
    var isNull = values.IsConstant ? default : values.Nulls;
    var first = 0;
    if (type == SqlType.Null)
    {
      // The column takes its type at its first value, with placeholders for the rows before it.
      first = FirstValue(isNull, count);
      if (first < count)
        rowBytes[first] += (long)unit * (row + first);
    }
    if (first == 0)
      perRow += unit;
    else
    {
      for (var i = first; i < count; ++i)
        rowBytes[i] += unit;
    }
    for (var i = 0; i < isNull.Length && i < count; ++i)
    {
      if (isNull[i] != 0)
        CountNull(row + i, ref nullsLength, ref rowBytes[i]);
    }
    if (valueWidth >= 0)
      return count;
    var bytes = values.Bytes;
    if (values.IsConstant)
    {
      if (bytes[0].Length > large)
        return 0;
      perRow += bytes[0].Length;
      return count;
    }
    for (var i = 0; i < count; ++i)
    {
      if (isNull.Length > 0 && isNull[i] != 0)
        continue;
      var length = bytes[i].Length;
      if (length > large)
        return i;
      rowBytes[i] += length;
    }
    return count;
  }

  /// <summary>
  /// Adds the first <paramref name="count"/> rows of a chunk's column after the batch's <paramref name="row"/> rows, as
  /// <see cref="Add"/> adds each row's value; <see cref="CanAddRows"/> was true for them. A TEXT or BLOB value stored out of
  /// row is read.
  /// </summary>
  public void AddRows(int row, ZoneTreeSqlChunkColumn values, int count)
  {
    if (AllNull(values))
    {
      for (var i = 0; i < count; ++i)
      {
        SetNull(row + i);
        if (type != SqlType.Null)
          AppendPlaceholder();
      }
      return;
    }
    var isNull = values.IsConstant ? default : values.Nulls;
    var from = 0;
    if (type == SqlType.Null)
    {
      from = FirstValue(isNull, count);
      for (var i = 0; i < from; ++i)
        SetNull(row + i);
      if (from == count)
        return;
      Retype(values.Type, row + from);
    }
    var n = count - from;
    var start = data.Length;
    switch (width)
    {
      case 8:
        if (type == SqlType.Real)
          CopyDoubles(values.Doubles, values.IsConstant, from, data.GetSpan(8 * n));
        else
          CopyInt64s(values.Int64s, values.IsConstant, from, data.GetSpan(8 * n));
        data.Advance(8 * n);
        break;
      case 1:
        {
          var source = values.Int64s;
          var destination = data.GetSpan(n);
          for (var i = 0; i < n; ++i)
            destination[i] = source[values.IsConstant ? 0 : from + i] != 0 ? (byte)1 : (byte)0;
          data.Advance(n);
          break;
        }
      case 4:
        {
          var source = values.Int64s;
          var destination = data.GetSpan(4 * n);
          for (var i = 0; i < n; ++i)
            BinaryPrimitives.WriteInt32LittleEndian(destination[(4 * i)..], (int)source[values.IsConstant ? 0 : from + i]);
          data.Advance(4 * n);
          break;
        }
      case 16:
        {
          var destination = data.GetSpan(16 * n);
          if (type == SqlType.Decimal)
          {
            var source = values.Decimals;
            for (var i = 0; i < n; ++i)
              WireValue.WriteDecimal(destination.Slice(16 * i, 16), source[values.IsConstant ? 0 : from + i]);
          }
          else
          {
            var source = values.Guids;
            for (var i = 0; i < n; ++i)
              source[values.IsConstant ? 0 : from + i].TryWriteBytes(destination.Slice(16 * i, 16));
          }
          data.Advance(16 * n);
          break;
        }
      default:
        {
          var ends = offsets.GetSpan(4 * n);
          for (var i = 0; i < n; ++i)
          {
            if (isNull.Length == 0 || isNull[from + i] == 0)
              data.WriteBytes(values.GetBytes(from + i));
            BinaryPrimitives.WriteInt32LittleEndian(ends[(4 * i)..], data.Length);
          }
          offsets.Advance(4 * n);
          break;
        }
    }
    if (isNull.Length == 0)
      return;
    // A NULL row's value is zeros, as a placeholder's.
    for (var i = 0; i < n; ++i)
    {
      if (isNull[from + i] == 0)
        continue;
      SetNull(row + from + i);
      if (width > 0)
        data.Array.AsSpan(start + width * i, width).Clear();
    }
  }

  static void CopyInt64s(ReadOnlySpan<long> source, bool constant, int from, Span<byte> destination)
  {
    if (!constant && BitConverter.IsLittleEndian)
    {
      MemoryMarshal.AsBytes(source.Slice(from, destination.Length / 8)).CopyTo(destination);
      return;
    }
    for (var i = 0; i < destination.Length / 8; ++i)
      BinaryPrimitives.WriteInt64LittleEndian(destination[(8 * i)..], source[constant ? 0 : from + i]);
  }

  static void CopyDoubles(ReadOnlySpan<double> source, bool constant, int from, Span<byte> destination)
  {
    if (!constant && BitConverter.IsLittleEndian)
    {
      MemoryMarshal.AsBytes(source.Slice(from, destination.Length / 8)).CopyTo(destination);
      return;
    }
    for (var i = 0; i < destination.Length / 8; ++i)
      BinaryPrimitives.WriteDoubleLittleEndian(destination[(8 * i)..], source[constant ? 0 : from + i]);
  }

  /// <summary>Every row of the chunk's column is NULL to <see cref="Add"/>: the NULL type, or a constant NULL.</summary>
  static bool AllNull(ZoneTreeSqlChunkColumn values) => values.Type == SqlType.Null || values.IsConstant && values.IsNull(0);

  /// <summary>The first row of a chunk's column that is not NULL, by its NULL bytes; <paramref name="count"/> when none is.</summary>
  static int FirstValue(ReadOnlySpan<byte> isNull, int count)
  {
    if (isNull.Length == 0)
      return 0;
    var first = isNull[..count].IndexOf((byte)0);
    return first < 0 ? count : first;
  }

  /// <summary>The bytes a row's value or placeholder takes: its width, or a TEXT or BLOB value's end offset.</summary>
  static int Unit(int width) => width > 0 ? width : 4;

  /// <summary>What <see cref="SetNull"/> of a row adds to the NULL bits, whose length so far is <paramref name="nullsLength"/>.</summary>
  static void CountNull(int row, ref int nullsLength, ref long bytes)
  {
    var needed = (row >> 3) + 1;
    if (needed <= nullsLength)
      return;
    bytes += needed - nullsLength;
    nullsLength = needed;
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
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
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

  [MethodImpl(MethodImplOptions.AggressiveInlining)]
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
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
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
  [MethodImpl(MethodImplOptions.AggressiveInlining)]
  public SqlValue GetValue(int column, int row)
  {
    ref var c = ref columns[column];
    if (IsNull(column, row))
      return c.Type == SqlType.Null ? SqlValue.Null : SqlValue.NullOf(c.Type);
    switch (c.Type)
    {
      case SqlType.Integer:
      case SqlType.Time:
      case SqlType.Timestamp:
        return SqlValue.FromInt64(c.Type, BinaryPrimitives.ReadInt64LittleEndian(array.AsSpan(c.Data + row * 8, 8)));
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

using ZoneTree.Sql.Protocol;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Server;

/// <summary>
/// A numbered statement text of a session: its prepared statements (one, or several for a script), how the
/// client's parameters bind to them, the result columns the client last saw, and the cursor it may leave open,
/// positioned on the next row to send or held on a row sent with references to its large values.
/// </summary>
sealed class ServerStatement(ServerSession owner = null) : IDisposable
{
  const int NameKey = 0;

  readonly ByteArena arena = new();
  int cursor = -1;
  SqlValue[] values = [];
  int valueCount;

  // The client's parameter keys: an index from 1, or 0 with a name.
  int[] keyIndexes = [];
  string[] keyNames = [];
  int keyCount;

  // plan[s][i]: the index parameter i binds to in statement s, or 0.
  int[][] plan;

  ColumnSignature[] sent;

  public string Sql { get; private set; }

  public List<ZoneTreeSqlStatement> Statements { get; private set; } = [];

  long sentRow;
  long heldRows;

  /// <summary>
  /// The statement whose iteration stays open, positioned on its next unsent row, or on the row the client was
  /// sent last (<see cref="SentRow"/>); -1 for none. The session counts its open cursors, for a drain and the
  /// administrator's session list.
  /// </summary>
  public int Cursor
  {
    get => cursor;
    set
    {
      if ((cursor >= 0) != (value >= 0))
        owner?.CursorChanged(value >= 0);
      cursor = value;
      sentRow = 0;
    }
  }

  /// <summary>
  /// Nonzero while the cursor stays on the row it sent last, whose large values travelled as references for the
  /// client to read through value.stream: a number of its own for each such row, so a value stream tells the row
  /// it started on from a later one. 0 when the cursor is on its next unsent row.
  /// </summary>
  public long SentRow => sentRow;

  /// <summary>The cursor stays on the row it sent last, until the client asks for the rows after it.</summary>
  public void HoldRow() => sentRow = ++heldRows;

  /// <summary>The cursor leaves the row it sent last: the client asked for the rows after it.</summary>
  public void LeaveRow() => sentRow = 0;

  public int KeyCount => keyCount;

  public void Define(ZoneTreeSqlSession session, string sql)
  {
    DisposeStatements();
    Sql = sql;
    Statements = session.PrepareScript(sql);
    plan = null;
    sent = new ColumnSignature[Statements.Count];
    Cursor = -1;
  }

  /// <summary>Reads the parameters' keys; the binding plan follows from them at the next bind.</summary>
  public void ReadKeys(ref WireReader reader, int count)
  {
    if (keyIndexes.Length < count)
    {
      keyIndexes = new int[count];
      keyNames = new string[count];
    }
    for (var i = 0; i < count; ++i)
    {
      var key = reader.ReadCount();
      keyIndexes[i] = key;
      keyNames[i] = key == NameKey ? reader.ReadString() ?? string.Empty : null;
    }
    keyCount = count;
    plan = null;
  }

  /// <summary>Reads the parameters' values; TEXT and BLOB are copied, since the request's buffer is reused.</summary>
  public void ReadValues(ref WireReader reader, int count)
  {
    if (count != keyCount)
      throw new WireFormatException($"The statement has {keyCount} parameter keys but {count} values came.");
    if (values.Length < count)
      values = new SqlValue[count];
    arena.Reset();
    for (var i = 0; i < count; ++i)
      values[i] = WireValue.Read(ref reader, arena);
    valueCount = count;
  }

  /// <summary>Binds the parameters to one statement of the text, as ZoneTree.Sql's ADO.NET command does.</summary>
  public void Bind(int statement)
  {
    plan ??= BuildPlan();
    var s = Statements[statement];
    var map = plan[statement];
    for (var i = 0; i < valueCount; ++i)
    {
      var index = map[i];
      if (index > 0)
        s.Bind(index, values[i]);
    }
  }

  int[][] BuildPlan()
  {
    var next = new int[Statements.Count][];
    for (var s = 0; s < Statements.Count; ++s)
    {
      var statement = Statements[s];
      // Parameters the client does not send are NULL, as in SQLite, and never a value of an earlier execution.
      statement.ClearBindings();
      var map = new int[keyCount];
      for (var i = 0; i < keyCount; ++i)
      {
        var index = keyIndexes[i];
        if (index == NameKey)
        {
          var name = keyNames[i];
          index = statement.ParameterIndex(name);
          if (index == 0 && name.Length > 0 && name[0] is '@' or ':' or '$')
            index = statement.ParameterIndex(name[1..]);
        }
        map[i] = index <= statement.ParameterCount ? index : 0;
      }
      next[s] = map;
    }
    return next;
  }

  /// <summary>
  /// True when a statement's result columns differ from those the client last saw, in name, type or declared type
  /// (a table made again with another declared type of the same type); records them.
  /// </summary>
  public bool ColumnsChanged(int statement, ZoneTreeSqlStatement s, int count)
  {
    ref var signature = ref sent[statement];
    if (signature.Types != null && signature.Types.Length == count)
    {
      var same = true;
      for (var c = 0; c < count && same; ++c)
        same = signature.Types[c] == s.GetColumnType(c) && string.Equals(signature.Names[c], s.GetName(c), StringComparison.Ordinal)
            && string.Equals(signature.DeclaredTypes[c], s.GetDeclaredType(c), StringComparison.Ordinal);
      if (same)
        return false;
    }
    signature.Types = new SqlType[count];
    signature.Names = new string[count];
    signature.DeclaredTypes = new string[count];
    for (var c = 0; c < count; ++c)
    {
      signature.Types[c] = s.GetColumnType(c);
      signature.Names[c] = s.GetName(c);
      signature.DeclaredTypes[c] = s.GetDeclaredType(c);
    }
    return true;
  }

  /// <summary>Forgets a statement's columns: a response that would have carried them was cut back.</summary>
  public void ForgetColumns(int statement)
  {
    if (sent != null && statement < sent.Length)
      sent[statement] = default;
  }

  /// <summary>Ends an open cursor's iteration.</summary>
  public void CloseCursor()
  {
    if (Cursor < 0)
      return;
    var s = Statements[Cursor];
    Cursor = -1;
    s.Reset();
  }

  void DisposeStatements()
  {
    foreach (var s in Statements)
      s.Dispose();
    Statements = [];
  }

  public void Dispose() => DisposeStatements();

  struct ColumnSignature
  {
    public SqlType[] Types;
    public string[] Names;
    public string[] DeclaredTypes;
  }
}

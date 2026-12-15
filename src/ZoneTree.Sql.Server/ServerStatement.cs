using System.Text;
using ZoneTree.Sql.Parsing;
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
  Dictionary<int, SqlList> lists;

  // The client's parameter keys: an index from 1, or 0 with a name.
  int[] keyIndexes = [];
  string[] keyNames = [];
  int keyCount;

  // plan[s]: pairs of a value's position and the parameter of statement s it binds to, one pair for each parameter
  // a key reaches, so a plan costs what the statements' parameters cost, whatever the number of keys.
  int[][] plan;

  ColumnSignature[] sent;

  /// <summary>
  /// The text, as the session list and the slow-statement log show it: the PASSWORD strings of CREATE USER and ALTER
  /// USER, which are verifiers, are masked.
  /// </summary>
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
      if (cursor >= 0 && value < 0)
        Statements[cursor].ClearLists();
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
    Statements = session.PrepareScript(sql);
    Sql = Masked(sql, Statements);
    plan = null;
    sent = new ColumnSignature[Statements.Count];
    Cursor = -1;
  }

  /// <summary>
  /// A text with its PASSWORD strings masked: only a text that holds an administration statement is parsed again to
  /// find them, so any other costs a look at each statement's kind.
  /// </summary>
  static string Masked(string sql, List<ZoneTreeSqlStatement> statements)
  {
    foreach (var statement in statements)
    {
      if (statement.Kind == ZoneTreeSqlStatementKind.Administration)
        return MaskPasswords(sql);
    }
    return sql;
  }

  static string MaskPasswords(string sql)
  {
    StringBuilder masked = null;
    var copied = 0;
    foreach (var statement in SqlParser.Parse(sql))
    {
      var password = statement switch
      {
        CreateUserStatement create => create.Password,
        AlterUserStatement alter => alter.Password,
        _ => null,
      };
      if (password == null)
        continue;
      (masked ??= new StringBuilder(sql.Length)).Append(sql, copied, password.Start - copied).Append("'********'");
      copied = password.End;
    }
    return masked == null ? sql : masked.Append(sql, copied, sql.Length - copied).ToString();
  }

  /// <summary>Reads the parameters' keys; the binding plan follows from them at the next bind.</summary>
  public void ReadKeys(ref WireReader reader, int count)
  {
    // Each key takes a byte at least: a count past the request's bytes is not one to make room for.
    if (count > reader.Remaining)
      throw new WireFormatException("A count is out of range.");
    // Until every key is read the statement has none, so that keys cut short leave no index without its name.
    keyCount = 0;
    plan = null;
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
    if (count > reader.Remaining)
      throw new WireFormatException("A count is out of range.");
    if (values.Length < count)
      values = new SqlValue[count];
    arena.Reset();
    lists?.Clear();
    long remaining = WireProtocol.MaxPayloadBytes;
    for (var i = 0; i < count; ++i)
    {
      var tag = reader.ReadByte();
      if ((tag & WireList.ListBit) != 0)
      {
        owner?.TrackLists(this);
        (lists ??= [])[i] = WireList.Read(tag, ref reader, ref remaining);
        values[i] = default;
      }
      else
        values[i] = WireValue.Read(tag, ref reader, arena);
    }
  }

  // A numbered statement can stay cached for the whole connection. Only an
  // open cursor needs the collection after its item has run.
  public void ReleaseLists()
  {
    lists?.Clear();
    for (var i = 0; i < Statements.Count; ++i)
      if (i != Cursor)
        Statements[i].ClearLists();
  }

  /// <summary>Binds the parameters to one statement of the text, as ZoneTree.Sql's ADO.NET command does.</summary>
  public void Bind(int statement)
  {
    plan ??= BuildPlan();
    var s = Statements[statement];
    var pairs = plan[statement];
    if (lists == null || lists.Count == 0)
    {
      for (var i = 0; i < pairs.Length; i += 2)
        s.Bind(pairs[i + 1], values[pairs[i]]);
      return;
    }
    for (var i = 0; i < pairs.Length; i += 2)
    {
      if (lists.TryGetValue(pairs[i], out var list))
        s.BindList(pairs[i + 1], list);
      else
        s.Bind(pairs[i + 1], values[pairs[i]]);
    }
  }

  /// <summary>
  /// Pairs each parameter of each statement with the value that binds it: of the keys that reach the parameter, by
  /// index or by name, the last, as binding the values in their order would leave it.
  /// </summary>
  int[][] BuildPlan()
  {
    // The last key of each index and of each name.
    Dictionary<int, int> byIndex = null;
    Dictionary<string, int> byName = null;
    for (var i = 0; i < keyCount; ++i)
    {
      if (keyIndexes[i] != NameKey)
        (byIndex ??= [])[keyIndexes[i]] = i;
      else
        (byName ??= new(StringComparer.OrdinalIgnoreCase))[keyNames[i]] = i;
    }
    var next = new int[Statements.Count][];
    var bound = Array.Empty<int>();
    for (var s = 0; s < Statements.Count; ++s)
    {
      var statement = Statements[s];
      // Parameters the client does not send are NULL, as in SQLite, and never a value of an earlier execution.
      statement.ClearBindings();
      var parameters = statement.ParameterCount;
      if (parameters == 0 || keyCount == 0)
      {
        next[s] = [];
        continue;
      }
      // bound[p]: the last key that reaches parameter p, or -1.
      if (bound.Length <= parameters)
        bound = new int[parameters + 1];
      bound.AsSpan(1, parameters).Fill(-1);
      if (byIndex != null)
      {
        for (var p = 1; p <= parameters; ++p)
        {
          if (byIndex.TryGetValue(p, out var key))
            bound[p] = key;
        }
      }
      if (byName != null)
      {
        // A key names a parameter as the SQL writes it (":a"), or without its prefix ("a"), or with another prefix
        // ("@a") when the SQL has no parameter of that name, as ZoneTree.Sql's ADO.NET command binds names.
        foreach (var name in statement.ParameterNames)
        {
          Reach(bound, byName, name, statement.ParameterIndex(name));
          var bare = name[1..];
          var index = statement.ParameterIndex(bare);
          Reach(bound, byName, bare, index);
          foreach (var prefix in Prefixes)
          {
            var other = prefix + bare;
            if (statement.ParameterIndex(other) == 0)
              Reach(bound, byName, other, index);
          }
        }
      }
      var pairs = 0;
      for (var p = 1; p <= parameters; ++p)
      {
        if (bound[p] >= 0)
          ++pairs;
      }
      var plan = new int[pairs * 2];
      for (int p = 1, at = 0; p <= parameters; ++p)
      {
        if (bound[p] >= 0)
        {
          plan[at++] = bound[p];
          plan[at++] = p;
        }
      }
      next[s] = plan;
    }
    return next;
  }

  static readonly string[] Prefixes = [":", "@", "$"];

  static void Reach(int[] bound, Dictionary<string, int> byName, string name, int parameter)
  {
    if (parameter > 0 && byName.TryGetValue(name, out var key) && key > bound[parameter])
      bound[parameter] = key;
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

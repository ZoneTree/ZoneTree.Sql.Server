using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Client;

/// <summary>
/// A parameter of a <see cref="ZoneTreeSqlClientCommand"/>, bound by name or, without one, by position, as
/// ZoneTree.Sql's <see cref="ZoneTreeSqlParameter"/> binds.
/// </summary>
public sealed class ZoneTreeSqlClientParameter : DbParameter
{
  string parameterName = "";

  object value;

  DbType? dbType;

  /// <summary>Creates a parameter with no name and a null value.</summary>
  public ZoneTreeSqlClientParameter()
  {
  }

  /// <summary>Creates a parameter with a name and a value.</summary>
  public ZoneTreeSqlClientParameter(string name, object value)
  {
    ParameterName = name;
    Value = value;
  }

  /// <summary>
  /// The parameter's type. Unset, it follows <see cref="Value"/>. Set, it changes how the value binds
  /// in three cases: a <see cref="DateTime"/> as <see cref="DbType.Date"/> binds a DATE, as
  /// <see cref="DbType.Time"/> a TIME, and a string as <see cref="DbType.Guid"/> binds a UUID.
  /// </summary>
  public override DbType DbType
  {
    get => dbType ?? InferDbType(value);
    set => dbType = value;
  }

  static DbType InferDbType(object v) => v switch
  {
    null or DBNull => DbType.Object,
    long => DbType.Int64,
    int => DbType.Int32,
    short => DbType.Int16,
    byte => DbType.Byte,
    bool => DbType.Boolean,
    double => DbType.Double,
    float => DbType.Single,
    decimal => DbType.Decimal,
    string => DbType.String,
    byte[] => DbType.Binary,
    Guid => DbType.Guid,
    DateTime => DbType.DateTime,
    DateTimeOffset => DbType.DateTimeOffset,
    DateOnly => DbType.Date,
    TimeOnly => DbType.Time,
    TimeSpan => DbType.Time,
    _ => DbType.Object,
  };

  /// <summary>Always <see cref="ParameterDirection.Input"/>: setting another direction throws <see cref="NotSupportedException"/>.</summary>
  public override ParameterDirection Direction
  {
    get => ParameterDirection.Input;
    set
    {
      if (value != ParameterDirection.Input)
        throw new NotSupportedException("Only input parameters are supported.");
    }
  }

  /// <inheritdoc/>
  public override bool IsNullable { get; set; }

  /// <summary>
  /// The name, with or without its prefix ("@a", ":a", "$a" or "a"), matched without regard to
  /// case. An empty name binds by position: the n-th unnamed parameter binds parameter number n.
  /// Null sets the empty name.
  /// </summary>
  [AllowNull]
  public override string ParameterName
  {
    get => parameterName;
    set => parameterName = value ?? "";
  }

  /// <summary>Not used: values bind whole.</summary>
  public override int Size { get; set; }

  /// <inheritdoc/>
  [AllowNull]
  public override string SourceColumn { get; set; } = "";

  /// <inheritdoc/>
  public override bool SourceColumnNullMapping { get; set; }

  /// <summary>The value to bind: null or <see cref="DBNull"/> for NULL, or a type <see cref="SqlValue.FromObject"/> converts.</summary>
  public override object Value
  {
    get => value;
    set => this.value = value;
  }

  /// <summary>Clears a set <see cref="DbType"/>, so it follows <see cref="Value"/> again.</summary>
  public override void ResetDbType() => dbType = null;

  /// <summary>
  /// Binds the value to a statement, by index or, with <paramref name="index"/> 0, by name, converted as
  /// <see cref="ZoneTreeSqlParameter"/> converts it, honoring DbType where it changes the meaning. Text goes to
  /// the statement as the string, which is encoded into the request when sent; bytes in an array are not copied.
  /// </summary>
  internal void Bind(ZoneTreeSqlClientStatement statement, int index, string name)
  {
    var v = value;
    if (dbType is { } t)
    {
      switch (t)
      {
        case DbType.Date when v is DateTime dt:
          statement.AddBinding(index, name, SqlValue.Date(DateOnly.FromDateTime(dt)), null);
          return;
        case DbType.Time when v is DateTime dt:
          statement.AddBinding(index, name, SqlValue.Time(TimeOnly.FromDateTime(dt)), null);
          return;
        case DbType.Guid when v is string s:
          statement.AddBinding(index, name, SqlValue.Uuid(Guid.Parse(s)), null);
          return;
      }
    }
    switch (v)
    {
      case string s:
        statement.AddBinding(index, name, default, s);
        return;
      case char c:
        statement.AddBinding(index, name, default, c.ToString());
        return;
      case ReadOnlyMemory<byte> m when MemoryMarshal.TryGetArray(m, out var segment):
        statement.AddBinding(index, name, SqlValue.Blob(segment.Array, segment.Offset, segment.Count), null);
        return;
      case Memory<byte> m when MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)m, out var segment):
        statement.AddBinding(index, name, SqlValue.Blob(segment.Array, segment.Offset, segment.Count), null);
        return;
      default:
        var scalar = SqlValue.FromParameter(v, out var list);
        statement.AddBinding(index, name, scalar, list);
        return;
    }
  }
}

/// <summary>
/// The parameters of a <see cref="ZoneTreeSqlClientCommand"/> or a <see cref="ZoneTreeSqlClientBatchCommand"/>.
/// Names match with or without their prefix, without regard to case.
/// </summary>
public sealed class ZoneTreeSqlClientParameterCollection : DbParameterCollection
{
  readonly List<ZoneTreeSqlClientParameter> parameters = [];

  /// <inheritdoc/>
  public override int Count => parameters.Count;

  /// <inheritdoc/>
  public override object SyncRoot => ((ICollection)parameters).SyncRoot;

  /// <summary>The parameter at an index.</summary>
  public new ZoneTreeSqlClientParameter this[int index]
  {
    get => parameters[index];
    set => parameters[index] = value;
  }

  /// <summary>The parameter with a name; <see cref="IndexOutOfRangeException"/> when there is none.</summary>
  public new ZoneTreeSqlClientParameter this[string name]
  {
    get => parameters[IndexOfChecked(name)];
    set => parameters[IndexOfChecked(name)] = value;
  }

  int IndexOfChecked(string name)
  {
    var i = IndexOf(name);
    if (i < 0)
      throw new IndexOutOfRangeException($"no parameter named {name}");
    return i;
  }

  /// <summary>Adds a parameter and returns it.</summary>
  public ZoneTreeSqlClientParameter Add(ZoneTreeSqlClientParameter parameter)
  {
    parameters.Add(parameter);
    return parameter;
  }

  /// <summary>Adds a parameter with a name and a value and returns it.</summary>
  public ZoneTreeSqlClientParameter AddWithValue(string name, object value) => Add(new ZoneTreeSqlClientParameter(name, value));

  /// <inheritdoc/>
  public override int Add(object value)
  {
    parameters.Add((ZoneTreeSqlClientParameter)value);
    return parameters.Count - 1;
  }

  /// <inheritdoc/>
  public override void AddRange(Array values)
  {
    foreach (var v in values)
      Add(v);
  }

  /// <inheritdoc/>
  public override void Clear() => parameters.Clear();

  /// <inheritdoc/>
  public override bool Contains(object value) => parameters.Contains((ZoneTreeSqlClientParameter)value);

  /// <inheritdoc/>
  public override bool Contains(string value) => IndexOf(value) >= 0;

  /// <inheritdoc/>
  public override void CopyTo(Array array, int index) => ((ICollection)parameters).CopyTo(array, index);

  /// <inheritdoc/>
  public override IEnumerator GetEnumerator() => parameters.GetEnumerator();

  /// <inheritdoc/>
  public override int IndexOf(object value) => parameters.IndexOf((ZoneTreeSqlClientParameter)value);

  /// <inheritdoc/>
  public override int IndexOf(string parameterName)
  {
    for (var i = 0; i < parameters.Count; ++i)
    {
      if (NameMatches(parameters[i].ParameterName, parameterName))
        return i;
    }
    return -1;
  }

  static bool NameMatches(string a, string b) => string.Equals(Strip(a), Strip(b), StringComparison.OrdinalIgnoreCase);

  static string Strip(string name) =>
      name.Length > 0 && name[0] is '@' or ':' or '$' ? name[1..] : name;

  /// <inheritdoc/>
  public override void Insert(int index, object value) => parameters.Insert(index, (ZoneTreeSqlClientParameter)value);

  /// <inheritdoc/>
  public override void Remove(object value) => parameters.Remove((ZoneTreeSqlClientParameter)value);

  /// <inheritdoc/>
  public override void RemoveAt(int index) => parameters.RemoveAt(index);

  /// <inheritdoc/>
  public override void RemoveAt(string parameterName) => parameters.RemoveAt(IndexOfChecked(parameterName));

  /// <inheritdoc/>
  protected override DbParameter GetParameter(int index) => parameters[index];

  /// <inheritdoc/>
  protected override DbParameter GetParameter(string parameterName) => parameters[IndexOfChecked(parameterName)];

  /// <inheritdoc/>
  protected override void SetParameter(int index, DbParameter value) => parameters[index] = (ZoneTreeSqlClientParameter)value;

  /// <inheritdoc/>
  protected override void SetParameter(string parameterName, DbParameter value) =>
      parameters[IndexOfChecked(parameterName)] = (ZoneTreeSqlClientParameter)value;

  /// <summary>
  /// Binds the parameters to a statement as ZoneTree.Sql's ADO.NET command binds them to each statement of its
  /// text: a named one by its name as given, with or without its prefix; one without a name by position, the
  /// n-th unnamed one to parameter number n. The server applies the keys to each statement of the text.
  /// </summary>
  internal void BindTo(ZoneTreeSqlClientStatement statement)
  {
    statement.ClearBindings();
    var positional = 0;
    foreach (var p in parameters)
    {
      var name = p.ParameterName;
      if (name.Length == 0)
        p.Bind(statement, ++positional, null);
      else
        p.Bind(statement, 0, name);
    }
  }
}

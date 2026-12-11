using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Client;

/// <summary>The names of the types, as ZoneTree.Sql declares them (its own mapping is internal).</summary>
static class SqlTypeNames
{
  /// <summary>The type's name as a column declares it: INTEGER, TEXT, ...</summary>
  public static string Declared(this SqlType type) => type switch
  {
    SqlType.Null => "NULL",
    SqlType.Integer => "INTEGER",
    SqlType.Real => "REAL",
    SqlType.Text => "TEXT",
    SqlType.Blob => "BLOB",
    SqlType.Boolean => "BOOLEAN",
    SqlType.Decimal => "DECIMAL",
    SqlType.Date => "DATE",
    SqlType.Time => "TIME",
    SqlType.Timestamp => "TIMESTAMP",
    SqlType.Uuid => "UUID",
    _ => "UNKNOWN",
  };
}

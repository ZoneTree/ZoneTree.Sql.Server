using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using ZoneTree.Sql.Types;

namespace ZoneTree.Sql.Client;

/// <summary>
/// The ADO.NET schema collections, as ZoneTree.Sql's connection has them: the standard ones, and the database's
/// tables, columns, views, indexes, index columns, foreign keys and triggers (TEMP objects included), read with
/// SQL from the server: <c>sqlite_schema</c>, <c>sqlite_temp_schema</c> and the PRAGMAs <c>table_list</c>,
/// <c>table_info</c>, <c>index_list</c>, <c>index_info</c> and <c>foreign_key_list</c>. Restrictions filter by
/// catalog, schema, then names, in the order <c>GetSchema("Restrictions")</c> lists; a null restriction matches
/// anything. What SQL does not tell is DBNull: a column's collation and generation, an index column's sort order
/// and collation, a foreign key's name and deferral, and a trigger's timing and event. ReservedWords is not
/// among the collections: the server does not tell its keywords.
/// </summary>
public sealed partial class ZoneTreeSqlClientConnection
{
  static readonly (string Name, string[] Restrictions)[] Collections =
  [
    (DbMetaDataCollectionNames.MetaDataCollections, []),
    (DbMetaDataCollectionNames.DataSourceInformation, []),
    (DbMetaDataCollectionNames.DataTypes, []),
    (DbMetaDataCollectionNames.Restrictions, []),
    ("Tables", ["Catalog", "Schema", "Table", "TableType"]),
    ("Columns", ["Catalog", "Schema", "Table", "Column"]),
    ("Views", ["Catalog", "Schema", "Table"]),
    ("Indexes", ["Catalog", "Schema", "Table", "Index"]),
    ("IndexColumns", ["Catalog", "Schema", "Table", "Index", "Column"]),
    ("ForeignKeys", ["Catalog", "Schema", "Table"]),
    ("Triggers", ["Catalog", "Schema", "Table", "Trigger"]),
  ];

  /// <summary>The MetaDataCollections collection: the schema collections this connection has.</summary>
  public override DataTable GetSchema() => GetSchema(DbMetaDataCollectionNames.MetaDataCollections);

  /// <summary>A schema collection, unfiltered. The name is matched without regard to case.</summary>
  public override DataTable GetSchema(string collectionName) => GetSchema(collectionName, null);

  /// <summary>
  /// A schema collection, filtered by restriction values in the order <c>GetSchema("Restrictions")</c>
  /// lists them; a null value matches anything. An unknown collection or too many restrictions
  /// throw <see cref="ArgumentException"/>. DataSourceInformation and the collections of the database need the
  /// connection open.
  /// </summary>
  public override DataTable GetSchema(string collectionName, string[] restrictionValues) =>
      GetSchemaCoreAsync(collectionName, restrictionValues, CancellationToken.None).GetAwaiter().GetResult();

  /// <summary>The MetaDataCollections collection, as <see cref="GetSchema()"/> gives it.</summary>
  public override Task<DataTable> GetSchemaAsync(CancellationToken cancellationToken = default) =>
      GetSchemaAsync(DbMetaDataCollectionNames.MetaDataCollections, null, cancellationToken);

  /// <summary>A schema collection, unfiltered, as <see cref="GetSchema(string)"/> gives it, without holding the thread while the server answers.</summary>
  public override Task<DataTable> GetSchemaAsync(string collectionName, CancellationToken cancellationToken = default) =>
      GetSchemaAsync(collectionName, null, cancellationToken);

  /// <summary>A schema collection, as <see cref="GetSchema(string, string[])"/> gives it, without holding the thread while the server answers.</summary>
  public override Task<DataTable> GetSchemaAsync(string collectionName, string[] restrictionValues, CancellationToken cancellationToken = default) =>
      cancellationToken.IsCancellationRequested ? Task.FromCanceled<DataTable>(cancellationToken) : GetSchemaCoreAsync(collectionName, restrictionValues, cancellationToken);

  async Task<DataTable> GetSchemaCoreAsync(string collectionName, string[] restrictionValues, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(collectionName);
    var entry = Array.Find(Collections, c => string.Equals(c.Name, collectionName, StringComparison.OrdinalIgnoreCase));
    if (entry.Name == null)
      throw new ArgumentException($"The schema collection {collectionName} is not supported.", nameof(collectionName));
    restrictionValues ??= [];
    if (restrictionValues.Length > entry.Restrictions.Length)
      throw new ArgumentException($"{entry.Name} takes at most {entry.Restrictions.Length} restrictions.", nameof(restrictionValues));
    string R(int i) => i < restrictionValues.Length ? restrictionValues[i] : null;
    bool Match(int i, string value) => R(i) == null || string.Equals(R(i), value, StringComparison.OrdinalIgnoreCase);
    // Catalog "main" (also for TEMP objects, as SQLite's temp schema is searched first) and no schema.
    bool Scope() => Match(0, "main") && (R(1) == null || R(1).Length == 0);
    switch (entry.Name)
    {
      case "MetaDataCollections":
        {
          var t = Table(entry.Name, Column("CollectionName", typeof(string)), Column("NumberOfRestrictions", typeof(int)), Column("NumberOfIdentifierParts", typeof(int)));
          foreach (var (name, restrictions) in Collections)
            t.Rows.Add(name, restrictions.Length, name is "Tables" or "Views" or "Indexes" or "Triggers" ? 1 : name is "Columns" or "IndexColumns" ? 2 : 0);
          return t;
        }
      case "Restrictions":
        {
          var t = Table(entry.Name, Column("CollectionName", typeof(string)), Column("RestrictionName", typeof(string)), Column("RestrictionDefault", typeof(string)), Column("RestrictionNumber", typeof(int)));
          foreach (var (name, restrictions) in Collections)
          {
            for (var i = 0; i < restrictions.Length; ++i)
              t.Rows.Add(name, restrictions[i], null, i + 1);
          }
          return t;
        }
      case "DataSourceInformation":
        {
          var t = Table(entry.Name, Column(DbMetaDataColumnNames.DataSourceProductName, typeof(string)), Column(DbMetaDataColumnNames.DataSourceProductVersion, typeof(string)),
              Column(DbMetaDataColumnNames.ParameterMarkerFormat, typeof(string)), Column(DbMetaDataColumnNames.ParameterMarkerPattern, typeof(string)),
              Column(DbMetaDataColumnNames.ParameterNameMaxLength, typeof(int)), Column(DbMetaDataColumnNames.QuotedIdentifierPattern, typeof(string)),
              Column(DbMetaDataColumnNames.IdentifierCase, typeof(IdentifierCase)), Column(DbMetaDataColumnNames.QuotedIdentifierCase, typeof(IdentifierCase)),
              Column(DbMetaDataColumnNames.StatementSeparatorPattern, typeof(string)), Column(DbMetaDataColumnNames.StringLiteralPattern, typeof(string)),
              Column(DbMetaDataColumnNames.SupportedJoinOperators, typeof(SupportedJoinOperators)));
          t.Rows.Add("ZoneTree.Sql", ServerVersion, "{0}", @"[:@$][\p{Lo}\p{Lu}\p{Ll}\p{Lm}_][\p{Lo}\p{Lu}\p{Ll}\p{Lm}\p{Nd}_]*", 255,
              "\"(([^\"]|\"\")*)\"", IdentifierCase.Insensitive, IdentifierCase.Insensitive, ";", "'(([^']|'')*)'",
              SupportedJoinOperators.Inner | SupportedJoinOperators.LeftOuter | SupportedJoinOperators.RightOuter | SupportedJoinOperators.FullOuter);
          return t;
        }
      case "DataTypes":
        {
          var t = Table(entry.Name, Column(DbMetaDataColumnNames.TypeName, typeof(string)), Column(DbMetaDataColumnNames.ProviderDbType, typeof(int)),
              Column(DbMetaDataColumnNames.DataType, typeof(string)), Column(DbMetaDataColumnNames.IsNullable, typeof(bool)));
          foreach (var (type, clr, db) in new (SqlType, Type, DbType)[]
          {
            (SqlType.Integer, typeof(long), DbType.Int64), (SqlType.Real, typeof(double), DbType.Double), (SqlType.Text, typeof(string), DbType.String),
            (SqlType.Blob, typeof(byte[]), DbType.Binary), (SqlType.Boolean, typeof(bool), DbType.Boolean), (SqlType.Decimal, typeof(decimal), DbType.Decimal),
            (SqlType.Date, typeof(DateOnly), DbType.Date), (SqlType.Time, typeof(TimeOnly), DbType.Time), (SqlType.Timestamp, typeof(DateTime), DbType.DateTime),
            (SqlType.Uuid, typeof(Guid), DbType.Guid),
          })
            t.Rows.Add(type.Declared(), (int)db, clr.FullName, true);
          return t;
        }
    }
    OpenSession();
    switch (entry.Name)
    {
      case "Tables":
        {
          var t = Table(entry.Name, Column("TABLE_CATALOG", typeof(string)), Column("TABLE_SCHEMA", typeof(string)), Column("TABLE_NAME", typeof(string)), Column("TABLE_TYPE", typeof(string)),
              Column("TEMPORARY", typeof(bool)), Column("WITHOUT_ROWID", typeof(bool)), Column("SQL", typeof(string)));
          if (!Scope())
            return t;
          var results = await QueryAsync(
              "PRAGMA table_list; SELECT name, sql FROM sqlite_schema WHERE type IN ('table', 'view'); SELECT name, sql FROM sqlite_temp_schema WHERE type IN ('table', 'view')",
              cancellationToken).ConfigureAwait(false);
          var sql = Objects(results[1], results[2]);
          foreach (var type in (string[])["table", "view"])
          {
            foreach (var row in Sorted(results[0].Where(r => (string)r[2] == type), 1))
            {
              var name = (string)row[1];
              var tableType = type == "table" ? "BASE TABLE" : "VIEW";
              if (Match(2, name) && Match(3, tableType))
              {
                var (text, temporary) = sql.TryGetValue(name, out var o) ? o : (null, false);
                t.Rows.Add("main", null, name, tableType, temporary, type == "table" && Convert.ToInt64(row[4]) != 0, text);
              }
            }
          }
          return t;
        }
      case "Columns":
        {
          var t = Table(entry.Name, Column("TABLE_CATALOG", typeof(string)), Column("TABLE_SCHEMA", typeof(string)), Column("TABLE_NAME", typeof(string)), Column("COLUMN_NAME", typeof(string)),
              Column("ORDINAL_POSITION", typeof(int)), Column("COLUMN_DEFAULT", typeof(string)), Column("IS_NULLABLE", typeof(string)), Column("DATA_TYPE", typeof(string)),
              Column("PRIMARY_KEY", typeof(bool)), Column("COLLATION_NAME", typeof(string)), Column("GENERATED", typeof(string)));
          if (!Scope())
            return t;
          var tables = (await TablesAsync(cancellationToken).ConfigureAwait(false)).Where(name => Match(2, name)).ToList();
          var infos = await QueryAsync(tables, "table_info", cancellationToken).ConfigureAwait(false);
          for (var i = 0; i < tables.Count; ++i)
          {
            foreach (var c in infos[i])
            {
              var name = (string)c[1];
              if (Match(3, name))
              {
                t.Rows.Add("main", null, tables[i], name, (int)Convert.ToInt64(c[0]) + 1, c[4], Convert.ToInt64(c[3]) != 0 ? "NO" : "YES", c[2],
                    Convert.ToInt64(c[5]) > 0, DBNull.Value, DBNull.Value);
              }
            }
          }
          return t;
        }
      case "Views":
        {
          var t = Table(entry.Name, Column("TABLE_CATALOG", typeof(string)), Column("TABLE_SCHEMA", typeof(string)), Column("TABLE_NAME", typeof(string)), Column("VIEW_DEFINITION", typeof(string)));
          if (!Scope())
            return t;
          var results = await QueryAsync(
              "SELECT name, sql FROM sqlite_schema WHERE type = 'view'; SELECT name, sql FROM sqlite_temp_schema WHERE type = 'view'", cancellationToken).ConfigureAwait(false);
          foreach (var row in Sorted(results[0].Concat(results[1]), 0))
          {
            if (Match(2, (string)row[0]))
              t.Rows.Add("main", null, row[0], row[1]);
          }
          return t;
        }
      case "Indexes":
        {
          var t = Table(entry.Name, Column("TABLE_CATALOG", typeof(string)), Column("TABLE_SCHEMA", typeof(string)), Column("TABLE_NAME", typeof(string)), Column("INDEX_NAME", typeof(string)),
              Column("UNIQUE", typeof(bool)), Column("ORIGIN", typeof(string)), Column("PARTIAL", typeof(bool)), Column("SQL", typeof(string)));
          if (!Scope())
            return t;
          var results = await QueryAsync(
              "PRAGMA table_list; SELECT name, sql FROM sqlite_schema WHERE type = 'index'; SELECT name, sql FROM sqlite_temp_schema WHERE type = 'index'",
              cancellationToken).ConfigureAwait(false);
          var sql = Objects(results[1], results[2]);
          var tables = Sorted(results[0].Where(r => (string)r[2] == "table"), 1).Select(r => (string)r[1]).Where(name => Match(2, name)).ToList();
          var lists = await QueryAsync(tables, "index_list", cancellationToken).ConfigureAwait(false);
          for (var i = 0; i < tables.Count; ++i)
          {
            foreach (var index in Sorted(lists[i], 1))
            {
              var name = (string)index[1];
              if (Match(3, name))
              {
                t.Rows.Add("main", null, tables[i], name, Convert.ToInt64(index[2]) != 0, index[3], Convert.ToInt64(index[4]) != 0,
                    sql.TryGetValue(name, out var o) ? o.Sql : null);
              }
            }
          }
          return t;
        }
      case "IndexColumns":
        {
          var t = Table(entry.Name, Column("TABLE_CATALOG", typeof(string)), Column("TABLE_SCHEMA", typeof(string)), Column("TABLE_NAME", typeof(string)), Column("INDEX_NAME", typeof(string)),
              Column("COLUMN_NAME", typeof(string)), Column("ORDINAL_POSITION", typeof(int)), Column("SORT_ORDER", typeof(string)), Column("COLLATION_NAME", typeof(string)));
          if (!Scope())
            return t;
          var results = await QueryAsync(
              "SELECT tbl_name, name FROM sqlite_schema WHERE type = 'index'; SELECT tbl_name, name FROM sqlite_temp_schema WHERE type = 'index'", cancellationToken).ConfigureAwait(false);
          var indexes = results[0].Concat(results[1])
              .Select(r => (Table: (string)r[0], Index: (string)r[1]))
              .Where(x => Match(2, x.Table) && Match(3, x.Index))
              .OrderBy(x => x.Table, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Index, StringComparer.OrdinalIgnoreCase)
              .ToList();
          var infos = await QueryAsync(indexes.Select(x => x.Index).ToList(), "index_info", cancellationToken).ConfigureAwait(false);
          for (var i = 0; i < indexes.Count; ++i)
          {
            foreach (var c in infos[i])
            {
              // An expression column has no name, as PRAGMA index_info reports it.
              var name = c[2] as string;
              if (R(4) == null || name != null && Match(4, name))
                t.Rows.Add("main", null, indexes[i].Table, indexes[i].Index, name, (int)Convert.ToInt64(c[0]) + 1, DBNull.Value, DBNull.Value);
            }
          }
          return t;
        }
      case "ForeignKeys":
        {
          var t = Table(entry.Name, Column("TABLE_CATALOG", typeof(string)), Column("TABLE_SCHEMA", typeof(string)), Column("TABLE_NAME", typeof(string)), Column("CONSTRAINT_NAME", typeof(string)),
              Column("COLUMN_NAME", typeof(string)), Column("ORDINAL_POSITION", typeof(int)), Column("REFERENCED_TABLE_NAME", typeof(string)), Column("REFERENCED_COLUMN_NAME", typeof(string)),
              Column("UPDATE_RULE", typeof(string)), Column("DELETE_RULE", typeof(string)), Column("DEFERRED", typeof(bool)));
          if (!Scope())
            return t;
          var tables = (await TablesAsync(cancellationToken).ConfigureAwait(false)).Where(name => Match(2, name)).ToList();
          var lists = await QueryAsync(tables, "foreign_key_list", cancellationToken).ConfigureAwait(false);
          for (var i = 0; i < tables.Count; ++i)
          {
            // In the order the table declares them: PRAGMA foreign_key_list numbers the last declared 0.
            foreach (var fk in lists[i].OrderByDescending(r => Convert.ToInt64(r[0])).ThenBy(r => Convert.ToInt64(r[1])))
              t.Rows.Add("main", null, tables[i], DBNull.Value, fk[3], (int)Convert.ToInt64(fk[1]) + 1, fk[2], fk[4], fk[5], fk[6], DBNull.Value);
          }
          return t;
        }
      default:
        {
          var t = Table(entry.Name, Column("TABLE_CATALOG", typeof(string)), Column("TABLE_SCHEMA", typeof(string)), Column("TABLE_NAME", typeof(string)), Column("TRIGGER_NAME", typeof(string)),
              Column("TIMING", typeof(string)), Column("EVENT", typeof(string)), Column("SQL", typeof(string)));
          if (!Scope())
            return t;
          var results = await QueryAsync(
              "SELECT name, tbl_name, sql FROM sqlite_schema WHERE type = 'trigger'; SELECT name, tbl_name, sql FROM sqlite_temp_schema WHERE type = 'trigger'",
              cancellationToken).ConfigureAwait(false);
          foreach (var row in Sorted(results[0].Concat(results[1]), 0))
          {
            if (Match(2, (string)row[1]) && Match(3, (string)row[0]))
              t.Rows.Add("main", null, row[1], row[0], DBNull.Value, DBNull.Value, row[2]);
          }
          return t;
        }
    }
  }

  /// <summary>The database's tables, TEMP ones included, ordered by name.</summary>
  async Task<List<string>> TablesAsync(CancellationToken cancellationToken)
  {
    var results = await QueryAsync("PRAGMA table_list", cancellationToken).ConfigureAwait(false);
    return Sorted(results[0].Where(r => (string)r[2] == "table"), 1).Select(r => (string)r[1]).ToList();
  }

  static IEnumerable<object[]> Sorted(IEnumerable<object[]> rows, int column) =>
      rows.OrderBy(r => (string)r[column], StringComparer.OrdinalIgnoreCase);

  /// <summary>The SQL of schema objects by name (name, sql rows), with whether they are TEMP.</summary>
  static Dictionary<string, (string Sql, bool Temporary)> Objects(List<object[]> stored, List<object[]> temporary)
  {
    var objects = new Dictionary<string, (string, bool)>(StringComparer.OrdinalIgnoreCase);
    foreach (var row in stored)
      objects[(string)row[0]] = (row[1] as string, false);
    foreach (var row in temporary)
      objects[(string)row[0]] = (row[1] as string, true);
    return objects;
  }

  /// <summary>A PRAGMA for each object, in one round trip; the rows of each.</summary>
  async Task<List<List<object[]>>> QueryAsync(List<string> names, string pragma, CancellationToken cancellationToken)
  {
    if (names.Count == 0)
      return [];
    var script = new StringBuilder();
    foreach (var name in names)
      script.Append("PRAGMA ").Append(pragma).Append("('").Append(name.Replace("'", "''", StringComparison.Ordinal)).Append("');");
    return await QueryAsync(script.ToString(), cancellationToken).ConfigureAwait(false);
  }

  /// <summary>The rows of each result set of a script.</summary>
  async Task<List<List<object[]>>> QueryAsync(string script, CancellationToken cancellationToken)
  {
    var results = new List<List<object[]>>();
    using var command = new ZoneTreeSqlClientCommand(script, this);
    await using var reader = (ZoneTreeSqlClientDataReader)await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
    do
    {
      var rows = new List<object[]>();
      while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
      {
        var values = new object[reader.FieldCount];
        reader.GetValues(values);
        rows.Add(values);
      }
      results.Add(rows);
    }
    while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));
    return results;
  }

  static DataTable Table(string name, params DataColumn[] columns)
  {
    var t = new DataTable(name) { Locale = System.Globalization.CultureInfo.InvariantCulture };
    t.Columns.AddRange(columns);
    return t;
  }

  /// <summary>A column of a schema table. Callers name the type with typeof, which the trimmer keeps.</summary>
  static DataColumn Column(string name,
      [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)] Type type) => new(name, type);
}

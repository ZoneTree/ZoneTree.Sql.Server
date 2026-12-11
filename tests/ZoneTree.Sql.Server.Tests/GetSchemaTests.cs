using System.Data;
using System.Data.Common;
using Dapper;
using ZoneTree.Sql.Client;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>ADO.NET schema collections, read with SQL from the server (ZoneTree.Sql's GetSchemaTests, through the server).</summary>
public sealed class GetSchemaTests : AdoNetTestBase
{
  const string Schema = """
      CREATE TABLE p (id INTEGER PRIMARY KEY, name TEXT NOT NULL COLLATE NOCASE DEFAULT 'x');
      CREATE TABLE c (id INTEGER PRIMARY KEY, pid INTEGER REFERENCES p (id) ON DELETE CASCADE, code TEXT UNIQUE);
      CREATE TABLE w (a INTEGER, b TEXT, PRIMARY KEY (a, b)) WITHOUT ROWID;
      CREATE UNIQUE INDEX p_name ON p (name DESC);
      CREATE INDEX c_expr ON c (pid + 1);
      CREATE VIEW v AS SELECT name FROM p;
      CREATE TRIGGER t1 AFTER INSERT ON c BEGIN SELECT 1; END
      """;

  /// <summary>What the server does not tell, by collection: DBNull here, and left out of the comparison.</summary>
  static readonly Dictionary<string, string[]> NotTold = new()
  {
    ["Columns"] = ["COLLATION_NAME", "GENERATED"],
    ["IndexColumns"] = ["SORT_ORDER", "COLLATION_NAME"],
    ["ForeignKeys"] = ["CONSTRAINT_NAME", "DEFERRED"],
    ["Triggers"] = ["TIMING", "EVENT"],
  };

  ZoneTreeSqlClientConnection OpenWithSchema()
  {
    var c = Open();
    c.Execute(Schema);
    return c;
  }

  static string Rows(DataTable t, params string[] columns) =>
      string.Join("\n", t.Rows.Cast<DataRow>().Select(r => string.Join("|", columns.Select(c => r[c] is DBNull ? "NULL" : Convert.ToString(r[c], System.Globalization.CultureInfo.InvariantCulture)))));

  [Test]
  public void Standard()
  {
    using var c = OpenWithSchema();
    var collections = c.GetSchema();
    Assert.That(Rows(collections, "CollectionName"), Does.Contain("Tables").And.Contain("IndexColumns").And.Contain("ForeignKeys"));
    Assert.That(c.GetSchema(DbMetaDataCollectionNames.DataSourceInformation).Rows[0][DbMetaDataColumnNames.DataSourceProductName], Is.EqualTo("ZoneTree.Sql"));
    Assert.That(c.GetSchema(DbMetaDataCollectionNames.DataSourceInformation).Rows[0][DbMetaDataColumnNames.DataSourceProductVersion], Is.EqualTo(c.ServerVersion));
    Assert.That(Rows(c.GetSchema("DataTypes"), "TypeName"), Does.Contain("INTEGER").And.Contain("TEXT"));
    Assert.That(Rows(c.GetSchema("Restrictions"), "CollectionName", "RestrictionName", "RestrictionNumber"), Does.Contain("Columns|Table|3"));
    Assert.That(() => c.GetSchema("Nope"), Throws.ArgumentException);
    Assert.That(() => c.GetSchema("Tables", ["a", "b", "c", "d", "e"]), Throws.ArgumentException);
    // The server does not tell its keywords.
    Assert.That(() => c.GetSchema("ReservedWords"), Throws.ArgumentException);
    // The standard collections need no connection; the database's do.
    using var closed = new ZoneTreeSqlClientConnection(ConnectionString);
    Assert.That(closed.GetSchema("DataTypes").Rows, Is.Not.Empty);
    Assert.That(() => closed.GetSchema("Tables"), Throws.InvalidOperationException);
  }

  [Test]
  public void Catalog()
  {
    using var c = OpenWithSchema();
    Assert.That(Rows(c.GetSchema("Tables"), "TABLE_NAME", "TABLE_TYPE", "WITHOUT_ROWID"), Is.EqualTo("c|BASE TABLE|False\np|BASE TABLE|False\nw|BASE TABLE|True\nv|VIEW|False"));
    Assert.That(Rows(c.GetSchema("Tables", [null, null, null, "VIEW"]), "TABLE_NAME"), Is.EqualTo("v"));
    Assert.That(Rows(c.GetSchema("Columns", [null, null, "p"]), "COLUMN_NAME", "ORDINAL_POSITION", "IS_NULLABLE", "DATA_TYPE", "PRIMARY_KEY", "COLUMN_DEFAULT"),
        Is.EqualTo("id|1|YES|INTEGER|True|NULL\nname|2|NO|TEXT|False|'x'"));
    Assert.That(Rows(c.GetSchema("Views"), "TABLE_NAME", "VIEW_DEFINITION"), Is.EqualTo("v|CREATE VIEW v AS SELECT name FROM p"));
    Assert.That(Rows(c.GetSchema("Indexes", ["main", null, "p"]), "INDEX_NAME", "UNIQUE", "ORIGIN"), Is.EqualTo("p_name|True|c"));
    Assert.That(Rows(c.GetSchema("IndexColumns", [null, null, null, "p_name"]), "INDEX_NAME", "COLUMN_NAME", "ORDINAL_POSITION"), Is.EqualTo("p_name|name|1"));
    Assert.That(Rows(c.GetSchema("IndexColumns", [null, null, "c", "c_expr"]), "INDEX_NAME", "COLUMN_NAME", "ORDINAL_POSITION"), Is.EqualTo("c_expr|NULL|1"));
    Assert.That(Rows(c.GetSchema("ForeignKeys"), "TABLE_NAME", "COLUMN_NAME", "REFERENCED_TABLE_NAME", "REFERENCED_COLUMN_NAME", "DELETE_RULE", "UPDATE_RULE"),
        Is.EqualTo("c|pid|p|id|CASCADE|NO ACTION"));
    Assert.That(Rows(c.GetSchema("Triggers"), "TRIGGER_NAME", "TABLE_NAME", "SQL"), Is.EqualTo("t1|c|CREATE TRIGGER t1 AFTER INSERT ON c BEGIN SELECT 1; END"));
    // Another catalog matches nothing.
    Assert.That(c.GetSchema("Tables", ["other"]).Rows, Is.Empty);
  }

  [Test]
  public async Task TheCollectionsAreTheEmbeddedConnections()
  {
    using var embedded = new ZoneTreeSqlConnection("Data Source=:memory:");
    embedded.Open();
    embedded.Execute(Schema);
    embedded.Execute("CREATE TEMP TABLE scratch (x INTEGER)");
    await using var c = OpenWithSchema();
    c.Execute("CREATE TEMP TABLE scratch (x INTEGER)");

    var names = Rows(c.GetSchema(), "CollectionName").Split('\n');
    Assert.That(names, Is.EquivalentTo(Rows(embedded.GetSchema(), "CollectionName").Split('\n').Where(n => n != "ReservedWords")));
    foreach (var name in names.Where(n => n != DbMetaDataCollectionNames.DataSourceInformation && n != DbMetaDataCollectionNames.MetaDataCollections))
    {
      var expected = embedded.GetSchema(name);
      var actual = await c.GetSchemaAsync(name);
      Assert.That(actual.TableName, Is.EqualTo(expected.TableName));
      var columns = expected.Columns.Cast<DataColumn>().Select(x => (x.ColumnName, x.DataType)).ToArray();
      Assert.That(actual.Columns.Cast<DataColumn>().Select(x => (x.ColumnName, x.DataType)), Is.EqualTo(columns), name);
      var told = columns.Select(x => x.ColumnName).Except(NotTold.GetValueOrDefault(name, [])).ToArray();
      Assert.That(Rows(actual, told), Is.EqualTo(Rows(expected, told)), name);
      foreach (var column in NotTold.GetValueOrDefault(name, []))
        Assert.That(actual.Rows.Cast<DataRow>().Select(r => r[column]), Is.All.EqualTo(DBNull.Value), $"{name}.{column}");
    }
  }
}

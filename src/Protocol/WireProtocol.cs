namespace ZoneTree.Sql.Protocol;

/// <summary>
/// The names and numbers of the ZoneTree.Sql wire protocol, version 3. docs/protocol.md describes the bytes.
/// </summary>
static class WireProtocol
{
  /// <summary>
  /// The newest protocol version this build speaks. hello settles a connection on the lower of the client's and the
  /// server's newest, which both must speak (docs/protocol.md, Compatibility).
  /// </summary>
  public const int Version = 3;

  /// <summary>The oldest protocol version this build speaks: a server answers every client from it to <see cref="Version"/>.</summary>
  public const int MinVersion = 3;

  /// <summary>The features this build understands, which hello offers: those both sides understand are used.</summary>
  public const WireFeatures Features = WireFeatures.None;

  /// <summary>A release as people read it: an informational version without the commit a build adds after '+'.</summary>
  public static string Release(string version)
  {
    var plus = version.IndexOf('+');
    return plus < 0 ? version : version[..plus];
  }

  /// <summary>The default TCP port: "ZONE" on a phone keypad; unassigned in IANA's registry.</summary>
  public const int DefaultPort = 9663;

  /// <summary>The PureGate.Socket service of SQL work, run by the general handlers.</summary>
  public const string Service = "sql";

  /// <summary>
  /// The PureGate.Socket service of control operations, run by a handler lane of their own so that they are
  /// served while SQL holds every general handler.
  /// </summary>
  public const string ControlService = "sqlctl";

  public const string Hello = "hello";
  public const string OpenSession = "session.open";
  public const string Execute = "execute";
  public const string ImportInserts = "insert.import";
  public const string InsertStream = "insert.stream";
  public const string CursorStream = "cursor.stream";
  public const string ValueStream = "value.stream";

  public const string CloseSession = "session.close";
  public const string CloseCursor = "cursor.close";

  // Administration, on the control service: only an administrator may run them.
  public const string AdminPrefix = "admin.";
  public const string ListDatabases = "admin.databases";
  public const string CreateDatabase = "admin.database.create";
  public const string DropDatabase = "admin.database.drop";
  public const string SetDatabaseState = "admin.database.state";
  public const string ListUsers = "admin.users";
  public const string SetUser = "admin.user.set";
  public const string RemoveUser = "admin.user.remove";
  public const string ListSessions = "admin.sessions";
  public const string KillSession = "admin.session.kill";
  public const string Drain = "admin.drain";
  public const string Backup = "admin.database.backup";

  /// <summary>The first-batch byte budget a server uses when a request leaves it to the server.</summary>
  public const int DefaultFirstBatchBytes = 256 * 1024;

  /// <summary>The byte budget of each batch of a cursor stream.</summary>
  public const int DefaultStreamBatchBytes = 256 * 1024;

  /// <summary>
  /// The length past which a TEXT or BLOB value of a result travels as a reference, read through
  /// <see cref="ValueStream"/>, when the server's options leave it.
  /// </summary>
  public const int DefaultLargeValueBytes = 1024 * 1024;

  /// <summary>
  /// The largest message either side accepts, PureGate.Socket's MaxDecompressedPayloadSizeBytes on both ends: an
  /// execute request with its parameters, or a response with its rows. Streams are not bound by it.
  /// </summary>
  public const int MaxMessageBytes = 128 * 1024 * 1024;

  /// <summary>
  /// The largest payload a request or response may have: <see cref="MaxMessageBytes"/> less room for
  /// PureGate.Socket's header. A sender checks it, since a receiver closes the connection on a larger message.
  /// </summary>
  public const int MaxPayloadBytes = MaxMessageBytes - 4096;

  /// <summary>
  /// The statements a session holds at most. The client keeps 256 numbers, more only for a while when every
  /// text holds a cursor; the server refuses a number past this many, so a session's statements stay bounded.
  /// </summary>
  public const int MaxSessionStatements = 4096;

  /// <summary>The longest timeout a request may give, in milliseconds: the longest a TimeSpan holds.</summary>
  public const ulong MaxTimeoutMs = long.MaxValue / TimeSpan.TicksPerMillisecond;
}

/// <summary>The first byte of every response.</summary>
enum WireStatus : byte
{
  Ok = 0,
  Error = 1,
}

/// <summary>Flags of an execute request.</summary>
[Flags]
enum ExecuteFlags
{
  None = 0,

  /// <summary>Run every statement in one transaction, run again on a conflict; a varint of attempts follows.</summary>
  Atomic = 1,

  /// <summary>Reset the session before the statements, as a pooled session is reset for its next user.</summary>
  Reset = 2,

  /// <summary>
  /// Run every statement to its end and send no rows, as ADO.NET's ExecuteNonQuery does: the changes of a statement
  /// whose rows nobody reads still count, and an error in a later row is still raised.
  /// </summary>
  Discard = 4,
}

/// <summary>The low bits of an execute item's head; the statement number fills the rest.</summary>
[Flags]
enum ItemFlags
{
  None = 0,

  /// <summary>The statement's SQL text follows: the number's first use in the session, or a new text for it.</summary>
  HasText = 1,

  /// <summary>The parameters' keys (names or indexes) follow: the first execution, or keys that changed.</summary>
  HasKeys = 2,

  /// <summary>A varint follows: the statement of a script to start at, continuing after a cursor.</summary>
  HasStart = 4,
}

/// <summary>The flags that open each statement result.</summary>
[Flags]
enum ResultFlags
{
  None = 0,

  /// <summary>The result columns follow: the statement's first result in the session, or columns that changed.</summary>
  HasColumns = 1,

  /// <summary>A batch of rows follows.</summary>
  HasRows = 2,

  /// <summary>Rows remain: the statement's cursor stays open, and the execution stopped after it.</summary>
  HasMore = 4,

  /// <summary>The statement is an INSERT, UPDATE or DELETE: its changes count.</summary>
  IsDml = 8,

  /// <summary>
  /// The statement failed: an error follows, then the session's changes and last rowid after the failure, and the
  /// execution stopped at it.
  /// </summary>
  Error = 16,

  /// <summary>The last statement of its item's text: the next result belongs to the next item.</summary>
  LastOfItem = 32,
}

/// <summary>The session state that closes an execute response.</summary>
[Flags]
enum SessionState : byte
{
  None = 0,
  InTransaction = 1,
}

/// <summary>
/// The kinds of message in a stream: a cursor stream's batches and end, a value stream's bytes, and errors. A cursor
/// stream's error, as its end, carries the session's changes, last rowid and state after it.
/// </summary>
enum StreamMessage : byte
{
  Batch = 1,
  End = 2,
  Error = 3,
  Bytes = 4,
}

/// <summary>
/// What a connection may use past its protocol version, as hello settles it: each side offers the bits it
/// understands and both use only those in common, so a release adds a capability with a bit and keeps working with
/// peers that lack it. Version 2 defines none; a bit a peer does not know is never used with it.
/// </summary>
[Flags]
enum WireFeatures : ulong
{
  None = 0,
}

/// <summary>Flags of a session open request.</summary>
[Flags]
enum SessionOpenFlags
{
  None = 0,
  ReadOnly = 1,
}

/// <summary>Flags of an admin.database.create request.</summary>
[Flags]
enum CreateDatabaseFlags
{
  None = 0,

  /// <summary>The database lives in one file instead of a directory.</summary>
  SingleFile = 1,
}

/// <summary>The state an admin.database.state request asks for, and that of a database in an admin.databases response.</summary>
[Flags]
enum DatabaseStateFlags : byte
{
  /// <summary>The server serves the database.</summary>
  None = 0,

  /// <summary>The database is closed, its files released, until it is set online.</summary>
  Offline = 1,
}

/// <summary>Flags of an admin.database.backup request: neither takes the database's own layout.</summary>
[Flags]
enum BackupFlags
{
  None = 0,

  /// <summary>The backup is one file.</summary>
  SingleFile = 1,

  /// <summary>The backup is a directory.</summary>
  Directory = 2,
}

/// <summary>Flags of an admin.user.set request.</summary>
[Flags]
enum SetUserFlags
{
  None = 0,

  /// <summary>The user administers the server and owns every database.</summary>
  Admin = 1,

  /// <summary>A SCRAM-SHA-256 credential follows; without it or <see cref="CertificateOnly"/>, the user keeps the credential it has.</summary>
  HasCredential = 2,

  /// <summary>The user has no password: it logs in with a client certificate that names it. No credential follows.</summary>
  CertificateOnly = 4,
}

/// <summary>The flags of a user in an admin.users response.</summary>
[Flags]
enum UserInfoFlags : byte
{
  None = 0,

  /// <summary>The user administers the server and owns every database.</summary>
  Admin = 1,

  /// <summary>The user has no password: it logs in with a client certificate that names it.</summary>
  CertificateOnly = 2,
}

/// <summary>The flags of a session in an admin.sessions response.</summary>
[Flags]
enum SessionInfoFlags : byte
{
  None = 0,
  InTransaction = 1,
  ReadOnly = 2,
  Running = 4,
}

/// <summary>A message that does not follow the protocol.</summary>
sealed class WireFormatException(string message) : Exception(message);

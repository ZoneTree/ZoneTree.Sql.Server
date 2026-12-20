# ZoneTree.Sql wire protocol, version 3

This is the protocol between ZoneTree.Sql.Server and its clients. It runs on
[PureGate.Socket](https://github.com/PureGate/PureGate.Socket), which frames, multiplexes, flow-controls and
authenticates the connection; this document describes only the payloads of its requests, streams and events.
The code is in `src/Protocol/`, compiled into both the server and the client.

## Compatibility

Protocol version 3 includes streaming imports, typed collection parameters, the session's state after a
failed statement and the state of each database. The client sends `insert.import` directly and reports any server error without retrying
individual statements.

The `hello` exchange selects a protocol version and any feature bits shared by both peers. Servers and clients
speak version 3 only, so each refuses a peer of another version. An unknown operation fails with
PureGate.Socket's `unsupported_operation`.

## Services

| Service | Operations | Run by |
| --- | --- | --- |
| `sql` | `hello`, `session.open`, `execute`, `insert.import`, and the streams `cursor.stream` and `value.stream` | The general handlers |
| `sql` | `insert.stream` | The client, on the connection that offered the upload |
| `sqlctl` | `session.close`, `cursor.close`, and the administration operations `admin.*` | A handler lane of their own, so they are served while SQL holds every general handler |

The client sets no deadline on its requests (`Timeout.InfiniteTimeSpan`): statement timeouts travel in the
`execute` request, cancellation is PureGate.Socket's cancel frame, and its heartbeat finds a dead connection. The
server sets no idle limit on its cursor streams, so a query may compute and a client may read at its own pace.

## Authentication

The connection's user authenticates in PureGate.Socket's handshake, before any request. With users, the server
runs SCRAM-SHA-256 (RFC 5802, RFC 7677) in its messages:

| Message | Fields |
| --- | --- |
| hello | `NodeId` the user, `Nonce` the client's nonce |
| challenge | `Nonce` the server's nonce, `Signature` `s=<salt, base64>,i=<iterations>` |
| proof | `Signature` the client's proof, base64 |
| ready | the completion's `Signature`: the server's signature, base64, sent only once the proof passed |

An unknown user gets a challenge of the same shape, with a salt derived from the name, and fails at the proof like a
wrong password. A client with a password refuses a server whose challenge is malformed or whose signature is wrong
or missing.

**Client certificates.** A TCP endpoint with TLS may require a client certificate (`TlsClientCertificateMode`
`VerifyCA` or `VerifyFull`): one its authorities sign, unexpired, for client authentication. Without one the TLS
handshake fails, and the client reports `Connection`. Under `VerifyFull`, once the proof passed and before ready,
the server checks that the certificate names the user: one of its DNS subject alternative names is the user's name,
or, when it has none, its subject's common name is, compared exactly; otherwise ready carries `unauthorized`, and the
client reports `Perm`.

**Certificate-only users** have no credential. Their challenge is an unknown user's; the client, which has no
password, sends a proof with an empty `Signature`, and ready carries no completion: TLS authenticated the server. The
server accepts that proof only on an endpoint under `VerifyFull`, where the certificate check follows it; anywhere
else, and for a user with a credential, an empty proof fails like a wrong password. A client with a password sends a
SCRAM proof, which a certificate-only user's login refuses.

**Failed logins back off** per user name, known or not. After a failed proof, the name's next proofs are checked
in turns, 250 ms apart after one failure, doubling to 2 s; attempts made at once take turns one after another, and
one whose turn is more than 3 s off fails at once, unchecked, like a wrong password. A proof that passes clears
the name; a name is forgotten 15 minutes after its last failure. Logins without a proof neither wait nor count.

**Peer logins.** With `UnixPeerLogins` on Linux or macOS, a client can send an empty proof on a Unix socket.
Before sending `ready`, the server resolves the connecting process's user ID to an operating system account
name. Linux supplies the credentials through `SO_PEERCRED` and macOS through `getpeereid`. The account
name must match the requested database user exactly, even when the client supplies a valid password.
An unavailable identity or a mismatch fails with `unauthorized`, which the client reports as `Perm`.

## Encoding

| Name | Encoding |
| --- | --- |
| `u8` | One byte |
| `int32`, `int64`, `double` | Little-endian, 4 or 8 bytes |
| `varint` | Unsigned LEB128: 7 bits per byte, least significant first, at most 10 bytes |
| `zigzag` | A signed integer as `(n << 1) ^ (n >> 63)`, then a varint |
| `string` | A varint of the UTF-8 byte length plus one, then the bytes; `0` is null |
| `bytes` | A varint length, then the bytes |
| `decimal` | 16 bytes: the four int32s of `decimal.GetBits` |
| `uuid` | 16 bytes, as `Guid.TryWriteBytes` writes them |

**Values** (parameters): a tag byte, the value's `SqlType` (`NULL` 0, `INTEGER` 1, `REAL` 2, `TEXT` 3, `BLOB` 4,
`BOOLEAN` 5, `DECIMAL` 6, `DATE` 7, `TIME` 8, `TIMESTAMP` 9, `UUID` 10), with bit `0x80` for a NULL of that
type. Then nothing for a NULL; an int64 for `INTEGER`, `BOOLEAN` (0 or 1), `DATE` (day number), `TIME` and
`TIMESTAMP` (ticks); a double for `REAL`; a decimal; a uuid; bytes for `TEXT` (UTF-8) and `BLOB`. JSON travels
as `TEXT`. A `DATE` is from 0 to 3,652,058 (`DateOnly.DayNumber`), a `TIME` from 0 to 863,999,999,999 (ticks of a
day), a `TIMESTAMP` from 0 to 3,155,378,975,999,999,999 (`DateTime.Ticks`), and a decimal's flags hold its sign and
a scale of at most 28; another value is malformed, and the request fails with `Protocol`.

### Collection parameters

The right side of `IN @ids` or `NOT IN ?1` uses one key and one value. A collection
is present even when empty. Omitting its binding or supplying a scalar fails with
`Mismatch`. Parenthesized `IN (?1)` still takes a scalar.

```text
tag:u8 bodyLength:int32 count:varint [nulls] elements
```

- Set bit `0x20` in the element type tag. Types 1 through 10 are valid.
  Set `0x80` when the null bitmap is present. No other flags are valid.
- `bodyLength` counts all bytes after the length through the end of the last element,
  including the count. The server skips this frame when it collects batch definitions.
- The bitmap has `ceil(count / 8)` bytes. Bit `i % 8` of byte `i / 8` marks element
  `i` as NULL, starting with the low bit. Leave unused high bits zero.
- Write exactly `count` elements in order with no per-element tags. Include a slot
  for each NULL, using zero or a zero-length byte string. A REAL NaN also means NULL.

| Element type | Encoding per slot |
| --- | --- |
| INTEGER, TIME, TIMESTAMP | `int64` |
| BOOLEAN | `u8` equal to 0 or 1 |
| DATE | `int32` day number |
| REAL | `double` |
| DECIMAL | `decimal` |
| UUID | `uuid` |
| TEXT, BLOB | `bytes` with a varint length, UTF-8 for TEXT |

For example, the empty INTEGER list is `21 01 00 00 00 00` in hex.
The usual request size limit applies. The decoded collection arrays and null
bitmaps in one item must also fit within `MaxPayloadBytes`. Count 8 bytes per
numeric, boolean or temporal slot and 16 bytes for DECIMAL, UUID and byte slices.
The server owns the decoded data until the statement or its cursor finishes.

### Errors

The error layout is `code:varint constraint:u8 message:string syntax:u8`, then, when `syntax` is 1,
`reason:string position:varint line:varint column:varint`. The code is `ZoneTreeSqlErrorCode`, the constraint
`ZoneTreeSqlConstraint`; a syntax error carries the message without its location (`reason`), so the client
rebuilds an identical `SqlSyntaxException`.

**Responses** start with a status byte: `0` ok, then the operation's fields; `1` error, then an error.

## Operations

### hello

Request: `version:varint applicationName:string features:varint`. Response: `version:varint serverVersion:string
engineVersion:string maxActiveSessions:varint features:varint`.

- `version`: the client sends the newest protocol version it speaks; the server answers with the one the
  connection speaks, the lower of the client's and its own. A server refuses a client whose newest version is
  older than the oldest it speaks, with `Protocol`; a client refuses an answer it cannot speak. A refusal of an
  older peer names the server's release and the side to upgrade.
- `features`: the client sends the bits it understands; the server answers with those it understands too, and
  the connection uses only those. Version 2 defines none, so both send `0`.
- A server reads a hello without its later fields (`applicationName`, `features`) as one that leaves them out,
  and skips any fields after those it knows; a client skips fields after `features`.
- The application name is what the administrator's session list shows.

### session.open

Request: `database:string flags:varint` (`1` read-only; a null database is the server's default). Response:
`session:varint`. Session ids are unique across the server, not per connection. A draining server refuses with
`Connection`.

### session.close (sqlctl)

Request: `session:varint`. The session's open transaction rolls back.

### Sessions the server ends

An administrator's kill, a dropped database, a removed user and a drain end sessions on the server. The session
stays known to its connection until its client closes it: its next request (`execute`, `insert.import`, `cursor.stream`) fails with
`Connection` and a message that says why ("The session was ended: an administrator ended it."), as for a lost
connection, so the client does not use the session again. A request running when the session ends is interrupted,
and its response is that error too: what its statements did may or may not stay.

### insert.import and insert.stream

The client sends `session:varint upload:varint` to `insert.import` in an open transaction. The server opens
`insert.stream` with `upload:varint` on the same connection. The client offers each upload id once. The server
receives only the SQL bytes and has no access to the client's file paths.

Each record is a nonempty UTF-8 line followed by LF. A line may span any number of transport frames.
The server assembles split lines before decoding and parsing them. It allows 30 seconds to open the stream
and 30 seconds of inactivity while waiting for more data. Flow control bounds read-ahead.

Each line must contain one `INSERT` without `RETURNING`. The session executes statements in order and stops at
the first SQL error. The normal response after the status byte is

```text
state:u8 changes:varint lastInsertRowid:zigzag completed:varint failed:u8 [error]
```

The state bit `1` indicates an open transaction. `completed` counts statements executed successfully before the
first failure. When `failed` is `1`, the error belongs to the next statement. The caller controls commit and
rollback. A transport or protocol failure leaves the completed count unknown. Stop the script and roll back
any remaining transaction before retrying.

### execute

Request:

```text
session:varint flags:varint [attempts:varint] timeoutMs:varint firstBatchBytes:varint itemCount:varint item*
flags  = 1 atomic (attempts follows) | 2 reset the session first | 4 discard: run each statement to its end, send no rows
item   = head:varint [sql:string] [start:varint] parameterCount:varint [key*] value*
head   = number << 3 | 1 text follows | 2 keys follow | 4 start follows
key    = index:varint (from 1), or 0 then name:string
```

- **Statements by number.** The client numbers each distinct text of a session from 1, and sends the text only
  with the number's first use. The server keeps a prepared statement per number. A text may hold several
  statements (a script); each runs in turn, and yields a result. A client may give a text more than one number:
  the server keeps one cursor per number, so an execution that starts while another execution of the same text
  holds its number's cursor open goes out under another number. A client keeps at most 256 numbers per session, as an embedded session caches as many statements: past them, it gives a new text the number of its least recently used text, which the server then replaces, and never a number whose cursor is open or that the same request already uses. A session holds at most 4,096 statements: a request that defines another number, or the number 0, fails with `Protocol`.
  A number is from 1 to 2,147,483,647, and the server holds only the numbers the client defined, whatever their values.
- **Parameter keys** say what each value binds to, by index or by name, the way ZoneTree.Sql's ADO.NET command
  binds a command's parameters to each statement of its text. They are sent with a number's first use and when
  they change. Otherwise only the values travel. Unbound scalars are NULL. Each collection needs a binding.
- **Definitions first.** The server applies every item's text and keys before it runs any item, so the client
  knows what the server holds even when the execution stops early. An item's keys apply again when it runs, so
  one request may repeat a statement with other keys.
- **`start`** continues a script after the statement whose cursor stopped the previous execution.
- **Discard** runs every statement to its end and sends no rows: the results carry only changes and the last
  rowid, so ADO.NET's `ExecuteNonQuery` and the native `ExecuteAsync` count every change of a statement whose rows
  nobody reads, and raise an error of any of its rows, as embedded.
- **Atomic** runs every statement in one transaction and runs the whole of it again when it conflicts, up to
  `attempts` times, on the server. Its results are all in the response. It is a transaction of its own, so in the
  session's open transaction (after a `BEGIN`) the request fails with `Misuse`, and the open transaction goes on.
- **`timeoutMs`** limits each step of each statement's work, as `ZoneTreeSqlStatement.Timeout`; 0 is none. It is at
  most 922,337,203,685,477, the longest `TimeSpan`; a longer one fails the request with `Protocol`.
- **`firstBatchBytes`** bounds the rows a result carries in the response; 0 leaves it to the server.

Response (after the status):

```text
resultCount:int32 result* state:u8
result = flags:u8 [columns] [batch] changes:varint lastInsertRowid:zigzag      (no Error flag)
       = flags:u8 error changes:varint lastInsertRowid:zigzag                 (Error flag)
flags  = 1 columns | 2 rows | 4 more rows | 8 INSERT/UPDATE/DELETE | 16 error | 32 last statement of its item
columns = count:varint (name:string type:u8 declaredType:string)*
state  = 1 in an explicit transaction
```

- **Columns** come with a statement's first result in the session, and again when a schema change alters them.
- **More rows**: the result's statement keeps its iteration open, positioned on its next row, and the execution
  stopped after it: the client reads the rest through `cursor.stream`, then sends the remaining items (with
  `start` for the rest of a script). Its `changes` then come with the stream's end. When the batch's last row
  holds references to large values, the statement stays on that row instead ([large values](#large-values)).
- **An error** stops the execution; in an atomic execution it is the only result, and nothing stays. Its
  `changes` and `lastInsertRowid` are the session's after the failure, as embedded ZoneTree.Sql reports them.
  After a failed INSERT, UPDATE or DELETE, `changes` counts the rows that a FAIL conflict kept, or is 0. A
  failed read leaves both as they were.

### Batches of rows

```text
batch  = rows:varint columns:varint column*
column = tag:u8 [length:varint] [nulls] data
```

- `tag` is the column's type in this batch, with `0x80` when some row is NULL. Type `NULL` means every row is
  NULL, and nothing follows. A `TEXT` or `BLOB` column has `0x40` when the batch's last row holds a reference
  to a large value; `length`, the value's length in bytes, follows the tag only then.
- `nulls` is `ceil(rows / 8)` bytes; bit `row % 8` of byte `row / 8` is set for a NULL row.
- `data` of a fixed-width type is `rows` values: 8 bytes for `INTEGER`, `REAL`, `TIME`, `TIMESTAMP`; 1 for
  `BOOLEAN`; 4 for `DATE`; 16 for `DECIMAL` and `UUID`. A NULL row's value is zeros.
- `data` of `TEXT` and `BLOB` is `rows` int32 end offsets, then the bytes. A reference's value is empty.

A column has one type in a batch; a row whose value has another type starts the next batch. A row with references
ends its batch. Clients read a batch in place: a value is a fixed offset from its column's start. A batch without
references has no `0x40` bit and no `length`, so it is the same bytes it was before references existed.

### cursor.stream

Request: `session:varint number:varint batchBytes:varint` (0 leaves it to the server). The stream is a sequence
of messages, each `kind:u8 length:int32 body`:

| Kind | Body |
| --- | --- |
| 1 batch | A batch |
| 2 end | `flags:u8 changes:varint lastInsertRowid:zigzag state:u8` (flag 8 for INSERT/UPDATE/DELETE) |
| 3 error | An error, then `changes:varint lastInsertRowid:zigzag state:u8` after the failure, as an execute error result and an end carry them |

The server produces a batch only when PureGate.Socket's flow control lets it send more, so the client's reading
paces the statement. Disposing the stream stops the producer.

A batch with references is the stream's last message: the stream ends after it, without an end, and the cursor
stays on the batch's last row. The client opens `cursor.stream` again for the rows after it; the server first
steps past the row it holds, and the stream may then hold only the end. (A producer runs ahead of its consumer by
up to the stream's window, so a stream that went on would move the cursor off the row while the client reads it.)

### Large values

A `TEXT` or `BLOB` value longer than the server's `LargeValueBytes` (1 MiB by default) does not travel with its
row: ZoneTree.Sql allows values up to 1,000,000,000 bytes, more than a message may hold, and an application that
wants part of a value should not receive all of it. The server reads a value's length before the value
(`ZoneTreeSqlStatement.GetLength`, which leaves a value stored out of row unread), and a row with a value past
the limit goes into the batch with a reference in its place, as the batch's last row:

- The batch ends with the row, whether or not rows came before it, and the statement stays positioned on it:
  the result has more rows, or the cursor stream ends there.
- The client reads the values through `value.stream` while the cursor stays on the row. Moving on, through
  `cursor.stream`, `cursor.close` or the next request with the statement, ends that.
- Rows without large values cost the server one length check per `TEXT` and `BLOB` value, and the batch's
  bytes do not change.
- An atomic execution sends every value with its row: its rows must be read inside its transaction, which ends
  with the response. Its results must therefore fit a response ([limits](#limits)).

### value.stream

Request: `session:varint number:varint column:varint offset:varint count:varint`: the bytes of a large value of
the row statement `number`'s cursor stays on, from byte `offset`, `count` of them, or to the value's end when
`count` is 0; none past the value's end. A TEXT value's bytes are its UTF-8. The stream is a sequence of
messages, each `kind:u8 length:int32 body`:

| Kind | Body |
| --- | --- |
| 4 bytes | The value's next bytes |
| 3 error | An error; the stream ends |

The stream ends after the last byte asked for. Each message is read with `ZoneTreeSqlStatement.ReadBytes`,
which reads a value stored out of row only in the chunks it needs, and in order with the session's other work;
PureGate.Socket's flow control paces the reads. The stream fails with `Misuse` when the statement's cursor no
longer stays on a row it sent, or stays on another row than the one the stream's first read found.

The client reads a value whole, once per row, for the getters that return it whole (`GetValue`, `GetString`,
`GetBlob`, `GetUtf8`, and the conversions), into one array of its length, as the embedded API reads a value
stored out of row. `GetLength`, `IsNull` and ADO.NET's `GetBytes` with no buffer read nothing from the server.
`ReadBytes` and ADO.NET's `GetBytes`, `GetChars`, `GetStream` and `GetTextReader` read only the part they ask
for: a read opens a stream for its own bytes, and a read that goes on where the last one ended goes on in a
stream to the value's end, so sequential reads take two round trips. `GetChars` decodes blocks of the UTF-8 as
it goes, as the embedded reader does; its length (no buffer) reads the whole value. When the reader leaves the
row (the next row, the next result, or closing), a `GetStream` or `GetTextReader` stream still open gets the whole
value first, while the server still holds the row, and reads on from memory, as an embedded reader's stream does;
if that read fails, the stream reports why when read, and a failure while closing does not stop the close. Other
reads of a value it did not read whole fail with `Misuse` once the reader left the row.

### cursor.close (sqlctl)

Request: `session:varint number:varint`. Ends the statement's open iteration, and the snapshot it held.

## Administration (sqlctl)

Operations on the control service whose names start with `admin.`. Only an administrator may run them: a user
whose `IsAdmin` is set, asked of the user store at each operation; with no users configured every connection is
trusted, as for sessions. Anyone else gets `Auth`. Databases and users are the host's to create and keep
(`IZoneTreeSqlServerAdministration`); without one, those operations fail with `Error`. Sessions, kill and drain are
the server's own. Responses start with the status byte; the fields below follow an `ok`.

| Operation | Request | Response |
| --- | --- | --- |
| `admin.databases` | nothing | `count:varint (name:string sessions:varint state:u8)*` (`1` offline, `0` online), by name |
| `admin.database.create` | `name:string flags:varint` (`1` one file instead of a directory) | nothing |
| `admin.database.drop` | `name:string` | nothing |
| `admin.database.state` | `name:string flags:varint` (`1` offline, `0` online) | nothing |
| `admin.database.backup` | `name:string backup:string flags:varint` (`1` one file, `2` a directory, `0` the database's layout) | `location:string` |
| `admin.users` | nothing | `count:varint user*`, by name |
| `admin.user.set` | `name:string flags:varint [credential] roleCount:varint role*` | nothing |
| `admin.user.remove` | `name:string` | nothing |
| `admin.sessions` | nothing | `count:varint session*`, by id |
| `admin.session.kill` | `session:varint` | nothing |
| `admin.drain` | `timeoutMs:varint` (`0` the server's default, at most 922,337,203,685,477) | `interrupted:varint` |

```text
user       = name:string userFlags:u8 roleCount:varint role*
userFlags  = 1 administrator | 2 certificate-only
role       = database:string role:u8              (1 read, 2 write, 3 owner; database "*" is every database)
flags      = 1 administrator | 2 a credential follows | 4 certificate-only (no credential follows; not with 2)
credential = salt:bytes iterations:varint storedKey:bytes serverKey:bytes
session    = id:varint user:string database:string application:string client:string flags:u8
             ageMs:varint transactionMs:varint statement:string statementMs:varint cursors:varint
flags      = 1 in an explicit transaction | 2 read-only | 4 running a request
```

- **Names.** A database name is letters, digits, `_`, `-` and `.`, at most 128 characters, not starting with `.`
  or `-`, compared without regard to case; the host may use it in a path. A user name is 1 to 128 characters,
  none a control character, compared exactly.
- **Credentials.** The client derives the SCRAM-SHA-256 credential from the password (a new random salt, 4096
  iterations or more, `StoredKey` and `ServerKey` of 32 bytes each, as RFC 5802), so the password never travels.
  Without a credential or flag 4 the user must exist and keeps its own, or its lack of one: roles and the
  administrator flag change alone. `admin.users` never sends keys.
- **Certificate-only users** (flag 4) have no password and log in with a client certificate that names them
  ([authentication](#authentication)). A server whose `TlsClientCertificateMode` is not `VerifyFull` refuses to make
  one with `Error`: it could log in nowhere.
- **Create** fails with `Error` when a database of the name exists. The server serves the new database once the
  host created it.
- **Drop** stops serving the database, ends its sessions (their transactions roll back), then asks the host to
  close and delete it. An unknown name fails with `CantOpen`; a database with a backup running fails with `Busy`.
- **State** with flag 1 takes a database offline: the server stops serving it, ends its sessions (their
  transactions roll back), then asks the host to close it and keep it closed. Without the flag the host opens it
  again. A database already in the state asked for is no error. Opening a session on an offline database fails with
  `CantOpen`, for administrators too; a drop deletes it, and a role on it can be set. A database with a backup
  running fails with `Busy`. A host that keeps no databases offline refuses with `Error` before any session ends,
  and a database its host fails to close is served again.
- **Backup** copies a database while the server goes on serving it (ZoneTree.Sql's online backup): the copy holds
  the database at one commit and opens as any database. The host places it, by `backup`, a name with a
  database name's rules, or by a name of its own when `backup` is null, and answers where it is (ztsqld:
  `backups/` under its data root). Other administration operations run meanwhile. Cancelling the request, or the
  connection closing, stops the backup, which then leaves nothing behind. A host that keeps no backups refuses
  with `Error`.
- **Remove** ends the user's sessions; its connections stay and can open no session.
- **Sessions** are a moment's view, read while requests run. `client` is the client's address, `host:port` over
  TCP, and null over a Unix socket, where a connecting socket has none; `transactionMs` is 0 outside a
  transaction; `statement` is the SQL text of the running request (null when idle), with the `PASSWORD` strings of
  `CREATE USER` and `ALTER USER` masked, and `statementMs` how long that request has run; `cursors` the results whose
  rows the client has not read to the end.
- **Kill** ends a session, interrupting its running statement ([sessions the server ends](#sessions-the-server-ends)).
  An unknown id fails with `Error`.
- **Drain** stops opening sessions; a session ends as soon as nothing of it runs and it holds no transaction or
  cursor, so running statements, transactions and cursors finish; at the timeout the rest are interrupted and
  roll back. The response comes when the drain is complete, with the number of sessions interrupted. A host such
  as ztsqld then closes its databases and exits, so the server may close the connection right after the
  response, or before it goes out: a client treats the connection closing during a drain as its completion. A
  second drain waits for the first.
- **Later:** a backup is a stream operation of this service (`admin.backup`), served on the same lane.

## Sessions and order

A session runs one request at a time: the client sends its next `execute` or `insert.import` only after the previous response.
`cursor.stream` and `value.stream` reads and `cursor.close` may come between, and the server orders them with the
session's requests.

## Limits

| Limit | Value | When it is reached |
| --- | --- | --- |
| A message: an `execute` request with its parameters, or its response | 128 MiB (`MaxMessageBytes`), PureGate.Socket's `MaxDecompressedPayloadSizeBytes`, set on both ends | A receiver closes the connection on a larger message. So the client checks a request before it sends it, and the server an atomic execution's response, against 128 MiB less 4 KiB for PureGate.Socket's header; another response holds about `firstBatchBytes` of rows and one row more, whose values are at most `LargeValueBytes` each |
| A parameter | What fits the request: parameters travel inline | The client refuses the request with `TooBig` before it is sent; the session goes on |
| A value in a result | 1,000,000,000 bytes, ZoneTree.Sql's | Past `LargeValueBytes` it travels as a reference; streams have no message limit |
| An atomic execution's results | What fits the response: every value travels inline | `TooBig`, and the transaction rolls back; a value too large for it is refused before it is read |
| A connection's memory | 256 MiB, PureGate.Socket's `MaxConnectionMemoryBytes` | Requests are refused with `Busy` while it is held |

The server keeps the message limit at PureGate.Socket's default instead of raising it to ZoneTree.Sql's largest
value: a request is held whole in the connection's memory while it runs, and the server copies its values once
more when it reads them, so a parameter of a gigabyte would take gigabytes of the server's memory per connection.
Parameters past the limit need a stream of their own, from the client to the server.

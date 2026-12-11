# ZoneTree.Sql wire protocol, version 1

This is the protocol between ZoneTree.Sql.Server and its clients. It runs on
[PureGate.Socket](https://github.com/PureGate/PureGate.Socket), which frames, multiplexes, flow-controls and
authenticates the connection; this document describes only the payloads of its requests, streams and events.
The code is in `src/Protocol/`, compiled into both the server and the client.

## Services

| Service | Operations | Run by |
| --- | --- | --- |
| `sql` | `hello`, `session.open`, `execute`, and the stream `cursor.stream` | The general handlers |
| `sqlctl` | `session.close`, `cursor.close` | A handler lane of their own, so they are served while SQL holds every general handler |

The client sets no deadline on its requests (`Timeout.InfiniteTimeSpan`): statement timeouts travel in the
`execute` request, cancellation is PureGate.Socket's cancel frame, and its heartbeat finds a dead connection. The
server sets no idle limit on its cursor streams, so a query may compute and a client may read at its own pace.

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
as `TEXT`.

**Errors**: `code:varint constraint:u8 message:string syntax:u8`, then, when `syntax` is 1,
`reason:string position:varint line:varint column:varint`. The code is `ZoneTreeSqlErrorCode`, the constraint
`ZoneTreeSqlConstraint`; a syntax error carries the message without its location (`reason`), so the client
rebuilds an identical `SqlSyntaxException`.

**Responses** start with a status byte: `0` ok, then the operation's fields; `1` error, then an error.

## Operations

### hello

Request: `version:varint applicationName:string`. Response: `version:varint serverVersion:string
engineVersion:string maxActiveSessions:varint`. A server refuses another protocol version with `Protocol`.

### session.open

Request: `database:string flags:varint` (`1` read-only; a null database is the server's default). Response:
`session:varint`. Session ids are unique across the server, not per connection.

### session.close (sqlctl)

Request: `session:varint`. The session's open transaction rolls back.

### execute

Request:

```text
session:varint flags:varint [attempts:varint] timeoutMs:varint firstBatchBytes:varint itemCount:varint item*
flags  = 1 atomic (attempts follows) | 2 reset the session first
item   = head:varint [sql:string] [start:varint] parameterCount:varint [key*] value*
head   = number << 3 | 1 text follows | 2 keys follow | 4 start follows
key    = index:varint (from 1), or 0 then name:string
```

- **Statements by number.** The client numbers each distinct text of a session from 1, and sends the text only
  with the number's first use. The server keeps a prepared statement per number. A text may hold several
  statements (a script); each runs in turn, and yields a result. A client may give a text more than one number:
  the server keeps one cursor per number, so an execution that starts while another execution of the same text
  holds its number's cursor open goes out under another number. A client keeps at most 256 numbers per session, as an embedded session caches as many statements: past them, it gives a new text the number of its least recently used text, which the server then replaces, and never a number whose cursor is open or that the same request already uses.
- **Parameter keys** say what each value binds to, by index or by name, the way ZoneTree.Sql's ADO.NET command
  binds a command's parameters to each statement of its text. They are sent with a number's first use and when
  they change; otherwise only the values. Parameters a statement has and the keys do not reach are NULL.
- **Definitions first.** The server applies every item's text and keys before it runs any item, so the client
  knows what the server holds even when the execution stops early. An item's keys apply again when it runs, so
  one request may repeat a statement with other keys.
- **`start`** continues a script after the statement whose cursor stopped the previous execution.
- **Atomic** runs every statement in one transaction and runs the whole of it again when it conflicts, up to
  `attempts` times, on the server. Its results are all in the response.
- **`timeoutMs`** limits each step of each statement's work, as `ZoneTreeSqlStatement.Timeout`; 0 is none.
- **`firstBatchBytes`** bounds the rows a result carries in the response; 0 leaves it to the server.

Response (after the status):

```text
resultCount:int32 result* state:u8
result = flags:u8 [columns] [batch] changes:varint lastInsertRowid:zigzag      (no Error flag)
       = flags:u8 error                                                       (Error flag)
flags  = 1 columns | 2 rows | 4 more rows | 8 INSERT/UPDATE/DELETE | 16 error | 32 last statement of its item
columns = count:varint (name:string type:u8 declaredType:string)*
state  = 1 in an explicit transaction
```

- **Columns** come with a statement's first result in the session, and again when a schema change alters them.
- **More rows**: the result's statement keeps its iteration open, positioned on its next row, and the execution
  stopped after it: the client reads the rest through `cursor.stream`, then sends the remaining items (with
  `start` for the rest of a script). Its `changes` then come with the stream's end.
- **An error** stops the execution; in an atomic execution it is the only result, and nothing stays.

### Batches of rows

```text
batch  = rows:varint columns:varint column*
column = tag:u8 [nulls] data
```

- `tag` is the column's type in this batch, with `0x80` when some row is NULL. Type `NULL` means every row is
  NULL, and nothing follows.
- `nulls` is `ceil(rows / 8)` bytes; bit `row % 8` of byte `row / 8` is set for a NULL row.
- `data` of a fixed-width type is `rows` values: 8 bytes for `INTEGER`, `REAL`, `TIME`, `TIMESTAMP`; 1 for
  `BOOLEAN`; 4 for `DATE`; 16 for `DECIMAL` and `UUID`. A NULL row's value is zeros.
- `data` of `TEXT` and `BLOB` is `rows` int32 end offsets, then the bytes.

A column has one type in a batch; a row whose value has another type starts the next batch. Clients read a batch
in place: a value is a fixed offset from its column's start.

### cursor.stream

Request: `session:varint number:varint batchBytes:varint` (0 leaves it to the server). The stream is a sequence
of messages, each `kind:u8 length:int32 body`:

| Kind | Body |
| --- | --- |
| 1 batch | A batch |
| 2 end | `flags:u8 changes:varint lastInsertRowid:zigzag state:u8` (flag 8 for INSERT/UPDATE/DELETE) |
| 3 error | An error |

The server produces a batch only when the client has taken the previous one, so the client's reading paces the
statement. Disposing the stream stops the producer.

### cursor.close (sqlctl)

Request: `session:varint number:varint`. Ends the statement's open iteration, and the snapshot it held.

## Sessions and order

A session runs one request at a time: the client sends its next `execute` only after the previous response.
`cursor.stream` reads and `cursor.close` may come between, and the server orders them with the session's
requests.

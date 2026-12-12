using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Server.Fuzz;

enum FrameKind
{
  Hello,
  Open,
  Execute,
  CloseSession,
  CloseCursor,
  CursorStream,
  ValueStream,
  Admin,
  Unknown,
}

/// <summary>One request or stream the fuzzing client sends, and what it meant to send.</summary>
sealed class Frame
{
  public FrameKind Kind;
  public string Service;
  public string Operation;
  public byte[] Payload;
  public bool Stream;
  /// <summary>Goes to the worker's administrator connection.</summary>
  public bool Admin;
  /// <summary>Built valid; a mutated frame's model effects are unknown.</summary>
  public bool Valid;
  public SessionModel Session;
  public List<Item> Items;
  public ExecuteFlags Flags;
  public int Number;
  public ulong ValueCount;
  /// <summary>A stream's bytes to read before the reader stops; 0 reads it to its end.</summary>
  public int ReadLimit;
  /// <summary>The size of each read of a stream.</summary>
  public int ReadChunk;
  /// <summary>In a replay, the session a session.open made in the trace.</summary>
  public long Recorded;

  public override string ToString() => $"{(Stream ? "stream " : "")}{Service}.{Operation}{(Valid ? "" : " (mutated)")} {Payload.Length} bytes";
}

/// <summary>What the fuzzing client believes of one of its sessions, from the responses it got.</summary>
sealed class SessionModel(long id)
{
  public long Id = id;
  public bool Ended;
  public bool InTransaction;
  public int MaxNumber;
  public readonly Dictionary<int, SqlText> Texts = [];
  public readonly Dictionary<int, int> KeyCounts = [];
  public readonly Dictionary<int, CursorModel> Cursors = [];
  /// <summary>A script whose cursor stopped it: its number and the statement to start at once the cursor is read.</summary>
  public (int Number, int Start)? Continuation;
}

sealed class CursorModel
{
  public bool Held;
  public List<int> Columns = [];
  /// <summary>The statement of the script after the cursor's, or -1 when the cursor's statement was its item's last.</summary>
  public int Next = -1;
}

/// <summary>
/// A fuzzing client: makes the frames of one worker, valid ones that drive the server's state (sessions, statement
/// numbers, cursors, held rows, transactions) and mutated ones on the same sessions, and follows the responses so that
/// its next valid frames are valid for the state the server is in.
/// </summary>
sealed class FuzzClient(Rng rng, SqlCorpus sql)
{
  readonly List<SessionModel> sessions = [];

  public IReadOnlyList<SessionModel> Sessions => sessions;

  /// <summary>Valid opens that failed in a row: the connection's user lost its access, when an administrator removed it.</summary>
  public int FailedOpens;

  static readonly (string Service, string Operation, bool Stream)[] Operations =
  [
    (WireProtocol.Service, WireProtocol.Hello, false),
    (WireProtocol.Service, WireProtocol.OpenSession, false),
    (WireProtocol.Service, WireProtocol.Execute, false),
    (WireProtocol.Service, WireProtocol.Execute, false),
    (WireProtocol.Service, WireProtocol.Execute, false),
    (WireProtocol.ControlService, WireProtocol.CloseSession, false),
    (WireProtocol.ControlService, WireProtocol.CloseCursor, false),
    (WireProtocol.Service, WireProtocol.CursorStream, true),
    (WireProtocol.Service, WireProtocol.ValueStream, true),
    (WireProtocol.ControlService, WireProtocol.CreateDatabase, false),
    (WireProtocol.ControlService, WireProtocol.SetUser, false),
    (WireProtocol.ControlService, WireProtocol.KillSession, false),
    (WireProtocol.ControlService, WireProtocol.Backup, false),
  ];

  static readonly (string Service, string Operation)[] Unknown =
  [
    (WireProtocol.Service, "nope"), (WireProtocol.ControlService, "nope"), ("x", WireProtocol.Execute), ("", ""),
    (WireProtocol.Service, "EXECUTE"), (WireProtocol.Service, WireProtocol.Execute + " "), (WireProtocol.Service, WireProtocol.CloseSession),
    (WireProtocol.ControlService, WireProtocol.Execute), (WireProtocol.Service, WireProtocol.CursorStream), (WireProtocol.ControlService, "admin.database.create.x"),
  ];

  /// <summary>The next frame.</summary>
  public Frame Next()
  {
    var ended = sessions.Find(s => s.Ended);
    if (ended != null && rng.Chance(80))
      return CloseSession(ended, valid: true);
    if (sessions.Count == 0 && rng.Chance(60) || sessions.Count < 6 && rng.Chance(3))
      return Open(valid: rng.Chance(90));
    // Without a session of its own, the client sends its frames to one it does not have.
    var session = sessions.Count > 0 ? rng.Pick(sessions) : new SessionModel((long)rng.Interesting());
    if (session.Cursors.Count > 0 && rng.Chance(55))
      return CursorFollowUp(session);
    // A client ends the transactions it begins; one left open holds the locks it took.
    if (session.InTransaction && rng.Chance(25))
      return EndTransaction(session);
    var pick = rng.Next(100);
    if (pick < 34)
      return Execute(session, valid: true);
    if (pick < 56)
      return Execute(session, valid: false);
    if (pick < 64)
      return RandomBytes(session);
    if (pick < 68)
      return Open(valid: rng.Chance(50));
    if (pick < 71)
      return CloseSession(session, valid: rng.Chance(70));
    if (pick < 74)
      return CloseCursor(session, (ulong)rng.Range(0, session.MaxNumber + 2), valid: rng.Chance(70));
    if (pick < 78)
      return CursorStream(session, (ulong)rng.Range(0, session.MaxNumber + 2), valid: rng.Chance(50));
    if (pick < 81)
      return ValueStream(session, (ulong)rng.Range(0, session.MaxNumber + 2), [rng.Next(4)], valid: rng.Chance(50));
    if (pick < 83)
      return Hello();
    if (pick < 98)
      return Admin(session);
    return UnknownOperation();
  }

  /// <summary>A frame that may run at the same time as <paramref name="first"/>, on its session.</summary>
  public Frame Beside(Frame first)
  {
    var session = first.Session ?? (sessions.Count > 0 ? rng.Pick(sessions) : null);
    if (session == null)
      return Hello();
    return rng.Next(7) switch
    {
      0 => CloseSession(session, valid: true),
      1 => CloseCursor(session, (ulong)rng.Range(1, session.MaxNumber + 1), valid: true),
      2 => CursorStream(session, (ulong)rng.Range(1, session.MaxNumber + 1), valid: true),
      3 => ValueStream(session, (ulong)rng.Range(1, session.MaxNumber + 1), [0, 1, 2], valid: true),
      4 => AdminFrame(WireProtocol.KillSession, session.Id, valid: true),
      5 => AdminFrame(WireProtocol.ListSessions, session.Id, valid: true),
      _ => Execute(session, valid: true),
    };
  }

  Frame Make(FrameKind kind, string service, string operation, Message message, bool valid, SessionModel session = null, bool stream = false)
  {
    byte[] payload;
    if (valid)
      payload = message.Encode();
    else
    {
      if (rng.Chance(75))
        message.Mutate(rng, s => sql.Mutate(rng, s));
      payload = message.Encode();
      if (rng.Chance(40) || message.Fields.Count == 0)
        payload = Message.MutateBytes(rng, payload);
    }
    return new Frame
    {
      Kind = kind,
      Service = service,
      Operation = operation,
      Payload = payload,
      Stream = stream,
      Valid = valid,
      Session = session,
      ReadChunk = rng.Chance(85) ? 64 * 1024 : 1 + rng.Size(64),
      ReadLimit = rng.Chance(80) ? 0 : 1 + rng.Size(64 * 1024),
    };
  }

  Frame Hello()
  {
    var valid = rng.Chance(70);
    var version = rng.Chance(80) ? (ulong)WireProtocol.Version : rng.Interesting();
    ulong? features = rng.Next(5) switch { < 3 => (ulong)WireProtocol.Features, 3 => null, _ => rng.Interesting() };
    return Make(FrameKind.Hello, WireProtocol.Service, WireProtocol.Hello, Requests.Hello(version, rng.Chance(50) ? "fuzz" : null, features), valid);
  }

  Frame Open(bool valid)
  {
    var database = rng.Next(10) switch
    {
      < 6 => "main",
      6 => null,
      7 => "MAIN",
      _ => rng.Pick(Requests.Databases),
    };
    var flags = rng.Chance(80) ? 0UL : rng.Chance(80) ? 1UL : rng.Interesting();
    return Make(FrameKind.Open, WireProtocol.Service, WireProtocol.OpenSession, Requests.OpenSession(database, flags), valid);
  }

  Frame CloseSession(SessionModel session, bool valid)
  {
    var frame = Make(FrameKind.CloseSession, WireProtocol.ControlService, WireProtocol.CloseSession, Requests.Session(session.Id), valid, session);
    // The client forgets a session it closes, whatever the server answers.
    if (valid)
      sessions.Remove(session);
    return frame;
  }

  Frame CloseCursor(SessionModel session, ulong number, bool valid)
  {
    var frame = Make(FrameKind.CloseCursor, WireProtocol.ControlService, WireProtocol.CloseCursor, Requests.CloseCursor(session.Id, number), valid, session);
    frame.Number = (int)Math.Min(number, int.MaxValue);
    return frame;
  }

  Frame CursorStream(SessionModel session, ulong number, bool valid)
  {
    var batchBytes = rng.Next(4) switch
    {
      0 => 0UL,
      1 => (ulong)(1 + rng.Size(64)),
      2 => (ulong)rng.Range(256, 16384),
      _ => valid ? 1UL << 20 : rng.Interesting(),
    };
    var frame = Make(FrameKind.CursorStream, WireProtocol.Service, WireProtocol.CursorStream, Requests.CursorStream(session.Id, number, batchBytes), valid, session, stream: true);
    frame.Number = (int)Math.Min(number, int.MaxValue);
    return frame;
  }

  Frame ValueStream(SessionModel session, ulong number, List<int> columns, bool valid)
  {
    var column = columns.Count > 0 ? (ulong)rng.Pick(columns.ToArray()) : 0;
    var offset = rng.Next(4) switch { 0 => 0UL, 1 => (ulong)rng.Size(4096), 2 => (ulong)rng.Range(0, 64), _ => rng.Interesting() };
    var count = rng.Next(4) switch { 0 => 0UL, 1 => (ulong)(1 + rng.Size(4096)), 2 => 1UL, _ => rng.Interesting() };
    var frame = Make(FrameKind.ValueStream, WireProtocol.Service, WireProtocol.ValueStream, Requests.ValueStream(session.Id, number, column, offset, count), valid, session, stream: true);
    frame.Number = (int)Math.Min(number, int.MaxValue);
    frame.ValueCount = count;
    return frame;
  }

  /// <summary>What a client does with a cursor it left open: reads it, reads a large value of its row, or closes it.</summary>
  Frame CursorFollowUp(SessionModel session)
  {
    var (number, cursor) = rng.Pick(session.Cursors.ToArray());
    var pick = rng.Next(100);
    if (cursor.Held && pick < 45)
      return ValueStream(session, (ulong)number, cursor.Columns, valid: rng.Chance(90));
    if (pick < 88)
      return CursorStream(session, (ulong)number, valid: rng.Chance(90));
    if (pick < 95)
      return CloseCursor(session, (ulong)number, valid: true);
    // The next request with the statement ends its cursor.
    return Execute(session, valid: true);
  }

  Frame RandomBytes(SessionModel session)
  {
    var (service, operation, stream) = rng.Pick(Operations);
    var payload = new List<byte>();
    if (rng.Chance(50))
    {
      // Past the session id, which most requests start with, to the fields behind it.
      var id = (ulong)session.Id;
      while (id >= 0x80)
      {
        payload.Add((byte)(id | 0x80));
        id >>= 7;
      }
      payload.Add((byte)id);
    }
    payload.AddRange(rng.Bytes(rng.Size(256)));
    var kind = operation switch
    {
      WireProtocol.Hello => FrameKind.Hello,
      WireProtocol.OpenSession => FrameKind.Open,
      WireProtocol.Execute => FrameKind.Execute,
      WireProtocol.CloseSession => FrameKind.CloseSession,
      WireProtocol.CloseCursor => FrameKind.CloseCursor,
      WireProtocol.CursorStream => FrameKind.CursorStream,
      WireProtocol.ValueStream => FrameKind.ValueStream,
      _ => FrameKind.Admin,
    };
    return new Frame
    {
      Kind = kind,
      Service = service,
      Operation = operation,
      Payload = [.. payload],
      Stream = stream,
      Admin = kind == FrameKind.Admin && rng.Chance(80),
      Session = session,
      ReadChunk = 64 * 1024,
    };
  }

  Frame UnknownOperation()
  {
    var (service, operation) = rng.Chance(80) ? rng.Pick(Unknown) : ("sql", new string((char)rng.Range(32, 127), 1 + rng.Size(200)));
    return new Frame
    {
      Kind = FrameKind.Unknown,
      Service = service,
      Operation = operation,
      Payload = rng.Bytes(rng.Size(32)),
      Stream = rng.Chance(30),
      Admin = rng.Chance(30),
      ReadChunk = 64 * 1024,
    };
  }

  Frame Admin(SessionModel session)
  {
    var operation = rng.Pick(Requests.AdminOperations);
    var frame = AdminFrame(operation, session.Id, valid: rng.Chance(70));
    // Some go to the worker's other connection, whose user may not administer.
    frame.Admin = rng.Chance(85);
    return frame;
  }

  Frame AdminFrame(string operation, long ownSession, bool valid)
  {
    var frame = Make(FrameKind.Admin, WireProtocol.ControlService, operation, Requests.Admin(rng, operation, ownSession), valid);
    frame.Admin = true;
    return frame;
  }

  // ───────────────────────────── Execute ─────────────────────────────

  Frame Execute(SessionModel session, bool valid)
  {
    var flags = ExecuteFlags.None;
    if (rng.Chance(12))
      flags |= ExecuteFlags.Discard;
    if (rng.Chance(6))
      flags |= ExecuteFlags.Reset;
    if (rng.Chance(8))
      flags |= ExecuteFlags.Atomic;
    var attempts = rng.Chance(90) ? (ulong)rng.Range(0, 5) : rng.Interesting();
    var timeout = rng.Next(100) switch
    {
      < 70 => 2000UL,
      < 85 => 0UL,
      < 95 => (ulong)rng.Range(1, 6),
      _ => valid ? (ulong)rng.Range(50, 500) : rng.Interesting(),
    };
    var budget = rng.Next(10) switch
    {
      < 4 => 0UL,
      < 6 => (ulong)(1 + rng.Size(64)),
      < 9 => (ulong)rng.Range(256, 8192),
      _ => 1UL << 20,
    };
    var count = rng.Chance(70) ? 1 : rng.Chance(85) ? rng.Range(2, 5) : rng.Range(5, 17);
    var items = new List<Item>(count);
    for (var i = 0; i < count; ++i)
      items.Add(NextItem(session, i == 0));
    var frame = Make(FrameKind.Execute, WireProtocol.Service, WireProtocol.Execute,
        Requests.Execute(rng, session.Id, flags, attempts, timeout, budget, items), valid, session);
    frame.Items = items;
    frame.Flags = flags;
    return frame;
  }

  Frame EndTransaction(SessionModel session)
  {
    var item = new Item { Number = session.MaxNumber + 1 };
    Define(item, new SqlText(rng.Chance(50) ? "COMMIT" : "ROLLBACK"));
    var items = new List<Item> { item };
    var frame = Make(FrameKind.Execute, WireProtocol.Service, WireProtocol.Execute,
        Requests.Execute(rng, session.Id, ExecuteFlags.None, 1, 2000, 0, items), valid: true, session);
    frame.Items = items;
    return frame;
  }

  Item NextItem(SessionModel session, bool first)
  {
    if (first && session.Continuation is { } continuation && rng.Chance(70))
    {
      session.Continuation = null;
      var keys = session.KeyCounts.GetValueOrDefault(continuation.Number);
      return new Item { Number = continuation.Number, Start = continuation.Start, Values = keys };
    }
    var item = new Item();
    var defined = session.Texts.Count > 0 && rng.Chance(55);
    if (defined)
    {
      item.Number = rng.Pick(session.Texts.Keys.ToArray());
      if (rng.Chance(25))
        Define(item, rng.Chance(88) ? sql.Pick(rng) : sql.Odd(rng));
      else if (rng.Chance(40))
      {
        item.HasKeys = true;
        item.Keys = session.Texts[item.Number].Keys;
        item.Values = item.Keys.Length;
      }
      else
        item.Values = session.KeyCounts.GetValueOrDefault(item.Number);
    }
    else
    {
      item.Number = rng.Next(100) switch
      {
        < 60 => session.MaxNumber + 1,
        < 90 => rng.Range(1, 13),
        < 98 => rng.Range(250, 301),
        _ => rng.Range(1, 5000),
      };
      Define(item, rng.Chance(88) ? sql.Pick(rng) : sql.Odd(rng));
    }
    // A start the text may not have: past its statements, or a script's continuation where none is.
    if (rng.Chance(3))
      item.Start = rng.Range(0, 4);
    return item;
  }

  void Define(Item item, SqlText text)
  {
    item.Sql = text.Sql;
    item.HasKeys = true;
    item.Keys = text.Keys;
    if (rng.Chance(8))
    {
      // Keys the statement does not have, or fewer than it has.
      item.Keys = rng.Chance(50) ? [.. text.Keys, "?" + rng.Range(1, 40)] : text.Keys.Length > 0 ? text.Keys[1..] : [":missing"];
    }
    item.Values = item.Keys.Length;
  }

  // ───────────────────────────── Responses ─────────────────────────────

  /// <summary>Follows a well-formed response.</summary>
  public void Observe(Frame frame, Outcome outcome)
  {
    var session = frame.Session;
    if (outcome.Error == ZoneTreeSqlErrorCode.Connection && session != null)
      session.Ended = true;
    switch (frame.Kind)
    {
      case FrameKind.Open:
        if (outcome.Ok && sessions.Count < 32 && sessions.TrueForAll(s => s.Id != outcome.Session))
          sessions.Add(new SessionModel(outcome.Session));
        if (frame.Valid)
          FailedOpens = outcome.Ok ? 0 : FailedOpens + 1;
        break;
      case FrameKind.Execute:
        if (session != null && frame.Valid && sessions.Contains(session))
          Executed(frame, session, outcome);
        else if (session != null && outcome.Ok)
          session.InTransaction = outcome.InTransaction;
        break;
      case FrameKind.CloseCursor:
        session?.Cursors.Remove(frame.Number);
        break;
      case FrameKind.CursorStream:
        if (session != null && session.Cursors.TryGetValue(frame.Number, out var cursor))
        {
          if (!outcome.StreamEnded)
            cursor.Held = false;
          else if (outcome.StreamHeld)
          {
            cursor.Held = true;
            cursor.Columns = outcome.HeldColumns;
          }
          else
          {
            session.Cursors.Remove(frame.Number);
            if (outcome.StreamEnd)
            {
              session.InTransaction = outcome.InTransaction;
              if (cursor.Next >= 0)
                session.Continuation = (frame.Number, cursor.Next);
            }
          }
        }
        break;
    }
  }

  /// <summary>A stream the server refused to open.</summary>
  public void Refused(Frame frame)
  {
    if (frame.Kind == FrameKind.CursorStream && frame.Valid)
      frame.Session?.Cursors.Remove(frame.Number);
  }

  /// <summary>A session the connection lost: its connection closed.</summary>
  public void Forget() => sessions.Clear();

  void Executed(Frame frame, SessionModel session, Outcome outcome)
  {
    if ((frame.Flags & ExecuteFlags.Reset) != 0)
    {
      session.Cursors.Clear();
      session.Continuation = null;
    }
    foreach (var item in frame.Items)
    {
      session.Cursors.Remove(item.Number);
      if (item.Sql != null)
      {
        session.Texts[item.Number] = new SqlText(item.Sql, item.Keys);
        session.MaxNumber = Math.Max(session.MaxNumber, item.Number);
      }
      if (item.HasKeys)
        session.KeyCounts[item.Number] = item.Keys.Length;
    }
    if (!outcome.Ok)
      return;
    session.InTransaction = outcome.InTransaction;
    // Results follow the items, one per statement; the last of each item's says so.
    var index = 0;
    var statement = Math.Max(0, frame.Items[0].Start);
    for (var r = 0; r < outcome.Results.Count && index < frame.Items.Count; ++r)
    {
      var result = outcome.Results[r];
      if ((result.Flags & ResultFlags.HasMore) != 0)
      {
        session.Cursors[frame.Items[index].Number] = new CursorModel
        {
          Held = result.References,
          Columns = result.ReferenceColumns ?? [],
          Next = (result.Flags & ResultFlags.LastOfItem) != 0 ? -1 : statement + 1,
        };
      }
      ++statement;
      if ((result.Flags & ResultFlags.LastOfItem) != 0)
      {
        ++index;
        statement = index < frame.Items.Count ? Math.Max(0, frame.Items[index].Start) : 0;
      }
    }
  }
}

using System.Buffers.Binary;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Server.Fuzz;

/// <summary>A response or stream that breaks an invariant of the run.</summary>
sealed class Violation(string message) : Exception(message);

/// <summary>A result of an execute response, as much of it as the fuzzing client's model needs.</summary>
struct ResultInfo
{
  public ResultFlags Flags;
  public int Columns;
  public bool References;
  public List<int> ReferenceColumns;
  public ZoneTreeSqlErrorCode? Error;
}

/// <summary>What a well-formed response said.</summary>
sealed class Outcome
{
  public bool Ok;
  public ZoneTreeSqlErrorCode? Error;
  public string ErrorMessage;
  public long Session;
  public List<ResultInfo> Results = [];
  public bool InTransaction;

  /// <summary>Streams: the stream ended (rather than the reader stopping), how, and the columns a held row references.</summary>
  public bool StreamEnded;
  public bool StreamEnd;
  public bool StreamHeld;
  public List<int> HeldColumns = [];
}

/// <summary>
/// Checks responses and streams against docs/protocol.md: every byte accounted for, every count and offset in range,
/// every error a known code that is not Internal (the server's mark of an exception it did not expect).
/// </summary>
static class Checks
{
  static readonly HashSet<ZoneTreeSqlErrorCode> Codes = [.. Enum.GetValues<ZoneTreeSqlErrorCode>()];

  public static Outcome Response(string service, string operation, byte[] payload)
  {
    var outcome = new Outcome();
    var reader = new WireReader(payload);
    try
    {
      if (service == WireProtocol.ControlService && operation is WireProtocol.CloseSession or WireProtocol.CloseCursor)
      {
        // Success has no payload; a request the server could not read has an error.
        if (payload.Length == 0)
        {
          outcome.Ok = true;
          return outcome;
        }
      }
      var status = reader.ReadByte();
      if (status == (byte)WireStatus.Error)
      {
        ReadError(ref reader, outcome);
        End(ref reader);
        return outcome;
      }
      if (status != (byte)WireStatus.Ok)
        throw new Violation($"status byte {status}");
      outcome.Ok = true;
      switch (operation)
      {
        case WireProtocol.Hello:
          if (reader.ReadCount() != WireProtocol.Version)
            throw new Violation("hello answered another version");
          reader.ReadString();
          reader.ReadString();
          reader.ReadCount();
          if ((reader.ReadVarint() & ~(ulong)WireProtocol.Features) != 0)
            throw new Violation("hello answered features the server does not know");
          break;
        case WireProtocol.OpenSession:
          outcome.Session = (long)reader.ReadVarint();
          break;
        case WireProtocol.Execute:
          Execute(ref reader, payload, outcome);
          break;
        case WireProtocol.CloseSession:
        case WireProtocol.CloseCursor:
          throw new Violation("an ok status where no payload belongs");
        case WireProtocol.ListDatabases:
          for (var n = reader.ReadCount(); n > 0; --n)
          {
            reader.ReadString();
            reader.ReadVarint();
            if (reader.ReadByte() > 1)
              throw new Violation("database state out of range");
          }
          break;
        case WireProtocol.ListUsers:
          for (var n = reader.ReadCount(); n > 0; --n)
          {
            reader.ReadString();
            if (reader.ReadByte() > 3)
              throw new Violation("user flags out of range");
            for (var r = reader.ReadCount(); r > 0; --r)
            {
              reader.ReadString();
              if (reader.ReadByte() is 0 or > 3)
                throw new Violation("role out of range");
            }
          }
          break;
        case WireProtocol.ListSessions:
          for (var n = reader.ReadCount(); n > 0; --n)
          {
            reader.ReadVarint();
            reader.ReadString();
            reader.ReadString();
            reader.ReadString();
            reader.ReadString();
            if (reader.ReadByte() > 7)
              throw new Violation("session flags out of range");
            reader.ReadVarint();
            reader.ReadVarint();
            reader.ReadString();
            reader.ReadVarint();
            reader.ReadVarint();
          }
          break;
        case WireProtocol.Backup:
          if (reader.ReadString() == null)
            throw new Violation("a backup without its location");
          break;
        case WireProtocol.Drain:
          reader.ReadVarint();
          break;
      }
      End(ref reader);
      return outcome;
    }
    catch (WireFormatException e)
    {
      throw new Violation($"malformed {service}.{operation} response: {e.Message}");
    }
  }

  static void End(ref WireReader reader)
  {
    if (!reader.End)
      throw new Violation($"{reader.Remaining} bytes past the response's last field");
  }

  public static void ReadError(ref WireReader reader, Outcome outcome)
  {
    var code = (ZoneTreeSqlErrorCode)reader.ReadCount();
    if (!Codes.Contains(code))
      throw new Violation($"unknown error code {(int)code}");
    var constraint = reader.ReadByte();
    if (constraint > (byte)ZoneTreeSqlConstraint.DataType)
      throw new Violation($"unknown constraint {constraint}");
    var message = reader.ReadString();
    if (message == null)
      throw new Violation("an error without a message");
    var syntax = reader.ReadByte();
    if (syntax > 1)
      throw new Violation($"syntax flag {syntax}");
    if (syntax == 1)
    {
      reader.ReadString();
      reader.ReadCount();
      reader.ReadCount();
      reader.ReadCount();
    }
    outcome.Error ??= code;
    outcome.ErrorMessage ??= message;
    // Internal is what the server sends for an exception it did not expect: a bug, wherever it came from.
    if (code == ZoneTreeSqlErrorCode.Internal)
      throw new Violation($"an Internal error: {message}");
  }

  static void Execute(ref WireReader reader, byte[] payload, Outcome outcome)
  {
    var count = reader.ReadInt32();
    if (count < 0)
      throw new Violation($"result count {count}");
    var view = new BatchView();
    for (var i = 0; i < count; ++i)
    {
      var flags = (ResultFlags)reader.ReadByte();
      if ((int)flags >= 64)
        throw new Violation($"result flags {(int)flags}");
      var info = new ResultInfo { Flags = flags };
      if ((flags & ResultFlags.Error) != 0)
      {
        if ((flags & ~(ResultFlags.Error | ResultFlags.LastOfItem)) != 0)
          throw new Violation($"an error result with flags {(int)flags}");
        var error = new Outcome();
        ReadError(ref reader, error);
        // The session's changes and last rowid after the failure.
        reader.ReadVarint();
        reader.ReadZigzag();
        info.Error = error.Error;
        outcome.Error ??= error.Error;
        outcome.ErrorMessage ??= error.ErrorMessage;
        outcome.Results.Add(info);
        if (i != count - 1)
          throw new Violation("results after an error");
        continue;
      }
      if ((flags & ResultFlags.HasMore) != 0 && (flags & ResultFlags.HasRows) == 0)
        throw new Violation("more rows without rows");
      if ((flags & ResultFlags.HasColumns) != 0)
      {
        info.Columns = reader.ReadCount();
        if (info.Columns == 0)
          throw new Violation("columns announced, none came");
        for (var c = 0; c < info.Columns; ++c)
        {
          reader.ReadString();
          WireValue.ReadType(reader.ReadByte());
          reader.ReadString();
        }
      }
      if ((flags & ResultFlags.HasRows) != 0)
      {
        var start = reader.Position;
        var end = view.Load(payload, start, payload.Length);
        if (view.Rows == 0)
          throw new Violation("a batch of no rows");
        if (info.Columns != 0 && view.ColumnCount != info.Columns)
          throw new Violation($"a batch of {view.ColumnCount} columns for {info.Columns}");
        if (view.HasReferences && (flags & ResultFlags.HasMore) == 0)
          throw new Violation("references in a batch whose statement does not stay on its row");
        info.References = view.HasReferences;
        if (view.HasReferences)
        {
          info.ReferenceColumns = [];
          for (var c = 0; c < view.ColumnCount; ++c)
          {
            if (view.ReferenceLength(c) >= 0)
              info.ReferenceColumns.Add(c);
          }
        }
        reader.Skip(end - start);
      }
      reader.ReadVarint();
      reader.ReadZigzag();
      outcome.Results.Add(info);
      if ((flags & ResultFlags.HasMore) != 0 && i != count - 1)
        throw new Violation("results after one whose cursor stays open");
    }
    var state = reader.ReadByte();
    if (state > 1)
      throw new Violation($"session state {state}");
    outcome.InTransaction = state == 1;
  }

  /// <summary>
  /// Checks a cursor stream's bytes: batches, then an end or an error, or a last batch with references.
  /// <paramref name="ended"/> says the stream ended rather than the reader stopping.
  /// </summary>
  public static Outcome CursorStream(ReadOnlySpan<byte> data, bool ended)
  {
    var outcome = new Outcome { Ok = true, StreamEnded = ended };
    var array = data.ToArray();
    var view = new BatchView();
    var position = 0;
    var last = false;
    try
    {
      while (position < array.Length)
      {
        if (last)
          throw new Violation("messages after a stream's last");
        if (array.Length - position < 5)
        {
          if (ended)
            throw new Violation("a stream ends inside a message's header");
          break;
        }
        var kind = (StreamMessage)array[position];
        var length = BinaryPrimitives.ReadInt32LittleEndian(array.AsSpan(position + 1));
        if (length < 0)
          throw new Violation($"a message of length {length}");
        var body = position + 5;
        if (array.Length - body < length)
        {
          if (ended)
            throw new Violation("a stream ends inside a message");
          break;
        }
        switch (kind)
        {
          case StreamMessage.Batch:
            {
              var end = view.Load(array, body, body + length);
              if (end != body + length)
                throw new Violation("a batch message with bytes past its batch");
              if (view.Rows == 0)
                throw new Violation("a stream batch of no rows");
              if (view.HasReferences)
              {
                last = true;
                outcome.StreamHeld = true;
                outcome.HeldColumns.Clear();
                for (var c = 0; c < view.ColumnCount; ++c)
                {
                  if (view.ReferenceLength(c) >= 0)
                    outcome.HeldColumns.Add(c);
                }
              }
              break;
            }
          case StreamMessage.End:
            {
              var reader = new WireReader(array.AsSpan(body, length));
              var flags = reader.ReadByte();
              if (flags is not (0 or (byte)ResultFlags.IsDml))
                throw new Violation($"end flags {flags}");
              reader.ReadVarint();
              reader.ReadZigzag();
              var state = reader.ReadByte();
              if (state > 1)
                throw new Violation($"session state {state}");
              outcome.InTransaction = state == 1;
              End(ref reader);
              outcome.StreamEnd = true;
              last = true;
              break;
            }
          case StreamMessage.Error:
            {
              var reader = new WireReader(array.AsSpan(body, length));
              ReadError(ref reader, outcome);
              reader.ReadVarint();
              reader.ReadZigzag();
              var state = reader.ReadByte();
              if (state > 1)
                throw new Violation($"session state {state}");
              outcome.InTransaction = state == 1;
              End(ref reader);
              last = true;
              break;
            }
          default:
            throw new Violation($"a cursor stream message of kind {(int)kind}");
        }
        position = body + length;
      }
      if (ended && !last)
        throw new Violation("a cursor stream ended without its last message");
    }
    catch (WireFormatException e)
    {
      throw new Violation($"malformed cursor stream: {e.Message}");
    }
    return outcome;
  }

  /// <summary>Checks a value stream's bytes: messages of bytes, at most <paramref name="count"/> of them when it is not 0, or an error last.</summary>
  public static Outcome ValueStream(ReadOnlySpan<byte> data, bool ended, ulong count)
  {
    var outcome = new Outcome { Ok = true, StreamEnded = ended };
    var position = 0;
    ulong total = 0;
    var last = false;
    try
    {
      while (position < data.Length)
      {
        if (last)
          throw new Violation("messages after a value stream's error");
        if (data.Length - position < 5)
        {
          if (ended)
            throw new Violation("a value stream ends inside a message's header");
          break;
        }
        var kind = (StreamMessage)data[position];
        var length = BinaryPrimitives.ReadInt32LittleEndian(data[(position + 1)..]);
        var body = position + 5;
        if (length < 0)
          throw new Violation($"a message of length {length}");
        if (data.Length - body < length)
        {
          if (ended)
            throw new Violation("a value stream ends inside a message");
          break;
        }
        if (kind == StreamMessage.Bytes)
        {
          if (length == 0)
            throw new Violation("a bytes message of no bytes");
          total += (ulong)length;
        }
        else if (kind == StreamMessage.Error)
        {
          var reader = new WireReader(data.Slice(body, length));
          ReadError(ref reader, outcome);
          End(ref reader);
          last = true;
        }
        else
          throw new Violation($"a value stream message of kind {(int)kind}");
        position = body + length;
      }
      if (count != 0 && total > count)
        throw new Violation($"{total} bytes for {count} asked");
    }
    catch (WireFormatException e)
    {
      throw new Violation($"malformed value stream: {e.Message}");
    }
    return outcome;
  }
}

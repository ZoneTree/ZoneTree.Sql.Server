using ZoneTree.Sql.Parsing;

namespace ZoneTree.Sql.Protocol;

/// <summary>
/// An error crosses the connection whole, so the client raises the exception the server caught:
/// <code>
/// error  = code:varint constraint:u8 message:string syntax:u8 [reason:string position:varint line:varint column:varint]
/// </code>
/// </summary>
static class WireError
{
  public static void Write(WireBuffer output, Exception exception)
  {
    switch (exception)
    {
      case SqlSyntaxException syntax:
        output.WriteVarint((ulong)syntax.Code);
        output.WriteByte((byte)syntax.Constraint);
        output.WriteString(syntax.Message);
        output.WriteByte(1);
        output.WriteString(syntax.Reason);
        output.WriteVarint((ulong)Math.Max(0, syntax.Position));
        output.WriteVarint((ulong)Math.Max(0, syntax.Line));
        output.WriteVarint((ulong)Math.Max(0, syntax.Column));
        break;
      case ZoneTreeSqlException sql:
        output.WriteVarint((ulong)sql.Code);
        output.WriteByte((byte)sql.Constraint);
        output.WriteString(sql.Message);
        output.WriteByte(0);
        break;
      case OperationCanceledException:
        output.WriteVarint((ulong)ZoneTreeSqlErrorCode.Interrupt);
        output.WriteByte(0);
        output.WriteString("interrupted");
        output.WriteByte(0);
        break;
      case WireFormatException format:
        output.WriteVarint((ulong)ZoneTreeSqlErrorCode.Protocol);
        output.WriteByte(0);
        output.WriteString(format.Message);
        output.WriteByte(0);
        break;
      default:
        output.WriteVarint((ulong)ZoneTreeSqlErrorCode.Internal);
        output.WriteByte(0);
        output.WriteString($"{exception.GetType().Name}: {exception.Message}");
        output.WriteByte(0);
        break;
    }
  }

  public static ZoneTreeSqlException Read(ref WireReader reader)
  {
    var code = (ZoneTreeSqlErrorCode)reader.ReadCount();
    var constraint = (ZoneTreeSqlConstraint)reader.ReadByte();
    var message = reader.ReadString() ?? string.Empty;
    if (reader.ReadByte() != 0)
    {
      var reason = reader.ReadString() ?? string.Empty;
      var position = reader.ReadCount();
      var line = reader.ReadCount();
      var column = reader.ReadCount();
      return new SqlSyntaxException(reason, position, line, column);
    }
    return code == ZoneTreeSqlErrorCode.Constraint && constraint != ZoneTreeSqlConstraint.None
        ? new ZoneTreeSqlException(constraint, message)
        : new ZoneTreeSqlException(code, message);
  }
}

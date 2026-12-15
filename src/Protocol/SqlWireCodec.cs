using System.Buffers;
using PureGate.Socket.Serialization;

namespace ZoneTree.Sql.Protocol;

/// <summary>
/// The PureGate.Socket codec of the protocol. Messages are written into a <see cref="WireBuffer"/> by their
/// owner. Synchronous requests and execute replies pass their written bytes directly. Other messages
/// use the codec to copy into the transport's send buffer. Received payloads are read in place.
/// </summary>
sealed class SqlWireCodec : ISocketMessageCodec
{
  public static readonly SqlWireCodec Instance = new();

  public void Serialize<T>(T value, IBufferWriter<byte> output)
  {
    if (value is WireBuffer buffer)
    {
      output.Write(buffer.WrittenSpan);
      return;
    }
    throw new NotSupportedException($"The SQL protocol does not serialize {typeof(T).Name}.");
  }

  public T Deserialize<T>(ReadOnlySequence<byte> payload) =>
      throw new NotSupportedException("The SQL protocol reads payloads in place.");
}

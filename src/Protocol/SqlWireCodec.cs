using System.Buffers;
using PureGate.Socket.Serialization;

namespace ZoneTree.Sql.Protocol;

/// <summary>
/// The PureGate.Socket codec of the protocol. Messages are written into a <see cref="WireBuffer"/> by their
/// owner; the codec copies the written bytes into the pooled buffer PureGate.Socket sends from. Received
/// payloads are read in place, never through the codec.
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

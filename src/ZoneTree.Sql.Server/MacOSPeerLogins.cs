using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using PureGate.Socket.Protocol;
using PureGate.Socket.Transport;

namespace ZoneTree.Sql.Server;

/// <summary>Bind the handshake identity to the connecting process before PureGate sends its ready frame.</summary>
[SupportedOSPlatform("macos")]
sealed partial class MacOSPeerLogins : ISocketStreamFilter
{
  public static readonly MacOSPeerLogins Instance = new();

  [LibraryImport("libc", EntryPoint = "getpeereid")]
  private static partial int GetPeerId(SafeSocketHandle socket, out uint uid, out uint gid);

  public ValueTask<Stream> WrapServerAsync(Stream stream, string localNodeId, CancellationToken cancellationToken) =>
      ValueTask.FromResult(stream);

  public ValueTask<Stream> WrapClientAsync(Stream stream, string localNodeId, CancellationToken cancellationToken) =>
      throw new NotSupportedException();

  public ValueTask VerifyRemoteNodeAsync(Stream stream, string remoteNodeId, CancellationToken cancellationToken)
  {
    if (stream is not NetworkStream { Socket: { AddressFamily: AddressFamily.Unix } socket } ||
        GetPeerId(socket.SafeHandle, out var uid, out _) != 0 ||
        UnixUsers.NameOf(uid) is not { } name || !string.Equals(name, remoteNodeId, StringComparison.Ordinal))
      throw new SocketProtocolException(SocketProtocolError.Unauthorized, "Unix peer identity was rejected.");
    return ValueTask.CompletedTask;
  }
}

using PureGate.Socket.Protocol;
using PureGate.Socket.Security;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Client;

/// <summary>
/// The client side of SCRAM-SHA-256 in PureGate.Socket's handshake (see <see cref="Scram"/>): it proves the
/// password without sending it, and refuses a server that cannot prove it holds the user's credential.
/// </summary>
sealed class ScramClientAuthenticator(string user, string password) : ISocketAuthenticator
{
  // The keys of the last salt: PBKDF2 runs once per salt, not once per connection.
  sealed record Keys(byte[] Salt, int Iterations, byte[] ClientKey, byte[] ServerKey);

  Keys keys;

  Keys For(string challengeSignature)
  {
    Scram.TryReadChallenge(challengeSignature, out var salt, out var iterations);
    var cached = Volatile.Read(ref keys);
    if (cached != null && cached.Iterations == iterations && cached.Salt.AsSpan().SequenceEqual(salt))
      return cached;
    Scram.ClientKeys(password, salt, iterations, out var clientKey, out var serverKey);
    var next = new Keys(salt, iterations, clientKey, serverKey);
    Volatile.Write(ref keys, next);
    return next;
  }

  public ValueTask<SocketHandshakeHello> CreateHelloAsync(string localNodeId, int protocolVersion, CancellationToken cancellationToken) =>
      ValueTask.FromResult(new SocketHandshakeHello(protocolVersion, user, Scram.NewNonce()));

  public ValueTask<SocketHandshakeChallenge> CreateChallengeAsync(string localNodeId, SocketHandshakeHello remoteHello, CancellationToken cancellationToken) =>
      throw new NotSupportedException("The client authenticator starts handshakes; it does not answer them.");

  public ValueTask<SocketAuthenticationResult> AuthenticateChallengeAsync(SocketHandshakeHello localHello, SocketHandshakeChallenge remoteChallenge, CancellationToken cancellationToken) =>
      ValueTask.FromResult(Scram.TryReadChallenge(remoteChallenge.Signature, out _, out _) && !string.IsNullOrEmpty(remoteChallenge.Nonce)
          ? SocketAuthenticationResult.Success(remoteChallenge.NodeId)
          : SocketAuthenticationResult.Failed("the server's SCRAM challenge is malformed"));

  public ValueTask<SocketHandshakeProof> CreateProofAsync(string localNodeId, SocketHandshakeHello localHello, SocketHandshakeChallenge remoteChallenge, CancellationToken cancellationToken)
  {
    var message = Scram.AuthMessage(user, localHello.Nonce, remoteChallenge.Nonce, remoteChallenge.Signature);
    var proof = Scram.ClientProof(For(remoteChallenge.Signature).ClientKey, message);
    return ValueTask.FromResult(new SocketHandshakeProof(localHello.Version, user, proof));
  }

  public ValueTask<SocketAuthenticationResult> AuthenticateProofAsync(SocketHandshakeHello remoteHello, SocketHandshakeChallenge localChallenge, SocketHandshakeProof remoteProof, CancellationToken cancellationToken) =>
      throw new NotSupportedException("The client authenticator starts handshakes; it does not answer them.");

  public ValueTask<SocketAuthenticationResult> AuthenticateCompletionAsync(SocketHandshakeHello localHello, SocketHandshakeChallenge remoteChallenge, SocketHandshakeProof localProof, SocketHandshakeCompletion remoteCompletion, CancellationToken cancellationToken)
  {
    // A server that sends no signature, or a wrong one, does not hold the user's credential.
    if (remoteCompletion == null)
      return ValueTask.FromResult(SocketAuthenticationResult.Failed("the server did not prove it knows the user's credential"));
    var message = Scram.AuthMessage(user, localHello.Nonce, remoteChallenge.Nonce, remoteChallenge.Signature);
    return ValueTask.FromResult(Scram.VerifyServerSignature(For(remoteChallenge.Signature).ServerKey, message, remoteCompletion.Signature)
        ? SocketAuthenticationResult.Success(remoteChallenge.NodeId)
        : SocketAuthenticationResult.Failed("the server's SCRAM signature is wrong"));
  }
}

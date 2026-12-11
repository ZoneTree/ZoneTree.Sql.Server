using System.Security.Cryptography;
using System.Text;
using PureGate.Socket.Protocol;
using PureGate.Socket.Security;
using ZoneTree.Sql.Protocol;

namespace ZoneTree.Sql.Server;

/// <summary>
/// The server side of SCRAM-SHA-256 in PureGate.Socket's handshake (see <see cref="Scram"/>). Stateless: each step
/// gets the messages before it, and finds the user again. An unknown user gets a challenge of the same shape as a
/// known one, with a salt derived from the name, and fails at the proof like a wrong password: the handshake does
/// not reveal which users exist. The server's signature goes with ready, only after the proof passed.
/// </summary>
/// <remarks>
/// A certificate-only user has no credential: its challenge is an unknown user's, and its client sends an empty
/// proof. Only the authenticator of a TLS endpoint that requires a client certificate naming the user
/// (<see cref="WithCertificateLogins"/>) accepts that, and PureGate.Socket checks the certificate against the user
/// right after the proof, before ready; any other authenticator fails it like a wrong password. A user with a
/// credential always needs its proof.
/// </remarks>
sealed class ScramServerAuthenticator : ISocketAuthenticator
{
  readonly IZoneTreeSqlUserStore users;
  // Salts of unknown users, the same for a name as long as the server runs, on every endpoint.
  readonly byte[] unknownKey;
  readonly bool certificateLogins;

  public ScramServerAuthenticator(IZoneTreeSqlUserStore users)
      : this(users, RandomNumberGenerator.GetBytes(32), certificateLogins: false)
  {
  }

  ScramServerAuthenticator(IZoneTreeSqlUserStore users, byte[] unknownKey, bool certificateLogins)
  {
    this.users = users;
    this.unknownKey = unknownKey;
    this.certificateLogins = certificateLogins;
  }

  /// <summary>
  /// This authenticator, which also logs certificate-only users in: for the TLS endpoints only, whose filter
  /// requires a client certificate and checks that it names the user the handshake authenticated.
  /// </summary>
  public ScramServerAuthenticator WithCertificateLogins() => new(users, unknownKey, certificateLogins: true);

  public ValueTask<SocketHandshakeHello> CreateHelloAsync(string localNodeId, int protocolVersion, CancellationToken cancellationToken) =>
      throw new NotSupportedException("The server authenticator answers handshakes; it does not start them.");

  public async ValueTask<SocketHandshakeChallenge> CreateChallengeAsync(string localNodeId, SocketHandshakeHello remoteHello, CancellationToken cancellationToken)
  {
    var user = await users.FindAsync(remoteHello.NodeId, cancellationToken).ConfigureAwait(false);
    var signature = user is { IsCertificateOnly: false }
        ? Scram.ChallengeSignature(user.Credential)
        : $"s={Convert.ToBase64String(HMACSHA256.HashData(unknownKey, Encoding.UTF8.GetBytes(remoteHello.NodeId ?? string.Empty))[..16])},i={Scram.DefaultIterations}";
    return new SocketHandshakeChallenge(remoteHello.Version, localNodeId, Scram.NewNonce(), signature);
  }

  public ValueTask<SocketAuthenticationResult> AuthenticateChallengeAsync(SocketHandshakeHello localHello, SocketHandshakeChallenge remoteChallenge, CancellationToken cancellationToken) =>
      throw new NotSupportedException("The server authenticator answers handshakes; it does not start them.");

  public ValueTask<SocketHandshakeProof> CreateProofAsync(string localNodeId, SocketHandshakeHello localHello, SocketHandshakeChallenge remoteChallenge, CancellationToken cancellationToken) =>
      throw new NotSupportedException("The server authenticator answers handshakes; it does not start them.");

  public async ValueTask<SocketAuthenticationResult> AuthenticateProofAsync(SocketHandshakeHello remoteHello, SocketHandshakeChallenge localChallenge, SocketHandshakeProof remoteProof, CancellationToken cancellationToken)
  {
    var user = await users.FindAsync(remoteHello.NodeId, cancellationToken).ConfigureAwait(false);
    if (user == null || string.IsNullOrEmpty(remoteHello.Nonce))
      return SocketAuthenticationResult.Failed("authentication failed");
    if (user.IsCertificateOnly)
    {
      // Nothing to prove but the certificate, which the TLS filter checks against the user before ready.
      return certificateLogins && string.IsNullOrEmpty(remoteProof?.Signature)
          ? SocketAuthenticationResult.Success(user.Name)
          : SocketAuthenticationResult.Failed("authentication failed");
    }
    var message = Scram.AuthMessage(user.Name, remoteHello.Nonce, localChallenge.Nonce, localChallenge.Signature);
    return Scram.VerifyProof(user.Credential, message, remoteProof?.Signature)
        ? SocketAuthenticationResult.Success(user.Name)
        : SocketAuthenticationResult.Failed("authentication failed");
  }

  public async ValueTask<SocketHandshakeCompletion> CreateCompletionAsync(string localNodeId, SocketHandshakeHello remoteHello, SocketHandshakeChallenge localChallenge, SocketHandshakeProof remoteProof, CancellationToken cancellationToken)
  {
    var user = await users.FindAsync(remoteHello.NodeId, cancellationToken).ConfigureAwait(false);
    // A certificate-only user's client checked the server through TLS; there is no credential to sign with.
    if (user == null || user.IsCertificateOnly)
      return null;
    var message = Scram.AuthMessage(user.Name, remoteHello.Nonce, localChallenge.Nonce, localChallenge.Signature);
    return new SocketHandshakeCompletion(remoteHello.Version, localNodeId, Scram.ServerSignature(user.Credential.ServerKey, message));
  }
}

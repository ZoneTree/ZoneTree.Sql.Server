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
/// A client without a password sends an empty proof. Only an endpoint whose own check of the user follows the
/// proof, before ready, accepts it: a TLS endpoint that requires a client certificate naming the user accepts it
/// from a certificate-only user (<see cref="WithCertificateLogins"/>), and a Unix socket that checks the client
/// process's operating system user accepts it from any user (<see cref="WithPeerLogins"/>). Anywhere else it fails
/// like a wrong password. A certificate-only user has no credential: its challenge is an unknown user's, and a
/// proof it sends fails.
/// </remarks>
sealed class ScramServerAuthenticator : ISocketAuthenticator
{
  /// <summary>Who logs in with an empty proof, as the endpoint's own check stands in for it.</summary>
  enum WithoutProof
  {
    Nobody,
    CertificateOnlyUsers,
    Everyone,
  }

  readonly IZoneTreeSqlUserStore users;
  // Salts of unknown users, the same for a name as long as the server runs, on every endpoint.
  readonly byte[] unknownKey;
  readonly WithoutProof withoutProof;
  // Password guesses, per user name, on every endpoint.
  readonly LoginBackoff backoff;

  public ScramServerAuthenticator(IZoneTreeSqlUserStore users)
      : this(users, RandomNumberGenerator.GetBytes(32), WithoutProof.Nobody, new LoginBackoff())
  {
  }

  ScramServerAuthenticator(IZoneTreeSqlUserStore users, byte[] unknownKey, WithoutProof withoutProof, LoginBackoff backoff)
  {
    this.users = users;
    this.unknownKey = unknownKey;
    this.withoutProof = withoutProof;
    this.backoff = backoff;
  }

  /// <summary>
  /// This authenticator, which also logs certificate-only users in: for the TLS endpoints only, whose filter
  /// requires a client certificate and checks that it names the user the handshake authenticated.
  /// </summary>
  public ScramServerAuthenticator WithCertificateLogins() => new(users, unknownKey, WithoutProof.CertificateOnlyUsers, backoff);

  /// <summary>
  /// This authenticator, which also logs in a user without its proof: for the Unix sockets only, whose policy
  /// checks that the client process runs as the operating system user of the user's name.
  /// </summary>
  public ScramServerAuthenticator WithPeerLogins() => new(users, unknownKey, WithoutProof.Everyone, backoff);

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
    var name = remoteHello.NodeId ?? string.Empty;
    if (string.IsNullOrEmpty(remoteProof?.Signature))
    {
      // Nothing to prove but what the endpoint checks against the user before ready: the client's certificate, or
      // its process's user. No password is guessed, so the backoff neither waits nor counts.
      var unproven = await users.FindAsync(name, cancellationToken).ConfigureAwait(false);
      return unproven != null && !string.IsNullOrEmpty(remoteHello.Nonce)
          && (withoutProof == WithoutProof.Everyone || withoutProof == WithoutProof.CertificateOnlyUsers && unproven.IsCertificateOnly)
          ? SocketAuthenticationResult.Success(unproven.Name)
          : SocketAuthenticationResult.Failed("authentication failed");
    }
    // A password guess takes its turn, as the name's failures allow.
    if (!await backoff.WaitTurnAsync(name, cancellationToken).ConfigureAwait(false))
      return SocketAuthenticationResult.Failed("authentication failed");
    var user = await users.FindAsync(name, cancellationToken).ConfigureAwait(false);
    // A certificate-only user, as an unknown one, has no password to prove.
    if (user is { IsCertificateOnly: false } && !string.IsNullOrEmpty(remoteHello.Nonce)
        && Scram.VerifyProof(user.Credential, Scram.AuthMessage(user.Name, remoteHello.Nonce, localChallenge.Nonce, localChallenge.Signature), remoteProof.Signature))
    {
      backoff.Succeeded(name);
      return SocketAuthenticationResult.Success(user.Name);
    }
    backoff.Failed(name);
    return SocketAuthenticationResult.Failed("authentication failed");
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

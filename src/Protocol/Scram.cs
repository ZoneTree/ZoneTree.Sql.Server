using System.Security.Cryptography;
using System.Text;

namespace ZoneTree.Sql.Protocol;

/// <summary>
/// SCRAM-SHA-256 (RFC 5802, RFC 7677) as PureGate.Socket's handshake carries it:
/// <code>
/// hello      NodeId = the user, Nonce = the client's nonce
/// challenge  Nonce = the server's nonce, Signature = "s=&lt;salt&gt;,i=&lt;iterations&gt;"
/// proof      Signature = the client's proof
/// completion Signature = the server's signature, sent with ready, after the server checked the proof
/// </code>
/// The messages it signs are RFC 5802's, without channel binding (TLS, when used, protects the channel).
/// </summary>
static class Scram
{
  public const int DefaultIterations = 4096;
  const int NonceBytes = 24;
  const int SaltBytes = 16;

  public static string NewNonce() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(NonceBytes));

  public static byte[] NewSalt() => RandomNumberGenerator.GetBytes(SaltBytes);

  /// <summary>What a server stores of a password: never the password, nor anything that logs in as the user.</summary>
  public static ScramCredential Derive(string password, byte[] salt, int iterations)
  {
    var salted = SaltedPassword(password, salt, iterations);
    var clientKey = HMACSHA256.HashData(salted, "Client Key"u8);
    var credential = new ScramCredential(salt, iterations, SHA256.HashData(clientKey), HMACSHA256.HashData(salted, "Server Key"u8));
    CryptographicOperations.ZeroMemory(salted);
    CryptographicOperations.ZeroMemory(clientKey);
    return credential;
  }

  static byte[] SaltedPassword(string password, byte[] salt, int iterations) =>
      Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormKC)), salt, iterations, HashAlgorithmName.SHA256, 32);

  public static string ChallengeSignature(ScramCredential credential) =>
      $"s={Convert.ToBase64String(credential.Salt)},i={credential.Iterations}";

  public static bool TryReadChallenge(string signature, out byte[] salt, out int iterations)
  {
    salt = null;
    iterations = 0;
    if (string.IsNullOrEmpty(signature))
      return false;
    foreach (var part in signature.Split(','))
    {
      if (part.StartsWith("s=", StringComparison.Ordinal))
      {
        try
        {
          salt = Convert.FromBase64String(part[2..]);
        }
        catch (FormatException)
        {
          return false;
        }
      }
      else if (part.StartsWith("i=", StringComparison.Ordinal) && !int.TryParse(part.AsSpan(2), out iterations))
        return false;
    }
    return salt != null && iterations >= DefaultIterations && iterations <= 10_000_000;
  }

  /// <summary>RFC 5802's AuthMessage: client-first-message-bare, server-first-message, client-final-message-without-proof.</summary>
  public static byte[] AuthMessage(string user, string clientNonce, string serverNonce, string challengeSignature) =>
      Encoding.UTF8.GetBytes(
          $"n={SaslName(user)},r={clientNonce},r={clientNonce}{serverNonce},{challengeSignature},c=biws,r={clientNonce}{serverNonce}");

  /// <summary>The client's keys, from its password: the ClientKey proves the user, the ServerKey checks the server.</summary>
  public static void ClientKeys(string password, byte[] salt, int iterations, out byte[] clientKey, out byte[] serverKey)
  {
    var salted = SaltedPassword(password, salt, iterations);
    clientKey = HMACSHA256.HashData(salted, "Client Key"u8);
    serverKey = HMACSHA256.HashData(salted, "Server Key"u8);
    CryptographicOperations.ZeroMemory(salted);
  }

  /// <summary>The client's proof: its ClientKey, masked by its signature of the AuthMessage.</summary>
  public static string ClientProof(byte[] clientKey, byte[] authMessage)
  {
    var signature = HMACSHA256.HashData(SHA256.HashData(clientKey), authMessage);
    for (var i = 0; i < signature.Length; ++i)
      signature[i] ^= clientKey[i];
    return Convert.ToBase64String(signature);
  }

  /// <summary>Checks a client's proof against the stored credential, in constant time.</summary>
  public static bool VerifyProof(ScramCredential credential, byte[] authMessage, string proof)
  {
    byte[] clientKey;
    try
    {
      clientKey = Convert.FromBase64String(proof ?? string.Empty);
    }
    catch (FormatException)
    {
      return false;
    }
    if (clientKey.Length != 32)
      return false;
    var signature = HMACSHA256.HashData(credential.StoredKey, authMessage);
    for (var i = 0; i < clientKey.Length; ++i)
      clientKey[i] ^= signature[i];
    return CryptographicOperations.FixedTimeEquals(SHA256.HashData(clientKey), credential.StoredKey);
  }

  public static string ServerSignature(byte[] serverKey, byte[] authMessage) =>
      Convert.ToBase64String(HMACSHA256.HashData(serverKey, authMessage));

  public static bool VerifyServerSignature(byte[] serverKey, byte[] authMessage, string signature)
  {
    byte[] received;
    try
    {
      received = Convert.FromBase64String(signature ?? string.Empty);
    }
    catch (FormatException)
    {
      return false;
    }
    return CryptographicOperations.FixedTimeEquals(received, HMACSHA256.HashData(serverKey, authMessage));
  }

  static string SaslName(string user) => user.Replace("=", "=3D", StringComparison.Ordinal).Replace(",", "=2C", StringComparison.Ordinal);
}

/// <summary>A user's SCRAM-SHA-256 credential, as a server stores it.</summary>
sealed record ScramCredential(byte[] Salt, int Iterations, byte[] StoredKey, byte[] ServerKey);

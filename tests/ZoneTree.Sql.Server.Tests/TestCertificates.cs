using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ZoneTree.Sql.Server.Tests;

/// <summary>
/// Certificates made for a test: authorities, and the server and client certificates they sign. Each comes with
/// its private key, loaded through PKCS#12 so the TLS stack can use the key on every platform, and exportable, as
/// tests write them to files (macOS refuses to export a key loaded otherwise).
/// </summary>
public static class TestCertificates
{
  const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";
  const string ClientAuthentication = "1.3.6.1.5.5.7.3.2";

  /// <summary>A self-signed certificate authority, valid from a week ago for a year.</summary>
  public static X509Certificate2 Authority(string name)
  {
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
    request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
    request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
    using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-7), DateTimeOffset.UtcNow.AddYears(1));
    return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
  }

  /// <summary>A server certificate the authority signs, for localhost and 127.0.0.1.</summary>
  public static X509Certificate2 Server(X509Certificate2 authority) =>
      Issue(authority, "CN=localhost", ["localhost", "127.0.0.1"], ServerAuthentication, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));

  /// <summary>A server certificate the authority signs for one host name.</summary>
  public static X509Certificate2 Server(X509Certificate2 authority, string name) =>
      Issue(authority, $"CN={name}", [name], ServerAuthentication, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));

  /// <summary>
  /// A client certificate the authority signs: with DNS names when given (its common name is then the first),
  /// else with the common name alone.
  /// </summary>
  public static X509Certificate2 Client(X509Certificate2 authority, string commonName, params string[] dnsNames) =>
      Issue(authority, $"CN={commonName}", dnsNames, ClientAuthentication, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));

  /// <summary>A client certificate that expired yesterday.</summary>
  public static X509Certificate2 Expired(X509Certificate2 authority, string name) =>
      Issue(authority, $"CN={name}", [name], ClientAuthentication, DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddDays(-1));

  /// <summary>A certificate without its private key, as a client trusts an authority or a server.</summary>
  public static X509Certificate2 Public(X509Certificate2 certificate) => X509CertificateLoader.LoadCertificate(certificate.RawData);

  static X509Certificate2 Issue(X509Certificate2 authority, string subject, string[] names, string usage, DateTimeOffset notBefore, DateTimeOffset notAfter)
  {
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
    if (names.Length > 0)
    {
      var san = new SubjectAlternativeNameBuilder();
      foreach (var name in names)
      {
        if (IPAddress.TryParse(name, out var address))
          san.AddIpAddress(address);
        else
          san.AddDnsName(name);
      }
      request.CertificateExtensions.Add(san.Build());
    }
    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
    request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
    request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
    request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(authority, true, false));
    var serial = RandomNumberGenerator.GetBytes(16);
    serial[0] &= 0x7F;
    using var issued = request.Create(authority, notBefore, notAfter, serial);
    using var withKey = issued.CopyWithPrivateKey(key);
    return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
  }
}

using System;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleShare.Services;

internal sealed class EncryptedTransport : IDisposable
{
    // .NET 10's default macOS backend (also its server backend) is Secure Transport, up to TLS 1.2.
    private static readonly SslProtocols Protocols = OperatingSystem.IsMacOS() ? SslProtocols.Tls12 : SslProtocols.Tls12 | SslProtocols.Tls13;
    private static readonly TlsCipherSuite[] Tls12Suites =
    [
        TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256, TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
        TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256, TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384
    ];
    private static readonly TlsCipherSuite[] Suites = OperatingSystem.IsMacOS() ? Tls12Suites :
        [TlsCipherSuite.TLS_AES_128_GCM_SHA256, TlsCipherSuite.TLS_AES_256_GCM_SHA384, .. Tls12Suites];
    // Schannel uses system policy; every platform checks the actual result before any application I/O.
    private static readonly CipherSuitesPolicy? CipherPolicy =
        OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() ? new CipherSuitesPolicy(Suites) : null;
    private readonly Lazy<SslStreamCertificateContext> serverContext = new(CreateServerContext);

    public async Task AuthenticateServerAsync(SslStream stream, CancellationToken token)
    {
        await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificateContext = serverContext.Value,
            EnabledSslProtocols = Protocols,
            CipherSuitesPolicy = CipherPolicy,
            AllowRenegotiation = false
        }, token).ConfigureAwait(false);
        RequireAesGcm(stream);
    }

    public static async Task AuthenticateClientAsync(SslStream stream, string targetHost, CancellationToken token)
    {
        await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = targetHost,
            EnabledSslProtocols = Protocols,
            CipherSuitesPolicy = CipherPolicy,
            AllowRenegotiation = false,
            // Devices have no trusted identity or pinned key. TLS protects against passive observation.
            RemoteCertificateValidationCallback = static (_, certificate, _, _) => certificate is not null
        }, token).ConfigureAwait(false);
        RequireAesGcm(stream);
    }

    private static void RequireAesGcm(SslStream stream)
    {
        if (!stream.IsEncrypted || stream.SslProtocol is not (SslProtocols.Tls12 or SslProtocols.Tls13) ||
            Array.IndexOf(Suites, stream.NegotiatedCipherSuite) < 0)
            throw new AuthenticationException("SimpleShare requires TLS 1.2 or 1.3 with AES-GCM.");
    }

    private static SslStreamCertificateContext CreateServerContext()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=SimpleShare", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, critical: false)); // TLS server authentication
        var now = DateTimeOffset.UtcNow;
        var cert = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Schannel cannot reliably acquire ephemeral private keys. Import a temporary user key
                // container; without PersistKeySet the certificate releases it when the listener stops.
                byte[] pfx = cert.Export(X509ContentType.Pkcs12);
                try
                {
                    cert.Dispose();
                    cert = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
                }
                finally { CryptographicOperations.ZeroMemory(pfx); }
            }
            return SslStreamCertificateContext.Create(cert, additionalCertificates: null, offline: true);
        }
        catch
        {
            cert.Dispose();
            throw;
        }
    }

    // Called after the accept loop has joined every incoming connection.
    public void Dispose()
    {
        if (serverContext.IsValueCreated) serverContext.Value.TargetCertificate.Dispose();
    }
}

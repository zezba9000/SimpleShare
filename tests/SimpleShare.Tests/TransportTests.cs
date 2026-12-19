using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using SimpleShare.Services;

internal static class TransportTests
{
    private static readonly string Release = typeof(HostService).Assembly.GetName().Version!.ToString(3);

    public static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await HandshakeFailuresAsync(deadline.Token);
        await VersionChecksAsync(deadline.Token);
        await PendingApprovalAsync(withdraw: false, deadline.Token);
        await PendingApprovalAsync(withdraw: true, deadline.Token);
        Console.WriteLine("Passed mandatory TLS, AES-GCM, two-way app version checks, encrypted session handoff and pending approval withdrawal.");
    }

    private static object Hello(string? version) => new { Type = "SimpleShare/2", Text = "TLS test peer", Instance = Guid.NewGuid(),
        DeviceBrowsing = true, AppVersion = version };

    private static async Task VersionChecksAsync(CancellationToken token)
    {
        int approvals = 0, sessions = 0;
        await using var service = new HostService((_, _, _) => { Interlocked.Increment(ref approvals); return Task.FromResult(true); },
            _ => { Interlocked.Increment(ref sessions); return Task.CompletedTask; }, 0);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var key = RSA.Create(2048);
        var certRequest = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = certRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Import a temporary user key usable by Schannel as well as the Unix TLS providers.
        using var cert = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.DefaultKeySet);

        var local = Version.Parse(Release);
        string otherPatch = $"{local.Major}.{local.Minor}.{(local.Build == 0 ? 1 : local.Build - 1)}";
        foreach (var other in new string?[] { otherPatch, null, "", "not-a-version" })
        {
            string expected = other == otherPatch ? otherPatch : "unknown";
            string hostError = other is null ? "connecting device did not report its version" : $"Connecting device: {expected}; host: {Release}";
            string clientError = other is null ? "host did not report its version" : $"Connecting device: {Release}; host: {expected}";
            using var raw = new TcpClient();
            await raw.ConnectAsync(IPAddress.Loopback, service.Port, token);
            using var tls = new SslStream(raw.GetStream());
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost", EnabledSslProtocols = SslProtocols.Tls12,
                RemoteCertificateValidationCallback = (_, _, _, _) => true
            }, token);
            await WriteFrameAsync(tls, Hello(other), token);
            using var rejection = await ReadFrameAsync(tls, token);
            Check(rejection.RootElement.GetProperty("Type").GetString() == "Declined" &&
                rejection.RootElement.GetProperty("Text").GetString()!.Contains(hostError),
                "Host declines an incompatible or unversioned client before approval");

            var outgoing = service.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
            using var server = await listener.AcceptTcpClientAsync(token);
            using var serverTls = new SslStream(server.GetStream());
            await serverTls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                { ServerCertificate = cert, EnabledSslProtocols = SslProtocols.Tls12 }, token);
            using var hello = await ReadFrameAsync(serverTls, token);
            Check(hello.RootElement.GetProperty("AppVersion").GetString() == Release, "Client advertises the app release");
            await WriteFrameAsync(serverTls, new { Type = "Accepted", Text = "Test host", DeviceBrowsing = true, AppVersion = other }, token);
            try { await outgoing.WaitAsync(token); }
            catch (IOException ex) when (ex.Message.Contains(clientError)) { continue; }
            throw new InvalidOperationException("Client accepted an incompatible or unversioned host.");
        }
        Check(approvals == 0 && sessions == 0, "No incompatible peer prompts or opens a session");
    }

    private static async Task HandshakeFailuresAsync(CancellationToken token)
    {
        int approvals = 0, sessions = 0;
        await using var host = new HostService((_, _, _) => { Interlocked.Increment(ref approvals); return Task.FromResult(false); },
            _ => { Interlocked.Increment(ref sessions); return Task.CompletedTask; }, 0);
        using (var closedPort = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            closedPort.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var endpoint = (IPEndPoint)closedPort.LocalEndPoint!;
            try
            {
                await host.ConnectAsync(endpoint, token);
                throw new InvalidOperationException("Connected to a port without a listener.");
            }
            catch (IOException ex) when (ex.InnerException is SocketException)
            {
                Check(ex.Message.Contains(endpoint.ToString()) && ex.Message.Contains("TCP"), "TCP failure identifies the endpoint");
            }
        }
        using (var raw = new TcpClient())
        {
            await raw.ConnectAsync(IPAddress.Loopback, host.Port, token);
            await WriteFrameAsync(raw.GetStream(), Hello(Release), token);
            try { await raw.GetStream().CopyToAsync(Stream.Null, token); }
            catch (IOException) { /* A reset also indicates the handshake terminated. */ }
        }
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            // These platforms can force a specific suite on one connection, unlike Schannel.
            using var raw = new TcpClient();
            await raw.ConnectAsync(IPAddress.Loopback, host.Port, token);
            using var tls = new SslStream(raw.GetStream());
            await ExpectTlsFailureAsync(tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost", EnabledSslProtocols = SslProtocols.Tls12,
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
                CipherSuitesPolicy = new([TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_CBC_SHA256])
            }, token));
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var outgoing = host.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token);
        using var server = await listener.AcceptTcpClientAsync(token);
        var network = server.GetStream();
        var header = new byte[6];
        await network.ReadExactlyAsync(header, token);
        Check(header[0] == 22 && header[1] == 3 && header[5] == 1, "TLS ClientHello precedes any application bytes");
        await WriteFrameAsync(network, new { Type = "Accepted", Text = "Old peer", DeviceBrowsing = true }, token);
        await ExpectTlsFailureAsync(outgoing);
        Check(approvals == 0 && sessions == 0, "Plaintext peers cannot reach approval or start a session");

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = host.ConnectAsync((IPEndPoint)listener.LocalEndpoint, cancel.Token);
        using var stalled = await listener.AcceptTcpClientAsync(token);
        await stalled.GetStream().ReadExactlyAsync(header, token);
        cancel.Cancel();
        try { await pending.WaitAsync(token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return; }
        throw new InvalidOperationException("The stalled TLS handshake did not cancel.");
    }

    private static async Task PendingApprovalAsync(bool withdraw, CancellationToken token)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decision = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var settings = new ShareSettings();
        int sessions = 0;
        await using var host = new HostService(async (_, _, pending) =>
        {
            entered.SetResult();
            try { return await decision.Task.WaitAsync(pending); }
            finally { if (pending.IsCancellationRequested) cancelled.TrySetResult(); }
        }, async peer => { Interlocked.Increment(ref sessions); await peer.Completion; }, 0, () => settings);
        using var raw = new TcpClient();
        await raw.ConnectAsync(IPAddress.Loopback, host.Port, token);
        using var tls = new SslStream(raw.GetStream());
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = withdraw && !OperatingSystem.IsMacOS() ? SslProtocols.Tls12 | SslProtocols.Tls13 : SslProtocols.Tls12,
            RemoteCertificateValidationCallback = (_, cert, _, _) => cert != null
        }, token);
        Check(tls.IsEncrypted && tls.SslProtocol is (SslProtocols.Tls12 or SslProtocols.Tls13) &&
            tls.NegotiatedCipherSuite.ToString().Contains("GCM", StringComparison.Ordinal) &&
            tls.NegotiatedCipherSuite.ToString().Contains("AES", StringComparison.Ordinal), "Negotiated AES-GCM");
        await WriteFrameAsync(tls, Hello(Release), token);
        await entered.Task.WaitAsync(token);
        if (withdraw)
        {
            // Keep TCP open: the TLS close_notify must itself dismiss the approval dialog.
            await tls.ShutdownAsync().WaitAsync(token);
            await cancelled.Task.WaitAsync(token);
            Check(sessions == 0, "Withdrawing approval never opens the file browser");
            return;
        }

        settings = new() { SharedFoldersOnly = true };
        decision.SetResult(true);
        using var accepted = await ReadFrameAsync(tls, token);
        Check(accepted.RootElement.GetProperty("Type").GetString() == "Accepted" &&
            accepted.RootElement.GetProperty("SharedFoldersOnly").GetBoolean(), "Accepted uses settings at approval time");
        Check(accepted.RootElement.GetProperty("AppVersion").GetString() == Release, "Accepted advertises the host release");
        await WriteFrameAsync(tls, new { Type = "List", Path = FileLocations.Home }, token);
        using var listing = await ReadFrameAsync(tls, token);
        Check(listing.RootElement.GetProperty("Type").GetString() == "Listing" &&
            listing.RootElement.GetProperty("Entries").GetArrayLength() == 0, "Session reuses the established TLS stream");
    }

    private static async Task WriteFrameAsync(Stream stream, object frame, CancellationToken token)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(frame, new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
        var bytes = new byte[4 + data.Length];
        BinaryPrimitives.WriteInt32BigEndian(bytes, data.Length);
        data.CopyTo(bytes, 4);
        await stream.WriteAsync(bytes, token);
    }

    private static async Task<JsonDocument> ReadFrameAsync(Stream stream, CancellationToken token)
    {
        var prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, token);
        int length = BinaryPrimitives.ReadInt32BigEndian(prefix);
        Check(length is > 0 and < 4096, "Expected a small control frame");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, token);
        return JsonDocument.Parse(body);
    }

    private static async Task ExpectTlsFailureAsync(Task handshake)
    {
        try { await handshake; }
        catch (Exception ex) when (ex is AuthenticationException or IOException) { return; }
        throw new InvalidOperationException("The incompatible handshake succeeded.");
    }

    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException($"TLS test failed: {message}");
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleShare.Services;

public sealed class HostService : IAsyncDisposable
{
    public const int DefaultPort = 45831;
    public Guid Instance { get; } = Guid.NewGuid();
    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    private readonly TcpListener listener;
    private readonly CancellationTokenSource stopping = new();
    private readonly Func<string, string, CancellationToken, Task<bool>> approve;
    private readonly Func<PeerSession, Task> showSession;
    private readonly Func<ShareSettings> getSettings;
    private readonly EncryptedTransport transport = new();
    private readonly Task accepting;
    private int occupied;

    public HostService(Func<string, string, CancellationToken, Task<bool>> approve,
        Func<PeerSession, Task> showSession, int port = DefaultPort, Func<ShareSettings>? getSettings = null)
    {
        this.approve = approve;
        this.showSession = showSession;
        this.getSettings = getSettings ?? (() => new ShareSettings());
        listener = CreateListener(port);
        try { listener.Start(); }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse && port != 0)
        {
            listener.Stop();
            listener = CreateListener(0);
            listener.Start();
        }
        Console.WriteLine($"Listening on TCP {Port}.");
        accepting = Task.Run(AcceptAsync);
    }

    private static TcpListener CreateListener(int port)
    {
        if (!Socket.OSSupportsIPv6) return new(IPAddress.Any, port);
        var listener = new TcpListener(IPAddress.IPv6Any, port);
        listener.Server.DualMode = true;
        return listener;
    }

    private async Task AcceptAsync()
    {
        var clients = new List<Task>();
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(stopping.Token);
                clients.RemoveAll(t => t.IsCompleted);
                if (clients.Count >= 8) client.Dispose();
                else clients.Add(HandleIncomingAsync(client));
            }
        }
        catch (Exception) when (stopping.IsCancellationRequested) { }
        finally { await Task.WhenAll(clients); }
    }

    private async Task HandleIncomingAsync(TcpClient client)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token))
        {
            bool reserved = false;
            try
            {
                client.NoDelay = true;
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                using var stream = new SslStream(client.GetStream());
                await transport.AuthenticateServerAsync(stream, timeout.Token);
                var hello = await Wire.ReadAsync(stream, timeout.Token, 4096);
                if (hello.Type != Wire.Hello || !Wire.ValidName(hello.Text) || hello.Instance == Guid.Empty)
                    throw new InvalidDataException("Unrecognized connection request.");
                if (hello.AppVersion != AppVersion.Current)
                {
                    await Wire.WriteAsync(stream, new("Declined", Text: AppVersion.Mismatch(hello.AppVersion, AppVersion.Current)), timeout.Token);
                    return;
                }
                if (!hello.DeviceBrowsing)
                {
                    await Wire.WriteAsync(stream, new("Declined", Text: "Update SimpleShare on both devices to use device browsing."), timeout.Token);
                    return;
                }
                reserved = hello.Instance != Instance && Interlocked.CompareExchange(ref occupied, 1, 0) == 0;
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                var address = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
                if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
                if (!reserved || !await AwaitApprovalAsync(stream, hello.Text, address.ToString(), timeout.Token))
                {
                    var reason = hello.Instance == Instance ? "This is your device." :
                        reserved ? "Connection declined." : "The device is busy.";
                    await Wire.WriteAsync(stream, new("Declined", Text: reason), timeout.Token);
                    return;
                }
                var localSettings = SnapshotSettings();
                await Wire.WriteAsync(stream, new("Accepted", Text: Environment.MachineName, DeviceBrowsing: true,
                    SharedFoldersOnly: localSettings.SharedFoldersOnly, AppVersion: AppVersion.Current), timeout.Token);
                timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                await RunSessionAsync(client, stream, hello.Text, localSettings, hello.SharedFoldersOnly, timeout.Token);
            }
            catch (Exception ex) { Console.WriteLine($"Incoming connection ended: {ex.Message}"); }
            finally { if (reserved) Interlocked.Exchange(ref occupied, 0); }
        }
    }

    private ShareSettings SnapshotSettings()
    {
        var current = getSettings();
        return current with { SharedFolders = (string[])current.SharedFolders.Clone() };
    }

    private async Task<bool> AwaitApprovalAsync(SslStream stream, string name, string address, CancellationToken token)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
        var approval = approve(name, address, waiting.Token).WaitAsync(waiting.Token);
        if (approval.IsCompleted) return await approval;
        // No application bytes are legal until Accepted. Read TLS, not the underlying socket,
        // so post-handshake control records do not dismiss the dialog and close_notify does.
        Task<int> withdrawn;
        try
        {
            withdrawn = stream.ReadAsync(new byte[1].AsMemory(), waiting.Token).AsTask();
            await Task.WhenAny(approval, withdrawn);
        }
        finally { waiting.Cancel(); }
        // Join the read before handing the stream to PeerSession. EOF or an early byte wins
        // even if approval completed at the same time.
        try { await withdrawn; }
        catch (OperationCanceledException) { return await approval; }
        throw new IOException("The connection request was withdrawn.");
    }

    public async Task ConnectAsync(IPEndPoint endpoint, CancellationToken token)
    {
        if (Interlocked.CompareExchange(ref occupied, 1, 0) != 0) throw new IOException("Another connection is active.");
        try
        {
            using var client = new TcpClient(endpoint.AddressFamily) { NoDelay = true };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, stopping.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await client.ConnectAsync(endpoint.Address, endpoint.Port, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!token.IsCancellationRequested && !stopping.IsCancellationRequested)
            {
                throw new IOException($"TCP connection to {endpoint} timed out before approval. Check the listening port and firewall on the other device.", ex);
            }
            catch (SocketException ex)
            {
                throw new IOException($"Could not connect to {endpoint} over TCP ({ex.SocketErrorCode}). Check the listening port and firewall on the other device.", ex);
            }
            using var stream = new SslStream(client.GetStream());
            await EncryptedTransport.AuthenticateClientAsync(stream, endpoint.Address.ToString(), timeout.Token).ConfigureAwait(false);
            var localSettings = SnapshotSettings();
            await Wire.WriteAsync(stream, new(Wire.Hello, Text: Environment.MachineName, Instance: Instance, DeviceBrowsing: true,
                SharedFoldersOnly: localSettings.SharedFoldersOnly, AppVersion: AppVersion.Current), timeout.Token).ConfigureAwait(false);
            timeout.CancelAfter(TimeSpan.FromSeconds(50));
            var response = await Wire.ReadAsync(stream, timeout.Token, 4096).ConfigureAwait(false);
            if (response.Type == "Declined") throw new IOException(response.Text);
            if (response.Type != "Accepted" || !Wire.ValidName(response.Text)) throw new IOException("Invalid connection response.");
            if (response.AppVersion != AppVersion.Current) throw new IOException(AppVersion.Mismatch(AppVersion.Current, response.AppVersion));
            if (!response.DeviceBrowsing) throw new IOException($"Update SimpleShare on {response.Text} to use device browsing.");
            timeout.CancelAfter(Timeout.InfiniteTimeSpan);
            await RunSessionAsync(client, stream, response.Text, localSettings, response.SharedFoldersOnly, timeout.Token).ConfigureAwait(false);
        }
        finally { Interlocked.Exchange(ref occupied, 0); }
    }

    private async Task RunSessionAsync(TcpClient client, SslStream stream, string name, ShareSettings localSettings,
        bool remoteSharedFoldersOnly, CancellationToken token)
    {
        using var registration = token.Register(client.Dispose);
        await using var session = new PeerSession(client, stream, name, localSettings, remoteSharedFoldersOnly);
        await showSession(session).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        stopping.Cancel();
        listener.Stop();
        try { await accepting.ConfigureAwait(false); }
        finally
        {
            transport.Dispose();
            stopping.Dispose();
        }
    }
}

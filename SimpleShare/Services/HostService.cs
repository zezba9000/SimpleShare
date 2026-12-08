using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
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
    private readonly Task accepting;
    private int occupied;

    public HostService(Func<string, string, CancellationToken, Task<bool>> approve,
        Func<PeerSession, Task> showSession, int port = DefaultPort)
    {
        this.approve = approve;
        this.showSession = showSession;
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
                var stream = client.GetStream();
                var hello = await Wire.ReadAsync(stream, timeout.Token, 4096);
                if (hello.Type != Wire.Hello || !Wire.ValidName(hello.Text) || hello.Instance == Guid.Empty)
                    throw new InvalidDataException("Unrecognized connection request.");
                if (!hello.DeviceBrowsing)
                {
                    await Wire.WriteAsync(stream, new("Declined", Text: "Update SimpleShare on both devices to use device browsing."), timeout.Token);
                    return;
                }
                reserved = hello.Instance != Instance && Interlocked.CompareExchange(ref occupied, 1, 0) == 0;
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                var address = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
                if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
                if (!reserved || !await AwaitApprovalAsync(client, hello.Text, address.ToString(), timeout.Token))
                {
                    var reason = hello.Instance == Instance ? "This is your device." :
                        reserved ? "Connection declined." : "The device is busy.";
                    await Wire.WriteAsync(stream, new("Declined", Text: reason), timeout.Token);
                    return;
                }
                await Wire.WriteAsync(stream, new("Accepted", Text: Environment.MachineName, DeviceBrowsing: true), timeout.Token);
                await RunSessionAsync(client, hello.Text);
            }
            catch (Exception ex) { Console.WriteLine($"Incoming connection ended: {ex.Message}"); }
            finally { if (reserved) Interlocked.Exchange(ref occupied, 0); }
        }
    }

    private async Task<bool> AwaitApprovalAsync(TcpClient client, string name, string address, CancellationToken token)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
        var approval = approve(name, address, waiting.Token);
        // A peer waiting for approval sends no further data. Detect withdrawal while the dialog is open.
        var withdrawn = client.Client.ReceiveAsync(new byte[1], SocketFlags.Peek, waiting.Token).AsTask();
        try
        {
            if (await Task.WhenAny(approval, withdrawn) == withdrawn)
                throw new IOException("The connection request was withdrawn.");
            return await approval;
        }
        finally
        {
            waiting.Cancel();
            try { await withdrawn; } catch (Exception) when (waiting.IsCancellationRequested) { }
            try { await approval; } catch (OperationCanceledException) when (waiting.IsCancellationRequested) { }
        }
    }

    public async Task ConnectAsync(IPEndPoint endpoint, CancellationToken token)
    {
        if (Interlocked.CompareExchange(ref occupied, 1, 0) != 0) throw new IOException("Another connection is active.");
        try
        {
            using var client = new TcpClient(endpoint.AddressFamily) { NoDelay = true };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, stopping.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(endpoint.Address, endpoint.Port, timeout.Token).ConfigureAwait(false);
            var stream = client.GetStream();
            await Wire.WriteAsync(stream, new(Wire.Hello, Text: Environment.MachineName, Instance: Instance, DeviceBrowsing: true), timeout.Token).ConfigureAwait(false);
            timeout.CancelAfter(TimeSpan.FromSeconds(50));
            var response = await Wire.ReadAsync(stream, timeout.Token, 4096).ConfigureAwait(false);
            if (response.Type == "Declined") throw new IOException(response.Text);
            if (response.Type != "Accepted" || !Wire.ValidName(response.Text)) throw new IOException("Invalid connection response.");
            if (!response.DeviceBrowsing) throw new IOException($"Update SimpleShare on {response.Text} to use device browsing.");
            await RunSessionAsync(client, response.Text).ConfigureAwait(false);
        }
        finally { Interlocked.Exchange(ref occupied, 0); }
    }

    private async Task RunSessionAsync(TcpClient client, string name)
    {
        using var registration = stopping.Token.Register(client.Dispose);
        await using var session = new PeerSession(client, name);
        await showSession(session).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        stopping.Cancel();
        listener.Stop();
        await accepting.ConfigureAwait(false);
        stopping.Dispose();
    }
}

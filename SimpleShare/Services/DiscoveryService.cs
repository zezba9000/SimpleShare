using System;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleShare.Services;

public sealed record DeviceInfo(Guid Id, string Name, IPEndPoint Endpoint);

public sealed class DiscoveryService : IAsyncDisposable
{
    public const int DiscoveryPort = 45830;
    private sealed record Beacon(string Protocol, Guid Id, string Name, int Port);
    private readonly UdpClient socket = new(AddressFamily.InterNetwork);
    private readonly CancellationTokenSource stopping = new();
    private readonly Task running;

    public DiscoveryService(Guid id, int port, Action<DeviceInfo> seen, Action<string> error)
    {
        try
        {
            socket.Client.ExclusiveAddressUse = false;
            socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.EnableBroadcast = true;
            socket.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
        }
        catch { socket.Dispose(); stopping.Dispose(); throw; }
        var beacon = JsonSerializer.SerializeToUtf8Bytes(new Beacon(Wire.Hello, id, Environment.MachineName, port));
        running = Task.WhenAll(Task.Run(() => BroadcastAsync(beacon, error)), Task.Run(() => ListenAsync(id, seen, error)));
    }

    private async Task BroadcastAsync(byte[] beacon, Action<string> error)
    {
        var destination = new IPEndPoint(IPAddress.Broadcast, DiscoveryPort);
        while (!stopping.IsCancellationRequested)
        {
            try { await socket.SendAsync(beacon, destination, stopping.Token); }
            catch (SocketException ex) { error(ex.Message); }
            await Task.Delay(TimeSpan.FromSeconds(3), stopping.Token);
        }
    }

    private async Task ListenAsync(Guid id, Action<DeviceInfo> seen, Action<string> error)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                var packet = await socket.ReceiveAsync(stopping.Token);
                if (packet.Buffer.Length > 1024) continue;
                var beacon = JsonSerializer.Deserialize<Beacon>(packet.Buffer);
                if (beacon?.Protocol != Wire.Hello || beacon.Id == id || beacon.Id == Guid.Empty ||
                    !Wire.ValidName(beacon.Name) || beacon.Port is < 1 or > 65535) continue;
                seen(new(beacon.Id, beacon.Name, new(packet.RemoteEndPoint.Address, beacon.Port)));
            }
            catch (JsonException) { }
            catch (SocketException ex)
            {
                error(ex.Message);
                await Task.Delay(1000, stopping.Token);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        stopping.Cancel();
        socket.Dispose();
        try { await running.ConfigureAwait(false); }
        catch (Exception) when (stopping.IsCancellationRequested) { }
        stopping.Dispose();
    }
}

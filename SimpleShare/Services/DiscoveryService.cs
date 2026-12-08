using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleShare.Services;

public sealed record DeviceInfo(Guid Id, string Name, IPEndPoint Endpoint);

public sealed class DiscoveryService : IAsyncDisposable
{
    public const int DiscoveryPort = 45830;
    private sealed record Beacon(string Protocol, Guid Id, string Name, int Port, bool IsReply = false);
    private readonly UdpClient socket = new(AddressFamily.InterNetwork);
    private readonly CancellationTokenSource stopping = new();
    private readonly Task running;
    public int Port => ((IPEndPoint)socket.Client.LocalEndPoint!).Port;

    public DiscoveryService(Guid id, int port, Action<DeviceInfo> seen, Action<string> error, IPEndPoint? listen = null)
    {
        try
        {
            socket.Client.ExclusiveAddressUse = false;
            socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.EnableBroadcast = true;
            socket.Client.Bind(listen ?? new IPEndPoint(IPAddress.Any, DiscoveryPort));
        }
        catch { socket.Dispose(); stopping.Dispose(); throw; }
        var presence = new Beacon(Wire.Hello, id, Environment.MachineName, port);
        var beacon = JsonSerializer.SerializeToUtf8Bytes(presence);
        var reply = JsonSerializer.SerializeToUtf8Bytes(presence with { IsReply = true });
        running = Task.WhenAll(Task.Run(() => BroadcastAsync(beacon, listen?.Address, error)),
            Task.Run(() => ListenAsync(id, reply, seen, error)));
    }

    private static HashSet<IPAddress> BroadcastAddresses()
    {
        var addresses = new HashSet<IPAddress> { IPAddress.Broadcast };
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            foreach (var address in adapter.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.AddressFamily != AddressFamily.InterNetwork || address.PrefixLength is < 1 or > 30) continue;
                var bytes = address.Address.GetAddressBytes();
                var mask = address.IPv4Mask.GetAddressBytes();
                for (int i = 0; i < bytes.Length; i++) bytes[i] |= (byte)~mask[i];
                addresses.Add(new IPAddress(bytes));
            }
        }
        return addresses;
    }

    private async Task BroadcastAsync(byte[] beacon, IPAddress? bindAddress, Action<string> error)
    {
        var port = Port;
        while (!stopping.IsCancellationRequested)
        {
            HashSet<IPAddress> addresses;
            try
            {
                addresses = bindAddress != null && IPAddress.IsLoopback(bindAddress)
                    ? new HashSet<IPAddress> { bindAddress } : BroadcastAddresses();
            }
            catch (NetworkInformationException ex)
            {
                error(ex.Message);
                addresses = [IPAddress.Broadcast];
            }
            foreach (var address in addresses)
            {
                try { await socket.SendAsync(beacon, new IPEndPoint(address, port), stopping.Token); }
                catch (SocketException ex) { error(ex.Message); }
            }
            await Task.Delay(TimeSpan.FromSeconds(3), stopping.Token);
        }
    }

    private async Task ListenAsync(Guid id, byte[] reply, Action<DeviceInfo> seen, Action<string> error)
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
                if (!beacon.IsReply)
                    await socket.SendAsync(reply, packet.RemoteEndPoint, stopping.Token);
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

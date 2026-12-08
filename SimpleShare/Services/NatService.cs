using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Open.Nat;
using Reign;

namespace SimpleShare.Services;

public static class NatService
{
    public static async Task ListenAsync(int port, Action<string> status, CancellationToken token)
    {
        OpenedNATDevice? router = null;
        try
        {
            router = await NATUtils.OpenPortAsync(true, false, port, 600, "SimpleShare", token);
            while (true)
            {
                status($"Internet address  {new IPEndPoint(router.externalAddress, router.PublicTcpPort)}");
                int seconds = router.TcpLeaseSeconds;
                await Task.Delay(seconds <= 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(Math.Max(1, seconds / 2)), token);
                var renewal = new Mapping(Protocol.Tcp, port, router.PublicTcpPort, 600, "SimpleShare");
                await router.device.CreatePortMapAsync(renewal);
                router.PublicTcpPort = renewal.PublicPort;
                router.TcpLeaseSeconds = renewal.Lifetime;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Console.WriteLine($"Router mapping failed: {ex.Message}");
            status("Automatic port forwarding is unavailable. Direct connections can still use a reachable IP and port.");
        }
        finally
        {
            if (router != null)
            {
                try { await NATUtils.ClosePortAsync(router); }
                catch (Exception ex) { Console.WriteLine($"Port mapping cleanup: {ex.Message}"); }
            }
        }
    }
}

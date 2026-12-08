using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SimpleShare.Services;
using SimpleShare.Views;

namespace SimpleShare;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<DeviceInfo> devices = [];
    private readonly Dictionary<Guid, DateTime> lastSeen = [];
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly CancellationTokenSource lifetime = new();
    private ShareSettings settings = new();
    private HostService? host;
    private DiscoveryService? discovery;
    private PeerSession? session;
    private CancellationTokenSource? connecting, mapping;
    private Task mappingTask = Task.CompletedTask, startup = Task.CompletedTask;
    private bool working, localChanged, closing, closed;

    public MainWindow()
    {
        InitializeComponent();
        Devices.ItemsSource = devices;
        DeviceName.Text = Environment.MachineName;
        LocalPane.Configure(local: true);
        RemotePane.Configure(local: false);
        LocalPane.BrowseRequested += BrowseLocal;
        LocalPane.Navigate += path => Navigate(LocalPane, path);
        RemotePane.Navigate += path => Navigate(RemotePane, path);
        timer.Tick += Tick;
        Opened += (_, _) => startup = StartAsync();
        Closing += OnClosing;
    }

    private async Task StartAsync()
    {
        Lobby.IsEnabled = SettingsButton.IsEnabled = false;
        try
        {
            string message = "Ready to connect.";
            try { settings = await Task.Run(ShareSettings.LoadAsync); }
            catch (Exception ex) { message = $"Check your shared folder in Settings. {ex.Message}"; }
            if (closing) return;
            UpdateSettings();
            host = new HostService(ApproveAsync, ShowSessionAsync, approveDrives: ApproveDriveAccessAsync);
            try
            {
                discovery = new DiscoveryService(host.Instance, host.Port,
                    peer => Dispatcher.UIThread.Post(() => Seen(peer)),
                    error => Dispatcher.UIThread.Post(() => SetStatus($"Local discovery: {error}")));
            }
            catch (SocketException ex) { message = $"Discovery unavailable. Connect by IP. {ex.Message}"; }
            ApplyInternetMode();
            int port = host.Port;
            LocalAddress.Text = await Task.Run(() => GetAddresses(port));
            if (closing) return;
            Lobby.IsEnabled = SettingsButton.IsEnabled = true;
            timer.Start();
            SetStatus(message);
        }
        catch (Exception ex) { SetStatus($"Startup failed. {ex.Message}"); }
    }

    private static string GetAddresses(int port)
    {
        var addresses = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(a => new IPEndPoint(a.Address, port).ToString()).Distinct().Take(4);
        return string.Join(Environment.NewLine, addresses.DefaultIfEmpty($"TCP port {port}"));
    }

    private void SetStatus(string text) => Status.Text = text;

    private void Seen(DeviceInfo peer)
    {
        if (closing) return;
        if (!lastSeen.ContainsKey(peer.Id))
        {
            if (devices.Count >= 256) return;
            devices.Add(peer);
            Console.WriteLine($"Discovered {peer.Name} at {peer.Endpoint}.");
        }
        else
        {
            var old = devices.First(d => d.Id == peer.Id);
            if (old != peer) devices[devices.IndexOf(old)] = peer;
        }
        lastSeen[peer.Id] = DateTime.UtcNow;
        NoDevices.IsVisible = false;
    }

    private void Tick(object? sender, EventArgs e)
    {
        foreach (var peer in devices.Where(p => DateTime.UtcNow - lastSeen[p.Id] > TimeSpan.FromSeconds(15)).ToArray())
        {
            devices.Remove(peer);
            lastSeen.Remove(peer.Id);
        }
        NoDevices.IsVisible = devices.Count == 0;
        if (localChanged && !working && session != null)
        {
            localChanged = false;
            Navigate(LocalPane, LocalPane.CurrentPath);
        }
    }

    private void UpdateSettings()
    {
        SharePath.Text = settings.Folder;
        AutoAccept.IsChecked = settings.AutoAccept;
        InternetMode.IsChecked = settings.InternetMode;
        AcceptSummary.Text = settings.AutoAccept ? "Auto-accept is on." : "Connection requests require approval.";
    }

    private void ToggleSettings(object? sender, RoutedEventArgs e)
    {
        SettingsPage.IsVisible = !SettingsPage.IsVisible;
        Lobby.IsVisible = !SettingsPage.IsVisible;
        SettingsButton.Content = SettingsPage.IsVisible ? "Back to devices" : "Settings";
    }

    private async void ChooseFolder(object? sender, RoutedEventArgs e)
    {
        try
        {
            var choices = await StorageProvider.OpenFolderPickerAsync(new() { Title = "Choose your shared folder" });
            if (choices.FirstOrDefault()?.TryGetLocalPath() is not string path) return;
            await Task.Run(() => new SharedFolder(path));
            await SaveSettingsAsync(settings with { Folder = path });
        }
        catch (Exception ex) { SetStatus(ex.Message); }
    }

    private async void SaveOptions(object? sender, RoutedEventArgs e) =>
        await SaveSettingsAsync(settings with { AutoAccept = AutoAccept.IsChecked == true, InternetMode = InternetMode.IsChecked == true });

    private async Task SaveSettingsAsync(ShareSettings updated)
    {
        SettingsPage.IsEnabled = SettingsButton.IsEnabled = false;
        try
        {
            await Task.Run(updated.SaveAsync);
            settings = updated;
            if (!settings.InternetMode) await StopMappingAsync();
            ApplyInternetMode();
            SetStatus("Settings saved.");
        }
        catch (Exception ex) { SetStatus($"Could not save settings. {ex.Message}"); }
        finally
        {
            UpdateSettings();
            SettingsPage.IsEnabled = SettingsButton.IsEnabled = true;
        }
    }

    private void ApplyInternetMode()
    {
        if (settings.InternetMode) StartMapping();
        else RouterState.Text = "Router port forwarding is off.";
    }

    private void StartMapping()
    {
        if (closing || host is null || (mapping != null && !mappingTask.IsCompleted)) return;
        mapping?.Dispose();
        var source = mapping = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        int port = host.Port;
        RouterState.Text = "Requesting a router port mapping…";
        mappingTask = Task.Run(() => NatService.ListenAsync(port,
            message => Dispatcher.UIThread.Post(() => { if (mapping == source) RouterState.Text = message; }), source.Token));
    }

    private async Task StopMappingAsync()
    {
        var source = mapping;
        if (source is null) return;
        mapping = null;
        source.Cancel();
        await mappingTask;
        source.Dispose();
    }

    private Task<SharedFolder?> ApproveAsync(string name, string address, CancellationToken token) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (closing || token.IsCancellationRequested) return null;
            string path = settings.Folder;
            if (!settings.AutoAccept)
            {
                var dialog = new RequestDialog(name, address, path);
                using var cancel = token.Register(() => Dispatcher.UIThread.Post(() => { if (dialog.IsVisible) dialog.Close(false); }));
                if (!await dialog.ShowDialog<bool>(this)) return null;
            }
            token.ThrowIfCancellationRequested();
            try { return await Task.Run(() => new SharedFolder(path), token); }
            catch (Exception ex) { SetStatus(ex.Message); return null; }
        });

    private Task<bool> ApproveDriveAccessAsync(string name, CancellationToken token) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (closing || token.IsCancellationRequested) return false;
            var dialog = RequestDialog.ForDriveAccess(name);
            using var cancel = token.Register(() => Dispatcher.UIThread.Post(() => { if (dialog.IsVisible) dialog.Close(false); }));
            return await dialog.ShowDialog<bool>(this) && !token.IsCancellationRequested;
        });

    private void DeviceSelected(object? sender, SelectionChangedEventArgs e) => NearbyConnect.IsEnabled = Devices.SelectedItem != null;
    private void ConnectNearby(object? sender, RoutedEventArgs e)
    {
        if (Devices.SelectedItem is DeviceInfo peer) Connect(peer.Endpoint);
    }
    private void ConnectDirect(object? sender, RoutedEventArgs e) => ConnectAddress();
    private void AddressKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) ConnectAddress();
    }

    private void ConnectAddress()
    {
        var text = Address.Text?.Trim();
        IPEndPoint? endpoint;
        if (IPAddress.TryParse(text, out var ip)) endpoint = new(ip, HostService.DefaultPort);
        else if (text == null || !IPEndPoint.TryParse(text, out endpoint) || endpoint.Port == 0)
        {
            SetStatus("Enter an IP address, optionally followed by a port.");
            return;
        }
        if (endpoint.Address.AddressFamily == AddressFamily.InterNetwork && !IsLocalAddress(endpoint.Address)) StartMapping();
        Connect(endpoint);
    }

    private static bool IsLocalAddress(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return IPAddress.IsLoopback(address) || bytes[0] == 10 || (bytes[0] == 192 && bytes[1] == 168) ||
            (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) || (bytes[0] == 169 && bytes[1] == 254);
    }

    private async void Connect(IPEndPoint endpoint)
    {
        if (host == null || connecting != null || session != null) return;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        connecting = attempt;
        Lobby.IsEnabled = SettingsButton.IsEnabled = false;
        CancelConnect.IsVisible = true;
        SetStatus($"Requesting a connection to {endpoint}…");
        try
        {
            var path = settings.Folder;
            var folder = await Task.Run(() => new SharedFolder(path), attempt.Token);
            await host.ConnectAsync(endpoint, folder, attempt.Token);
        }
        catch (OperationCanceledException) { SetStatus(attempt.IsCancellationRequested ? "Request cancelled." : "Connection request timed out."); }
        catch (Exception ex) { SetStatus(ex.Message); }
        finally
        {
            connecting = null;
            CancelConnect.IsVisible = false;
            Lobby.IsEnabled = SettingsButton.IsEnabled = true;
            if (!settings.InternetMode && mapping != null) { await StopMappingAsync(); ApplyInternetMode(); }
        }
    }

    private void CancelRequest(object? sender, RoutedEventArgs e) => connecting?.Cancel();

    private Task ShowSessionAsync(PeerSession peer) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        if (closing) return;
        session = peer;
        Browser.IsVisible = true;
        Lobby.IsVisible = SettingsPage.IsVisible = SettingsButton.IsVisible = CancelConnect.IsVisible = false;
        SessionTitle.Text = $"Connected to {peer.PeerName}";
        SettingsButton.Content = "Settings";
        TransferBar.Value = 0;
        LocalPane.Display(DriveLocations.Root, []);
        RemotePane.Display("", []);
        void Report(TransferProgress p) => Dispatcher.UIThread.Post(() =>
        {
            if (session != peer) return;
            TransferBar.Value = p.Total == 0 ? 100 : 100d * p.Bytes / p.Total;
            SetStatus($"{(p.Sending ? "Sending" : "Receiving")} {p.Path} · {p.Bytes:N0} / {p.Total:N0} bytes");
        });
        void Changed() => Dispatcher.UIThread.Post(() => { if (session == peer) localChanged = true; });
        void Failed(string message) => Dispatcher.UIThread.Post(() => { if (session == peer) SetStatus(message); });
        peer.Progress += Report;
        peer.FilesChanged += Changed;
        peer.TransferFailed += Failed;
        SetStatus($"Connected to {peer.PeerName}.");
        try
        {
            await WorkAsync(peer, () => RefreshBothAsync(peer));
            SetStatus(await peer.Completion);
        }
        finally
        {
            peer.Progress -= Report;
            peer.FilesChanged -= Changed;
            peer.TransferFailed -= Failed;
            session = null;
            localChanged = working = false;
            Browser.IsVisible = false;
            Lobby.IsVisible = SettingsButton.IsVisible = true;
        }
    });

    private async Task LoadPaneAsync(PeerSession peer, FilePane pane, string path)
    {
        FileEntry[] entries;
        if (pane == LocalPane)
            entries = await Task.Run(() => path == DriveLocations.Root
                ? DriveLocations.Discover().List() : new SharedFolder(path).List("", lifetime.Token));
        else
        {
            if (path == DriveLocations.Root)
            {
                if (!peer.PeerSupportsDrives) throw new IOException($"Update SimpleShare on {peer.PeerName} and reconnect to browse its drives.");
                SetStatus($"Requesting drives from {peer.PeerName}…");
            }
            entries = await peer.ListRemoteAsync(path);
            if (path == DriveLocations.Root && session == peer) SetStatus($"Opened drives on {peer.PeerName}.");
        }
        if (session == peer) pane.Display(path, entries);
    }

    private Task RefreshBothAsync(PeerSession peer) => Task.WhenAll(
        LoadPaneAsync(peer, LocalPane, LocalPane.CurrentPath), LoadPaneAsync(peer, RemotePane, RemotePane.CurrentPath));

    private async Task WorkAsync(PeerSession peer, Func<Task> action)
    {
        if (working) return;
        working = true;
        Panes.IsEnabled = CopyActions.IsEnabled = false;
        try { await action(); }
        catch (Exception ex) { if (session == peer) SetStatus(ex.Message); }
        finally
        {
            if (session == peer)
            {
                working = false;
                Panes.IsEnabled = CopyActions.IsEnabled = true;
            }
        }
    }

    private async void Navigate(FilePane pane, string path)
    {
        if (session is { } peer) await WorkAsync(peer, () => LoadPaneAsync(peer, pane, path));
    }

    private async void BrowseLocal()
    {
        if (session is not { } peer) return;
        await WorkAsync(peer, async () =>
        {
            var choices = await StorageProvider.OpenFolderPickerAsync(new()
            {
                Title = "Browse local files",
                SuggestedStartLocation = LocalPane.CurrentPath == DriveLocations.Root ? null :
                    await StorageProvider.TryGetFolderFromPathAsync(LocalPane.CurrentPath)
            });
            if (session == peer && choices.FirstOrDefault()?.TryGetLocalPath() is string path)
                await LoadPaneAsync(peer, LocalPane, path);
        });
    }
    private async void Refresh(object? sender, RoutedEventArgs e)
    {
        if (session is { } peer) await WorkAsync(peer, () => RefreshBothAsync(peer));
    }
    private void SendSelection(object? sender, RoutedEventArgs e) => CopySelection(true);
    private void ReceiveSelection(object? sender, RoutedEventArgs e) => CopySelection(false);
    private async void CopySelection(bool upload)
    {
        if (session is not { } peer) return;
        if (LocalPane.CurrentPath == DriveLocations.Root || RemotePane.CurrentPath == DriveLocations.Root)
        {
            SetStatus("Open a drive in each pane that shows a drive list before copying.");
            return;
        }
        var source = upload ? LocalPane : RemotePane;
        var selected = source.Selected;
        if (selected.Length == 0) { SetStatus($"Select files or folders in the {(upload ? "local" : "remote")} pane."); return; }
        await WorkAsync(peer, async () =>
        {
            var remotePath = RemotePane.CurrentPath;
            try
            {
                await peer.CopyAsync(upload, upload ? "" : remotePath, upload ? remotePath : "", selected,
                    localRoot: LocalPane.CurrentPath);
            }
            finally { if (session == peer) await RefreshBothAsync(peer); }
            if (session == peer) SetStatus($"Copied {selected.Length} selected {(selected.Length == 1 ? "item" : "items")}.");
        });
    }

    private async void Disconnect(object? sender, RoutedEventArgs e)
    {
        if (session != null) await session.DisposeAsync();
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (closed) return;
        e.Cancel = true;
        if (closing) return;
        closing = true;
        IsEnabled = false;
        timer.Stop();
        lifetime.Cancel();
        try
        {
            await startup;
            if (host != null) await host.DisposeAsync();
            if (discovery != null) await discovery.DisposeAsync();
            await StopMappingAsync();
        }
        finally
        {
            lifetime.Dispose();
            closed = true;
            Dispatcher.UIThread.Post(Close);
        }
    }
}

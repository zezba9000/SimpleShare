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
using SimpleUpdate.Integrations;

namespace SimpleShare;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<DeviceInfo> devices = [];
    private readonly Dictionary<Guid, DateTime> lastSeen = [];
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly CancellationTokenSource lifetime = new();
    private volatile ShareSettings settings = new();
    private HostService? host;
    private DiscoveryService? discovery;
    private PeerSession? session;
    private CancellationTokenSource? connecting, mapping;
    private Task mappingTask = Task.CompletedTask, startup = Task.CompletedTask, settingsSave = Task.CompletedTask;
    private bool working, localChanged, closing, closed;

    public MainWindow()
    {
        InitializeComponent();
        Title += $" v{AppVersion.Current}";
        UpdateButton.Attach(this, Updates, "Restarting SimpleShare closes the active sharing session and interrupts any file transfers. Finish copying files before installing.");
        Devices.ItemsSource = devices;
        DeviceName.Text = Environment.MachineName;
        LocalPane.Configure(local: true);
        RemotePane.Configure(local: false);
        LocalPane.BrowseRequested += BrowseLocal;
        LocalPane.NavigationError += SetStatus;
        RemotePane.NavigationError += SetStatus;
        LocalPane.Navigate += path => Navigate(LocalPane, path);
        RemotePane.Navigate += path => Navigate(RemotePane, path);
        foreach (var pane in new[] { LocalPane, RemotePane })
        {
            pane.CutRequested += () => CutSelection(pane);
            pane.PasteRequested += () => ManageSelection(pane, move: true);
            pane.DeleteRequested += () => ManageSelection(pane, move: false);
            pane.NewFolderRequested += () => PromptForName(pane, rename: false);
            pane.RenameRequested += () => PromptForName(pane, rename: true);
        }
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
            catch (Exception ex)
            {
                settings = new() { SharedFoldersOnly = true };
                message = $"Could not load settings. No folders are shared. {ex.Message}";
            }
            if (closing) return;
            UpdateSettings();
            host = new HostService(ApproveAsync, ShowSessionAsync, getSettings: () => settings);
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
        AutoAccept.IsChecked = settings.AutoAccept;
        InternetMode.IsChecked = settings.InternetMode;
        FullAccess.IsChecked = !settings.SharedFoldersOnly;
        ShareFolders.IsChecked = settings.SharedFoldersOnly;
        FolderOptions.IsVisible = settings.SharedFoldersOnly;
        SharedPaths.ItemsSource = settings.SharedFolders;
        SharedPaths.IsVisible = settings.SharedFolders.Length != 0;
        RemoveFolder.IsEnabled = SharedPaths.SelectedItem != null;
        AccessDescription.Text = settings.SharedFoldersOnly
            ? "Peers can copy, move and permanently delete items inside these folders. An empty list shares nothing."
            : "Peers can copy, move and permanently delete items on all drives accessible to you.";
        AcceptSummary.Text = (settings.AutoAccept ? "Auto-accept is on. " : "Approval required. ") +
            (settings.SharedFoldersOnly ? $"Shared folders: {settings.SharedFolders.Length}." : "Full access to this device’s drives.");
    }

    private void ToggleSettings(object? sender, RoutedEventArgs e)
    {
        SettingsPage.IsVisible = !SettingsPage.IsVisible;
        Lobby.IsVisible = !SettingsPage.IsVisible;
        SettingsButton.Content = SettingsPage.IsVisible ? "Back to devices" : "Settings";
    }

    private async void SaveOptions(object? sender, RoutedEventArgs e)
    {
        var updated = settings with { AutoAccept = AutoAccept.IsChecked == true,
            InternetMode = InternetMode.IsChecked == true, SharedFoldersOnly = ShareFolders.IsChecked == true };
        if (updated != settings) await SaveSettingsAsync(updated);
    }

    private void SharedPathSelected(object? sender, SelectionChangedEventArgs e) =>
        RemoveFolder.IsEnabled = SharedPaths.SelectedItem != null;

    private async void AddSharedFolder(object? sender, RoutedEventArgs e)
    {
        SettingsPage.IsEnabled = SettingsButton.IsEnabled = false;
        try
        {
            var choices = await StorageProvider.OpenFolderPickerAsync(new() { Title = "Choose a folder to share" });
            using var folder = choices.FirstOrDefault();
            if (session != null || closing || folder == null) return;
            if (folder.TryGetLocalPath() is not string path) throw new IOException("Choose a local filesystem folder.");
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (settings.SharedFolders.Contains(path, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
            {
                SetStatus("That folder is already shared.");
                return;
            }
            await Task.Run(() => new SharedFolder(path, checkAncestors: true));
            if (session == null && !closing) await SaveSettingsAsync(settings with { SharedFolders = [.. settings.SharedFolders, path] });
        }
        catch (Exception ex) { SetStatus($"Could not add folder. {ex.Message}"); }
        finally { SettingsPage.IsEnabled = SettingsButton.IsEnabled = true; }
    }

    private async void RemoveSharedFolder(object? sender, RoutedEventArgs e)
    {
        if (SharedPaths.SelectedItem is string path)
            await SaveSettingsAsync(settings with { SharedFolders = settings.SharedFolders.Where(p => p != path).ToArray() });
    }

    private Task SaveSettingsAsync(ShareSettings updated) => settingsSave = PersistSettingsAsync(updated);

    private async Task PersistSettingsAsync(ShareSettings updated)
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

    private Task<bool> ApproveAsync(string name, string address, CancellationToken token) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            await settingsSave.WaitAsync(token);
            if (closing || token.IsCancellationRequested) return false;
            if (settings.AutoAccept) return true;
            var dialog = new RequestDialog(name, address, settings.SharedFoldersOnly);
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
            await host.ConnectAsync(endpoint, attempt.Token);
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
        LocalPane.SetDeviceName(Environment.MachineName);
        RemotePane.SetDeviceName(peer.PeerName, peer.RemoteRoot);
        LocalPane.Display(DriveLocations.Root, []);
        RemotePane.Display(peer.RemoteRoot, []);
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
            LocalPane.SetCut([]);
            RemotePane.SetCut([]);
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
        else entries = await peer.ListRemoteAsync(path);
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
        await WorkAsync(peer, () => ChooseLocalFolderAsync(peer, "Browse local files"));
    }

    private async Task<bool> ChooseLocalFolderAsync(PeerSession peer, string title)
    {
        var choices = await StorageProvider.OpenFolderPickerAsync(new()
        {
            Title = title,
            SuggestedStartLocation = LocalPane.CurrentPath == DriveLocations.Root ? null :
                await StorageProvider.TryGetFolderFromPathAsync(LocalPane.CurrentPath)
        });
        using var folder = choices.FirstOrDefault();
        if (session != peer || folder?.TryGetLocalPath() is not string path) return false;
        await LoadPaneAsync(peer, LocalPane, path);
        return session == peer;
    }
    private async void Refresh(object? sender, RoutedEventArgs e)
    {
        if (session is { } peer) await WorkAsync(peer, () => RefreshBothAsync(peer));
    }
    private string DeviceLabel(FilePane pane, PeerSession peer) =>
        pane == LocalPane ? "this PC" : $"the remote PC ({peer.PeerName})";

    private async void PromptForName(FilePane pane, bool rename)
    {
        if (working || session is not { } peer || pane.AtRoot) return;
        FileEntry? entry = null;
        if (rename)
        {
            if (pane.Selected is not [var selected]) return;
            entry = selected;
        }
        var directory = pane.CurrentPath;
        await WorkAsync(peer, async () =>
        {
            var dialog = new ItemNameDialog(DeviceLabel(pane, peer), entry);
            var name = await dialog.ShowDialog<string?>(this);
            if (session != peer || name == null || name == entry?.Name) return;
            if (pane == LocalPane)
                await Task.Run(() =>
                {
                    var folder = new SharedFolder(directory);
                    if (entry == null) folder.CreateNewFolder("", name);
                    else folder.Rename(entry.Name, entry.IsFolder, name);
                }, peer.SessionToken);
            else if (entry != null) await peer.RenameRemoteAsync(directory, entry, name);
            else await peer.CreateRemoteFolderAsync(directory, name);
            if (session != peer) return;
            if (entry != null && pane.CutDirectory == directory)
                pane.SetCut(pane.CutItems.Select(item => item.Name == entry.Name ? item with { Name = name } : item).ToArray());
            await LoadPaneAsync(peer, pane, directory);
            if (session == peer) SetStatus(entry == null
                ? $"Created “{name}” on {DeviceLabel(pane, peer)}."
                : $"Renamed “{entry.Name}” to “{name}” on {DeviceLabel(pane, peer)}.");
        });
    }

    private void CutSelection(FilePane pane)
    {
        if (working || session == null || pane.AtRoot) return;
        var items = pane.Selected;
        if (items.Length == 0) return;
        pane.SetCut(items);
        SetStatus($"Cut {items.Length} {(items.Length == 1 ? "item" : "items")}. Open another folder in the same pane and choose Paste.");
    }

    private async void ManageSelection(FilePane pane, bool move)
    {
        if (working || session is not { } peer || pane.AtRoot) return;
        var directory = pane.CurrentPath;
        var source = pane.CutDirectory;
        var items = move ? pane.CutItems : pane.Selected;
        if (items.Length == 0) return;
        if (move && directory == source)
        {
            SetStatus("Choose a different folder to paste into.");
            return;
        }
        await WorkAsync(peer, async () =>
        {
            var device = DeviceLabel(pane, peer);
            if (!move)
            {
                var selection = items.Length == 1 ? $"“{items[0].Name}”" : $"{items.Length} selected items";
                var dialog = new RequestDialog($"Permanently delete {selection} on {device}? This includes all folder contents and cannot be undone.");
                if (!await dialog.ShowDialog<bool>(this) || session != peer) return;
                pane.SetCut([]);
            }
            int completed = 0;
            try
            {
                foreach (var entry in items)
                {
                    SetStatus($"{(move ? "Moving" : "Deleting")} {completed + 1} of {items.Length} · {entry.Name}");
                    if (pane == LocalPane)
                    {
                        await Task.Run(() =>
                        {
                            var folder = new SharedFolder(directory);
                            if (move) new SharedFolder(source).MoveTo(entry.Name, entry.IsFolder, folder);
                            else folder.Delete(entry.Name, entry.IsFolder, peer.SessionToken);
                        }, peer.SessionToken);
                    }
                    else if (move) await peer.MoveRemoteAsync(source, entry, directory);
                    else await peer.DeleteRemoteAsync(directory, entry);
                    if (session != peer) return;
                    if (move) pane.FinishMove();
                    completed++;
                }
                SetStatus($"{(move ? "Moved" : "Deleted")} {completed} {(completed == 1 ? "item" : "items")} on {device}.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                if (session == peer) SetStatus($"Completed {completed} of {items.Length}. {ex.Message}");
            }
            finally
            {
                if (session == peer) await LoadPaneAsync(peer, pane, directory);
            }
        });
    }

    private void SendSelection(object? sender, RoutedEventArgs e) => CopySelection(true);
    private void ReceiveSelection(object? sender, RoutedEventArgs e) => CopySelection(false);
    private async void CopySelection(bool upload)
    {
        if (session is not { } peer) return;
        var source = upload ? LocalPane : RemotePane;
        var selected = source.Selected;
        if (source.CurrentPath == DriveLocations.Root || selected.Length == 0)
        {
            SetStatus($"Open a folder and select the files or folders to copy in the {(upload ? "local" : "remote")} pane.");
            return;
        }
        if (upload && RemotePane.CurrentPath == peer.RemoteRoot)
        {
            SetStatus("Open the destination folder on the remote PC.");
            return;
        }
        await WorkAsync(peer, async () =>
        {
            if (!upload && LocalPane.CurrentPath == DriveLocations.Root &&
                !await ChooseLocalFolderAsync(peer, "Choose where to save the selected remote items"))
                return;
            try { await peer.CopyAsync(upload, LocalPane.CurrentPath, RemotePane.CurrentPath, selected); }
            finally
            {
                var target = upload ? RemotePane : LocalPane;
                if (session == peer) await LoadPaneAsync(peer, target, target.CurrentPath);
            }
            if (session == peer)
            {
                var destination = upload ? peer.PeerName : LocalPane.CurrentPath;
                SetStatus($"Copied {selected.Length} {(selected.Length == 1 ? "item" : "items")} to {destination}.");
            }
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
            await settingsSave;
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

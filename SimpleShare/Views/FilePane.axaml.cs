using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using SimpleShare.Services;

namespace SimpleShare.Views;

public partial class FilePane : UserControl
{
    public event Action<string>? Navigate;
    public event Action? BrowseRequested;
    public event Action<string>? NavigationError;
    public event Action? CutRequested, PasteRequested, DeleteRequested, NewFolderRequested, RenameRequested;
    private readonly Queue<FileEntry> cutItems = new();
    public string CutDirectory { get; private set; } = "";
    public FileEntry[] CutItems => cutItems.ToArray();
    public bool AtRoot => CurrentPath == root;
    public string CurrentPath { get; private set; } = DriveLocations.Root;
    public FileEntry[] Selected => Files.SelectedItems?.OfType<FileEntry>().ToArray() ?? [];

    private bool isLocal;
    private bool remoteWindows;
    private FileEntry[] allEntries = [];
    private string root = DriveLocations.Root;

    public FilePane()
    {
        InitializeComponent();
        Files.SelectionChanged += (_, _) => UpdateCount();
        Search.TextChanging += (_, _) => ApplyFilter();
    }

    public void Configure(bool local)
    {
        isLocal = local;
        Heading.Text = local ? "Local files" : "Remote files";
        Browse.IsVisible = local;
        Search.PlaceholderText = local ? "Search local files and folders…" : "Search remote files and folders…";
    }

    public void SetDeviceName(string name, string rootPath = DriveLocations.Root)
    {
        root = rootPath;
        Search.Clear();
        Heading.Text = $"{(isLocal ? "Local" : "Remote")} · {name}";
        Location.PlaceholderText = isLocal ? "This device" : name;
    }

    public void Display(string path, FileEntry[] entries)
    {
        var pathChanged = path != CurrentPath;
        CurrentPath = path;
        if (!isLocal && path == DriveLocations.Root && entries.Length != 0)
            remoteWindows = entries.All(e => e.Name != "Filesystem");
        if (pathChanged || !Location.IsFocused) RestoreAddress();
        ToolTip.SetTip(Location, path == FileLocations.Home ? "Home · shared folders" :
            path == DriveLocations.Root ? "Paste a folder path and press Enter" : DisplayPath(path));
        Up.IsEnabled = ParentPath() != null;
        allEntries = entries;
        if (pathChanged)
        {
            Files.SelectedItems?.Clear();
            Search.Clear();
        }
        ApplyFilter();
    }

    private void SearchKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        Search.Clear();
        e.Handled = true;
    }

    private void ApplyFilter()
    {
        var visible = FileEntry.Filter(allEntries, Search.Text);
        var selection = Selected.ToHashSet();
        Files.SelectedItems?.Clear();
        Files.ItemsSource = visible;
        foreach (var entry in visible)
            if (selection.Contains(entry)) Files.SelectedItems?.Add(entry);
        Empty.IsVisible = visible.Length == 0;
        Empty.Text = allEntries.Length > 0 ? "No matching files or folders." :
            CurrentPath == FileLocations.Home ? "This device has not shared any folders." : "This folder is empty.";
        UpdateCount();
    }

    private void UpdateCount()
    {
        NewFolder.IsEnabled = !AtRoot;
        Rename.IsEnabled = !AtRoot && Files.SelectedItems?.Count == 1;
        Cut.IsEnabled = Delete.IsEnabled = !AtRoot && Files.SelectedItem != null;
        Paste.IsEnabled = !AtRoot && cutItems.Count > 0;
        Paste.Content = cutItems.Count == 0 ? "Paste" : $"Paste ({cutItems.Count})";
        var count = Files.ItemCount;
        var selected = Files.SelectedItems?.Count ?? 0;
        var summary = count < allEntries.Length ? $"{count:N0} of {allEntries.Length:N0} items" :
            count == 1 ? "1 item" : $"{count:N0} items";
        Count.Text = summary + (selected > 0 ? $" · {selected:N0} selected" : "");
    }

    private string DisplayPath(string path)
    {
        if (root == FileLocations.Home) return "~" + path[FileLocations.Home.Length..];
        if (path == DriveLocations.Root) return "";
        if (!isLocal)
        {
            var parts = path[(DriveLocations.Root.Length + 1)..].Split('/', 2);
            var root = DriveLocations.Label(parts[0]);
            return root + (parts.Length == 1 ? "" : parts[1].Replace('/', root[^1]));
        }
        return path;
    }

    private string? ParentPath()
    {
        if (CurrentPath == root) return null;
        if (isLocal) return Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(CurrentPath)) ?? DriveLocations.Root;
        return SharedFolder.Parent(CurrentPath);
    }

    private void RestoreAddress() => Location.Text = DisplayPath(CurrentPath);

    private void AddressKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; SubmitAddress(); }
        else if (e.Key == Key.Escape) { e.Handled = true; RestoreAddress(); }
    }
    private void GoToAddress(object? sender, RoutedEventArgs e) => SubmitAddress();

    private void SubmitAddress()
    {
        var address = (Location.Text ?? "").Trim().Trim('"');
        try
        {
            string path;
            if (address.Length == 0) path = root;
            else if (root == FileLocations.Home) path = FileLocations.FromHomeAddress(address);
            else if (!isLocal) path = DriveLocations.FromAddress(address, remoteWindows);
            else if (Path.IsPathFullyQualified(address)) path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(address));
            else throw new IOException("Enter a full local folder path.");
            RestoreAddress();
            Navigate?.Invoke(path);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            RestoreAddress();
            NavigationError?.Invoke(ex.Message);
        }
    }

    private void GoUp(object? sender, RoutedEventArgs e)
    {
        if (ParentPath() is string parent) Navigate?.Invoke(parent);
    }

    private void BrowseFolder(object? sender, RoutedEventArgs e) => BrowseRequested?.Invoke();

    private void EnterFolder(FileEntry folder)
    {
        if (isLocal && CurrentPath == DriveLocations.Root)
            Navigate?.Invoke(DriveLocations.Label(folder.Name));
        else
            Navigate?.Invoke(isLocal ? Path.Combine(CurrentPath, folder.Name) : SharedFolder.Child(CurrentPath, folder.Name));
    }

    private void OpenRow(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: FileEntry { IsFolder: true } folder }) EnterFolder(folder);
    }

    private void OpenFolder(object? sender, TappedEventArgs e)
    {
        if (e.Source is Control { DataContext: FileEntry { IsFolder: true } folder })
            EnterFolder(folder);
    }
    public void SetCut(FileEntry[] items)
    {
        cutItems.Clear();
        CutDirectory = items.Length == 0 ? "" : CurrentPath;
        foreach (var item in items) cutItems.Enqueue(item);
        UpdateCount();
    }

    public void FinishMove()
    {
        cutItems.Dequeue();
        UpdateCount();
    }

    private void NewFolderClick(object? sender, RoutedEventArgs e) => NewFolderRequested?.Invoke();
    private void RenameClick(object? sender, RoutedEventArgs e) => RenameRequested?.Invoke();
    private void CutClick(object? sender, RoutedEventArgs e) => CutRequested?.Invoke();
    private void PasteClick(object? sender, RoutedEventArgs e) => PasteRequested?.Invoke();
    private void DeleteClick(object? sender, RoutedEventArgs e) => DeleteRequested?.Invoke();

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            var shortcut = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            if (e.Key == Key.Delete && e.KeyModifiers == KeyModifiers.None && Delete.IsEnabled) DeleteRequested?.Invoke();
            else if (e.Key == Key.F2 && e.KeyModifiers == KeyModifiers.None && Rename.IsEnabled) RenameRequested?.Invoke();
            else if (e.Key == Key.X && e.KeyModifiers == shortcut && Cut.IsEnabled) CutRequested?.Invoke();
            else if (e.Key == Key.V && e.KeyModifiers == shortcut && Paste.IsEnabled) PasteRequested?.Invoke();
            else if (e.Key == Key.N && e.KeyModifiers == (shortcut | KeyModifiers.Shift) && NewFolder.IsEnabled) NewFolderRequested?.Invoke();
            else return;
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter && Files.SelectedItem is FileEntry { IsFolder: true } folder)
        {
            e.Handled = true;
            EnterFolder(folder);
        }
    }
}

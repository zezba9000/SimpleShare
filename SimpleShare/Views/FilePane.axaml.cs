using System;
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
    public string CurrentPath { get; private set; } = "";
    public FileEntry[] Selected => Files.SelectedItems?.OfType<FileEntry>().ToArray() ?? [];

    private bool isLocal;

    public FilePane()
    {
        InitializeComponent();
        Files.SelectionChanged += (_, _) => UpdateCount();
    }

    public void Configure(bool local)
    {
        isLocal = local;
        Heading.Text = local ? "Local files" : "Remote files";
        Browse.IsVisible = local;
        Empty.Text = local ? "This folder is empty. Browse to a folder containing files." : "This folder is empty.";
    }

    public void Display(string path, FileEntry[] entries)
    {
        var selection = path == CurrentPath ? Selected.ToHashSet() : [];
        CurrentPath = path;
        Location.Text = DisplayPath(path);
        ToolTip.SetTip(Location, Location.Text);
        Up.IsEnabled = ParentPath() != null;
        Files.ItemsSource = entries;
        foreach (var entry in entries)
            if (selection.Contains(entry)) Files.SelectedItems?.Add(entry);
        Empty.IsVisible = entries.Length == 0;
        if (!isLocal) Empty.Text = path == "" ? "This shared folder is empty. Use ↑ Up to browse the peer’s drives." : "This folder is empty.";
        ToolTip.SetTip(Up, !isLocal && path == "" ? "Request access to this device’s drives" : "Open the parent folder");
        UpdateCount();
    }

    private void UpdateCount()
    {
        var count = Files.ItemCount;
        var selected = Files.SelectedItems?.Count ?? 0;
        Count.Text = (count == 1 ? "1 item" : $"{count:N0} items") + (selected > 0 ? $" · {selected:N0} selected" : "");
    }

    private string DisplayPath(string path)
    {
        if (path == DriveLocations.Root) return isLocal ? "This device" : "Remote drives";
        if (DriveLocations.Contains(path))
        {
            var parts = path[(DriveLocations.Root.Length + 1)..].Split('/', 2);
            var root = DriveLocations.Label(parts[0]);
            return root + (parts.Length == 1 ? "" : parts[1].Replace('/', root[^1]));
        }
        if (isLocal) return path;
        return path.Length == 0 ? "Shared folder" : "Shared folder › " + path.Replace("/", " › ");
    }

    private string? ParentPath()
    {
        if (CurrentPath == DriveLocations.Root) return null;
        if (isLocal) return Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(CurrentPath)) ?? DriveLocations.Root;
        return CurrentPath.Length == 0 ? DriveLocations.Root : SharedFolder.Parent(CurrentPath);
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
    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Files.SelectedItem is FileEntry { IsFolder: true } folder)
        {
            e.Handled = true;
            EnterFolder(folder);
        }
    }
}

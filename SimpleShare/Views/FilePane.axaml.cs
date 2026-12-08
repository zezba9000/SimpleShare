using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using SimpleShare.Services;

namespace SimpleShare.Views;

public partial class FilePane : UserControl
{
    public event Action<string>? Navigate;
    public string CurrentPath { get; private set; } = "";
    public FileEntry[] Selected => Files.SelectedItems?.OfType<FileEntry>().ToArray() ?? [];

    public FilePane() => InitializeComponent();
    public void SetHeading(string title) => Heading.Text = title;

    public void Display(string path, FileEntry[] entries)
    {
        var selection = path == CurrentPath ? Selected.ToHashSet() : [];
        CurrentPath = path;
        Location.Text = "/" + path;
        Up.IsEnabled = path.Length > 0;
        Files.ItemsSource = entries;
        foreach (var entry in entries)
            if (selection.Contains(entry)) Files.SelectedItems?.Add(entry);
        Empty.IsVisible = entries.Length == 0;
        Count.Text = entries.Length == 1 ? "1 item" : $"{entries.Length:N0} items";
    }

    private void GoUp(object? sender, RoutedEventArgs e) => Navigate?.Invoke(SharedFolder.Parent(CurrentPath));
    private void OpenFolder(object? sender, TappedEventArgs e)
    {
        if (e.Source is Control { DataContext: FileEntry { IsFolder: true } folder })
            Navigate?.Invoke(SharedFolder.Child(CurrentPath, folder.Name));
    }
    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Files.SelectedItem is FileEntry { IsFolder: true } folder)
        {
            e.Handled = true;
            Navigate?.Invoke(SharedFolder.Child(CurrentPath, folder.Name));
        }
    }
}

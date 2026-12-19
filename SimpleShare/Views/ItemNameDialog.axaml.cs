using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using SimpleShare.Services;

namespace SimpleShare.Views;

public partial class ItemNameDialog : Window
{
    public ItemNameDialog()
    {
        InitializeComponent();
        Opened += (_, _) => ItemName.Focus();
    }

    public ItemNameDialog(string device, FileEntry? entry = null) : this()
    {
        Heading.Text = $"New folder on {device}";
        if (entry == null) return;
        Title = "Rename";
        Confirm.Content = "Rename";
        Heading.Text = $"Rename {(entry.IsFolder ? "folder" : "file")} on {device}";
        ItemName.PlaceholderText = "New name";
        ItemName.Text = entry.Name;
        Opened += (_, _) =>
        {
            var dot = entry.Name.LastIndexOf('.');
            ItemName.SelectionStart = 0;
            ItemName.SelectionEnd = !entry.IsFolder && dot > 0 ? dot : entry.Name.Length;
        };
    }

    private void Cancel(object? sender, RoutedEventArgs e) => Close();

    private void Submit(object? sender, RoutedEventArgs e)
    {
        var name = ItemName.Text ?? "";
        try { SharedFolder.ValidateName(name); }
        catch (InvalidDataException ex)
        {
            Error.Text = ex.Message;
            Error.IsVisible = true;
            ItemName.Focus();
            return;
        }
        Close(name);
    }
}

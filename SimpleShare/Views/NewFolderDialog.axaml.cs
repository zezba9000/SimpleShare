using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using SimpleShare.Services;

namespace SimpleShare.Views;

public partial class NewFolderDialog : Window
{
    public NewFolderDialog()
    {
        InitializeComponent();
        Opened += (_, _) => FolderName.Focus();
    }

    public NewFolderDialog(string device) : this() => Heading.Text = $"New folder on {device}";

    private void Cancel(object? sender, RoutedEventArgs e) => Close();

    private void Create(object? sender, RoutedEventArgs e)
    {
        var name = FolderName.Text ?? "";
        try { SharedFolder.ValidateName(name); }
        catch (InvalidDataException ex)
        {
            Error.Text = ex.Message;
            Error.IsVisible = true;
            FolderName.Focus();
            return;
        }
        Close(name);
    }
}

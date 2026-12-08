using Avalonia.Controls;
using Avalonia.Interactivity;

namespace SimpleShare.Views;

public partial class RequestDialog : Window
{
    public RequestDialog() => InitializeComponent();
    public RequestDialog(string name, string address, string folder) : this()
    {
        Description.Text = $"{name} ({address}) wants to connect. Accept to let this peer browse and copy files in your shared folder.";
        FolderPath.Text = folder;
    }
    private void Accept(object? sender, RoutedEventArgs e) => Close(true);
    private void Decline(object? sender, RoutedEventArgs e) => Close(false);
}

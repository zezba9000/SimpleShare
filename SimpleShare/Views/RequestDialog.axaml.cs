using Avalonia.Controls;
using Avalonia.Interactivity;

namespace SimpleShare.Views;

public partial class RequestDialog : Window
{
    public RequestDialog() => InitializeComponent();
    public RequestDialog(string name, string address, bool sharedFoldersOnly) : this()
    {
        var scope = sharedFoldersOnly ? "only the folders you share" : "all drives accessible to you";
        Description.Text = $"{name} ({address}) wants to connect. If you accept, this peer can browse and copy files in {scope}.";
    }
    private void Accept(object? sender, RoutedEventArgs e) => Close(true);
    private void Decline(object? sender, RoutedEventArgs e) => Close(false);
}

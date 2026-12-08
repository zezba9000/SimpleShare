using Avalonia.Controls;
using Avalonia.Interactivity;

namespace SimpleShare.Views;

public partial class RequestDialog : Window
{
    public RequestDialog() => InitializeComponent();
    public RequestDialog(string name, string address) : this()
    {
        Description.Text = $"{name} ({address}) wants to connect. Accept to browse each other’s drives and copy files in either direction for this session.";
    }
    private void Accept(object? sender, RoutedEventArgs e) => Close(true);
    private void Decline(object? sender, RoutedEventArgs e) => Close(false);
}

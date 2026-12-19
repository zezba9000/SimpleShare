using Avalonia.Controls;
using Avalonia.Interactivity;

namespace SimpleShare.Views;

public partial class RequestDialog : Window
{
    public RequestDialog() => InitializeComponent();
    public RequestDialog(string name, string address, bool sharedFoldersOnly) : this()
    {
        var scope = sharedFoldersOnly ? "only the folders you share" : "all drives accessible to you";
        Description.Text = $"{name} ({address}) wants to connect. This peer can browse, copy, move and permanently delete items in {scope}.";
    }

    public RequestDialog(string description) : this()
    {
        Title = Heading.Text = "Delete remote items?";
        Description.Text = description;
        CancelButton.Content = "Cancel";
        Allow.Content = "Delete permanently";
    }
    private void Accept(object? sender, RoutedEventArgs e) => Close(true);
    private void Decline(object? sender, RoutedEventArgs e) => Close(false);
}

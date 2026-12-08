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
    public static RequestDialog ForDriveAccess(string name)
    {
        var dialog = new RequestDialog { Title = "Drive access request" };
        dialog.Heading.Text = "Allow access to your drives?";
        dialog.Description.Text = $"{name} wants to browse your drives and copy files to and from folders your account can access. This permission lasts until disconnect.";
        dialog.FolderPath.IsVisible = false;
        dialog.Allow.Content = "Allow for this connection";
        return dialog;
    }
    private void Decline(object? sender, RoutedEventArgs e) => Close(false);
}

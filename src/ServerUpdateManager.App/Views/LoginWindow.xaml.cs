using System.Windows;
using ServerUpdateManager.Core.Models;

namespace ServerUpdateManager.App.Views;

public partial class LoginWindow : Window
{
    private readonly AppServices _services;

    public LoginWindow(AppServices services)
    {
        InitializeComponent();
        Title = AppInfo.Title("sign in");
        _services = services;
        var s = services.Settings;
        DomainBox.Text = string.IsNullOrEmpty(s.Domain) ? Environment.GetEnvironmentVariable("USERDNSDOMAIN") ?? "" : s.Domain;
        UserBox.Text = s.UserName;
        HttpsBox.IsChecked = s.PreferHttps;
        FallbackBox.IsChecked = s.AllowHttpFallback;
        Loaded += (_, _) => (string.IsNullOrEmpty(UserBox.Text) ? (UIElement)UserBox : PasswordBox).Focus();
    }

    private async void OnLogin(object sender, RoutedEventArgs e)
    {
        var domain = DomainBox.Text.Trim();
        var user = UserBox.Text.Trim();
        // Accept DOMAIN\user and user@domain too.
        if (user.Contains('\\')) user = user[(user.IndexOf('\\') + 1)..];
        if (user.Contains('@')) user = user[..user.IndexOf('@')];

        if (domain.Length == 0 || user.Length == 0 || PasswordBox.SecurePassword.Length == 0)
        {
            ShowError("Enter the domain, user name and password.");
            return;
        }

        LoginButton.IsEnabled = false;
        ErrorText.Visibility = Visibility.Collapsed;
        try
        {
            _services.SetCredential(new AdminCredential(domain, user, PasswordBox.SecurePassword));
            await _services.Directory.ValidateCredentialAsync(CancellationToken.None);

            var s = _services.Settings;
            s.Domain = domain;
            s.UserName = user;
            s.PreferHttps = HttpsBox.IsChecked == true;
            s.AllowHttpFallback = FallbackBox.IsChecked == true;
            _services.SaveSettings();
            _services.Log.Write(_services.OperatorName, "-", "Sign-in", "OK");

            DialogResult = true;
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            LoginButton.IsEnabled = true;
        }
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }
}

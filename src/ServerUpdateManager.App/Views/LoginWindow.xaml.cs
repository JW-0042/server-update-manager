using System.Windows;
using ServerUpdateManager.Core.Models;

namespace ServerUpdateManager.App.Views;

public partial class LoginWindow : Window
{
    private readonly AppServices _services;
    private CancellationTokenSource? _loginCts;
    private bool _closed;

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
        HttpsPortBox.Text = AppSettings.NormalizePort(s.WinRmHttpsPort, 5986u).ToString();
        HttpPortBox.Text = AppSettings.NormalizePort(s.WinRmHttpPort, 5985u).ToString();
        Loaded += (_, _) => (string.IsNullOrEmpty(UserBox.Text) ? (UIElement)UserBox : PasswordBox).Focus();
        Closed += (_, _) =>
        {
            _closed = true;
            _loginCts?.Cancel();
        };
    }

    private async void OnLogin(object sender, RoutedEventArgs e)
    {
        var domain = DomainBox.Text.Trim();
        var user = UserBox.Text.Trim();
        // Accept DOMAIN\user and user@domain too.
        if (user.Contains('\\')) user = user[(user.IndexOf('\\') + 1)..];
        if (user.Contains('@')) user = user[..user.IndexOf('@')];

        using var securePassword = PasswordBox.SecurePassword;
        if (domain.Length == 0 || user.Length == 0 || securePassword.Length == 0)
        {
            ShowError("Enter the domain, user name and password.");
            return;
        }

        if (!int.TryParse(HttpsPortBox.Text.Trim(), out var httpsPort) || httpsPort is < 1 or > 65535
            || !int.TryParse(HttpPortBox.Text.Trim(), out var httpPort) || httpPort is < 1 or > 65535)
        {
            ShowError("WinRM HTTPS and HTTP ports must be numbers between 1 and 65535.");
            return;
        }

        LoginButton.IsEnabled = false;
        ErrorText.Visibility = Visibility.Collapsed;
        using var cts = new CancellationTokenSource();
        _loginCts = cts;
        try
        {
            _services.SetCredential(new AdminCredential(domain, user, securePassword));
            await _services.Directory.ValidateCredentialAsync(cts.Token);
            if (_closed) return;

            var s = _services.Settings;
            if (!string.Equals(s.Domain, domain, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(s.UserName, user, StringComparison.OrdinalIgnoreCase))
                s.SearchBase = "";
            s.Domain = domain;
            s.UserName = user;
            s.PreferHttps = HttpsBox.IsChecked == true;
            s.AllowHttpFallback = FallbackBox.IsChecked == true;
            s.WinRmHttpsPort = httpsPort;
            s.WinRmHttpPort = httpPort;
            _services.SaveSettings();
            _services.Log.Write(_services.OperatorName, "-", "Sign-in", "OK");

            DialogResult = true;
        }
        catch (OperationCanceledException) when (_closed)
        {
            // Window was closed while validating.
        }
        catch (Exception ex)
        {
            if (!_closed) ShowError(ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_loginCts, cts)) _loginCts = null;
            if (!_closed) LoginButton.IsEnabled = true;
        }
    }

    private void ShowError(string text)
    {
        ErrorText.Text = text;
        ErrorText.Visibility = Visibility.Visible;
    }
}

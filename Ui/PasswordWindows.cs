using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DeskBot.Core;

namespace DeskBot.Ui;

/// <summary>Asked at every start when the API keys are protected with a password.</summary>
internal sealed class UnlockWindow : Window
{
    private readonly SecretStore _secrets;
    private readonly PasswordBox _password = new() { Width = 300, HorizontalAlignment = HorizontalAlignment.Left, FontSize = 14 };
    private readonly TextBlock _error = new() { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Button _unlock = new() { Content = "Unlock", IsDefault = true, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 6, 0) };
    private int _attempts;

    /// <summary>True when the keys were unlocked (or deleted after a forgotten password); false = exit DeskBot.</summary>
    public bool Unlocked { get; private set; }

    public UnlockWindow(SecretStore secrets)
    {
        _secrets = secrets;
        Title = "DeskBot is locked";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        FontSize = 13;
        Icon = AppIcon.Image;

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = "Enter your DeskBot password", FontSize = 15, FontWeight = FontWeights.SemiBold });
        root.Children.Add(new TextBlock
        {
            Text = "Your API keys are protected with a password. DeskBot needs it to use them.",
            TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray, Margin = new Thickness(0, 4, 0, 10),
        });
        root.Children.Add(_password);
        root.Children.Add(_error);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        _unlock.Click += async (_, _) => await TryUnlockAsync();
        var exit = new Button { Content = "Exit DeskBot", Margin = new Thickness(0, 0, 6, 0) };
        exit.Click += (_, _) => Close();
        var forgot = new Button { Content = "Forgot password…", Margin = new Thickness(0, 0, 6, 0) };
        forgot.Click += (_, _) => Forgot();
        buttons.Children.Add(_unlock);
        buttons.Children.Add(exit);
        buttons.Children.Add(forgot);
        root.Children.Add(buttons);
        Content = root;

        PreviewKeyDown += async (_, e) =>
        {
            if (AppIcon.IsCtrlEnter(e)) { e.Handled = true; await TryUnlockAsync(); }
        };
        Loaded += (_, _) => { Activate(); _password.Focus(); };
    }

    private async Task TryUnlockAsync()
    {
        if (!_unlock.IsEnabled) return;
        var password = _password.Password;
        if (password.Length == 0) { _password.Focus(); return; }
        _unlock.IsEnabled = false;
        _error.Text = "Checking…";
        // Deriving the key takes a moment (on purpose: it makes guessing slow).
        var ok = await Task.Run(() => _secrets.TryUnlock(password));
        _unlock.IsEnabled = true;
        if (ok)
        {
            Unlocked = true;
            Close();
            return;
        }
        _attempts++;
        _error.Text = _attempts < 3 ? "Wrong password. Try again." : "Wrong password. Forgot it? You can delete the saved keys and enter them again.";
        _password.Clear();
        _password.Focus();
    }

    private void Forgot()
    {
        if (MessageBox.Show(this,
                "Without the password the saved API keys can't be read by anyone, including DeskBot.\n\n" +
                "Delete the saved keys and start DeskBot without them? You can then enter your keys again on the AI model page " +
                "(and set a new password in Settings).",
                "Forgot password", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        _secrets.Reset();
        Unlocked = true;
        Close();
    }
}

/// <summary>Asks for the current password before the protection is changed or removed.</summary>
internal sealed class CurrentPasswordWindow : Window
{
    private readonly SecretStore _secrets;
    private readonly PasswordBox _password = new() { Width = 300, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _error = new() { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Button _ok = new() { Content = "Continue", IsDefault = true, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 6, 0) };

    public CurrentPasswordWindow(SecretStore secrets, string purpose)
    {
        _secrets = secrets;
        Title = "DeskBot password";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontSize = 13;
        Icon = AppIcon.Image;

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = "Enter your current password", FontSize = 15, FontWeight = FontWeights.SemiBold });
        root.Children.Add(new TextBlock { Text = purpose, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray, Margin = new Thickness(0, 4, 0, 10) });
        root.Children.Add(_password);
        root.Children.Add(_error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        _ok.Click += async (_, _) => await CheckAsync();
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        buttons.Children.Add(_ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        Content = root;

        PreviewKeyDown += async (_, e) => { if (AppIcon.IsCtrlEnter(e)) { e.Handled = true; await CheckAsync(); } };
        Loaded += (_, _) => _password.Focus();
    }

    private async Task CheckAsync()
    {
        if (!_ok.IsEnabled || _password.Password.Length == 0) return;
        _ok.IsEnabled = false;
        _error.Text = "Checking…";
        var password = _password.Password;
        var ok = await Task.Run(() => _secrets.VerifyPassword(password));
        _ok.IsEnabled = true;
        if (ok) { DialogResult = true; return; }
        _error.Text = "That is not your current password.";
        _password.Clear();
        _password.Focus();
    }
}

/// <summary>Choose a new password (typed twice).</summary>
internal sealed class SetPasswordWindow : Window
{
    private readonly PasswordBox _first = new() { Width = 300, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly PasswordBox _second = new() { Width = 300, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _error = new() { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };

    public string? Password { get; private set; }

    public SetPasswordWindow()
    {
        Title = "DeskBot password";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontSize = 13;
        Icon = AppIcon.Image;

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = "Protect your API keys with a password", FontSize = 15, FontWeight = FontWeights.SemiBold });
        root.Children.Add(new TextBlock
        {
            Text = $"DeskBot will ask for it every time it starts. At least {SecretStore.MinPasswordLength} characters. " +
                   "If you forget it, the saved keys are lost (you can enter them again).",
            TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray, Margin = new Thickness(0, 4, 0, 10),
        });
        root.Children.Add(new TextBlock { Text = "New password", Margin = new Thickness(0, 0, 0, 2) });
        root.Children.Add(_first);
        root.Children.Add(new TextBlock { Text = "Type it again", Margin = new Thickness(0, 8, 0, 2) });
        root.Children.Add(_second);
        root.Children.Add(_error);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        var ok = new Button { Content = "Set password", IsDefault = true, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 6, 0) };
        ok.Click += (_, _) => Confirm();
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        Content = root;

        PreviewKeyDown += (_, e) => { if (AppIcon.IsCtrlEnter(e)) { e.Handled = true; Confirm(); } };
        Loaded += (_, _) => _first.Focus();
    }

    private void Confirm()
    {
        if (_first.Password.Length < SecretStore.MinPasswordLength)
        {
            _error.Text = $"Use at least {SecretStore.MinPasswordLength} characters.";
            _first.Focus();
            return;
        }
        if (_first.Password != _second.Password)
        {
            _error.Text = "The two passwords are not the same.";
            _second.Clear();
            _second.Focus();
            return;
        }
        Password = _first.Password;
        DialogResult = true;
    }
}

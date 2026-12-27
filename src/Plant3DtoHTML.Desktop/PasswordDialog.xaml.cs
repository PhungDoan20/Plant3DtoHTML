using System.Windows;

namespace Plant3DtoHTML.Desktop;

public enum PasswordDialogMode
{
    Unlock = 0,
    SetOptionalPassword = 1
}

public partial class PasswordDialog : Window
{
    private readonly PasswordDialogMode _mode;

    public string? EnteredPassword { get; private set; }

    public PasswordDialog(
        string fileName,
        PasswordDialogMode mode = PasswordDialogMode.Unlock,
        bool isRetry = false)
    {
        InitializeComponent();
        _mode = mode;

        if (_mode == PasswordDialogMode.Unlock)
        {
            Title = "Unlock Encrypted Model — Plant 3D Offline Viewer";
            TxtHeading.Text = "Unlock AES-256 Encrypted Model";
            TxtPrompt.Text = $"Enter the password to decrypt \"{fileName}\".";
            BtnOk.Content = "Unlock";
            ConfirmRow.Visibility = Visibility.Collapsed;

            if (isRetry)
            {
                TxtError.Text = "Incorrect password or corrupted file. Please try again.";
                ErrorBanner.Visibility = Visibility.Visible;
            }
        }
        else
        {
            Title = "Save As .p3dview — Encryption Options";
            TxtHeading.Text = "Optional AES-256 Encryption";
            TxtPrompt.Text = $"Optionally set a password to encrypt \"{fileName}\". Leave both fields blank to save unencrypted.";
            BtnOk.Content = "Save";
            ConfirmRow.Visibility = Visibility.Visible;
        }

        Loaded += (_, _) => PwdInput.Focus();
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        string pwd = PwdInput.Password.Trim();

        if (_mode == PasswordDialogMode.Unlock)
        {
            if (string.IsNullOrEmpty(pwd))
            {
                TxtError.Text = "Please enter the model password.";
                ErrorBanner.Visibility = Visibility.Visible;
                PwdInput.Focus();
                return;
            }

            EnteredPassword = pwd;
            DialogResult = true;
            Close();
            return;
        }

        // SetOptionalPassword mode (whitespace-only treated as blank/unencrypted, matching ExportDialog)
        string confirm = PwdConfirm.Password.Trim();
        if (!string.Equals(pwd, confirm, StringComparison.Ordinal))
        {
            TxtError.Text = "Passwords do not match. Please re-enter both fields.";
            ErrorBanner.Visibility = Visibility.Visible;
            PwdConfirm.Clear();
            PwdConfirm.Focus();
            return;
        }

        EnteredPassword = string.IsNullOrEmpty(pwd) ? null : pwd;
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        EnteredPassword = null;
        DialogResult = false;
        Close();
    }
}

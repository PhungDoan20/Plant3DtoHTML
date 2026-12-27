using System.IO;
using System.Windows;
using WpfVisibility = System.Windows.Visibility;

namespace Plant3DtoHTML.Plugin.UI;

public partial class RefreshPasswordDialog : Window
{
    public string? EnteredPassword { get; private set; }

    public RefreshPasswordDialog(string targetModelPath, string? errorMessage = null)
    {
        InitializeComponent();

        string fileName = Path.GetFileName(targetModelPath);
        TxtModelName.Text = string.IsNullOrWhiteSpace(fileName) ? targetModelPath : fileName;
        TxtModelName.ToolTip = targetModelPath;

        if (!string.IsNullOrWhiteSpace(errorMessage))
        {
            TxtError.Text = errorMessage;
            TxtError.Visibility = WpfVisibility.Visible;
        }

        Loaded += (_, _) => PwdInput.Focus();
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        string pwd = PwdInput.Password;
        if (string.IsNullOrEmpty(pwd))
        {
            TxtError.Text = "Please enter the model password.";
            TxtError.Visibility = WpfVisibility.Visible;
            PwdInput.Focus();
            return;
        }

        EnteredPassword = pwd;
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        EnteredPassword = null;
        DialogResult = false;
        Close();
    }
}

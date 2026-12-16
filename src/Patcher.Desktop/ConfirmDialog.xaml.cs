using System.Windows;

namespace BdoKoreanPatcher.Desktop;

public partial class ConfirmDialog : Window
{
    public ConfirmDialog(string title, string message, string confirmLabel, string cancelLabel = "취소")
    {
        InitializeComponent();
        NativeWindowTheme.ApplyDarkTitleBar(this);
        Title = title;
        TitleTextBlock.Text = title;
        MessageTextBlock.Text = message;
        ConfirmBtn.Content = confirmLabel;
        CancelBtn.Content = cancelLabel;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}

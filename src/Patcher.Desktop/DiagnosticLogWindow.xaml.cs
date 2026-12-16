using System.Windows;

namespace BdoKoreanPatcher.Desktop;

public partial class DiagnosticLogWindow : Window
{
    public DiagnosticLogWindow(string logContent)
    {
        InitializeComponent();
        NativeWindowTheme.ApplyDarkTitleBar(this);
        LogTextBox.Text = string.IsNullOrWhiteSpace(logContent)
            ? "(진단 로그 없음)"
            : logContent;
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(LogTextBox.Text);
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}

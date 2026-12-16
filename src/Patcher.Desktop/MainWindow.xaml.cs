using System.Windows;
using Microsoft.Win32;
using BdoKoreanPatcher.Desktop.Services;
using BdoKoreanPatcher.Desktop.ViewModels;

namespace BdoKoreanPatcher.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow()
    {
        InitializeComponent();
        NativeWindowTheme.ApplyDarkTitleBar(this);
        _viewModel = new MainViewModel(new ClientInspectionAdapter())
        {
            ConfirmAction = (title, prompt, confirmLabel) =>
            {
                var dlg = new ConfirmDialog(title, prompt, confirmLabel)
                {
                    Owner = this
                };
                return dlg.ShowDialog() == true;
            }
        };
        DataContext = _viewModel;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        await _viewModel.RefreshAsync();
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OpenDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new DiagnosticLogWindow(_viewModel.DiagnosticLog)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }
}

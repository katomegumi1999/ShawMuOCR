using Avalonia.Controls;
using Avalonia.Interactivity;
using ShawMuOCR.ViewModels;

namespace ShawMuOCR.Views;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        // 关于窗口固定高度 700 DIP，在 150% 缩放的 1080p 屏幕上会超出工作区
        if (!Services.WindowScreenFit.FitInitialSize(this, 530, 700, 530, 520, centerInWorkingArea: false))
        {
            Opened += (_, _) => Services.WindowScreenFit.FitInitialSize(this, 530, 700, 530, 520, centerInWorkingArea: false);
        }
    }

    public AboutWindow(AboutViewModel viewModel) : this()
    {
        DataContext = viewModel;
        Closed += (s, e) => viewModel.Dispose();
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }
}

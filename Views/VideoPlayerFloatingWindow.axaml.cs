using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using ShawMuOCR.ViewModels;

namespace ShawMuOCR.Views;

public partial class VideoPlayerFloatingWindow : Window
{
    private static VideoPlayerFloatingWindow? s_instance;
    private ToolsViewModel? Vm => DataContext as ToolsViewModel;

    public VideoPlayerFloatingWindow()
    {
        InitializeComponent();

        var previewHost = this.FindControl<RecordingPreviewControl>("FloatingPreviewHost");
        if (previewHost != null)
        {
            previewHost.HwndCreated += (s, hwnd) =>
            {
                Vm?.RegisterFloatingHwnd(hwnd);
            };
            previewHost.SizeChanged += (s, e) =>
            {
                Vm?.UpdateVideoPlayerWindow();
            };
            if (previewHost.Hwnd != IntPtr.Zero)
            {
                Vm?.RegisterFloatingHwnd(previewHost.Hwnd);
            }
        }

        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);

        Closing += (s, e) =>
        {
            s_instance = null;
            Vm?.ReturnToMainHwnd();
        };
    }

    public static void ShowFloating(ToolsViewModel vm)
    {
        if (s_instance == null)
        {
            s_instance = new VideoPlayerFloatingWindow { DataContext = vm };
            vm.IsWindowPoppedOut = true;
            s_instance.Show();
        }
        else
        {
            s_instance.DataContext = vm;
            vm.IsWindowPoppedOut = true;
            s_instance.Activate();
        }
    }

    public static void CloseFloating()
    {
        if (s_instance != null)
        {
            var win = s_instance;
            s_instance = null;
            win.Close();
        }
    }

    private void OnToggleTopmostClick(object? sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        var txt = this.FindControl<TextBlock>("TopmostStatusText");
        if (txt != null)
        {
            txt.Text = Topmost ? "已置顶" : "置顶";
        }
    }

    private void OnReturnToMainClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && Vm != null && Vm.HasLoadedVideo)
        {
            Vm.TogglePlayerPlayCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }
}

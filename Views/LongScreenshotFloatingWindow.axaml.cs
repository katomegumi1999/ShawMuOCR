using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using ShawMuOCR.Core.Capture;
using ShawMuOCR.Windows.Win32;

namespace ShawMuOCR.Views;

public partial class LongScreenshotFloatingWindow : Window
{
    private Action? _onStop;
    private Action? _onCancel;
    private Action? _onStartAutoScroll;
    private bool _isAutoScrolling;

    public LongScreenshotFloatingWindow()
    {
        InitializeComponent();
        Opened += OnOpened;
        RootBorder.PointerPressed += OnRootPointerPressed;

        AutoScrollButton.Click += (_, _) =>
        {
            if (!_isAutoScrolling)
            {
                SetAutoScrollingState(true);
                _onStartAutoScroll?.Invoke();
            }
            else
            {
                // 自动滚动时点击【停止】，立即结束并完成长截屏
                SetAutoScrollingState(false);
                _onStop?.Invoke();
            }
        };

        FinishButton.Click += (_, _) =>
        {
            if (_isAutoScrolling) SetAutoScrollingState(false);
            _onStop?.Invoke();
        };

        CancelButton.Click += (_, _) =>
        {
            if (_isAutoScrolling) SetAutoScrollingState(false);
            _onCancel?.Invoke();
        };
    }

    public LongScreenshotFloatingWindow(
        ScreenRect region,
        ScreenRect virtualBounds,
        Action onStop,
        Action onCancel,
        Action? onStartAutoScroll = null) : this()
    {
        _onStop = onStop;
        _onCancel = onCancel;
        _onStartAutoScroll = onStartAutoScroll;

        PositionAtRegion(region, virtualBounds);
    }

    public void SetAutoScrollingState(bool scrolling)
    {
        _isAutoScrolling = scrolling;
        if (scrolling)
        {
            AutoScrollButton.Content = "⏹ 停止";
            AutoScrollButton.Background = SolidColorBrush.Parse("#D83B01");
            ToolTip.SetTip(AutoScrollButton, "停止自动滚动并完成长截屏（滚动至底部时会自动停止）");
        }
        else
        {
            AutoScrollButton.Content = "⚡ 自动滚动";
            AutoScrollButton.Background = SolidColorBrush.Parse("#2BFFFFFF");
            ToolTip.SetTip(AutoScrollButton, "让软件自动向下滚动页面进行长截图（滚动至底部自动停止）");
        }
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        ApplyWindowStyles();
    }

    private void OnRootPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape)
        {
            _onCancel?.Invoke();
            e.Handled = true;
        }
        else if (e.Key is Key.Enter or Key.Space)
        {
            _onStop?.Invoke();
            e.Handled = true;
        }
    }

    private void ApplyWindowStyles()
    {
        var handle = TryGetPlatformHandle();
        if (handle == null) return;

        var exStyle = User32.GetWindowLongPtr(handle.Handle, User32.GWL_EXSTYLE);
        long newExStyle = exStyle.ToInt64()
            | User32.WS_EX_TOOLWINDOW
            | User32.WS_EX_NOACTIVATE;

        User32.SetWindowLongPtr(handle.Handle, User32.GWL_EXSTYLE, new IntPtr(newExStyle));
        User32.SetWindowDisplayAffinity(handle.Handle, User32.WDA_EXCLUDEFROMCAPTURE);
    }

    private void PositionAtRegion(ScreenRect region, ScreenRect virtualBounds)
    {
        int centerX = region.X + region.Width / 2;
        int targetX = centerX - 240; // 预计宽度约 480px
        int targetY = region.Y + region.Height + 16;

        if (targetY + 70 > virtualBounds.Y + virtualBounds.Height)
        {
            targetY = region.Y - 60;
        }

        targetX = Math.Max(virtualBounds.X + 16, Math.Min(targetX, virtualBounds.X + virtualBounds.Width - 490));
        targetY = Math.Max(virtualBounds.Y + 16, Math.Min(targetY, virtualBounds.Y + virtualBounds.Height - 70));

        Position = new PixelPoint(targetX, targetY);
    }

    public void UpdateStatus(string message)
    {
        StatusTextBlock.Text = message;
    }
}

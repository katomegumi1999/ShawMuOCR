using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ShawMuOCR.ViewModels;

namespace ShawMuOCR.Views.Pages;

public partial class ToolsPageView : UserControl
{
    private ToolsViewModel? Vm => DataContext as ToolsViewModel;

    public ToolsPageView()
    {
        InitializeComponent();

        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(KeyDownEvent, OnToolsKeyDown, RoutingStrategies.Tunnel);

        WirePreviewHost(this.FindControl<RecordingPreviewControl>("VideoPreviewHost"), isMerge: false);
        WirePreviewHost(this.FindControl<RecordingPreviewControl>("MergePreviewHost"), isMerge: true);

        _mergeListBox = this.FindControl<ListBox>("MergeVideoListBox");
        if (_mergeListBox != null)
        {
            _mergeListBox.AddHandler(PointerPressedEvent, OnMergeListPointerPressed, RoutingStrategies.Tunnel);
            _mergeListBox.AddHandler(PointerMovedEvent, OnMergeListPointerMoved, RoutingStrategies.Tunnel);
            _mergeListBox.AddHandler(PointerReleasedEvent, OnMergeListPointerReleased, RoutingStrategies.Tunnel);
            _mergeListBox.AddHandler(PointerCaptureLostEvent, OnMergeListPointerCaptureLost);
        }

        DataContextChanged += (s, e) =>
        {
            if (_attachedVm != null)
            {
                _attachedVm.RequestPopOutWindow -= OnRequestPopOut;
                _attachedVm.RequestPopInWindow -= OnRequestPopIn;
            }

            _attachedVm = Vm;
            if (_attachedVm != null)
            {
                _attachedVm.RequestPopOutWindow += OnRequestPopOut;
                _attachedVm.RequestPopInWindow += OnRequestPopIn;

                var cutHost = this.FindControl<RecordingPreviewControl>("VideoPreviewHost");
                if (cutHost != null && cutHost.Hwnd != IntPtr.Zero)
                {
                    _attachedVm.RegisterCutPreviewHwnd(cutHost.Hwnd);
                }

                var mergeHost = this.FindControl<RecordingPreviewControl>("MergePreviewHost");
                if (mergeHost != null && mergeHost.Hwnd != IntPtr.Zero)
                {
                    _attachedVm.RegisterMergePreviewHwnd(mergeHost.Hwnd);
                }
            }
        };
    }

    /// <summary>把预览宿主的 HWND 生命周期接到视图模型（切分页 / 拼接页各一个）。</summary>
    private void WirePreviewHost(RecordingPreviewControl? host, bool isMerge)
    {
        if (host == null) return;

        void Register(IntPtr hwnd)
        {
            if (isMerge)
            {
                Vm?.RegisterMergePreviewHwnd(hwnd);
            }
            else
            {
                Vm?.RegisterCutPreviewHwnd(hwnd);
            }
        }

        host.HwndCreated += (s, hwnd) => Register(hwnd);
        host.HwndDestroyed += (s, e) => Register(IntPtr.Zero);
        if (host.Hwnd != IntPtr.Zero)
        {
            Register(host.Hwnd);
        }
        host.SizeChanged += (s, e) => Vm?.UpdateVideoPlayerWindow();
    }

    private ToolsViewModel? _attachedVm;

    // 拼接列表内部拖动排序
    private readonly ListBox? _mergeListBox;
    private Point _mergePressPoint;
    private ToolFileItem? _mergePressedItem;
    private Control? _mergeDragContainer;
    private bool _mergeDragStarted;
    private DispatcherTimer? _mergeAutoScrollTimer;
    private int _mergeAutoScrollDirection;

    private void OnRequestPopOut()
    {
        if (Vm != null)
        {
            VideoPlayerFloatingWindow.ShowFloating(Vm);
        }
    }

    private void OnRequestPopIn()
    {
        VideoPlayerFloatingWindow.CloseFloating();
    }

    private void OnVideoMarkerTimelineSeekRequested(object? sender, double seconds)
    {
        Vm?.SeekPlayer(seconds);
    }

    private void OnVideoMarkerTimeLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: VideoMarkerItem marker })
        {
            Vm?.CommitVideoMarkerTimeCommand.Execute(marker);
        }
    }

    private void OnVideoMarkerTimeKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;

        if (sender is TextBox { DataContext: VideoMarkerItem marker })
        {
            Vm?.CommitVideoMarkerTimeCommand.Execute(marker);
        }
        e.Handled = true;
    }

    private void OnImageConvertCardClick(object? sender, PointerPressedEventArgs e)
    {
        Vm?.OpenImageConvertCommand.Execute(null);
    }

    private void OnPdfConvertCardClick(object? sender, PointerPressedEventArgs e)
    {
        Vm?.OpenPdfConvertCommand.Execute(null);
    }

    private void OnVideoCutCardClick(object? sender, PointerPressedEventArgs e)
    {
        Vm?.OpenVideoCutCommand.Execute(null);
    }

    private void OnVideoMergeCardClick(object? sender, PointerPressedEventArgs e)
    {
        Vm?.OpenVideoMergeCommand.Execute(null);
    }

    private void OnPdfToImageRadioClick(object? sender, RoutedEventArgs e)
    {
        if (Vm != null) Vm.PdfMode = 0;
    }

    private void OnImageToPdfRadioClick(object? sender, RoutedEventArgs e)
    {
        if (Vm != null) Vm.PdfMode = 1;
    }

    private void OnPdfCompressRadioClick(object? sender, RoutedEventArgs e)
    {
        if (Vm != null) Vm.PdfMode = 2;
    }

    private void OnPdfSplitRadioClick(object? sender, RoutedEventArgs e)
    {
        if (Vm != null) Vm.PdfMode = 3;
    }

    private async void OnAddImageFilesClick(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择要转换或压缩的图片",
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("图片文件 (*.png, *.jpg, *.jpeg, *.webp, *.bmp, *.ico, *.tiff)")
                {
                    Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp", "*.ico", "*.tif", "*.tiff" }
                },
                new FilePickerFileType("所有文件 (*.*)")
                {
                    Patterns = new[] { "*.*" }
                }
            }
        });

        if (files.Count > 0)
        {
            var paths = files.Select(f => f.Path.LocalPath).Where(File.Exists);
            Vm?.AddImageFiles(paths);
        }
    }

    private async void OnSelectImageOutputDirClick(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择图片输出目录"
        });

        if (folders.Count > 0 && Vm != null)
        {
            Vm.ImageCustomOutputDir = folders[0].Path.LocalPath;
        }
    }

    private async void OnAddPdfFilesClick(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;

        var filter = Vm?.PdfMode == 1
            ? new FilePickerFileType("图片文件 (*.png, *.jpg, *.jpeg, *.webp, *.bmp)")
            {
                Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp", "*.tif", "*.tiff" }
            }
            : new FilePickerFileType("PDF 文档 (*.pdf)")
            {
                Patterns = new[] { "*.pdf" }
            };

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Vm?.PdfMode == 1 ? "选择要合并为 PDF 的图片" : "选择 PDF 文档",
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                filter,
                new FilePickerFileType("所有文件 (*.*)")
                {
                    Patterns = new[] { "*.*" }
                }
            }
        });

        if (files.Count > 0)
        {
            var paths = files.Select(f => f.Path.LocalPath).Where(File.Exists);
            Vm?.AddPdfFiles(paths);
        }
    }

    private async void OnSelectPdfOutputDirClick(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择 PDF 输出目录"
        });

        if (folders.Count > 0 && Vm != null)
        {
            Vm.PdfCustomOutputDir = folders[0].Path.LocalPath;
        }
    }

    private async void OnAddVideoFilesClick(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Vm?.IsSubPageVideoMerge == true ? "选择要拼接的视频文件" : "选择要截取的 MP4 视频文件",
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("MP4 视频文件 (*.mp4, *.mov, *.m4v)")
                {
                    Patterns = new[] { "*.mp4", "*.mov", "*.m4v" }
                },
                new FilePickerFileType("所有文件 (*.*)")
                {
                    Patterns = new[] { "*.*" }
                }
            }
        });

        if (files.Count > 0)
        {
            var paths = files.Select(f => f.Path.LocalPath).Where(File.Exists);
            Vm?.AddVideoFiles(paths);
        }
    }

    private async void OnSelectVideoOutputDirClick(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel == null) return;

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择视频输出目录"
        });

        if (folders.Count > 0 && Vm != null)
        {
            Vm.VideoCustomOutputDir = folders[0].Path.LocalPath;
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(DataFormat.File))
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File)) return;
        var storageFiles = e.DataTransfer.TryGetFiles();
        if (storageFiles == null) return;
        var files = storageFiles.Select(f => f.Path.LocalPath).Where(File.Exists).ToList();
        if (files == null || files.Count == 0 || Vm == null) return;

        Vm.HandleDroppedFiles(files);
        e.Handled = true;
    }

    // ==========================================
    // 拼接列表：按住拖动排序 + 边界自动滚动
    // ==========================================
    private void OnMergeListPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_mergeListBox == null) return;
        if (!e.GetCurrentPoint(_mergeListBox).Properties.IsLeftButtonPressed) return;

        // 上移/下移/移除按钮上的按下不启动拖动
        if ((e.Source as Visual)?.FindAncestorOfType<Button>() != null) return;
        if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>()?.DataContext is not ToolFileItem item) return;

        _mergePressPoint = e.GetPosition(_mergeListBox);
        _mergePressedItem = item;
        _mergeDragStarted = false;
    }

    private void OnMergeListPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_mergeListBox == null || _mergePressedItem == null) return;

        var point = e.GetCurrentPoint(_mergeListBox);
        if (!point.Properties.IsLeftButtonPressed)
        {
            EndMergeDrag(e.Pointer);
            return;
        }

        if (!_mergeDragStarted)
        {
            Point start = point.Position;
            if (Math.Abs(start.X - _mergePressPoint.X) < 4 && Math.Abs(start.Y - _mergePressPoint.Y) < 4) return;

            if (Vm?.MergeVideoFiles.Contains(_mergePressedItem) != true)
            {
                ResetMergeDragState();
                return;
            }

            // 超过阈值才开始拖动，不影响单击选中
            _mergeDragStarted = true;
            e.Pointer.Capture(_mergeListBox);
            _mergeDragContainer = _mergeListBox.ContainerFromItem(_mergePressedItem);
            if (_mergeDragContainer != null) _mergeDragContainer.Opacity = 0.45;
        }

        UpdateMergeDragOrder(point.Position);
        UpdateMergeAutoScroll(point.Position);
        e.Handled = true;
    }

    /// <summary>拖动过程中按指针落点实时重排，让列表跟着手走。</summary>
    private void UpdateMergeDragOrder(Point pos)
    {
        if (_mergeListBox == null || Vm == null || _mergePressedItem == null) return;

        int current = Vm.MergeVideoFiles.IndexOf(_mergePressedItem);
        if (current < 0) return;

        int insert = GetMergeInsertIndex(pos);
        int target = insert > current ? insert - 1 : insert;
        if (target == current) return;

        Vm.MoveMergeVideoFile(current, target);

        // 立即布局，避免下一帧还按旧位置判断造成来回抖动
        _mergeListBox.UpdateLayout();

        // 容器可能随移动复用，重新标记正在拖动的行
        if (_mergeDragContainer != null) _mergeDragContainer.Opacity = 1;
        _mergeDragContainer = _mergeListBox.ContainerFromItem(_mergePressedItem);
        if (_mergeDragContainer != null) _mergeDragContainer.Opacity = 0.45;
    }

    private void OnMergeListPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_mergeDragStarted)
        {
            EndMergeDrag(e.Pointer, e.GetPosition(_mergeListBox));
        }
        else
        {
            ResetMergeDragState();
        }
    }

    private void OnMergeListPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        // 只有列表盒子本身丢失捕获才结束拖动（子项之间的捕获转移需忽略）
        if (!ReferenceEquals(e.Source, _mergeListBox)) return;

        StopMergeAutoScroll();
        ResetMergeDragState();
    }

    /// <summary>结束拖动并按落点重排；不传落点表示取消。</summary>
    private void EndMergeDrag(IPointer pointer, Point? pos = null)
    {
        if (_mergeDragStarted && Vm != null && _mergePressedItem != null && pos.HasValue)
        {
            int from = Vm.MergeVideoFiles.IndexOf(_mergePressedItem);
            if (from >= 0)
            {
                int insert = GetMergeInsertIndex(pos.Value);
                int to = insert > from ? insert - 1 : insert;
                Vm.MoveMergeVideoFile(from, to);
            }
        }

        pointer.Capture(null);
        StopMergeAutoScroll();
        ResetMergeDragState();
    }

    private void ResetMergeDragState()
    {
        if (_mergeDragContainer != null) _mergeDragContainer.Opacity = 1;
        _mergeDragContainer = null;
        _mergePressedItem = null;
        _mergeDragStarted = false;
    }

    /// <summary>按落点计算插入位置（0..Count，表示插到第 index 个元素之前）。</summary>
    private int GetMergeInsertIndex(Point pos)
    {
        if (_mergeListBox == null || Vm == null) return 0;

        int count = Vm.MergeVideoFiles.Count;
        int lastVisibleIndex = -1;
        for (int i = 0; i < count; i++)
        {
            if (_mergeListBox.ContainerFromIndex(i) is not ListBoxItem container) continue;
            Point? topLeft = container.TranslatePoint(new Point(0, 0), _mergeListBox);
            if (topLeft == null) continue;

            lastVisibleIndex = i;
            double top = topLeft.Value.Y;
            double bottom = top + container.Bounds.Height;
            if (pos.Y < top) return i;
            if (pos.Y <= bottom) return pos.Y >= (top + bottom) / 2 ? i + 1 : i;
        }

        // 落在已实现项的下方：插到最后一个可见项之后
        return lastVisibleIndex >= 0 && lastVisibleIndex < count - 1 ? lastVisibleIndex + 1 : count;
    }

    /// <summary>拖动到列表上下边界时自动滚动。</summary>
    private void UpdateMergeAutoScroll(Point pos)
    {
        if (_mergeListBox == null) return;

        var scrollViewer = _mergeListBox.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        Point? svTopLeft = scrollViewer?.TranslatePoint(new Point(0, 0), _mergeListBox);
        if (scrollViewer == null || svTopLeft == null)
        {
            StopMergeAutoScroll();
            return;
        }

        const double edge = 28;
        double top = svTopLeft.Value.Y;
        double height = scrollViewer.Bounds.Height;

        _mergeAutoScrollDirection = pos.Y < top + edge ? -1
            : pos.Y > top + height - edge ? 1
            : 0;

        if (_mergeAutoScrollDirection == 0)
        {
            _mergeAutoScrollTimer?.Stop();
            return;
        }

        // 拖动事件本身先滚动一小步，鼠标停在边界不动时再由计时器持续滚动
        ScrollMergeList(_mergeAutoScrollDirection * 4);

        if (_mergeAutoScrollTimer == null)
        {
            _mergeAutoScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
            _mergeAutoScrollTimer.Tick += (_, _) => TickMergeAutoScroll();
        }
        if (!_mergeAutoScrollTimer.IsEnabled) _mergeAutoScrollTimer.Start();
    }

    private void TickMergeAutoScroll()
    {
        if (_mergeAutoScrollDirection == 0) return;
        ScrollMergeList(_mergeAutoScrollDirection * 12);
    }

    private void ScrollMergeList(double delta)
    {
        if (_mergeListBox == null) return;

        var scrollViewer = _mergeListBox.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (scrollViewer == null) return;

        double maxOffset = Math.Max(0, scrollViewer.Extent.Height - scrollViewer.Viewport.Height);
        double y = Math.Clamp(scrollViewer.Offset.Y + delta, 0, maxOffset);
        scrollViewer.Offset = new Vector(scrollViewer.Offset.X, y);
    }

    private void StopMergeAutoScroll()
    {
        _mergeAutoScrollDirection = 0;
        _mergeAutoScrollTimer?.Stop();
    }

    private void OnToolsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && Vm != null
            && (Vm.IsSubPageVideoCut || Vm.IsSubPageVideoMerge)
            && Vm.HasLoadedVideo)
        {
            var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
            if (focused is not TextBox)
            {
                Vm.TogglePlayerPlayCommand.Execute(null);
                e.Handled = true;
            }
        }
    }
}

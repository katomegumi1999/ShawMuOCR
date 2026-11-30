using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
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

        var previewHost = this.FindControl<RecordingPreviewControl>("VideoPreviewHost");
        if (previewHost != null)
        {
            previewHost.HwndCreated += (s, hwnd) =>
            {
                Vm?.RegisterMainHwnd(hwnd);
            };
            previewHost.HwndDestroyed += (s, e) =>
            {
                Vm?.RegisterMainHwnd(IntPtr.Zero);
            };
            if (previewHost.Hwnd != IntPtr.Zero)
            {
                Vm?.RegisterMainHwnd(previewHost.Hwnd);
            }
            previewHost.SizeChanged += (s, e) =>
            {
                Vm?.UpdateVideoPlayerWindow();
            };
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

                var h = this.FindControl<RecordingPreviewControl>("VideoPreviewHost");
                if (h != null && h.Hwnd != IntPtr.Zero)
                {
                    _attachedVm.RegisterMainHwnd(h.Hwnd);
                }
            }
        };
    }

    private ToolsViewModel? _attachedVm;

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
            Title = "选择要截取的 MP4 视频文件",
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

    private void OnToolsKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && Vm != null && Vm.IsSubPageVideoCut && Vm.HasLoadedVideo)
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

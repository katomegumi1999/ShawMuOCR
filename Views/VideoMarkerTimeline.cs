using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace ShawMuOCR.Views;

/// <summary>
/// 视频标记时间轴：绘制播放进度与多个切分标记，支持鼠标点击/拖动直接定位播放位置。
/// </summary>
public class VideoMarkerTimeline : Control
{
    public static readonly StyledProperty<double> DurationProperty =
        AvaloniaProperty.Register<VideoMarkerTimeline, double>(nameof(Duration));

    public static readonly StyledProperty<double> PositionProperty =
        AvaloniaProperty.Register<VideoMarkerTimeline, double>(nameof(Position));

    public static readonly StyledProperty<IEnumerable<double>?> MarkersProperty =
        AvaloniaProperty.Register<VideoMarkerTimeline, IEnumerable<double>?>(nameof(Markers));

    private static readonly IBrush TrackBrush = new SolidColorBrush(Color.Parse("#2A2A30"));
    private static readonly IBrush ProgressBrush = new SolidColorBrush(Color.Parse("#3B82F6"));
    private static readonly IBrush MarkerBrush = new SolidColorBrush(Color.Parse("#F59E0B"));
    private static readonly IBrush PlayheadBrush = new SolidColorBrush(Color.Parse("#F5F5F5"));
    private static readonly IBrush LabelBrush = new SolidColorBrush(Color.Parse("#B9B9C0"));

    private INotifyCollectionChanged? _subscribedMarkers;
    private readonly Stopwatch _seekThrottle = Stopwatch.StartNew();

    /// <summary>用户点击或拖动时间轴请求定位到指定秒数。</summary>
    public event EventHandler<double>? SeekRequested;

    static VideoMarkerTimeline()
    {
        AffectsRender<VideoMarkerTimeline>(DurationProperty, PositionProperty, MarkersProperty);
    }

    public VideoMarkerTimeline()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
        MinHeight = 46;
    }

    /// <summary>视频总时长（秒）。</summary>
    public double Duration
    {
        get => GetValue(DurationProperty);
        set => SetValue(DurationProperty, value);
    }

    /// <summary>当前播放位置（秒）。</summary>
    public double Position
    {
        get => GetValue(PositionProperty);
        set => SetValue(PositionProperty, value);
    }

    /// <summary>切分标记时间点集合（秒）。</summary>
    public IEnumerable<double>? Markers
    {
        get => GetValue(MarkersProperty);
        set => SetValue(MarkersProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == MarkersProperty)
        {
            if (_subscribedMarkers != null)
            {
                _subscribedMarkers.CollectionChanged -= OnMarkersCollectionChanged;
            }

            _subscribedMarkers = change.NewValue as INotifyCollectionChanged;
            if (_subscribedMarkers != null)
            {
                _subscribedMarkers.CollectionChanged += OnMarkersCollectionChanged;
            }

            InvalidateVisual();
        }
    }

    private void OnMarkersCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateVisual();

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        double width = Bounds.Width;
        double height = Bounds.Height;
        if (width <= 2 || height <= 2) return;

        var trackRect = new Rect(0, 16, width, 16);
        context.DrawRectangle(TrackBrush, null, new RoundedRect(trackRect, 4));

        double duration = Duration;
        double position = Position;
        if (duration > 0)
        {
            double progressWidth = Math.Clamp(position / duration, 0, 1) * width;
            if (progressWidth > 0.5)
            {
                context.DrawRectangle(ProgressBrush, null, new RoundedRect(new Rect(0, 16, progressWidth, 16), 4));
            }
        }

        if (Markers != null)
        {
            foreach (double marker in Markers)
            {
                if (double.IsNaN(marker) || double.IsInfinity(marker) || marker < 0) continue;
                if (duration > 0 && marker > duration) continue;

                double x = duration > 0 ? Math.Clamp(marker / duration, 0, 1) * width : 0;
                context.DrawLine(new Pen(MarkerBrush, 2), new Point(x, 8), new Point(x, height - 6));
                context.DrawEllipse(MarkerBrush, null, new Point(x, 9), 3, 3);

                string label = FormatTime(marker);
                var text = new FormattedText(
                    label,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"),
                    9,
                    LabelBrush);
                double labelX = Math.Clamp(x - text.Width / 2, 0, Math.Max(0, width - text.Width));
                context.DrawText(text, new Point(labelX, height - 5 - text.Height));
            }
        }

        if (duration > 0)
        {
            double playheadX = Math.Clamp(position / duration, 0, 1) * width;
            context.DrawLine(new Pen(PlayheadBrush, 1.5), new Point(playheadX, 8), new Point(playheadX, height - 6));
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        e.Pointer.Capture(this);
        SeekToPointer(e);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        // 拖动定位时限流，避免高频 Seek 压垮原生解码管线
        if (_seekThrottle.ElapsedMilliseconds < 60) return;
        SeekToPointer(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        e.Pointer.Capture(null);
    }

    private void SeekToPointer(PointerEventArgs e)
    {
        double duration = Duration;
        if (duration <= 0 || Bounds.Width <= 0) return;

        _seekThrottle.Restart();
        double ratio = Math.Clamp(e.GetPosition(this).X / Bounds.Width, 0, 1);
        SeekRequested?.Invoke(this, ratio * duration);
    }

    private static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) seconds = 0;
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}.{ts.Milliseconds / 100}";
    }
}

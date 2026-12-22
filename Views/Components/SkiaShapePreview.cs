using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using ShawMuOCR.Core.Editor;

namespace ShawMuOCR.Views.Components;

/// <summary>
/// 截图标注的即时预览层：直接把「正在拖拽的那一个图元」交给图元自己的 Render 绘制，
/// 与松手后落进文档、导出时的绘制完全同源，不再用 Avalonia Shape 控件模拟一遍描边语义。
/// </summary>
public sealed class SkiaShapePreview : Control
{
    private IImageElement? _element;
    private double _displayScale = 1.0;

    public SkiaShapePreview()
    {
        IsHitTestVisible = false;
        Focusable = false;
    }

    /// <summary>
    /// 更新当前预览图元。传 null 清空。图元坐标是原图像素，displayScale 负责映射到控件 DIP。
    /// </summary>
    public void Update(IImageElement? element, double displayScale)
    {
        _element = element;
        _displayScale = displayScale > 0 ? displayScale : 1.0;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_element is null || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return;
        }

        context.Custom(new PreviewDrawOperation(_element, _displayScale, new Rect(Bounds.Size)));
    }

    private sealed class PreviewDrawOperation : ICustomDrawOperation
    {
        private readonly IImageElement _element;
        private readonly double _displayScale;
        private readonly Rect _bounds;

        public PreviewDrawOperation(IImageElement element, double displayScale, Rect bounds)
        {
            _element = element;
            _displayScale = displayScale;
            _bounds = bounds;
        }

        public Rect Bounds => _bounds;

        public bool HitTest(Point p) => false;

        public bool HitTest(Geometry geometry) => false;

        public bool Equals(ICustomDrawOperation? other) => false;

        public void Dispose()
        {
        }

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null)
            {
                return;
            }

            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;
            canvas.Save();
            canvas.Scale((float)_displayScale);
            _element.Render(canvas);
            canvas.Restore();
        }
    }
}

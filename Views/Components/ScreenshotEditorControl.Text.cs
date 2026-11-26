using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using ShawMuOCR.Core.Editor;

namespace ShawMuOCR.Views.Components;

/// <summary>
/// 截图标注窗口 - 透明自适应动态扩增内联文字输入框 (Text Editing) 模块
/// </summary>
public partial class ScreenshotEditorControl
{
    private Point _textInsertPoint;
    private TextElement? _editingTextElement;
    // 新建文字框时锚定鼠标点击点作为框中心；null = 按左上角定位（重新编辑既有文字）
    private Point? _textCenterAnchor;

    private void StartEditingTextElement(TextElement targetText)
    {
        _editingTextElement = targetText;
        _customFontSize = targetText.FontSize;
        if (FontSizeTextBox != null)
        {
            FontSizeTextBox.Text = ((int)Math.Round(targetText.FontSize)).ToString();
        }
        _currentStrokeWidth = targetText.StrokeWidth;
        if (StrokeSlider != null)
        {
            StrokeSlider.Value = targetText.StrokeWidth;
        }
        ApplyColor(targetText.Color);
        _selectedElement = null;
        UpdateSelectionHighlight();

        // 重新渲染底图：跳过正在编辑的文字要素，避免两层文字重影
        RefreshDisplay();

        // 开启内联输入框并加载原文字
        ShowInlineTextBox(new Point(targetText.X * _displayScale - 4, targetText.Y * _displayScale - 3), targetText.Text);
    }

    private void ShowInlineTextBox(Point pt, string initialText = "", bool centerOnCursor = false)
    {
        // 先定锚点：新建时以鼠标点击点为中心展开；重新编辑既有文字时保持左上角锚定，避免框跳位
        _textCenterAnchor = centerOnCursor ? pt : (Point?)null;

        InlineTextBox.Text = initialText;

        float fontSize = GetCurrentFontSize();
        InlineTextBox.FontSize = Math.Max(12, fontSize * _displayScale);
        InlineTextBox.FontWeight = _currentStrokeWidth <= 2.5f ? FontWeight.Normal : (_currentStrokeWidth <= 6f ? FontWeight.SemiBold : FontWeight.Bold);

        var avaloniaColor = Color.FromArgb(_currentColor.Alpha, _currentColor.Red, _currentColor.Green, _currentColor.Blue);
        InlineTextBox.Foreground = new SolidColorBrush(avaloniaColor);
        InlineTextBox.CaretBrush = new SolidColorBrush(avaloniaColor);

        // 先按当前文本与字号算出尺寸，再据此定位（居中需要预知宽高）
        // 允许文本框定位超出图片边界，确保超出图片边界时仍可自然输入与显示
        AdjustInlineTextBoxSize();
        ApplyInlineTextBoxPosition(pt);

        InlineTextBox.IsVisible = true;

        ReactivateWindowAndIme();
        InlineTextBox.Focus();
        if (!string.IsNullOrEmpty(initialText))
        {
            InlineTextBox.CaretIndex = initialText.Length;
        }
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            ReactivateWindowAndIme();
            InlineTextBox.Focus();
            if (!string.IsNullOrEmpty(initialText))
            {
                InlineTextBox.SelectAll();
            }
        }, Avalonia.Threading.DispatcherPriority.Input);
    }

    private void OnInlineTextBoxTextChanged(object? sender, TextChangedEventArgs e)
    {
        AdjustInlineTextBoxSize();
        ApplyInlineTextBoxPosition();
    }

    /// <summary>
    /// 依据锚点定位内联文字框，并同步记录提交用的左上角坐标。
    /// 居中锚定：内容增长时框始终围绕鼠标点击点向四周对称展开；
    /// 非居中（重新编辑既有文字）：左上角保持在原位置不动。
    /// </summary>
    private void ApplyInlineTextBoxPosition(Point? leftTopFallback = null)
    {
        double left, top;
        if (_textCenterAnchor is Point center)
        {
            left = center.X - InlineTextBox.Width / 2.0;
            top = center.Y - InlineTextBox.Height / 2.0;
        }
        else
        {
            left = leftTopFallback?.X ?? _textInsertPoint.X;
            top = leftTopFallback?.Y ?? _textInsertPoint.Y;
        }

        Canvas.SetLeft(InlineTextBox, left);
        Canvas.SetTop(InlineTextBox, top);
        _textInsertPoint = new Point(left, top);
    }

    private void AdjustInlineTextBoxSize()
    {
        string text = InlineTextBox.Text ?? string.Empty;
        // 统一 \r\n / \r 为 \n，避免行尾残留 \r 参与宽度估算
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        double fontSize = InlineTextBox.FontSize;
        double lineH = fontSize * 1.35;

        double maxLineLen = 0;
        foreach (var line in lines)
        {
            double lineW = 0;
            foreach (char ch in line)
            {
                lineW += (ch > 127) ? fontSize : (fontSize * 0.55);
            }
            if (lineW > maxLineLen) maxLineLen = lineW;
        }

        double w = Math.Max(50, maxLineLen + fontSize + 20);
        double h = Math.Max(fontSize * 1.4, lines.Length * lineH + 12);

        InlineTextBox.Width = w;
        InlineTextBox.Height = h;
    }

    private void CommitInlineText()
    {
        if (_doc == null || !InlineTextBox.IsVisible) return;

        string text = (InlineTextBox.Text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        Point? centerAnchor = _textCenterAnchor;
        InlineTextBox.IsVisible = false;
        _textCenterAnchor = null;

        // 如果是重新编辑既有文字要素
        if (_editingTextElement != null)
        {
            var target = _editingTextElement;
            _editingTextElement = null;

            if (string.IsNullOrEmpty(text))
            {
                _doc.RemoveElement(target);
                _selectedElement = null;
            }
            else
            {
                var oldState = target.Clone() as TextElement;
                target.Text = text;
                target.FontSize = GetCurrentFontSize();
                target.Color = _currentColor;
                target.StrokeWidth = _currentStrokeWidth;
                target.IsBold = _currentStrokeWidth > 2.5f;
                if (oldState != null && (oldState.Text != target.Text || Math.Abs(oldState.FontSize - target.FontSize) > 0.1f || oldState.Color != target.Color || Math.Abs(oldState.StrokeWidth - target.StrokeWidth) > 0.1f))
                {
                    _doc.UndoRedo.Execute(new TransformElementCommand(target, oldState, target.Clone()));
                }
                _selectedElement = target;
            }

            RefreshDisplay();
            UpdateSelectionHighlight();
            return;
        }

        if (!string.IsNullOrEmpty(text))
        {
            float fontSize = GetCurrentFontSize();
            bool isBold = _currentStrokeWidth > 2.5f;

            float imgX, imgY;
            if (centerAnchor is Point anchor)
            {
                // 文字块整体以鼠标点击点为中心，与输入框内的居中显示保持一致
                float anchorX = (float)(anchor.X / _displayScale);
                float anchorY = (float)(anchor.Y / _displayScale);
                var (textW, textH) = TextElement.MeasureTextBlock(text, fontSize, _currentStrokeWidth, isBold);
                imgX = anchorX - textW / 2f;
                imgY = anchorY - textH / 2f;
            }
            else
            {
                imgX = (float)(_textInsertPoint.X / _displayScale);
                imgY = (float)(_textInsertPoint.Y / _displayScale);
            }

            _doc.AddElement(new TextElement
            {
                X = imgX,
                Y = imgY,
                Text = text,
                Color = _currentColor,
                FontSize = fontSize,
                StrokeWidth = _currentStrokeWidth,
                IsBold = isBold
            });

            RefreshDisplay();
        }
    }

    private void OnInlineTextBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        CommitInlineText();
    }

    private void OnInlineTextBoxKeyDown(object? sender, KeyEventArgs e)
    {
        // 按 Enter 直接提交保存（Shift+Enter 允许换行）
        if (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            CommitInlineText();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CommitInlineText();
            e.Handled = true;
        }
    }
}

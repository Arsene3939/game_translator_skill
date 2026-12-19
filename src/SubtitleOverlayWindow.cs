using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;

namespace GameTranslator
{
    /// <summary>
    /// Broadcast-style outlined text element (crisp stroke + fill, zero background box)
    /// with cached frozen Geometry & Pen so moving or scrolling never rebuilds glyph paths.
    /// </summary>
    public class OutlinedTextBlock : FrameworkElement
    {
        private static readonly System.Windows.Media.FontFamily SharedFontFamily = new System.Windows.Media.FontFamily("Microsoft JhengHei UI");

        public string Text
        {
            get { return _text; }
            set
            {
                string v = value ?? "";
                if (_text == v) return;
                _text = v;
                InvalidateGeometryCache(true);
            }
        }
        public double FontSize
        {
            get { return _fontSize; }
            set
            {
                if (Math.Abs(_fontSize - value) < 0.05) return;
                _fontSize = value;
                InvalidateGeometryCache(true);
            }
        }
        public FontWeight FontWeight
        {
            get { return _fontWeight; }
            set
            {
                if (_fontWeight == value) return;
                _fontWeight = value;
                InvalidateGeometryCache(true);
            }
        }
        public System.Windows.Media.Brush Fill
        {
            get { return _fill; }
            set
            {
                if (ReferenceEquals(_fill, value)) return;
                _fill = value;
                InvalidateVisual();
            }
        }
        public System.Windows.Media.Brush Stroke
        {
            get { return _stroke; }
            set
            {
                if (ReferenceEquals(_stroke, value)) return;
                _stroke = value;
                _cachedPen = null;
                InvalidateVisual();
            }
        }
        public double StrokeThickness
        {
            get { return _strokeThickness; }
            set
            {
                if (Math.Abs(_strokeThickness - value) < 0.05) return;
                _strokeThickness = value;
                _cachedPen = null;
                InvalidateGeometryCache(true);
            }
        }
        public TextAlignment TextAlignment
        {
            get { return _alignment; }
            set
            {
                if (_alignment == value) return;
                _alignment = value;
                InvalidateGeometryCache(false);
            }
        }
        public double MaxTextWidth
        {
            get { return _maxTextWidth; }
            set
            {
                if (Math.Abs(_maxTextWidth - value) < 0.5) return;
                _maxTextWidth = value;
                InvalidateGeometryCache(true);
            }
        }

        private string _text = "";
        private double _fontSize = 24;
        private FontWeight _fontWeight = FontWeights.Bold;
        private System.Windows.Media.Brush _fill = System.Windows.Media.Brushes.White;
        private System.Windows.Media.Brush _stroke = System.Windows.Media.Brushes.Black;
        private double _strokeThickness = 3.5;
        private TextAlignment _alignment = TextAlignment.Left;
        private double _maxTextWidth = 1000;

        private double _cachedMaxW = -1;
        private double _cachedPpd = -1;
        private System.Windows.Size _cachedSize = System.Windows.Size.Empty;
        private Geometry _cachedGeom;
        private System.Windows.Media.Pen _cachedPen;

        private void InvalidateGeometryCache(bool affectsMeasure)
        {
            _cachedMaxW = -1;
            _cachedSize = System.Windows.Size.Empty;
            _cachedGeom = null;
            if (affectsMeasure) InvalidateMeasure();
            InvalidateVisual();
        }

        private double ComputeEffectiveMaxWidth(double constraintWidth)
        {
            double avail = double.IsInfinity(constraintWidth) ? _maxTextWidth : (constraintWidth - _strokeThickness * 2);
            return Math.Max(40, Math.Min(_maxTextWidth, avail));
        }

        private void EnsureCache(double constraintWidth, bool needGeometry)
        {
            double maxW = ComputeEffectiveMaxWidth(constraintWidth);
            double ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            bool sameLayout = (_cachedMaxW >= 0 && Math.Abs(_cachedMaxW - maxW) < 0.5 && Math.Abs(_cachedPpd - ppd) < 0.01);
            if (sameLayout && (!needGeometry || _cachedGeom != null))
                return;

            var tf = new Typeface(SharedFontFamily, FontStyles.Normal, _fontWeight, FontStretches.Normal);
            var ft = new FormattedText(_text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, tf, _fontSize, _fill, ppd);
            ft.TextAlignment = _alignment;
            ft.MaxTextWidth = maxW;
            ft.LineHeight = _fontSize * 1.32;

            _cachedMaxW = maxW;
            _cachedPpd = ppd;
            _cachedSize = new System.Windows.Size(
                Math.Ceiling(ft.WidthIncludingTrailingWhitespace + _strokeThickness * 2),
                Math.Ceiling(ft.Height + _strokeThickness * 2));

            if (needGeometry)
            {
                var geom = ft.BuildGeometry(new System.Windows.Point(_strokeThickness, _strokeThickness));
                if (geom != null && geom.CanFreeze) geom.Freeze();
                _cachedGeom = geom;
            }
            else
            {
                _cachedGeom = null;
            }
        }

        protected override System.Windows.Size MeasureOverride(System.Windows.Size availableSize)
        {
            if (string.IsNullOrEmpty(_text)) return new System.Windows.Size(0, 0);
            EnsureCache(availableSize.Width, false);
            return _cachedSize;
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (string.IsNullOrEmpty(_text)) return;
            double renderConstraint = _cachedMaxW >= 0 ? (_cachedMaxW + _strokeThickness * 2) : (ActualWidth > 0 ? ActualWidth : _maxTextWidth);
            EnsureCache(renderConstraint, true);
            if (_cachedGeom == null) return;
            if (_strokeThickness > 0 && _stroke != null)
            {
                if (_cachedPen == null)
                {
                    var pen = new System.Windows.Media.Pen(_stroke, _strokeThickness * 2.0);
                    pen.LineJoin = PenLineJoin.Round;
                    if (pen.CanFreeze) pen.Freeze();
                    _cachedPen = pen;
                }
                dc.DrawGeometry(null, _cachedPen, _cachedGeom);
            }
            dc.DrawGeometry(_fill, null, _cachedGeom);
        }
    }

    /// <summary>
    /// Dedicated lightweight transparent floating window for the scrollable reading panel
    /// (documents, mail letters, and long >threshold translations).
    /// Moving uses Win32 SetWindowPos(SWP_NOSIZE) so DWM translates the window surface on GPU
    /// with zero WPF re-rendering and zero full-screen UpdateLayeredWindow readback.
    /// </summary>
    internal class ScrollReaderWindow : Window
    {
        private enum DragMode { None, Move, ResizeRight, ResizeBottom, ResizeCorner }

        private readonly Border _hostBorder;
        private readonly Border _dragBar;
        private readonly Border _dragPill;
        private readonly Border _resizeRightGrip;
        private readonly Border _resizeBottomGrip;
        private readonly Border _resizeCornerGrip;
        private readonly Border _cornerIndicator;
        private readonly ScrollViewer _scrollViewer;
        private readonly OutlinedTextBlock _scrollSpeaker;
        private readonly OutlinedTextBlock _scrollBody;
        private readonly SolidColorBrush _hoverBorderBrush;

        private readonly Action<bool, RoiRect> _onRectCommitted;
        private readonly Action<bool> _onResetRequested;

        private IntPtr _hwnd = IntPtr.Zero;
        private bool _wgcActive;
        private bool _interactive;
        private bool _isMail;
        private bool _hoverChromeVisible;
        private string _lastScrollText = "";

        private Rectangle _gameClientRect = Rectangle.Empty;
        private int _winPxLeft, _winPxTop, _winPxW, _winPxH;
        private double _dpiX = 1.0, _dpiY = 1.0;

        private DragMode _dragMode = DragMode.None;
        private UIElement _dragCaptureEl;
        private Native.POINT _dragStartScreenPt;
        private Native.POINT _dragLastScreenPt;
        private int _dragStartPxLeft, _dragStartPxTop, _dragStartPxW, _dragStartPxH;
        private bool _dragMoved;
        private bool _dragIsMail;
        private bool _dragRenderHooked;

        public IntPtr Hwnd { get { return _hwnd; } }
        public bool IsDragging { get { return _dragMode != DragMode.None; } }

        public ScrollReaderWindow(Action<bool, RoiRect> onRectCommitted, Action<bool> onResetRequested)
        {
            _onRectCommitted = onRectCommitted;
            _onResetRequested = onResetRequested;

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = System.Windows.Media.Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.Manual;

            _scrollSpeaker = new OutlinedTextBlock
            {
                Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(125, 211, 252)),
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(235, 8, 13, 24)),
                StrokeThickness = 2.6,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 3)
            };
            _scrollBody = new OutlinedTextBlock
            {
                Fill = System.Windows.Media.Brushes.White,
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(242, 8, 13, 24)),
                StrokeThickness = 3.0,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            var scrollStack = new StackPanel
            {
                Margin = new Thickness(2, 2, 10, 4)
            };
            scrollStack.Children.Add(_scrollSpeaker);
            scrollStack.Children.Add(_scrollBody);

            _scrollViewer = new ScrollViewer
            {
                // Alpha = 1/255 is visually 100% transparent while keeping the whole panel hit-testable
                Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(1, 0, 0, 0)),
                VerticalScrollBarVisibility = ScrollBarVisibility.Visible,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = false,
                CanContentScroll = false,
                Content = scrollStack
            };
            ApplySlimScrollBarStyle(_scrollViewer);
            _scrollViewer.PreviewMouseWheel += delegate(object s, MouseWheelEventArgs e)
            {
                double nextOffset = _scrollViewer.VerticalOffset - e.Delta * 0.45;
                if (nextOffset < 0) nextOffset = 0;
                if (nextOffset > _scrollViewer.ScrollableHeight) nextOffset = _scrollViewer.ScrollableHeight;
                _scrollViewer.ScrollToVerticalOffset(nextOffset);
                e.Handled = true;
            };

            var hitTransparent = new SolidColorBrush(System.Windows.Media.Color.FromArgb(1, 0, 0, 0));
            hitTransparent.Freeze();
            _hoverBorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(105, 240, 224, 178));
            _hoverBorderBrush.Freeze();

            _dragPill = new Border
            {
                Width = 48,
                Height = 4,
                CornerRadius = new CornerRadius(2),
                Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(205, 240, 224, 178)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.0,
                IsHitTestVisible = false
            };
            _dragBar = new Border
            {
                Height = 14,
                Background = hitTransparent,
                Cursor = Cursors.SizeAll,
                ToolTip = "拖曳移動｜雙擊重設位置與大小",
                Child = _dragPill
            };
            _dragBar.PreviewMouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (!_interactive) return;
                if (e.ClickCount >= 2)
                {
                    if (_dragMode != DragMode.None) FinishDrag(false);
                    var cb = _onResetRequested;
                    if (cb != null) cb(_isMail);
                    e.Handled = true;
                    return;
                }
                BeginDrag(_dragBar, DragMode.Move, e);
            };
            _dragBar.MouseLeftButtonUp += OnDragEnd;

            _scrollViewer.PreviewMouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (!_interactive) return;
                if (IsInsideScrollBar(e.OriginalSource as DependencyObject)) return;
                BeginDrag(_scrollViewer, DragMode.Move, e);
            };
            _scrollViewer.MouseLeftButtonUp += OnDragEnd;

            _resizeRightGrip = new Border
            {
                Width = 6,
                Background = hitTransparent,
                Cursor = Cursors.SizeWE
            };
            _resizeRightGrip.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (_interactive) BeginDrag(_resizeRightGrip, DragMode.ResizeRight, e);
            };
            _resizeRightGrip.MouseLeftButtonUp += OnDragEnd;

            _resizeBottomGrip = new Border
            {
                Height = 6,
                Background = hitTransparent,
                Cursor = Cursors.SizeNS
            };
            _resizeBottomGrip.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (_interactive) BeginDrag(_resizeBottomGrip, DragMode.ResizeBottom, e);
            };
            _resizeBottomGrip.MouseLeftButtonUp += OnDragEnd;

            _cornerIndicator = new Border
            {
                Width = 8,
                Height = 8,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 1, 1),
                BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(215, 240, 224, 178)),
                BorderThickness = new Thickness(0, 0, 2, 2),
                Opacity = 0.0,
                IsHitTestVisible = false
            };
            _resizeCornerGrip = new Border
            {
                Width = 14,
                Height = 14,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = hitTransparent,
                Cursor = Cursors.SizeNWSE,
                Child = _cornerIndicator
            };
            _resizeCornerGrip.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (_interactive) BeginDrag(_resizeCornerGrip, DragMode.ResizeCorner, e);
            };
            _resizeCornerGrip.MouseLeftButtonUp += OnDragEnd;

            var readerGrid = new Grid { Background = System.Windows.Media.Brushes.Transparent };
            readerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            readerGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            readerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            readerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            readerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Grid.SetRow(_dragBar, 0);
            Grid.SetColumn(_dragBar, 0);
            Grid.SetColumnSpan(_dragBar, 2);
            readerGrid.Children.Add(_dragBar);

            Grid.SetRow(_scrollViewer, 1);
            Grid.SetColumn(_scrollViewer, 0);
            readerGrid.Children.Add(_scrollViewer);

            Grid.SetRow(_resizeRightGrip, 1);
            Grid.SetColumn(_resizeRightGrip, 1);
            readerGrid.Children.Add(_resizeRightGrip);

            Grid.SetRow(_resizeBottomGrip, 2);
            Grid.SetColumn(_resizeBottomGrip, 0);
            readerGrid.Children.Add(_resizeBottomGrip);

            Grid.SetRow(_resizeCornerGrip, 1);
            Grid.SetRowSpan(_resizeCornerGrip, 2);
            Grid.SetColumn(_resizeCornerGrip, 0);
            Grid.SetColumnSpan(_resizeCornerGrip, 2);
            Panel.SetZIndex(_resizeCornerGrip, 10);
            readerGrid.Children.Add(_resizeCornerGrip);

            _hostBorder = new Border
            {
                Background = System.Windows.Media.Brushes.Transparent,
                BorderBrush = System.Windows.Media.Brushes.Transparent,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Child = readerGrid
            };
            Content = _hostBorder;

            MouseEnter += delegate { SetHoverChrome(true); };
            MouseLeave += delegate { if (_dragMode == DragMode.None) SetHoverChrome(false); };
            SourceInitialized += OnSourceInitialized;
            Closed += delegate { if (_dragMode != DragMode.None) FinishDrag(false); };
        }

        private static void ApplySlimScrollBarStyle(ScrollViewer sv)
        {
            const string xaml =
                "<Style xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" " +
                "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" " +
                "TargetType=\"{x:Type ScrollBar}\">" +
                "<Setter Property=\"Width\" Value=\"6\"/>" +
                "<Setter Property=\"MinWidth\" Value=\"6\"/>" +
                "<Setter Property=\"Margin\" Value=\"6,2,0,2\"/>" +
                "<Setter Property=\"Background\" Value=\"Transparent\"/>" +
                "<Setter Property=\"Template\">" +
                "<Setter.Value>" +
                "<ControlTemplate TargetType=\"{x:Type ScrollBar}\">" +
                "<Grid Background=\"Transparent\">" +
                "<Border Width=\"4\" CornerRadius=\"2\" Background=\"#40FFFFFF\" HorizontalAlignment=\"Center\"/>" +
                "<Track x:Name=\"PART_Track\" IsDirectionReversed=\"True\">" +
                "<Track.DecreaseRepeatButton>" +
                "<RepeatButton Command=\"ScrollBar.PageUpCommand\" Focusable=\"False\">" +
                "<RepeatButton.Template>" +
                "<ControlTemplate TargetType=\"{x:Type RepeatButton}\">" +
                "<Border Background=\"Transparent\"/>" +
                "</ControlTemplate>" +
                "</RepeatButton.Template>" +
                "</RepeatButton>" +
                "</Track.DecreaseRepeatButton>" +
                "<Track.Thumb>" +
                "<Thumb Focusable=\"False\">" +
                "<Thumb.Template>" +
                "<ControlTemplate TargetType=\"{x:Type Thumb}\">" +
                "<Border Width=\"6\" MinHeight=\"24\" CornerRadius=\"3\" Background=\"#CDF0E0B2\"/>" +
                "</ControlTemplate>" +
                "</Thumb.Template>" +
                "</Thumb>" +
                "</Track.Thumb>" +
                "<Track.IncreaseRepeatButton>" +
                "<RepeatButton Command=\"ScrollBar.PageDownCommand\" Focusable=\"False\">" +
                "<RepeatButton.Template>" +
                "<ControlTemplate TargetType=\"{x:Type RepeatButton}\">" +
                "<Border Background=\"Transparent\"/>" +
                "</ControlTemplate>" +
                "</RepeatButton.Template>" +
                "</RepeatButton>" +
                "</Track.IncreaseRepeatButton>" +
                "</Track>" +
                "</Grid>" +
                "</ControlTemplate>" +
                "</Setter.Value>" +
                "</Setter>" +
                "</Style>";
            try
            {
                var style = XamlReader.Parse(xaml) as Style;
                if (style != null)
                    sv.Resources.Add(typeof(ScrollBar), style);
            }
            catch { }
        }

        private static bool IsInsideScrollBar(DependencyObject src)
        {
            var cur = src;
            while (cur != null)
            {
                if (cur is ScrollBar) return true;
                if (cur is Visual || cur is System.Windows.Media.Media3D.Visual3D)
                    cur = VisualTreeHelper.GetParent(cur);
                else
                    cur = LogicalTreeHelper.GetParent(cur);
            }
            return false;
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            Native.MakeNoActivateToolWindow(_hwnd);
            ApplyCaptureAffinity();
        }

        private void ApplyCaptureAffinity()
        {
            try
            {
                if (_hwnd == IntPtr.Zero) _hwnd = new WindowInteropHelper(this).Handle;
                if (_hwnd == IntPtr.Zero) return;
                uint affinity = (!_wgcActive) ? Native.WDA_EXCLUDEFROMCAPTURE : Native.WDA_NONE;
                Native.SetWindowDisplayAffinity(_hwnd, affinity);
            }
            catch { }
        }

        private void SetHoverChrome(bool visible)
        {
            bool show = visible && _interactive;
            if (_hoverChromeVisible == show) return;
            _hoverChromeVisible = show;
            _hostBorder.BorderBrush = show ? (System.Windows.Media.Brush)_hoverBorderBrush : System.Windows.Media.Brushes.Transparent;
            _dragPill.Opacity = show ? 0.85 : 0.0;
            _cornerIndicator.Opacity = show ? 0.85 : 0.0;
        }

        private void UpdateBodyBitmapCache(double dpiX)
        {
            // Cache rasterized outlined text on GPU when height is within safe DirectX texture limits
            // so scrolling through long documents stays at 60-144 FPS with zero vector re-rasterization.
            try
            {
                double maxW = _scrollBody.MaxTextWidth;
                _scrollBody.Measure(new System.Windows.Size(maxW + 16, double.PositiveInfinity));
                double desiredH = _scrollBody.DesiredSize.Height;
                if (desiredH > 10 && desiredH * _dpiY < 2048.0 && (maxW + 16) * dpiX < 2048.0)
                {
                    double scale = Math.Max(1.0, Math.Min(2.0, dpiX));
                    var existing = _scrollBody.CacheMode as BitmapCache;
                    if (existing == null || Math.Abs(existing.RenderAtScale - scale) > 0.05)
                    {
                        _scrollBody.CacheMode = new BitmapCache
                        {
                            RenderAtScale = scale,
                            SnapsToDevicePixels = true
                        };
                    }
                }
                else
                {
                    if (_scrollBody.CacheMode != null) _scrollBody.CacheMode = null;
                }
            }
            catch { }
        }

        public void ShowReader(Rectangle gameClientRect, int pxLeft, int pxTop, int pxW, int pxH,
            double dpiX, double dpiY, string speakerZh, string dialogueZh,
            double spkSize, double bodySize, bool interactive, bool isMail, bool wgcActive)
        {
            if (!interactive && _dragMode != DragMode.None)
                FinishDrag(false);

            _gameClientRect = gameClientRect;
            _dpiX = Math.Max(0.5, dpiX);
            _dpiY = Math.Max(0.5, dpiY);
            _interactive = interactive;
            _isMail = isMail;

            if (_wgcActive != wgcActive)
            {
                _wgcActive = wgcActive;
                ApplyCaptureAffinity();
            }

            var gripVis = interactive ? Visibility.Visible : Visibility.Collapsed;
            _dragBar.Visibility = gripVis;
            _resizeRightGrip.Visibility = gripVis;
            _resizeBottomGrip.Visibility = gripVis;
            _resizeCornerGrip.Visibility = gripVis;
            if (!interactive) SetHoverChrome(false);

            bool hasSpk = !string.IsNullOrWhiteSpace(speakerZh);
            _scrollSpeaker.FontSize = spkSize;
            _scrollSpeaker.Text = hasSpk ? speakerZh : "";
            _scrollSpeaker.Visibility = hasSpk ? Visibility.Visible : Visibility.Collapsed;

            _scrollBody.FontSize = bodySize;
            _scrollBody.Text = dialogueZh ?? "";

            bool textChanged = (_lastScrollText != _scrollBody.Text);
            if (textChanged)
            {
                _lastScrollText = _scrollBody.Text;
                _scrollViewer.ScrollToTop();
            }

            // Pre-apply wrapping width & initial DIP bounds before first Show() to prevent any 1-frame flash
            if (_dragMode == DragMode.None)
            {
                double widthDip = pxW / _dpiX;
                double textMaxW = Math.Max(120, widthDip - (interactive ? 38 : 32));
                _scrollSpeaker.MaxTextWidth = textMaxW;
                _scrollBody.MaxTextWidth = textMaxW;
                if (!IsVisible)
                {
                    Left = pxLeft / _dpiX;
                    Top = pxTop / _dpiY;
                    Width = widthDip;
                    Height = pxH / _dpiY;
                }
            }

            bool wasVisible = IsVisible;
            if (!wasVisible) Show();
            if (_hwnd == IntPtr.Zero) _hwnd = new WindowInteropHelper(this).Handle;

            // While user is actively dragging/resizing, preserve their live window bounds
            if (_dragMode == DragMode.None)
            {
                bool boundsChanged = (!wasVisible || _winPxLeft != pxLeft || _winPxTop != pxTop || _winPxW != pxW || _winPxH != pxH);
                bool sizeChanged = (!wasVisible || _winPxW != pxW || _winPxH != pxH);
                _winPxLeft = pxLeft;
                _winPxTop = pxTop;
                _winPxW = pxW;
                _winPxH = pxH;

                if (boundsChanged && _hwnd != IntPtr.Zero)
                {
                    Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, pxLeft, pxTop, pxW, pxH,
                        Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
                }

                if (textChanged || sizeChanged)
                    UpdateBodyBitmapCache(_dpiX);
            }
            else if (textChanged)
            {
                UpdateBodyBitmapCache(_dpiX);
            }
        }

        public void HideReader()
        {
            if (_dragMode != DragMode.None) FinishDrag(false);
            SetHoverChrome(false);
            _interactive = false;
            if (IsVisible) Hide();
        }

        public void ClearScrollState()
        {
            _lastScrollText = "";
        }

        private void BeginDrag(UIElement captureEl, DragMode mode, MouseButtonEventArgs e)
        {
            if (!_interactive || _gameClientRect.Width < 100 || _gameClientRect.Height < 100) return;
            Native.POINT pt;
            if (!Native.GetCursorPos(out pt)) return;

            _dragMode = mode;
            _dragCaptureEl = captureEl;
            _dragStartScreenPt = pt;
            _dragLastScreenPt = pt;
            _dragStartPxLeft = _winPxLeft;
            _dragStartPxTop = _winPxTop;
            _dragStartPxW = _winPxW;
            _dragStartPxH = _winPxH;
            _dragMoved = false;
            _dragIsMail = _isMail;
            SetHoverChrome(true);
            try { captureEl.CaptureMouse(); } catch { }
            if (!_dragRenderHooked)
            {
                CompositionTarget.Rendering += OnDragRenderTick;
                _dragRenderHooked = true;
            }
            e.Handled = true;
        }

        private void OnDragRenderTick(object sender, EventArgs e)
        {
            if (_dragMode == DragMode.None || _hwnd == IntPtr.Zero || _gameClientRect.Width < 100 || _gameClientRect.Height < 100)
            {
                if (_dragMode != DragMode.None) FinishDrag(false);
                else if (_dragRenderHooked)
                {
                    CompositionTarget.Rendering -= OnDragRenderTick;
                    _dragRenderHooked = false;
                }
                return;
            }

            if (!Native.IsPrimaryMouseButtonDown())
            {
                FinishDrag(true);
                return;
            }

            Native.POINT cur;
            if (!Native.GetCursorPos(out cur)) return;
            if (cur.X == _dragLastScreenPt.X && cur.Y == _dragLastScreenPt.Y) return;
            _dragLastScreenPt = cur;

            int dxPx = cur.X - _dragStartScreenPt.X;
            int dyPx = cur.Y - _dragStartScreenPt.Y;
            if (Math.Abs(dxPx) >= 2 || Math.Abs(dyPx) >= 2) _dragMoved = true;

            if (_dragMode == DragMode.Move)
            {
                // Pure DWM hardware window move: ZERO WPF re-render, ZERO GPU->CPU readback!
                int maxLeft = Math.Max(_gameClientRect.Left, _gameClientRect.Right - _winPxW);
                int maxTop = Math.Max(_gameClientRect.Top, _gameClientRect.Bottom - _winPxH);
                int newLeft = ClampInt(_dragStartPxLeft + dxPx, _gameClientRect.Left, maxLeft);
                int newTop = ClampInt(_dragStartPxTop + dyPx, _gameClientRect.Top, maxTop);
                if (newLeft != _winPxLeft || newTop != _winPxTop)
                {
                    _winPxLeft = newLeft;
                    _winPxTop = newTop;
                    Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, newLeft, newTop, 0, 0,
                        Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                }
            }
            else
            {
                int minPxW = Math.Min(_gameClientRect.Width, Math.Max((int)Math.Round(180.0 * _dpiX), (int)Math.Round(_gameClientRect.Width * 0.16)));
                int minPxH = Math.Min(_gameClientRect.Height, Math.Max((int)Math.Round(90.0 * _dpiY), (int)Math.Round(_gameClientRect.Height * 0.10)));
                int maxPxW = Math.Max(minPxW, _gameClientRect.Right - _dragStartPxLeft);
                int maxPxH = Math.Max(minPxH, _gameClientRect.Bottom - _dragStartPxTop);

                int newW = _dragStartPxW;
                int newH = _dragStartPxH;
                if (_dragMode == DragMode.ResizeRight || _dragMode == DragMode.ResizeCorner)
                    newW = ClampInt(_dragStartPxW + dxPx, minPxW, maxPxW);
                if (_dragMode == DragMode.ResizeBottom || _dragMode == DragMode.ResizeCorner)
                    newH = ClampInt(_dragStartPxH + dyPx, minPxH, maxPxH);

                if (newW != _winPxW || newH != _winPxH)
                {
                    _winPxW = newW;
                    _winPxH = newH;
                    Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, _winPxLeft, _winPxTop, newW, newH,
                        Native.SWP_NOMOVE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);

                    double textMaxW = Math.Max(120, (newW / _dpiX) - 38);
                    if (Math.Abs(_scrollBody.MaxTextWidth - textMaxW) >= 8.0)
                    {
                        _scrollSpeaker.MaxTextWidth = textMaxW;
                        _scrollBody.MaxTextWidth = textMaxW;
                    }
                }
            }
        }

        private void OnDragEnd(object sender, MouseButtonEventArgs e)
        {
            if (_dragMode == DragMode.None) return;
            FinishDrag(true);
            e.Handled = true;
        }

        private void FinishDrag(bool persist)
        {
            var mode = _dragMode;
            bool moved = _dragMoved;
            var cap = _dragCaptureEl;
            _dragMode = DragMode.None;
            _dragCaptureEl = null;
            _dragMoved = false;

            if (_dragRenderHooked)
            {
                CompositionTarget.Rendering -= OnDragRenderTick;
                _dragRenderHooked = false;
            }
            if (cap != null && cap.IsMouseCaptured)
            {
                try { cap.ReleaseMouseCapture(); } catch { }
            }

            if (mode != DragMode.None && mode != DragMode.Move && _winPxW > 0)
            {
                double textMaxW = Math.Max(120, (_winPxW / _dpiX) - 38);
                _scrollSpeaker.MaxTextWidth = textMaxW;
                _scrollBody.MaxTextWidth = textMaxW;
                UpdateBodyBitmapCache(_dpiX);
            }

            if (persist && mode != DragMode.None && moved && _interactive
                && _gameClientRect.Width > 100 && _gameClientRect.Height > 100)
            {
                var r = new RoiRect
                {
                    x = Math.Round((double)(_winPxLeft - _gameClientRect.Left) / _gameClientRect.Width, 4),
                    y = Math.Round((double)(_winPxTop - _gameClientRect.Top) / _gameClientRect.Height, 4),
                    w = Math.Round((double)_winPxW / _gameClientRect.Width, 4),
                    h = Math.Round((double)_winPxH / _gameClientRect.Height, 4)
                };
                var cb = _onRectCommitted;
                if (cb != null)
                {
                    try { cb(_dragIsMail, r); } catch { }
                }
            }

            // Hide hover chrome if cursor left the window during drag
            if (!IsMouseOver) SetHoverChrome(false);
        }

        private static int ClampInt(int v, int lo, int hi)
        {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }
    }

    /// <summary>
    /// Click-through, capture-excluded (WDA_EXCLUDEFROMCAPTURE) transparent WPF overlay aligned
    /// dynamically to the target game window's ClientRect.
    /// Modes:
    ///   - "secondary": hidden (primary monitor stays 100% clean)
    ///   - "bilingual": pure outlined text directly above dialogue / choice bars (NO background box),
    ///                  with width clamping to avoid choices and automatic scrollable reading panel on overflow
    ///   - "cover": native-style opaque/gradient panels directly covering original dialogue & choice buttons
    /// Documents ("doc:") and long translations (>60 non-whitespace chars by default): presented in a
    /// dedicated lightweight ScrollReaderWindow for native hardware-accelerated dragging and scrolling.
    /// </summary>
    public class SubtitleOverlayWindow : Window
    {
        private readonly Canvas _canvas;
        private readonly IntPtr _companionHwnd;
        private GameProfile _profile;

        private string _mode = "bilingual";
        private SceneVisualState _scene = new SceneVisualState();
        private string _speakerZh = "";
        private string _dialogueZh = "";
        private List<string> _choicesZh = new List<string>();
        private bool _isPaused;
        private bool _dialoguePending;
        private bool _wgcActive;
        private Rectangle _lastPlacedRect = Rectangle.Empty;

        // Reusable visual containers (always click-through)
        private readonly Grid _bilingualDlgHost;
        private readonly OutlinedTextBlock _biSpeaker;
        private readonly OutlinedTextBlock _biBody;

        // Dedicated lightweight floating window for scrollable reading panel
        private readonly ScrollReaderWindow _scrollReader;

        // Custom normalized (0..1) rects for dark documents/long-text and mail letters (persisted in UiPrefs)
        private RoiRect _customDocRect;
        private RoiRect _customMailRect;
        private Action<bool, RoiRect> _onDocRectChanged;

        private readonly Border _coverDlgPanel;
        private readonly Grid _coverDlgGrid;
        private readonly TextBlock _coverSpeaker;
        private readonly Border _coverDivider;
        private readonly TextBlock _coverBody;

        private readonly Canvas _choicesLayer;

        /// <summary>
        /// Calibrated from 60 Silver Palace samples: normal 1–3 line dialogues peak at 44 non-whitespace
        /// zh-TW chars, while multi-sentence tutorials (69–98), dark documents (73–371), and mail letters
        /// (83–232) sit cleanly above 60. Any translated text exceeding this threshold automatically uses
        /// the transparent draggable/resizable scrollable reading window.
        /// </summary>
        public const int DefaultLongTextScrollThreshold = 60;
        private int _longTextScrollThreshold = DefaultLongTextScrollThreshold;

        public string DisplayMode { get { return _mode; } }

        public void SetLongTextScrollThreshold(int threshold)
        {
            _longTextScrollThreshold = threshold > 0 ? threshold : DefaultLongTextScrollThreshold;
            RefreshLayout();
        }

        private static int CountNonWhitespaceChars(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int count = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (!char.IsWhiteSpace(text[i])) count++;
            }
            return count;
        }

        private bool IsLongTextForScrollReader()
        {
            return CountNonWhitespaceChars(_dialogueZh) > _longTextScrollThreshold;
        }

        private bool ShouldUseDraggableScrollReader()
        {
            return _scene.IsDocument || IsLongTextForScrollReader();
        }

        private bool IsActiveMailReader()
        {
            return _scene.IsDocument && _scene.IsMailDocument;
        }

        public SubtitleOverlayWindow(GameProfile profile, IntPtr companionHwnd)
        {
            _profile = profile;
            _companionHwnd = companionHwnd;

            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = System.Windows.Media.Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;

            _canvas = new Canvas { Background = null, IsHitTestVisible = false };

            // --- Bilingual Mode (Pure transparent outlined text, NO background box) ---
            _bilingualDlgHost = new Grid { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
            var biStack = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
            _biSpeaker = new OutlinedTextBlock
            {
                Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(125, 211, 252)),
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(235, 8, 13, 24)),
                StrokeThickness = 2.6,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 2)
            };
            _biBody = new OutlinedTextBlock
            {
                Fill = System.Windows.Media.Brushes.White,
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(240, 8, 13, 24)),
                StrokeThickness = 3.0,
                FontWeight = FontWeights.Bold
            };
            biStack.Children.Add(_biSpeaker);
            biStack.Children.Add(_biBody);
            _bilingualDlgHost.Children.Add(biStack);

            // --- Dedicated Lightweight Scrollable Reading Window ---
            _scrollReader = new ScrollReaderWindow(OnScrollReaderRectCommitted, OnScrollReaderResetRequested);

            // --- Cover Mode (Native Blue Archive-inspired dark gradient panel covering speaker + divider + dialogue) ---
            var coverBg = new LinearGradientBrush
            {
                StartPoint = new System.Windows.Point(0, 0),
                EndPoint = new System.Windows.Point(0, 1)
            };
            coverBg.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(0, 11, 21, 38), 0.0));
            coverBg.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(235, 11, 21, 38), 0.14));
            coverBg.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(250, 10, 19, 35), 0.45));
            coverBg.GradientStops.Add(new GradientStop(System.Windows.Media.Color.FromArgb(252, 9, 17, 31), 1.0));
            coverBg.Freeze();

            _coverDlgPanel = new Border
            {
                Background = coverBg,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed
            };
            _coverDlgGrid = new Grid { IsHitTestVisible = false };
            _coverSpeaker = new TextBlock
            {
                Foreground = System.Windows.Media.Brushes.White,
                FontFamily = new System.Windows.Media.FontFamily("Microsoft JhengHei UI"),
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Bottom,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            _coverDivider = new Border
            {
                Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(165, 195, 212, 232)),
                Height = 1.5,
                VerticalAlignment = VerticalAlignment.Top
            };
            _coverBody = new TextBlock
            {
                Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 248, 252)),
                FontFamily = new System.Windows.Media.FontFamily("Microsoft JhengHei UI"),
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Top
            };
            _coverDlgGrid.Children.Add(_coverSpeaker);
            _coverDlgGrid.Children.Add(_coverDivider);
            _coverDlgGrid.Children.Add(_coverBody);
            _coverDlgPanel.Child = _coverDlgGrid;

            // --- Dynamic Choices Layer (Cover directly over buttons OR pure text above buttons) ---
            _choicesLayer = new Canvas { Background = null, IsHitTestVisible = false };

            _canvas.Children.Add(_coverDlgPanel);
            _canvas.Children.Add(_bilingualDlgHost);
            _canvas.Children.Add(_choicesLayer);
            Content = _canvas;

            SourceInitialized += OnSourceInitialized;
            Closed += delegate
            {
                try { _scrollReader.Close(); } catch { }
            };
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Native.MakeClickThroughNoActivate(hwnd);
            ApplyCaptureAffinity();
        }

        public void SetDocumentRects(RoiRect docRect, RoiRect mailRect, Action<bool, RoiRect> onChanged)
        {
            _customDocRect = IsValidReaderRect(docRect) ? CloneRect(docRect) : null;
            _customMailRect = IsValidReaderRect(mailRect) ? CloneRect(mailRect) : null;
            _onDocRectChanged = onChanged;
        }

        private void OnScrollReaderRectCommitted(bool isMail, RoiRect r)
        {
            if (!IsValidReaderRect(r)) return;
            if (isMail) _customMailRect = CloneRect(r);
            else _customDocRect = CloneRect(r);
            var cb = _onDocRectChanged;
            if (cb != null)
            {
                try { cb(isMail, CloneRect(r)); } catch { }
            }
        }

        private void OnScrollReaderResetRequested(bool isMail)
        {
            if (isMail) _customMailRect = null;
            else _customDocRect = null;
            var cb = _onDocRectChanged;
            if (cb != null)
            {
                try { cb(isMail, null); } catch { }
            }
            RefreshLayout();
        }

        private static bool IsValidReaderRect(RoiRect r)
        {
            return r != null
                && !double.IsNaN(r.x) && !double.IsNaN(r.y) && !double.IsNaN(r.w) && !double.IsNaN(r.h)
                && r.w >= 0.12 && r.w <= 1.0 && r.h >= 0.08 && r.h <= 1.0
                && r.x >= 0.0 && r.x < 0.95 && r.y >= 0.0 && r.y < 0.95;
        }

        private static RoiRect CloneRect(RoiRect r)
        {
            return new RoiRect { x = r.x, y = r.y, w = r.w, h = r.h };
        }

        private static double ClampDip(double v, double lo, double hi)
        {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }

        private void HideOverlay()
        {
            _scrollReader.HideReader();
            if (IsVisible) Hide();
        }

        private void ApplyCaptureAffinity()
        {
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero) return;
                // When WGC per-window capture is active, OCR captures only the game window's own
                // surface and NEVER sees this overlay — so keep WDA_NONE in all modes (bilingual & cover)
                // so user screenshots/recordings always capture the translations.
                // On CopyFromScreen fallback, exclude Cover mode from capture so OCR sees clean game text.
                uint affinity = (!_wgcActive && _mode == "cover") ? Native.WDA_EXCLUDEFROMCAPTURE : Native.WDA_NONE;
                Native.SetWindowDisplayAffinity(hwnd, affinity);
            }
            catch { }
        }

        public void SetProfile(GameProfile profile)
        {
            _profile = profile;
            RefreshLayout();
        }

        public void SetMode(string mode)
        {
            _mode = string.IsNullOrEmpty(mode) ? "bilingual" : mode;
            ApplyCaptureAffinity();
            if (_mode == "secondary")
            {
                HideOverlay();
                return;
            }
            RefreshLayout();
        }

        public void SetPaused(bool paused)
        {
            _isPaused = paused;
            RefreshLayout();
        }

        public void UpdateDialogue(string speakerZh, string zh)
        {
            _speakerZh = speakerZh ?? "";
            _dialogueZh = zh ?? "";
            _dialoguePending = false;
            RefreshLayout();
        }

        public void ClearDialogue()
        {
            _speakerZh = "";
            _dialogueZh = "";
            _scrollReader.ClearScrollState();
            _dialoguePending = false;
            RefreshLayout();
        }

        public void SetDialoguePending(bool pending)
        {
            if (_dialoguePending == pending) return;
            _dialoguePending = pending;
            RefreshLayout();
        }

        public void UpdateChoices(List<string> choicesZh)
        {
            _choicesZh = choicesZh != null ? new List<string>(choicesZh) : new List<string>();
            RefreshLayout();
        }

        public void ClearChoices()
        {
            _choicesZh.Clear();
            _choicesLayer.Children.Clear();
            RefreshLayout();
        }

        public void UpdateScene(SceneVisualState scene)
        {
            _scene = scene ?? new SceneVisualState();
            if (_scene.WindowAvailable && _scene.WgcActive != _wgcActive)
            {
                _wgcActive = _scene.WgcActive;
                ApplyCaptureAffinity();
            }
            RefreshLayout();
        }

        private void RefreshLayout()
        {
            if (_mode == "secondary" || !_scene.WindowAvailable || _scene.ClientRect.Width < 200 || _scene.ClientRect.Height < 150)
            {
                HideOverlay();
                return;
            }

            // Hide overlay if user Alt-Tabbed to another app on primary monitor (keep visible when game, companion, or reader is active/dragging)
            IntPtr fg = Native.GetForegroundWindow();
            var selfHwnd = new WindowInteropHelper(this).Handle;
            IntPtr readerHwnd = _scrollReader.Hwnd;
            bool gameOrCompanionActive = _scrollReader.IsDragging
                || (fg == _scene.GameHwnd)
                || (_companionHwnd != IntPtr.Zero && fg == _companionHwnd)
                || (selfHwnd != IntPtr.Zero && fg == selfHwnd)
                || (readerHwnd != IntPtr.Zero && fg == readerHwnd);
            bool hasContent = !_isPaused
                              && ((_scene.HasDialogue && !_dialoguePending && !string.IsNullOrWhiteSpace(_dialogueZh))
                                  || (_scene.HasChoices && _scene.ChoiceRects != null && _scene.ChoiceRects.Count > 0 && _choicesZh.Count > 0));

            if (!gameOrCompanionActive || !hasContent)
            {
                HideOverlay();
                return;
            }

            if (!IsVisible) Show();

            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && _lastPlacedRect != _scene.ClientRect)
            {
                _lastPlacedRect = _scene.ClientRect;
                Native.SetWindowPos(hwnd, Native.HWND_TOPMOST,
                    _scene.ClientRect.Left, _scene.ClientRect.Top,
                    _scene.ClientRect.Width, _scene.ClientRect.Height,
                    Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            }

            // Compute exact physical -> WPF DIP scale for mixed-DPI resolution independence
            double dpiX = 1.0, dpiY = 1.0;
            var src = PresentationSource.FromVisual(this);
            if (src != null && src.CompositionTarget != null)
            {
                dpiX = src.CompositionTarget.TransformToDevice.M11;
                dpiY = src.CompositionTarget.TransformToDevice.M22;
            }
            double dipW = _scene.ClientRect.Width / Math.Max(0.5, dpiX);
            double dipH = _scene.ClientRect.Height / Math.Max(0.5, dpiY);

            RenderDialogue(dipW, dipH, dpiX, dpiY);
            RenderChoices(dipW, dipH, dpiX, dpiY);
        }

        private void ShowScrollReaderDip(double leftDip, double topDip, double widthDip, double heightDip,
            double spkSize, double bodySize, double dpiX, double dpiY, bool interactive, bool isMail)
        {
            int pxLeft = _scene.ClientRect.Left + (int)Math.Round(leftDip * dpiX);
            int pxTop = _scene.ClientRect.Top + (int)Math.Round(topDip * dpiY);
            int pxW = Math.Max(120, (int)Math.Round(widthDip * dpiX));
            int pxH = Math.Max(60, (int)Math.Round(heightDip * dpiY));
            _scrollReader.ShowReader(_scene.ClientRect, pxLeft, pxTop, pxW, pxH,
                dpiX, dpiY, _speakerZh, _dialogueZh, spkSize, bodySize, interactive, isMail, _wgcActive);
        }

        private void RenderDialogue(double dipW, double dipH, double dpiX, double dpiY)
        {
            bool showDlg = _scene.HasDialogue && !_dialoguePending && !string.IsNullOrWhiteSpace(_dialogueZh) && !_isPaused;
            if (!showDlg)
            {
                _bilingualDlgHost.Visibility = Visibility.Collapsed;
                _coverDlgPanel.Visibility = Visibility.Collapsed;
                _scrollReader.HideReader();
                return;
            }

            // Document/mail reader ("doc:") OR any translated text exceeding _longTextScrollThreshold:
            // dedicated lightweight transparent draggable/resizable scrollable window.
            if (ShouldUseDraggableScrollReader())
            {
                _bilingualDlgHost.Visibility = Visibility.Collapsed;
                _coverDlgPanel.Visibility = Visibility.Collapsed;

                bool isMail = IsActiveMailReader();
                double docLeft, docTop, docW, docH;
                RoiRect saved = isMail ? _customMailRect : _customDocRect;
                if (IsValidReaderRect(saved))
                {
                    double minW = Math.Min(dipW, Math.Max(180.0, dipW * 0.16));
                    double minH = Math.Min(dipH, Math.Max(90.0, dipH * 0.10));
                    docW = ClampDip(dipW * saved.w, minW, dipW);
                    docH = ClampDip(dipH * saved.h, minH, dipH);
                    docLeft = ClampDip(dipW * saved.x, 0.0, Math.Max(0.0, dipW - docW));
                    docTop = ClampDip(dipH * saved.y, 0.0, Math.Max(0.0, dipH - docH));
                }
                else
                {
                    docLeft = dipW * (isMail ? 0.27 : 0.19);
                    docW = dipW * (isMail ? 0.56 : 0.62);
                    docTop = dipH * 0.48;
                    docH = dipH * (isMail ? 0.36 : 0.43);
                }
                double docBodySize = Math.Max(15, Math.Min(30, dipH * 0.0225));
                double docSpkSize = Math.Max(14, Math.Min(26, dipH * 0.0195));

                ShowScrollReaderDip(docLeft, docTop, docW, docH, docSpkSize, docBodySize, dpiX, dpiY, true, isMail);
                return;
            }

            var spkRoi = (_profile != null && _profile.rois != null && _profile.rois.speaker != null)
                ? _profile.rois.speaker
                : new RoiRect { x = 0.085, y = 0.695, w = 0.50, h = 0.082 };
            var dlgRoi = (_profile != null && _profile.rois != null && _profile.rois.dialogue != null)
                ? _profile.rois.dialogue
                : new RoiRect { x = 0.085, y = 0.785, w = 0.825, h = 0.175 };
            double divYRatio = (_profile != null && _profile.blue_archive != null) ? _profile.blue_archive.divider_y : 0.7825;

            if (_mode == "bilingual")
            {
                _coverDlgPanel.Visibility = Visibility.Collapsed;

                // Constrain bilingual dialogue width so text wraps cleanly instead of spanning edge-to-edge
                double left = dipW * dlgRoi.x;
                double width = dipW * Math.Min(dlgRoi.w, 0.62);

                // Dynamic right-side choice avoidance: keep bilingual text clear of right-side choice buttons & [F] prompts
                if (_scene.HasChoices && _scene.ChoiceRects != null && _scene.ChoiceRects.Count > 0)
                {
                    double minChoiceLeftDip = double.MaxValue;
                    for (int i = 0; i < _scene.ChoiceRects.Count; i++)
                    {
                        double cx = _scene.ChoiceRects[i].Left / Math.Max(0.5, dpiX);
                        if (cx < minChoiceLeftDip) minChoiceLeftDip = cx;
                    }
                    // Only clamp right edge when choices sit on the right half (preserves centered-choice games)
                    if (minChoiceLeftDip < double.MaxValue && minChoiceLeftDip > dipW * 0.42)
                    {
                        double maxRight = minChoiceLeftDip - dipW * 0.08;
                        if (left + width > maxRight)
                        {
                            width = maxRight - left;
                            if (width < dipW * 0.30)
                            {
                                left = Math.Max(dipW * 0.06, maxRight - dipW * 0.38);
                                width = Math.Max(dipW * 0.26, maxRight - left);
                            }
                        }
                    }
                }

                double bottomY = dipH * Math.Max(0.10, spkRoi.y - 0.012);
                double maxStaticH = dipH * 0.21;
                double top = Math.Max(dipH * 0.08, bottomY - maxStaticH);
                double availH = Math.Max(60, bottomY - top);

                double bodySize = Math.Max(16, Math.Min(36, dipH * 0.0255));
                double spkSize = Math.Max(14, Math.Min(28, dipH * 0.0205));
                bool hasSpk = !string.IsNullOrWhiteSpace(_speakerZh);

                _biSpeaker.FontSize = spkSize;
                _biSpeaker.MaxTextWidth = width;
                _biSpeaker.Text = hasSpk ? _speakerZh : "";
                _biSpeaker.Visibility = hasSpk ? Visibility.Visible : Visibility.Collapsed;

                _biBody.FontSize = bodySize;
                _biBody.MaxTextWidth = width;
                _biBody.Text = _dialogueZh;

                // Measure wrapped height; if too many lines overflow availH, switch to scrollable reading window
                double neededH = 0;
                if (hasSpk)
                {
                    _biSpeaker.Measure(new System.Windows.Size(width, double.PositiveInfinity));
                    neededH += _biSpeaker.DesiredSize.Height + 2;
                }
                _biBody.Measure(new System.Windows.Size(width, double.PositiveInfinity));
                neededH += _biBody.DesiredSize.Height;

                if (neededH > availH + 2)
                {
                    _bilingualDlgHost.Visibility = Visibility.Collapsed;
                    ShowScrollReaderDip(left, top, width, availH, spkSize, bodySize, dpiX, dpiY, false, false);
                }
                else
                {
                    _scrollReader.HideReader();
                    Canvas.SetLeft(_bilingualDlgHost, left);
                    Canvas.SetTop(_bilingualDlgHost, top);
                    _bilingualDlgHost.Width = width;
                    _bilingualDlgHost.Height = availH;
                    _bilingualDlgHost.Visibility = Visibility.Visible;
                }
            }
            else if (_mode == "cover")
            {
                _bilingualDlgHost.Visibility = Visibility.Collapsed;
                _scrollReader.HideReader();

                // Cover bottom dialogue area (avoiding bottom-right Space prompt on far right x > 0.895)
                double panelTop = dipH * Math.Max(0.0, spkRoi.y - 0.032);
                double panelH = dipH - panelTop;
                double panelW = dipW * 0.895;

                Canvas.SetLeft(_coverDlgPanel, 0);
                Canvas.SetTop(_coverDlgPanel, panelTop);
                _coverDlgPanel.Width = panelW;
                _coverDlgPanel.Height = panelH;

                double padL = dipW * (dlgRoi.x + 0.01);
                double padR = dipW * 0.02;
                double divLocalY = dipH * divYRatio - panelTop;

                double spkFontSize = Math.Max(18, Math.Min(42, dipH * 0.031));
                double bodyFontSize = Math.Max(16, Math.Min(34, dipH * 0.0245));

                _coverSpeaker.Text = _speakerZh;
                _coverSpeaker.FontSize = spkFontSize;
                _coverSpeaker.Margin = new Thickness(padL, 0, padR, Math.Max(4, panelH - divLocalY + dipH * 0.01));

                _coverDivider.Margin = new Thickness(padL, Math.Max(2, divLocalY), padR, 0);

                _coverBody.Text = _dialogueZh;
                _coverBody.FontSize = bodyFontSize;
                _coverBody.LineHeight = bodyFontSize * 1.44;
                _coverBody.Margin = new Thickness(padL, Math.Max(6, divLocalY + dipH * 0.016), padR, dipH * 0.02);

                _coverDlgPanel.Visibility = Visibility.Visible;
            }
        }

        private void RenderChoices(double dipW, double dipH, double dpiX, double dpiY)
        {
            _choicesLayer.Children.Clear();
            if (_isPaused || !_scene.HasChoices || _scene.ChoiceRects == null || _scene.ChoiceRects.Count == 0 || _choicesZh.Count == 0)
                return;

            int count = Math.Min(_scene.ChoiceRects.Count, _choicesZh.Count);
            for (int i = 0; i < count; i++)
            {
                string zh = _choicesZh[i];
                if (string.IsNullOrWhiteSpace(zh)) continue;

                Rectangle r = _scene.ChoiceRects[i];
                double x = r.Left / Math.Max(0.5, dpiX);
                double y = r.Top / Math.Max(0.5, dpiY);
                double w = r.Width / Math.Max(0.5, dpiX);
                double h = r.Height / Math.Max(0.5, dpiY);

                if (_mode == "cover")
                {
                    // Directly cover each Blue Archive white choice button (click-through passes clicks straight to game!)
                    double fontSize = Math.Max(14, Math.Min(28, h * 0.44));
                    var btnCover = new Border
                    {
                        Width = w,
                        Height = h,
                        Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 248, 252)),
                        BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(186, 204, 224)),
                        BorderThickness = new Thickness(1.5),
                        CornerRadius = new CornerRadius(Math.Max(4, h * 0.14)),
                        Padding = new Thickness(Math.Max(10, w * 0.03), 2, Math.Max(10, w * 0.03), 2),
                        IsHitTestVisible = false,
                        Child = new TextBlock
                        {
                            Text = zh,
                            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(36, 52, 74)),
                            FontFamily = new System.Windows.Media.FontFamily("Microsoft JhengHei UI"),
                            FontSize = fontSize,
                            FontWeight = FontWeights.Bold,
                            TextAlignment = TextAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            TextWrapping = TextWrapping.Wrap
                        }
                    };
                    Canvas.SetLeft(btnCover, x);
                    Canvas.SetTop(btnCover, y);
                    _choicesLayer.Children.Add(btnCover);
                }
                else if (_mode == "bilingual")
                {
                    // Pure transparent outlined text floating right above each choice button (NO background box)
                    double fontSize = Math.Max(15, Math.Min(26, dipH * 0.021));
                    var ot = new OutlinedTextBlock
                    {
                        Text = zh,
                        FontSize = fontSize,
                        FontWeight = FontWeights.Bold,
                        Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(253, 230, 138)),
                        Stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(240, 8, 13, 24)),
                        StrokeThickness = 2.6,
                        TextAlignment = TextAlignment.Center,
                        MaxTextWidth = w,
                        Width = w,
                        IsHitTestVisible = false
                    };
                    ot.Measure(new System.Windows.Size(w, 200));
                    double textH = ot.DesiredSize.Height;
                    Canvas.SetLeft(ot, Math.Max(0, x));
                    Canvas.SetTop(ot, Math.Max(4, y - textH - 2));
                    _choicesLayer.Children.Add(ot);
                }
            }
        }
    }
}

using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace GameTranslator
{
    public class SnipResult
    {
        public string ImagePath;
        public string OcrText;
        public int[] PhysicalRect;
    }

    /// <summary>
    /// Freezes the primary monitor into a crisp snapshot, displays a dim overlay with a bright cutout
    /// while dragging, and returns the exact cropped image + OCR text on mouse release.
    /// Zero hardcoded resolutions: adapts to whatever monitor/DPI the game is on.
    /// </summary>
    public class SnipOverlayWindow : Window
    {
        private readonly System.Drawing.Rectangle _displayBounds;
        private readonly Bitmap _frozenScreen;
        private readonly Canvas _canvas;
        private readonly System.Windows.Shapes.Rectangle _dimTop;
        private readonly System.Windows.Shapes.Rectangle _dimBottom;
        private readonly System.Windows.Shapes.Rectangle _dimLeft;
        private readonly System.Windows.Shapes.Rectangle _dimRight;
        private readonly System.Windows.Shapes.Rectangle _selBorder;
        private readonly TextBlock _sizeLabel;

        private bool _dragging;
        private System.Windows.Point _startDip;
        private System.Windows.Point _endDip;

        public System.Drawing.Rectangle SelectedPhysicalRect { get; private set; }
        public bool Confirmed { get; private set; }

        public SnipOverlayWindow(DisplayInfo display, Bitmap frozenScreen)
        {
            _displayBounds = display.Bounds;
            _frozenScreen = frozenScreen;

            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            ShowInTaskbar = false;
            Cursor = Cursors.Cross;
            Background = System.Windows.Media.Brushes.Black;

            var grid = new Grid();

            // Frozen background image so text doesn't move while user snips
            var img = new System.Windows.Controls.Image
            {
                Source = BitmapToImageSource(frozenScreen),
                Stretch = Stretch.Fill
            };
            grid.Children.Add(img);

            _canvas = new Canvas { Background = System.Windows.Media.Brushes.Transparent };
            var dimBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(120, 8, 14, 26));
            _dimTop = new System.Windows.Shapes.Rectangle { Fill = dimBrush };
            _dimBottom = new System.Windows.Shapes.Rectangle { Fill = dimBrush };
            _dimLeft = new System.Windows.Shapes.Rectangle { Fill = dimBrush };
            _dimRight = new System.Windows.Shapes.Rectangle { Fill = dimBrush };

            _selBorder = new System.Windows.Shapes.Rectangle
            {
                Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248)),
                StrokeThickness = 2.0,
                Visibility = Visibility.Collapsed
            };

            _sizeLabel = new TextBlock
            {
                Foreground = System.Windows.Media.Brushes.White,
                Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(210, 15, 23, 42)),
                Padding = new Thickness(8, 3, 8, 3),
                FontSize = 13,
                FontFamily = new System.Windows.Media.FontFamily("Microsoft JhengHei UI"),
                Visibility = Visibility.Collapsed
            };

            var hintBorder = new Border
            {
                Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(225, 15, 23, 42)),
                BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(56, 189, 248)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 7, 14, 7),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 22, 0, 0),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = "✂ 拖曳框選要提問的文字或段落   ·   放開滑鼠完成   ·   Esc / 右鍵取消",
                    Foreground = System.Windows.Media.Brushes.White,
                    FontSize = 14,
                    FontFamily = new System.Windows.Media.FontFamily("Microsoft JhengHei UI")
                }
            };

            _canvas.Children.Add(_dimTop);
            _canvas.Children.Add(_dimBottom);
            _canvas.Children.Add(_dimLeft);
            _canvas.Children.Add(_dimRight);
            _canvas.Children.Add(_selBorder);
            _canvas.Children.Add(_sizeLabel);

            grid.Children.Add(_canvas);
            grid.Children.Add(hintBorder);
            Content = grid;

            SourceInitialized += OnSourceInitialized;
            Loaded += delegate { UpdateDimFull(); Activate(); Focus(); };
            KeyDown += OnKeyDown;
            MouseLeftButtonDown += OnMouseDown;
            MouseMove += OnMouseMove;
            MouseLeftButtonUp += OnMouseUp;
            MouseRightButtonDown += delegate { Cancel(); };
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Native.SetWindowPos(hwnd, Native.HWND_TOPMOST,
                _displayBounds.Left, _displayBounds.Top, _displayBounds.Width, _displayBounds.Height,
                Native.SWP_SHOWWINDOW);
        }

        private void UpdateDimFull()
        {
            double w = ActualWidth > 0 ? ActualWidth : _displayBounds.Width;
            double h = ActualHeight > 0 ? ActualHeight : _displayBounds.Height;
            Canvas.SetLeft(_dimTop, 0); Canvas.SetTop(_dimTop, 0);
            _dimTop.Width = w; _dimTop.Height = h;
            _dimBottom.Width = 0; _dimLeft.Width = 0; _dimRight.Width = 0;
        }

        private void UpdateSelectionVisual()
        {
            double w = ActualWidth;
            double h = ActualHeight;
            double x = Math.Max(0, Math.Min(_startDip.X, _endDip.X));
            double y = Math.Max(0, Math.Min(_startDip.Y, _endDip.Y));
            double rw = Math.Max(1, Math.Min(w, Math.Max(_startDip.X, _endDip.X)) - x);
            double rh = Math.Max(1, Math.Min(h, Math.Max(_startDip.Y, _endDip.Y)) - y);

            // 4 dim strips around bright cutout
            Canvas.SetLeft(_dimTop, 0); Canvas.SetTop(_dimTop, 0);
            _dimTop.Width = w; _dimTop.Height = y;

            Canvas.SetLeft(_dimBottom, 0); Canvas.SetTop(_dimBottom, y + rh);
            _dimBottom.Width = w; _dimBottom.Height = Math.Max(0, h - (y + rh));

            Canvas.SetLeft(_dimLeft, 0); Canvas.SetTop(_dimLeft, y);
            _dimLeft.Width = x; _dimLeft.Height = rh;

            Canvas.SetLeft(_dimRight, x + rw); Canvas.SetTop(_dimRight, y);
            _dimRight.Width = Math.Max(0, w - (x + rw)); _dimRight.Height = rh;

            Canvas.SetLeft(_selBorder, x); Canvas.SetTop(_selBorder, y);
            _selBorder.Width = rw; _selBorder.Height = rh;
            _selBorder.Visibility = Visibility.Visible;

            int pxW = (int)Math.Round(rw * _displayBounds.Width / Math.Max(1.0, w));
            int pxH = (int)Math.Round(rh * _displayBounds.Height / Math.Max(1.0, h));
            _sizeLabel.Text = string.Format("{0} × {1}", pxW, pxH);
            Canvas.SetLeft(_sizeLabel, x);
            Canvas.SetTop(_sizeLabel, y > 32 ? y - 28 : y + rh + 6);
            _sizeLabel.Visibility = Visibility.Visible;
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) Cancel();
        }

        private void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            _dragging = true;
            _startDip = e.GetPosition(_canvas);
            _endDip = _startDip;
            CaptureMouse();
            UpdateSelectionVisual();
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if (!_dragging) return;
            _endDip = e.GetPosition(_canvas);
            UpdateSelectionVisual();
        }

        private void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (!_dragging) return;
            _dragging = false;
            ReleaseMouseCapture();
            _endDip = e.GetPosition(_canvas);

            double w = Math.Max(1.0, ActualWidth);
            double h = Math.Max(1.0, ActualHeight);
            double x1 = Math.Max(0, Math.Min(_startDip.X, _endDip.X));
            double y1 = Math.Max(0, Math.Min(_startDip.Y, _endDip.Y));
            double x2 = Math.Min(w, Math.Max(_startDip.X, _endDip.X));
            double y2 = Math.Min(h, Math.Max(_startDip.Y, _endDip.Y));

            int px1 = (int)Math.Round(x1 * _displayBounds.Width / w);
            int py1 = (int)Math.Round(y1 * _displayBounds.Height / h);
            int px2 = (int)Math.Round(x2 * _displayBounds.Width / w);
            int py2 = (int)Math.Round(y2 * _displayBounds.Height / h);

            if (px2 - px1 >= 10 && py2 - py1 >= 10)
            {
                SelectedPhysicalRect = System.Drawing.Rectangle.FromLTRB(px1, py1, px2, py2);
                Confirmed = true;
            }
            Close();
        }

        private void Cancel()
        {
            Confirmed = false;
            Close();
        }

        public static BitmapSource BitmapToImageSource(Bitmap bmp)
        {
            using (var ms = new MemoryStream())
            {
                bmp.Save(ms, ImageFormat.Png);
                ms.Position = 0;
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.StreamSource = ms;
                bi.EndInit();
                bi.Freeze();
                return bi;
            }
        }

        public static SnipResult CaptureAndRecognize(OcrEngineService ocr, string snipsDir)
        {
            DisplayInfo primary = Native.GetPrimaryDisplay();
            using (Bitmap frozen = Native.CaptureRect(primary.Bounds))
            {
                if (frozen == null) return null;
                var overlay = new SnipOverlayWindow(primary, frozen);
                overlay.ShowDialog();
                if (!overlay.Confirmed) return null;

                System.Drawing.Rectangle localRect = System.Drawing.Rectangle.Intersect(overlay.SelectedPhysicalRect, new System.Drawing.Rectangle(0, 0, frozen.Width, frozen.Height));
                if (localRect.Width < 8 || localRect.Height < 8) return null;

                Directory.CreateDirectory(snipsDir);
                string fileName = string.Format("snip_{0:yyyyMMdd_HHmmss_fff}.png", DateTime.Now);
                string outPath = System.IO.Path.Combine(snipsDir, fileName);

                string text = "";
                using (var crop = frozen.Clone(localRect, frozen.PixelFormat))
                {
                    crop.Save(outPath, ImageFormat.Png);
                    // Upscale small snips generously for crisp OCR
                    text = ocr.RecognizeText(crop, 280, "\n");
                }

                return new SnipResult
                {
                    ImagePath = outPath,
                    OcrText = text,
                    PhysicalRect = new int[] {
                        primary.Bounds.Left + localRect.Left,
                        primary.Bounds.Top + localRect.Top,
                        localRect.Width,
                        localRect.Height
                    }
                };
            }
        }
    }
}

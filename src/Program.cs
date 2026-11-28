using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace SyncBeat {
    public static class Program {
        [STAThread]
        public static int Main(string[] args) {
            foreach (string a in args) {
                if (string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase)) {
                    return AudioSyncEngine.RunSelfTest() ? 0 : 1;
                }
            }
            var app = new Application();
            app.ShutdownMode = ShutdownMode.OnMainWindowClose;
            var win = new MainWindow();
            app.Run(win);
            return 0;
        }
    }

    // Ultra-fast zero-layout-overhead GPU-batched 144-bar audio spectrum visual (<0.1ms/frame, zero GC!)
    public sealed class SpectrumCanvas : FrameworkElement {
        public const int BarCount = 144;
        readonly float[] levels = new float[BarCount];
        readonly Brush[] brushes = new Brush[BarCount];

        public SpectrumCanvas() {
            IsHitTestVisible = false;
            SnapsToDevicePixels = false;
            Height = 52;
        }

        public void SetPalette(Color[] stops) {
            if (stops == null || stops.Length == 0) return;
            for (int i = 0; i < BarCount; i++) {
                double t = i / (double)(BarCount - 1);
                var b = new SolidColorBrush(SampleColor(stops, t));
                b.Freeze();
                brushes[i] = b;
            }
            InvalidateVisual();
        }

        public void UpdateLevels(float[] src) {
            if (src == null || src.Length < BarCount) return;
            Array.Copy(src, levels, BarCount);
            InvalidateVisual();
        }

        static Color SampleColor(Color[] stops, double t) {
            if (stops.Length == 1) return Color.FromArgb(230, stops[0].R, stops[0].G, stops[0].B);
            double scaled = Math.Max(0.0, Math.Min(1.0, t)) * (stops.Length - 1);
            int idx = Math.Min(stops.Length - 2, (int)scaled);
            double f = scaled - idx;
            Color a = stops[idx], b = stops[idx + 1];
            return Color.FromArgb(230,
                (byte)(a.R + (b.R - a.R) * f),
                (byte)(a.G + (b.G - a.G) * f),
                (byte)(a.B + (b.B - a.B) * f));
        }

        protected override void OnRender(DrawingContext dc) {
            double w = ActualWidth;
            double h = ActualHeight;
            if (w <= 4 || h <= 4) return;
            double slot = w / BarCount;
            double bw = Math.Max(2.2, Math.Min(5.0, slot * 0.56));
            double rad = bw * 0.5;
            double xOffset = (slot - bw) * 0.5;
            double maxH = h - 4.0;
            for (int i = 0; i < BarCount; i++) {
                Brush br = brushes[i];
                if (br == null) continue;
                double bh = 4.0 + levels[i] * maxH;
                dc.DrawRoundedRectangle(br, null, new Rect(i * slot + xOffset, h - bh, bw, bh), rad, rad);
            }
        }
    }

    public class MainWindow : Window {
        readonly string baseDir;
        readonly string configPath;
        readonly SyncBeatConfig config;
        readonly AudioSyncEngine engine;
        readonly LyricsService lyricsService;
        readonly ScrcpyManager scrcpy;
        readonly MediaSessionTracker mediaTracker = new MediaSessionTracker();

        // Pre-frozen zero-GC UI brushes
        static readonly SolidColorBrush BrStateLocked = FreezeBrush(200, 21, 128, 61);
        static readonly SolidColorBrush BrStatePhone = FreezeBrush(210, 2, 132, 199);
        static readonly SolidColorBrush BrStateSearch = FreezeBrush(200, 180, 83, 9);
        static readonly SolidColorBrush BrStateBehind = FreezeBrush(210, 185, 28, 28);
        static readonly SolidColorBrush BrStateWait = FreezeBrush(135, 30, 41, 59);
        static readonly SolidColorBrush BrPhoneBtnOn = FreezeBrush(255, 2, 132, 199);
        static readonly SolidColorBrush BrPhoneBtnOff = FreezeBrush(255, 30, 58, 138);
        static readonly SolidColorBrush BrGreenDot = FreezeBrush(255, 74, 222, 128);
        static readonly SolidColorBrush BrYellowDot = FreezeBrush(255, 253, 224, 71);
        static readonly SolidColorBrush BrCyanText = FreezeBrush(255, 56, 239, 255);
        static readonly SolidColorBrush BrWhiteText = FreezeBrush(255, 248, 250, 252);
        static readonly SolidColorBrush BrMutedText = FreezeBrush(255, 148, 163, 184);

        static SolidColorBrush FreezeBrush(byte a, byte r, byte g, byte b) {
            var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            br.Freeze();
            return br;
        }

        // Ambient Background, Album Art & Responsive 4K Scale
        Grid outerGrid;
        ScaleTransform uiScale;
        Image imgAmbientBg;
        ImageBrush coverArtBrush;
        BitmapImage defaultLogoImg;
        TextBlock lblCoverTitle, lblCoverArtist;

        // Ultra-fast 144-Bar Full-Width GPU Spectrum Visualizer
        SpectrumCanvas spectrumCanvas;
        readonly float[] specBuf = new float[SpectrumCanvas.BarCount];

        // Top & Bottom Chrome
        Border topBar, statusPill, phonePill, bottomDock;
        StackPanel leftStack, rightStack, progWrap, bottomArea;
        TextBlock lblPhoneDot, lblStatusText;
        Button btnFullscreen, btnImmersive, btnPhoneMonitor, btnSpectrum, btnResetZero;

        // 6-Line Apple Music Style Lyrics Stage + Multi-Line Safe Per-Character Karaoke Runs
        StackPanel lyrCol;
        TranslateTransform lyrSlideTransform;
        TextBlock lblCountdown, lblPrev1, lblCurrLine, lblNext1, lblNext2, lblNext3, lblNext4;
        Run runSung, runEdge, runUnsung;
        SolidColorBrush brEdgeChar;
        string currentLineRawText = "";
        int lastSweepCharIdx = -2;
        TextBlock lblTimeLeft, lblTimeRight;
        ProgressBar barSongProgress;

        // Spectrum Color Themes (6 presets including Dynamic Album Cover Sync)
        static readonly string[] SpectrumThemeNames = { "极光冰蓝", "赛博紫粉", "落日鎏金", "极简霜白", "随封面色", "经典青金" };
        static readonly Color[][] SpectrumPalettes = {
            new[] { Color.FromRgb(37, 99, 235), Color.FromRgb(56, 189, 248), Color.FromRgb(186, 230, 253), Color.FromRgb(240, 249, 255) },
            new[] { Color.FromRgb(56, 189, 248), Color.FromRgb(139, 92, 246), Color.FromRgb(217, 70, 239), Color.FromRgb(244, 114, 182) },
            new[] { Color.FromRgb(253, 224, 71), Color.FromRgb(251, 146, 60), Color.FromRgb(249, 115, 22), Color.FromRgb(244, 63, 94) },
            new[] { Color.FromRgb(148, 163, 184), Color.FromRgb(226, 232, 240), Color.FromRgb(248, 250, 252), Color.FromRgb(226, 232, 240) },
            new[] { Color.FromRgb(99, 102, 241), Color.FromRgb(168, 85, 247), Color.FromRgb(236, 72, 153), Color.FromRgb(129, 140, 248) },
            new[] { Color.FromRgb(56, 189, 248), Color.FromRgb(94, 234, 212), Color.FromRgb(250, 204, 21), Color.FromRgb(251, 191, 36) }
        };
        Color[] dynamicAlbumPalette = new[] {
            Color.FromRgb(99, 102, 241), Color.FromRgb(168, 85, 247), Color.FromRgb(236, 72, 153), Color.FromRgb(129, 140, 248)
        };

        // Cached Render State (zero redundant WPF property updates)
        LyricsDocument currentLyrics;
        string lastDetectedTitle = "";
        string currentQuery = "";
        bool isFullscreen = true;
        bool immersiveMode = false;
        bool autoChromeHidden = false;
        bool dialogOpen = false;
        bool fetchingLyrics = false;
        volatile bool appClosing = false;
        int lastRenderedLineIdx = -999;
        string lastUiState = "";
        int lastManualMode = -1;
        int lastShownSecInt = -1;
        int lastTotalDurInt = -1;
        double lastDisplayedNudge = -999.0;
        Point lastMousePt = new Point(-999, -999);
        DateTime lastMouseMoveUtc = DateTime.UtcNow;

        public MainWindow() {
            baseDir = AppDomain.CurrentDomain.BaseDirectory;
            configPath = System.IO.Path.Combine(baseDir, "syncbeat_config.json");
            string legacyConfigPath = System.IO.Path.Combine(baseDir, "ktv_config.json");
            config = SyncBeatConfig.Load(configPath, legacyConfigPath);
            if (!File.Exists(configPath) && File.Exists(legacyConfigPath)) config.Save(configPath);

            string scrcpyDir = System.IO.Path.Combine(Directory.GetParent(baseDir.TrimEnd('\\')).FullName, "scrcpy");
            if (!Directory.Exists(scrcpyDir)) scrcpyDir = System.IO.Path.Combine(baseDir, "scrcpy");
            scrcpy = new ScrcpyManager(scrcpyDir);
            lyricsService = new LyricsService(baseDir);
            engine = new AudioSyncEngine(baseDir, config.LeadMs);

            BuildUi();
            ApplyFullscreen(true);

            MouseMove += OnUserActivity;
            PreviewMouseDown += OnUserActivity;
            Loaded += OnLoaded;
            Closed += OnWindowClosed;
        }

        void OnUserActivity(object sender, MouseEventArgs e) {
            Point p = e.GetPosition(this);
            if (Math.Abs(p.X - lastMousePt.X) + Math.Abs(p.Y - lastMousePt.Y) > 4.0 || e.LeftButton == MouseButtonState.Pressed) {
                lastMousePt = p;
                lastMouseMoveUtc = DateTime.UtcNow;
                if (autoChromeHidden) SetAutoChromeHidden(false);
            }
        }

        BitmapImage LoadEmbeddedLogo() {
            try {
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("SyncBeat.logo.png")) {
                    if (s == null) return null;
                    var img = new BitmapImage();
                    img.BeginInit();
                    img.CacheOption = BitmapCacheOption.OnLoad;
                    img.StreamSource = s;
                    img.EndInit();
                    img.Freeze();
                    return img;
                }
            } catch { return null; }
        }

        BitmapImage LoadImageFile(string path) {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            try {
                var img = new BitmapImage();
                img.BeginInit();
                img.CacheOption = BitmapCacheOption.OnLoad;
                img.UriSource = new Uri(path, UriKind.Absolute);
                img.EndInit();
                img.Freeze();
                return img;
            } catch { return null; }
        }

        Style CreateRoundedButtonStyle(Color normalBg, Color hoverBg, Color pressBg, double cornerRadius, Thickness pad) {
            var style = new Style(typeof(Button));
            style.Setters.Add(new Setter(Control.ForegroundProperty, Brushes.White));
            var bNorm = new SolidColorBrush(normalBg); bNorm.Freeze();
            var bHov = new SolidColorBrush(hoverBg); bHov.Freeze();
            var bPrs = new SolidColorBrush(pressBg); bPrs.Freeze();
            style.Setters.Add(new Setter(Control.BackgroundProperty, bNorm));
            style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
            style.Setters.Add(new Setter(Control.PaddingProperty, pad));
            style.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Hand));

            var tpl = new ControlTemplate(typeof(Button));
            var bd = new FrameworkElementFactory(typeof(Border));
            bd.Name = "bd";
            bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(cornerRadius));
            bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
            var cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, new TemplateBindingExtension(Control.HorizontalContentAlignmentProperty));
            cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            bd.AppendChild(cp);
            tpl.VisualTree = bd;

            var tHover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            tHover.Setters.Add(new Setter(Border.BackgroundProperty, bHov, "bd"));
            tpl.Triggers.Add(tHover);

            var tPress = new Trigger { Property = System.Windows.Controls.Primitives.ButtonBase.IsPressedProperty, Value = true };
            tPress.Setters.Add(new Setter(Border.BackgroundProperty, bPrs, "bd"));
            tpl.Triggers.Add(tPress);

            style.Setters.Add(new Setter(Control.TemplateProperty, tpl));
            return style;
        }

        Button MakeGhostIconBtn(string glyph, string tooltip, Color? hoverOverride = null) {
            return new Button {
                Content = glyph, ToolTip = tooltip, FontSize = 15, Width = 36, Height = 32,
                Margin = new Thickness(6, 0, 0, 0),
                Style = CreateRoundedButtonStyle(
                    Color.FromArgb(28, 255, 255, 255),
                    hoverOverride ?? Color.FromArgb(65, 255, 255, 255),
                    hoverOverride ?? Color.FromArgb(95, 255, 255, 255),
                    10, new Thickness(0))
            };
        }

        Button MakeDockPillBtn(string text, Color bg, Color hover) {
            return new Button {
                Content = text, FontSize = 14, FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(4, 0, 4, 0),
                Style = CreateRoundedButtonStyle(bg, hover, hover, 16, new Thickness(15, 8, 15, 8))
            };
        }

        Button MakeSegBtn(string text, Action onClick) {
            var b = new Button {
                Content = text, FontSize = 13, FontWeight = FontWeights.SemiBold,
                Style = CreateRoundedButtonStyle(
                    Color.FromArgb(0, 255, 255, 255),
                    Color.FromArgb(48, 255, 255, 255),
                    Color.FromArgb(90, 56, 189, 248),
                    12, new Thickness(8, 6, 8, 6))
            };
            b.Click += (s, e) => onClick();
            return b;
        }

        // =====================================================================
        // 1. 4K Responsive TV Layout (Album at 0.30, Equidistant 6-Line Lyrics, 144-Bar GPU Spectrum)
        // =====================================================================
        void UpdateResponsiveScale() {
            if (outerGrid == null || uiScale == null) return;
            double w = outerGrid.ActualWidth;
            double h = outerGrid.ActualHeight;
            if (w < 100 || h < 100) return;
            double s = Math.Max(0.75, Math.Min(3.5, Math.Min(w / 1280.0, h / 720.0)));
            if (Math.Abs(uiScale.ScaleX - s) > 0.005) {
                uiScale.ScaleX = s;
                uiScale.ScaleY = s;
            }
        }

        void BuildUi() {
            Title = "声拍 SyncBeat";
            defaultLogoImg = LoadEmbeddedLogo();
            if (defaultLogoImg != null) Icon = defaultLogoImg;
            Width = 1360;
            Height = 820;
            MinWidth = 960;
            MinHeight = 620;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = new FontFamily("Microsoft YaHei UI");
            Foreground = Brushes.White;
            Background = FreezeBrush(255, 6, 10, 20);

            outerGrid = new Grid { ClipToBounds = true };
            outerGrid.SizeChanged += (s, e) => UpdateResponsiveScale();

            // --- LAYER 0: Ambient Full-Bleed Blurred Album Cover Glow ---
            imgAmbientBg = new Image {
                Source = defaultLogoImg,
                Stretch = Stretch.UniformToFill,
                Opacity = 0.44,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform(1.24, 1.24),
                Effect = new BlurEffect { Radius = 110, RenderingBias = RenderingBias.Performance }
            };
            RenderOptions.SetBitmapScalingMode(imgAmbientBg, BitmapScalingMode.LowQuality);
            outerGrid.Children.Add(imgAmbientBg);

            var scrimGrad = new RadialGradientBrush(Color.FromArgb(130, 10, 16, 32), Color.FromArgb(232, 4, 7, 15)) {
                GradientOrigin = new Point(0.30, 0.45),
                Center = new Point(0.42, 0.50),
                RadiusX = 0.85,
                RadiusY = 0.85
            };
            scrimGrad.Freeze();
            outerGrid.Children.Add(new Border { Background = scrimGrad, IsHitTestVisible = false });

            // --- LAYER 1: Responsive 4K-Scaled Foreground Grid (1280x720 TV Baseline) ---
            uiScale = new ScaleTransform(1.0, 1.0);
            var root = new Grid { LayoutTransform = uiScale };
            TextOptions.SetTextFormattingMode(root, TextFormattingMode.Ideal);
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Row 0: 50% compact top bar
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Row 1: Album + 6-Line Lyrics
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Row 2: 144-Bar GPU Spectrum
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Row 3: 50% compact Progress + Dock

            // --- TOP HEADER (50% compact sleek bar) ---
            topBar = new Border {
                Background = Brushes.Transparent,
                Padding = new Thickness(36, 16, 36, 6),
                LayoutTransform = new ScaleTransform(0.5, 0.5)
            };
            topBar.MouseLeftButtonDown += (s, e) => { if (!isFullscreen && e.LeftButton == MouseButtonState.Pressed) { try { DragMove(); } catch {} } };

            var topGrid = new Grid();
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            leftStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (defaultLogoImg != null) {
                var logoImg = new Image { Source = defaultLogoImg, Width = 28, Height = 28, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
                RenderOptions.SetBitmapScalingMode(logoImg, BitmapScalingMode.HighQuality);
                leftStack.Children.Add(logoImg);
            }
            leftStack.Children.Add(new TextBlock {
                Text = "声拍 SyncBeat", FontSize = 18, FontWeight = FontWeights.Bold,
                Foreground = FreezeBrush(238, 255, 255, 255),
                VerticalAlignment = VerticalAlignment.Center
            });
            lblPhoneDot = new TextBlock { Text = "⏳ 连接设备...", FontSize = 12, Foreground = BrYellowDot };
            phonePill = new Border {
                Child = lblPhoneDot,
                Background = FreezeBrush(35, 255, 255, 255),
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(10, 3, 10, 3),
                Margin = new Thickness(14, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            leftStack.Children.Add(phonePill);
            Grid.SetColumn(leftStack, 0);
            topGrid.Children.Add(leftStack);

            lblStatusText = new TextBlock { Text = "○ 等待播放", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = FreezeBrush(255, 226, 232, 240) };
            statusPill = new Border {
                Child = lblStatusText,
                Background = BrStateWait,
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(18, 5, 18, 5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(statusPill, 1);
            topGrid.Children.Add(statusPill);

            rightStack = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            rightStack.MouseEnter += (s, e) => { rightStack.Opacity = 1.0; };
            rightStack.MouseLeave += (s, e) => { if (immersiveMode) rightStack.Opacity = 0.35; };

            btnImmersive = new Button {
                Content = "沉浸", ToolTip = "沉浸模式（常驻隐藏界面控件，纯享 4K 专辑与歌词）",
                FontSize = 13, FontWeight = FontWeights.SemiBold, Height = 32, Margin = new Thickness(6, 0, 0, 0),
                Style = CreateRoundedButtonStyle(
                    Color.FromArgb(28, 255, 255, 255), Color.FromArgb(65, 255, 255, 255), Color.FromArgb(95, 56, 189, 248),
                    10, new Thickness(12, 0, 12, 0))
            };
            btnImmersive.Click += (s, e) => ApplyImmersive(!immersiveMode);

            btnFullscreen = MakeGhostIconBtn("❐", "切换全屏 / 窗口");
            btnFullscreen.Click += (s, e) => ApplyFullscreen(!isFullscreen);
            var btnMin = MakeGhostIconBtn("—", "最小化");
            btnMin.Click += (s, e) => WindowState = WindowState.Minimized;
            var btnClose = MakeGhostIconBtn("✕", "退出声拍", Color.FromRgb(185, 28, 28));
            btnClose.Click += (s, e) => Close();

            rightStack.Children.Add(btnImmersive);
            rightStack.Children.Add(btnFullscreen);
            rightStack.Children.Add(btnMin);
            rightStack.Children.Add(btnClose);
            Grid.SetColumn(rightStack, 2);
            topGrid.Children.Add(rightStack);

            topBar.Child = topGrid;
            Grid.SetRow(topBar, 0);
            root.Children.Add(topBar);

            // --- CENTER SPLIT STAGE: Left (Album Cover center at 0.30) | Right (1* Equidistant Centered 6-Line Lyrics) ---
            var splitStage = new Grid { Margin = new Thickness(0, 6, 0, 6) };
            splitStage.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            splitStage.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // LEFT COLUMN: Album Cover + Title/Artist (Center aligned at exact left 0.30 of 1280px canvas: 226 + 316/2 = 384px)
            var albumCol = new StackPanel {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(226, 0, 0, 0)
            };

            coverArtBrush = new ImageBrush { ImageSource = defaultLogoImg, Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapScalingMode(coverArtBrush, BitmapScalingMode.HighQuality);
            var coverCard = new Border {
                Width = 316, Height = 316,
                CornerRadius = new CornerRadius(22),
                Background = coverArtBrush,
                BorderBrush = FreezeBrush(72, 255, 255, 255),
                BorderThickness = new Thickness(1),
                Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 42, ShadowDepth = 12, Opacity = 0.72 }
            };
            albumCol.Children.Add(coverCard);

            lblCoverTitle = new TextBlock {
                Text = "等待播放", FontSize = 24, FontWeight = FontWeights.Bold, Foreground = Brushes.White,
                TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 320, Margin = new Thickness(0, 20, 0, 4)
            };
            lblCoverArtist = new TextBlock {
                Text = "QQ音乐提前 3~5 秒播 · 全民K歌跟唱", FontSize = 15,
                Foreground = FreezeBrush(195, 203, 213, 225),
                TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 320
            };
            albumCol.Children.Add(lblCoverTitle);
            albumCol.Children.Add(lblCoverArtist);

            Grid.SetColumn(albumCol, 0);
            splitStage.Children.Add(albumCol);

            // RIGHT COLUMN: Equidistant between Album Cover and Right Screen Edge
            var rightStage = new Grid { Margin = new Thickness(32, 0, 32, 0) };

            lyrSlideTransform = new TranslateTransform(0, 0);
            lyrCol = new StackPanel {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                MaxWidth = 660,
                RenderTransform = lyrSlideTransform
            };

            lblCountdown = new TextBlock {
                Text = "", FontSize = 22, FontWeight = FontWeights.Bold,
                Foreground = FreezeBrush(255, 251, 191, 36),
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 0, 0, 16), Visibility = Visibility.Collapsed
            };
            lyrCol.Children.Add(lblCountdown);

            lblPrev1 = MakeLyricText(28, 130, 26);

            brEdgeChar = new SolidColorBrush(Color.FromRgb(248, 250, 252));
            runSung = new Run("") { Foreground = BrCyanText };
            runEdge = new Run("") { Foreground = brEdgeChar };
            runUnsung = new Run("先在 QQ音乐 点播歌曲（早 3~5 秒）") { Foreground = BrWhiteText };
            currentLineRawText = "先在 QQ音乐 点播歌曲（早 3~5 秒）";

            lblCurrLine = new TextBlock {
                FontSize = 48, FontWeight = FontWeights.Bold,
                TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
                LineHeight = 60,
                Margin = new Thickness(0, 0, 0, 30),
                Effect = new DropShadowEffect { Color = Color.FromRgb(14, 165, 233), BlurRadius = 24, ShadowDepth = 0, Opacity = 0.56 }
            };
            lblCurrLine.Inlines.Add(runSung);
            lblCurrLine.Inlines.Add(runEdge);
            lblCurrLine.Inlines.Add(runUnsung);

            lblNext1 = MakeLyricText(30, 220, 24);
            SetLyricSlot(lblNext1, "再点手机或平板全民K歌，自动锁相即刻开唱");
            lblNext2 = MakeLyricText(26, 155, 22);
            lblNext3 = MakeLyricText(23, 105, 20);
            lblNext4 = MakeLyricText(20, 62, 0);

            lyrCol.Children.Add(lblPrev1);
            lyrCol.Children.Add(lblCurrLine);
            lyrCol.Children.Add(lblNext1);
            lyrCol.Children.Add(lblNext2);
            lyrCol.Children.Add(lblNext3);
            lyrCol.Children.Add(lblNext4);

            rightStage.Children.Add(lyrCol);
            Grid.SetColumn(rightStage, 1);
            splitStage.Children.Add(rightStage);

            Grid.SetRow(splitStage, 1);
            root.Children.Add(splitStage);

            // --- FULL-WIDTH 144-BAR HIGH-DENSITY GPU SPECTRUM ---
            spectrumCanvas = new SpectrumCanvas { Margin = new Thickness(32, 0, 32, 8) };
            Grid.SetRow(spectrumCanvas, 2);
            root.Children.Add(spectrumCanvas);

            // --- BOTTOM AREA: Clean Progress Bar + Floating Frosted Pill Dock (50% compact sleek bar) ---
            bottomArea = new StackPanel { LayoutTransform = new ScaleTransform(0.5, 0.5) };

            progWrap = new StackPanel { Margin = new Thickness(52, 0, 52, 10) };
            var timeGrid = new Grid();
            timeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            timeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            timeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            lblTimeLeft = new TextBlock { Text = "00:00", FontSize = 13, Foreground = FreezeBrush(190, 226, 232, 240), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            barSongProgress = new ProgressBar {
                Height = 4, Minimum = 0, Maximum = 100, Value = 0, VerticalAlignment = VerticalAlignment.Center,
                Background = FreezeBrush(55, 255, 255, 255),
                Foreground = FreezeBrush(255, 56, 189, 248),
                BorderThickness = new Thickness(0)
            };
            lblTimeRight = new TextBlock { Text = "00:00", FontSize = 13, Foreground = FreezeBrush(190, 226, 232, 240), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            Grid.SetColumn(lblTimeLeft, 0); Grid.SetColumn(barSongProgress, 1); Grid.SetColumn(lblTimeRight, 2);
            timeGrid.Children.Add(lblTimeLeft); timeGrid.Children.Add(barSongProgress); timeGrid.Children.Add(lblTimeRight);

            progWrap.Children.Add(timeGrid);
            bottomArea.Children.Add(progWrap);

            // Floating Frosted Pill Dock
            bottomDock = new Border {
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = FreezeBrush(198, 13, 20, 36),
                BorderBrush = FreezeBrush(58, 255, 255, 255),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(24),
                Padding = new Thickness(12, 7, 12, 7),
                Margin = new Thickness(0, 2, 0, 18),
                Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 24, ShadowDepth = 6, Opacity = 0.55 }
            };

            var dockRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            btnPhoneMonitor = MakeDockPillBtn("🎙 手机试听：关", Color.FromRgb(30, 58, 138), Color.FromRgb(37, 99, 235));
            btnPhoneMonitor.Click += (s, e) => engine.TogglePhoneMonitor();

            var btnResync = MakeDockPillBtn("🔄 重锁", Color.FromArgb(42, 255, 255, 255), Color.FromArgb(78, 255, 255, 255));
            btnResync.Click += (s, e) => engine.ForceResync();

            // Segmented Lyric Nudge Capsule with ±0.1s, ±0.5s, ±2s + Per-Song Saved Offset!
            var nudgeCapsule = new Border {
                Background = FreezeBrush(28, 255, 255, 255),
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(4, 2, 4, 2),
                Margin = new Thickness(8, 0, 8, 0)
            };
            var nudgeStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            nudgeStack.Children.Add(MakeSegBtn("-2s", () => NudgeAndSave(-2.0)));
            nudgeStack.Children.Add(MakeSegBtn("-0.5s", () => NudgeAndSave(-0.5)));
            nudgeStack.Children.Add(MakeSegBtn("-0.1s", () => NudgeAndSave(-0.1)));
            btnResetZero = MakeSegBtn("0:00", () => ResetSongOffsetAndClock());
            btnResetZero.ToolTip = "点击重置本首歌词偏移并归零（微调后自动按歌名记住）";
            btnResetZero.Foreground = BrMutedText;
            nudgeStack.Children.Add(btnResetZero);
            nudgeStack.Children.Add(MakeSegBtn("+0.1s", () => NudgeAndSave(0.1)));
            nudgeStack.Children.Add(MakeSegBtn("+0.5s", () => NudgeAndSave(0.5)));
            nudgeStack.Children.Add(MakeSegBtn("+2s", () => NudgeAndSave(2.0)));
            nudgeCapsule.Child = nudgeStack;

            var btnSearchLyr = MakeDockPillBtn("🔍 换歌词", Color.FromArgb(42, 255, 255, 255), Color.FromArgb(78, 255, 255, 255));
            btnSearchLyr.Click += (s, e) => OpenLyricsSearchDialog();

            btnSpectrum = MakeDockPillBtn("🌊 声浪", Color.FromArgb(42, 255, 255, 255), Color.FromArgb(78, 255, 255, 255));
            btnSpectrum.Click += (s, e) => {
                config.SpectrumTheme = (config.SpectrumTheme + 1) % SpectrumThemeNames.Length;
                config.Save(configPath);
                ApplySpectrumTheme();
            };

            var btnDevices = MakeDockPillBtn("📱 设备", Color.FromArgb(42, 255, 255, 255), Color.FromArgb(78, 255, 255, 255));
            btnDevices.Click += (s, e) => OpenDeviceSwitchDialog();

            var btnSettings = MakeDockPillBtn("⚙ 设置", Color.FromArgb(42, 255, 255, 255), Color.FromArgb(78, 255, 255, 255));
            btnSettings.Click += (s, e) => OpenSettingsDialog();

            dockRow.Children.Add(btnPhoneMonitor);
            dockRow.Children.Add(btnResync);
            dockRow.Children.Add(nudgeCapsule);
            dockRow.Children.Add(btnSearchLyr);
            dockRow.Children.Add(btnSpectrum);
            dockRow.Children.Add(btnDevices);
            dockRow.Children.Add(btnSettings);

            bottomDock.Child = dockRow;
            bottomArea.Children.Add(bottomDock);

            Grid.SetRow(bottomArea, 3);
            root.Children.Add(bottomArea);

            outerGrid.Children.Add(root);
            Content = outerGrid;
            ApplySpectrumTheme();
        }

        void NudgeAndSave(double deltaSec) {
            double total = engine.NudgeSongTime(deltaSec);
            if (!string.IsNullOrWhiteSpace(currentQuery)) {
                config.SetSongOffset(currentQuery, total);
                config.Save(configPath);
            }
            UpdateNudgeBadge(total);
        }

        void ResetSongOffsetAndClock() {
            engine.ResetSongClock();
            if (!string.IsNullOrWhiteSpace(currentQuery)) {
                config.SetSongOffset(currentQuery, 0.0);
                config.Save(configPath);
            }
            UpdateNudgeBadge(0.0);
        }

        void UpdateNudgeBadge(double offsetSec) {
            if (Math.Abs(offsetSec - lastDisplayedNudge) < 0.005) return;
            lastDisplayedNudge = offsetSec;
            if (Math.Abs(offsetSec) < 0.05) {
                btnResetZero.Content = "0:00";
                btnResetZero.Foreground = BrMutedText;
            } else {
                btnResetZero.Content = offsetSec.ToString("+0.0;-0.0", CultureInfo.InvariantCulture) + "s";
                btnResetZero.Foreground = BrCyanText;
            }
        }

        void ApplySpectrumTheme() {
            int idx = Math.Max(0, Math.Min(SpectrumThemeNames.Length - 1, config.SpectrumTheme));
            Color[] stops = (idx == 4) ? dynamicAlbumPalette : SpectrumPalettes[idx];
            if (spectrumCanvas != null) spectrumCanvas.SetPalette(stops);
            if (btnSpectrum != null) {
                btnSpectrum.ToolTip = "声浪色系：" + SpectrumThemeNames[idx] + "（点击切换）";
            }
        }

        static Color BoostLuma(byte r, byte g, byte b) {
            double rf = r / 255.0, gf = g / 255.0, bf = b / 255.0;
            double avg = (rf + gf + bf) / 3.0;
            rf = avg + (rf - avg) * 1.35;
            gf = avg + (gf - avg) * 1.35;
            bf = avg + (bf - avg) * 1.35;
            double peak = Math.Max(0.01, Math.Max(rf, Math.Max(gf, bf)));
            if (peak < 0.78) {
                double gain = 0.85 / peak;
                rf *= gain; gf *= gain; bf *= gain;
            }
            return Color.FromRgb(
                (byte)Math.Max(45, Math.Min(255, (int)(rf * 255))),
                (byte)Math.Max(45, Math.Min(255, (int)(gf * 255))),
                (byte)Math.Max(45, Math.Min(255, (int)(bf * 255))));
        }

        static Color[] ExtractAlbumPalette(BitmapSource src) {
            try {
                if (src == null) return null;
                var fmt = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
                int w = fmt.PixelWidth, h = fmt.PixelHeight;
                if (w < 4 || h < 4) return null;
                int stride = w * 4;
                byte[] px = new byte[h * stride];
                fmt.CopyPixels(px, stride, 0);

                var result = new Color[4];
                for (int q = 0; q < 4; q++) {
                    double sumR = 0, sumG = 0, sumB = 0, sumW = 0;
                    int x0 = (w * q) / 4, x1 = (w * (q + 1)) / 4;
                    int stepX = Math.Max(1, (x1 - x0) / 10);
                    int stepY = Math.Max(1, h / 16);
                    for (int y = 0; y < h; y += stepY) {
                        int row = y * stride;
                        for (int x = x0; x < x1; x += stepX) {
                            int off = row + x * 4;
                            byte b = px[off], g = px[off + 1], r = px[off + 2];
                            int mx = Math.Max(r, Math.Max(g, b));
                            int mn = Math.Min(r, Math.Min(g, b));
                            double sat = (mx > 0) ? (double)(mx - mn) / mx : 0.0;
                            double wt = 0.15 + sat * sat * 2.5 + (mx / 255.0) * 0.5;
                            sumR += r * wt; sumG += g * wt; sumB += b * wt; sumW += wt;
                        }
                    }
                    if (sumW > 0) result[q] = BoostLuma((byte)(sumR / sumW), (byte)(sumG / sumW), (byte)(sumB / sumW));
                    else result[q] = Color.FromRgb(56, 189, 248);
                }
                return result;
            } catch { return null; }
        }

        TextBlock MakeLyricText(double size, byte alpha, double bottomMargin) {
            return new TextBlock {
                Text = "", FontSize = size,
                Foreground = FreezeBrush(alpha, 236, 242, 250),
                TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, bottomMargin),
                Visibility = Visibility.Collapsed
            };
        }

        static void SetLyricSlot(TextBlock tb, string text) {
            if (string.IsNullOrEmpty(text)) {
                tb.Text = "";
                tb.Visibility = Visibility.Collapsed;
            } else {
                tb.Text = text;
                tb.Visibility = Visibility.Visible;
            }
        }

        void SetCurrentLineText(string text) {
            currentLineRawText = text ?? "";
            lastSweepCharIdx = -2;
            runSung.Text = "";
            runEdge.Text = "";
            runUnsung.Text = currentLineRawText;
        }

        void UpdateKaraokeSweep(double frac) {
            int len = currentLineRawText.Length;
            if (len == 0) return;
            double f = Math.Max(0.0, Math.Min(1.0, frac));
            if (f <= 0.0001) {
                if (lastSweepCharIdx != -1) {
                    lastSweepCharIdx = -1;
                    runSung.Text = "";
                    runEdge.Text = "";
                    runUnsung.Text = currentLineRawText;
                }
                return;
            }
            if (f >= 0.9999) {
                if (lastSweepCharIdx != len) {
                    lastSweepCharIdx = len;
                    runSung.Text = currentLineRawText;
                    runEdge.Text = "";
                    runUnsung.Text = "";
                }
                return;
            }
            double exact = f * len;
            int idx = Math.Min(len - 1, (int)exact);
            double sub = exact - idx;
            if (idx != lastSweepCharIdx) {
                lastSweepCharIdx = idx;
                runSung.Text = idx > 0 ? currentLineRawText.Substring(0, idx) : "";
                runEdge.Text = currentLineRawText.Substring(idx, 1);
                runUnsung.Text = (idx + 1 < len) ? currentLineRawText.Substring(idx + 1) : "";
            }
            // Smoothly blend the single active character from pure white (#F8FAFC) -> glowing cyan (#38EFFF)
            byte r = (byte)(248 + (56 - 248) * sub);
            byte g = (byte)(250 + (239 - 250) * sub);
            byte b = (byte)(252 + (255 - 252) * sub);
            brEdgeChar.Color = Color.FromRgb(r, g, b);
        }

        void AnimateLyricAdvance() {
            var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
            var slide = new DoubleAnimation(14.0, 0.0, TimeSpan.FromMilliseconds(185)) { EasingFunction = ease };
            var fade = new DoubleAnimation(0.62, 1.0, TimeSpan.FromMilliseconds(185)) { EasingFunction = ease };
            lyrSlideTransform.BeginAnimation(TranslateTransform.YProperty, slide);
            lyrCol.BeginAnimation(UIElement.OpacityProperty, fade);
        }

        void SetAutoChromeHidden(bool hidden) {
            if (autoChromeHidden == hidden) return;
            autoChromeHidden = hidden;
            if (immersiveMode) return;
            double target = hidden ? 0.0 : 1.0;
            var dur = TimeSpan.FromMilliseconds(hidden ? 320 : 140);
            var anim = new DoubleAnimation(target, dur) { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
            topBar.BeginAnimation(UIElement.OpacityProperty, anim);
            bottomArea.BeginAnimation(UIElement.OpacityProperty, anim);
            bottomArea.IsHitTestVisible = !hidden;
            topBar.IsHitTestVisible = !hidden;
        }

        void ApplyImmersive(bool on) {
            immersiveMode = on;
            if (on) {
                autoChromeHidden = false;
                topBar.BeginAnimation(UIElement.OpacityProperty, null);
                bottomArea.BeginAnimation(UIElement.OpacityProperty, null);
                topBar.Opacity = 1.0;
                topBar.IsHitTestVisible = true;
            } else {
                lastMouseMoveUtc = DateTime.UtcNow;
                autoChromeHidden = false;
                topBar.BeginAnimation(UIElement.OpacityProperty, null);
                bottomArea.BeginAnimation(UIElement.OpacityProperty, null);
                topBar.Opacity = 1.0;
                bottomArea.Opacity = 1.0;
                topBar.IsHitTestVisible = true;
                bottomArea.IsHitTestVisible = true;
            }
            var vis = on ? Visibility.Collapsed : Visibility.Visible;
            leftStack.Visibility = vis;
            statusPill.Visibility = vis;
            progWrap.Visibility = vis;
            bottomDock.Visibility = vis;
            btnImmersive.Content = on ? "退出沉浸" : "沉浸";
            rightStack.Opacity = on ? 0.35 : 1.0;
        }

        void ApplyFullscreen(bool fs) {
            isFullscreen = fs;
            if (fs) {
                WindowState = WindowState.Normal;
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                WindowState = WindowState.Maximized;
                btnFullscreen.Content = "❐";
                btnFullscreen.ToolTip = "退出全屏（窗口模式）";
            } else {
                WindowState = WindowState.Normal;
                WindowStyle = WindowStyle.SingleBorderWindow;
                ResizeMode = ResizeMode.CanResize;
                btnFullscreen.Content = "⛶";
                btnFullscreen.ToolTip = "进入全屏";
            }
        }

        // =====================================================================
        // 2. Startup, Background Auto-Connect, Off-UI SMTC Monitor & Zero-GC 60fps Loop
        // =====================================================================
        void OnLoaded(object sender, RoutedEventArgs e) {
            UpdateResponsiveScale();
            engine.Start();

            // Background Task 1: Silent Wireless ADB + scrcpy auto-connect
            Task.Run(async () => {
                while (!appClosing) {
                    if (!scrcpy.IsRunning()) {
                        string msg;
                        string serial = scrcpy.AutoConnect(config.LastAddress, out msg);
                        if (!appClosing && !string.IsNullOrEmpty(serial)) {
                            config.LastAddress = serial;
                            config.Save(configPath);
                            string sMsg;
                            if (scrcpy.StartScrcpy(serial, false, out sMsg)) {
                                engine.SetScrcpyPid(scrcpy.ScrcpyPid);
                                string devLabel = string.IsNullOrWhiteSpace(scrcpy.ConnectedModel) ? "设备已连" : scrcpy.ConnectedModel;
                                var _ = Dispatcher.BeginInvoke(new Action(() => {
                                    lblPhoneDot.Text = "● " + devLabel;
                                    lblPhoneDot.Foreground = BrGreenDot;
                                }));
                            } else {
                                var _ = Dispatcher.BeginInvoke(new Action(() => {
                                    lblPhoneDot.Text = "⏳ 等待设备";
                                    lblPhoneDot.Foreground = BrYellowDot;
                                }));
                            }
                        } else if (!appClosing) {
                            var _ = Dispatcher.BeginInvoke(new Action(() => {
                                lblPhoneDot.Text = "⏳ 等待设备";
                                lblPhoneDot.Foreground = BrYellowDot;
                            }));
                        }
                    }
                    await Task.Delay(3000);
                }
            });

            // Background Task 2: Off-UI-thread SMTC real playback position + QQ Music title detector (200ms cadence, zero UI stutter!)
            Task.Run(async () => {
                while (!appClosing) {
                    try {
                        var smtc = await mediaTracker.PollAsync();
                        string detected = "";
                        if (smtc.Valid) {
                            if (smtc.PositionSec > 0.0 || smtc.DurationSec > 1.0) {
                                engine.SyncToExternalTime(smtc.PositionSec, smtc.IsPlaying);
                            }
                            if (!string.IsNullOrWhiteSpace(smtc.Title)) {
                                detected = LyricsService.CleanSongQuery(
                                    string.IsNullOrWhiteSpace(smtc.Artist) ? smtc.Title : (smtc.Title + " " + smtc.Artist));
                            }
                        }
                        if (string.IsNullOrEmpty(detected)) {
                            detected = LyricsService.CleanSongQuery(AudioSyncEngine.DetectQqMusicTitle());
                        }
                        if (!appClosing && !string.IsNullOrEmpty(detected) && detected != lastDetectedTitle) {
                            bool wasOtherSong = !string.IsNullOrEmpty(lastDetectedTitle);
                            lastDetectedTitle = detected;
                            double savedOffset = config.GetSongOffset(detected);
                            if (wasOtherSong) engine.NotifySongChanged(savedOffset);
                            else engine.SetSongTimeNudge(savedOffset);
                            var _ = Dispatcher.BeginInvoke(new Action(() => {
                                UpdateNudgeBadge(savedOffset);
                                LoadLyricsForSong(detected, false);
                            }));
                        }
                    } catch {}
                    await Task.Delay(200);
                }
            });

            CompositionTarget.Rendering += OnRenderFrame;
        }

        void OnWindowClosed(object sender, EventArgs e) {
            appClosing = true;
            CompositionTarget.Rendering -= OnRenderFrame;
            try { engine.Dispose(); } catch {}
            try { scrcpy.Dispose(); } catch {}
        }

        void OnRenderFrame(object sender, EventArgs e) {
            var snap = engine.GetSnapshot();

            // 1. Update 144-Bar GPU Spectrum (<0.1ms, zero layout pass!)
            engine.GetLiveSpectrum(specBuf);
            spectrumCanvas.UpdateLevels(specBuf);

            // 2. Auto-hide idle chrome after 5s mouse stillness
            if (config.AutoHideUi && !immersiveMode && !dialogOpen && !autoChromeHidden) {
                if ((DateTime.UtcNow - lastMouseMoveUtc).TotalSeconds >= 5.0 &&
                    !topBar.IsMouseOver && !bottomArea.IsMouseOver) {
                    SetAutoChromeHidden(true);
                }
            }

            // 3. State pills (only update when changed -> zero GC!)
            if (snap.State != lastUiState) {
                lastUiState = snap.State;
                if (snap.State == "LOCKED") { lblStatusText.Text = "● 已锁相"; statusPill.Background = BrStateLocked; }
                else if (snap.State == "PHONE_ON") { lblStatusText.Text = "♪ 手机试听中"; statusPill.Background = BrStatePhone; }
                else if (snap.State == "SEARCHING" || snap.State == "LISTENING") { lblStatusText.Text = "◌ 对齐中..."; statusPill.Background = BrStateSearch; }
                else if (snap.State == "QQ_BEHIND") { lblStatusText.Text = "! QQ音乐落后"; statusPill.Background = BrStateBehind; }
                else { lblStatusText.Text = "○ 等待播放"; statusPill.Background = BrStateWait; }
            }

            if (snap.ManualMode != lastManualMode) {
                lastManualMode = snap.ManualMode;
                if (snap.ManualMode == 2) {
                    btnPhoneMonitor.Content = "🎙 手机试听：开";
                    btnPhoneMonitor.Background = BrPhoneBtnOn;
                } else {
                    btnPhoneMonitor.Content = "🎙 手机试听：关";
                    btnPhoneMonitor.Background = BrPhoneBtnOff;
                }
            }

            UpdateNudgeBadge(snap.SongTimeNudgeSec);

            // 4. Progress bar & cached integer-second timestamps (zero string alloc 59/60 frames!)
            double displaySec = Math.Max(0.0, snap.SongTimeSec + config.LyricOffsetMs / 1000.0);
            double totalDur = (currentLyrics != null && currentLyrics.DurationSec > 1.0) ? currentLyrics.DurationSec : 0.0;
            double shownSec = (totalDur > 0) ? Math.Min(displaySec, totalDur) : displaySec;
            int shownInt = (int)shownSec;
            int totalInt = (int)totalDur;
            if (shownInt != lastShownSecInt) { lastShownSecInt = shownInt; lblTimeLeft.Text = FormatTime(shownInt); }
            if (totalInt != lastTotalDurInt) { lastTotalDurInt = totalInt; lblTimeRight.Text = FormatTime(totalInt); }
            barSongProgress.Value = (totalDur > 0) ? Math.Min(100.0, displaySec * 100.0 / totalDur) : 0.0;

            if (currentLyrics == null || currentLyrics.Lines.Count == 0) return;

            var lines = currentLyrics.Lines;
            int activeIdx = -1;
            for (int i = 0; i < lines.Count; i++) {
                if (displaySec >= lines[i].StartSec) activeIdx = i;
                else break;
            }

            // 5. Intro Countdown & Pre-Lyric View
            if (activeIdx < 0) {
                double rem = lines[0].StartSec - displaySec;
                if (snap.IsPlayingAudio && rem > 0.05 && rem <= 3.5) {
                    int dots = Math.Min(3, Math.Max(1, (int)Math.Ceiling(rem)));
                    lblCountdown.Text = "前奏倒计时  " + new string('●', dots) + "  " + dots;
                    lblCountdown.Visibility = Visibility.Visible;
                } else lblCountdown.Visibility = Visibility.Collapsed;

                if (lastRenderedLineIdx != -1) {
                    lastRenderedLineIdx = -1;
                    SetLyricSlot(lblPrev1, "");
                    SetCurrentLineText(currentLyrics.Title);
                    SetLyricSlot(lblNext1, lines.Count > 0 ? lines[0].Text : "");
                    SetLyricSlot(lblNext2, lines.Count > 1 ? lines[1].Text : "");
                    SetLyricSlot(lblNext3, lines.Count > 2 ? lines[2].Text : "");
                    SetLyricSlot(lblNext4, lines.Count > 3 ? lines[3].Text : "");
                }
                UpdateKaraokeSweep(0.0);
                return;
            }

            // 6. Interlude Countdown (only for real >= 8s instrumental breaks AFTER current line finishes singing!)
            if (activeIdx + 1 < lines.Count) {
                var curLine = lines[activeIdx];
                var nextLine = lines[activeIdx + 1];
                double rem = nextLine.StartSec - displaySec;
                double sungEnd;
                bool isRealInterlude;
                if (curLine.Words != null && curLine.Words.Count > 0) {
                    sungEnd = curLine.Words[curLine.Words.Count - 1].EndSec;
                    isRealInterlude = (nextLine.StartSec - sungEnd) >= 8.0;
                } else {
                    double estSingDur = Math.Max(4.0, Math.Min(9.0, curLine.Text.Length * 0.48));
                    sungEnd = curLine.StartSec + estSingDur;
                    double startGap = nextLine.StartSec - curLine.StartSec;
                    isRealInterlude = (startGap >= 12.0 && (nextLine.StartSec - sungEnd) >= 8.0);
                }
                if (snap.IsPlayingAudio && isRealInterlude && displaySec >= sungEnd && rem > 0.05 && rem <= 3.5) {
                    int dots = Math.Min(3, Math.Max(1, (int)Math.Ceiling(rem)));
                    lblCountdown.Text = "间奏倒计时  " + new string('●', dots) + "  " + dots;
                    lblCountdown.Visibility = Visibility.Visible;
                } else lblCountdown.Visibility = Visibility.Collapsed;
            } else {
                lblCountdown.Visibility = Visibility.Collapsed;
            }

            // 7. Smooth Animated 6-Line Lyric Transition
            if (activeIdx != lastRenderedLineIdx) {
                bool animate = (lastRenderedLineIdx >= -1 && activeIdx == lastRenderedLineIdx + 1);
                lastRenderedLineIdx = activeIdx;
                SetLyricSlot(lblPrev1, (activeIdx > 0) ? lines[activeIdx - 1].Text : "");
                SetCurrentLineText(lines[activeIdx].Text);
                SetLyricSlot(lblNext1, (activeIdx + 1 < lines.Count) ? lines[activeIdx + 1].Text : "");
                SetLyricSlot(lblNext2, (activeIdx + 2 < lines.Count) ? lines[activeIdx + 2].Text : "");
                SetLyricSlot(lblNext3, (activeIdx + 3 < lines.Count) ? lines[activeIdx + 3].Text : "");
                SetLyricSlot(lblNext4, (activeIdx + 4 < lines.Count) ? lines[activeIdx + 4].Text : "");
                if (animate) AnimateLyricAdvance();
            }

            // 8. Multi-Line Safe Word-by-Word YRC / Line Karaoke Sweep
            var cur = lines[activeIdx];
            double frac = 0.0;
            if (cur.Words != null && cur.Words.Count > 0 && cur.Text.Length > 0) {
                int charsDone = 0; double partial = 0.0;
                for (int wIdx = 0; wIdx < cur.Words.Count; wIdx++) {
                    var w = cur.Words[wIdx];
                    if (displaySec >= w.EndSec) charsDone += w.Text.Length;
                    else if (displaySec > w.StartSec) { partial = ((displaySec - w.StartSec) / Math.Max(0.05, w.EndSec - w.StartSec)) * w.Text.Length; break; }
                    else break;
                }
                frac = Math.Max(0.0, Math.Min(1.0, (charsDone + partial) / cur.Text.Length));
            } else {
                double dur = Math.Max(0.4, Math.Min(8.0, cur.EndSec - cur.StartSec));
                frac = Math.Max(0.0, Math.Min(1.0, (displaySec - cur.StartSec) / dur));
            }
            UpdateKaraokeSweep(frac);
        }

        void ApplyLoadedLyricsDocument(LyricsDocument doc) {
            currentLyrics = doc;
            lastRenderedLineIdx = -999;
            lastTotalDurInt = -1;
            lblCoverTitle.Text = doc.Title;
            lblCoverArtist.Text = !string.IsNullOrEmpty(doc.Artist) ? doc.Artist : "SyncBeat";

            var cov = LoadImageFile(doc.CoverPath) ?? defaultLogoImg;
            if (cov != null) {
                coverArtBrush.ImageSource = cov;
                imgAmbientBg.Source = cov;
                var extracted = ExtractAlbumPalette(cov);
                if (extracted != null) {
                    dynamicAlbumPalette = extracted;
                    if (config.SpectrumTheme == 4) ApplySpectrumTheme();
                }
            }
        }

        async void LoadLyricsForSong(string query, bool forceRefresh) {
            if (fetchingLyrics || string.IsNullOrWhiteSpace(query)) return;
            fetchingLyrics = true;
            currentQuery = query;
            lblCoverTitle.Text = query;
            lblCoverArtist.Text = "正在加载专辑封面与歌词...";
            try {
                var doc = await lyricsService.FetchAsync(query, forceRefresh);
                if (doc != null && doc.Lines.Count > 0) {
                    ApplyLoadedLyricsDocument(doc);
                } else {
                    lblCoverArtist.Text = "未找到歌词，可点「换歌词」搜索";
                }
            } catch {
                lblCoverArtist.Text = "歌词加载失败";
            } finally {
                fetchingLyrics = false;
            }
        }

        static string FormatTime(int totalSec) {
            if (totalSec < 0) totalSec = 0;
            return string.Format("{0:D2}:{1:D2}", totalSec / 60, totalSec % 60);
        }

        // =====================================================================
        // 3. Clean 4K-Scaled Modal Dialogs (Settings, Multi-Candidate Lyrics, Device Switcher)
        // =====================================================================
        double GetDialogScale() {
            double s = (uiScale != null) ? uiScale.ScaleX : 1.0;
            return Math.Max(1.0, Math.Min(1.6, s));
        }

        void ShowModalSafe(Window dlg) {
            dialogOpen = true;
            if (autoChromeHidden) SetAutoChromeHidden(false);
            try { dlg.ShowDialog(); }
            finally {
                dialogOpen = false;
                lastMouseMoveUtc = DateTime.UtcNow;
            }
        }

        void OpenSettingsDialog() {
            double ds = GetDialogScale();
            var dlg = new Window {
                Title = "声拍设置", Width = 500 * ds, Height = 385 * ds,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
                Background = FreezeBrush(255, 13, 21, 38), Foreground = Brushes.White,
                ResizeMode = ResizeMode.NoResize, FontFamily = FontFamily
            };
            var sp = new StackPanel { Margin = new Thickness(24), LayoutTransform = new ScaleTransform(ds, ds) };

            sp.Children.Add(new TextBlock { Text = "伴奏提前量 C (ms)", FontSize = 15, FontWeight = FontWeights.Bold });
            sp.Children.Add(new TextBlock { Text = "抵消时间码 + 电视回音壁总延迟（评分慢半拍则调大，抢拍则调小）", FontSize = 12, Foreground = BrMutedText, Margin = new Thickness(0, 2, 0, 8) });

            var tbC = new TextBox {
                Text = config.LeadMs.ToString("F0", CultureInfo.InvariantCulture), Width = 74, FontSize = 15, FontWeight = FontWeights.Bold,
                Foreground = Brushes.White, Background = FreezeBrush(255, 30, 41, 59),
                BorderBrush = FreezeBrush(255, 71, 85, 105), HorizontalContentAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(4, 5, 4, 5), Margin = new Thickness(6, 0, 6, 0)
            };
            Action<double> setC = (v) => {
                v = Math.Max(0, Math.Min(3000, v));
                config.LeadMs = v; config.Save(configPath); engine.SetLeadMs(v);
                tbC.Text = v.ToString("F0", CultureInfo.InvariantCulture);
            };
            tbC.KeyDown += (s, e) => { double p; if (e.Key == Key.Enter && double.TryParse(tbC.Text.Trim(), out p)) setC(p); };
            tbC.LostFocus += (s, e) => { double p; if (double.TryParse(tbC.Text.Trim(), out p)) setC(p); };

            var rowC = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 18) };
            rowC.Children.Add(MakeDockPillBtn("-20", Color.FromRgb(51, 65, 85), Color.FromRgb(71, 85, 105)));
            rowC.Children.Add(MakeDockPillBtn("-5", Color.FromRgb(51, 65, 85), Color.FromRgb(71, 85, 105)));
            rowC.Children.Add(tbC);
            rowC.Children.Add(MakeDockPillBtn("+5", Color.FromRgb(51, 65, 85), Color.FromRgb(71, 85, 105)));
            rowC.Children.Add(MakeDockPillBtn("+20", Color.FromRgb(51, 65, 85), Color.FromRgb(71, 85, 105)));
            ((Button)rowC.Children[0]).Click += (s, e) => setC(config.LeadMs - 20);
            ((Button)rowC.Children[1]).Click += (s, e) => setC(config.LeadMs - 5);
            ((Button)rowC.Children[3]).Click += (s, e) => setC(config.LeadMs + 5);
            ((Button)rowC.Children[4]).Click += (s, e) => setC(config.LeadMs + 20);
            sp.Children.Add(rowC);

            sp.Children.Add(new TextBlock { Text = "歌词画面提前量 V (ms)", FontSize = 15, FontWeight = FontWeights.Bold });
            sp.Children.Add(new TextBlock { Text = "抵消电视 HDMI 画面延迟，让大屏歌词略早于伴奏（实时生效并自动保存）", FontSize = 12, Foreground = BrMutedText, Margin = new Thickness(0, 2, 0, 8) });

            var tbV = new TextBox {
                Text = config.LyricOffsetMs.ToString("F0", CultureInfo.InvariantCulture), Width = 74, FontSize = 15, FontWeight = FontWeights.Bold,
                Foreground = Brushes.White, Background = FreezeBrush(255, 30, 41, 59),
                BorderBrush = FreezeBrush(255, 71, 85, 105), HorizontalContentAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(4, 5, 4, 5), Margin = new Thickness(6, 0, 6, 0)
            };
            Action<double> setV = (v) => {
                v = Math.Max(-5000, Math.Min(5000, v));
                config.LyricOffsetMs = v; config.Save(configPath);
                tbV.Text = v.ToString("F0", CultureInfo.InvariantCulture);
            };
            tbV.KeyDown += (s, e) => { double p; if (e.Key == Key.Enter && double.TryParse(tbV.Text.Trim(), out p)) setV(p); };
            tbV.LostFocus += (s, e) => { double p; if (double.TryParse(tbV.Text.Trim(), out p)) setV(p); };

            var rowV = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 16) };
            rowV.Children.Add(MakeDockPillBtn("-100", Color.FromRgb(51, 65, 85), Color.FromRgb(71, 85, 105)));
            rowV.Children.Add(MakeDockPillBtn("-20", Color.FromRgb(51, 65, 85), Color.FromRgb(71, 85, 105)));
            rowV.Children.Add(tbV);
            rowV.Children.Add(MakeDockPillBtn("+20", Color.FromRgb(51, 65, 85), Color.FromRgb(71, 85, 105)));
            rowV.Children.Add(MakeDockPillBtn("+100", Color.FromRgb(51, 65, 85), Color.FromRgb(71, 85, 105)));
            ((Button)rowV.Children[0]).Click += (s, e) => setV(config.LyricOffsetMs - 100);
            ((Button)rowV.Children[1]).Click += (s, e) => setV(config.LyricOffsetMs - 20);
            ((Button)rowV.Children[3]).Click += (s, e) => setV(config.LyricOffsetMs + 20);
            ((Button)rowV.Children[4]).Click += (s, e) => setV(config.LyricOffsetMs + 100);
            sp.Children.Add(rowV);

            // Auto-hide idle chrome switch
            var chkAutoHide = new CheckBox {
                Content = "鼠标静止 5 秒自动隐藏顶栏与底栏（晃动鼠标立即恢复）",
                IsChecked = config.AutoHideUi,
                Foreground = Brushes.White,
                FontSize = 13,
                Margin = new Thickness(0, 2, 0, 14)
            };
            chkAutoHide.Checked += (s, e) => { config.AutoHideUi = true; config.Save(configPath); };
            chkAutoHide.Unchecked += (s, e) => { config.AutoHideUi = false; config.Save(configPath); SetAutoChromeHidden(false); };
            sp.Children.Add(chkAutoHide);

            var snap = engine.GetSnapshot();
            sp.Children.Add(new TextBlock {
                Text = string.Format("状态: {0} | QQ领先: {1:+0.00;-0.00;0.00}s | 缓冲: {2:F2}s | 相关性: {3:F2}", snap.State, snap.QqLeadSec, snap.ActiveDelaySec, snap.Corr),
                FontSize = 12, Foreground = FreezeBrush(255, 100, 116, 139)
            });

            dlg.Content = sp;
            ShowModalSafe(dlg);
        }

        // Multi-candidate Lyrics Picker (QQ Music Official + NetEase Word-by-Word YRC in parallel!)
        void OpenLyricsSearchDialog() {
            double ds = GetDialogScale();
            var dlg = new Window {
                Title = "搜索 / 切换歌词版本", Width = 520 * ds, Height = 430 * ds,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
                Background = FreezeBrush(255, 13, 21, 38), Foreground = Brushes.White,
                ResizeMode = ResizeMode.NoResize, FontFamily = FontFamily
            };
            var sp = new StackPanel { Margin = new Thickness(22), LayoutTransform = new ScaleTransform(ds, ds) };
            sp.Children.Add(new TextBlock { Text = "输入「歌名 歌手」，选择最匹配的版本（支持逐字精确扫光）：", FontSize = 13.5, Margin = new Thickness(0, 0, 0, 10) });

            var searchBar = new Grid { Margin = new Thickness(0, 0, 0, 12) };
            searchBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            searchBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var tb = new TextBox {
                Text = currentQuery, FontSize = 14.5, Padding = new Thickness(8, 6, 8, 6),
                Background = FreezeBrush(255, 30, 41, 59), Foreground = Brushes.White,
                BorderBrush = FreezeBrush(255, 71, 85, 105), VerticalContentAlignment = VerticalAlignment.Center
            };
            var btnSearch = MakeDockPillBtn("搜索候选", Color.FromRgb(2, 132, 199), Color.FromRgb(14, 165, 233));
            btnSearch.Margin = new Thickness(10, 0, 0, 0);
            Grid.SetColumn(tb, 0); Grid.SetColumn(btnSearch, 1);
            searchBar.Children.Add(tb); searchBar.Children.Add(btnSearch);
            sp.Children.Add(searchBar);

            var listHost = new StackPanel();
            var scroller = new ScrollViewer { Height = 250, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = listHost, Margin = new Thickness(0, 0, 0, 8) };
            sp.Children.Add(scroller);

            var lblMsg = new TextBlock { Text = "点选任一候选即可立即替换当前歌词并写入缓存", FontSize = 11.5, Foreground = BrMutedText };
            sp.Children.Add(lblMsg);

            Action runSearch = null;
            runSearch = async () => {
                string q = tb.Text.Trim();
                if (string.IsNullOrWhiteSpace(q)) return;
                btnSearch.IsEnabled = false;
                listHost.Children.Clear();
                listHost.Children.Add(new TextBlock { Text = "正在并行搜索 QQ音乐 与 网易云逐字歌词...", FontSize = 13, Foreground = BrMutedText, Margin = new Thickness(4, 12, 4, 12) });
                try {
                    var cands = await lyricsService.SearchCandidatesAsync(q);
                    listHost.Children.Clear();
                    if (cands == null || cands.Count == 0) {
                        listHost.Children.Add(new TextBlock { Text = "未找到匹配结果，请换个关键词重试。", FontSize = 13, Foreground = BrYellowDot, Margin = new Thickness(4, 12, 4, 12) });
                    } else {
                        for (int i = 0; i < cands.Count; i++) {
                            var c = cands[i];
                            var card = new Grid { Width = 430 };
                            card.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                            card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                            var info = new StackPanel();
                            info.Children.Add(new TextBlock { Text = c.Title, FontSize = 14, FontWeight = FontWeights.Bold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis });
                            info.Children.Add(new TextBlock {
                                Text = (string.IsNullOrEmpty(c.Artist) ? "未知歌手" : c.Artist) + "  ·  " + FormatTime((int)c.DurationSec),
                                FontSize = 11.5, Foreground = BrMutedText, Margin = new Thickness(0, 2, 0, 0)
                            });

                            var badge = new Border {
                                Background = c.Provider == "NetEase" ? FreezeBrush(150, 14, 116, 144) : FreezeBrush(150, 21, 128, 61),
                                CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 3, 8, 3),
                                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0),
                                Child = new TextBlock { Text = c.Tag, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White }
                            };
                            Grid.SetColumn(info, 0); Grid.SetColumn(badge, 1);
                            card.Children.Add(info); card.Children.Add(badge);

                            var btnItem = new Button {
                                Content = card, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                                Margin = new Thickness(0, 0, 0, 7),
                                Style = CreateRoundedButtonStyle(Color.FromRgb(30, 41, 59), Color.FromRgb(51, 65, 85), Color.FromRgb(2, 132, 199), 11, new Thickness(12, 9, 12, 9))
                            };
                            var picked = c;
                            btnItem.Click += async (s, e) => {
                                btnItem.IsEnabled = false;
                                lblMsg.Text = "正在下载歌词与高清封面...";
                                lblMsg.Foreground = BrCyanText;
                                string cacheKey = string.IsNullOrWhiteSpace(currentQuery) ? q : currentQuery;
                                var doc = await lyricsService.FetchCandidateAsync(picked, cacheKey);
                                if (doc != null && doc.Lines.Count > 0) {
                                    ApplyLoadedLyricsDocument(doc);
                                    dlg.Close();
                                } else {
                                    btnItem.IsEnabled = true;
                                    lblMsg.Text = "该版本暂无歌词，请点选其他候选。";
                                    lblMsg.Foreground = BrYellowDot;
                                }
                            };
                            listHost.Children.Add(btnItem);
                        }
                    }
                } catch {
                    listHost.Children.Clear();
                    listHost.Children.Add(new TextBlock { Text = "搜索超时，请重试。", FontSize = 13, Foreground = BrYellowDot });
                } finally {
                    btnSearch.IsEnabled = true;
                }
            };

            btnSearch.Click += (s, e) => runSearch();
            tb.KeyDown += (s, e) => { if (e.Key == Key.Enter) runSearch(); };
            dlg.Content = sp;
            dlg.Loaded += (s, e) => { if (!string.IsNullOrWhiteSpace(tb.Text)) runSearch(); };
            ShowModalSafe(dlg);
        }

        void OpenDeviceSwitchDialog() {
            double ds = GetDialogScale();
            var dlg = new Window {
                Title = "切换连接设备", Width = 470 * ds, Height = 360 * ds,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
                Background = FreezeBrush(255, 13, 21, 38), Foreground = Brushes.White,
                ResizeMode = ResizeMode.NoResize, FontFamily = FontFamily
            };
            var rootSp = new StackPanel { Margin = new Thickness(22), LayoutTransform = new ScaleTransform(ds, ds) };

            var headerGrid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var lblSub = new TextBlock {
                Text = "选择要接收全民K歌时间码的设备：", FontSize = 14, FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            var btnRefresh = MakeDockPillBtn("🔄 刷新", Color.FromRgb(51, 65, 85), Color.FromRgb(71, 85, 105));
            Grid.SetColumn(lblSub, 0); Grid.SetColumn(btnRefresh, 1);
            headerGrid.Children.Add(lblSub); headerGrid.Children.Add(btnRefresh);
            rootSp.Children.Add(headerGrid);

            var listHost = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            var scroller = new ScrollViewer { Height = 195, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = listHost };
            rootSp.Children.Add(scroller);

            var lblStatus = new TextBlock {
                Text = "提示：请确保目标手机/平板已开启「无线调试」且与电脑在同一 Wi-Fi",
                FontSize = 11.5, Foreground = BrMutedText, TextWrapping = TextWrapping.Wrap
            };
            rootSp.Children.Add(lblStatus);

            Action loadDevices = null;
            loadDevices = () => {
                listHost.Children.Clear();
                listHost.Children.Add(new TextBlock {
                    Text = "正在扫描局域网 / USB 设备...", FontSize = 13,
                    Foreground = BrMutedText, Margin = new Thickness(4, 12, 4, 12)
                });
                btnRefresh.IsEnabled = false;

                Task.Run(() => scrcpy.ListOnlineDevices()).ContinueWith(t => {
                    Dispatcher.BeginInvoke(new Action(() => {
                        btnRefresh.IsEnabled = true;
                        listHost.Children.Clear();
                        var devs = t.IsFaulted ? null : t.Result;
                        if (devs == null || devs.Count == 0) {
                            listHost.Children.Add(new TextBlock {
                                Text = "未发现已在线的设备，请确认设备已开启「无线调试」后点刷新。",
                                FontSize = 13, Foreground = BrYellowDot,
                                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 14, 4, 14)
                            });
                            return;
                        }
                        foreach (var dev in devs) {
                            bool isCurrent = string.Equals(dev.Serial, scrcpy.ConnectedSerial, StringComparison.OrdinalIgnoreCase) && scrcpy.IsRunning();
                            var cardStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left };
                            var titleLine = new StackPanel { Orientation = Orientation.Horizontal };
                            titleLine.Children.Add(new TextBlock {
                                Text = (dev.IsWifi ? "📶 " : "🔌 ") + dev.DisplayName,
                                FontSize = 14, FontWeight = FontWeights.Bold, Foreground = Brushes.White
                            });
                            if (isCurrent) {
                                titleLine.Children.Add(new TextBlock {
                                    Text = "  ● 当前使用", FontSize = 12, FontWeight = FontWeights.SemiBold,
                                    Foreground = BrGreenDot, VerticalAlignment = VerticalAlignment.Center
                                });
                            }
                            cardStack.Children.Add(titleLine);
                            cardStack.Children.Add(new TextBlock {
                                Text = dev.Serial, FontSize = 11, Foreground = BrMutedText,
                                Margin = new Thickness(0, 3, 0, 0)
                            });

                            var btnDev = new Button {
                                Content = cardStack, HorizontalContentAlignment = HorizontalAlignment.Left,
                                Margin = new Thickness(0, 0, 0, 8),
                                Style = CreateRoundedButtonStyle(
                                    isCurrent ? Color.FromArgb(145, 21, 128, 61) : Color.FromRgb(30, 41, 59),
                                    isCurrent ? Color.FromArgb(185, 22, 163, 74) : Color.FromRgb(51, 65, 85),
                                    Color.FromRgb(2, 132, 199),
                                    12, new Thickness(14, 10, 14, 10))
                            };
                            var targetDev = dev;
                            btnDev.Click += (s, e) => {
                                btnDev.IsEnabled = false;
                                lblStatus.Text = "正在切换到 " + targetDev.DisplayName + " ...";
                                lblStatus.Foreground = BrCyanText;
                                Task.Run(() => {
                                    string msg;
                                    bool ok = scrcpy.StartScrcpy(targetDev.Serial, false, out msg);
                                    return Tuple.Create(ok, msg);
                                }).ContinueWith(st => {
                                    Dispatcher.BeginInvoke(new Action(() => {
                                        if (!st.IsFaulted && st.Result.Item1) {
                                            config.LastAddress = targetDev.Serial;
                                            config.Save(configPath);
                                            engine.SetScrcpyPid(scrcpy.ScrcpyPid);
                                            engine.ForceResync();
                                            string label = string.IsNullOrWhiteSpace(scrcpy.ConnectedModel) ? targetDev.DisplayName : scrcpy.ConnectedModel;
                                            lblPhoneDot.Text = "● " + label;
                                            lblPhoneDot.Foreground = BrGreenDot;
                                            dlg.Close();
                                        } else {
                                            btnDev.IsEnabled = true;
                                            lblStatus.Text = "切换失败：" + (st.IsFaulted ? "未知错误" : st.Result.Item2);
                                            lblStatus.Foreground = FreezeBrush(255, 248, 113, 113);
                                        }
                                    }));
                                });
                            };
                            listHost.Children.Add(btnDev);
                        }
                    }));
                });
            };

            btnRefresh.Click += (s, e) => loadDevices();
            dlg.Content = rootSp;
            dlg.Loaded += (s, e) => loadDevices();
            ShowModalSafe(dlg);
        }
    }
}

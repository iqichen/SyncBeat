using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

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

    public class MainWindow : Window {
        readonly string baseDir;
        readonly string configPath;
        readonly SyncBeatConfig config;
        readonly AudioSyncEngine engine;
        readonly LyricsService lyricsService;
        readonly ScrcpyManager scrcpy;

        // Ambient Background & Album Art + Responsive 4K Scale
        Grid outerGrid;
        ScaleTransform uiScale;
        Image imgAmbientBg;
        ImageBrush coverArtBrush;
        BitmapImage defaultLogoImg;
        TextBlock lblCoverTitle, lblCoverArtist;

        // 144-Bar High-Density Full-Width Live Audio Spectrum Visualizer (3x density!)
        const int SPEC_COUNT = 144;
        readonly Rectangle[] specBars = new Rectangle[SPEC_COUNT];
        readonly float[] specBuf = new float[SPEC_COUNT];

        // Top bar elements
        Border topBar, statusPill, phonePill;
        StackPanel leftStack, rightStack, progWrap;
        TextBlock lblPhoneDot, lblStatusText;
        Button btnFullscreen, btnImmersive;

        // 6-Line Apple Music Style Lyrics Stage
        TextBlock lblCountdown, lblPrev2, lblPrev1, lblCurrLine, lblNext1, lblNext2, lblNext3, lblNext4;
        TextBlock lblTimeLeft, lblTimeRight;
        ProgressBar barSongProgress;
        GradientStop sweepStopA, sweepStopB;

        // Bottom floating dock
        Border bottomDock;
        Button btnPhoneMonitor, btnSpectrum;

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

        // State
        LyricsDocument currentLyrics;
        string lastDetectedTitle = "";
        string currentQuery = "";
        bool isFullscreen = true;
        bool immersiveMode = false;
        bool fetchingLyrics = false;
        volatile bool appClosing = false;
        DateTime lastTitleCheck = DateTime.MinValue;
        int lastRenderedLineIdx = -999;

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

            Loaded += OnLoaded;
            Closed += OnWindowClosed;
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
            style.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(normalBg)));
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
            tHover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(hoverBg), "bd"));
            tpl.Triggers.Add(tHover);

            var tPress = new Trigger { Property = System.Windows.Controls.Primitives.ButtonBase.IsPressedProperty, Value = true };
            tPress.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(pressBg), "bd"));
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
        // 1. Apple Music TV 4K Responsive Layout (Auto-scales cleanly for 1080p / 2K / 4K TV)
        // =====================================================================
        void UpdateResponsiveScale() {
            if (outerGrid == null || uiScale == null) return;
            double w = outerGrid.ActualWidth;
            double h = outerGrid.ActualHeight;
            if (w < 100 || h < 100) return;
            // Design baseline: 1280x720 living-room TV canvas -> scales 1.5x on 1920x1080 DIP (4K@200%), 2.0x on 2560x1440 (4K@150%), 3.0x on 3840x2160 (4K@100%)
            double s = Math.Min(w / 1280.0, h / 720.0);
            s = Math.Max(0.75, Math.Min(3.5, s));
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
            Background = new SolidColorBrush(Color.FromRgb(6, 10, 20));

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

            // Deep cinema dark scrim over blurred cover for crisp 4K readability
            var scrim = new Border {
                Background = new RadialGradientBrush(Color.FromArgb(130, 10, 16, 32), Color.FromArgb(232, 4, 7, 15)) {
                    GradientOrigin = new Point(0.30, 0.45),
                    Center = new Point(0.42, 0.50),
                    RadiusX = 0.85,
                    RadiusY = 0.85
                }
            };
            outerGrid.Children.Add(scrim);

            // --- LAYER 1: Responsive 4K-Scaled Foreground Grid (1280x720 TV Design Canvas) ---
            uiScale = new ScaleTransform(1.0, 1.0);
            var root = new Grid { LayoutTransform = uiScale };
            TextOptions.SetTextFormattingMode(root, TextFormattingMode.Ideal);
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Row 0: Minimal top bar
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Row 1: Album + Lyrics stage
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Row 2: Full-width live audio spectrum
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Row 3: Progress + Floating dock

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
                Foreground = new SolidColorBrush(Color.FromArgb(238, 255, 255, 255)),
                VerticalAlignment = VerticalAlignment.Center
            });
            lblPhoneDot = new TextBlock { Text = "⏳ 连接手机...", FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(253, 224, 71)) };
            phonePill = new Border {
                Child = lblPhoneDot,
                Background = new SolidColorBrush(Color.FromArgb(35, 255, 255, 255)),
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(10, 3, 10, 3),
                Margin = new Thickness(14, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            leftStack.Children.Add(phonePill);
            Grid.SetColumn(leftStack, 0);
            topGrid.Children.Add(leftStack);

            lblStatusText = new TextBlock { Text = "○ 等待播放", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)) };
            statusPill = new Border {
                Child = lblStatusText,
                Background = new SolidColorBrush(Color.FromArgb(135, 30, 41, 59)),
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
                Content = "沉浸", ToolTip = "沉浸模式（隐藏界面控件，纯享 4K 专辑氛围与歌词）",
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

            // --- CENTER SPLIT STAGE: Left (Auto-width Album Cover) | Right (1* Equidistant Centered 6-Line Lyrics + Spectrum) ---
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
                BorderBrush = new SolidColorBrush(Color.FromArgb(72, 255, 255, 255)),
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
                Foreground = new SolidColorBrush(Color.FromArgb(195, 203, 213, 225)),
                TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 320, Margin = new Thickness(0, 0, 0, 0)
            };
            albumCol.Children.Add(lblCoverTitle);
            albumCol.Children.Add(lblCoverArtist);

            Grid.SetColumn(albumCol, 0);
            splitStage.Children.Add(albumCol);

            // RIGHT COLUMN: Equidistant between Album Cover and Right Screen Edge
            var rightStage = new Grid { Margin = new Thickness(32, 0, 32, 0) };

            var lyrCol = new StackPanel {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                MaxWidth = 660
            };

            lblCountdown = new TextBlock {
                Text = "", FontSize = 22, FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36)),
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 0, 0, 16), Visibility = Visibility.Collapsed
            };
            lyrCol.Children.Add(lblCountdown);

            lblPrev2 = MakeLyricText(20, 55, 18);
            lblPrev1 = MakeLyricText(28, 130, 26);

            sweepStopA = new GradientStop(Color.FromRgb(56, 239, 255), 0.0);
            sweepStopB = new GradientStop(Color.FromRgb(248, 250, 252), 0.02);
            var sweepBrush = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
            sweepBrush.GradientStops.Add(new GradientStop(Color.FromRgb(56, 239, 255), 0.0));
            sweepBrush.GradientStops.Add(sweepStopA);
            sweepBrush.GradientStops.Add(sweepStopB);
            sweepBrush.GradientStops.Add(new GradientStop(Color.FromRgb(248, 250, 252), 1.0));

            lblCurrLine = new TextBlock {
                Text = "先在 QQ音乐 点播歌曲（早 3~5 秒）",
                FontSize = 48, FontWeight = FontWeights.Bold, Foreground = sweepBrush,
                TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
                LineHeight = 60,
                Margin = new Thickness(0, 0, 0, 30),
                Effect = new DropShadowEffect { Color = Color.FromRgb(14, 165, 233), BlurRadius = 24, ShadowDepth = 0, Opacity = 0.56 }
            };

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

            // --- FULL-WIDTH 144-BAR HIGH-DENSITY LIVE AUDIO SPECTRUM (3x density!) ---
            var specGrid = new System.Windows.Controls.Primitives.UniformGrid {
                Rows = 1, Columns = SPEC_COUNT, Height = 52,
                Margin = new Thickness(32, 0, 32, 8)
            };
            for (int i = 0; i < SPEC_COUNT; i++) {
                double t = i / (double)(SPEC_COUNT - 1);
                byte cr = (byte)(56 + (251 - 56) * t);
                byte cg = (byte)(189 + (191 - 189) * t);
                byte cb = (byte)(248 + (36 - 248) * t);
                var bar = new Rectangle {
                    Width = 4.5, Height = 4, RadiusX = 2.25, RadiusY = 2.25,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Fill = new SolidColorBrush(Color.FromArgb(225, cr, cg, cb))
                };
                specBars[i] = bar;
                specGrid.Children.Add(bar);
            }
            Grid.SetRow(specGrid, 2);
            root.Children.Add(specGrid);

            // --- BOTTOM AREA: Clean Progress Bar + Floating Frosted Pill Dock (50% compact sleek bar) ---
            var bottomArea = new StackPanel { LayoutTransform = new ScaleTransform(0.5, 0.5) };

            progWrap = new StackPanel { Margin = new Thickness(52, 0, 52, 10) };
            var timeGrid = new Grid();
            timeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            timeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            timeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            lblTimeLeft = new TextBlock { Text = "00:00", FontSize = 13, Foreground = new SolidColorBrush(Color.FromArgb(190, 226, 232, 240)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            barSongProgress = new ProgressBar {
                Height = 4, Minimum = 0, Maximum = 100, Value = 0, VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)),
                Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                BorderThickness = new Thickness(0)
            };
            lblTimeRight = new TextBlock { Text = "00:00", FontSize = 13, Foreground = new SolidColorBrush(Color.FromArgb(190, 226, 232, 240)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            Grid.SetColumn(lblTimeLeft, 0); Grid.SetColumn(barSongProgress, 1); Grid.SetColumn(lblTimeRight, 2);
            timeGrid.Children.Add(lblTimeLeft); timeGrid.Children.Add(barSongProgress); timeGrid.Children.Add(lblTimeRight);

            progWrap.Children.Add(timeGrid);
            bottomArea.Children.Add(progWrap);

            // Floating Frosted Pill Dock (with ±0.1s fine-tune!)
            bottomDock = new Border {
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = new SolidColorBrush(Color.FromArgb(198, 13, 20, 36)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(58, 255, 255, 255)),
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

            // Segmented Lyric Nudge Capsule with ±0.1s, ±0.5s, ±2s!
            var nudgeCapsule = new Border {
                Background = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)),
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(4, 2, 4, 2),
                Margin = new Thickness(8, 0, 8, 0)
            };
            var nudgeStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            nudgeStack.Children.Add(MakeSegBtn("-2s", () => engine.NudgeSongTime(-2.0)));
            nudgeStack.Children.Add(MakeSegBtn("-0.5s", () => engine.NudgeSongTime(-0.5)));
            nudgeStack.Children.Add(MakeSegBtn("-0.1s", () => engine.NudgeSongTime(-0.1)));
            var btnResetZero = MakeSegBtn("0:00", () => engine.ResetSongClock());
            btnResetZero.ToolTip = "点击重置本首歌词进度到 0:00";
            btnResetZero.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            nudgeStack.Children.Add(btnResetZero);
            nudgeStack.Children.Add(MakeSegBtn("+0.1s", () => engine.NudgeSongTime(0.1)));
            nudgeStack.Children.Add(MakeSegBtn("+0.5s", () => engine.NudgeSongTime(0.5)));
            nudgeStack.Children.Add(MakeSegBtn("+2s", () => engine.NudgeSongTime(2.0)));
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

        static Color SamplePalette(Color[] stops, double t) {
            if (stops == null || stops.Length == 0) return Color.FromRgb(56, 189, 248);
            if (stops.Length == 1) return stops[0];
            double scaled = Math.Max(0.0, Math.Min(1.0, t)) * (stops.Length - 1);
            int idx = Math.Min(stops.Length - 2, (int)scaled);
            double f = scaled - idx;
            Color a = stops[idx], b = stops[idx + 1];
            return Color.FromArgb(230,
                (byte)(a.R + (b.R - a.R) * f),
                (byte)(a.G + (b.G - a.G) * f),
                (byte)(a.B + (b.B - a.B) * f));
        }

        void ApplySpectrumTheme() {
            int idx = Math.Max(0, Math.Min(SpectrumThemeNames.Length - 1, config.SpectrumTheme));
            Color[] stops = (idx == 4) ? dynamicAlbumPalette : SpectrumPalettes[idx];
            for (int i = 0; i < SPEC_COUNT; i++) {
                if (specBars[i] == null) continue;
                double t = i / (double)(SPEC_COUNT - 1);
                specBars[i].Fill = new SolidColorBrush(SamplePalette(stops, t));
            }
            if (btnSpectrum != null) {
                btnSpectrum.ToolTip = "声浪色系：" + SpectrumThemeNames[idx] + "（点击切换）";
            }
        }

        static Color BoostLuma(byte r, byte g, byte b) {
            double rf = r / 255.0, gf = g / 255.0, bf = b / 255.0;
            double max = Math.Max(rf, Math.Max(gf, bf));
            double min = Math.Min(rf, Math.Min(gf, bf));
            double avg = (rf + gf + bf) / 3.0;
            // Boost saturation slightly & lift dark album colors so they glow on dark TV background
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

                // Split image into 4 vertical quarters -> sample vibrant representative colors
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
                Foreground = new SolidColorBrush(Color.FromArgb(alpha, 236, 242, 250)),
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

        void ApplyImmersive(bool on) {
            immersiveMode = on;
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
        // 2. Startup, Background Auto-Connect & 60fps Render Loop
        // =====================================================================
        void OnLoaded(object sender, RoutedEventArgs e) {
            UpdateResponsiveScale();
            engine.Start();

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
                                Dispatcher.Invoke(new Action(() => {
                                    lblPhoneDot.Text = "● " + devLabel;
                                    lblPhoneDot.Foreground = new SolidColorBrush(Color.FromRgb(74, 222, 128));
                                }));
                            } else {
                                Dispatcher.Invoke(new Action(() => {
                                    lblPhoneDot.Text = "⏳ 等待设备";
                                    lblPhoneDot.Foreground = new SolidColorBrush(Color.FromRgb(253, 224, 71));
                                }));
                            }
                        } else if (!appClosing) {
                            Dispatcher.Invoke(new Action(() => {
                                lblPhoneDot.Text = "⏳ 等待设备";
                                lblPhoneDot.Foreground = new SolidColorBrush(Color.FromRgb(253, 224, 71));
                            }));
                        }
                    }
                    await Task.Delay(3000);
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

            // Update 144-Bar High-Density Full-Width 60fps Live Audio Spectrum Visualizer
            engine.GetLiveSpectrum(specBuf);
            for (int i = 0; i < SPEC_COUNT; i++) {
                specBars[i].Height = 4.0 + specBuf[i] * 48.0;
            }

            if (snap.State == "LOCKED") {
                lblStatusText.Text = "● 已锁相";
                statusPill.Background = new SolidColorBrush(Color.FromArgb(200, 21, 128, 61));
            } else if (snap.State == "PHONE_ON") {
                lblStatusText.Text = "♪ 手机试听中";
                statusPill.Background = new SolidColorBrush(Color.FromArgb(210, 2, 132, 199));
            } else if (snap.State == "SEARCHING" || snap.State == "LISTENING") {
                lblStatusText.Text = "◌ 对齐中...";
                statusPill.Background = new SolidColorBrush(Color.FromArgb(200, 180, 83, 9));
            } else if (snap.State == "QQ_BEHIND") {
                lblStatusText.Text = "! QQ音乐落后";
                statusPill.Background = new SolidColorBrush(Color.FromArgb(210, 185, 28, 28));
            } else {
                lblStatusText.Text = "○ 等待播放";
                statusPill.Background = new SolidColorBrush(Color.FromArgb(135, 30, 41, 59));
            }

            if (snap.ManualMode == 2) {
                btnPhoneMonitor.Content = "🎙 手机试听：开";
                btnPhoneMonitor.Background = new SolidColorBrush(Color.FromRgb(2, 132, 199));
            } else {
                btnPhoneMonitor.Content = "🎙 手机试听：关";
                btnPhoneMonitor.Background = new SolidColorBrush(Color.FromRgb(30, 58, 138));
            }

            // Fast 300ms song title polling so song changes reset lyric clock accurately!
            if ((DateTime.UtcNow - lastTitleCheck).TotalMilliseconds >= 300) {
                lastTitleCheck = DateTime.UtcNow;
                string detected = LyricsService.CleanSongQuery(AudioSyncEngine.DetectQqMusicTitle());
                if (!string.IsNullOrEmpty(detected) && detected != lastDetectedTitle) {
                    bool wasOtherSong = !string.IsNullOrEmpty(lastDetectedTitle);
                    lastDetectedTitle = detected;
                    if (wasOtherSong) engine.NotifySongChanged();
                    LoadLyricsForSong(detected, false);
                }
            }

            // 60fps 7-Line Lyrics rendering
            double displaySec = Math.Max(0.0, snap.SongTimeSec + config.LyricOffsetMs / 1000.0);
            double totalDur = (currentLyrics != null && currentLyrics.DurationSec > 1.0) ? currentLyrics.DurationSec : 0.0;
            double shownSec = (totalDur > 0) ? Math.Min(displaySec, totalDur) : displaySec;
            lblTimeLeft.Text = FormatTime(shownSec);
            lblTimeRight.Text = FormatTime(totalDur);
            barSongProgress.Value = (totalDur > 0) ? Math.Min(100.0, displaySec * 100.0 / totalDur) : 0.0;

            if (currentLyrics == null || currentLyrics.Lines.Count == 0) return;

            var lines = currentLyrics.Lines;
            int activeIdx = -1;
            for (int i = 0; i < lines.Count; i++) {
                if (displaySec >= lines[i].StartSec) activeIdx = i;
                else break;
            }

            if (activeIdx < 0 && lines.Count > 0) {
                double rem = lines[0].StartSec - displaySec;
                if (snap.IsPlayingAudio && rem > 0.05 && rem <= 4.0) {
                    int dots = Math.Min(3, Math.Max(1, (int)Math.Ceiling(rem)));
                    lblCountdown.Text = "前奏倒计时  " + new string('●', dots) + "  " + dots;
                    lblCountdown.Visibility = Visibility.Visible;
                } else lblCountdown.Visibility = Visibility.Collapsed;

                if (lastRenderedLineIdx != -1) {
                    lastRenderedLineIdx = -1;
                    SetLyricSlot(lblPrev2, "");
                    SetLyricSlot(lblPrev1, "");
                    lblCurrLine.Text = currentLyrics.Title;
                    SetLyricSlot(lblNext1, lines.Count > 0 ? lines[0].Text : "");
                    SetLyricSlot(lblNext2, lines.Count > 1 ? lines[1].Text : "");
                    SetLyricSlot(lblNext3, lines.Count > 2 ? lines[2].Text : "");
                    SetLyricSlot(lblNext4, lines.Count > 3 ? lines[3].Text : "");
                }
                sweepStopA.Offset = 0.0; sweepStopB.Offset = 0.02;
                return;
            }

            lblCountdown.Visibility = Visibility.Collapsed;
            if (activeIdx != lastRenderedLineIdx) {
                lastRenderedLineIdx = activeIdx;
                SetLyricSlot(lblPrev2, (activeIdx > 1) ? lines[activeIdx - 2].Text : "");
                SetLyricSlot(lblPrev1, (activeIdx > 0) ? lines[activeIdx - 1].Text : "");
                lblCurrLine.Text = lines[activeIdx].Text;
                SetLyricSlot(lblNext1, (activeIdx + 1 < lines.Count) ? lines[activeIdx + 1].Text : "");
                SetLyricSlot(lblNext2, (activeIdx + 2 < lines.Count) ? lines[activeIdx + 2].Text : "");
                SetLyricSlot(lblNext3, (activeIdx + 3 < lines.Count) ? lines[activeIdx + 3].Text : "");
                SetLyricSlot(lblNext4, (activeIdx + 4 < lines.Count) ? lines[activeIdx + 4].Text : "");
            }

            var cur = lines[activeIdx];
            double frac = 0.0;
            if (cur.Words != null && cur.Words.Count > 0 && cur.Text.Length > 0) {
                int charsDone = 0; double partial = 0.0;
                foreach (var w in cur.Words) {
                    if (displaySec >= w.EndSec) charsDone += w.Text.Length;
                    else if (displaySec > w.StartSec) { partial = ((displaySec - w.StartSec) / Math.Max(0.05, w.EndSec - w.StartSec)) * w.Text.Length; break; }
                    else break;
                }
                frac = Math.Max(0.0, Math.Min(1.0, (charsDone + partial) / cur.Text.Length));
            } else {
                double dur = Math.Max(0.4, Math.Min(8.0, cur.EndSec - cur.StartSec));
                frac = Math.Max(0.0, Math.Min(1.0, (displaySec - cur.StartSec) / dur));
            }
            sweepStopA.Offset = frac;
            sweepStopB.Offset = Math.Min(1.0, frac + 0.03);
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
                    currentLyrics = doc;
                    lastRenderedLineIdx = -999;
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
                } else {
                    lblCoverArtist.Text = "未找到歌词，可点「换歌词」搜索";
                }
            } catch {
                lblCoverArtist.Text = "歌词加载失败";
            } finally {
                fetchingLyrics = false;
            }
        }

        static string FormatTime(double sec) {
            if (sec < 0) sec = 0;
            int total = (int)sec;
            return string.Format("{0:D2}:{1:D2}", total / 60, total % 60);
        }

        // =====================================================================
        // 3. Clean Modal Dialogs (Settings C/V & Lyrics Search, 4K Scaled)
        // =====================================================================
        double GetDialogScale() {
            double s = (uiScale != null) ? uiScale.ScaleX : 1.0;
            return Math.Max(1.0, Math.Min(1.6, s));
        }

        void OpenSettingsDialog() {
            double ds = GetDialogScale();
            var dlg = new Window {
                Title = "声拍设置", Width = 490 * ds, Height = 335 * ds,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
                Background = new SolidColorBrush(Color.FromRgb(13, 21, 38)), Foreground = Brushes.White,
                ResizeMode = ResizeMode.NoResize, FontFamily = FontFamily
            };
            var sp = new StackPanel { Margin = new Thickness(24), LayoutTransform = new ScaleTransform(ds, ds) };

            sp.Children.Add(new TextBlock { Text = "伴奏提前量 C (ms)", FontSize = 15, FontWeight = FontWeights.Bold });
            sp.Children.Add(new TextBlock { Text = "抵消时间码 + 电视回音壁总延迟（评分慢半拍则调大，抢拍则调小）", FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)), Margin = new Thickness(0, 2, 0, 8) });

            var tbC = new TextBox {
                Text = config.LeadMs.ToString("F0", CultureInfo.InvariantCulture), Width = 74, FontSize = 15, FontWeight = FontWeights.Bold,
                Foreground = Brushes.White, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(71, 85, 105)), HorizontalContentAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(4, 5, 4, 5), Margin = new Thickness(6, 0, 6, 0)
            };
            Action<double> setC = (v) => {
                v = Math.Max(0, Math.Min(3000, v));
                config.LeadMs = v; config.Save(configPath); engine.SetLeadMs(v);
                tbC.Text = v.ToString("F0", CultureInfo.InvariantCulture);
            };
            tbC.KeyDown += (s, e) => { double p; if (e.Key == Key.Enter && double.TryParse(tbC.Text.Trim(), out p)) setC(p); };
            tbC.LostFocus += (s, e) => { double p; if (double.TryParse(tbC.Text.Trim(), out p)) setC(p); };

            var rowC = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 20) };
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
            sp.Children.Add(new TextBlock { Text = "抵消电视 HDMI 画面延迟，让大屏歌词略早于伴奏（实时生效并自动保存）", FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)), Margin = new Thickness(0, 2, 0, 8) });

            var tbV = new TextBox {
                Text = config.LyricOffsetMs.ToString("F0", CultureInfo.InvariantCulture), Width = 74, FontSize = 15, FontWeight = FontWeights.Bold,
                Foreground = Brushes.White, Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(71, 85, 105)), HorizontalContentAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(4, 5, 4, 5), Margin = new Thickness(6, 0, 6, 0)
            };
            Action<double> setV = (v) => {
                v = Math.Max(-5000, Math.Min(5000, v));
                config.LyricOffsetMs = v; config.Save(configPath);
                tbV.Text = v.ToString("F0", CultureInfo.InvariantCulture);
            };
            tbV.KeyDown += (s, e) => { double p; if (e.Key == Key.Enter && double.TryParse(tbV.Text.Trim(), out p)) setV(p); };
            tbV.LostFocus += (s, e) => { double p; if (double.TryParse(tbV.Text.Trim(), out p)) setV(p); };

            var rowV = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 18) };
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

            var snap = engine.GetSnapshot();
            sp.Children.Add(new TextBlock {
                Text = string.Format("状态: {0} | QQ领先: {1:+0.00;-0.00;0.00}s | 缓冲: {2:F2}s | 相关性: {3:F2}", snap.State, snap.QqLeadSec, snap.ActiveDelaySec, snap.Corr),
                FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139))
            });

            dlg.Content = sp;
            dlg.ShowDialog();
        }

        void OpenLyricsSearchDialog() {
            double ds = GetDialogScale();
            var dlg = new Window {
                Title = "搜索 / 切换歌词", Width = 450 * ds, Height = 205 * ds,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
                Background = new SolidColorBrush(Color.FromRgb(13, 21, 38)), Foreground = Brushes.White,
                ResizeMode = ResizeMode.NoResize, FontFamily = FontFamily
            };
            var sp = new StackPanel { Margin = new Thickness(22), LayoutTransform = new ScaleTransform(ds, ds) };
            sp.Children.Add(new TextBlock { Text = "输入「歌名 歌手」（例如：嘉宾 张远）：", FontSize = 14, Margin = new Thickness(0, 0, 0, 10) });
            var tb = new TextBox {
                Text = currentQuery, FontSize = 15, Padding = new Thickness(8, 6, 8, 6),
                Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(71, 85, 105))
            };
            sp.Children.Add(tb);
            var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            var btnOk = MakeDockPillBtn("搜索歌词", Color.FromRgb(2, 132, 199), Color.FromRgb(14, 165, 233));
            var btnCancel = MakeDockPillBtn("取消", Color.FromRgb(51, 65, 85), Color.FromRgb(71, 85, 105));
            Action doSearch = () => { string q = tb.Text.Trim(); dlg.Close(); if (!string.IsNullOrEmpty(q)) LoadLyricsForSong(q, true); };
            btnOk.Click += (s, e) => doSearch();
            btnCancel.Click += (s, e) => dlg.Close();
            tb.KeyDown += (s, e) => { if (e.Key == Key.Enter) doSearch(); };
            btnRow.Children.Add(btnOk); btnRow.Children.Add(btnCancel);
            sp.Children.Add(btnRow);
            dlg.Content = sp;
            dlg.ShowDialog();
        }

        void OpenDeviceSwitchDialog() {
            double ds = GetDialogScale();
            var dlg = new Window {
                Title = "切换连接设备", Width = 470 * ds, Height = 360 * ds,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
                Background = new SolidColorBrush(Color.FromRgb(13, 21, 38)), Foreground = Brushes.White,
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
                FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                TextWrapping = TextWrapping.Wrap
            };
            rootSp.Children.Add(lblStatus);

            Action loadDevices = null;
            loadDevices = () => {
                listHost.Children.Clear();
                listHost.Children.Add(new TextBlock {
                    Text = "正在扫描局域网 / USB 设备...", FontSize = 13,
                    Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)), Margin = new Thickness(4, 12, 4, 12)
                });
                btnRefresh.IsEnabled = false;

                Task.Run(() => scrcpy.ListOnlineDevices()).ContinueWith(t => {
                    Dispatcher.Invoke(new Action(() => {
                        btnRefresh.IsEnabled = true;
                        listHost.Children.Clear();
                        var devs = t.IsFaulted ? null : t.Result;
                        if (devs == null || devs.Count == 0) {
                            listHost.Children.Add(new TextBlock {
                                Text = "未发现已在线的设备，请确认设备已开启「无线调试」后点刷新。",
                                FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(253, 224, 71)),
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
                                    Foreground = new SolidColorBrush(Color.FromRgb(74, 222, 128)),
                                    VerticalAlignment = VerticalAlignment.Center
                                });
                            }
                            cardStack.Children.Add(titleLine);
                            cardStack.Children.Add(new TextBlock {
                                Text = dev.Serial, FontSize = 11,
                                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                                Margin = new Thickness(0, 3, 0, 0)
                            });

                            var btnDev = new Button {
                                Content = cardStack,
                                HorizontalContentAlignment = HorizontalAlignment.Left,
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
                                lblStatus.Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248));
                                Task.Run(() => {
                                    string msg;
                                    bool ok = scrcpy.StartScrcpy(targetDev.Serial, false, out msg);
                                    return Tuple.Create(ok, msg);
                                }).ContinueWith(st => {
                                    Dispatcher.Invoke(new Action(() => {
                                        if (!st.IsFaulted && st.Result.Item1) {
                                            config.LastAddress = targetDev.Serial;
                                            config.Save(configPath);
                                            engine.SetScrcpyPid(scrcpy.ScrcpyPid);
                                            engine.ForceResync();
                                            string label = string.IsNullOrWhiteSpace(scrcpy.ConnectedModel) ? targetDev.DisplayName : scrcpy.ConnectedModel;
                                            lblPhoneDot.Text = "● " + label;
                                            lblPhoneDot.Foreground = new SolidColorBrush(Color.FromRgb(74, 222, 128));
                                            dlg.Close();
                                        } else {
                                            btnDev.IsEnabled = true;
                                            lblStatus.Text = "切换失败：" + (st.IsFaulted ? "未知错误" : st.Result.Item2);
                                            lblStatus.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));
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
            dlg.ShowDialog();
        }
    }
}

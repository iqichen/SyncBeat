using System;
using System.Collections.Generic;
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
using System.Windows.Threading;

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

        // UI Controls
        TextBlock lblSongTitle, lblLyricSource, lblStatusBadge, lblPhoneStatus, lblAlert, lblTime, lblCountdown;
        Border badgeBorder, routingBanner;
        TextBlock lblRoutingWarn;
        ProgressBar barPhone, barQq, barSongProgress;

        // Lyrics display elements
        TextBlock lblPrevLine, lblNext1, lblNext2, lblNext3;
        TextBlock lblCurrLine;
        GradientStop sweepStopA, sweepStopB;

        // Interactive Controls
        Button btnPhoneMonitor, btnMirrorVideo, btnQqDirect, btnFullscreen, btnToggleDock;
        TextBox txtLeadMs, txtLyricOffsetMs;
        Border bottomDock;

        // State
        LyricsDocument currentLyrics;
        string lastDetectedTitle = "";
        string currentQuery = "";
        bool isFullscreen = true;
        bool dockPinned = true;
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

        // =====================================================================
        // 1. Cinema-Dark 4K WPF UI Construction (100% Mouse/Numeric Controls)
        // =====================================================================
        void BuildUi() {
            Title = "声拍 SyncBeat";
            var appLogo = LoadEmbeddedLogo();
            if (appLogo != null) Icon = appLogo;
            Width = 1360;
            Height = 820;
            MinWidth = 960;
            MinHeight = 620;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = new FontFamily("Microsoft YaHei UI");
            Foreground = Brushes.White;
            Background = new RadialGradientBrush(Color.FromRgb(18, 30, 56), Color.FromRgb(6, 10, 20)) {
                GradientOrigin = new Point(0.5, 0.35),
                Center = new Point(0.5, 0.45),
                RadiusX = 0.85,
                RadiusY = 0.85
            };

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Top bar
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Optional routing warning
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Lyrics stage
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Bottom control dock

            // --- TOP STATUS BAR ---
            var topBar = new Border {
                Background = new SolidColorBrush(Color.FromArgb(165, 11, 18, 34)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(45, 148, 163, 184)),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(22, 10, 20, 10)
            };
            topBar.MouseLeftButtonDown += (s, e) => { if (!isFullscreen && e.LeftButton == MouseButtonState.Pressed) { try { DragMove(); } catch {} } };

            var topGrid = new Grid();
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // Left: Brand Logo + Song title + source + phone status
            var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (appLogo != null) {
                titleStack.Children.Add(new Image { Source = appLogo, Width = 28, Height = 28, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });
            }
            titleStack.Children.Add(new TextBlock {
                Text = "声拍",
                FontSize = 18,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            lblSongTitle = new TextBlock { Text = "等待 QQ音乐 播放歌曲...", FontSize = 19, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
            lblLyricSource = new TextBlock { Text = "", FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)), Margin = new Thickness(12, 2, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            lblPhoneStatus = new TextBlock { Text = " | 正在连接手机...", FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(125, 211, 252)), Margin = new Thickness(10, 2, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            titleStack.Children.Add(lblSongTitle);
            titleStack.Children.Add(lblLyricSource);
            titleStack.Children.Add(lblPhoneStatus);
            Grid.SetColumn(titleStack, 0);
            topGrid.Children.Add(titleStack);

            // Center: Status Pill + Level Meters
            var midStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 16, 0) };
            lblStatusBadge = new TextBlock { Text = "○ 等待播放", FontSize = 14, FontWeight = FontWeights.Bold, Foreground = Brushes.White };
            badgeBorder = new Border {
                Child = lblStatusBadge,
                Background = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(14, 5, 14, 5),
                Margin = new Thickness(0, 0, 14, 0)
            };
            midStack.Children.Add(badgeBorder);
            midStack.Children.Add(MakeMeter("手机", out barPhone, Color.FromRgb(56, 189, 248)));
            midStack.Children.Add(MakeMeter("QQ", out barQq, Color.FromRgb(52, 211, 153)));
            Grid.SetColumn(midStack, 1);
            topGrid.Children.Add(midStack);

            // Right: Window controls (100% clickable!)
            var winStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            btnToggleDock = MakeSmallBtn("隐藏控制栏", Color.FromRgb(30, 41, 59));
            btnToggleDock.Click += (s, e) => {
                dockPinned = !dockPinned;
                bottomDock.Visibility = dockPinned ? Visibility.Visible : Visibility.Collapsed;
                btnToggleDock.Content = dockPinned ? "隐藏控制栏" : "显示控制栏";
            };
            btnFullscreen = MakeSmallBtn("窗口化", Color.FromRgb(30, 41, 59));
            btnFullscreen.Click += (s, e) => ApplyFullscreen(!isFullscreen);
            var btnMin = MakeSmallBtn("最小化", Color.FromRgb(30, 41, 59));
            btnMin.Click += (s, e) => WindowState = WindowState.Minimized;
            var btnClose = MakeSmallBtn("✕ 退出", Color.FromRgb(153, 27, 27));
            btnClose.Click += (s, e) => Close();
            winStack.Children.Add(btnToggleDock);
            winStack.Children.Add(btnFullscreen);
            winStack.Children.Add(btnMin);
            winStack.Children.Add(btnClose);
            Grid.SetColumn(winStack, 2);
            topGrid.Children.Add(winStack);

            topBar.Child = topGrid;
            Grid.SetRow(topBar, 0);
            root.Children.Add(topBar);

            // --- OPTIONAL ROUTING WARNING BANNER ---
            routingBanner = new Border {
                Background = new SolidColorBrush(Color.FromArgb(200, 120, 53, 15)),
                Padding = new Thickness(24, 8, 24, 8),
                Visibility = Visibility.Collapsed
            };
            var warnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            lblRoutingWarn = new TextBlock { Text = "", FontSize = 14, Foreground = new SolidColorBrush(Color.FromRgb(254, 243, 199)), VerticalAlignment = VerticalAlignment.Center };
            var btnFixVol = MakeSmallBtn("打开音量合成器", Color.FromRgb(217, 119, 6));
            btnFixVol.Margin = new Thickness(12, 0, 0, 0);
            btnFixVol.Click += (s, e) => OpenVolumeMixer();
            var btnDismissWarn = MakeSmallBtn("知道了", Color.FromRgb(71, 85, 105));
            btnDismissWarn.Click += (s, e) => routingBanner.Visibility = Visibility.Collapsed;
            warnPanel.Children.Add(lblRoutingWarn);
            warnPanel.Children.Add(btnFixVol);
            warnPanel.Children.Add(btnDismissWarn);
            routingBanner.Child = warnPanel;
            Grid.SetRow(routingBanner, 1);
            root.Children.Add(routingBanner);

            // --- CENTER 4K 60FPS LYRICS STAGE ---
            var stage = new Grid { Margin = new Thickness(48, 20, 48, 16) };
            stage.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            stage.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var lyrStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };

            lblCountdown = new TextBlock {
                Text = "",
                FontSize = 24,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36)),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 18),
                Visibility = Visibility.Collapsed
            };
            lyrStack.Children.Add(lblCountdown);

            lblPrevLine = new TextBlock {
                Text = "",
                FontSize = 28,
                Foreground = new SolidColorBrush(Color.FromArgb(115, 226, 232, 240)),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 26)
            };
            lyrStack.Children.Add(lblPrevLine);

            // Current Line with real 60fps left-to-right KTV sweep gradient!
            sweepStopA = new GradientStop(Color.FromRgb(56, 239, 255), 0.0);
            sweepStopB = new GradientStop(Color.FromRgb(248, 250, 252), 0.02);
            var sweepBrush = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
            sweepBrush.GradientStops.Add(new GradientStop(Color.FromRgb(56, 239, 255), 0.0));
            sweepBrush.GradientStops.Add(sweepStopA);
            sweepBrush.GradientStops.Add(sweepStopB);
            sweepBrush.GradientStops.Add(new GradientStop(Color.FromRgb(248, 250, 252), 1.0));

            lblCurrLine = new TextBlock {
                Text = "先在 QQ音乐 点播歌曲（早 3~5 秒），再点手机全民K歌开始",
                FontSize = 48,
                FontWeight = FontWeights.Bold,
                Foreground = sweepBrush,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 30),
                Effect = new DropShadowEffect { Color = Color.FromRgb(14, 165, 233), BlurRadius = 22, ShadowDepth = 0, Opacity = 0.55 }
            };
            lyrStack.Children.Add(lblCurrLine);

            lblNext1 = new TextBlock {
                Text = "自动锁相后，4K 零延迟大屏歌词与回音壁伴奏同步启动",
                FontSize = 31,
                Foreground = new SolidColorBrush(Color.FromArgb(200, 226, 232, 240)),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 18)
            };
            lblNext2 = new TextBlock {
                Text = "",
                FontSize = 25,
                Foreground = new SolidColorBrush(Color.FromArgb(135, 203, 213, 225)),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 14)
            };
            lblNext3 = new TextBlock {
                Text = "",
                FontSize = 21,
                Foreground = new SolidColorBrush(Color.FromArgb(85, 148, 163, 184)),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };
            lyrStack.Children.Add(lblNext1);
            lyrStack.Children.Add(lblNext2);
            lyrStack.Children.Add(lblNext3);

            Grid.SetRow(lyrStack, 0);
            stage.Children.Add(lyrStack);

            // Progress & Alert footer inside stage
            var progPanel = new StackPanel { Margin = new Thickness(40, 10, 40, 0) };
            var progRow = new Grid();
            progRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            progRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            lblAlert = new TextBlock { Text = "引擎初始化中...", FontSize = 14, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)) };
            lblTime = new TextBlock { Text = "00:00 / 00:00", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)) };
            Grid.SetColumn(lblAlert, 0); Grid.SetColumn(lblTime, 1);
            progRow.Children.Add(lblAlert); progRow.Children.Add(lblTime);
            barSongProgress = new ProgressBar {
                Height = 5, Minimum = 0, Maximum = 100, Value = 0,
                Margin = new Thickness(0, 8, 0, 0),
                Background = new SolidColorBrush(Color.FromArgb(60, 148, 163, 184)),
                Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                BorderThickness = new Thickness(0)
            };
            progPanel.Children.Add(progRow);
            progPanel.Children.Add(barSongProgress);
            Grid.SetRow(progPanel, 1);
            stage.Children.Add(progPanel);

            Grid.SetRow(stage, 2);
            root.Children.Add(stage);

            // --- BOTTOM CONTROL DOCK (100% Click Buttons + Numeric Inputs!) ---
            bottomDock = new Border {
                Background = new SolidColorBrush(Color.FromArgb(215, 13, 21, 38)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(55, 148, 163, 184)),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(16, 10, 16, 12)
            };
            var dockStack = new StackPanel();

            // Row 1: Action Buttons
            var row1 = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 10) };

            btnPhoneMonitor = MakeActionBtn("🎙 手机试听：关", Color.FromRgb(30, 58, 138));
            btnPhoneMonitor.Click += (s, e) => engine.TogglePhoneMonitor();

            var btnResync = MakeActionBtn("🔄 重新锁相", Color.FromRgb(30, 41, 59));
            btnResync.Click += (s, e) => engine.ForceResync();

            var btnSearchLyr = MakeActionBtn("🔍 搜/换歌词", Color.FromRgb(30, 41, 59));
            btnSearchLyr.Click += (s, e) => OpenLyricsSearchDialog();

            btnMirrorVideo = MakeActionBtn(config.MirrorVideo ? "📺 投屏画面：开" : "📺 投屏画面：关", Color.FromRgb(30, 41, 59));
            btnMirrorVideo.Click += (s, e) => ToggleMirrorVideoMode();

            btnQqDirect = MakeActionBtn("🎵 直通QQ：关", Color.FromRgb(30, 41, 59));
            btnQqDirect.Click += (s, e) => engine.ToggleQqDirect();

            var btnVolMixer = MakeActionBtn("🔊 音量合成器", Color.FromRgb(30, 41, 59));
            btnVolMixer.Click += (s, e) => OpenVolumeMixer();

            row1.Children.Add(btnPhoneMonitor);
            row1.Children.Add(btnResync);
            row1.Children.Add(btnSearchLyr);
            row1.Children.Add(btnMirrorVideo);
            row1.Children.Add(btnQqDirect);
            row1.Children.Add(btnVolMixer);
            dockStack.Children.Add(row1);

            // Row 2: Direct Numeric Tuning Controls (伴奏提前 C | 歌词提前 V | 本首进度校准)
            var row2 = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };

            // Group A: 伴奏提前 C (ms)
            var grpC = MakeControlGroup("伴奏提前 C (ms)");
            grpC.Children.Add(MakeStepBtn("-20", () => AdjustLeadMs(-20)));
            grpC.Children.Add(MakeStepBtn("-5", () => AdjustLeadMs(-5)));
            txtLeadMs = MakeNumBox(config.LeadMs.ToString("F0", CultureInfo.InvariantCulture));
            txtLeadMs.KeyDown += (s, e) => { if (e.Key == Key.Enter) ApplyLeadFromBox(); };
            grpC.Children.Add(txtLeadMs);
            grpC.Children.Add(MakeStepBtn("应用", ApplyLeadFromBox, Color.FromRgb(2, 132, 199)));
            grpC.Children.Add(MakeStepBtn("+5", () => AdjustLeadMs(5)));
            grpC.Children.Add(MakeStepBtn("+20", () => AdjustLeadMs(20)));
            row2.Children.Add(WrapGroup(grpC));

            // Group B: 歌词提前 V (ms)
            var grpV = MakeControlGroup("歌词提前 V (ms)");
            grpV.Children.Add(MakeStepBtn("-100", () => AdjustLyricOffset(-100)));
            grpV.Children.Add(MakeStepBtn("-20", () => AdjustLyricOffset(-20)));
            txtLyricOffsetMs = MakeNumBox(config.LyricOffsetMs.ToString("F0", CultureInfo.InvariantCulture));
            txtLyricOffsetMs.KeyDown += (s, e) => { if (e.Key == Key.Enter) ApplyLyricOffsetFromBox(); };
            grpV.Children.Add(txtLyricOffsetMs);
            grpV.Children.Add(MakeStepBtn("应用", ApplyLyricOffsetFromBox, Color.FromRgb(2, 132, 199)));
            grpV.Children.Add(MakeStepBtn("+20", () => AdjustLyricOffset(20)));
            grpV.Children.Add(MakeStepBtn("+100", () => AdjustLyricOffset(100)));
            row2.Children.Add(WrapGroup(grpV));

            // Group C: 本首歌词进度校准
            var grpT = MakeControlGroup("本首进度微调");
            grpT.Children.Add(MakeStepBtn("-2s", () => engine.NudgeSongTime(-2.0)));
            grpT.Children.Add(MakeStepBtn("-0.5s", () => engine.NudgeSongTime(-0.5)));
            grpT.Children.Add(MakeStepBtn("0:00", () => engine.ResetSongClock(), Color.FromRgb(71, 85, 105)));
            grpT.Children.Add(MakeStepBtn("+0.5s", () => engine.NudgeSongTime(0.5)));
            grpT.Children.Add(MakeStepBtn("+2s", () => engine.NudgeSongTime(2.0)));
            row2.Children.Add(WrapGroup(grpT));

            dockStack.Children.Add(row2);
            bottomDock.Child = dockStack;
            Grid.SetRow(bottomDock, 3);
            root.Children.Add(bottomDock);

            Content = root;
        }

        StackPanel MakeMeter(string label, out ProgressBar bar, Color fill) {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            sp.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            bar = new ProgressBar {
                Width = 64, Height = 8, Minimum = 0, Maximum = 100, Value = 0,
                Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
                Foreground = new SolidColorBrush(fill),
                BorderThickness = new Thickness(0)
            };
            sp.Children.Add(bar);
            return sp;
        }

        Button MakeSmallBtn(string text, Color bg) {
            return new Button {
                Content = text, FontSize = 13, Foreground = Brushes.White,
                Background = new SolidColorBrush(bg), BorderThickness = new Thickness(0),
                Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(6, 0, 0, 0),
                Cursor = Cursors.Hand
            };
        }

        Button MakeActionBtn(string text, Color bg) {
            return new Button {
                Content = text, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
                Background = new SolidColorBrush(bg), BorderBrush = new SolidColorBrush(Color.FromArgb(60, 148, 163, 184)),
                BorderThickness = new Thickness(1), Padding = new Thickness(16, 9, 16, 9), Margin = new Thickness(5, 2, 5, 2),
                Cursor = Cursors.Hand
            };
        }

        StackPanel MakeControlGroup(string title) {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new TextBlock {
                Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0)
            });
            return sp;
        }

        Border WrapGroup(UIElement child) {
            return new Border {
                Child = child,
                Background = new SolidColorBrush(Color.FromArgb(140, 30, 41, 59)),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(6, 2, 6, 2)
            };
        }

        Button MakeStepBtn(string text, Action onClick, Color? bg = null) {
            var b = new Button {
                Content = text, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
                Background = new SolidColorBrush(bg ?? Color.FromRgb(51, 65, 85)),
                BorderThickness = new Thickness(0), Padding = new Thickness(9, 5, 9, 5), Margin = new Thickness(2, 0, 2, 0),
                Cursor = Cursors.Hand
            };
            b.Click += (s, e) => onClick();
            return b;
        }

        TextBox MakeNumBox(string val) {
            return new TextBox {
                Text = val, Width = 58, FontSize = 14, FontWeight = FontWeights.Bold,
                Foreground = Brushes.White, Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(71, 85, 105)), BorderThickness = new Thickness(1),
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(2, 3, 2, 3), Margin = new Thickness(4, 0, 4, 0)
            };
        }

        void ApplyFullscreen(bool fs) {
            isFullscreen = fs;
            if (fs) {
                // Reset Normal -> None -> Maximized ensures true fullscreen covering taskbar cleanly
                WindowState = WindowState.Normal;
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                WindowState = WindowState.Maximized;
                btnFullscreen.Content = "窗口化";
            } else {
                WindowState = WindowState.Normal;
                WindowStyle = WindowStyle.SingleBorderWindow;
                ResizeMode = ResizeMode.CanResize;
                btnFullscreen.Content = "全屏";
            }
        }

        // =====================================================================
        // 2. Startup, 60fps Render Loop & Control Actions
        // =====================================================================
        void OnLoaded(object sender, RoutedEventArgs e) {
            engine.Start();

            // Silent background auto-connect & auto-reconnect watcher (zero UI buttons needed!)
            Task.Run(async () => {
                while (!appClosing) {
                    if (!scrcpy.IsRunning()) {
                        string msg;
                        string serial = scrcpy.AutoConnect(config.LastAddress, out msg);
                        if (!appClosing && !string.IsNullOrEmpty(serial)) {
                            config.LastAddress = serial;
                            config.Save(configPath);
                            string sMsg;
                            if (scrcpy.StartScrcpy(serial, config.MirrorVideo, out sMsg)) {
                                engine.SetScrcpyPid(scrcpy.ScrcpyPid);
                                Dispatcher.Invoke(new Action(() => lblPhoneStatus.Text = " | 📱 " + serial + " (" + (config.MirrorVideo ? "投屏+时间码" : "64K纯时间码") + ")"));
                            } else {
                                Dispatcher.Invoke(new Action(() => lblPhoneStatus.Text = " | ⏳ " + sMsg));
                            }
                        } else if (!appClosing) {
                            Dispatcher.Invoke(new Action(() => lblPhoneStatus.Text = " | ⏳ " + msg));
                        }
                    }
                    await Task.Delay(3000);
                }
            });

            // 60fps smooth UI & lyrics render loop via WPF DirectX composition callback
            CompositionTarget.Rendering += OnRenderFrame;
        }

        void OnWindowClosed(object sender, EventArgs e) {
            appClosing = true;
            CompositionTarget.Rendering -= OnRenderFrame;
            try { engine.Dispose(); } catch {}
            try { scrcpy.Dispose(); } catch {}
        }

        void AdjustLeadMs(double delta) {
            double next = Math.Max(0, Math.Min(3000, config.LeadMs + delta));
            config.LeadMs = next;
            config.Save(configPath);
            engine.SetLeadMs(next);
            txtLeadMs.Text = next.ToString("F0", CultureInfo.InvariantCulture);
        }

        void ApplyLeadFromBox() {
            double parsed;
            if (double.TryParse(txtLeadMs.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)) {
                parsed = Math.Max(0, Math.Min(3000, parsed));
                config.LeadMs = parsed;
                config.Save(configPath);
                engine.SetLeadMs(parsed);
                txtLeadMs.Text = parsed.ToString("F0", CultureInfo.InvariantCulture);
            }
        }

        void AdjustLyricOffset(double delta) {
            double next = Math.Max(-5000, Math.Min(5000, config.LyricOffsetMs + delta));
            config.LyricOffsetMs = next;
            config.Save(configPath);
            txtLyricOffsetMs.Text = next.ToString("F0", CultureInfo.InvariantCulture);
        }

        void ApplyLyricOffsetFromBox() {
            double parsed;
            if (double.TryParse(txtLyricOffsetMs.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)) {
                parsed = Math.Max(-5000, Math.Min(5000, parsed));
                config.LyricOffsetMs = parsed;
                config.Save(configPath);
                txtLyricOffsetMs.Text = parsed.ToString("F0", CultureInfo.InvariantCulture);
            }
        }

        void ToggleMirrorVideoMode() {
            config.MirrorVideo = !config.MirrorVideo;
            config.Save(configPath);
            btnMirrorVideo.Content = config.MirrorVideo ? "📺 投屏画面：开" : "📺 投屏画面：关";
            if (!string.IsNullOrEmpty(scrcpy.ConnectedSerial)) {
                string serial = scrcpy.ConnectedSerial;
                bool vid = config.MirrorVideo;
                lblPhoneStatus.Text = " | 正在切换投屏模式...";
                Task.Run(() => {
                    string sMsg;
                    if (scrcpy.StartScrcpy(serial, vid, out sMsg)) {
                        engine.SetScrcpyPid(scrcpy.ScrcpyPid);
                        Dispatcher.BeginInvoke(new Action(() => lblPhoneStatus.Text = " | 📱 " + serial + " (" + (vid ? "投屏+时间码" : "64K纯时间码") + ")"));
                    } else {
                        Dispatcher.BeginInvoke(new Action(() => lblPhoneStatus.Text = " | ⚠ " + sMsg));
                    }
                });
            }
        }

        void OpenVolumeMixer() {
            try { Process.Start(new ProcessStartInfo("explorer.exe", "ms-settings:apps-volume") { UseShellExecute = false }); } catch {}
        }

        // =====================================================================
        // 3. 60fps Lyrics & Status Update
        // =====================================================================
        void OnRenderFrame(object sender, EventArgs e) {
            var snap = engine.GetSnapshot();

            // Update meters & status badge
            barPhone.Value = Math.Min(100, snap.PhoneRms * 500.0);
            barQq.Value = Math.Min(100, snap.QqRms * 500.0);
            lblAlert.Text = string.Format("{0}  |  QQ领先: {1:+0.00;-0.00;0.00}s  |  缓冲: {2:F2}s  |  相关性: {3:F2}",
                snap.Alert, snap.QqLeadSec, snap.ActiveDelaySec, snap.Corr);

            if (snap.RoutingWarning && routingBanner.Visibility == Visibility.Collapsed && lblRoutingWarn.Text == "") {
                lblRoutingWarn.Text = snap.RoutingWarningText;
                routingBanner.Visibility = Visibility.Visible;
            }

            // Badge styling
            if (snap.State == "LOCKED") {
                lblStatusBadge.Text = string.Format("● 已锁相 ({0:F2})", snap.Corr);
                badgeBorder.Background = new SolidColorBrush(Color.FromRgb(21, 128, 61));
            } else if (snap.State == "PHONE_ON") {
                lblStatusBadge.Text = "♪ 手机试听中";
                badgeBorder.Background = new SolidColorBrush(Color.FromRgb(2, 132, 199));
            } else if (snap.State == "QQ_DIRECT") {
                lblStatusBadge.Text = "♪ 直通QQ中";
                badgeBorder.Background = new SolidColorBrush(Color.FromRgb(124, 58, 237));
            } else if (snap.State == "SEARCHING" || snap.State == "LISTENING") {
                lblStatusBadge.Text = "◌ 对齐中...";
                badgeBorder.Background = new SolidColorBrush(Color.FromRgb(180, 83, 9));
            } else if (snap.State == "QQ_BEHIND") {
                lblStatusBadge.Text = "! QQ落后";
                badgeBorder.Background = new SolidColorBrush(Color.FromRgb(185, 28, 28));
            } else {
                lblStatusBadge.Text = "○ 等待播放";
                badgeBorder.Background = new SolidColorBrush(Color.FromRgb(51, 65, 85));
            }

            // Button active states
            if (snap.ManualMode == 2) {
                btnPhoneMonitor.Content = "🎙 手机试听：开（点击关闭）";
                btnPhoneMonitor.Background = new SolidColorBrush(Color.FromRgb(2, 132, 199));
            } else {
                btnPhoneMonitor.Content = "🎙 手机试听：关";
                btnPhoneMonitor.Background = new SolidColorBrush(Color.FromRgb(30, 58, 138));
            }
            if (snap.ManualMode == 1) {
                btnQqDirect.Content = "🎵 直通QQ：开";
                btnQqDirect.Background = new SolidColorBrush(Color.FromRgb(124, 58, 237));
            } else {
                btnQqDirect.Content = "🎵 直通QQ：关";
                btnQqDirect.Background = new SolidColorBrush(Color.FromRgb(30, 41, 59));
            }

            // Poll QQMusic song title every 1.0s
            if ((DateTime.UtcNow - lastTitleCheck).TotalSeconds >= 1.0) {
                lastTitleCheck = DateTime.UtcNow;
                string detected = LyricsService.CleanSongQuery(AudioSyncEngine.DetectQqMusicTitle());
                if (!string.IsNullOrEmpty(detected) && detected != lastDetectedTitle) {
                    lastDetectedTitle = detected;
                    LoadLyricsForSong(detected, false);
                }
            }

            // Render 60fps Lyrics
            double displaySec = Math.Max(0.0, snap.SongTimeSec + config.LyricOffsetMs / 1000.0);
            double totalDur = (currentLyrics != null && currentLyrics.DurationSec > 1.0) ? currentLyrics.DurationSec : 0.0;
            lblTime.Text = string.Format("{0} / {1}", FormatTime(displaySec), FormatTime(totalDur));
            barSongProgress.Value = (totalDur > 0) ? Math.Min(100.0, displaySec * 100.0 / totalDur) : 0.0;

            if (currentLyrics == null || currentLyrics.Lines.Count == 0) return;

            var lines = currentLyrics.Lines;
            int activeIdx = -1;
            for (int i = 0; i < lines.Count; i++) {
                if (displaySec >= lines[i].StartSec) activeIdx = i;
                else break;
            }

            // Intro countdown (3..2..1 before first real lyric line)
            if (activeIdx < 0 && lines.Count > 0) {
                double rem = lines[0].StartSec - displaySec;
                if (snap.IsPlayingAudio && rem > 0.05 && rem <= 4.0) {
                    int dots = Math.Min(3, Math.Max(1, (int)Math.Ceiling(rem)));
                    lblCountdown.Text = "前奏倒计时  " + new string('●', dots) + "  " + dots;
                    lblCountdown.Visibility = Visibility.Visible;
                } else {
                    lblCountdown.Visibility = Visibility.Collapsed;
                }
                if (lastRenderedLineIdx != -1) {
                    lastRenderedLineIdx = -1;
                    lblPrevLine.Text = "";
                    lblCurrLine.Text = currentLyrics.Title + (string.IsNullOrEmpty(currentLyrics.Artist) ? "" : " - " + currentLyrics.Artist);
                    lblNext1.Text = lines.Count > 0 ? lines[0].Text : "";
                    lblNext2.Text = lines.Count > 1 ? lines[1].Text : "";
                    lblNext3.Text = lines.Count > 2 ? lines[2].Text : "";
                }
                sweepStopA.Offset = 0.0; sweepStopB.Offset = 0.02;
                return;
            }

            lblCountdown.Visibility = Visibility.Collapsed;
            if (activeIdx != lastRenderedLineIdx) {
                lastRenderedLineIdx = activeIdx;
                lblPrevLine.Text = (activeIdx > 0) ? lines[activeIdx - 1].Text : "";
                lblCurrLine.Text = lines[activeIdx].Text;
                lblNext1.Text = (activeIdx + 1 < lines.Count) ? lines[activeIdx + 1].Text : "";
                lblNext2.Text = (activeIdx + 2 < lines.Count) ? lines[activeIdx + 2].Text : "";
                lblNext3.Text = (activeIdx + 3 < lines.Count) ? lines[activeIdx + 3].Text : "";
            }

            // Smooth 60fps sweep progress across current line (exact YRC word timing if available, else line timing)
            var cur = lines[activeIdx];
            double frac = 0.0;
            if (cur.Words != null && cur.Words.Count > 0 && cur.Text.Length > 0) {
                int charsDone = 0;
                double partial = 0.0;
                foreach (var w in cur.Words) {
                    if (displaySec >= w.EndSec) { charsDone += w.Text.Length; }
                    else if (displaySec > w.StartSec) {
                        partial = ((displaySec - w.StartSec) / Math.Max(0.05, w.EndSec - w.StartSec)) * w.Text.Length;
                        break;
                    } else break;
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
            lblSongTitle.Text = query;
            lblLyricSource.Text = "(正在加载歌词...)";
            try {
                var doc = await lyricsService.FetchAsync(query, forceRefresh);
                if (doc != null && doc.Lines.Count > 0) {
                    currentLyrics = doc;
                    lastRenderedLineIdx = -999;
                    lblSongTitle.Text = string.IsNullOrEmpty(doc.Artist) ? doc.Title : (doc.Title + " - " + doc.Artist);
                    lblLyricSource.Text = "[" + doc.Source + "]";
                } else {
                    lblLyricSource.Text = "[未找到歌词，可点「搜/换歌词」手动搜索]";
                }
            } catch {
                lblLyricSource.Text = "[歌词获取失败]";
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
        // 4. Built-in Graphical Dialogs (Lyrics Search & Wi-Fi Phone Connect)
        // =====================================================================
        void OpenLyricsSearchDialog() {
            var dlg = new Window {
                Title = "搜索 / 切换歌词", Width = 460, Height = 210,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
                Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)), Foreground = Brushes.White,
                ResizeMode = ResizeMode.NoResize, FontFamily = FontFamily
            };
            var sp = new StackPanel { Margin = new Thickness(20) };
            sp.Children.Add(new TextBlock { Text = "输入「歌名 歌手」（例如：我们俩 郭顶）：", FontSize = 14, Margin = new Thickness(0, 0, 0, 10) });
            var tb = new TextBox {
                Text = currentQuery, FontSize = 16, Padding = new Thickness(8, 6, 8, 6),
                Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)), Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(71, 85, 105))
            };
            sp.Children.Add(tb);
            var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
            var btnOk = MakeActionBtn("立即搜索歌词", Color.FromRgb(2, 132, 199));
            var btnCancel = MakeActionBtn("取消", Color.FromRgb(51, 65, 85));
            btnOk.Click += (s, e) => { string q = tb.Text.Trim(); dlg.Close(); if (!string.IsNullOrEmpty(q)) LoadLyricsForSong(q, true); };
            btnCancel.Click += (s, e) => dlg.Close();
            tb.KeyDown += (s, e) => { if (e.Key == Key.Enter) { string q = tb.Text.Trim(); dlg.Close(); if (!string.IsNullOrEmpty(q)) LoadLyricsForSong(q, true); } };
            btnRow.Children.Add(btnOk); btnRow.Children.Add(btnCancel);
            sp.Children.Add(btnRow);
            dlg.Content = sp;
            dlg.ShowDialog();
        }
    }
}

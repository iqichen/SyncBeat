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

        // Top bar elements
        Border topBar, statusPill, phonePill;
        StackPanel leftStack, rightStack, progWrap;
        TextBlock lblSongTitle, lblPhoneDot, lblStatusText;
        Button btnFullscreen, btnImmersive;

        // Lyrics stage elements
        TextBlock lblCountdown, lblPrevLine, lblCurrLine, lblNext1, lblNext2, lblNext3;
        TextBlock lblHint, lblTimeLeft, lblTimeRight;
        ProgressBar barSongProgress;
        GradientStop sweepStopA, sweepStopB;

        // Bottom floating dock elements
        Border bottomDock;
        Button btnPhoneMonitor;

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

        // Clean rounded WPF button template (no ugly legacy gray borders)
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
            cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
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
            var b = new Button {
                Content = glyph,
                ToolTip = tooltip,
                FontSize = 15,
                Width = 36,
                Height = 32,
                Margin = new Thickness(6, 0, 0, 0),
                Style = CreateRoundedButtonStyle(
                    Color.FromArgb(26, 255, 255, 255),
                    hoverOverride ?? Color.FromArgb(62, 255, 255, 255),
                    hoverOverride ?? Color.FromArgb(95, 255, 255, 255),
                    10, new Thickness(0))
            };
            return b;
        }

        Button MakeDockPillBtn(string text, Color bg, Color hover) {
            return new Button {
                Content = text,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(4, 0, 4, 0),
                Style = CreateRoundedButtonStyle(bg, hover, hover, 16, new Thickness(16, 8, 16, 8))
            };
        }

        Button MakeSegBtn(string text, Action onClick) {
            var b = new Button {
                Content = text,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Style = CreateRoundedButtonStyle(
                    Color.FromArgb(0, 255, 255, 255),
                    Color.FromArgb(45, 255, 255, 255),
                    Color.FromArgb(80, 56, 189, 248),
                    12, new Thickness(10, 6, 10, 6))
            };
            b.Click += (s, e) => onClick();
            return b;
        }

        // =====================================================================
        // 1. Minimalist Cinema-Dark 4K WPF UI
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
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Minimal top bar
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 4K Lyrics stage
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Floating pill dock

            // --- MINIMAL TOP HEADER ---
            topBar = new Border {
                Background = new SolidColorBrush(Color.FromArgb(110, 8, 14, 28)),
                Padding = new Thickness(26, 14, 22, 14)
            };
            topBar.MouseLeftButtonDown += (s, e) => { if (!isFullscreen && e.LeftButton == MouseButtonState.Pressed) { try { DragMove(); } catch {} } };

            var topGrid = new Grid();
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // Left: Logo + Song Title + Compact Phone Connection Pill
            leftStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (appLogo != null) {
                leftStack.Children.Add(new Image { Source = appLogo, Width = 28, Height = 28, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center });
            }
            lblSongTitle = new TextBlock {
                Text = "声拍 SyncBeat",
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center
            };
            lblPhoneDot = new TextBlock { Text = "⏳ 连接手机...", FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(253, 224, 71)) };
            phonePill = new Border {
                Child = lblPhoneDot,
                Background = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(10, 3, 10, 3),
                Margin = new Thickness(14, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            leftStack.Children.Add(lblSongTitle);
            leftStack.Children.Add(phonePill);
            Grid.SetColumn(leftStack, 0);
            topGrid.Children.Add(leftStack);

            // Center: Clean Sync Status Pill
            lblStatusText = new TextBlock { Text = "○ 等待播放", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)) };
            statusPill = new Border {
                Child = lblStatusText,
                Background = new SolidColorBrush(Color.FromArgb(140, 30, 41, 59)),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(16, 5, 16, 5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(statusPill, 1);
            topGrid.Children.Add(statusPill);

            // Right: Minimal Ghost Buttons (kept visible in Immersive Mode, subtly dimmed until hovered)
            rightStack = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            rightStack.MouseEnter += (s, e) => { rightStack.Opacity = 1.0; };
            rightStack.MouseLeave += (s, e) => { if (immersiveMode) rightStack.Opacity = 0.35; };

            btnImmersive = new Button {
                Content = "沉浸",
                ToolTip = "沉浸模式（隐藏全部界面，只留 4K 歌词）",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Height = 32,
                Margin = new Thickness(6, 0, 0, 0),
                Style = CreateRoundedButtonStyle(
                    Color.FromArgb(26, 255, 255, 255),
                    Color.FromArgb(62, 255, 255, 255),
                    Color.FromArgb(95, 56, 189, 248),
                    10, new Thickness(12, 0, 12, 0))
            };
            btnImmersive.Click += (s, e) => ApplyImmersive(!immersiveMode);

            btnFullscreen = MakeGhostIconBtn("⛶", "切换全屏 / 窗口");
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

            // --- CENTER 4K 60FPS LYRICS STAGE ---
            var stage = new Grid { Margin = new Thickness(56, 16, 56, 10) };
            stage.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            stage.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var lyrStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };

            lblCountdown = new TextBlock {
                Text = "", FontSize = 24, FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36)),
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 18),
                Visibility = Visibility.Collapsed
            };
            lyrStack.Children.Add(lblCountdown);

            lblPrevLine = new TextBlock {
                Text = "", FontSize = 30,
                Foreground = new SolidColorBrush(Color.FromArgb(110, 226, 232, 240)),
                TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 28)
            };
            lyrStack.Children.Add(lblPrevLine);

            sweepStopA = new GradientStop(Color.FromRgb(56, 239, 255), 0.0);
            sweepStopB = new GradientStop(Color.FromRgb(248, 250, 252), 0.02);
            var sweepBrush = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
            sweepBrush.GradientStops.Add(new GradientStop(Color.FromRgb(56, 239, 255), 0.0));
            sweepBrush.GradientStops.Add(sweepStopA);
            sweepBrush.GradientStops.Add(sweepStopB);
            sweepBrush.GradientStops.Add(new GradientStop(Color.FromRgb(248, 250, 252), 1.0));

            lblCurrLine = new TextBlock {
                Text = "先在 QQ音乐 点播歌曲（早 3~5 秒），再点手机全民K歌",
                FontSize = 50, FontWeight = FontWeights.Bold, Foreground = sweepBrush,
                TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 32),
                Effect = new DropShadowEffect { Color = Color.FromRgb(14, 165, 233), BlurRadius = 24, ShadowDepth = 0, Opacity = 0.55 }
            };
            lyrStack.Children.Add(lblCurrLine);

            lblNext1 = new TextBlock {
                Text = "自动锁相后，4K 零延迟歌词与回音壁伴奏同步启动",
                FontSize = 32, Foreground = new SolidColorBrush(Color.FromArgb(200, 226, 232, 240)),
                TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 18)
            };
            lblNext2 = new TextBlock {
                Text = "", FontSize = 25, Foreground = new SolidColorBrush(Color.FromArgb(130, 203, 213, 225)),
                TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14)
            };
            lblNext3 = new TextBlock {
                Text = "", FontSize = 21, Foreground = new SolidColorBrush(Color.FromArgb(80, 148, 163, 184)),
                TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap
            };
            lyrStack.Children.Add(lblNext1);
            lyrStack.Children.Add(lblNext2);
            lyrStack.Children.Add(lblNext3);

            Grid.SetRow(lyrStack, 0);
            stage.Children.Add(lyrStack);

            // Clean Song Progress Line (01:08  ━━━━━━━━━  03:13)
            progWrap = new StackPanel { Margin = new Thickness(60, 0, 60, 6) };
            lblHint = new TextBlock {
                Text = "", FontSize = 13,
                Foreground = new SolidColorBrush(Color.FromArgb(155, 148, 163, 184)),
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 10)
            };
            var timeGrid = new Grid();
            timeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            timeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            timeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            lblTimeLeft = new TextBlock { Text = "00:00", FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            barSongProgress = new ProgressBar {
                Height = 4, Minimum = 0, Maximum = 100, Value = 0, VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Color.FromArgb(50, 148, 163, 184)),
                Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                BorderThickness = new Thickness(0)
            };
            lblTimeRight = new TextBlock { Text = "00:00", FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
            Grid.SetColumn(lblTimeLeft, 0); Grid.SetColumn(barSongProgress, 1); Grid.SetColumn(lblTimeRight, 2);
            timeGrid.Children.Add(lblTimeLeft); timeGrid.Children.Add(barSongProgress); timeGrid.Children.Add(lblTimeRight);

            progWrap.Children.Add(lblHint);
            progWrap.Children.Add(timeGrid);
            Grid.SetRow(progWrap, 1);
            stage.Children.Add(progWrap);

            Grid.SetRow(stage, 1);
            root.Children.Add(stage);

            // --- FLOATING FROSTED PILL DOCK (Single Clean Row!) ---
            bottomDock = new Border {
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = new SolidColorBrush(Color.FromArgb(205, 15, 23, 42)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(55, 148, 163, 184)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(24),
                Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(0, 4, 0, 22),
                Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 24, ShadowDepth = 6, Opacity = 0.5 }
            };

            var dockRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            btnPhoneMonitor = MakeDockPillBtn("🎙 手机试听：关", Color.FromRgb(30, 58, 138), Color.FromRgb(37, 99, 235));
            btnPhoneMonitor.Click += (s, e) => engine.TogglePhoneMonitor();

            var btnResync = MakeDockPillBtn("🔄 重锁", Color.FromArgb(45, 255, 255, 255), Color.FromArgb(80, 255, 255, 255));
            btnResync.Click += (s, e) => engine.ForceResync();

            // Sleek Segmented Lyric Timing Capsule
            var nudgeCapsule = new Border {
                Background = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(4, 2, 4, 2),
                Margin = new Thickness(8, 0, 8, 0)
            };
            var nudgeStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            nudgeStack.Children.Add(MakeSegBtn("« -2s", () => engine.NudgeSongTime(-2.0)));
            nudgeStack.Children.Add(MakeSegBtn("‹ -0.5s", () => engine.NudgeSongTime(-0.5)));
            var btnResetZero = MakeSegBtn("歌词微调", () => engine.ResetSongClock());
            btnResetZero.ToolTip = "点击重置本首歌词进度到 0:00";
            btnResetZero.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
            nudgeStack.Children.Add(btnResetZero);
            nudgeStack.Children.Add(MakeSegBtn("+0.5s ›", () => engine.NudgeSongTime(0.5)));
            nudgeStack.Children.Add(MakeSegBtn("+2s »", () => engine.NudgeSongTime(2.0)));
            nudgeCapsule.Child = nudgeStack;

            var btnSearchLyr = MakeDockPillBtn("🔍 换歌词", Color.FromArgb(45, 255, 255, 255), Color.FromArgb(80, 255, 255, 255));
            btnSearchLyr.Click += (s, e) => OpenLyricsSearchDialog();

            var btnSettings = MakeDockPillBtn("⚙ 设置", Color.FromArgb(45, 255, 255, 255), Color.FromArgb(80, 255, 255, 255));
            btnSettings.Click += (s, e) => OpenSettingsDialog();

            dockRow.Children.Add(btnPhoneMonitor);
            dockRow.Children.Add(btnResync);
            dockRow.Children.Add(nudgeCapsule);
            dockRow.Children.Add(btnSearchLyr);
            dockRow.Children.Add(btnSettings);

            bottomDock.Child = dockRow;
            Grid.SetRow(bottomDock, 2);
            root.Children.Add(bottomDock);

            Content = root;
        }

        void ApplyImmersive(bool on) {
            immersiveMode = on;
            var vis = on ? Visibility.Collapsed : Visibility.Visible;
            leftStack.Visibility = vis;
            statusPill.Visibility = vis;
            progWrap.Visibility = vis;
            bottomDock.Visibility = vis;
            topBar.Background = on ? Brushes.Transparent : new SolidColorBrush(Color.FromArgb(110, 8, 14, 28));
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
            engine.Start();

            // Silent background mDNS auto-connect & auto-reconnect (pure --no-video --no-window timecode)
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
                                Dispatcher.Invoke(new Action(() => {
                                    lblPhoneDot.Text = "● 手机已连";
                                    lblPhoneDot.Foreground = new SolidColorBrush(Color.FromRgb(74, 222, 128));
                                }));
                            } else {
                                Dispatcher.Invoke(new Action(() => {
                                    lblPhoneDot.Text = "⏳ 等待手机";
                                    lblPhoneDot.Foreground = new SolidColorBrush(Color.FromRgb(253, 224, 71));
                                }));
                            }
                        } else if (!appClosing) {
                            Dispatcher.Invoke(new Action(() => {
                                lblPhoneDot.Text = "⏳ 等待手机";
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
            lblHint.Text = snap.Alert;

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
                statusPill.Background = new SolidColorBrush(Color.FromArgb(140, 30, 41, 59));
            }

            if (snap.ManualMode == 2) {
                btnPhoneMonitor.Content = "🎙 手机试听：开";
                btnPhoneMonitor.Background = new SolidColorBrush(Color.FromRgb(2, 132, 199));
            } else {
                btnPhoneMonitor.Content = "🎙 手机试听：关";
                btnPhoneMonitor.Background = new SolidColorBrush(Color.FromRgb(30, 58, 138));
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

            // 60fps Lyrics rendering
            double displaySec = Math.Max(0.0, snap.SongTimeSec + config.LyricOffsetMs / 1000.0);
            double totalDur = (currentLyrics != null && currentLyrics.DurationSec > 1.0) ? currentLyrics.DurationSec : 0.0;
            lblTimeLeft.Text = FormatTime(displaySec);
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
            lblSongTitle.Text = query;
            try {
                var doc = await lyricsService.FetchAsync(query, forceRefresh);
                if (doc != null && doc.Lines.Count > 0) {
                    currentLyrics = doc;
                    lastRenderedLineIdx = -999;
                    lblSongTitle.Text = string.IsNullOrEmpty(doc.Artist) ? doc.Title : (doc.Title + " · " + doc.Artist);
                }
            } catch {} finally {
                fetchingLyrics = false;
            }
        }

        static string FormatTime(double sec) {
            if (sec < 0) sec = 0;
            int total = (int)sec;
            return string.Format("{0:D2}:{1:D2}", total / 60, total % 60);
        }

        // =====================================================================
        // 3. Clean Modal Dialogs (Settings C/V & Lyrics Search)
        // =====================================================================
        void OpenSettingsDialog() {
            var dlg = new Window {
                Title = "声拍设置", Width = 480, Height = 320,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
                Background = new SolidColorBrush(Color.FromRgb(13, 21, 38)), Foreground = Brushes.White,
                ResizeMode = ResizeMode.NoResize, FontFamily = FontFamily
            };
            var sp = new StackPanel { Margin = new Thickness(24) };

            // C: 伴奏提前量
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

            // V: 歌词画面提前量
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

            // Live diagnostic summary footer
            var snap = engine.GetSnapshot();
            sp.Children.Add(new TextBlock {
                Text = string.Format("当前状态: {0} | QQ领先: {1:+0.00;-0.00;0.00}s | 缓冲: {2:F2}s | 相关性: {3:F2}", snap.State, snap.QqLeadSec, snap.ActiveDelaySec, snap.Corr),
                FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139))
            });

            dlg.Content = sp;
            dlg.ShowDialog();
        }

        void OpenLyricsSearchDialog() {
            var dlg = new Window {
                Title = "搜索 / 切换歌词", Width = 440, Height = 195,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
                Background = new SolidColorBrush(Color.FromRgb(13, 21, 38)), Foreground = Brushes.White,
                ResizeMode = ResizeMode.NoResize, FontFamily = FontFamily
            };
            var sp = new StackPanel { Margin = new Thickness(22) };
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
    }
}

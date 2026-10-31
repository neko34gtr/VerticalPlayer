using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace VerticalPlayer
{
    // ─────────────────────────────────────────────────────────────────────────
    // メインウィンドウ
    // ─────────────────────────────────────────────────────────────────────────
    public partial class MainWindow : Window
    {
        // ── 定数 ──
        // 引数渡しで実行した場合に、カレントディレクトリが変わることがあるため、常に実行ファイルのあるディレクトリを基準にする
        private static readonly string ConfigPath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "VerticalPlayer.json"
        );

        // ── 対応動画拡張子（一箇所にまとめて定義。増減はここだけ変更すればOK）──
        private static readonly string[] SupportedVideoExtensions =
        {
            "mp4", "mkv", "avi", "wmv", "mov", "webm", "m4v", "mpg", "mpeg", "ts", "flv", "ogv", "divx", "asf", "bc!"
        };

        /// <summary>Directory.GetFiles用の "*.ext" 形式パターン一覧</summary>
        private static IEnumerable<string> VideoGlobPatterns =>
            SupportedVideoExtensions.Select(ext => "*." + ext);

        /// <summary>OpenFileDialog用のFilter文字列</summary>
        private static string VideoOpenFileDialogFilter =>
            "動画ファイル|" + string.Join(";", VideoGlobPatterns) + "|すべてのファイル|*.*";

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int StrCmpLogicalW(string psz1, string psz2);

        /// <summary>Windowsエクスプローラーと同じ「自然順」（数字を数値として比較する）でファイル名/
        /// フォルダ名を比較する。既定のstring.Sort/OrderByは単純な文字コード順のため、
        /// "file2"より"file10"が先に来るなど、エクスプローラー上の並びと食い違っていた。</summary>
        private sealed class NaturalNameComparer : IComparer<string>
        {
            public static readonly NaturalNameComparer Instance = new();
            public int Compare(string? x, string? y) =>
                StrCmpLogicalW(Path.GetFileName(x) ?? "", Path.GetFileName(y) ?? "");
        }

        /// <summary>指定フォルダ直下の動画ファイル＋サブフォルダを、Windowsエクスプローラーと同じ
        /// 自然順で並べた一覧を返す（次/前ファイル探索の共通ロジック）。</summary>
        private static List<string> GetNaturalSortedEntries(string dir)
        {
            var entries = new List<string>();
            foreach (var ext in VideoGlobPatterns) entries.AddRange(Directory.GetFiles(dir, ext));
            entries.AddRange(Directory.GetDirectories(dir));
            entries.Sort(NaturalNameComparer.Instance);
            return entries;
        }

        /// <summary>指定フォルダ以下（サブフォルダも自然順に再帰的に）から、最初に見つかる動画
        /// ファイルを返す。フォルダを直接開いた時、および次ファイル探索でフォルダに突き当たった
        /// 時の両方で使う共通ロジック。</summary>
        private static string? FindFirstVideoRecursive(string dir)
        {
            try
            {
                foreach (var entry in GetNaturalSortedEntries(dir))
                {
                    if (Directory.Exists(entry))
                    {
                        var found = FindFirstVideoRecursive(entry);
                        if (found != null) return found;
                    }
                    else
                    {
                        return entry;
                    }
                }
            }
            catch { /* アクセス権限等で読めないフォルダはスキップ */ }
            return null;
        }

        /// <summary>現在のファイルと同じフォルダ内で、自然順に1つ先/前のエントリへ進む。
        /// フォルダに突き当たった場合はその中を再帰的に探索し、最初に見つかる動画ファイルへ
        /// 進む（中に動画が無ければ、さらにその次のエントリへスキップを続ける）。</summary>
        private static string? FindAdjacentVideo(string currentPath, int delta)
        {
            string? dir = Path.GetDirectoryName(currentPath);
            if (string.IsNullOrEmpty(dir)) return null;

            var entries = GetNaturalSortedEntries(dir);
            int idx = entries.FindIndex(f => f.Equals(currentPath, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return null;

            int step = delta >= 0 ? 1 : -1;
            for (int i = idx + step; i >= 0 && i < entries.Count; i += step)
            {
                string entry = entries[i];
                if (Directory.Exists(entry))
                {
                    var found = FindFirstVideoRecursive(entry);
                    if (found != null) return found;
                    // 動画が無いフォルダはスキップして次のエントリへ
                }
                else
                {
                    return entry;
                }
            }
            return null;
        }

        // ── 状態フラグ ──
        private bool _isDragging = false;
        private bool _seekLiveBusy = false;
        private double? _seekLivePendingSeconds = null;
        private bool _wasPlayingBeforeSeekDrag = false;
        private bool _dragCompleting = false;
        private int _actualFrameCount;
        private readonly System.Diagnostics.Stopwatch _fpsStopwatch = System.Diagnostics.Stopwatch.StartNew();
        private bool _isMuted = false;
        private double _prevVolume = 0.7;
        private bool _isPlaying = false;
        private double _currentRotation = 0;
        private bool _enableSleepPrevention = true;
        private double _cursorHideDelaySec = 2.5;
        private double _speedEstimateMaxGapSec = 900;

        // ── ドラレコモード ──
        private bool _isDashcamMode;
        private string? _startupFolderArg; // 起動引数でフォルダが渡された場合のパス（App.xaml.csから設定される）
        /// <summary>App.xaml.csから、起動引数で渡されたフォルダパスを伝える。Window_Loadedより前に呼ぶこと。</summary>
        public void SetStartupFolder(string folderPath) => _startupFolderArg = folderPath;
        private double _preDashcamWidth;
        private double _preDashcamHeight;
        private double _dashcamWindowWidth;
        private double _dashcamWindowHeight;
        private string _baseTitle = "";

        // ── タイマー ──
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
        private readonly DispatcherTimer _osdTimer = new() { Interval = TimeSpan.FromSeconds(3) };

        // ── 全画面状態退避 ──
        // ── 最後に開いたファイルパス（GetAdjacentFile用） ──
        private string _lastFilePath = string.Empty;

        // ── OSDシークドラッグ ──
        private bool _isOsdDragging = false;
        // ── プリセットコレクション（バインド用） ──
        private readonly ObservableCollection<PresetSettings> _presets = new();

        // ── コマ送り ──
        private bool _isAutoFraming = false;
        // （100ms = 10fps / 30fps動画で約3フレーム送り）
        private double _frameIntervalMs = 100;  // 10fps デフォルト
        private double _prevSpeed = 1.0;

        // ── トレースログ ──
        // ログ出力先は AppLogPaths で一元管理（設定 > Xドライブ(RAMディスク) > 実行ファイル直下の順）
        private static string TracePath => AppLogPaths.GetPath("trace.log");

        private static void Trace(string msg)
        {
#if DEBUG
            try
            {
                File.AppendAllText(TracePath,
                    $"{DateTime.Now:HH:mm:ss.fff} | {msg}{Environment.NewLine}",
                    new UTF8Encoding(false));
            }
            catch { }
#endif
        }

        // ─────────────────────────────────────────────────────────────────
        // 初期化
        // ─────────────────────────────────────────────────────────────────
        public MainWindow()
        {
            // 最初のtrace.log初期化より前に、設定ファイルのログ出力先を先読みして反映する
            AppLogPaths.LoadFromConfigFile(ConfigPath);
#if DEBUG
            try
            {
                // アプリ起動時にログファイルを初期化（空にする）
                File.WriteAllText(TracePath, string.Empty, new UTF8Encoding(false));
            }
            catch { }
#endif

            Trace("=== MainWindow() start ===");
            InitializeComponent();
            Trace("InitializeComponent done");
            _baseTitle = this.Title;
            DashcamView.CurrentFileChanged += DashcamView_CurrentFileChanged;
            DashcamView.PlayingFilesChanged += DashcamView_PlayingFilesChanged;
            DashcamView.FrontVideoInfoChanged += () => { if (_isDashcamMode) UpdateVideoInfo(); };

            // ドラレコモード: 動画オープン/ズーム変更時にウィンドウをフィットさせる
            DashcamView.RequestWindowFit += DashcamView_RequestWindowFit;

            // GPU描画パス（D3DImage経由）を有効化。コントラスト/ダイナミックコントラスト/
            // 超解像/比較ビューはこれがtrueでないと一切効果が出ない（デノイズはCPU/avfilter側
            // なので無関係）。D3D9Ex/D3D11初期化に失敗した環境では自動的にWriteableBitmap側へ
            // フォールバックする（GpuFramePresenter.IsAvailable=false時）。
            Player.UseGpuPresenter = true;
            Trace($"GpuPresenter available={Player.IsGpuPresenterAvailable}（falseの場合、D3D9Ex/D3D11初期化失敗のためGPU専用機能は全て無効）");

            // trtcacheバックアップ先の初期表示（RestoreSettingsが呼ばれない初回起動でも
            // 既定パスが見えるように、ここで一度セットしておく）
            TrtCacheBackupDirBox.Text = Player.TrtCacheBackupDir;

            // DNN超解像エンジンのバックグラウンドビルド中はStatusTextで見える化する
            // （初回ビルドは数十秒かかることがあり、無表示だと固まったように見えるため）
            Player.DnnBuildStateChanged += building =>
            {
                if (building)
                {
                    StatusText.Text = "超解像エンジンをビルド中…（初回のみ、数十秒かかることがあります）";
                    StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30));
                }
                else
                {
                    // ビルド完了時：DNNが有効かつ現在解像度でビルド済みならTensorRT再生中を黄色で表示
                    UpdateDnnStatusText();
                }
            };

            // 実測FPS表示（1秒間隔で実際に表示されたフレーム数を集計）
            Player.FrameDisplayed += pts =>
            {
                OnFrameDisplayedForFps();
                OnFrameDisplayedForStep(pts); // ここを変更：コマ送りの基準位置管理にも表示ptsを渡す
            };

            // DNNモデル一覧をmodelsフォルダから自動スキャンしてコンボへ反映
            // （軽量モデルへの差し替えを見越して、モデルファイルの追加だけで選べるようにする）
            foreach (var name in VerticalPlayer.Media.FfmpegMediaElement.ListAvailableDnnModels())
                DnnModelCombo.Items.Add(new ComboBoxItem { Content = name, Tag = name });
            if (DnnModelCombo.Items.Count > 0 && DnnModelCombo.SelectedIndex < 0)
                DnnModelCombo.SelectedIndex = 0;

            // ドラッグ＆ドロップを有効化
            this.AllowDrop = true;
            this.Drop += Window_Drop;

            PresetList.ItemsSource = _presets;

            _timer.Tick += Timer_Tick;
            _osdTimer.Tick += OsdTimer_Tick;

            // VideoArea マウス移動でOSD表示
            VideoArea.MouseMove += VideoArea_MouseMove;

            // キーボードショートカット
            this.KeyDown += MainWindow_KeyDown;

            // 実際のデコードモード（HW/SW）表示。設定パネル内のDecodeModeTextと            // コントロールバーのHwStatusLabelを同じイベントで同時に更新することで連動させる。
            Player.DecodeModeChanged += mode =>
            {
                DecodeModeText.Text = $"デコード: {mode}";
                bool isHw = mode.StartsWith("HW");
                var brush = isHw ? (Brush)FindResource("AccentCyan") : (Brush)FindResource("TextPrimary");
                DecodeModeText.Foreground = brush;

                HwStatusLabel.Text = isHw ? "H/W" : "S/W";
                HwStatusLabel.Foreground = brush;
                HwStatusBtn.ToolTip = isHw
                    ? "現在: ハードウェアデコード（クリックでソフトウェアへ切替）"
                    : "現在: ソフトウェアデコード（クリックでハードウェアへ切替）";
            };

            // チャプター目盛り（MPC-HC風）。ファイルを開くたびに更新、シークバーの
            // 幅が変わった時（ウィンドウリサイズ）も再配置する。
            Player.ChaptersLoaded += chapters =>
            {
                _chapterSeconds = chapters;
                RedrawChapterTicks();
            };
            ChapterTicksCanvas.SizeChanged += (s, e) => RedrawChapterTicks();
        }

        private List<double> _chapterSeconds = new();

        private void RedrawChapterTicks()
        {
            ChapterTicksCanvas.Children.Clear();
            if (_chapterSeconds.Count == 0 || !Player.NaturalDuration.HasTimeSpan) return;
            double total = Player.NaturalDuration.TimeSpan.TotalSeconds;
            double width = ChapterTicksCanvas.ActualWidth;
            if (total <= 0 || width <= 0) return;

            foreach (var t in _chapterSeconds)
            {
                double x = Math.Clamp(t / total, 0, 1) * width;
                var tick = new System.Windows.Shapes.Rectangle
                {
                    Width = 2,
                    Height = ChapterTicksCanvas.ActualHeight > 0 ? ChapterTicksCanvas.ActualHeight : 3,
                    Fill = (Brush)FindResource("TextMuted")
                };
                Canvas.SetLeft(tick, x - 1);
                Canvas.SetTop(tick, 0);
                ChapterTicksCanvas.Children.Add(tick);
            }
        }

        // ─────────────────────────────────────────────────────────────────
        // ウィンドウ Loaded：設定復元
        // ─────────────────────────────────────────────────────────────────
        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            // ここから追加したDEBUGトレース
            StartDiagProcTimer();
            // ここまで
            if (File.Exists(ConfigPath))
            {
                try
                {
                    var s = JsonSerializer.Deserialize<AppSettings>(
                        File.ReadAllText(ConfigPath));
                    if (s != null) { RestoreSettings(s); return; }
                }
                catch { /* 壊れていたらデフォルト */ }
            }
            ApplyPlaybackComfortSettings(_enableSleepPrevention, _cursorHideDelaySec); // 設定ファイル無し/破損時は既定値
            UpdateLogDirResolvedText();
            CenterOnScreen();
            // 設定ファイルが無い(初回起動等)場合でも、起動引数でフォルダが渡されていれば
            // ドラレコモードへ直接入る。
            if (_startupFolderArg != null)
            {
                EnterDashcamMode();
                DashcamView.LoadFolderDirect(_startupFolderArg);
            }
        }

        /// <summary>再生中のスリープ防止とカーソル自動隠蔽を有効化する（アプリ全体で共通）。</summary>
        private void ApplyPlaybackComfortSettings(bool sleepPrevention, double cursorHideDelaySec)
        {
            _enableSleepPrevention = sleepPrevention;
            _cursorHideDelaySec = cursorHideDelaySec;
            VerticalPlayer.Media.PlaybackPowerGuard.Enabled = sleepPrevention;
            VerticalPlayer.Media.CursorAutoHider.Start(cursorHideDelaySec);
        }

        private void RestoreSettings(AppSettings s)
        {
            // ── ウィンドウ位置・サイズ ──
            double sw = SystemParameters.PrimaryScreenWidth;
            double sh = SystemParameters.PrimaryScreenHeight;
            this.Width = Math.Clamp(s.WindowWidth, 320, sw);
            this.Height = Math.Clamp(s.WindowHeight, 300, sh);
            this.Left = Math.Clamp(s.WindowLeft, 0, sw - this.Width);
            this.Top = Math.Clamp(s.WindowTop, 0, sh - this.Height);

            // ── 再生設定 ──
            VolumeSlider.Value = s.Volume;
            Player.Volume = s.Volume;
            // ❗【追加】ドラレコ側のVolumeSliderはこれまでAppSettingsと無関係に常時1.0固定だったため
            // 再起動のたびに音量が最大に戻っていた。ここで通常モードと同じ値を復元して同期させる。
            DashcamView.FrontVolume = s.Volume;
            _isMuted = s.IsMuted;
            if (_isMuted) { Player.Volume = 0; }
            SpeedSlider.Value = Math.Clamp(s.PlaybackSpeed, 0.25, 3.0);
            LoopCheck.IsChecked = s.Loop;

            // ── 表示設定 ──
            ForceVerticalMode.IsChecked = s.IsForceVertical;
            AlwaysOnTopCheck.IsChecked = s.AlwaysOnTop;
            this.Topmost = s.AlwaysOnTop;
            AutoPlayNextCheck.IsChecked = s.AutoPlayNext;
            DisableAutoResumeCheck.IsChecked = s.DisableAutoResume;
            FitWindowToVideoCheck.IsChecked = s.FitWindowToVideo;
            DnnFastBuildCheck.IsChecked = s.DnnFastBuild;
            Player.DnnFastBuild = s.DnnFastBuild;
            _currentRotation = s.Rotation;
            PlayerRotation.Angle = _currentRotation;
            Player.DisplayRotation = _currentRotation;
            ApplyFlipTransform(); // ここを追加
            HwAccelCheck.IsChecked = s.HwAccel;
            AudioBackendCombo.SelectedIndex = Enum.TryParse<VerticalPlayer.AudioBackendKind>(s.AudioBackend, out var restoredBackend)
                ? (int)restoredBackend : 0;
            // ❗【今回変更】パケット先読みは常時ON固定にし、設定からは排除した（OFF時の分岐も廃止）。
            Player.PacketPrefetch = true;
            FpsCounterCheck.IsChecked = s.ShowFpsCounter;
            ActualFpsLabel.Visibility = s.ShowFpsCounter ? Visibility.Visible : Visibility.Collapsed;

            // trtcacheバックアップ先：未指定なら既定値をそのまま表示（実際にPlayerが
            // 使う値は常にAVEngine側の既定値と一致しているため上書き不要）
            if (!string.IsNullOrWhiteSpace(s.TrtCacheBackupDir))
                Player.TrtCacheBackupDir = s.TrtCacheBackupDir;
            TrtCacheBackupDirBox.Text = Player.TrtCacheBackupDir;

            // ── エフェクト ──
            ContrastSlider.Value = s.Contrast;
            SaturationSlider.Value = s.Saturation;
            GammaSlider.Value = s.Gamma;
            SharpnessSlider.Value = s.SharpAmount;
            if (SharpnessLabel != null) SharpnessLabel.Text = $"{s.SharpAmount:0.0}";
            Player.SharpAmount = (float)s.SharpAmount;
            ColorMatrixCheck.IsChecked = s.ColorMatrix601To709;
            Player.ColorMatrixMode = s.ColorMatrix601To709 ? 1 : 0;
            PlayerScale.ScaleX = s.ZoomScaleX;
            PlayerScale.ScaleY = s.ZoomScaleY;
            DenoiseCheck.IsChecked = s.Denoise;
            Player.Denoise = s.Denoise; // 再オープン方式のため、次に開くファイルから適用（起動直後は未オープンなのでこれで十分）
            DynamicContrastCheck.IsChecked = s.DynamicContrast;
            Player.DynamicContrast = s.DynamicContrast;

            AdaptiveDarkBoostSlider.Value = Math.Clamp(s.AdaptiveDarkBoostStrength, 0.1, 1.0);
            AdaptiveDarkBoostCheck.IsChecked = s.AdaptiveDarkBoost;
            Player.AdaptiveDarkBoostStrength = AdaptiveDarkBoostSlider.Value;
            Player.AdaptiveDarkBoost = s.AdaptiveDarkBoost;
            DashcamView.AdaptiveDarkBoostStrength = AdaptiveDarkBoostSlider.Value;
            DashcamView.AdaptiveDarkBoost = s.AdaptiveDarkBoost;

            CompareModeCombo.SelectedIndex = Math.Clamp(s.CompareViewMode, 0, 2);
            Player.CompareViewMode = s.CompareViewMode;
            SuperResolutionCombo.SelectedIndex = s.DnnSuperResolution
                ? 3
                : s.SuperResolutionScale switch
                {
                    >= 1.9f => 2,
                    >= 1.4f => 1,
                    _ => 0
                };
            Player.DnnSuperResolutionEnabled = s.DnnSuperResolution;
            Player.SuperResolutionScale = s.SuperResolutionScale;
            DnnWaitForBuildCheck.IsChecked = s.DnnWaitForBuild;

            // DNNモデル選択の復元（コンボは既にコンストラクタでmodelsフォルダから
            // populate済みのはず。見つからない場合は先頭のまま＝規定モデル）
            if (!string.IsNullOrEmpty(s.DnnModelFileName))
            {
                foreach (ComboBoxItem item in DnnModelCombo.Items)
                {
                    if ((string)item.Tag == s.DnnModelFileName)
                    {
                        DnnModelCombo.SelectedItem = item;
                        break;
                    }
                }
            }

            UpdateEffectLabels();

            // ── ドラレコモード ──
            DashcamView.RearLinked = s.DashcamRearLinked;
            DashcamView.RearVisible = s.DashcamRearVisible;
            DashcamView.ZoomScale = s.DashcamZoomScale;
            DashcamView.RearZoomScale = s.DashcamRearZoomScale;
            DashcamView.RearPipPosX = s.DashcamRearPipX;
            DashcamView.RearPipPosY = s.DashcamRearPipY;
            DashcamView.SpeedOsdEnabled = s.EnableOSD;
            DashcamView.MapInfoCornerSetting = Enum.TryParse<VerticalPlayer.Dashcam.MapInfoCorner>(s.MapInfoCorner, out var restoredCorner)
                ? restoredCorner : VerticalPlayer.Dashcam.MapInfoCorner.BottomLeft;
            DashcamView.MapInfoScaleSetting = s.MapInfoScale;
            DashcamView.SizeLinkedSetting = s.DashcamSizeLinked; // リア/地図倍率の復元後に設定（復元値は上書きされない）
            DashcamView.ScreenshotFormatSetting = s.ScreenshotFormat;
            DashcamView.ScreenshotComposeSetting = s.ScreenshotCompose;
            SyncScreenshotFormatCombo(); // ここを追加：通常モード側の撮影形式コンボへ反映
            DashcamView.FrameStepFramesSetting = s.DashcamFrameStepFrames;
            FrameStepFramesSetting = s.FrameStepFrames; // ここを追加：メインモードのコマ送り量
            DashcamView.TunnelEntryDetectionModeSetting =
                Enum.TryParse<VerticalPlayer.Dashcam.MapInfoProvider.TunnelEntryDetectionMode>(s.DashcamTunnelEntryDetectionMode, out var restoredTunnelMode)
                    ? restoredTunnelMode : VerticalPlayer.Dashcam.MapInfoProvider.TunnelEntryDetectionMode.Legacy;
            // 設定ファイルにGSensorEventThresholdGが無い場合は0のまま（既定値）で、0より大きい場合のみ復元する
            if (s.DashcamGSensorEventThresholdG > 0)
                DashcamView.GSensorEventThresholdG = s.DashcamGSensorEventThresholdG;

            _speedEstimateMaxGapSec = s.SpeedEstimateMaxGapSec;
            LogDirBox.Text = s.LogDirectory ?? "";
            AppLogPaths.ConfiguredDirectory = LogDirBox.Text;
            UpdateLogDirResolvedText();
            VerticalPlayer.Dashcam.NmeaSensorParser.MaxEstimateGapSeconds = _speedEstimateMaxGapSec;
            ApplyPlaybackComfortSettings(s.EnableSleepPrevention, s.CursorHideDelaySec);
            _dashcamWindowWidth = s.DashcamWindowWidth;
            _dashcamWindowHeight = s.DashcamWindowHeight;

            // ── ドラレコモードのレジューム再生 ──
            // 起動引数でフォルダが渡されている場合は、前回のドライブ・選択ファイル・再生位置の
            // 復元(レジューム経路)を完全にスキップし、渡されたフォルダを直接読み込む。
            // リア追従・リア表示・ズーム等のオプション/スイッチ類は、この上で既に
            // DashcamView.RearLinked = s.DashcamRearLinked; 等により通常通り復元済みなので、
            // ここでは一切触れない。
            if (_startupFolderArg != null)
            {
                EnterDashcamMode();
                DashcamView.LoadFolderDirect(_startupFolderArg);
            }
            // 前回終了時にドラレコモードだった場合、モードごと・ドライブ・選択ファイル・
            // 再生位置を復元する。ドライブが挿さっていない/該当ファイルが無い場合は
            // TryResumeAsync側がfalseを返すだけで、通常モードのまま何も起きない。
            else if (s.DashcamWasActive && !s.DisableAutoResume)
            {
                EnterDashcamMode();
                string? drivePath = s.DashcamLastDrivePath;
                string? groupKey = s.DashcamLastGroupKey;
                double pos = s.DashcamLastPosition;
                string? eventFolder = s.DashcamLastEventFolder;
                DashcamView.ApplyResumedMapInfo(s.MapInfoHighwayName, s.MapInfoIsOnExpressway, s.MapInfoCurrentLocationName);
                _ = DashcamView.TryResumeAsync(drivePath, groupKey, pos, eventFolder);
            }

            // ── プリセット ──
            _presets.Clear();
            foreach (var p in s.Presets) _presets.Add(p);

            // ── 前回ファイル復元 ──
            // ドラレコモードとして復元した場合、および起動引数でフォルダが渡された場合は、
            // 通常モードの最後のファイルを裏で開く必要はない
            if (_startupFolderArg == null && !s.DisableAutoResume && !s.DashcamWasActive && !string.IsNullOrEmpty(s.LastFilePath) && File.Exists(s.LastFilePath))
            {
                LoadVideo(s.LastFilePath, s.LastPosition);
            }
        }

        // ─────────────────────────────────────────────────────────────────
        // ウィンドウ Closing：設定保存
        // ─────────────────────────────────────────────────────────────────
        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_isDashcamFullScreen) ExitDashcamFullScreen(); // 全画面のままのサイズ/位置を設定へ保存しないよう先に戻す
            if (_isFullScreen) ExitFullScreen();
            VerticalPlayer.Media.CursorAutoHider.Stop();
            VerticalPlayer.Media.PlaybackPowerGuard.Shutdown();
            _mediaInfo?.Dispose();
            // RAMディスク運用のtrtcacheを、使われていれば永続バックアップへコピー
            Player.BackupDnnTrtCache();
            // 現在の再生位置を保存
            double lastPos = 0;
            if (Player.NaturalDuration.HasTimeSpan)
                lastPos = Player.Position.TotalSeconds;

            var s = new AppSettings
            {
                // ウィンドウ（ドラレコモード中に閉じた場合は、退避しておいた通常モードのサイズを保存する）
                WindowLeft = this.Left,
                WindowTop = this.Top,
                WindowWidth = _isDashcamMode ? _preDashcamWidth : this.Width,
                WindowHeight = _isDashcamMode ? _preDashcamHeight : this.Height,
                AlwaysOnTop = this.Topmost,
                AutoPlayNext = AutoPlayNextCheck.IsChecked ?? true,
                DisableAutoResume = DisableAutoResumeCheck.IsChecked ?? false,
                FitWindowToVideo = FitWindowToVideoCheck.IsChecked ?? true,
                DnnFastBuild = DnnFastBuildCheck.IsChecked ?? false,

                // ドラレコモード
                DashcamRearLinked = DashcamView.RearLinked,
                DashcamRearVisible = DashcamView.RearVisible,
                DashcamZoomScale = DashcamView.ZoomScale,
                DashcamRearZoomScale = DashcamView.RearZoomScale,
                DashcamRearPipX = DashcamView.RearPipPosX,
                DashcamRearPipY = DashcamView.RearPipPosY,
                EnableOSD = DashcamView.SpeedOsdEnabled,
                MapInfoCorner = DashcamView.MapInfoCornerSetting.ToString(),
                MapInfoScale = DashcamView.MapInfoScaleSetting,
                DashcamSizeLinked = DashcamView.SizeLinkedSetting,
                ScreenshotFormat = DashcamView.ScreenshotFormatSetting,
                ScreenshotCompose = DashcamView.ScreenshotComposeSetting,
                DashcamFrameStepFrames = DashcamView.FrameStepFramesSetting,
                FrameStepFrames = FrameStepFramesSetting, // ここを追加：メインモードのコマ送り量
                DashcamTunnelEntryDetectionMode = DashcamView.TunnelEntryDetectionModeSetting.ToString(),
                DashcamGSensorEventThresholdG = DashcamView.GSensorEventThresholdG,
                CursorHideDelaySec = _cursorHideDelaySec,
                EnableSleepPrevention = _enableSleepPrevention,
                SpeedEstimateMaxGapSec = _speedEstimateMaxGapSec,
                LogDirectory = string.IsNullOrWhiteSpace(LogDirBox.Text) ? null : LogDirBox.Text.Trim(),
                DashcamWindowWidth = _isDashcamMode ? this.Width : _dashcamWindowWidth,
                DashcamWindowHeight = _isDashcamMode ? this.Height : _dashcamWindowHeight,
                DashcamWasActive = _isDashcamMode,
                DashcamLastDrivePath = DashcamView.CurrentDrivePath,
                DashcamLastGroupKey = DashcamView.CurrentGroupKey,
                DashcamLastPosition = DashcamView.CurrentPositionSeconds,
                DashcamLastEventFolder = DashcamView.CurrentEventFolderName,
                MapInfoHighwayName = DashcamView.MapInfoHighwayName,
                MapInfoIsOnExpressway = DashcamView.MapInfoIsOnExpressway,
                MapInfoCurrentLocationName = DashcamView.MapInfoCurrentLocationName,

                // 再生
                Volume = _isDashcamMode ? DashcamView.FrontVolume : VolumeSlider.Value,
                IsMuted = _isMuted,
                PlaybackSpeed = SpeedSlider.Value,
                Loop = LoopCheck.IsChecked ?? false,
                LastFilePath = Player.Source?.LocalPath,
                LastPosition = lastPos,

                // 表示
                IsForceVertical = ForceVerticalMode.IsChecked ?? false,
                Rotation = _currentRotation,
                HwAccel = HwAccelCheck.IsChecked ?? false,
                AudioBackend = (AudioBackendCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "XAudio2",
                ShowFpsCounter = FpsCounterCheck.IsChecked ?? true,
                TrtCacheBackupDir = string.IsNullOrWhiteSpace(TrtCacheBackupDirBox.Text)
                    ? null : TrtCacheBackupDirBox.Text.Trim(),

                // エフェクト
                Contrast = ContrastSlider.Value,
                Saturation = SaturationSlider.Value,
                Gamma = GammaSlider.Value,
                SharpAmount = SharpnessSlider.Value,
                ColorMatrix601To709 = ColorMatrixCheck.IsChecked ?? false,
                ZoomScaleX = PlayerScale.ScaleX,
                ZoomScaleY = PlayerScale.ScaleY,
                Denoise = DenoiseCheck.IsChecked ?? false,
                DynamicContrast = DynamicContrastCheck.IsChecked ?? false,

                AdaptiveDarkBoost = AdaptiveDarkBoostCheck.IsChecked ?? false,
                AdaptiveDarkBoostStrength = AdaptiveDarkBoostSlider.Value,

                CompareViewMode = CompareModeCombo.SelectedIndex,
                SuperResolutionScale = (SuperResolutionCombo.SelectedItem is ComboBoxItem srItem &&
                    float.TryParse((string)srItem.Tag, System.Globalization.CultureInfo.InvariantCulture, out float srScale))
                    ? srScale : 1f,
                DnnSuperResolution = SuperResolutionCombo.SelectedItem is ComboBoxItem srDnnItem &&
                    (string)srDnnItem.Tag == "dnn",
                DnnWaitForBuild = DnnWaitForBuildCheck.IsChecked ?? true,
                DnnModelFileName = DnnModelCombo.SelectedItem is ComboBoxItem dnnModelItem
                    ? (string)dnnModelItem.Tag : null,

                // プリセット
                Presets = new List<PresetSettings>(_presets),
            };

            File.WriteAllText(ConfigPath,
                JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
        }

        // ─────────────────────────────────────────────────────────────────
        // 外部からの動画読み込み（コマンドライン引数 / 関連付け）
        // ─────────────────────────────────────────────────────────────────
        public void LoadVideoFromArg(string path) => LoadVideo(path);

        // ─────────────────────────────────────────────────────────────────
        // 動画読み込み共通処理
        // ─────────────────────────────────────────────────────────────────
        private void LoadVideo(string path, double seekSeconds = 0)
        {
            Trace($"LoadVideo: {path} seek={seekSeconds}");

            // フォルダが渡された場合（ドラッグ&ドロップ／コマンドライン引数）は、
            // その中を自然順に再帰探索して最初に見つかる動画ファイルを開く。
            if (Directory.Exists(path))
            {
                string? first = FindFirstVideoRecursive(path);
                if (first == null)
                {
                    Trace($"LoadVideo: フォルダ内に動画ファイルが見つからない: {path}");
                    StatusText.Text = "フォルダ内に動画ファイルが見つかりません";
                    return;
                }
                path = first;
                Trace($"LoadVideo: フォルダを解決 -> {path}");
            }

            try
            {
                // 特殊再生（自動コマ送り/スロー）状態はファイル単位で持ち回さない。
                // 次ファイルへ切り替える際は常にノーマル速度へ戻す。
                if (_isAutoFraming) StopAutoFrame();
                Player.SpeedRatio = 1.0;
                SpeedSlider.Value = 1.0;
                VideoCodecLabel.Text = "";
                AudioCodecLabel.Text = "";
                AudioChannelLabel.Text = "";
                _chapterSeconds = new List<double>();
                ChapterTicksCanvas.Children.Clear();

                Player.LoadedBehavior = MediaState.Stop; // 停止状態に明示固定
                Player.Source = null;

                DropHint.Visibility = Visibility.Collapsed;

                // 2. ソースの割り当て
                // ここでLoadedBehaviorをManualにすると、内部で再生準備のみが非同期に行われる
                Player.LoadedBehavior = MediaState.Manual;
                Player.Source = new Uri(path);
                _lastFilePath = path;
                FileNameText.Text = Path.GetFileName(path);

                // 3. 次のUIスレッドの処理（＝デコード準備完了）を待つため、DispatcherPriority.Loaded を使用
                // Background よりも優先度を高くし、読み込みが「完了」した瞬間に乗せる
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (Player.NaturalVideoWidth >= 1920)
                        {
                            PlayerScale.ScaleX = 2.0;
                            PlayerScale.ScaleY = 2.0;
                        }
                        else
                        {
                            // それ以外はリセット（または必要に応じて別の初期値）
                            PlayerScale.ScaleX = 1.0;
                            PlayerScale.ScaleY = 1.0;
                        }
                        Player.Play();
                        _isPlaying = true;
                        UpdatePlayIcon();
                        _timer.Start();

                        if (seekSeconds > 0)
                        {
                            Player.Position = TimeSpan.FromSeconds(seekSeconds);
                        }
                    }
                    catch (Exception ex)
                    {
                        // ここでエラーが出ればログへ書き出す
                        string logPath = AppLogPaths.GetPath("play_error.txt");
                        File.AppendAllText(logPath, $"{DateTime.Now} | Retry-Play Error: {ex.Message}{Environment.NewLine}", new System.Text.UTF8Encoding(false));
                    }
                }), DispatcherPriority.Loaded); // ここを Background から Loaded に変更

                // シーク（MediaOpened 後に行う必要があるため一時保存）
                _pendingSeek = seekSeconds;
                Trace("LoadVideo: source set, pending seek queued");
            }
            catch (Exception ex)
            {
                Trace($"LoadVideo EXCEPTION: {ex}");
            }
        }

        private double _pendingSeek = 0;

        private async void Player_MediaOpened(object sender, RoutedEventArgs e)
        {
            Trace($"MediaOpened: {Player.Source} {Player.NaturalVideoWidth}x{Player.NaturalVideoHeight} dur={Player.NaturalDuration}");
            ApplyLayout();
            Player.SpeedRatio = SpeedSlider.Value;

            // 新しいファイルを開いたので、旧ファイル用にビルド中/ビルド済みだったDNNエンジンは
            // 手放し新ファイル用に作り直す（旧ファイルのビルドが新ファイルのビルドを数分間
            // ブロックしてしまう不具合の対策。TensorRTのネイティブビルドは中断できないため
            // 旧ビルドはバックグラウンドで走り続けるが、新ファイル側は別ロックになりブロックされない）
            Player.ResetDnnEngineForNewFile();

            // 動画詳細情報の取得と表示
            if (Player.Source?.LocalPath != null)
                AnalyzeAndShowMediaInfo(Player.Source.LocalPath);

            // 前回位置へシーク
            if (_pendingSeek > 0 && Player.NaturalDuration.HasTimeSpan)
            {
                Player.Position = TimeSpan.FromSeconds(
                    Math.Min(_pendingSeek, Player.NaturalDuration.TimeSpan.TotalSeconds - 1));
                _pendingSeek = 0;
            }

            // 動画情報タブ更新
            UpdateVideoInfo();

            // DNNモード選択中に解像度の異なるファイルを開いた場合、「待ってから再生」設定なら
            // ライブ切替時と同じく一時停止→ビルド待ちにする（未対応だと常にバックグラウンド版
            // ＝等倍のまま再生継続になり、設定と挙動が食い違って見えていた）
            if (SuperResolutionCombo.SelectedItem is ComboBoxItem srItem && (string)srItem.Tag == "dnn" &&
                DnnWaitForBuildCheck.IsChecked == true && !Player.IsDnnReadyForCurrentResolution)
            {
                await EnableDnnSuperResolutionAsync();
            }
        }

        // MediaInfoNative で詳細解析
        private void AnalyzeAndShowMediaInfo(string path)
        {
            try
            {
                var mi = new MediaInfoNative(path);
                if (!mi.Success)
                {
                    Trace($"MediaInfo: failed for {path}");
                    _mediaInfo?.Dispose();
                    _mediaInfo = null;
                    UpdateCodecStatusBar();
                    return;
                }

                // フレームレート自動設定
                double fps = mi.VideoFrameRate;
                if (fps > 0)
                {
                    _frameIntervalMs = 1000.0 / fps;
                    Trace($"MediaInfo: fps={fps} -> frameIntervalMs={_frameIntervalMs:F2}");
                    UpdateFrameRateCombo(fps);
                }

                // 古いインスタンスを破棄して新しいものを保持
                _mediaInfo?.Dispose();
                _mediaInfo = mi;
                UpdateVideoInfo();
                UpdateCodecStatusBar();
            }
            catch (Exception ex)
            {
                Trace($"AnalyzeAndShowMediaInfo EXCEPTION: {ex.Message}");
            }
        }

        // コントロールバーのH/W表示の隣に、PotPlayerのような映像/音声コーデック略称を表示する。
        // MediaInfoNativeの解析が終わるたびに（AnalyzeAndShowMediaInfoから）呼ばれる。
        private void UpdateCodecStatusBar()
        {
            if (_mediaInfo == null || !_mediaInfo.Success)
            {
                VideoCodecLabel.Text = "";
                AudioCodecLabel.Text = "";
                AudioChannelLabel.Text = "";
                return;
            }

            VideoCodecLabel.Text = _mediaInfo.VideoCodec ?? "";
            AudioCodecLabel.Text = _mediaInfo.AudioCodec ?? "";
            int ch = _mediaInfo.AudioChannelCount;
            AudioChannelLabel.Text = ch switch
            {
                1 => "1.0",
                2 => "2.0",
                6 => "5.1",
                8 => "7.1",
                _ => ch > 0 ? $"{ch}ch" : ""
            };
        }

        private MediaInfoNative? _mediaInfo = null;

        private void UpdateFrameRateCombo(double fps)
        {
            // ComboBoxのfps選択を実際のfpsに近いものに更新
            if (FrameRateCombo == null) return;
            double[] candidates = { 1, 2, 5, 10, 15, 24, 30 };
            double best = candidates.OrderBy(c => Math.Abs(c - fps)).First();
            foreach (ComboBoxItem item in FrameRateCombo.Items)
            {
                if (double.TryParse(item.Tag?.ToString(), out double v) && v == best)
                {
                    FrameRateCombo.SelectedItem = item;
                    break;
                }
            }
        }
        // XAML側で <MediaElement x:Name="Player" MediaEnded="Player_MediaEnded" ... /> と設定されている前提です。
        private void Player_MediaEnded(object sender, RoutedEventArgs e)
        {
            if (LoopCheck.IsChecked == true)
            {
                Player.Position = TimeSpan.Zero;
                Player.Play();
            }
            else
            {
                // フォルダ内の次のファイルを自動再生するか（設定でOFFにできる）
                if (!(AutoPlayNextCheck.IsChecked ?? true) || !PlayNextVideoInFolder())
                {
                    _isPlaying = false;
                    UpdatePlayIcon();
                    _timer.Stop();
                }
            }
        }

        private bool PlayNextVideoInFolder()
        {
            if (string.IsNullOrEmpty(Player.Source?.LocalPath)) return false;
            string? nextPath = FindAdjacentVideo(Player.Source.LocalPath, +1);
            if (nextPath == null) return false;
            LoadVideo(nextPath);
            return true;
        }

        // ─────────────────────────────────────────────────────────────────
        // タイマー（シークバー / 時刻更新）
        // ─────────────────────────────────────────────────────────────────
        private void Timer_Tick(object? sender, EventArgs e)
        {
            if (!Player.NaturalDuration.HasTimeSpan) return;
            double total = Player.NaturalDuration.TimeSpan.TotalSeconds;
            if (total <= 0) return;

            double pos = Player.Position.TotalSeconds;
            string timeStr = $"{Fmt(Player.Position)} / {Fmt(Player.NaturalDuration.TimeSpan)}";

            if (!_isDragging)
            {
                SeekBar.Maximum = total;
                SeekBar.Value = pos;
                TimeDisplay.Text = timeStr;
            }
            if (!_isOsdDragging)
            {
                OsdSeekBar.Maximum = total;
                OsdSeekBar.Value = pos;
                OsdTimeDisplay.Text = timeStr;
            }
        }

        private static string Fmt(TimeSpan ts)
            => ts.TotalHours >= 1
               ? ts.ToString(@"h\:mm\:ss")
               : ts.ToString(@"m\:ss");

        // ─────────────────────────────────────────────────────────────────
        // 再生コントロール
        // ─────────────────────────────────────────────────────────────────
        private void PlayPause_Click(object sender, RoutedEventArgs e) => TogglePlayPause();

        private void TogglePlayPause()
        {
            if (_isPlaying)
            {
                Player.Pause();
                _isPlaying = false;
                _timer.Stop();
            }
            else
            {
                Player.Play();
                _isPlaying = true;
                _timer.Start();
            }
            UpdatePlayIcon();
        }

        private void UpdatePlayIcon()
        {
            // Play ▶ / Pause ⏸ のパスデータを切り替え
            if (PlayIcon is System.Windows.Shapes.Path p)
            {
                p.Data = Geometry.Parse(
                    _isPlaying
                        ? "M4,3 H8 V17 H4 Z M12,3 H16 V17 H12 Z"   // Pause
                        : "M5,3 L19,10 L5,17 Z");                     // Play
            }
            // ここを追加：全画面OSDの再生/一時停止アイコンも同じ状態に合わせる
            if (OsdPlayIcon is System.Windows.Shapes.Path op)
            {
                op.Data = Geometry.Parse(
                    _isPlaying
                        ? "M4,3 H8 V17 H4 Z M12,3 H16 V17 H12 Z"
                        : "M5,3 L19,10 L5,17 Z");
            }
        }

        private void Stop_Click(object sender, RoutedEventArgs e)
        {
            Player.Stop();
            _timer.Stop();
            _isPlaying = false;
            UpdatePlayIcon();
            SeekBar.Value = 0;
            TimeDisplay.Text = "0:00 / 0:00";
            StatusText.Text = "";
        }

        private void Rewind_Click(object sender, RoutedEventArgs e)
            => Player.Position -= TimeSpan.FromSeconds(10);

        private void FastForward_Click(object sender, RoutedEventArgs e)
            => Player.Position += TimeSpan.FromSeconds(10);

        // ─────────────────────────────────────────────────────────────────
        // 音量
        // ─────────────────────────────────────────────────────────────────
        private void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!_isMuted)
                Player.Volume = VolumeSlider.Value;
        }

        private void Mute_Click(object sender, RoutedEventArgs e)
        {
            _isMuted = !_isMuted;
            if (_isMuted)
            {
                _prevVolume = VolumeSlider.Value;
                Player.Volume = 0;
            }
            else
            {
                Player.Volume = _prevVolume;
                VolumeSlider.Value = _prevVolume;
            }
        }

        // ─────────────────────────────────────────────────────────────────
        // シークバー
        // ─────────────────────────────────────────────────────────────────
        // クリックした瞬間に即シーク（Thumbを掴む前でも反応）
        private void SeekBar_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not Slider sl || !Player.NaturalDuration.HasTimeSpan) return;
            double pct = Math.Clamp(e.GetPosition(sl).X / sl.ActualWidth, 0, 1);
            double t = sl.Maximum * pct;
            sl.Value = t;
            Player.Position = TimeSpan.FromSeconds(t);
        }
        // 実測FPS: Player.FrameDisplayed（実際に画面へ表示されたフレーム）を1秒集計して表示。
        // DNN超解像の性能改善効果を数値で確認できるようにするための計測用。
        private void OnFrameDisplayedForFps()
        {
            _actualFrameCount++;
            if (_fpsStopwatch.ElapsedMilliseconds >= 1000)
            {
                double fps = _actualFrameCount * 1000.0 / _fpsStopwatch.ElapsedMilliseconds;
                ActualFpsLabel.Text = $"{fps:F1}fps";
                _actualFrameCount = 0;
                _fpsStopwatch.Restart();
            }
        }

        private async void DnnModel_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (DnnModelCombo.SelectedItem is ComboBoxItem item)
            {
                Player.DnnModelFileName = (string)item.Tag;
                UpdateDnnComboLabel();

                // DNNが選択中の場合のみ、モデル切替もライブ切替と同じ「待つ/しない」設定を適用する
                // （以前はDnnWaitForBuildCheckがモデル切替時には無視されていた）。
                if (SuperResolutionCombo.SelectedItem is ComboBoxItem srItem && (string)srItem.Tag == "dnn" &&
                    DnnWaitForBuildCheck.IsChecked == true)
                {
                    await EnableDnnSuperResolutionAsync();
                }
            }
        }

        // TensorRTエンジンで実際に再生中かどうかをStatusTextへ反映する（黄色）。
        // DNNが無効、またはビルド未完了（現在解像度でIsDnnReadyForCurrentResolution=false）の
        // 場合は空にする。ビルド中（赤）の表示はDnnBuildStateChanged側が別途担当する。
        private void UpdateDnnStatusText()
        {
            if (Player.DnnSuperResolutionEnabled && Player.IsDnnReadyForCurrentResolution)
            {
                StatusText.Text = "TensorRT Enable";
                StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
            }
            else
            {
                StatusText.Text = "Normal Playing";
                StatusText.Foreground = (Brush)FindResource("TextAccentCyan");
            }
        }

        // SuperResolutionCombo側の「DNN/TensorRT」項目に、実際に選択中のモデルの倍率
        // （ファイル名から自動解析されたもの）を反映する。DnnModelComboの選択が変わる
        // たびに呼ぶこと（モデルによって倍率が異なる＝2x/4x等が混在するため固定表示にできない）。
        private void UpdateDnnComboLabel()
        {
            DnnComboItem.Content = $"DNN/TensorRT（{Player.DnnScale}倍）";
        }

        private void SeekBar_DragStarted(object sender, DragStartedEventArgs e)
        {
            _isDragging = true;
            _frameStepPosValid = false; // ここを追加：シークバー操作後はコマ送りの論理位置を取り直す
            // StepToVideoOnlyAsyncは「音声は一時停止済み」前提のため、ドラッグ中に
            // 再生中のままだと音声だけ実時間で進み続け、位置の連打書き換えで
            // 早送りパラパラ再生のようになってしまう。ここで確実に一時停止する。
            _wasPlayingBeforeSeekDrag = _isPlaying;
            if (_isPlaying)
            {
                Player.Pause();
                _isPlaying = false;
                UpdatePlayIcon();
                _timer.Stop();
            }
        }

        private async void SeekBar_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            _dragCompleting = true;
            // 直前のライブシーク(StepToVideoOnlyAsync)がまだ処理中の場合、その後始末の
            // _engine.Pause()がこの後のPlay()を追い越して実行され、映像だけ再度一時停止
            // してしまうことがあるため、完全に終わるのを待ってから本シークへ移行する。
            while (_seekLiveBusy)
                await Task.Delay(15);

            // ここは「投げっぱなしSeek+即Play」ではなく、ドラッグ中のライブプレビューと同じ
            // StepToVideoOnlyAsyncで実際に目標フレームへ追いついたことを確認してからPlay()する。
            // 投げっぱなしだと音声だけ即座に新位置から再生が始まり、映像はキーフレームからの
            // 追いつきデコード中（追いつくまで無表示）のため、GOPが大きい素材で追いつきが遅れると
            // 音声だけ先に進んで「キーフレーム寄りに引っ張られたような着地ズレ」になっていた。
            // ライブプレビュー用の500msでは大きいGOPで追いつき切らないことがあるため、
            // 最終着地は精度優先でタイムアウトを長めに取る。
            var target = TimeSpan.FromSeconds(SeekBar.Value);
            await Player.StepToVideoOnlyAsync(target, timeoutMs: 2000);

            _isDragging = false;
            _dragCompleting = false;
            if (_wasPlayingBeforeSeekDrag)
            {
                Player.Play();
                _isPlaying = true;
                UpdatePlayIcon();
                _timer.Start();
            }
        }

        // ドラッグ中はThumb移動のたびに映像だけ即シーク（音声には触れない）。
        // 前回のシークが終わっていない間に来た移動要求は最新値だけ残して間引く。
        private async void SeekBar_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!_isDragging || _dragCompleting || !Player.NaturalDuration.HasTimeSpan) return;
            await RequestLiveSeekAsync(SeekBar.Value);
        }

        private async Task RequestLiveSeekAsync(double seconds)
        {
            _seekLivePendingSeconds = seconds;
            if (_seekLiveBusy) return;
            _seekLiveBusy = true;
            try
            {
                while (_seekLivePendingSeconds is double target)
                {
                    _seekLivePendingSeconds = null;
                    // ドラッグ中は精度より速さ優先の軽量プレビュー（直近キーフレームを即表示）。
                    // 正確な1枚への合わせ込みはDragCompleted側のStepToVideoOnlyAsyncで行う。
                    await Player.FastSeekPreviewAsync(TimeSpan.FromSeconds(target));
                }
            }
            finally
            {
                _seekLiveBusy = false;
            }
        }

        private void SeekBar_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is not Slider sl || !Player.NaturalDuration.HasTimeSpan) return;
            double pct = Math.Clamp(e.GetPosition(sl).X / sl.ActualWidth, 0, 1);
            double t = sl.Maximum * pct;
            sl.Value = t;
            Player.Position = TimeSpan.FromSeconds(t);
        }
        private void SeekBar_MouseMove(object sender, MouseEventArgs e)
        {
            double width = SeekBar.ActualWidth;
            if (!Player.NaturalDuration.HasTimeSpan || width <= 0) { SeekPreviewPopup.IsOpen = false; return; }
            double ratio = Math.Clamp(e.GetPosition(SeekBar).X / width, 0, 1);
            double total = Player.NaturalDuration.TimeSpan.TotalSeconds;
            SeekPreviewText.Text = Fmt(TimeSpan.FromSeconds(ratio * total));

            SeekPreviewPopup.IsOpen = true;
            var popupChild = (FrameworkElement)SeekPreviewPopup.Child;
            popupChild.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double halfW = popupChild.DesiredSize.Width / 2;
            double cursorX = e.GetPosition(SeekBar).X;
            SeekPreviewPopup.HorizontalOffset = Math.Clamp(cursorX - halfW, 0, Math.Max(0, width - halfW * 2));
        }

        private void SeekBar_MouseLeave(object sender, MouseEventArgs e)
        {
            SeekPreviewPopup.IsOpen = false;
        }

        // ─────────────────────────────────────────────────────────────────
        // ドラッグ＆ドロップ
        // ─────────────────────────────────────────────────────────────────
        private void Window_Drop(object sender, DragEventArgs e)
        {
            // メインモードとドラレコモードは完全に別UIのため、ドラレコモード中は
            // ウィンドウ全体に配線されているこのDropハンドラ（this.Drop += Window_Drop）
            // からの再生開始を無効化する。
            if (_isDashcamMode) return;

            DragGlow.Visibility = Visibility.Collapsed;
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                var files = (string[])e.Data.GetData(DataFormats.FileDrop);
                if (files?.Length > 0) LoadVideo(files[0]);
            }
            e.Handled = true; // VideoAreaとWindowの両方に配線されているため、バブルして2重にLoadVideoされるのを防ぐ
        }

        private void Window_DragOver(object sender, DragEventArgs e)
        {
            if (_isDashcamMode)
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
                return;
            }

            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
                ? DragDropEffects.Copy : DragDropEffects.None;
            DragGlow.Visibility = Visibility.Visible;
            e.Handled = true;
        }

        // ─────────────────────────────────────────────────────────────────
        // ファイルを開く
        // ─────────────────────────────────────────────────────────────────
        private void OpenFile_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = VideoOpenFileDialogFilter,
                Title = "動画ファイルを開く"
            };
            if (dlg.ShowDialog() == true)
                LoadVideo(dlg.FileName);
        }

        // ─────────────────────────────────────────────────────────────────
        // 回転
        // ─────────────────────────────────────────────────────────────────
        // 左右反転(H)の状態。反転はPlayerのRenderTransform（回転前＝動画自身の座標系）で掛かるため、
        // 90°/270°回転中にScaleXを反転すると画面上では上下反転になってしまう。
        // 画面基準の左右反転になるよう、90°/270°のときは動画の縦軸(ScaleY)側で反転する。
        private bool _flipH;

        private void ApplyFlipTransform()
        {
            if (PlayerFlipTransform == null) return;
            if (_currentRotation == 90 || _currentRotation == 270)
            {
                PlayerFlipTransform.ScaleX = 1;
                PlayerFlipTransform.ScaleY = _flipH ? -1 : 1;
            }
            else
            {
                PlayerFlipTransform.ScaleX = _flipH ? -1 : 1;
                PlayerFlipTransform.ScaleY = 1;
            }
        }

        private void Rotate_Click(object sender, RoutedEventArgs e)
        {
            double before = _currentRotation;
            _currentRotation = (_currentRotation + 90) % 360;
            PlayerRotation.Angle = _currentRotation;
            Player.DisplayRotation = _currentRotation;
            ApplyFlipTransform(); // ここを追加：回転が変わったら、左右反転を画面基準のまま保つよう適用軸を切り替える
            Trace($"Rotate: {before}° -> {_currentRotation}° (PlayerRotation.Angle actual={PlayerRotation.Angle}°)");
            if (Player.NaturalVideoWidth > 0)
            {
                ResizeToVideo();
                Trace($"Rotate: ResizeToVideo applied. WindowSize={this.Width:F0}x{this.Height:F0}");
            }
        }

        // ─────────────────────────────────────────────────────────────────
        // ズーム
        // ─────────────────────────────────────────────────────────────────
        private void Player_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            double f = e.Delta > 0 ? 1.1 : 0.9;
            PlayerScale.ScaleX = Math.Clamp(PlayerScale.ScaleX * f, 0.2, 5.0);
            PlayerScale.ScaleY = Math.Clamp(PlayerScale.ScaleY * f, 0.2, 5.0);
        }

        private void ZoomReset_Click(object sender, RoutedEventArgs e)
        {
            PlayerScale.ScaleX = 1.0;
            PlayerScale.ScaleY = 1.0;
        }

        // ─────────────────────────────────────────────────────────────────
        // レイアウト計算
        // ─────────────────────────────────────────────────────────────────
        private void Mode_Checked(object sender, RoutedEventArgs e) => ApplyLayout();

        private void ApplyLayout()
        {
            if (Player.NaturalVideoWidth == 0) return;

            if (ForceVerticalMode?.IsChecked == true)
            {
                _currentRotation = 0;
                PlayerRotation.Angle = 0;
                Player.DisplayRotation = 0;
                ApplyFlipTransform(); // ここを追加
            }
            ResizeToVideo();
        }

        private bool _resizingProgrammatically = false;

        // 手動でウィンドウをドラッグリサイズした際、片辺だけを動かした場合は
        // もう片方をアスペクト比維持で自動追従させる（横方向の黒帯を自動解消）
        private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_resizingProgrammatically) return;
            if (_isFullScreen || _isDashcamFullScreen) return; // 全画面中は動画に合わせたウィンドウ調整をしない
            if (Player == null || Player.NaturalVideoWidth <= 0) return;
            if (this.WindowState != WindowState.Normal) return;
            if (!(FitWindowToVideoCheck.IsChecked ?? true)) return; // OFF時は自由な比率でリサイズさせる

            double dispRatio = (_currentRotation == 90 || _currentRotation == 270)
                ? (double)Player.NaturalVideoHeight / Player.NaturalVideoWidth
                : (double)Player.NaturalVideoWidth / Player.NaturalVideoHeight;

            _resizingProgrammatically = true;
            try
            {
                if (e.WidthChanged && !e.HeightChanged)
                {
                    this.Height = Math.Max(this.MinHeight, e.NewSize.Width / dispRatio);
                }
                else if (e.HeightChanged && !e.WidthChanged)
                {
                    this.Width = Math.Max(this.MinWidth, e.NewSize.Height * dispRatio);
                }
                // 角ドラッグ等で両辺同時に変わった場合は、ユーザー操作をそのまま尊重する
            }
            finally
            {
                _resizingProgrammatically = false;
            }
        }

        private void ResizeToVideo()
        {
            // 【今回追加】ドラレコモード中、通常モードPlayerは非表示のバックグラウンド状態で
            // ファイルを保持していることがある（AudioBackend/HardwareAcceleration等の設定変更で
            // 現在ファイルを再オープンするPlayer_MediaOpened→ApplyLayout()→ResizeToVideo()の
            // 経路がその例）。ここにガードが無かったため、非表示のPlayerが持つ動画のアスペクト比
            // （例: 640x480）でウィンドウ全体がリサイズされてしまい、実際に表示中のDashcamView
            // （Front/Rear、通常16:9）側と縦横比が食い違って黒帯が出る不具合になっていた
            // （trace.log: containerのアスペクト比がratioと食い違ったまま固定されるのを確認）。
            // DashcamView_RequestWindowFit()側は同種のガードを既に持っている。
            if (_isDashcamMode) return;
            if (_isFullScreen) return; // 全画面中（ファイル送りなど）にウィンドウを動画サイズへ戻してしまわない
            if (Player.NaturalVideoWidth == 0 || Player.NaturalVideoHeight == 0) return;
            if (!(FitWindowToVideoCheck.IsChecked ?? true)) return; // OFF時はウィンドウサイズを自動変更しない

            double vw = Player.NaturalVideoWidth;
            double vh = Player.NaturalVideoHeight;

            // 90 / 270 度の場合は縦横反転
            double dispRatio = (_currentRotation == 90 || _currentRotation == 270)
                ? vh / vw
                : vw / vh;

            // タスクバーを除いた最大利用可能領域を取得
            double waWidth = SystemParameters.WorkArea.Width;
            double waHeight = SystemParameters.WorkArea.Height;

            // 利用可能な高さを基準に幅を算出し、画面幅をはみ出す場合のみ幅基準に切り替える。
            // （旧ロジックは「現在の幅」を基準にしていたため、回転前の狭い幅がそのまま残り、
            //   回転後に物理的な縦サイズを最大限使い切れなかった）
            double newH = waHeight;
            double newW = newH * dispRatio;
            if (newW > waWidth)
            {
                newW = waWidth;
                newH = newW / dispRatio;
            }

            if (newH < 300) { newH = 300; newW = newH * dispRatio; }

            this.Width = newW;
            this.Height = newH;
            EnsureOnScreen();
        }

        private void EnsureOnScreen()
        {
            double sw = SystemParameters.PrimaryScreenWidth;
            double sh = SystemParameters.PrimaryScreenHeight;

            // 【今回修正】以前はWidth/Heightを独立にクランプしており、ResizeToVideo()/
            // DashcamView_RequestWindowFit()が縦横比を保って計算した直後にここで比率を
            // 崩し、動画エリアに黒帯が出る不具合の再発ポイントになっていた
            // （DashcamView_RequestWindowFit側で一度直したのと同じ種類のバグが
            //  ここに残っていた）。縦横比を保ったまま、はみ出す倍率で一括縮小する。
            double scale = Math.Min(this.Width > 0 ? sw / this.Width : 1.0, this.Height > 0 ? sh / this.Height : 1.0);
            if (scale < 1.0)
            {
                this.Width *= scale;
                this.Height *= scale;
            }

            if (this.Left < 0) this.Left = 0;
            if (this.Top < 0) this.Top = 0;
            if (this.Left + this.Width > sw) this.Left = sw - this.Width;
            if (this.Top + this.Height > sh) this.Top = sh - this.Height;
        }

        private void CenterOnScreen()
        {
            this.Left = (SystemParameters.PrimaryScreenWidth - this.Width) / 2;
            this.Top = (SystemParameters.PrimaryScreenHeight - this.Height) / 2;
        }

        private void CenterWindow_Click(object sender, RoutedEventArgs e) => CenterOnScreen();

        // ─────────────────────────────────────────────────────────────────
        // 再生速度
        // ─────────────────────────────────────────────────────────────────
        private void Speed_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (SpeedLabel == null || Player == null) return;
            // _isAutoFraming中はStartAutoFrameがSpeedRatioを管理するためスキップ
            double v = Math.Round(SpeedSlider.Value * 10) / 10.0;
            SpeedLabel.Text = $"{v:F1}×";
            if (!_isAutoFraming)
                Player.SpeedRatio = Math.Clamp(v, 0.1, 4.0);
            Trace($"Speed_Changed: {v}");
        }

        // ─────────────────────────────────────────────────────────────────
        // エフェクト（AVEngine内でBGRAバッファへ直接適用。次フレームから即反映）
        // ─────────────────────────────────────────────────────────────────
        private void Effect_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            UpdateEffectLabels();
            Player.Contrast = ContrastSlider.Value;
            Player.Saturation = SaturationSlider.Value;
            Player.Gamma = GammaSlider.Value;
        }

        private void Sharpness_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (SharpnessLabel != null) SharpnessLabel.Text = $"{SharpnessSlider.Value:0.0}";
            Player.SharpAmount = (float)SharpnessSlider.Value;
        }

        private void ColorMatrix_Changed(object sender, RoutedEventArgs e)
        {
            Player.ColorMatrixMode = (ColorMatrixCheck.IsChecked ?? false) ? 1 : 0;
        }

        // ─────────────────────────────────────────────────────────────────
        // 画面フィット（黒帯なし）・アスペクト比・デインターレース
        // ─────────────────────────────────────────────────────────────────
        private void ScaleMode_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (ScaleModeCombo.SelectedItem is ComboBoxItem item
                && Enum.TryParse<VerticalPlayer.Media.VideoScaleMode>((string)item.Tag, out var mode))
            {
                Player.ScaleMode = mode;
            }
        }

        private void AspectMode_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (AspectModeCombo.SelectedItem is ComboBoxItem item
                && Enum.TryParse<VerticalPlayer.Media.VideoAspectMode>((string)item.Tag, out var mode))
            {
                Player.AspectMode = mode;
            }
        }

        private void Deinterlace_Changed(object sender, RoutedEventArgs e)
        {
            Player.Deinterlace = DeinterlaceCheck.IsChecked ?? false;
            DashcamView.Deinterlace = DeinterlaceCheck.IsChecked ?? false; // ドラレコモード側のFront/Rearにも同じ設定を反映する
        }

        private void Denoise_Changed(object sender, RoutedEventArgs e)
        {
            Player.Denoise = DenoiseCheck.IsChecked ?? false;
            DashcamView.Denoise = DenoiseCheck.IsChecked ?? false; // ドラレコモード側のFront/Rearにも同じ設定を反映する

            if (Player.Source != null)
            {
                // HW/SW切替と同じ「現在位置・再生状態を保持したまま再オープン」方式。
                // デノイズは再生中スレッドの途中で動的に切り替えず、常に再オープンで反映する。
                var pos = Player.Position;
                bool wasPlaying = _isPlaying;
                var src = Player.Source;
                Trace($"Denoise_Changed: requested={Player.Denoise} - 現在のファイルを再オープンして即時反映 pos={pos}");
                Player.Source = src;
                Player.Position = pos;
                if (wasPlaying) { Player.Play(); _isPlaying = true; } else { _isPlaying = false; }
            }
            else
            {
                Trace($"Denoise_Changed: requested={Player.Denoise}（次に開くファイルから適用）");
            }
        }

        private void DynamicContrast_Changed(object sender, RoutedEventArgs e)
        {
            // GPU Compute Shaderのみで完結する後段処理のため、デコードスレッドには一切触れない。
            // H/W・デノイズと違い再オープンは不要で、ライブに即時反映される。
            Player.DynamicContrast = DynamicContrastCheck.IsChecked ?? false;
            DashcamView.DynamicContrast = DynamicContrastCheck.IsChecked ?? false; // ドラレコモード側のFront/Rearにも同じ設定を反映する
        }
        private void AdaptiveDarkBoost_Changed(object sender, RoutedEventArgs e)
        {
            bool on = AdaptiveDarkBoostCheck.IsChecked ?? false;
            if (Player != null) Player.AdaptiveDarkBoost = on;
            if (DashcamView != null) DashcamView.AdaptiveDarkBoost = on; // ドラレコ側のFront/Rearにも反映
        }

        private void AdaptiveDarkBoostSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (AdaptiveDarkBoostLabel != null) AdaptiveDarkBoostLabel.Text = $"{AdaptiveDarkBoostSlider.Value:0.00}";
            if (Player != null) Player.AdaptiveDarkBoostStrength = AdaptiveDarkBoostSlider.Value;
            if (DashcamView != null) DashcamView.AdaptiveDarkBoostStrength = AdaptiveDarkBoostSlider.Value;
        }

        private async void SuperResolution_Changed(object sender, SelectionChangedEventArgs e)
        {
            // こちらもGPU完結の後段処理のため再オープン不要（ライブ切替）。
            if (SuperResolutionCombo.SelectedItem is not ComboBoxItem item) return;
            string tag = (string)item.Tag;
            if (tag == "dnn")
            {
                if (DnnWaitForBuildCheck.IsChecked == true)
                    await EnableDnnSuperResolutionAsync();
                else
                    Player.DnnSuperResolutionEnabled = true; // バックグラウンドビルド（等倍表示のまま継続）
            }
            else if (float.TryParse(tag, System.Globalization.CultureInfo.InvariantCulture, out float scale))
            {
                Player.DnnSuperResolutionEnabled = false;
                Player.SuperResolutionScale = scale;
                UpdateDnnStatusText();
            }
        }

        // DNNへのライブ切替: 既にビルド済みの解像度なら待たずに即切替。未ビルドの場合は
        // 一時停止してオーバーレイ表示（StatusText）を出し、ビルド完了を待ってから再生再開する
        // （ビルド中に低解像度のまま再生し続けると「今どちらの画質か分かりにくい」ため）。
        private async Task EnableDnnSuperResolutionAsync()
        {
            // 動画が未オープン（解像度0x0）の場合はビルドしようがないため、
            // フラグだけ立てて実際のビルドはMediaOpened後に回す
            // （起動時のRestoreSettingsによるコンボ初期化がSelectionChangedを誤発火させ、
            // 0x0でビルドを試みて失敗し、その後始末が別解像度の正常なビルドを巻き添えで
            // 破棄してしまう不具合があったため、ここで確実にガードする）。
            if (Player.NaturalVideoWidth <= 0 || Player.NaturalVideoHeight <= 0)
            {
                Player.DnnSuperResolutionEnabled = true;
                return;
            }

            if (Player.IsDnnReadyForCurrentResolution)
            {
                Player.DnnSuperResolutionEnabled = true;
                UpdateDnnStatusText();
                return;
            }

            bool wasPlaying = _isPlaying;
            if (_isPlaying) { Player.Pause(); _isPlaying = false; UpdatePlayIcon(); _timer.Stop(); }

            StatusText.Text = "超解像エンジンをビルド中…（初回のみ、数十秒かかることがあります）";
            StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30));
            bool ok = await Player.PrebuildDnnSuperResolutionAsync();

            Player.DnnSuperResolutionEnabled = ok;
            if (ok)
            {
                UpdateDnnStatusText();
            }
            else
            {
                // 失敗時は無限に黒画面/低解像度のままにしないよう「なし」へ戻す（これが
                // SuperResolution_Changedを同期発火させ黄色ステータスを一旦クリアするため、
                // 失敗メッセージは必ずその後に設定して上書きされないようにする）。
                SuperResolutionCombo.SelectedIndex = 0;
                StatusText.Text = "DNN超解像エンジンの初期化に失敗しました（Lanczos版のままです）";
                StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30));
            }

            if (wasPlaying) { Player.Play(); _isPlaying = true; UpdatePlayIcon(); _timer.Start(); }
        }

        private void CompareMode_Changed(object sender, SelectionChangedEventArgs e)
        {
            // GPU完結の後段処理のため再オープン不要（ライブ切替）。
            if (CompareModeCombo.SelectedItem is ComboBoxItem item &&
                int.TryParse((string)item.Tag, out int mode))
            {
                Player.CompareViewMode = mode;
            }
        }

        // ─────────────────────────────────────────────────────────────────
        // ハードウェアアクセラレーション設定（次に開くファイルから適用）
        // ─────────────────────────────────────────────────────────────────
        private void HwAccel_Changed(object sender, RoutedEventArgs e)
        {
            Player.HardwareAcceleration = HwAccelCheck.IsChecked ?? false;

            DashcamView.HardwareAcceleration = HwAccelCheck.IsChecked ?? false; // ドラレコモード側のFront/Rearにも同じ設定を反映する

            if (Player.Source != null)
            {
                // 再生中のファイルにも即時反映するため、現在位置・再生状態を保持したまま開き直す
                var pos = Player.Position;
                bool wasPlaying = _isPlaying;
                var src = Player.Source;
                Trace($"HwAccel_Changed: requested={Player.HardwareAcceleration} - 現在のファイルを再オープンして即時反映 pos={pos}");
                Player.Source = src;
                Player.Position = pos;
                if (wasPlaying) { Player.Play(); _isPlaying = true; } else { _isPlaying = false; }
            }
            else
            {
                Trace($"HwAccel_Changed: requested={Player.HardwareAcceleration}（次に開くファイルから適用）");
            }
        }

        // ─────────────────────────────────────────────────────────────────
        // 音声出力バックエンド設定（次に開くファイルから適用。HwAccel_Changedと同じ即時反映方式）
        // ─────────────────────────────────────────────────────────────────
        private void AudioBackend_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (AudioBackendCombo.SelectedItem is not ComboBoxItem item
                || !Enum.TryParse<VerticalPlayer.AudioBackendKind>((string)item.Tag, out var backend))
                return;

            Player.AudioBackend = backend;
            DashcamView.AudioBackend = backend; // ドラレコモード側のFrontにも同じ設定を反映する（Rearは元々音声無し）

            if (Player.Source != null)
            {
                var pos = Player.Position;
                bool wasPlaying = _isPlaying;
                var src = Player.Source;
                Trace($"AudioBackend_Changed: requested={backend} - 現在のファイルを再オープンして即時反映 pos={pos}");
                Player.Source = src;
                Player.Position = pos;
                if (wasPlaying) { Player.Play(); _isPlaying = true; } else { _isPlaying = false; }
            }
            else
            {
                Trace($"AudioBackend_Changed: requested={backend}（次に開くファイルから適用）");
            }
        }

        // ─────────────────────────────────────────────────────────────────
        // パケット先読み（Stage1: Demux/Decode分離パイプライン）
        // ❗【今回変更】常時ON固定にした。設定・チェックボックスからは排除し、OFF時の分岐は廃止。
        // XAML側にまだPrefetchCheck/Prefetch_Changedの記述が残っている場合は、あわせて削除してください
        // （このメソッド自体は、削除し忘れたXAML側のイベント接続を壊さないよう残してあるだけの空実装）。
        // ─────────────────────────────────────────────────────────────────
        private void Prefetch_Changed(object sender, RoutedEventArgs e)
        {
            Player.PacketPrefetch = true;
        }

        // コントロールバーの[H/W]/[S/W]ボタン：設定パネルのチェックボックスをトグルするだけで、
        // 実際の再オープン処理はHwAccel_Changedに一本化する（表示はDecodeModeChangedで連動）。
        private void HwStatus_Click(object sender, RoutedEventArgs e)
        {
            HwAccelCheck.IsChecked = !(HwAccelCheck.IsChecked ?? false);
        }

        private void UpdateEffectLabels()
        {
            if (ContrastLabel != null) ContrastLabel.Text = $"{ContrastSlider.Value:+0.0;-0.0; 0.0}";
            if (SaturationLabel != null) SaturationLabel.Text = $"{SaturationSlider.Value:+0.0;-0.0; 0.0}";
            if (GammaLabel != null) GammaLabel.Text = $"{GammaSlider.Value:+0.0;-0.0; 0.0}";
        }

        private void ResetEffects_Click(object sender, RoutedEventArgs e)
        {
            ContrastSlider.Value = 0;
            SaturationSlider.Value = 0;
            GammaSlider.Value = 0;
            PlayerScale.ScaleX = 1.0;
            PlayerScale.ScaleY = 1.0;
            UpdateEffectLabels();
        }

        // ─────────────────────────────────────────────────────────────────
        // プリセット管理
        // ─────────────────────────────────────────────────────────────────
        private void SavePreset_Click(object sender, RoutedEventArgs e)
        {
            if (_presets.Count >= 10)
            {
                StatusText.Text = "プリセット上限（10件）に達しています";
                return;
            }
            string name = PresetNameBox.Text.Trim();
            if (string.IsNullOrEmpty(name)) name = $"Preset {_presets.Count + 1}";

            _presets.Add(new PresetSettings
            {
                Name = name,
                Contrast = ContrastSlider.Value,
                Saturation = SaturationSlider.Value,
                Gamma = GammaSlider.Value,
            });
            StatusText.Text = $"「{name}」を保存しました";
        }

        private void ApplyPreset_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is PresetSettings p)
            {
                ContrastSlider.Value = p.Contrast;
                SaturationSlider.Value = p.Saturation;
                GammaSlider.Value = p.Gamma;
                UpdateEffectLabels();
                StatusText.Text = $"「{p.Name}」を適用しました";
            }
        }

        private void DeletePreset_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is PresetSettings p)
            {
                _presets.Remove(p);
                StatusText.Text = $"「{p.Name}」を削除しました";
            }
        }

        // ─────────────────────────────────────────────────────────────────
        // fpsカウンタ表示
        // ─────────────────────────────────────────────────────────────────
        private void FpsCounter_Changed(object sender, RoutedEventArgs e)
        {
            ActualFpsLabel.Visibility = (FpsCounterCheck.IsChecked == true) ? Visibility.Visible : Visibility.Collapsed;
            DashcamView.ShowFpsCounter = FpsCounterCheck.IsChecked == true; // ドラレコモード側にも同じ設定を反映する
        }

        // ─────────────────────────────────────────────────────────────────
        // TensorRTキャッシュのバックアップ先
        // ─────────────────────────────────────────────────────────────────
        // ── ログ出力先（通常/ドラレコ共通）──
        private void UpdateLogDirResolvedText()
            => LogDirResolvedText.Text = "現在の出力先: " + AppLogPaths.LogDirectory;

        private void LogDir_Changed(object sender, RoutedEventArgs e)
        {
            AppLogPaths.ConfiguredDirectory = LogDirBox.Text?.Trim() ?? "";
            UpdateLogDirResolvedText(); // 指定先が作成・書き込みできない場合はフォールバック先が表示される
        }

        private void OpenLogDir_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(AppLogPaths.LogDirectory);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppLogPaths.LogDirectory}\"")
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Trace($"OpenLogDir_Click failed: {ex.Message}");
            }
        }

        private void ResetLogDir_Click(object sender, RoutedEventArgs e)
        {
            LogDirBox.Text = "";
            AppLogPaths.ConfiguredDirectory = "";
            UpdateLogDirResolvedText();
        }

        private void TrtCacheBackupDir_Changed(object sender, RoutedEventArgs e)
        {
            var path = TrtCacheBackupDirBox.Text?.Trim();
            if (!string.IsNullOrWhiteSpace(path))
                Player.TrtCacheBackupDir = path;
        }

        private void OpenTrtCacheBackupDir_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Directory.CreateDirectory(Player.TrtCacheBackupDir);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Player.TrtCacheBackupDir}\"")
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Trace($"OpenTrtCacheBackupDir_Click failed: {ex.Message}");
            }
        }

        private void ResetTrtCacheBackupDir_Click(object sender, RoutedEventArgs e)
        {
            Player.TrtCacheBackupDir = VerticalPlayer.Media.FfmpegMediaElement.GetDefaultTrtCacheBackupDir();
            TrtCacheBackupDirBox.Text = Player.TrtCacheBackupDir;
        }

        // ─────────────────────────────────────────────────────────────────
        // 常に最前面
        // ─────────────────────────────────────────────────────────────────
        private void AlwaysOnTop_Changed(object sender, RoutedEventArgs e)
            => this.Topmost = AlwaysOnTopCheck.IsChecked ?? false;

        // ─────────────────────────────────────────────────────────────────
        // ウィンドウを動画表示部にフィット
        // ─────────────────────────────────────────────────────────────────
        // OFFの間はWindow_SizeChanged/ResizeToVideoによる自動リサイズ（アスペクト比の
        // 強制・回転時やファイルを開いた時の自動サイズ調整）を一切行わない。ユーザーが
        // ウィンドウを自由な比率にドラッグリサイズでき、動画は現状のPlayerのStretch設定
        // （Uniform、黒帯あり）でそのまま表示される。
        // ONにした瞬間は、現在再生中の動画に合わせて即座にフィットさせる（OFFにした瞬間は
        // 単に以降の自動リサイズを止めるだけなので、ウィンドウを動かす必要はない）。
        private void FitWindowToVideo_Changed(object sender, RoutedEventArgs e)
        {
            if (FitWindowToVideoCheck.IsChecked ?? true)
                ResizeToVideo();
        }

        private void AutoPlayNext_Changed(object sender, RoutedEventArgs e) { /* Player_MediaEndedで都度参照するのみ */ }
        private void DisableAutoResume_Changed(object sender, RoutedEventArgs e) { /* 次回起動時のRestoreSettingsで参照するのみ */ }

        // 切替時点で既にビルド済みのエンジンには影響しない（次回、解像度が変わって
        // 再ビルドが走る時から新しい設定が使われる）。ビルド速度優先(FastBuild)か
        // 実行時性能優先かのトレードオフ設定。
        private void DnnFastBuild_Changed(object sender, RoutedEventArgs e)
            => Player.DnnFastBuild = DnnFastBuildCheck.IsChecked ?? false;

        // ─────────────────────────────────────────────────────────────────
        // 動画情報タブ更新
        // ─────────────────────────────────────────────────────────────────
        private void UpdateVideoInfo()
        {
            if (VideoInfoStack == null) return;
            VideoInfoStack.Children.Clear();

            // ここから追加：ドラレコモードでは、メインのPlayerではなくDashcamViewが再生中のFront動画の情報を表示する
            string? infoPath;
            int infoW, infoH;
            TimeSpan? infoDur;
            MediaInfoNative? info;
            if (_isDashcamMode)
            {
                var d = DashcamView.GetFrontVideoInfo();
                infoPath = d.Path; infoW = d.Width; infoH = d.Height; infoDur = d.Duration; info = d.MediaInfo;
            }
            else
            {
                infoPath = Player.Source?.LocalPath;
                infoW = Player.NaturalVideoWidth;
                infoH = Player.NaturalVideoHeight;
                infoDur = Player.NaturalDuration.HasTimeSpan ? Player.NaturalDuration.TimeSpan : null;
                info = _mediaInfo;
            }
            // ここまで

            void Row(string label, string val, bool accent = false)
            {
                var g = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var t1 = new TextBlock { Text = label, Foreground = (Brush)FindResource("TextMuted"), FontSize = 10 };
                var t2 = new TextBlock
                {
                    Text = val,
                    Foreground = accent ? (Brush)FindResource("AccentCyan") : (Brush)FindResource("TextPrimary"),
                    FontSize = 10,
                    TextWrapping = TextWrapping.Wrap
                };
                Grid.SetColumn(t1, 0); Grid.SetColumn(t2, 1);
                g.Children.Add(t1); g.Children.Add(t2);
                VideoInfoStack.Children.Add(g);
            }

            void Sep() => VideoInfoStack.Children.Add(new Border
            {
                Height = 1,
                Background = (Brush)FindResource("TextFaint"),
                Margin = new Thickness(0, 5, 0, 5),
                Opacity = 0.3
            });

            if (infoPath == null) { Row("状態", "未読み込み"); return; }

            // ── 基本情報 ──
            Row("ファイル名", Path.GetFileName(infoPath));
            Row("解像度",
                $"{infoW} × {infoH}" +
                (infoW > 0 && infoH > 0 ? $"  ({(infoW > infoH ? "横型" : "縦型")})" : ""));
            if (infoDur.HasValue)
                Row("長さ", Fmt(infoDur.Value));
            var fi = new FileInfo(infoPath);
            if (fi.Exists) Row("ファイルサイズ", FormatBytes(fi.Length));

            // ── MediaInfo詳細 ──
            if (info != null && info.Success)
            {
                Sep();
                double fps = info.VideoFrameRate;
                Row("フレームレート", fps > 0 ? $"{fps:F3} fps" : "不明", accent: true);
                Row("映像コーデック", info.VideoCodec ?? "不明", accent: true);
                long vBr = info.VideoBitRate;
                Row("映像ビットレート", vBr > 0 ? $"{vBr / 1000:N0} kbps" : "不明");
                string colorInfo = string.Join(" / ",
                    new[] { info.VideoColorSpace ?? "", info.VideoChromaSubsampling ?? "",
                            info.VideoBitDepth > 0 ? $"{info.VideoBitDepth}bit" : "" }
                    .Where(s => !string.IsNullOrEmpty(s)));
                Row("カラー情報", string.IsNullOrEmpty(colorInfo) ? "不明" : colorInfo);
                Sep();
                Row("音声コーデック", info.AudioCodec ?? "不明");
                int sr = info.AudioSampleRate;
                Row("サンプルレート", sr > 0 ? $"{sr:N0} Hz" : "不明");
                int ch = info.AudioChannelCount;
                Row("音声チャンネル", ch switch
                {
                    1 => "1ch (Mono)",
                    2 => "2ch (Stereo)",
                    6 => "5.1ch",
                    8 => "7.1ch",
                    _ => ch > 0 ? $"{ch}ch" : "不明"
                });
                long aBr = info.AudioBitRate;
                Row("音声ビットレート", aBr > 0 ? $"{aBr / 1000:N0} kbps" : "不明");
                Sep();
                long totalBr = (fi.Exists && infoDur.HasValue && infoDur.Value.TotalSeconds > 0)
                    ? (long)(fi.Length * 8 / infoDur.Value.TotalSeconds) : 0;
                Row("総ビットレート", totalBr > 0 ? $"{totalBr / 1000:N0} kbps" : "不明");
            }
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
            if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
            if (bytes >= 1024) return $"{bytes / 1024.0:F1} KB";
            return $"{bytes} B";
        }

        // ─────────────────────────────────────────────────────────────────
        // サイドパネル開閉
        // ─────────────────────────────────────────────────────────────────
        private void Menu_Click(object sender, RoutedEventArgs e)
        {
            bool isOpen = SidePanel.Visibility == Visibility.Visible && !_panelClosing;
            if (isOpen)
            {
                // パネル内の「閉じる(✕)」は常に閉じる。ハンバーガーボタンは、ホバーで開いた状態でのクリックでは閉じず、
                // キーボード操作（マウスが乗っていない）のときだけトグルで閉じる
                if (!ReferenceEquals(sender, MenuButton) || !MenuButton.IsMouseOver) HidePanel();
                return;
            }
            ShowPanel();
            // キーボードで開いた場合は自動で閉じない（ホバータイマーを起動しない）
            if (MenuButton.IsMouseOver) StartPanelHoverTimer();
        }

        private void PanelOverlay_Click(object sender, MouseButtonEventArgs e) => TogglePanel();

        // ---- ハンバーガーメニューのホバー開閉（通常/ドラレコ両モード共通） ----
        private const int PanelHoverTimerIntervalMs = 50;
        private const int PanelHoverCloseDelayMs = 300;
        private System.Windows.Threading.DispatcherTimer? _panelHoverTimer;
        private int _panelHoverIdleMs;

        private void Menu_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (_isFullScreen || !IsActive) return;
            if (SidePanel.Visibility == Visibility.Visible && !_panelClosing) return; // 既に開いている
            ShowPanel();
            StartPanelHoverTimer();
        }

        private void StartPanelHoverTimer()
        {
            _panelHoverIdleMs = 0;
            if (_panelHoverTimer == null)
            {
                _panelHoverTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(PanelHoverTimerIntervalMs)
                };
                _panelHoverTimer.Tick += PanelHoverTimer_Tick;
            }
            _panelHoverTimer.Start();
        }

        private void PanelHoverTimer_Tick(object? sender, EventArgs e)
        {
            if (SidePanel.Visibility != Visibility.Visible || _panelClosing)
            {
                _panelHoverTimer?.Stop();
                return;
            }
            // スライダーのドラッグ/ComboBoxのドロップダウン中はマウスがキャプチャされるので閉じない
            if (IsPointerInPanelZone() || System.Windows.Input.Mouse.Captured != null)
            {
                _panelHoverIdleMs = 0;
                return;
            }
            _panelHoverIdleMs += PanelHoverTimerIntervalMs;
            if (_panelHoverIdleMs >= PanelHoverCloseDelayMs)
            {
                _panelHoverTimer?.Stop();
                HidePanel();
            }
        }

        // ボタンとパネルを含む矩形（隙間も範囲内）にマウスがあるか。PanelOverlayが被っていても判定できるよう座標で見る。
        private bool IsPointerInPanelZone()
        {
            try
            {
                var pos = System.Windows.Input.Mouse.GetPosition(this);
                System.Windows.Rect zone = System.Windows.Rect.Union(RectInWindow(SidePanel), RectInWindow(MenuButton));
                return zone.Contains(pos);
            }
            catch (InvalidOperationException)
            {
                return true; // 座標変換できない一瞬は閉じない
            }
        }

        private System.Windows.Rect RectInWindow(FrameworkElement fe)
        {
            var p = fe.TranslatePoint(new System.Windows.Point(0, 0), this);
            return new System.Windows.Rect(p, new System.Windows.Size(fe.ActualWidth, fe.ActualHeight));
        }

        // 設定ポップオーバーの開閉アニメーション用（閉じ中に再度開いた場合、古い完了通知を無視するための世代番号）
        private int _panelAnimGen;
        private bool _panelClosing;

        private void TogglePanel()
        {
            // 閉じアニメーション中は「閉じている」扱い（再度押すと開き直す）
            bool open = SidePanel.Visibility != Visibility.Visible || _panelClosing;
            if (open) ShowPanel();
            else HidePanel();
        }

        private void ShowPanel()
        {
            _panelAnimGen++;
            _panelClosing = false;
            SidePanel.Visibility = Visibility.Visible;
            PanelOverlay.Visibility = Visibility.Visible;

            var dur = TimeSpan.FromMilliseconds(170);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            SidePanel.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
            SidePanelScale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.96, 1, dur) { EasingFunction = ease });
            SidePanelScale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.96, 1, dur) { EasingFunction = ease });
            SidePanelShift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(-8, 0, dur) { EasingFunction = ease });
        }

        private void HidePanel()
        {
            int gen = ++_panelAnimGen;
            _panelClosing = true;
            PanelOverlay.Visibility = Visibility.Collapsed; // 外側クリックは即座に通常操作へ戻す

            var fade = new DoubleAnimation(SidePanel.Opacity, 0, TimeSpan.FromMilliseconds(110))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            };
            fade.Completed += (s, e) =>
            {
                if (gen != _panelAnimGen) return; // 閉じ中に開き直された
                _panelClosing = false;
                SidePanel.BeginAnimation(UIElement.OpacityProperty, null);
                SidePanel.Opacity = 1;
                SidePanel.Visibility = Visibility.Collapsed;
            };
            SidePanel.BeginAnimation(UIElement.OpacityProperty, fade);
            SidePanelShift.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0, -6, TimeSpan.FromMilliseconds(110)));
        }

        // ─────────────────────────────────────────────────────────────────
        // ドラレコ再生モード切替
        // ─────────────────────────────────────────────────────────────────
        private void DashcamModeToggle_Click(object sender, RoutedEventArgs e)
        {
            if (_isDashcamMode) ExitDashcamMode();
            else EnterDashcamMode();
        }

        // モード切替レジューム用（切替直前の再生位置を保持し、戻ったときに続きから再生する）
        private string? _switchResumePath;       // 通常モード: ドラレコへ入る直前の動画
        private double _switchResumePos;
        private string? _switchDashDrive;        // ドラレコモード: 通常へ戻る直前のドライブ/シーン/位置
        private string? _switchDashGroup;
        private string? _switchDashEvent;
        private double _switchDashPos;

        // 起動時レジューム（RestoreSettings）からも呼べるよう、ボタンクリック本体から切り出したもの。
        private void EnterDashcamMode()
        {
            if (_isDashcamMode) return;
            // ここから追加 DEBUGトレース
            Trace("[DIAG-Mode] EnterDashcamMode");
            // ここまで
            if (_isFullScreen) ExitFullScreen(); // 通常モードの全画面のままドラレコモードへ入らない
            _isDashcamMode = true;

            // ドラレコモードへ入る直前の通常モードの動画パスと再生位置を保持しておく
            _switchResumePath = Player.Source?.LocalPath;
            _switchResumePos = Player.Position.TotalSeconds;

            // 通常再生を止めてからドラレコモードのオーバーレイを表示する
            if (_isPlaying) { Player.Pause(); _isPlaying = false; UpdatePlayIcon(); _timer.Stop(); }
            Player.Stop();

            // ❗【追加】通常モードの現在音量をドラレコ側へ引き継ぐ（音量はアプリ全体でひとつという想定）
            DashcamView.FrontVolume = VolumeSlider.Value;

            if (SidePanel.Visibility == Visibility.Visible)
                TogglePanel();

            VideoAreaBorder.Visibility = Visibility.Collapsed;
            ControlPanel.Visibility = Visibility.Collapsed;
            DashcamView.Visibility = Visibility.Visible;

            // タイトルバー中央のファイル名を、通常モードの1本表示からドラレコモードのFront/Rear表示へ切り替える
            FileNameText.Visibility = Visibility.Collapsed;
            DashcamFileNamePanel.Visibility = Visibility.Visible;

            // ドラレコモード専用のウィンドウサイズへ（前回終了時のサイズを記憶している場合はそれを復元。
            // 動画を開いた時点でRequestWindowFitにより倍率どおりへ再フィットされる）
            _preDashcamWidth = this.Width;
            _preDashcamHeight = this.Height;
            if (_dashcamWindowWidth > 0 && _dashcamWindowHeight > 0)
            {
                this.Width = _dashcamWindowWidth;
                this.Height = _dashcamWindowHeight;
                EnsureOnScreen();
            }
            // 前回ドラレコから抜けたときのシーンがあれば続きから再生する（起動時レジュームと同じ処理）
            if (!string.IsNullOrEmpty(_switchDashGroup))
                _ = DashcamView.TryResumeAsync(_switchDashDrive, _switchDashGroup, _switchDashPos, _switchDashEvent);
            UpdateVideoInfo(); // 「情報」タブの動画情報をFront動画の内容へ切り替える

        }

        // ここから追加（診断用。原因特定後は削除可）DEBUGトレース
        private DispatcherTimer? _diagProcTimer;
        private TimeSpan _diagProcCpuPrev;
        private long _diagProcTsPrev;

        // 2秒ごとに、プロセス全体のCPU使用率・スレッド数・UIスレッドの遅れをtrace.logへ出す。
        // ドラレコモード終了後も裏で重い処理(サムネイル生成・地図取得・隠れたプレイヤー)が
        // 動き続けていないかを見るためのもの。
        private void StartDiagProcTimer()
        {
            using (var p0 = Process.GetCurrentProcess())
                _diagProcCpuPrev = p0.TotalProcessorTime;
            _diagProcTsPrev = Stopwatch.GetTimestamp();
            _diagProcTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _diagProcTimer.Tick += (s, e) =>
            {
                try
                {
                    using var pr = Process.GetCurrentProcess();
                    var cpu = pr.TotalProcessorTime;
                    long ts = Stopwatch.GetTimestamp();
                    double wallMs = (ts - _diagProcTsPrev) * 1000.0 / Stopwatch.Frequency;
                    double cpuPct = (cpu - _diagProcCpuPrev).TotalMilliseconds / wallMs * 100.0;
                    _diagProcCpuPrev = cpu;
                    _diagProcTsPrev = ts;
                    Trace($"[DIAG-Proc] mode={(_isDashcamMode ? "dashcam" : "normal")} cpu={cpuPct:F0}% threads={pr.Threads.Count} uiLateMs={wallMs - 2000:F0} managedMB={GC.GetTotalMemory(false) / 1048576}");
                }
                catch { }
            };
            _diagProcTimer.Start();
        }
        // ここまで

        private void ExitDashcamMode()
        {
            if (!_isDashcamMode) return;
            // ここから追加 DEBUGトレース
            Trace("[DIAG-Mode] ExitDashcamMode start");
            // ここまで
            if (_isDashcamFullScreen) ExitDashcamFullScreen(); // 通常モードのウィンドウ状態へ戻してから抜ける
            _isDashcamMode = false;
            SyncScreenshotFormatCombo(); // ドラレコ側で変更された撮影形式を通常モード側へ反映

            // ドラレコモードから抜ける直前のドライブ/シーン/位置を保持しておく（次回ドラレコモードへ入るときに続きから再生するため）
            _switchDashDrive = DashcamView.CurrentDrivePath;
            _switchDashGroup = DashcamView.CurrentGroupKey;
            _switchDashEvent = DashcamView.CurrentEventFolderName;
            _switchDashPos = DashcamView.CurrentPositionSeconds;

            DashcamView.StopPlayback();
            // ここから追加　DEBUGトレース
            Trace("[DIAG-Mode] ExitDashcamMode: StopPlayback done");
            // ここまで
            DashcamView.Visibility = Visibility.Collapsed;

            // ❗【追加】ドラレコ側で変更された音量を通常モードへ引き継ぐ
            VolumeSlider.Value = DashcamView.FrontVolume;
            Player.Volume = DashcamView.FrontVolume;

            VideoAreaBorder.Visibility = Visibility.Visible;
            ControlPanel.Visibility = Visibility.Visible;

            DashcamFileNamePanel.Visibility = Visibility.Collapsed;
            DashcamFrontNameText.Text = "";
            DashcamRearNameText.Text = "";
            FileNameText.Visibility = Visibility.Visible;

            // ドラレコモードのウィンドウサイズを記憶してから通常モードのサイズへ戻す
            _dashcamWindowWidth = this.Width;
            _dashcamWindowHeight = this.Height;
            this.Width = _preDashcamWidth;
            this.Height = _preDashcamHeight;
            EnsureOnScreen();
            this.Title = _baseTitle;
            // 通常モードを抜ける直前の動画を、その位置から再生し直す
            if (!string.IsNullOrEmpty(_switchResumePath) && File.Exists(_switchResumePath))
                LoadVideo(_switchResumePath, _switchResumePos);
            _switchResumePath = null;
            UpdateVideoInfo(); // 通常モードの動画情報へ戻す

            // ここから追加 DEBUGトレース
            Trace("[DIAG-Mode] ExitDashcamMode end");
            // ここまで
        }
        private static readonly System.Windows.Media.Brush RearNameBrush =
            new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x86, 0xEF, 0xAC));  // 明るい緑
        private static readonly System.Windows.Media.Brush NoRearBrush =
            new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x94, 0xA3, 0xB8));  // 明るめのグレー

        /// <summary>ドラレコモードのタイトルバー中央表示を更新する。
        /// front/rear: 再生中のファイル名(無ければnull)。rearSwitchOn: リア表示スイッチの状態。
        /// リアはスイッチOFFなら出さず、ONでリアが無い（録画の無い区間・ペア無し・開けなかった）ときは「リアなし」を出す。</summary>
        private void DashcamView_PlayingFilesChanged(string? front, string? rear, bool rearSwitchOn)
        {
            bool hasFront = !string.IsNullOrEmpty(front);
            bool hasRear = !string.IsNullOrEmpty(rear);

            DashcamFrontNameText.Text = front ?? "";
            DashcamFrontNameText.Visibility = hasFront ? Visibility.Visible : Visibility.Collapsed;

            if (!hasFront && !hasRear)
            {
                DashcamRearNameText.Text = "";
                DashcamRearNameText.Visibility = Visibility.Collapsed;
                DashcamRearSeparator.Visibility = Visibility.Collapsed;
                return;
            }

            if (!rearSwitchOn)
            {
                DashcamRearNameText.Visibility = Visibility.Collapsed;
                DashcamRearSeparator.Visibility = Visibility.Collapsed;
                return;
            }

            DashcamRearNameText.Text = hasRear ? rear! : "リアなし";
            DashcamRearNameText.Foreground = hasRear ? RearNameBrush : NoRearBrush;
            DashcamRearNameText.FontStyle = hasRear ? FontStyles.Normal : FontStyles.Italic;
            DashcamRearNameText.Visibility = Visibility.Visible;
            DashcamRearSeparator.Visibility = hasFront ? Visibility.Visible : Visibility.Collapsed;
        }

        private void DashcamView_CurrentFileChanged(string? fileName)
        {
            this.Title = string.IsNullOrEmpty(fileName) ? _baseTitle : $"{_baseTitle} - {fileName}";
        }

        // DashcamPlayerView.RequestWindowFit: 動画のネイティブ解像度×選択倍率(px)でウィンドウをフィットさせる。
        // 左サイドバー(Front/Rearリスト220px)・右サイドバー(センサー情報+地図260px)・タイトルバー・
        // コントロールバー分のクロムを加算した上で画面内に収める。
        // 注意: 以前は左サイドバー分(220px)しか加算しておらず、右サイドバーを260pxへ拡張した際に
        // 追従し忘れていたため、大きい倍率（3x/4x等）で画面幅に張り付いて実質ズームが効いていない
        // ように見える不具合があった（右260px分、必要幅を過小評価していた）。
        //
        // 【今回修正】幅・高さをそれぞれ独立にMath.Clampして画面内に収めていたため、画面に
        // 収まりきらない場合（特に縦型動画で高さが先に頭打ちになるケース）に動画の縦横比が
        // 崩れ、VideoArea内のStretch=Uniformにより、縮まりきらなかった側（幅）に黒帯が
        // 出てしまっていた。ResizeToVideo()と同じく、動画部分の縦横比を必ず保ったまま
        // 「高さ基準で計算→画面幅をはみ出す場合だけ幅基準に切替」の順で計算し直す。
        private void DashcamView_RequestWindowFit(double videoWidthPx, double videoHeightPx)
        {
            if (!_isDashcamMode) return;
            if (_isDashcamFullScreen) return; // 全画面中は処理しない
            if (videoWidthPx <= 0 || videoHeightPx <= 0) return;

            double dispRatio = videoWidthPx / videoHeightPx;
            double sw = SystemParameters.WorkArea.Width;
            double sh = SystemParameters.WorkArea.Height;

            // 1. カスタムタイトルバーの実際の高さを取得
            double titleBarH = (TitleBar != null && TitleBar.Visibility == Visibility.Visible && TitleBar.ActualHeight > 0)
                ? TitleBar.ActualHeight
                : 32;

            // 2. DashcamView内の各非動画UIの「実際の描画サイズ」を取得して合算
            double nonVideoH = titleBarH + DashcamView.NonVideoHeight;
            double nonVideoW = DashcamView.NonVideoWidth;

            // 3. 動画表示エリアに使える最大領域から、アスペクト比を保った動画サイズを逆算
            double maxVideoH = sh - nonVideoH;
            double maxVideoW = maxVideoH * dispRatio;

            if (nonVideoW + maxVideoW > sw)
            {
                maxVideoW = sw - nonVideoW;
                maxVideoH = maxVideoW / dispRatio;
            }

            double videoW = Math.Min(videoWidthPx, maxVideoW);
            double videoH = videoW / dispRatio; // 常に動画のアスペクト比に厳密追従

            // 4. 実数値に基づいてウィンドウサイズを決定（端数ピクセルのズレを四捨五入で補正）
            this.Width = Math.Round(nonVideoW + videoW);
            this.Height = Math.Round(nonVideoH + videoH);
            EnsureOnScreen();
        }

        // ─────────────────────────────────────────────────────────────────
        // カスタムウィンドウクロム操作
        // ─────────────────────────────────────────────────────────────────
        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2) MaxRestore_Click(sender, e);
            else DragMove();
        }

        private void Minimize_Click(object sender, RoutedEventArgs e)
            => this.WindowState = WindowState.Minimized;

        private void MaxRestore_Click(object sender, RoutedEventArgs e)
            => this.WindowState = this.WindowState == WindowState.Maximized
               ? WindowState.Normal : WindowState.Maximized;

        private void Close_Click(object sender, RoutedEventArgs e)
            => this.Close();

        private void FullScreen_Click(object sender, RoutedEventArgs e)
            => ToggleFullScreen();

        // ─────────────────────────────────────────────────────────────────
        // キーボードショートカット
        // ─────────────────────────────────────────────────────────────────
        // ここから追加
        // Enter（テンキー含む）で全画面へ切替、全画面中のEnterで通常へ復帰（F11 / Alt+Enter / Esc解除と併用）。
        // ボタンにフォーカスが残っていてもEnterがクリック扱いにならないよう、Previewで先に処理する。
        // テキスト入力・コンボボックス・リスト操作中のEnterは本来の動作を優先する。
        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Return && Keyboard.Modifiers == ModifierKeys.None &&
                Keyboard.FocusedElement is not (System.Windows.Controls.Primitives.TextBoxBase
                    or System.Windows.Controls.PasswordBox
                    or System.Windows.Controls.ComboBox
                    or System.Windows.Controls.ComboBoxItem
                    or System.Windows.Controls.ListBoxItem))
            {
                if (!e.IsRepeat) ToggleFullScreen(); // 押しっぱなしのリピートでは切り替えない（チラつき防止）
                e.Handled = true;
                return;
            }
            base.OnPreviewKeyDown(e);
        }
        // ここまで

        private void MainWindow_KeyDown(object sender, KeyEventArgs e)
        {
            // F11 / Alt+Enter で全画面トグル
            if (e.Key == Key.F11 ||
                (e.Key == Key.System && e.SystemKey == Key.Enter &&
                 (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt))
            {
                ToggleFullScreen();
                e.Handled = true;
                return;
            }

            // ドラレコ全画面中: Escで復帰、Spaceで再生/一時停止、Mで地図・日時オーバーレイの表示切替
            // （他のキーは通常プレイヤー用のため無効化）
            if (_isDashcamFullScreen)
            {
                if (e.Key == Key.Escape) { ExitDashcamFullScreen(); e.Handled = true; }
                else if (e.Key == Key.Space) { DashcamView.TogglePlayPause(); e.Handled = true; }
                else if (e.Key == Key.M) { DashcamView.ToggleFullScreenMapOverlay(); e.Handled = true; }
                return;
            }

            switch (e.Key)
            {
                case Key.Escape:
                    if (_isFullScreen) { ExitFullScreen(); e.Handled = true; } // 全画面解除
                    break;
                case Key.Space:
                    TogglePlayPause(); e.Handled = true; break;
                case Key.Left:
                    // ここから変更：Shift+←でコマ戻し（押しっぱなしのキーリピートで連続）
                    if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift) _ = StepFrameAsync(-1);
                    else Player.Position -= TimeSpan.FromSeconds(10);
                    e.Handled = true; break;
                case Key.Right:
                    if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift) _ = StepFrameAsync(+1);
                    else Player.Position += TimeSpan.FromSeconds(10);
                    e.Handled = true; break;
                // ここまで
                case Key.Up:
                    VolumeSlider.Value = Math.Min(VolumeSlider.Value + 0.05, 1.0);
                    e.Handled = true; break;
                case Key.Down:
                    VolumeSlider.Value = Math.Max(VolumeSlider.Value - 0.05, 0.0);
                    e.Handled = true; break;
                case Key.M:
                    Mute_Click(sender, e); e.Handled = true; break;
                case Key.F:
                    if (!_isFullScreen) MaxRestore_Click(sender, e); // 全画面中は最大化トグルを無効化
                    e.Handled = true; break;
                case Key.S:
                    // ここから追加：スクリーンショット（ドラレコモードでは画面上のボタンを使う）
                    if (!_isDashcamMode) _ = CaptureScreenshotAsync();
                    e.Handled = true; break;
                // ここまで
                case Key.H:
                    // 動画の左右反転（鏡状態）をトグル切り替え。回転(R)に関係なく、画面上で常に左右が反転する
                    _flipH = !_flipH;
                    ApplyFlipTransform();
                    e.Handled = true;
                    break;
                case Key.R:
                    Rotate_Click(sender, e);
                    e.Handled = true;
                    break;
            }
        }

        /// <summary>
        ///  WPFの MediaElement は、ウィンドウの状態（WindowState）が最大化や通常サイズへ切り替わる際のレイアウト再評価に伴い、
        ///  内部の再生コンポーネントがリセットされて再生位置が先頭（0秒）に戻ってしまう既知の挙動があります。
        /// 切り替え直前に現在の再生位置を退避させ、切り替え後に再適用（および再ロード発火に備えた一時変数への退避）を行うことで、この巻き戻り現象を確実に潰します。
        /// </summary>

        // ここから追加
        // ─────────────────────────────────────────────────────────────────
        // 通常モードのスクリーンショット
        // ・形式/保存先/ファイル名はドラレコモードと同じ（Screenshotsフォルダ、yyyyMMdd_HHmmss_VPSC.<拡張子>、同じ秒は_2,_3）。
        // ・合成する要素（リアPiP・車速OSD・地図情報）は通常モードに無いので、映像そのものだけを撮る。
        //   黒帯・ズーム・全画面のOSDは写さず、表示中の回転(R)と左右反転(H)を反映する。
        // ・撮影形式はドラレコモードの設定と共通（DashcamView.ScreenshotFormatSetting）。
        // ─────────────────────────────────────────────────────────────────
        private bool _screenshotBusy;
        private bool _syncingShotFormat;

        private void ScreenshotMain_Click(object sender, RoutedEventArgs e) => _ = CaptureScreenshotAsync();

        private void SyncScreenshotFormatCombo()
        {
            _syncingShotFormat = true;
            try
            {
                string cur = DashcamView.ScreenshotFormatSetting;
                foreach (ComboBoxItem item in MainScreenshotFormatCombo.Items)
                {
                    if ((string)item.Tag == cur) { MainScreenshotFormatCombo.SelectedItem = item; break; }
                }
            }
            finally { _syncingShotFormat = false; }
        }

        private void MainScreenshotFormat_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingShotFormat || DashcamView == null) return; // 初期化中はDashcamViewがまだ無い
            if (MainScreenshotFormatCombo.SelectedItem is ComboBoxItem item)
                DashcamView.ScreenshotFormatSetting = (string)item.Tag;
        }

        private async Task CaptureScreenshotAsync()
        {
            if (_screenshotBusy || _isDashcamMode) return;
            if (Player.Source == null || Player.NaturalVideoWidth <= 0)
            {
                AppMessageBox.Show(this, "動画を再生してから撮影してください。", "スクリーンショット",
                    MessageBoxButton.OK, MessageBoxImage.Information, isDarkMode: true);
                return;
            }

            _screenshotBusy = true;
            ScreenshotMainBtn.IsEnabled = false; // AVIFは数秒かかることがあるため、保存中の二重押しを防ぐ
            OsdScreenshotBtn.IsEnabled = false;
            try
            {
                // 左右反転(H)は画面基準（回転後の絵に対して上下反転）。CaptureDisplayedFrameも回転後に反転を掛ける
                var rtb = Player.CaptureDisplayedFrame(PlayerFlipTransform.ScaleX < 0, PlayerFlipTransform.ScaleY < 0);
                if (rtb == null)
                {
                    AppMessageBox.Show(this, "映像がまだ表示されていません。再生が始まってから撮影してください。", "スクリーンショット",
                        MessageBoxButton.OK, MessageBoxImage.Information, isDarkMode: true);
                    return;
                }

                string dir = Path.Combine(AppContext.BaseDirectory, "Screenshots");
                string baseName = $"{DateTime.Now:yyyyMMdd_HHmmss}_VPSC";
                var format = Enum.TryParse<VerticalPlayer.Media.ScreenshotFormat>(DashcamView.ScreenshotFormatSetting, true, out var f)
                    ? f : VerticalPlayer.Media.ScreenshotFormat.Jpg;

                string? note = null;
                await Task.Run(() => VerticalPlayer.Media.ScreenshotEncoder.Save(rtb, dir, baseName, format, out note));
                Trace($"Screenshot saved: {baseName} format={format} size={rtb.PixelWidth}x{rtb.PixelHeight}");

                if (note != null)
                {
                    AppMessageBox.Show(this, note, "スクリーンショット",
                        MessageBoxButton.OK, MessageBoxImage.Information, isDarkMode: true);
                }
            }
            catch (Exception ex)
            {
                AppMessageBox.Show(this, $"スクリーンショットの保存に失敗しました。\n{ex.Message}", "スクリーンショット",
                    MessageBoxButton.OK, MessageBoxImage.Warning, isDarkMode: true);
            }
            finally
            {
                _screenshotBusy = false;
                ScreenshotMainBtn.IsEnabled = true;
                OsdScreenshotBtn.IsEnabled = true;
            }
        }
        // ここまで

        private void ToggleFullScreen()
        {
            // ドラレコモードでは、ドラレコ画面ごとボーダレス全画面へ切り替える
            if (_isDashcamMode) { ToggleDashcamFullScreen(); return; }

            if (_isFullScreen) ExitFullScreen();
            else EnterFullScreen();
        }

        // ─────────────────────────────────────────────────────────────────
        // 通常モードのフルスクリーン（ボーダレス。MainWindow自身がモニタ全体を覆う）
        // ・以前は別ウィンドウ(FullScreenWindow)に別エンジンを作って開き直していたため、切替のたびに
        //   ファイルを開き直し・HWデコーダー/音声デバイスの初期化・シークが走り、約0.5秒音声と映像が止まっていた。
        //   プレイヤーインスタンスをそのまま使うので、切替中も再生は止まらない（ドラレコモードと同じ方式）。
        // ・操作UIは映像エリア内のOSD(OsdPanel)を使う。OSDの表示/非表示は映像のサイズを変えないので再描画は走らない。
        // ─────────────────────────────────────────────────────────────────
        private bool _isFullScreen;
        private Visibility _fsPrevControlPanelVisibility;
        private bool _fsPrevSidePanelVisible;

        private void EnterFullScreen()
        {
            if (_isFullScreen || _isDashcamMode || _isDashcamFullScreen) return;
            if (Player.Source == null) { Trace("EnterFullScreen: no source, abort"); return; }

            // 復帰用に現在の状態を退避
            _fsPrevWindowState = this.WindowState;
            _fsPrevBounds = this.WindowState == WindowState.Normal
                ? new Rect(this.Left, this.Top, this.Width, this.Height)
                : this.RestoreBounds;
            _fsPrevTopmost = this.Topmost;
            _fsPrevResizeMode = this.ResizeMode;
            _fsPrevCorner = WindowShell.CornerRadius;
            _fsPrevBorderThickness = WindowShell.BorderThickness;
            _fsPrevShellEffect = WindowShell.Effect;
            _fsPrevControlPanelVisibility = ControlPanel.Visibility;
            _fsPrevSidePanelVisible = SidePanel.Visibility == Visibility.Visible;

            var rc = GetCurrentMonitorBounds();

            _isFullScreen = true; // ResizeToVideo/Window_SizeChanged が全画面中のサイズ変更に反応しないよう、先に立てる
            _resizingProgrammatically = true;
            try
            {
                this.WindowState = WindowState.Normal;
                this.ResizeMode = ResizeMode.NoResize;
                this.Topmost = true;
                this.Left = rc.Left;
                this.Top = rc.Top;
                this.Width = rc.Width;
                this.Height = rc.Height;
            }
            finally { _resizingProgrammatically = false; }

            // 角丸・枠・ドロップシャドウ・タイトルバー・コントロールパネル・サイドパネルを外し、映像を全行にまたがらせる
            WindowShell.CornerRadius = new CornerRadius(0);
            WindowShell.BorderThickness = new Thickness(0);
            WindowShell.Effect = null;
            TitleBar.Visibility = Visibility.Collapsed;
            ControlPanel.Visibility = Visibility.Collapsed;
            SidePanel.Visibility = Visibility.Collapsed;
            Grid.SetRow(VideoAreaBorder, 0);
            Grid.SetRowSpan(VideoAreaBorder, 3);

            // OSDの状態を現在値へ合わせる。表示はマウスを動かしたときだけ（VideoArea_MouseMove）
            OsdVolumeSlider.Value = VolumeSlider.Value;
            OsdPanel.Visibility = Visibility.Collapsed;
            this.Focus();
            Trace("EnterFullScreen: done (player instance kept)");
        }

        private void ExitFullScreen()
        {
            if (!_isFullScreen) return;

            _osdTimer.Stop();
            OsdPanel.Visibility = Visibility.Collapsed;

            Grid.SetRow(VideoAreaBorder, 1);
            Grid.SetRowSpan(VideoAreaBorder, 1);
            TitleBar.Visibility = Visibility.Visible;
            ControlPanel.Visibility = _fsPrevControlPanelVisibility;
            SidePanel.Visibility = _fsPrevSidePanelVisible ? Visibility.Visible : Visibility.Collapsed;
            WindowShell.CornerRadius = _fsPrevCorner;
            WindowShell.BorderThickness = _fsPrevBorderThickness;
            WindowShell.Effect = _fsPrevShellEffect;

            _resizingProgrammatically = true;
            try
            {
                this.Topmost = _fsPrevTopmost;
                this.ResizeMode = _fsPrevResizeMode;
                this.WindowState = WindowState.Normal;
                this.Left = _fsPrevBounds.Left;
                this.Top = _fsPrevBounds.Top;
                this.Width = _fsPrevBounds.Width;
                this.Height = _fsPrevBounds.Height;
                if (_fsPrevWindowState == WindowState.Maximized)
                    this.WindowState = WindowState.Maximized;
            }
            finally { _resizingProgrammatically = false; }

            _isFullScreen = false;
            Trace("ExitFullScreen: done");
        }

        // ─────────────────────────────────────────────────────────────────
        // ドラレコモード専用フルスクリーン（ボーダレス。モニタ全体を覆う）
        // ─────────────────────────────────────────────────────────────────
        private bool _isDashcamFullScreen;
        private WindowState _fsPrevWindowState;
        private Rect _fsPrevBounds;
        private bool _fsPrevTopmost;
        private ResizeMode _fsPrevResizeMode;
        private CornerRadius _fsPrevCorner;
        private Thickness _fsPrevBorderThickness;
        private System.Windows.Media.Effects.Effect? _fsPrevShellEffect;

        [StructLayout(LayoutKind.Sequential)]
        private struct FsRect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct FsMonitorInfo
        {
            public int cbSize;
            public FsRect rcMonitor;
            public FsRect rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref FsMonitorInfo lpmi);

        private void ToggleDashcamFullScreen()
        {
            if (_isDashcamFullScreen) ExitDashcamFullScreen();
            else EnterDashcamFullScreen();
        }

        /// <summary>ウィンドウが乗っているモニタ全体の矩形(WPF単位)を返す。取得失敗時はプライマリ画面。</summary>
        private Rect GetCurrentMonitorBounds()
        {
            try
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                var hMon = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
                var mi = new FsMonitorInfo { cbSize = Marshal.SizeOf<FsMonitorInfo>() };
                if (hMon != IntPtr.Zero && GetMonitorInfo(hMon, ref mi))
                {
                    var dpi = VisualTreeHelper.GetDpi(this);
                    return new Rect(
                        mi.rcMonitor.Left / dpi.DpiScaleX,
                        mi.rcMonitor.Top / dpi.DpiScaleY,
                        (mi.rcMonitor.Right - mi.rcMonitor.Left) / dpi.DpiScaleX,
                        (mi.rcMonitor.Bottom - mi.rcMonitor.Top) / dpi.DpiScaleY);
                }
            }
            catch { /* 下のフォールバックへ */ }
            return new Rect(0, 0, SystemParameters.PrimaryScreenWidth, SystemParameters.PrimaryScreenHeight);
        }

        private void EnterDashcamFullScreen()
        {
            if (_isDashcamFullScreen || !_isDashcamMode) return;

            // 復帰用に現在の状態を退避
            _fsPrevWindowState = this.WindowState;
            _fsPrevBounds = this.WindowState == WindowState.Normal
                ? new Rect(this.Left, this.Top, this.Width, this.Height)
                : this.RestoreBounds;
            _fsPrevTopmost = this.Topmost;
            _fsPrevResizeMode = this.ResizeMode;
            _fsPrevCorner = WindowShell.CornerRadius;
            _fsPrevBorderThickness = WindowShell.BorderThickness;
            _fsPrevShellEffect = WindowShell.Effect;

            var rc = GetCurrentMonitorBounds();

            _resizingProgrammatically = true;
            try
            {
                this.WindowState = WindowState.Normal;
                this.ResizeMode = ResizeMode.NoResize;
                this.Topmost = true;
                this.Left = rc.Left;
                this.Top = rc.Top;
                this.Width = rc.Width;
                this.Height = rc.Height;
            }
            finally { _resizingProgrammatically = false; }

            // 角丸・枠・ドロップシャドウ・タイトルバーを外し、ドラレコ画面を全行にまたがらせる
            WindowShell.CornerRadius = new CornerRadius(0);
            WindowShell.BorderThickness = new Thickness(0);
            WindowShell.Effect = null;
            TitleBar.Visibility = Visibility.Collapsed;
            Grid.SetRow(DashcamView, 0);
            Grid.SetRowSpan(DashcamView, 3);

            _isDashcamFullScreen = true;
            DashcamView.SetFullScreen(true, _cursorHideDelaySec);
        }

        private void ExitDashcamFullScreen()
        {
            if (!_isDashcamFullScreen) return;
            _isDashcamFullScreen = false;

            DashcamView.SetFullScreen(false);

            Grid.SetRow(DashcamView, 1);
            Grid.SetRowSpan(DashcamView, 2);
            TitleBar.Visibility = Visibility.Visible;
            WindowShell.CornerRadius = _fsPrevCorner;
            WindowShell.BorderThickness = _fsPrevBorderThickness;
            WindowShell.Effect = _fsPrevShellEffect;

            _resizingProgrammatically = true;
            try
            {
                this.Topmost = _fsPrevTopmost;
                this.ResizeMode = _fsPrevResizeMode;
                this.WindowState = WindowState.Normal;
                this.Left = _fsPrevBounds.Left;
                this.Top = _fsPrevBounds.Top;
                this.Width = _fsPrevBounds.Width;
                this.Height = _fsPrevBounds.Height;
                if (_fsPrevWindowState == WindowState.Maximized)
                    this.WindowState = WindowState.Maximized;
            }
            finally { _resizingProgrammatically = false; }
        }

        // ─────────────────────────────────────────────────────────────────
        // OSD 制御
        // ─────────────────────────────────────────────────────────────────
        private void VideoArea_MouseMove(object sender, MouseEventArgs e)
        {
            // 全画面中だけ、マウスを動かすとOSDを表示し、止めて3秒後に隠す（OSD上にいる間・シークドラッグ中は隠さない）
            if (!_isFullScreen) return;
            OsdPanel.Visibility = Visibility.Visible;
            _osdTimer.Stop();
            if (!OsdPanel.IsMouseOver && !_isOsdDragging) _osdTimer.Start();
        }

        private void OsdTimer_Tick(object? sender, EventArgs e)
        {
            _osdTimer.Stop();
            if (_isOsdDragging) return;
            OsdPanel.Visibility = Visibility.Collapsed;
        }

        private void Osd_MouseEnter(object sender, MouseEventArgs e) => _osdTimer.Stop();

        private void Osd_MouseLeave(object sender, MouseEventArgs e)
        {
            if (!_isOsdDragging) _osdTimer.Start();
        }

        private void OsdSeekBar_DragStarted(object sender, DragStartedEventArgs e) => _isOsdDragging = true;

        private void OsdSeekBar_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            Player.Position = TimeSpan.FromSeconds(OsdSeekBar.Value);
            SeekBar.Value = OsdSeekBar.Value;
            _isOsdDragging = false;
        }

        private void OsdSeekBar_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not Slider sl || !Player.NaturalDuration.HasTimeSpan) return;
            double pct = Math.Clamp(e.GetPosition(sl).X / sl.ActualWidth, 0, 1);
            double t = sl.Maximum * pct;
            sl.Value = t;
            SeekBar.Value = t;
            Player.Position = TimeSpan.FromSeconds(t);
        }

        private void OsdVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            // 起動時の InitializeComponent 実行中は、他コントロールが未生成(null)のため処理を逃げる
            if (VolumeSlider == null || OsdVolumeSlider == null || Player == null) return;

            VolumeSlider.Value = OsdVolumeSlider.Value;
            if (!_isMuted) Player.Volume = OsdVolumeSlider.Value;
        }


        // ─────────────────────────────────────────────────────────────────
        // コマ送り / 前後ファイル
        // ─────────────────────────────────────────────────────────────────
        // ここから変更：コマ送り / コマ戻し（ドラレコモードと同仕様）
        // ・ボタンを押した瞬間に1回進め、押し続けると0.4秒後から約0.09秒ごとに繰り返す（Shift+←/→のキーリピートも同様）
        // ・1回の量は「コマ」コンボ（1/3/5/8/10/15/30コマ、動画の実fps基準）
        // ・基準位置は送り自身が保持する論理位置。表示中フレームのptsを毎回の基準にすると、キーフレーム丸めで位置がぶれる
        private double FrameStepSeconds
        {
            get
            {
                double fps = _mediaInfo is { Success: true } ? _mediaInfo.VideoFrameRate : 0;
                return fps is > 1 and < 240 ? 1.0 / fps : 1.0 / 30.0;
            }
        }
        private bool _frameStepBusy;
        private long _lastStepEndTs;            // 直近のコマ送りが終わった時刻(Stopwatch)
        private TimeSpan _frameStepPos;         // 連続コマ送り時の論理位置
        private bool _frameStepPosValid;
        private int _frameStepFrames = 3;
        private DispatcherTimer? _frameStepRepeatTimer;
        private int _frameStepRepeatDir;
        private double _lastDisplayedPts = -1;  // 直近に画面へ出たフレームの時刻(秒)

        /// <summary>コマ送り1回あたりのコマ数（1/3/5/8/10/15/30）。永続化対象。</summary>
        public int FrameStepFramesSetting
        {
            get => _frameStepFrames;
            set
            {
                _frameStepFrames = value is 1 or 3 or 5 or 8 or 10 or 15 or 30 ? value : 3;
                foreach (ComboBoxItem item in FrameStepAmountCombo.Items)
                {
                    if ((string)item.Tag == _frameStepFrames.ToString()) { FrameStepAmountCombo.SelectedItem = item; break; }
                }
            }
        }

        private void FrameStepAmount_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (FrameStepAmountCombo.SelectedItem is ComboBoxItem item && int.TryParse((string)item.Tag, out var n))
                _frameStepFrames = n;
        }

        private void FrameStepButton_Down(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (sender is not Button b || !int.TryParse((string)b.Tag, out int dir)) return;
            _frameStepRepeatDir = dir;
            _ = StepFrameAsync(dir);

            if (_frameStepRepeatTimer == null)
            {
                _frameStepRepeatTimer = new DispatcherTimer(DispatcherPriority.Input);
                _frameStepRepeatTimer.Tick += FrameStepRepeatTimer_Tick;
            }
            _frameStepRepeatTimer.Interval = TimeSpan.FromMilliseconds(400);
            _frameStepRepeatTimer.Start();
        }

        private void FrameStepRepeatTimer_Tick(object? sender, EventArgs e)
        {
            if (_frameStepRepeatTimer != null) _frameStepRepeatTimer.Interval = TimeSpan.FromMilliseconds(90);
            _ = StepFrameAsync(_frameStepRepeatDir); // 前の送りが終わっていなければStepFrameAsync側で読み飛ばす
        }

        private void FrameStepButton_Up(object sender, System.Windows.Input.MouseEventArgs e)
        {
            _frameStepRepeatTimer?.Stop();
        }

        // コマ送り以外の要因で位置が動いたら論理位置を無効にし、次回は表示中のフレームから始め直す。
        // ・再生中のフレームが流れている　・送りが終わって0.7秒以上たってから位置が1.5秒以上ずれた（シーク/ファイル切替）
        private void OnFrameDisplayedForStep(double ptsSeconds)
        {
            _lastDisplayedPts = ptsSeconds;
            if (_frameStepPosValid && !_frameStepBusy)
            {
                bool stepsEnded = System.Diagnostics.Stopwatch.GetElapsedTime(_lastStepEndTs).TotalMilliseconds > 700;
                if (_isPlaying || (stepsEnded && Math.Abs(ptsSeconds - _frameStepPos.TotalSeconds) > 1.5))
                    _frameStepPosValid = false;
            }
        }

        private async Task StepFrameAsync(int direction)
        {
            if (_frameStepBusy || _isDragging || _dragCompleting) return;
            if (Player.Source == null || !Player.NaturalDuration.HasTimeSpan) return;

            _frameStepBusy = true;
            try
            {
                if (_isAutoFraming) StopAutoFrame();
                if (_isPlaying) { Player.Pause(); _isPlaying = false; UpdatePlayIcon(); _timer.Stop(); }

                var oneFrame = TimeSpan.FromSeconds(FrameStepSeconds);
                var step = TimeSpan.FromTicks(oneFrame.Ticks * _frameStepFrames);
                var dur = Player.NaturalDuration.TimeSpan;

                bool rebased = false;
                var prevStepPos = _frameStepPos;
                if (!_frameStepPosValid)
                {
                    // 新しいコマ送りの開始。いま画面に出ているフレームの時刻を起点にする
                    var basePos = Player.Position;
                    if (_lastDisplayedPts >= 0)
                    {
                        var shown = TimeSpan.FromSeconds(_lastDisplayedPts);
                        if ((shown - basePos).Duration() < TimeSpan.FromSeconds(2)) basePos = shown; // 前のファイルの古い値は使わない
                    }
                    _frameStepPos = basePos;
                    rebased = true;
                }

                var next = _frameStepPos + TimeSpan.FromTicks(step.Ticks * direction);
                var last = dur - oneFrame;
                if (last < TimeSpan.Zero) last = TimeSpan.Zero;
                if (next < TimeSpan.Zero) next = TimeSpan.Zero;
                if (next > last) next = last;

                _frameStepPos = next;
                _frameStepPosValid = true;

                // 半フレーム先へ着地させ、丸め誤差で前のフレームに落ちるのを防ぐ
                var seekTarget = next + TimeSpan.FromTicks(oneFrame.Ticks / 2);
                var swStep = System.Diagnostics.Stopwatch.StartNew();
                double shownBefore = _lastDisplayedPts;
                // コマ送りは音声再生を伴わないため、映像デコードだけをシークして1フレーム表示する専用APIを使う
                await Player.StepToVideoOnlyAsync(seekTarget, timeoutMs: 1000);
                Trace($"[Step] dir={direction:+0;-0} {_frameStepFrames}コマ(1コマ={oneFrame.TotalMilliseconds:F1}ms) " +
                      $"Position={Player.Position.TotalSeconds:F3} 表示pts: {shownBefore:F3}→{_lastDisplayedPts:F3} " +
                      $"起点の取り直し={(rebased ? "あり" : "なし")} 前回の論理位置={(rebased ? double.NaN : prevStepPos.TotalSeconds):F3} " +
                      $"目標={next.TotalSeconds:F3} 所要{swStep.ElapsedMilliseconds}ms");
                Timer_Tick(null, EventArgs.Empty); // 一時停止中はタイマーが止まっているため、シークバー/時刻表示を1回更新する
            }
            finally
            {
                _lastStepEndTs = System.Diagnostics.Stopwatch.GetTimestamp();
                _frameStepBusy = false;
            }
        }
        // ここまで


        private void AutoFrame_Click(object sender, RoutedEventArgs e)
        {
            if (_isAutoFraming) StopAutoFrame();
            else StartAutoFrame();
        }

        private void StartAutoFrame()
        {
            Trace($"StartAutoFrame fps={1000 / _frameIntervalMs:F1}");
            _isAutoFraming = true;
            _prevSpeed = Player.SpeedRatio;
            double fps = 1000.0 / _frameIntervalMs;
            double speed = Math.Clamp(fps / 30.0, 0.01, 1.0);
            Player.SpeedRatio = speed;
            SpeedSlider.Value = speed;
            if (!_isPlaying) { Player.Play(); _isPlaying = true; UpdatePlayIcon(); _timer.Start(); }
            if (AutoFrameLabel != null) AutoFrameLabel.Foreground = (Brush)FindResource("AccentBlue");
            StatusText.Text = $"スロー {speed:F2}×";
            Trace($"StartAutoFrame: speed={speed}");
        }

        private void StopAutoFrame()
        {
            Trace("StopAutoFrame");
            _isAutoFraming = false;
            double restoreSpeed = Math.Clamp(_prevSpeed > 0 ? _prevSpeed : 1.0, 0.1, 4.0);
            Player.SpeedRatio = restoreSpeed;
            // SliderをSpeed_Changedを経由せず直接更新（_isAutoFraming=falseなので二重適用なし）
            SpeedSlider.Value = restoreSpeed;
            if (AutoFrameLabel != null) AutoFrameLabel.Foreground = (Brush)FindResource("TextMuted");
            StatusText.Text = "";
            Trace($"StopAutoFrame: restored speed={restoreSpeed}");
        }

        private void FrameRate_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (FrameRateCombo?.SelectedItem is ComboBoxItem item &&
                double.TryParse(item.Tag?.ToString(), out double fps) && fps > 0)
            {
                _frameIntervalMs = 1000.0 / fps;
                Trace($"FrameRate_Changed: {fps}fps interval={_frameIntervalMs}ms");
                if (_isAutoFraming) StartAutoFrame(); // 速度再設定
            }
        }

        private void NextFile_Click(object sender, RoutedEventArgs e)
        {
            Trace("NextFile_Click");
            if (!NavigateFile(+1)) StatusText.Text = "次のファイルはありません";
        }

        private void PrevFile_Click(object sender, RoutedEventArgs e)
        {
            Trace("PrevFile_Click");
            if (!NavigateFile(-1)) StatusText.Text = "前のファイルはありません";
        }

        private bool NavigateFile(int delta)
        {
            if (string.IsNullOrEmpty(_lastFilePath)) return false;
            string? next = FindAdjacentVideo(_lastFilePath, delta);
            Trace($"NavigateFile delta={delta} next={next}");
            if (next == null) return false;
            LoadVideo(next);
            UpdateDnnStatusText();
            return true;
        }

        // ─────────────────────────────────────────────────────────────────
        // エラーログ出力機能
        // ─────────────────────────────────────────────────────────────────
        private void Player_MediaFailed(object sender, VerticalPlayer.Media.FfmpegMediaFailedEventArgs e)
        {
            Trace($"MediaFailed: {e.ErrorException?.GetType().Name}: {e.ErrorException?.Message}");
            Trace($"MediaFailed StackTrace: {e.ErrorException?.StackTrace}");
            string logPath = AppLogPaths.GetPath("play_error.txt");
            string logMessage = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | Error: {e.ErrorException?.Message}{Environment.NewLine}";
            try { File.AppendAllText(logPath, logMessage, new UTF8Encoding(false)); }
            catch { }
        }
    }
}

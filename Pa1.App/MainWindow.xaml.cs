using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Pa1.Core;

namespace Pa1.App
{
    public partial class MainWindow : Window
    {
        readonly AudioEngine _eng = new AudioEngine();
        readonly ObservableCollection<TrackRow> _rows = new ObservableCollection<TrackRow>();
        readonly PlaylistEngine _pl = new PlaylistEngine();
        string _page = "analyzer";
        string _lastDir;            /* 文件夹选择器起始目录（记住上次位置） */
        int _sortMode;              /* 0 导入序 · 1 标题A-Z · 2 标题Z-A · 3 专辑A-Z · 4 专辑Z-A */
        int _seqCounter;            /* 导入流水号（TrackRow.Seq） */
        bool _restorePending;       /* 曲库恢复读标签中：此刻落盘会把未恢复完的列表冲掉 */
        bool _scrubbing;
        bool _initDone;
        IntPtr _hwnd;               /* 窗口句柄（SourceInitialized 后有效）：WM_SETICON 等原生消息用 */
        int _mixRate, _mixBits;
        DateTime _mixT = DateTime.MinValue;
        double[] _lo, _hi, _fc;
        int[] _loBin, _hiBin;
        bool[] _dead;
        float _meterDb = (float)AnalyzerMath.DbFloor;
        double[] _peakT = new double[AnalyzerMath.BandN];
        DateTime _frozenAt = DateTime.MinValue;
        bool _frozen;
        Brush _ledOn, _ledOff, _ledClipOn;

        public sealed class TrackRow
        {
            public TrackMeta Meta;
            public int Seq;                 /* 导入序（排序后可还原） */
            /* setter 必须存在：WPF 对只读属性的 TwoWay/OneWayToSource 绑定直接抛异常（点击表格单元格即触发）。
               此处写穿到 Meta；表格本身 IsReadOnly + OneWay 绑定，实际不会走到 set。 */
            public string Title { get { return Meta.Title; } set { Meta.Title = value ?? ""; } }
            public string Artist { get { return Meta.Artist; } set { Meta.Artist = value ?? ""; } }
            public string Album { get { return Meta.Album; } set { Meta.Album = value ?? ""; } }
            public string Spec { get; set; }
        }

        public MainWindow()
        {
            /* 设置先于 InitializeComponent：XAML 属性赋值会触发 Vol_ValueChanged→Persist，
               若此时字典未加载，会把用户设置覆盖成默认值（回忆失效的根因） */
            Settings.Load();

            InitializeComponent();

            SpectrumControl.Perf.On = _perfOn;   /* --perf：开渲染探针（默认关，零开销） */
            ApplyProcessPriority();              /* 低端/满载机器上避免被饿死（见方法注释） */
            InitComboSources();                  /* 量程 / 归一化 / 刷新上限下拉的选项 */

            /* 窗口改为不透明：只有不透明表面才允许 ClearType（次像素抗锯齿），
               1x DPI 下小字要清楚只能走这条路。外轮廓交给 DWM 的圆弧（8px）——
               连续曲率的 squircle 需要分层窗口，与 ClearType 互斥，按要求取 ClearType。 */
            AllowsTransparency = false;
            if (WinBg != null) WinBg.CornerRadius = new CornerRadius(0);
            ApplyTextMode();

            /* 曲名字体：SkiaTitle 在首次渲染时按需解压/加载 TTF（失败则回退 WPF 文本）；
               不再在这里给 TextBlock 换 FontFamily——曲名已改用 Skia 自绘。 */



            /* 透明无边框窗口的最大化需要约束到工作区（否则盖住任务栏）；
               并禁用 Win11 DWM 自动圆角——否则组合器的圆弧裁剪会盖掉 squircle 连续曲率角 */
            SourceInitialized += (ss, ee) =>
            {
                _hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                var src = System.Windows.Interop.HwndSource.FromHwnd(_hwnd);
                if (src != null) src.AddHook(WindowMessageHook);
                ApplyWindowIcon();          /* 句柄就绪后才会真正下发 HICON */
                /* 不透明窗口：外轮廓由 DWM 画圆弧（DWMWCP_ROUND），我们自己不裁角 */
                int pref = 2;
                int hr = DwmSetWindowAttribute(_hwnd, 33 /*DWMWA_WINDOW_CORNER_PREFERENCE*/, ref pref, 4);
                QueueDisplayUpdate();
                try
                {
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "gsharpminor-crash.log"),
                        DateTime.Now + " [dwm] corner-pref hr=0x" + hr.ToString("X8") + Environment.NewLine);
                }
                catch { }
            };

            /* 换屏/改缩放后任务栏要的像素尺寸变了 → 重新挑 ICO 帧下发 */
            DpiChanged += (ss, ee) => { QueueDisplayUpdate(); ApplyWindowIcon(); };

            /* 排序下拉用字符串 Items（与 DevCombo 设备列表同路） */
            SortCombo.ItemsSource = new[]
                { "Sort · Import", "Sort · Title A-Z", "Sort · Title Z-A", "Sort · Album A-Z", "Sort · Album Z-A" };

            /* 命令行自动化通道：--page=library --theme=light --add=<文件> --exclusive/--shared --dsd=dop|native|pcm --play --no-save */
            bool cliPlay = false;
            foreach (var a in Environment.GetCommandLineArgs())
            {
                if (a == "--no-save") Settings.NoSave = true;
                else if (a == "--exclusive") _cliExclusive = true;
                else if (a == "--shared") _cliShared = true;
                else if (a == "--play") cliPlay = true;
            }

            /* 恢复窗口记忆（高 DPI 下按工作区钳制，避免传输台被裁出屏） */
            var wa = SystemParameters.WorkArea;
            if (Settings.GetDouble("win.left", -1) >= 0)
            {
                Left = Settings.GetDouble("win.left", Left);
                Top = Settings.GetDouble("win.top", Top);
                Width = Settings.GetDouble("win.w", Width);
                Height = Settings.GetDouble("win.h", Height);
            }
            /* 启动时也使用相同的内容下限。 */
            double minW, minH;
            ComputeMinSize(wa.Width, wa.Height, out minW, out minH);
            if (Height > wa.Height) Height = wa.Height - 16;
            if (Width > wa.Width) Width = wa.Width - 16;
            if (Width < minW) Width = minW;
            if (Height < minH) Height = minH;
            if (Left + Width > wa.Right) Left = Math.Max(wa.Left, wa.Right - Width);
            if (Top + Height > wa.Bottom) Top = Math.Max(wa.Top, wa.Bottom - Height);

            _lo = new double[AnalyzerMath.BandN];
            _hi = new double[AnalyzerMath.BandN];
            _fc = new double[AnalyzerMath.BandN];
            AnalyzerMath.BuildBands(_lo, _hi, _fc);

            _eng.StateChanged += () => Dispatcher.BeginInvoke(new Action(SyncUI));
            /* 曲目自然播完 → 自动切下一曲（此前事件链断了：PlaybackStopped 只刷 UI 不推进） */
            _eng.TrackEnded += () => Dispatcher.BeginInvoke(new Action(OnTrackEnded));
            _eng.DevSvc.Changed += () => Dispatcher.BeginInvoke(new Action(() => { RefreshDevList(); SyncUI(); }));
            /* 设备拔出（WASAPI 通知，COM 线程回调）→ 切回 UI 线程暂停并提示 */
            _eng.DevSvc.DeviceLost += id => Dispatcher.BeginInvoke(new Action(() => OnDeviceLost(id)));

            /* vsync 对齐的渲染循环：≥60fps 且随显示器刷新率自适应（60/75/120/144Hz）。
               DispatcherTimer 会被 Windows 15.6ms 定时器粒度锁死在 ~32fps，弃用。 */
            CompositionTarget.Rendering += OnRenderingTick;

            /* 电平条右端跟随走带行竖线（窗口拉宽/模式文案变化都会触发重排） */
            if (TransportCard != null)
                TransportCard.LayoutUpdated += (s2, e2) => AlignLevelMeter();

            /* --vol-popup：启动 1.2 秒后自动展开音量面板（供截图/自检用）
               --vol-snap=<路径>：再把面板渲染成 PNG（Popup 是独立窗口，普通截图抓不到） */
            string volSnap = null;
            foreach (var a in Environment.GetCommandLineArgs())
                if (a.StartsWith("--vol-snap=", StringComparison.Ordinal)) volSnap = a.Substring(11);
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--vol-popup") >= 0 || volSnap != null)
            {
                var t2 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
                t2.Tick += (s2, e2) =>
                {
                    t2.Stop();
                    ToggleVolPop();
                    if (volSnap != null) SnapVolPop(volSnap);
                };
                t2.Start();
            }

            PreviewMouseDown += Window_PreviewMouseDown;
            Deactivated += (s2, e2) => CloseVolPop();
            LocationChanged += (s2, e2) => CloseVolPop();

            /* 设备拔出提示条：10 秒后自动收起（一次性通知，不该长期占着频谱区） */
            _devLostTimer.Tick += (s2, e2) => HideDevLost();

            RefreshDevList();

            /* --test-dev-lost：4 秒后模拟"当前设备被拔出"，用来验证暂停 + 提示（不用真拔线） */
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--test-dev-lost") >= 0)
            {
                var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
                t.Tick += (s2, e2) =>
                {
                    t.Stop();
                    var d = _eng.DevSvc.Selected;
                    if (d != null) OnDeviceLost(d.Id);
                };
                t.Start();
            }

            /* 恢复主题/音量/独占/播放模式/页签（在 CLI 覆盖前） */
            Theme.Set(Settings.Get("theme", "dark"));
            if (_cliExclusive) _eng.DevSvc.ExclusiveOn = true;
            else if (_cliShared) _eng.DevSvc.ExclusiveOn = false;
            else _eng.DevSvc.ExclusiveOn = Settings.Get("exclusive", "0") == "1";
            /* 恢复 DSD 输出模式（dop/native/pcm，非法值回 dop） */
            string dsdMode = Settings.Get("dsd.mode", "dop");
            _eng.DsdMode = dsdMode == "native" || dsdMode == "pcm" ? dsdMode : "dop";
            /* 恢复响度归一化（norm.on / norm.target） */
            _eng.NormOn = Settings.Get("norm.on", "0") == "1";
            double nt = Settings.GetDouble("norm.target", -18);
            if (nt >= -40 && nt <= -5) _eng.NormTarget = nt;
            _pl.ModeIdx = Settings.GetInt("mode", 0);
            if (_pl.ModeIdx < 0 || _pl.ModeIdx >= PlayMode.All.Length) _pl.ModeIdx = 0;
            /* 恢复频谱量程（只接受 -60/-72/-96 三档） */
            double rf = Settings.GetDouble("dbfloor", -96);
            AnalyzerMath.DbFloor = (rf == -60 || rf == -72) ? rf : -96;
            /* 恢复排序档位（0 导入序 … 4 专辑 Z-A） */
            _sortMode = Settings.GetInt("sort", 0);
            if (_sortMode < 0 || _sortMode > 4) _sortMode = 0;
            /* 频谱重绘上限（0 = 跟随刷新率，>0 = 硬上限；命令行 --spec-fps= 可覆盖）
               电池供电时默认收到 60fps：省一半合成功耗，观感几乎无差。 */
            bool onBattery = SystemParameters.PowerLineStatus == PowerLineStatus.Offline;
            InitSpecFps(Settings.GetInt("specfps", onBattery ? 60 : 0));
            if (SortCombo != null) SortCombo.SelectedIndex = _sortMode;
            UpdateThemeBrushes();
            SetPage(Settings.Get("page", "analyzer"));

            _vol = Settings.GetDouble("vol", 80);
            if (_eng != null) _eng.SetVolume((float)(_vol / 100.0));   /* 启动即按存档音量生效 */
            ApplyVolumeUi();
            SyncUI();

            int cliAdded = 0, cliSkipped = 0;   /* --add 全程累计（多条 --add 不逐条覆盖统计） */
            foreach (var a in Environment.GetCommandLineArgs())
            {
                try
                {
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "gsharpminor-crash.log"),
                        DateTime.Now + " [cli] " + a + Environment.NewLine);
                }
                catch { }
                if (a == "--page=library") SetPage("library");
                else if (a == "--page=analyzer") SetPage("analyzer");
                else if (a == "--theme=light") { Theme.Set("light"); UpdateThemeBrushes(); SyncUI(); SpecView.InvalidateVisual(); }
                else if (a == "--theme=dark") { Theme.Set("dark"); UpdateThemeBrushes(); SyncUI(); SpecView.InvalidateVisual(); }
                else if (a.StartsWith("--vol="))
                {
                    double v;
                    if (double.TryParse(a.Substring(6), out v)) SetVolume(v);
                }
                else if (a.StartsWith("--sort="))
                {
                    string sv = a.Substring(7).ToLowerInvariant();
                    _sortMode = sv == "title-az" ? 1 : sv == "title-za" ? 2
                              : sv == "album-az" ? 3 : sv == "album-za" ? 4 : 0;
                    if (SortCombo != null) SortCombo.SelectedIndex = _sortMode;
                }
                else if (a.StartsWith("--spec-fps="))
                {
                    /* 30 / 60 / 90 / 120 / 0（或 max/inf/unlimited = 不限）；其它值收敛到最近档位 */
                    string sv = a.Substring(11).Trim().ToLowerInvariant();
                    int sf;
                    if (sv == "max" || sv == "inf" || sv == "unlimited" || sv == "none") InitSpecFps(0);
                    else if (int.TryParse(sv, NumberStyles.Integer, CultureInfo.InvariantCulture, out sf)) InitSpecFps(sf);
                }
                else if (a == "--norm") _eng.SetNorm(true);
                else if (a.StartsWith("--norm-target="))
                {
                    double nt2;
                    if (double.TryParse(a.Substring(14), NumberStyles.Float, CultureInfo.InvariantCulture, out nt2)
                        && nt2 >= -40 && nt2 <= -5) _eng.NormTarget = nt2;
                }
                else if (a.StartsWith("--dsd="))
                {
                    string dv = a.Substring(6).ToLowerInvariant();
                    _eng.SetDsdMode(dv == "native" ? "native" : dv == "pcm" ? "pcm" : "dop");
                }
                else if (a.StartsWith("--add="))
                {
                    string p = a.Substring(6);
                    var batch = new List<string>();
                    try
                    {
                        if (Directory.Exists(p)) ScanAudioDir(p, batch);   /* CLI 亦可整目录批量 */
                        else if (File.Exists(p)) batch.Add(p);
                    }
                    catch { }
                    foreach (var f in batch)
                    {
                        try
                        {
                            var meta = TagReader.Read(f);
                            if (meta.Spec != null)
                            {
                                if (AddTrackIfNew(meta, f)) cliAdded++;
                                else cliSkipped++;   /* 去重校验：已有/批内重复 */
                            }
                        }
                        catch { }
                    }
                    TrackList.ItemsSource = _rows;
                    PlStats.Text = _rows.Count + " TRACKS"
                        + (cliAdded > 0 ? " · +" + cliAdded + " ADDED" : "")
                        + (cliSkipped > 0 ? " · " + cliSkipped + " SKIPPED" : "");
                    try
                    {
                        File.AppendAllText(Path.Combine(Path.GetTempPath(), "gsharpminor-crash.log"),
                            DateTime.Now + " [add-cli] dir=" + p + " batch=" + batch.Count
                            + " total +" + cliAdded + " added, " + cliSkipped + " skipped, total=" + _rows.Count
                            + Environment.NewLine);
                    }
                    catch { }
                }
            }
            ApplySort(_sortMode);          /* CLI --add 同步路径：立即按档重排 */
            /* 曲库记忆：重启自动恢复上次导入（--no-save 测试通道不恢复，防污染） */
            if (!Settings.NoSave) RestoreTracks();
            /* CLI --add 同步路径也要落盘（GUI 走 AddFilesAsync 完成回调）；
               恢复在途时不存——完成回调会合并后统一存 */
            if (!Settings.NoSave && !_restorePending && _rows.Count > 0) SaveTracks();
            if (cliPlay && _rows.Count > 0) PlayIndex(0);
            _initDone = true;
            Persist();   /* 构造完成即固化一次（覆盖 taskkill 等非优雅退出） */
        }

        bool _cliExclusive;
        bool _cliShared;

        void Persist()
        {
            if (!_initDone) return;   /* 构造期间（XAML 属性事件）不落盘，防默认值覆盖用户设置 */
            if (VolHost == null || _eng == null || _pl == null) return;
            Settings.Set("theme", Theme.Cur.Name);
            Settings.Set("specfps", _specCap.ToString(CultureInfo.InvariantCulture));
            Settings.Set("dbfloor", AnalyzerMath.DbFloor.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Settings.Set("exclusive", _eng.DevSvc.ExclusiveOn ? "1" : "0");
            Settings.Set("dsd.mode", _eng.DsdMode);
            Settings.Set("norm.on", _eng.NormOn ? "1" : "0");
            Settings.Set("norm.target", _eng.NormTarget.ToString(CultureInfo.InvariantCulture));
            Settings.Set("mode", _pl.ModeIdx.ToString());
            Settings.Set("page", _page);
            Settings.Set("vol", ((int)Math.Round(_vol)).ToString());
            /* 窗口几何：WPF 在 Show 前 Left/Top 为 NaN，勿落盘污染 */
            if (!double.IsNaN(Left) && !double.IsNaN(Top) && !double.IsNaN(Width) && !double.IsNaN(Height))
            {
                Settings.Set("win.left", ((int)Left).ToString());
                Settings.Set("win.top", ((int)Top).ToString());
                Settings.Set("win.w", ((int)Width).ToString());
                Settings.Set("win.h", ((int)Height).ToString());
            }
            Settings.Save();
        }

        void UpdateThemeBrushes()
        {
            var T = Theme.Cur;
            SetRes("BgBrush", T.WBg);
            SetRes("PanelBrush", T.WPanel);
            SetRes("Panel2Brush", T.WPanel2);
            SetRes("LineBrush", T.WLine);
            SetRes("TextBrush", T.WText);
            SetRes("MutedBrush", T.WMuted);
            SetRes("WinBtnBrush", T.WWnd);
            SetRes("TopBarBrush", T.WTopBar);
            SetRes("PhosBrush", T.WPhos);
            SetRes("PhosDimBrush", T.WPhosDim);
            SetRes("AmberBrush", T.WAmber);
            /* 音量条填充：磷光绿 → 琥珀 的横向渐变（跟着主题走） */
            var volGrad = new LinearGradientBrush(T.WPhos, T.WAmber, new Point(0, 0), new Point(1, 0));
            volGrad.Freeze();
            Resources["VolFillBrush"] = volGrad;
            /* 滚动条 thumb：Light=CLIP 琥珀、Dark=原磷光绿（用户指定，Dark 不改色） */
            SetRes("ScrollThumbBrush", ReferenceEquals(T, ThemePal.Dark) ? T.WPhosDim : T.WAmber);
            SetRes("TrackBgBrush", T.WTrackBg);
            SetRes("HoverBrush", Color.FromArgb(26, T.WPhos.R, T.WPhos.G, T.WPhos.B));
            SetRes("SelBrush", Color.FromArgb(76, T.WPhos.R, T.WPhos.G, T.WPhos.B));
            _ledOn = new SolidColorBrush(T.WPhos);
            _ledOff = new SolidColorBrush(T.WTrackBg);
            _ledClipOn = new SolidColorBrush(T.WAmber);
            _ledStateInit = false;   /* 换肤后下一帧按新画刷重设（暂停时也要跟上，否则留着旧主题色） */
            /* 品牌辉光：由 SkiaBrand 按主题色自己重绘（不再走 DropShadowEffect，
               否则 Effect 管线会把 72px 的细斜体笔画糊掉） */
            /* 品牌辉光：单独一层模糊文本，颜色跟主题走（清晰字不挂 Effect，不会被糊） */
            if (BrandGlowFx != null) BrandGlowFx.Color = T.WPhos;
            GlowSig = NewGlow(GlowSig, 10, GlowSig != null ? GlowSig.Opacity : 0, T.WPhos);
            LedSignal.Effect = GlowSig;
            GlowClip = NewGlow(GlowClip, 10, GlowClip != null ? GlowClip.Opacity : 0, T.WAmber);
            LedClip.Effect = GlowClip;
            /* 电平表渐变：磷光绿 → 琥珀（高电平警示） */
            var g = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
            g.GradientStops.Add(new GradientStop(T.WPhosDim, 0));
            g.GradientStops.Add(new GradientStop(T.WPhos, 0.72));
            g.GradientStops.Add(new GradientStop(T.WAmber, 1));
            MeterFill.Fill = g;
            /* 窗口图标（任务栏/Alt-Tab）随主题：Dark=黑金谱号 / Light=米绿谱号。
               走 WindowIcon（多尺寸 ICO + WM_SETICON），不用 Window.Icon——后者会把 1024px
               源图原尺寸做成 HICON，任务栏 48px 处一步缩下去反而发糊。 */
            ApplyWindowIcon();
        }

        /// <summary>把当前主题的窗口图标发给系统。hwnd 未建立时（构造期）是空操作。</summary>
        void ApplyWindowIcon()
        {
            if (_hwnd == IntPtr.Zero) return;
            WindowIcon.Apply(_hwnd, ReferenceEquals(Theme.Cur, ThemePal.Dark));
        }

        void SetRes(string key, Color c)
        {
            /* 画刷可能被样式/渲染管线冻结（Pen、模板封存）——改 Color 会抛「只读状态」异常。
               直接换新实例；XAML 均为 DynamicResource，会自动重解析到新画刷。 */
            Resources[key] = new SolidColorBrush(c);
        }

        static DropShadowEffect NewGlow(DropShadowEffect old, double blur, double opacity, Color c)
        {
            return new DropShadowEffect { BlurRadius = blur, ShadowDepth = 0, Opacity = opacity, Color = c };
        }

        void RefreshDevList()
        {
            DevCombo.ItemsSource = _eng.DevSvc.Devices.Select(d => d.Label).ToList();
            DevCombo.SelectedIndex = Math.Max(0, _eng.DevSvc.Devices.IndexOf(_eng.DevSvc.Selected));
        }

        /* ════════ 分析节拍（vsync 驱动，帧率随显示器刷新率自适应） ════════ */
        TimeSpan _lastRT = TimeSpan.MinValue;
        double _frameDt = 0.016;
        int _tickCount;
        DateTime _beatStart = DateTime.MinValue;
        int _beatTicks;

        void OnRenderingTick(object sender, EventArgs e)
        {
            var rt = (e as RenderingEventArgs)?.RenderingTime ?? TimeSpan.FromTicks(DateTime.Now.Ticks);
            if (_beatStart == DateTime.MinValue) _beatStart = DateTime.Now;
            double dt = _lastRT == TimeSpan.MinValue ? 0.016 : (rt - _lastRT).TotalSeconds;
            _lastRT = rt;
            if (dt <= 0 || dt > 0.25) dt = 0.016;
            _frameDt = dt;
            Tick();
        }

        void Tick()
        {
            try
            {
                long t0 = _perfOn ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                TickCore();
                if (_perfOn)
                {
                    SpectrumControl.Perf.AddUi((System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0
                        / System.Diagnostics.Stopwatch.Frequency);
                    PerfTick();
                }
                _beatTicks++;
                if (++_tickCount % 200 == 0)   /* 每 ~5s 心跳（含实测 FPS） */
                {
                    double fps = 0;
                    if (_beatStart != DateTime.MinValue)
                    {
                        double sec = (DateTime.Now - _beatStart).TotalSeconds;
                        if (sec > 0.1) fps = _beatTicks / sec;
                    }
                    _beatStart = DateTime.Now;
                  _beatStart = DateTime.Now;
                _beatTicks = 0;
                /* 内存/GC 诊断：验证是否存在「越用越卡」的泄漏（堆/Gen2/LOH 应平稳） */
                long gcMb, wsMb; int g0, g1, g2;
                try
                {
                    gcMb = GC.GetTotalMemory(false) >> 20;
                    g0 = GC.CollectionCount(0); g1 = GC.CollectionCount(1); g2 = GC.CollectionCount(2);
                    wsMb = System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 >> 20;
                }
                catch { gcMb = wsMb = -1; g0 = g1 = g2 = -1; }
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "gsharpminor-crash.log"),
                    DateTime.Now + " [beat] ticks=" + _tickCount + " fps=" + fps.ToString("0.0")
                    + " mem=" + gcMb + "M ws=" + wsMb + "M g0=" + g0 + " g1=" + g1 + " g2=" + g2 + Environment.NewLine);
                }
            }
            catch (Exception ex)
            {
                try
                {
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "gsharpminor-crash.log"),
                        DateTime.Now + " [tick] " + ex + Environment.NewLine);
                }
                catch { }
            }
        }

        /* ════════ 信号灯（SIG / CLIP） ════════
           灯的颜色来自主题（_ledOn/_ledOff/_ledClipOn）。只在状态真正翻转时赋值：
           WPF 对相同值不重绘，所以每帧调用也不会产生合成开销；
           换肤时把 _ledStateInit 置假，下一帧强制按新主题重设（暂停/静音时也一样）。 */
        bool _ledSigOn, _ledClipOnState, _ledStateInit;

        void ApplySignalLeds(bool sig, bool clip)
        {
            if (LedSignal == null || LedClip == null) return;
            if (!_ledStateInit || sig != _ledSigOn)
            {
                _ledSigOn = sig;
                LedSignal.Fill = sig ? _ledOn : _ledOff;
                if (GlowSig != null) GlowSig.Opacity = sig ? 0.85 : 0.0;
            }
            if (!_ledStateInit || clip != _ledClipOnState)
            {
                _ledClipOnState = clip;
                LedClip.Fill = clip ? _ledClipOn : _ledOff;
                if (GlowClip != null) GlowClip.Opacity = clip ? 0.85 : 0.0;
            }
            _ledStateInit = true;
        }

        void TickCore()
        {            var now = DateTime.UtcNow;
            double dt = _frameDt;   /* vsync 帧距（RenderingTime 测得），平滑常数随刷新率自适应 */
            if (dt <= 0 || dt > 0.25) dt = 0.016;

            /* Analyze 已在后台线程跑（AudioEngine.AnalyzeLoop）——UI 只读结果，不再做 FFT */
            var fd = _eng.FreqDb;

            /* 混音格式缓存 2s（GetMixFormat 是 COM 调用，不该每帧走） */
            if (_mixRate == 0 || (now - _mixT).TotalSeconds > 2)
            {
                _eng.DevSvc.GetMixFormat(out _mixRate, out _mixBits);
                _mixT = now;
            }
            int devRate = _mixRate, devBits = _mixBits;
            double binHz = (_eng.FftRate > 0 ? _eng.FftRate : devRate) / (double)_eng.FftSize;
            if (_loBin == null)
            {
                _loBin = new int[AnalyzerMath.BandN];
                _hiBin = new int[AnalyzerMath.BandN];
                _dead = new bool[AnalyzerMath.BandN];
            }
            double nyqBin = fd.Length - 1;
            for (int i = 0; i < AnalyzerMath.BandN; i++)
            {
                _dead[i] = _lo[i] / binHz >= nyqBin;
                _loBin[i] = Math.Max(1, (int)(_lo[i] / binHz));
                _hiBin[i] = (int)Math.Min(nyqBin, _hi[i] / binHz);
            }

            /* 电平表 */
            double rmsDb = 20 * Math.Log10(_eng.Rms + 1e-9);
            double kMA = 1 - Math.Pow(1 - 0.50, dt * 60), kMR = 1 - Math.Pow(1 - 0.10, dt * 60);
            _meterDb += (float)((rmsDb - _meterDb) * (rmsDb > _meterDb ? kMA : kMR));
            double lv = Math.Max(0, Math.Min(1, (_meterDb + 54) / 54));
            bool sig = _eng.Rms > 0.012, clip = _eng.Clipped;

            /* 频段平滑 + 峰值保持 */
            double kAtk = 1 - Math.Pow(1 - 0.55, dt * 60), kRel = 1 - Math.Pow(1 - 0.12, dt * 60);
            double nowMs = now.Subtract(new DateTime(1970, 1, 1)).TotalMilliseconds;
            var disp = SpecView.Disp;
            var peak = SpecView.Peak;
            for (int i = 0; i < AnalyzerMath.BandN; i++)
            {
                double target = _dead[i] ? AnalyzerMath.DbFloor
                    : Math.Max(AnalyzerMath.DbFloor, Math.Min(AnalyzerMath.DbCeil,
                        AnalyzerMath.BandValue(fd, _loBin[i], _hiBin[i], "max", _eng.CalOffset)));
                disp[i] += (float)((target - disp[i]) * (target > disp[i] ? kAtk : kRel));
                if (disp[i] >= peak[i]) { peak[i] = disp[i]; _peakT[i] = nowMs; }
                else if (nowMs - _peakT[i] > 5000)
                    peak[i] = Math.Max(disp[i], peak[i] - 20 * (float)dt);
            }
            SpecView.HasContent = _eng.IsLoaded || _eng.Rms > 0.001;

            /* 曲库页时分析仪整块是 Collapsed：不提交（连电平表/进度条都不可见），
               分层窗口每帧合成本来就贵，看不见的就别画。 */
            bool analyzerVisible = PageA != null && PageA.Visibility == Visibility.Visible;

            /* 信号灯是"状态量"（只有通/断两种），更新它不产生每帧重排，所以放在节流闸门外：
               WPF 对相同画刷赋值是空操作，不会弄脏窗口；而放进闸门里会在暂停/静音
               （数据不变 → 闸门不通过）时留下旧主题的颜色——Light 下曾出现近黑的灯。 */
            ApplySignalLeds(sig, clip);

            /* 视觉提交统一走节流闸门（见 SpectrumGate）：跟随刷新率或所选档位，
               数据没变化则整帧跳过。 */
            if (analyzerVisible && SpectrumGate())
            {
                MeterFill.Width = lv * MeterTrack.ActualWidth;
                SpecView.InvalidateVisual();

                if (!_scrubbing && _eng.IsLoaded)
                {
                    double pos = _eng.Position, len = _eng.Length;
                    double ratio = len > 0 ? pos / len : 0;
                    ScrubHead.X1 = ScrubHead.X2 = ratio * ScrubTrack.ActualWidth;
                    ScrubFill.Width = ratio * ScrubTrack.ActualWidth;
                }
            }

            /* 文本只在内容变化时写（每帧拼串 + TextBlock 重排曾是 GC/渲染 churn） */
            if (!_scrubbing && _eng.IsLoaded)
            {
                double pos = _eng.Position, len = _eng.Length;
                string ts = Fmt(pos), tl = Fmt(len);
                if (ts != _lastTimeNow) { TimeNow.Text = ts; _lastTimeNow = ts; }
                if (tl != _lastTimeTotal) { TimeTotal.Text = tl; _lastTimeTotal = tl; }
                if (ts != _lastSubT || tl != _lastSubL)
                {
                    NpSub.Text = MetaText() + " · " + ts + " / " + tl;
                    _lastSubT = ts; _lastSubL = tl;
                }
            }
        }

        /* ════════ 频谱刷新上限 ════════
           分层窗口每帧要把整张位图重传并整窗合成，这是真正的成本（Skia 绘制本身约 1ms）。
           档位固定为 30 / 60 / 90 / 120 / 不限（0）：数值即每秒提交上限，"不限"跟随显示器刷新率。
           面板上的 FPS · … 按钮循环切换；--spec-fps=N（或 max）与 Settings "specfps" 可固定。 */
        static readonly int[] SpecFpsOptions = { 30, 60, 90, 120, 0 };
        int _specCap;
        long _specTickTs;          /* 上次进入闸门时刻 */
        double _specBudget;        /* 时间预算余额（ms） */

        /* 把手里的任何值收敛到档位上（命令行 / 旧配置里可能有 45、144 之类） */
        static int SnapSpecFps(int cap)
        {
            if (cap <= 0) return 0;
            int best = SpecFpsOptions[0], bestD = int.MaxValue;
            foreach (int o in SpecFpsOptions)
            {
                if (o == 0) continue;
                int d = Math.Abs(o - cap);
                if (d < bestD) { bestD = d; best = o; }
            }
            return best;
        }

        void InitSpecFps(int cap)
        {
            _specCap = SnapSpecFps(cap);
            _specBudget = 0;
            _specTickTs = 0;
        }

        /* ════════ 下拉：量程 / 归一化 / 刷新上限 ════════
           三者原来都是"点击轮换"的按钮，现在改成统一的下拉（传输台上只剩走带与播放模式）。
           选项与取值一一对应；SyncRangeNormFps 负责把程序状态（含快捷键改动）回写到下拉，
           期间用 _syncingCombos 抑制 SelectionChanged，避免自激。 */
        static readonly string[] RangeLabels = { "Range · -60dB", "Range · -72dB", "Range · -96dB" };
        static readonly string[] NormLabels = { "NORM · OFF", "NORM · ON" };
        static readonly string[] FpsLabels = { "FPS · 30", "FPS · 60", "FPS · 90", "FPS · 120", "FPS · MAX" };
        /* DSD 下拉去掉 "DSD · " 前缀：省下的宽度让给左侧的设备名（设备名可能很长）。
           完整含义放在控件 ToolTip 里。 */
        static readonly string[] DsdLabels = { "DoP", "Native", "PCM" };
        static readonly string[] DsdIds = { "dop", "native", "pcm" };
        bool _syncingCombos;

        void InitComboSources()
        {
            if (RangeCombo == null) return;
            RangeCombo.ItemsSource = RangeLabels;
            NormCombo.ItemsSource = NormLabels;
            FpsCombo.ItemsSource = FpsLabels;
            DsdCombo.ItemsSource = DsdLabels;
            /* 播放模式：直接用 PlayMode.All 的 Label（Order / Shuffle / Alb Order / Alb Shuf / Repeat 1） */
            var modes = new string[PlayMode.All.Length];
            for (int i = 0; i < modes.Length; i++) modes[i] = PlayMode.All[i].Label;
            ModeCombo.ItemsSource = modes;
            SyncRangeNormFps();
        }

        void SyncRangeNormFps()
        {
            if (RangeCombo == null) return;
            _syncingCombos = true;
            try
            {
                int ri = Array.IndexOf(DbRanges, AnalyzerMath.DbFloor);
                RangeCombo.SelectedIndex = ri < 0 ? DbRanges.Length - 1 : ri;
                NormCombo.SelectedIndex = (_eng != null && _eng.NormOn) ? 1 : 0;
                int fi = Array.IndexOf(SpecFpsOptions, _specCap);
                FpsCombo.SelectedIndex = fi < 0 ? SpecFpsOptions.Length - 1 : fi;
                if (ModeCombo != null && _pl != null)
                {
                    ModeCombo.SelectedIndex = _pl.ModeIdx;
                    ModeCombo.ToolTip = _pl.Mode.Title;   /* 下拉里放的是短标签，完整说明走 ToolTip */
                }
                if (DsdCombo != null && _eng != null)
                {
                    int di = Array.IndexOf(DsdIds, _eng.DsdMode ?? "dop");
                    DsdCombo.SelectedIndex = di < 0 ? 0 : di;
                }
            }
            finally { _syncingCombos = false; }
        }

        void RangeCombo_SelectionChanged(object s, SelectionChangedEventArgs e)
        {
            if (_syncingCombos || RangeCombo.SelectedIndex < 0) return;
            ApplyDbFloor(DbRanges[RangeCombo.SelectedIndex]);
        }

        void NormCombo_SelectionChanged(object s, SelectionChangedEventArgs e)
        {
            if (_syncingCombos || NormCombo.SelectedIndex < 0) return;
            _eng.SetNorm(NormCombo.SelectedIndex == 1);
            SyncUI();
            Persist();
        }

        void FpsCombo_SelectionChanged(object s, SelectionChangedEventArgs e)
        {
            if (_syncingCombos || FpsCombo.SelectedIndex < 0) return;
            InitSpecFps(SpecFpsOptions[FpsCombo.SelectedIndex]);
            if (SpecView != null) SpecView.InvalidateVisual();
            Persist();
        }

        void ModeCombo_SelectionChanged(object s, SelectionChangedEventArgs e)
        {
            if (_syncingCombos || ModeCombo.SelectedIndex < 0) return;
            _pl.ModeIdx = ModeCombo.SelectedIndex;
            if (ModeCombo != null) ModeCombo.ToolTip = _pl.Mode.Title;
            SyncUI();
            Persist();
        }

        void DsdCombo_SelectionChanged(object s, SelectionChangedEventArgs e)
        {
            if (_syncingCombos || DsdCombo.SelectedIndex < 0) return;
            if (_loading) return;
            _eng.SetDsdMode(DsdIds[DsdCombo.SelectedIndex]);
            SyncUI();
            Persist();
        }

        bool SpectrumGate()
        {
            /* 时间预算累加（减去目标而不是清零）：合成帧距本来就不均匀（有的 8ms、有的 25ms），
               只在整数帧上提交会把低档位量化成 2/3 目标；保留余额可让平均速率精确落在档位上。 */
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            double elapsed = _specTickTs != 0
                ? (now - _specTickTs) * 1000.0 / System.Diagnostics.Stopwatch.Frequency : 0;
            _specTickTs = now;
            if (elapsed < 0 || elapsed > 250) elapsed = 0;     /* 首帧/卡顿：不计入预算 */

            bool changed = SpectrumChanged();
            if (!changed)
            {
                /* 数据没变（暂停 / 静音 / HOLD）：不提交，并清空预算（恢复播放时不会立刻补一帧） */
                if (SpectrumControl.Perf.On) SpectrumControl.Perf.Skips++;
                _specBudget = 0;
                return false;
            }
            if (_specCap <= 0) return true;                   /* 不限：每个合成帧都提交 */

            double target = 1000.0 / _specCap;
            /* 单次间隔最多记 2 个目标：卡顿时丢帧而不是攒一堆信用（否则恢复瞬间会连发几帧） */
            if (elapsed > target * 2) elapsed = target * 2;
            _specBudget += elapsed;
            if (_specBudget < target) return false;
            _specBudget -= target;
            if (_specBudget > target * 2) _specBudget = target * 2;
            return true;
        }

        /* 数据变化检测：每 4 个频段比一次 float 位值 + HOLD/量程/有内容状态。
           预分配快照数组，比较与拷贝都无分配。 */
        float[] _sigDisp, _sigPeak;
        int _sigState = -1;

        bool SpectrumChanged()
        {
            var disp = SpecView.Disp;
            var peak = SpecView.Peak;
            int state = SpecView.StateStamp;
            if (_sigDisp == null)
            {
                _sigDisp = new float[AnalyzerMath.BandN];
                _sigPeak = new float[AnalyzerMath.BandN];
            }
            bool changed = state != _sigState;
            if (!changed)
            {
                for (int i = 0; i < AnalyzerMath.BandN; i += 4)
                {
                    if (disp[i] != _sigDisp[i] || peak[i] != _sigPeak[i]) { changed = true; break; }
                }
            }
            if (changed)
            {
                Array.Copy(disp, _sigDisp, AnalyzerMath.BandN);
                Array.Copy(peak, _sigPeak, AnalyzerMath.BandN);
                _sigState = state;
            }
            return changed;
        }

        string _lastTimeNow, _lastTimeTotal, _lastSubT, _lastSubL;

        static string Fmt(double sec)
        {
            if (double.IsNaN(sec) || double.IsInfinity(sec) || sec < 0) sec = 0;
            return ((int)sec / 60) + ":" + ((int)sec % 60).ToString("D2");
        }

        string MetaText()
        {
            if (_eng.Meta == null) return "NO DISC";
            var m = _eng.Meta;
            var sp = m.Spec != null ? FormatProbe.SpecLabel(m.Spec) : "";
            /* 曲名已在上面的曲名标题里，这里不再重复：只留艺人 + 规格。
               长曲名不会再撑出第二行，副标题保持一行。 */
            return (m.Artist + "  ·  " + sp).Trim(' ', '·');
        }

        /// <summary>曲名的唯一写入口：文本与轮播必须同步更新，
        /// 否则会出现「换了字体但行程还是旧宽度」的错位。</summary>
        void SetTitleText(string title)
        {
            NpName.Text = title;
            NpNameB.Text = title;
            UpdateNpMarquee();
            UpdateAnMarquee();
        }

        /* ════════ 曲名轮播：分析仪页 / 曲库页 NOW PLAYING 共用一套逻辑 ════════ */
        const double NpMarqueeGap = 48;     /* 原文与副本之间的词间距（也是循环接缝） */
        const double NpMarqueeSpeed = 45;   /* 逻辑像素/秒 */
        string _marqueeText, _marqueeTextA;
        bool _marqueeOn, _marqueeOnA;

        void NpNameClip_SizeChanged(object s, SizeChangedEventArgs e) { UpdateNpMarquee(); }
        void NpNameClipA_SizeChanged(object s, SizeChangedEventArgs e) { UpdateAnMarquee(); }

        void UpdateNpMarquee() { UpdateMarquee(NpNameClip, NpNameB, NpNameBCopy, NpNameShift, ref _marqueeText, ref _marqueeOn); }
        void UpdateAnMarquee() { UpdateMarquee(NpNameClipA, NpName, NpNameCopy, NpNameShiftA, ref _marqueeTextA, ref _marqueeOnA); }

        /// <summary>放得下静止；放不下把「原文 + 副本」首尾相接匀速滚动。
        ///
        /// 行程固定为「文本宽 + 词间距」，与可见宽度无关——这是关键：按「文本宽 − 可见宽」
        /// 算行程时，缩减窗口只要有一次没按新宽度重算（拖动缩放期间 SizeChanged 会被合并、
        /// 重算时宽度又变了），尾部就永远滚不到，表现为「显示不完全」。
        /// 现在缩放只影响判定「是否需要滚」，不影响行程，漏算也不会丢内容。</summary>
        static void UpdateMarquee(Grid clip, SkiaTitle original, SkiaTitle copy, TranslateTransform shift,
                                  ref string textState, ref bool onState)
        {
            if (clip == null || original == null || copy == null || shift == null) return;
            string text = original.Text ?? "";
            if (copy.Text != text) copy.Text = text;   /* 副本与原文始终同文 */
            double avail = clip.ActualWidth;
            if (avail <= 1) return;                    /* 还没布局（页面折叠中）→ SizeChanged 会再来 */

            /* 宽度用 SkiaTitle 自己的度量：文本刚换掉时布局还没跑，ActualWidth 仍是上一条曲名的
               宽度（裁切区的尺寸没变，SizeChanged 也不会再来），拿它算行程会让接缝/判定错位。
               MeasureTextWidth 与 SkiaTitle 位图同源，随时可算。 */
            double textW = SkiaTitle.MeasureTextWidth(text, original.FontSize);
            if (textW <= 1) textW = original.ActualWidth > 1 ? original.ActualWidth : original.DesiredSize.Width;
            bool need = textW > avail + 0.5;
            if (need == onState && text == textState) return;   /* 状态未变：不重启动画 */
            textState = text;
            onState = need;

            shift.BeginAnimation(TranslateTransform.XProperty, null);
            shift.X = 0;
            if (!need)
            {
                copy.Visibility = Visibility.Collapsed;        /* 放得下：隐藏副本，静止 */
                return;
            }

            double dist = textW + NpMarqueeGap;           /* 行程只取决于文本，与可见宽度无关 */
            double secs = Math.Max(2.5, dist / NpMarqueeSpeed);
            Canvas.SetLeft(copy, textW + NpMarqueeGap);   /* 副本接在原文之后 */
            copy.Visibility = Visibility.Visible;          /* 构成无缝循环 */
            var anim = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
            void K(double at, double x) { anim.KeyFrames.Add(new LinearDoubleKeyFrame(x, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(at)))); }
            /* 只保留「开头停顿 + 匀速滚完」两段，然后靠 RepeatBehavior 瞬间回卷：
               滚到 -dist 时副本起点恰好落在 x=0，与 t=0 的原文完全同一帧；
               再补一段线性回到 0（旧实现的 1.45s 帧）只会表现为肉眼可见的倒带。 */
            K(0, 0);                                      /* 开头停 1.4s 让人读标题 */
            K(1.4, 0);
            K(1.4 + secs, -dist);                         /* 滚到副本顶到左缘＝与起点同一帧，直接回卷 */
            shift.BeginAnimation(TranslateTransform.XProperty, anim);
        }

        /* ════════ UI 同步 ════════ */
        void SyncUI()
        {
            var T = Theme.Cur;
            PageA.Background = Brushes.Transparent;
            SetTitleText(_eng.Meta != null ? _eng.Meta.Title : "— NO DISC —");
            NpSub.Text = MetaText();
            bool playing = _eng.IsPlaying;
            BtnPlay.Content = playing ? "❚❚ Pause" : "▶ Play";
            BtnPlayLibrary.Content = playing ? "❚❚" : "▶";

            string planLbl = _eng.Plan != null ? _eng.Plan.Label : "—";
            string excl = _eng.DevSvc.ExclusiveOn ? "EXCL" : "SHARED";
            string devName = _eng.DevSvc.Selected != null ? _eng.DevSvc.Selected.Label : "DEFAULT";
            if (_eng.DevSvc.ExclusiveOn && _eng.Error != null && _eng.Error.StartsWith("EXCLUSIVE FAILED"))
                excl = "EXCL · FALLBACK";
            ChainReadout.Text = "OUT · " + excl + " · " + planLbl + " · DEV " + devName;
            if (_eng.NormOn && _eng.NormSource == "N/A")
                ChainReadout.Text += " · NORM N/A (bitstream)";
            else if (_eng.NormOn && _eng.NormSource != "-")
                ChainReadout.Text += " · NORM " + _eng.NormGainDb.ToString("+0.0;-0.0;0.0")
                    + "dB " + _eng.NormSource;

            BtnExclusive.Content = _eng.DevSvc.ExclusiveOn ? "Exclusive · ON" : "Exclusive · OFF";
            /* 主题字样：显示当前主题；Light=CLIP 琥珀色，Dark=SIG 磷光绿 */
            bool isDark = ReferenceEquals(T, ThemePal.Dark);
            BtnTheme.Content = isDark ? "Dark" : "Light";
            BtnTheme.SetResourceReference(ForegroundProperty, isDark ? "PhosBrush" : "AmberBrush");
            /* 量程 / 归一化 / 刷新上限 / 播放模式 / DSD 模式：统一回写下拉（含快捷键改动的路径） */
            SyncRangeNormFps();

            if (_eng.Error != null) ChainReadout.Text += "  ·  " + _eng.Error;
        }

        void SetPage(string p)
        {
            _page = p;
            PageA.Visibility = p == "analyzer" ? Visibility.Visible : Visibility.Collapsed;
            PageB.Visibility = p == "library" ? Visibility.Visible : Visibility.Collapsed;
            /* SetResourceReference 走动态资源：换肤时随 PhosBrush/MutedBrush 自动更新
               （旧实现 Brush() 一次性快照 → 切主题后页签选中色停留在旧主题） */
            TabAnalyzer.SetResourceReference(ForegroundProperty, p == "analyzer" ? "PhosBrush" : "MutedBrush");
            TabLibrary.SetResourceReference(ForegroundProperty, p == "library" ? "PhosBrush" : "MutedBrush");
            Persist();
        }

        /* ════════ 交互 ════════ */
        void Tab_Click(object s, RoutedEventArgs e) { SetPage(s == TabAnalyzer ? "analyzer" : "library"); }

        void BtnTheme_Click(object s, RoutedEventArgs e)
        {
            Theme.Toggle();
            UpdateThemeBrushes();
            SyncUI();
            SpecView.InvalidateVisual();
            Persist();
        }

        /* ════════ 频谱量程：-60 / -72 / -96 三档（下拉选择；R 键仍可循环） ════════ */
        static readonly double[] DbRanges = { -60, -72, -96 };

        void BtnRange_Click(object s, RoutedEventArgs e)
        {
            int idx = Array.IndexOf(DbRanges, AnalyzerMath.DbFloor);
            ApplyDbFloor(DbRanges[(idx + 1) % DbRanges.Length]);
        }

        void ApplyDbFloor(double db)
        {
            AnalyzerMath.DbFloor = db;
            /* 抬档（-96→-60）时把低于新下限的柱条/峰值立即钳下来，防画到基线以下 */
            float f = (float)AnalyzerMath.DbFloor;
            var d = SpecView.Disp; var pk = SpecView.Peak;
            for (int i = 0; i < d.Length; i++) { if (d[i] < f) d[i] = f; if (pk[i] < f) pk[i] = f; }
            SpecView.InvalidateVisual();
            SyncUI();
            Persist();
        }

        void BtnPlay_Click(object s, RoutedEventArgs e)
        {
            if (_loading) return;
            _eng.Toggle();
            HideDevLost();          /* 重新播放即视为用户已处理设备提示 */
            SyncUI();
        }
        void BtnStop_Click(object s, RoutedEventArgs e)
        {
            if (_loading) return;
            _eng.Stop();
            _eng.Position = 0;
            HideDevLost();
            SyncUI();
        }

        /* ════════ 设备被拔出 ════════
           WASAPI 通知（OnDeviceRemoved / 状态变 Unplugged）从 COM 线程来，这里已经在 UI 线程：
           立刻暂停、重新枚举设备（自动落到剩下的设备，优先 Moonriver），并在频谱右上角提示。 */
        void OnDeviceLost(string id)
        {
            var sel = _eng.DevSvc.Selected;
            string lostLabel = null;
            foreach (var d in _eng.DevSvc.Devices)
                if (!string.IsNullOrEmpty(id) && string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase))
                    lostLabel = d.Label;

            bool isCurrent = sel != null && !string.IsNullOrEmpty(sel.Id)
                          && string.Equals(sel.Id, id, StringComparison.OrdinalIgnoreCase);

            /* 只有"当前正在用的那台"被拔才暂停并提示。
               其它端点（比如切换分辨率时 HDMI 音频掉一下）只刷新列表，不打扰播放，
               也不弹提示条——之前就是这里条件写松了，提示条会一直挂在界面上。 */
            if (!isCurrent) return;

            bool wasPlaying = _eng.IsPlaying;
            if (wasPlaying) _eng.Pause();          /* 真静音，位置保留 → 换回设备按播放续播 */

            _eng.DevSvc.Refresh();
            RefreshDevList();
            SyncUI();

            string msg = (lostLabel ?? "输出设备") + " 已拔出";
            if (wasPlaying) msg += " · 已暂停";
            var now = _eng.DevSvc.Selected;
            if (now != null && !string.IsNullOrEmpty(now.Id)) msg += " · 当前输出 " + now.Label;
            else msg += " · 无可用输出设备";
            ShowDevLost(msg);
        }

        void ShowDevLost(string msg)
        {
            if (DevLostText == null || DevLostBanner == null) return;
            DevLostText.Text = msg;
            DevLostBanner.Visibility = Visibility.Visible;
            /* 10 秒后自动收起：提示条是"一次性通知"，不该长期占着频谱区 */
            _devLostTimer.Stop();
            _devLostTimer.Start();
        }

        void HideDevLost()
        {
            _devLostTimer.Stop();
            if (DevLostBanner != null) DevLostBanner.Visibility = Visibility.Collapsed;
        }

        /* 提示条自动收起用的计时器（10 秒） */
        readonly DispatcherTimer _devLostTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };

        void BtnPrev_Click(object s, RoutedEventArgs e) { Step(-1, false); }
        void BtnNext_Click(object s, RoutedEventArgs e) { Step(1, false); }

        void OnTrackEnded()
        {
            if (!_initDone || _rows.Count == 0) return;
            Step(1, true);   /* 自动推进：PickNext 按播放模式给下一曲（顺序到尾返回 -1 → 停） */
        }

        void Step(int dir, bool auto)
        {
            if (_loading) return;
            int idx = _pl.PickNext(dir, auto);
            if (idx >= 0 && idx < _rows.Count) PlayIndex(idx);
            else { _eng.Stop(); SyncUI(); }
        }

        void PlayIndex(int idx)
        {
            if (idx < 0 || idx >= _rows.Count) return;
            _pl.CurIdx = idx;
            var meta = _rows[idx].Meta;
            string path = FindPath(meta);
            RefreshNowPlaying();
            int gen = ++_loadGen;
            _loading = true;
            NpSub.Text = "LOADING · " + meta.Title + " …";
            /* 解码（尤其 DSD 全量内存解码）严禁在 UI 线程执行——大曲目直接「未响应」 */
            System.Threading.Tasks.Task.Run(() =>
            {
                try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "gsharpminor-crash.log"), DateTime.Now + " [load] begin gen=" + gen + " title=" + meta.Title + Environment.NewLine); } catch { }
                bool ok = false;
                try
                {
                    lock (_engGate) { ok = _eng.LoadFile(path); if (ok) _eng.Play(); }
                }
                catch (Exception ex) { _eng.Error = ex.Message; }
                try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "gsharpminor-crash.log"), DateTime.Now + " [load] end gen=" + gen + " ok=" + ok + Environment.NewLine); } catch { }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (gen == _loadGen) _loading = false;   /* 过期任务不解除忙态 */
                    if (gen != _loadGen) return;             /* 已被更新的加载请求取代 */
                    SyncUI();
                }));
            });
        }

        int _loadGen;
        volatile bool _loading;
        readonly object _engGate = new object();

        string FindPath(TrackMeta m) { return _paths.ContainsKey(m) ? _paths[m] : ""; }
        readonly Dictionary<TrackMeta, string> _paths = new Dictionary<TrackMeta, string>();
        readonly HashSet<string> _pathKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase); /* 规范化路径键：添加去重校验 */

        /// <summary>入库一条曲目并登记路径键；键已存在（重复添加）则拒绝并返回 false。</summary>
        bool AddTrackIfNew(TrackMeta meta, string path)
        {
            string k = AddGuard.Key(path);
            if (k.Length == 0 || !_pathKeys.Add(k)) return false;
            _paths[meta] = path;
            _rows.Add(new TrackRow { Meta = meta, Seq = _seqCounter++, Spec = FormatProbe.SpecLabel(meta.Spec) });
            _pl.Tracks.Add(meta);
            return true;
        }

        void RefreshNowPlaying()
        {
            if (_pl.CurIdx >= 0 && _pl.CurIdx < _rows.Count)
            {
                SetTitleText(_rows[_pl.CurIdx].Title);
                TrackList.SelectedIndex = _pl.CurIdx;
            }
        }

        /* 播放模式：下拉为主（ModeCombo）；这里保留循环入口给快捷键与内部调用 */
        void BtnMode_Click(object s, RoutedEventArgs e)
        {
            _pl.CycleMode();
            SyncUI();               /* SyncUI 会把 ModeCombo 选中项与 ToolTip 一起回写 */
            Persist();
        }

        void BtnExclusive_Click(object s, RoutedEventArgs e)
        {
            if (_loading) return;
            _eng.SetExclusive(!_eng.DevSvc.ExclusiveOn);
            SyncUI();
            Persist();
        }

        /// <summary>DSD 输出模式循环：DoP → Native → PCM（带进度重载当前曲目，由 SetDsdMode 完成）。</summary>
        void BtnDsdOut_Click(object s, RoutedEventArgs e)
        {
            if (_loading) return;
            string next = _eng.DsdMode == "dop" ? "native" : _eng.DsdMode == "native" ? "pcm" : "dop";
            _eng.SetDsdMode(next);
            SyncUI();
            Persist();
        }

        /// <summary>响度归一化开关（即时生效不重载；增益来源 TAG/SCAN/CACHE 显示于 OUT 读数）。</summary>
        void BtnNorm_Click(object s, RoutedEventArgs e)
        {
            _eng.SetNorm(!_eng.NormOn);
            SyncUI();
            Persist();
        }

        void DevCombo_SelectionChanged(object s, SelectionChangedEventArgs e)
        {
            if (DevCombo.SelectedIndex < 0) return;
            var devs = _eng.DevSvc.Devices;
            if (DevCombo.SelectedIndex < devs.Count)
            {
                _eng.DevSvc.Selected = devs[DevCombo.SelectedIndex];
                if (!_loading && _eng.IsLoaded) { _eng.Stop(); _eng.Play(); }
                SyncUI();
            }
        }

        void BtnAdd_Click(object s, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Multiselect = true,
                Filter = "Audio|*.wav;*.flac;*.dsf;*.dff;*.mp3;*.ogg;*.opus;*.aiff;*.aif;*.m4a|All|*.*",
            };
            if (dlg.ShowDialog() != true) return;
            AddFilesAsync(dlg.FileNames);
        }

        void BtnAddFolder_Click(object s, RoutedEventArgs e)
        {
            var dirs = FolderPick.PickFolders(_lastDir);
            if (dirs == null || dirs.Count == 0) return;
            _lastDir = dirs[dirs.Count - 1];   /* 记住最后选中的目录作下次起始位 */
            BtnAdd.Content = "Scanning…";
            AddFilesAsync(dirs);               /* 目录在后台线程递归展开，大文件夹不卡 UI */
        }

        /* ════════ 自绘标题栏：窗口控制 + 拖动/双击最大化 ════════ */

        /* WM_GETMINMAXINFO：透明无边框窗口默认最大化到整个屏幕（盖住任务栏），
           手工把最大化矩形钳到显示器工作区；并按当前显示器工作区写入
           ptMinTrackSize ——handled=true 会跳过 WPF 对 MinWidth/MinHeight 的
           默认处理，此前下限形同虚设（窗口可拖到 585px 宽，页签/排序列/页脚被裁）。 */
        IntPtr WindowMessageHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_GETMINMAXINFO = 0x0024;
            const int WM_DISPLAYCHANGE = 0x007E;
            const int WM_DPICHANGED = 0x02E0;
            const int WM_NCHITTEST = 0x0084;
            if (_traceWindow)
            {
                if (msg == 0x00A1) TraceWindow(hwnd, "nonclient-down hit=" + wParam.ToInt32());
                if (msg == 0x0112) TraceWindow(hwnd, "system-command=0x" + wParam.ToInt64().ToString("X"));
                if (msg == 0x0232) TraceWindow(hwnd, "drag-end");
            }
            if (msg == WM_NCHITTEST)
            {
                RECT bounds;
                if (!GetWindowRect(hwnd, out bounds)) return IntPtr.Zero;
                // 消息和窗口矩形使用同一屏幕坐标系；左/上方的副屏可有负坐标。
                long point = lParam.ToInt64();
                int x = unchecked((short)point), y = unchecked((short)(point >> 16));
                if (x < bounds.left || x >= bounds.right || y < bounds.top || y >= bounds.bottom)
                    return IntPtr.Zero;

                handled = true;
                if (WindowState != WindowState.Normal ||
                    (ResizeMode != ResizeMode.CanResize && ResizeMode != ResizeMode.CanResizeWithGrip))
                    return new IntPtr(HTCLIENT);

                int border = (int)Math.Ceiling(8 * DpiOf(hwnd));
                int hit = ResizeHit(bounds, x, y, border);
                if (_traceWindow && hit != _lastTraceHit)
                {
                    _lastTraceHit = hit;
                    TraceWindow(hwnd, string.Format(CultureInfo.InvariantCulture,
                        "nchit hit={0} mouse=({1},{2}) border={3} edgeL={4} edgeT={5}",
                        hit, x, y, border, x - bounds.left, y - bounds.top));
                }
                return new IntPtr(hit);
            }
            if (msg == WM_DISPLAYCHANGE || msg == WM_DPICHANGED)
            {
                if (_traceWindow) TraceWindow(hwnd,
                    (msg == WM_DPICHANGED ? "WM_DPICHANGED dpi=" + (wParam.ToInt32() & 0xFFFF) : "WM_DISPLAYCHANGE"));
                QueueDisplayUpdate(); // DPI 消息交给 WPF，待其处理建议矩形后再校正。
            }
            else if (msg == WM_GETMINMAXINFO)
            {
                var mmi = (MINMAXINFO)System.Runtime.InteropServices.Marshal.PtrToStructure(
                    lParam, typeof(MINMAXINFO));
                IntPtr mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                if (mon != IntPtr.Zero)
                {
                    var mi = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(MONITORINFO)) };
                    if (GetMonitorInfo(mon, ref mi))
                    {
                        mmi.ptMaxPosition.x = mi.rcWork.left - mi.rcMonitor.left;
                        mmi.ptMaxPosition.y = mi.rcWork.top - mi.rcMonitor.top;
                        mmi.ptMaxSize.x = mi.rcWork.right - mi.rcWork.left;
                        mmi.ptMaxSize.y = mi.rcWork.bottom - mi.rcWork.top;
                        /* 显式填成工作区物理尺寸：最大化矩形 = 工作区（不盖任务栏），
                           同时给拖动/缩放一个明确上限（此前 ptMaxTrackSize 为 0 时，
                           表现为"放大有上限、四方向都拖不动"）。 */
                        mmi.ptMaxTrackSize.x = mi.rcWork.right - mi.rcWork.left;
                        mmi.ptMaxTrackSize.y = mi.rcWork.bottom - mi.rcWork.top;
                        /* 最小拖放尺寸 = 内容下限（DIP）× 当前窗口 DPI（ptMinTrackSize 是物理像素） */
                        double dpi = DpiOf(hwnd);
                        double minW, minH;
                        ComputeMinSize((mi.rcWork.right - mi.rcWork.left) / dpi,
                                       (mi.rcWork.bottom - mi.rcWork.top) / dpi, out minW, out minH);
                        mmi.ptMinTrackSize.x = (int)Math.Round(minW * dpi);
                        mmi.ptMinTrackSize.y = (int)Math.Round(minH * dpi);
                        if (_traceWindow) TraceWindow(hwnd, string.Format(CultureInfo.InvariantCulture,
                            "GETMINMAXINFO min={0}x{1} maxTrack_set={2}x{3}",
                            mmi.ptMinTrackSize.x, mmi.ptMinTrackSize.y,
                            mmi.ptMaxTrackSize.x, mmi.ptMaxTrackSize.y));
                        System.Runtime.InteropServices.Marshal.StructureToPtr(mmi, lParam, true);
                        /* 关键：从钩子里返回 handled=true 会跳过 DefWindowProc，user32 对窗口
                           DPI 感知 max-tracking 状态的刷新也就不会发生——它会停留在启动时的
                           DPI（如 1940x1100 设备像素 @96dpi）；之后分辨率/DPI 切换，WPF 布局
                           仍被裁到旧值（外框变大、内容只占左上角、其余透明）。这里保留
                           handled=false，让 DefWindowProc 照常参与派发以刷新跟踪状态；上面刚
                           写入的值仍被保留（已本地验证：最大化仍精确填充工作区 3840x2064）。 */
                        handled = false;
                    }
                }
            }
            return IntPtr.Zero;
        }

        const int HTCLIENT = 1, HTLEFT = 10, HTRIGHT = 11, HTTOP = 12,
                  HTTOPLEFT = 13, HTTOPRIGHT = 14, HTBOTTOM = 15,
                  HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;

        static int ResizeHit(RECT bounds, int x, int y, int border)
        {
            bool left = x < bounds.left + border;
            bool right = x >= bounds.right - border;
            if (y < bounds.top + border)
            {
                if (left) return HTTOPLEFT;
                if (right) return HTTOPRIGHT;
                return HTTOP;
            }
            if (y >= bounds.bottom - border)
            {
                if (left) return HTBOTTOMLEFT;
                if (right) return HTBOTTOMRIGHT;
                return HTBOTTOM;
            }
            if (left) return HTLEFT;
            if (right) return HTRIGHT;
            return HTCLIENT; // 标题栏内部和按钮仍走原来的 WPF 输入处理。
        }

        // DIP 已包含系统缩放。更大的像素工作区不应抬高用户可拖动的下限。
        internal static void ComputeMinSize(double workW, double workH, out double w, out double h)
        {
            w = Math.Min(900, Math.Max(1, workW - 16));
            h = Math.Min(620, Math.Max(1, workH - 16));
        }

        double DpiOf(IntPtr hwnd)
        {
            try
            {
                uint d = GetDpiForWindow(hwnd);
                if (d > 0) return d / 96.0;
            }
            catch { }
            return 1.0;
        }

        bool _displayUpdateQueued;
        bool _fitOnRestore;
        bool _restoreDragging;      /* 最大化→窗口化的那次拖动进行中：期间不做显示器校正，免得拖到一半被摆位 */
        bool _dragArmed;            /* 最大化时在标题栏按下了、还没拖过阈值 */
        bool _grabValid;            /* _dragArmAt 里存着本次按下的抓握点 */
        POINTAPI _dragArmAt;
        readonly bool _traceWindow = Environment.GetCommandLineArgs().Contains("--window-trace");
        readonly bool _opaqueMode = Array.IndexOf(Environment.GetCommandLineArgs(), "--opaque") >= 0;

        /* --perf：每秒把帧率与频谱各段耗时写进 %TEMP%\GSharpMinor-perf.log（平时零开销） */
        readonly bool _perfOn = Array.IndexOf(Environment.GetCommandLineArgs(), "--perf") >= 0;
        DateTime _perfLast;
        int _perfTicks;

        /* ════════ 进程优先级 ════════
           实时音频与每帧合成对调度延迟敏感。默认 Normal 时，机器一忙（特别是 2~4 核低端机
           被别的进程占满）UI 线程会被成片抢走：实测 2 核饱和下掉到 76~89fps、UI 单帧卡 10ms；
           提到 AboveNormal 后同样负载跑满 118~120fps、UI 峰值 0.12ms。
           不用 High：收益一样却更容易饿死系统任务。--priority=normal|above|high 可覆盖。 */
        /* 文本排版模式随 DPI 走：
             · 100% / 125%：Display —— GDI 兼容度量 + 笔画吸附整像素，小字最锐；
             · 150% 以上（4K@150%/200%）：Ideal —— Display 的吸附在高 DPI 下会让竖笔画
               忽粗忽细（1px vs 2px 交替），看着像锯齿；Ideal 按连续坐标排布，笔画宽度均匀，
               配合 ClearType 在 21px+ 的字上明显更干净。
           --textmode=display|ideal 可强制覆盖（用于现场对比）。 */
        void ApplyTextMode()
        {
            var mode = TextFormattingMode.Display;
            try
            {
                double scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
                if (scale >= 1.5) mode = TextFormattingMode.Ideal;
            }
            catch { }
            foreach (var a in Environment.GetCommandLineArgs())
            {
                if (a == "--textmode=display") mode = TextFormattingMode.Display;
                else if (a == "--textmode=ideal") mode = TextFormattingMode.Ideal;
            }
            TextOptions.SetTextFormattingMode(this, mode);
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            ApplyTextMode();       /* 拖到另一块不同缩放的显示器时重新选模式 */
        }

        void ApplyProcessPriority()
        {
            var pc = System.Diagnostics.ProcessPriorityClass.AboveNormal;
            foreach (var a in Environment.GetCommandLineArgs())
            {
                if (a == "--priority=normal") pc = System.Diagnostics.ProcessPriorityClass.Normal;
                else if (a == "--priority=above") pc = System.Diagnostics.ProcessPriorityClass.AboveNormal;
                else if (a == "--priority=high") pc = System.Diagnostics.ProcessPriorityClass.High;
            }
            try { System.Diagnostics.Process.GetCurrentProcess().PriorityClass = pc; } catch { }
        }

        static string BrushHex(Brush b)
        {
            var sb = b as SolidColorBrush;
            if (sb == null) return "-";
            return "#" + sb.Color.R.ToString("X2") + sb.Color.G.ToString("X2") + sb.Color.B.ToString("X2");
        }

        void PerfTick()
        {            SpectrumControl.Perf.UiTicks++;
            _perfTicks++;
            var nowT = DateTime.UtcNow;
            if (_perfLast == default(DateTime)) { _perfLast = nowT; return; }
            double sec = (nowT - _perfLast).TotalSeconds;
            if (sec < 1.0) return;
            int fps = (int)Math.Round(_perfTicks / sec);
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "GSharpMinor-perf.log"),
                    SpectrumControl.Perf.Flush(fps)
                    + " page=" + _page + " A=" + (PageA != null ? PageA.Visibility.ToString() : "-")
                    + " B=" + (PageB != null ? PageB.Visibility.ToString() : "-")
                    + " theme=" + Theme.Cur.Name
                    + " led=" + BrushHex(LedSignal != null ? LedSignal.Fill : null)
                    + Environment.NewLine);
            }
            catch { }
            _perfLast = nowT;
            _perfTicks = 0;
        }
        int _lastTraceHit = int.MinValue;   /* 诊断：hit 值变化才记，避免刷屏 */

        void TraceWindow(IntPtr hwnd, string reason)
        {
            try
            {
                RECT r;
                var mi = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(MONITORINFO)) };
                if (!GetWindowRect(hwnd, out r) ||
                    !GetMonitorInfo(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), ref mi)) return;
                double dpi = DpiOf(hwnd);
                /* 关键诊断：Win32 物理矩形 vs WPF 的 DIP 属性（含 DPI 换算后的期望物理值）。
                   若两者对不上，正是"边缘命中被误判/拖边缘变成拖窗口"的根因。 */
                string line = string.Format(CultureInfo.InvariantCulture,
                    "{0:HH:mm:ss.fff} {1} screen={2}x{3} scale={4} phys=({5},{6},{7},{8}) wpfDIP=({9:F1},{10:F1},{11:F1},{12:F1}) expectPhys={13:F0}x{14:F0} state={15}",
                    DateTime.Now, reason, mi.rcMonitor.right - mi.rcMonitor.left,
                    mi.rcMonitor.bottom - mi.rcMonitor.top, dpi,
                    r.left, r.top, r.right, r.bottom,
                    Left, Top, Width, Height, Width * dpi, Height * dpi, WindowState);
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "GSharpMinor-window-trace.log"),
                    line + Environment.NewLine);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        void QueueDisplayUpdate()
        {
            if (_displayUpdateQueued) return;
            _displayUpdateQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                _displayUpdateQueued = false;
                ApplyDisplayBounds();
            }));
        }

        void ApplyDisplayBounds()
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            if (_restoreDragging) return;   /* 还原拖动循环里不要改窗口矩形 */
            if (_traceWindow) TraceWindow(hwnd, "display-layout");
            if (WindowState == WindowState.Minimized)
            {
                _fitOnRestore = true;
                return;
            }

            var mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(MONITORINFO)) };
            if (mon == IntPtr.Zero || !GetMonitorInfo(mon, ref mi)) return;
            var area = mi.rcWork;
            int width = area.right - area.left, height = area.bottom - area.top;
            if (width <= 0 || height <= 0) return;
            double dpi = DpiOf(hwnd);
            double minW, minH;
            ComputeMinSize(width / dpi, height / dpi, out minW, out minH);
            MinWidth = minW;
            MinHeight = minH;

            RECT current;
            if (!GetWindowRect(hwnd, out current)) return;
            var target = area;
            _fitOnRestore = WindowState == WindowState.Maximized;
            if (!_fitOnRestore)
                target = FitNormalBounds(current, area, (int)Math.Round(minW * dpi), (int)Math.Round(minH * dpi));

            if (_traceWindow) TraceWindow(hwnd, string.Format(CultureInfo.InvariantCulture,
                "refit target=({0},{1},{2},{3}) wpfMin={4:F0}x{5:F0}",
                target.left, target.top, target.right, target.bottom, minW, minH));
            if (current.left != target.left || current.top != target.top ||
                current.right != target.right || current.bottom != target.bottom)
                SetWindowPos(hwnd, IntPtr.Zero, target.left, target.top,
                    target.right - target.left, target.bottom - target.top, SWP_NOACTIVATE | SWP_NOZORDER);
        }

        // 全程使用屏幕物理像素，支持位于主屏左侧或上方的显示器。
        static RECT FitNormalBounds(RECT current, RECT area, int minWidth, int minHeight)
        {
            int width = Math.Min(area.right - area.left, Math.Max(minWidth, current.right - current.left));
            int height = Math.Min(area.bottom - area.top, Math.Max(minHeight, current.bottom - current.top));
            int left = Math.Max(area.left, Math.Min(current.left, area.right - width));
            int top = Math.Max(area.top, Math.Min(current.top, area.bottom - height));
            return new RECT { left = left, top = top, right = left + width, bottom = top + height };
        }

        const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct POINTAPI { public int x, y; }
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct MINMAXINFO
        {
            public POINTAPI ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize;
        }
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct RECT { public int left, top, right, bottom; }
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor, rcWork;
            public int dwFlags;
        }
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool GetCursorPos(out POINTAPI pt);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern IntPtr MonitorFromPoint(POINTAPI pt, uint flags);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool GetMonitorInfo(IntPtr hmon, ref MONITORINFO mi);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern uint GetDpiForWindow(IntPtr hwnd);
        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);
        const uint MONITOR_DEFAULTTONEAREST = 2;

        void BtnMinimize_Click(object s, RoutedEventArgs e) { WindowState = WindowState.Minimized; }
        void BtnClose_Click(object s, RoutedEventArgs e) { Close(); }
        void BtnMaximize_Click(object s, RoutedEventArgs e) { ToggleMaximize(); }

        void ToggleMaximize()
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        void Win_StateChanged(object s, EventArgs e)
        {
            if (_fitOnRestore && WindowState != WindowState.Minimized) QueueDisplayUpdate();
            if (BtnMaximize == null) return;
            bool max = WindowState == WindowState.Maximized;
            /* 最大化/还原图标是两条矢量 Path，用可见性切换（不再换字符，避免大小不一致） */
            if (MaxGlyph != null) MaxGlyph.Visibility = max ? Visibility.Collapsed : Visibility.Visible;
            if (RestoreGlyph != null) RestoreGlyph.Visibility = max ? Visibility.Visible : Visibility.Collapsed;
            BtnMaximize.ToolTip = max ? "还原" : "最大化";
            /* 外轮廓由 DWM 画（不透明窗口），这里不再改自绘圆角 */

        }

        /* 沿逻辑树/可视树往上找父级。点中 TextBlock 里的 <Run> 时 OriginalSource 是
           ContentElement（Run），不是 Visual —— 直接喂给 VisualTreeHelper.GetParent 会抛
           "不是 Visual 或 Visual3D"。这里按类型分流，两种都能走。 */
        static DependencyObject ParentOf(DependencyObject d)
        {
            if (d == null) return null;
            if (d is System.Windows.Media.Visual || d is System.Windows.Media.Media3D.Visual3D)
                return VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d);
            return LogicalTreeHelper.GetParent(d);
        }

        void TitleBar_MouseLeftButtonDown(object s, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            /* 页签/主题/窗口按钮自身处理点击，不能被标题栏拖动截获 */
            var d = e.OriginalSource as DependencyObject;
            while (d != null && d != TitleBar)
            {
                if (d is ButtonBase) return;
                d = ParentOf(d);
            }
            e.Handled = true;
            if (e.ClickCount == 2) { ToggleMaximize(); return; }
            if (WindowState == WindowState.Maximized)
            {
                /* 最大化时先只"备好"：等鼠标真的拖过系统阈值再还原。
                   直接还原会让"点一下标题栏"也把窗口打回窗口化，和原生手感不符。 */
                if (!GetCursorPos(out _dragArmAt)) { ToggleMaximize(); return; }
                _grabValid = true;
                _dragArmed = true;
                Mouse.Capture(TitleBar, CaptureMode.SubTree);   /* 拖出标题带也要收到 MouseMove */
                return;
            }
            if (WindowState != WindowState.Normal) return;
            if (_traceWindow) TraceWindow(new System.Windows.Interop.WindowInteropHelper(this).Handle, "title-drag");
            try { DragMove(); } catch (InvalidOperationException) { }
        }

        /* 备好状态下的移动：拖过系统阈值（默认 4px）才算真的拖动 → 还原并接着拖 */
        void TitleBar_MouseMove(object s, MouseEventArgs e)
        {
            if (!_dragArmed) return;
            if (e.LeftButton != MouseButtonState.Pressed) { EndDragArm(); return; }
            POINTAPI cur;
            if (!GetCursorPos(out cur)) { EndDragArm(); return; }
            double dpi = DpiOf(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            int thX = (int)Math.Round(SystemParameters.MinimumHorizontalDragDistance * dpi);
            int thY = (int)Math.Round(SystemParameters.MinimumVerticalDragDistance * dpi);
            if (Math.Abs(cur.x - _dragArmAt.x) < thX && Math.Abs(cur.y - _dragArmAt.y) < thY) return;
            EndDragArm();
            e.Handled = true;
            BeginRestoreDrag();
        }

        void TitleBar_MouseLeftButtonUp(object s, MouseButtonEventArgs e)
        {
            if (!_dragArmed) return;
            EndDragArm();           /* 只点不拖：保持最大化 */
            e.Handled = true;
        }

        void EndDragArm()
        {
            _dragArmed = false;
            if (Mouse.Captured == TitleBar) Mouse.Capture(null);
        }

        /* 最大化时按住标题栏往下拖 → 先还原成窗口化，再接着拖（Windows 标题栏的原生行为）。
           原生实现藏在 DefWindowProc 的 caption 拖动里；我们的标题栏是 WPF 元素，
           WM_NCHITTEST 又整窗返回 HTCLIENT（最大化时连缩放边框都不给），系统拿不到这个手势，
           所以只能自己还原并接管后续拖动。

           还原位置不是简单地"回到最大化前的左上角"：按光标在最大化窗口里的横向比例
           映射到还原后的宽度上，纵向让光标仍落在标题带里 —— 手感和系统 caption 拖动一致，
           光标不会突然跑到窗口中间或窗口外。 */
        void BeginRestoreDrag()
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            RECT maxRect, area;
            POINTAPI cur;
            var rb = RestoreBounds;                 /* 最大化前的窗口矩形（DIP） */
            if (hwnd == IntPtr.Zero || !GetCursorPos(out cur) || !GetWindowRect(hwnd, out maxRect))
            {
                ToggleMaximize();                   /* 拿不到几何信息就退化成普通还原 */
                return;
            }

            double dpi = DpiOf(hwnd);
            double maxW = Math.Max(1, maxRect.right - maxRect.left);
            /* 抓握点用「按下时」的位置：拖动阈值内光标已经走了几像素，
               用当前点会让抓握点跟着漂移，松手后光标不再落在原来的标题带高度上。 */
            int grabX = _grabValid ? _dragArmAt.x : cur.x;
            int grabYpx = _grabValid ? _dragArmAt.y : cur.y;
            double fracX = Math.Min(1.0, Math.Max(0.0, (grabX - maxRect.left) / maxW));
            /* 光标在标题带里的高度（物理像素）：还原后标题带仍在光标下，最多 24 DIP */
            double grabY = Math.Min(24 * dpi, Math.Max(0, grabYpx - maxRect.top));

            double normW = (rb.Width > 0 ? rb.Width : Width) * dpi;
            double normH = (rb.Height > 0 ? rb.Height : Height) * dpi;
            double left = cur.x - fracX * normW;
            double top = cur.y - grabY;

            /* 钳到光标所在显示器的工作区：还原后的窗口不能一半在屏幕外 */
            IntPtr mon = MonitorFromPoint(cur, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf(typeof(MONITORINFO)) };
            if (mon != IntPtr.Zero && GetMonitorInfo(mon, ref mi))
            {
                area = mi.rcWork;
                normW = Math.Min(normW, Math.Max(1, area.right - area.left));
                normH = Math.Min(normH, Math.Max(1, area.bottom - area.top));
                left = Math.Max(area.left, Math.Min(left, area.right - normW));
                top = Math.Max(area.top, Math.Min(top, area.bottom - normH));
            }

            _restoreDragging = true;
            /* 状态切换后 WPF 会把窗口摆回还原矩形（有时延后一拍），所以不在本帧直接改位置：
               用 Send 优先级排队——它比 QueueDisplayUpdate 的 Loaded 优先级更早执行，
               等还原矩形落定后再摆位，最后进拖动循环，窗口才不会先跳一下。
               _restoreDragging 这一帧全程为真，ApplyDisplayBounds 会跳过，免得拖动中途被摆位。 */
            WindowState = WindowState.Normal;
            double dLeft = left / dpi, dTop = top / dpi;
            double dW = normW / dpi, dH = normH / dpi;
            Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
            {
                try
                {
                    Left = dLeft;
                    Top = dTop;
                    Width = dW;
                    Height = dH;
                    UpdateLayout();
                    if (_traceWindow)
                        TraceWindow(new System.Windows.Interop.WindowInteropHelper(this).Handle,
                            string.Format(CultureInfo.InvariantCulture,
                                "restore-drag place=({0:F0},{1:F0}) {2:F0}x{3:F0} state={4} cur=({5},{6}) fracX={7:F3}",
                                dLeft, dTop, dW, dH, WindowState, cur.x, cur.y, fracX));
                    try { DragMove(); } catch (InvalidOperationException) { }
                }
                catch (Exception ex) { TraceWindow(new System.Windows.Interop.WindowInteropHelper(this).Handle, "restore-drag failed: " + ex.Message); }
                finally { _restoreDragging = false; }
            }));
        }

        /* 拖放：文件与文件夹皆可（文件夹递归扫音频） */
        void Win_DragOver(object s, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        void Win_Drop(object s, DragEventArgs e)
        {
            var paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths == null || paths.Length == 0) return;
            AddFilesAsync(paths);   /* 文件与文件夹皆可（目录后台递归展开） */
        }

        static readonly HashSet<string> AudioExt = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".wav", ".flac", ".dsf", ".dff", ".mp3", ".ogg", ".opus", ".aiff", ".aif", ".m4a" };

        void ScanAudioDir(string dir, List<string> acc)
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir))
                    if (AudioExt.Contains(Path.GetExtension(f))) acc.Add(f);
                foreach (var sub in Directory.EnumerateDirectories(dir))
                    ScanAudioDir(sub, acc);
            }
            catch { }   /* 无权限/网络盘子目录跳过，不整批失败 */
        }

        /* ════════ 排序：歌名/专辑 × 正倒序（A-Z / Z-A 四档分开）+ 导入序还原 ════════ */
        void SortCombo_SelectionChanged(object s, SelectionChangedEventArgs e)
        {
            if (SortCombo == null) return;
            _sortMode = Math.Max(0, SortCombo.SelectedIndex);
            if (!_initDone) return;
            ApplySort(_sortMode);
            SaveTracks();
        }

        void ApplySort(int mode)
        {
            if (_rows.Count < 2) return;
            var cur = (_pl.CurIdx >= 0 && _pl.CurIdx < _rows.Count) ? _rows[_pl.CurIdx] : null;
            var indexed = _rows.Select((r, i) => new { r, i }).ToList();
            List<TrackRow> ordered;
            switch (mode)
            {
                case 1:  /* 歌名 A-Z */
                    ordered = indexed.OrderBy(x => x.r.Title ?? "", StringComparer.CurrentCultureIgnoreCase)
                                     .ThenBy(x => x.i).Select(x => x.r).ToList(); break;
                case 2:  /* 歌名 Z-A */
                    ordered = indexed.OrderByDescending(x => x.r.Title ?? "", StringComparer.CurrentCultureIgnoreCase)
                                     .ThenBy(x => x.i).Select(x => x.r).ToList(); break;
                case 3:  /* 专辑 A-Z：专辑升序；专辑内按曲目序号 1→N（无序号排专辑尾） */
                    ordered = indexed.OrderBy(x => x.r.Album ?? "", StringComparer.CurrentCultureIgnoreCase)
                                     .ThenBy(x => x.r.Meta.TrackNo > 0 ? 0 : 1)
                                     .ThenBy(x => x.r.Meta.TrackNo)
                                     .ThenBy(x => x.i).Select(x => x.r).ToList(); break;
                case 4:  /* 专辑 Z-A：专辑降序；专辑内按曲目序号 N→1（无序号仍排专辑尾） */
                    ordered = indexed.OrderByDescending(x => x.r.Album ?? "", StringComparer.CurrentCultureIgnoreCase)
                                     .ThenBy(x => x.r.Meta.TrackNo > 0 ? 0 : 1)
                                     .ThenByDescending(x => x.r.Meta.TrackNo)
                                     .ThenBy(x => x.i).Select(x => x.r).ToList(); break;
                default: /* 导入序 */
                    ordered = indexed.OrderBy(x => x.r.Seq).ThenBy(x => x.i).Select(x => x.r).ToList(); break;
            }
            for (int i = 0; i < ordered.Count; i++)
            {
                int j = _rows.IndexOf(ordered[i]);
                if (j != i) _rows.Move(j, i);
            }
            /* _pl.Tracks 与 _rows 同行同步重排（PickNext 按同一索引空间推进） */
            var tracks = _pl.Tracks;
            for (int i = 0; i < ordered.Count; i++) tracks[i] = ordered[i].Meta;
            if (cur != null) _pl.CurIdx = _rows.IndexOf(cur);
            _pl.InvalidateShuffle();
            TrackList.SelectedIndex = _pl.CurIdx;
        }

        /* ════════ 曲库记忆：重启免重新导入（%APPDATA% settings.txt 的 tracks 键，| 分隔） ════════ */
        void SaveTracks()
        {
            if (Settings.NoSave) return;
            var parts = new List<string>();
            foreach (var r in _rows)
            {
                string p = FindPath(r.Meta);
                if (!string.IsNullOrEmpty(p)) parts.Add(p);
            }
            Settings.Set("tracks", string.Join("|", parts));
            Settings.Set("sort", _sortMode.ToString());
            Settings.Save();
        }

        void RestoreTracks()
        {
            string blob = Settings.Get("tracks", "");
            if (string.IsNullOrEmpty(blob)) return;
            var files = new List<string>();
            foreach (var p in blob.Split('|'))
                if (p.Length > 0 && File.Exists(p)) files.Add(p);   /* 已删除/移走的文件静默跳过 */
            if (files.Count == 0) return;
            _restorePending = true;
            AddFilesAsync(files);
        }

        /// <summary>批量添加：files 可混文件与文件夹（目录在后台递归展开，大文件夹不卡 UI）。
        /// 标签读取在线程池；入库前做去重校验（AddGuard）：与曲库已有/批内重复的路径直接跳过。</summary>
        void AddFilesAsync(IList<string> inputs, Action afterDone = null)
        {
            if (inputs == null || inputs.Count == 0) return;
            BtnAdd.IsEnabled = false;
            BtnAdd.Content = "Reading…";
            var existing = new List<string>(_pathKeys);   /* 路径键快照供后台过滤（UI 线程外不碰 _pathKeys） */
            System.Threading.Tasks.Task.Run(() =>
            {
                var files = new List<string>();
                foreach (var p in inputs)
                {
                    try
                    {
                        if (Directory.Exists(p)) ScanAudioDir(p, files);
                        else if (File.Exists(p)) files.Add(p);
                    }
                    catch { }
                }
                int skipExist, skipDup;
                var fresh = AddGuard.FilterNew(files, existing, out skipExist, out skipDup);
                var pairs = new List<KeyValuePair<TrackMeta, string>>();
                foreach (var f in fresh)
                {
                    try
                    {
                        var meta = TagReader.Read(f);
                        if (meta.Spec != null) pairs.Add(new KeyValuePair<TrackMeta, string>(meta, f));
                    }
                    catch { }
                }
                int notAudio = fresh.Count - pairs.Count;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    int added = 0, skipped = skipExist + skipDup;
                    var addedPairs = new List<KeyValuePair<TrackMeta, string>>();
                    foreach (var kv in pairs)
                        if (AddTrackIfNew(kv.Key, kv.Value)) { added++; addedPairs.Add(kv); }
                        else skipped++;                      /* 并发兜底：本批内路径键已登记 */
                    TrackList.ItemsSource = _rows;
                    if (files.Count == 0)
                        PlStats.Text = "NO AUDIO IN FOLDER";
                    else if (_restorePending)
                        PlStats.Text = _rows.Count + " TRACKS";   /* 曲库恢复：静默恢复，不刷添加统计 */
                    else
                    {
                        string msg = _rows.Count + " TRACKS";
                        if (added > 0) msg += " · +" + added + " ADDED";
                        if (skipped > 0) msg += " · " + skipped + " SKIPPED";
                        if (notAudio > 0) msg += " · " + notAudio + " NOT AUDIO";
                        PlStats.Text = msg;
                    }
                    try
                    {
                        File.AppendAllText(Path.Combine(Path.GetTempPath(), "gsharpminor-crash.log"),
                            DateTime.Now + " [add] inputs=" + inputs.Count + " files=" + files.Count
                            + " fresh=" + fresh.Count + " +" + added + " added, " + skipped + " skipped ("
                            + skipExist + " exist + " + skipDup + " batch), " + notAudio + " not-audio, total=" + _rows.Count
                            + Environment.NewLine);
                    }
                    catch { }
                    _pl.InvalidateShuffle();
                    ApplySort(_sortMode);   /* 新增后按当前档位重排（导入序档按 Seq 稳定） */
                    /* 响度缓存预热：无 RG 标签的曲目排队后台扫描（串行，播前大概率已就绪） */
                    foreach (var kv in addedPairs)
                        if (float.IsNaN(kv.Key.RgGainDb))
                            LoudnessScanner.Request(kv.Value);
                    _restorePending = false;
                    SaveTracks();
                    BtnAdd.IsEnabled = true;
                    BtnAdd.Content = "+ Add Files";
                    if (afterDone != null) afterDone();
                }));
            });
        }

        void TrackList_MouseDoubleClick(object s, MouseButtonEventArgs e)
        {
            /* 按点击的行内容解析索引（不信任 SelectedIndex：视图错位时会播错曲目） */
            var row = ItemsControl.ContainerFromElement(TrackList, e.OriginalSource as DependencyObject) as DataGridRow;
            var tr = row != null ? row.Item as TrackRow : null;
            int idx = tr != null ? _rows.IndexOf(tr) : TrackList.SelectedIndex;
            if (idx >= 0) PlayIndex(idx);
        }

        /* ════════ 移出曲库（只动列表，不碰磁盘文件） ════════ */

        void TrackList_SelectionChanged(object s, SelectionChangedEventArgs e)
        {
            if (BtnRemove != null) BtnRemove.IsEnabled = TrackList.SelectedItems.Count > 0;
        }

        /* 必须挂在隧道阶段（PreviewKeyDown）而不是 KeyDown：
           DataGrid 的类处理器（OnKeyDown）自己认领 Delete 想删行，类处理器先于实例处理器执行，
           挂 KeyDown 根本收不到（实测：窗口日志里有 [key] Delete，但删除没发生）。
           隧道阶段从窗口往下走，先到 DataGrid 再到单元格，这里拦掉才是最早的时机。 */
        void TrackList_PreviewKeyDown(object s, KeyEventArgs e)
        {
            if (e.Key != Key.Delete) return;
            if (TrackList.SelectedItems.Count == 0) return;
            RemoveSelected_Click(s, null);
            e.Handled = true;
        }

        /* 右键点在未选中的行上：先把它变成唯一选中。
           DataGrid 默认不会因为右键点击改变选区，否则菜单会作用在别的行上——删错曲目。 */
        void TrackList_PreviewMouseRightButtonDown(object s, MouseButtonEventArgs e)
        {
            var row = ItemsControl.ContainerFromElement(TrackList, e.OriginalSource as DependencyObject) as DataGridRow;
            if (row == null || row.IsSelected) return;
            TrackList.SelectedItems.Clear();
            row.IsSelected = true;
        }

        void RemoveSelected_Click(object s, RoutedEventArgs e)
        {
            if (TrackList.SelectedItems.Count == 0) return;
            RemoveTracks(TrackList.SelectedItems.Cast<TrackRow>().ToList());
        }

        /// <summary>把选中曲目移出曲库。
        ///
        /// _rows 与 _pl.Tracks 是同一索引空间的两份列表（PickNext 按索引推进），
        /// 删一条必须两边同位置删，否则之后每次切歌都会落到别的曲目上。
        /// 索引与 CurIdx 的联动交给 PlaylistEngine.RemoveAt（有回归测试），
        /// _paths/_pathKeys 也要一并清掉，否则同一文件再也加不回来（被当成"已存在"）。
        /// 按索引倒序删，避免前面的下标失效。</summary>
        void RemoveTracks(List<TrackRow> victims)
        {
            if (victims == null || victims.Count == 0) return;

            foreach (var r in victims.OrderByDescending(x => _rows.IndexOf(x)).ToList())
            {
                int i = _rows.IndexOf(r);
                if (i < 0) continue;
                string path = FindPath(r.Meta);          /* 先从登记表取路径，删完就取不到了 */
                _rows.RemoveAt(i);
                _pl.RemoveAt(i);
                _paths.Remove(r.Meta);
                string k = AddGuard.Key(path);
                if (k.Length > 0) _pathKeys.Remove(k);
            }

            TrackList.SelectedItems.Clear();
            RefreshNowPlaying();      /* CurIdx<0（当前曲目被移出）时内部不会改标题 */
            UpdatePlStats();
            SaveTracks();
        }

        void UpdatePlStats()
        {
            if (PlStats != null) PlStats.Text = _rows.Count + " TRACKS";
        }

        /* 滚轮整行吸附：拖动走像素滚动（连续），滚轮手动换算成整行步进并吸附到
           行边界——用户要的组合行为（滚轮吸附/拖动连续）。每格 = WheelScrollLines 行。
           Windows 方向：Delta>0（向上滚）→ 偏移减小（看前面的内容）。 */
        void TrackList_PreviewMouseWheel(object s, MouseWheelEventArgs e)
        {
            var sv = TrackListScroll();
            if (sv == null) return;
            int rows = (int)Math.Round(e.Delta / 120.0 * SystemParameters.WheelScrollLines);
            if (rows == 0) return;
            double rowH = TrackList.RowHeight > 0 ? TrackList.RowHeight : 36;
            double max = sv.ScrollableHeight;
            double target = (Math.Round(sv.VerticalOffset / rowH) - rows) * rowH;
            if (target < 0) target = 0;
            if (target > max) target = max;
            sv.ScrollToVerticalOffset(target);
            e.Handled = true;
        }

        ScrollViewer TrackListScroll()
        {
            if (_listSv != null) return _listSv;
            DependencyObject d = TrackList;
            while (d != null)
            {
                d = VisualTreeHelper.GetChild(d, 0);
                if (d is ScrollViewer sv) { _listSv = sv; break; }
            }
            return _listSv;
        }
        ScrollViewer _listSv;

        /* 进度条拖动：MouseDown 捕获鼠标（拖出轨道/窗口仍收得到 MouseUp，防 seek 丢失 +
           _scrubbing 粘住）；松手时按最终位置 seek；捕获被外部夺走则只解除拖动态不 seek。 */
        void Scrub_MouseLeftButtonDown(object s, MouseButtonEventArgs e)
        {
            if (!_eng.IsLoaded) return;
            _scrubbing = true;
            ScrubTrack.CaptureMouse();
            ScrubVisual(e.GetPosition(ScrubTrack).X);
        }

        void Scrub_MouseLeftButtonUp(object s, MouseButtonEventArgs e)
        {
            ScrubTrack.ReleaseMouseCapture();
            if (!_eng.IsLoaded) { _scrubbing = false; return; }
            var p = e.GetPosition(ScrubTrack);
            double ratio = Math.Max(0, Math.Min(1, p.X / ScrubTrack.ActualWidth));
            _eng.Position = ratio * _eng.Length;
            _scrubbing = false;
        }

        void Scrub_LostMouseCapture(object s, MouseEventArgs e)
        {
            _scrubbing = false;   /* Alt-Tab 等外部夺捕获：进度头恢复跟随实际位置 */
        }

        void Scrub_MouseMove(object s, MouseEventArgs e)
        {
            if (_scrubbing && _eng.IsLoaded) ScrubVisual(e.GetPosition(ScrubTrack).X);
        }

        void ScrubVisual(double x)
        {
            double w = ScrubTrack.ActualWidth;
            if (w <= 0) return;
            double ratio = Math.Max(0, Math.Min(1, x / w));
            ScrubHead.X1 = ScrubHead.X2 = ratio * w;
            ScrubFill.Width = ratio * w;
            if (_eng.IsLoaded) TimeNow.Text = Fmt(ratio * _eng.Length);
        }

        /* ════════ 音量（顶栏三角 + dB 读数） ════════
           传输台里的横条滑杆已移除：窗口拉宽后它只会无谓地拉长。
           三角形高度表示音量大小（3~14px），右侧给当前 dB（20·log10）； */
        double _vol = 80;
        bool _syncingVol;

        void ApplyVolumeUi()
        {
            if (VolDb == null) return;
            double v = Math.Max(0, Math.Min(100, _vol));
            /* 数字单独进固定宽度框（"dB" 是常驻标签，不参与排版）：
               "0.0" 到 "-26.0" 都放得下，总宽恒定，不会出现"B 被裁一半" */
            VolDb.Text = v <= 0.05
                ? "-∞"
                : (20.0 * Math.Log10(v / 100.0)).ToString("0.0", CultureInfo.InvariantCulture);
            if (VolPopSlider != null && Math.Abs(VolPopSlider.Value - v) > 0.01)
            {
                _syncingVol = true;
                VolPopSlider.Value = v;
                _syncingVol = false;
            }
            if (VolPopValue != null) VolPopValue.Text = ((int)Math.Round(v)) + "%";
            if (VolHost != null)
                VolHost.ToolTip = "音量 " + ((int)Math.Round(v)) + "%（点读数打开滑杆；滚轮微调）";
        }

        /* dB 读数点开/收起音量面板。
           弹层用 StaysOpen=True + 自己监听外部点击：StaysOpen=False 时"打开它的那次点击"
           会被当成外部点击，松手就把面板收掉了（必须按住拖进去才能留住）。 */
        void VolDbBtn_MouseDown(object s, MouseButtonEventArgs e)
        {
            e.Handled = true;                 /* 别让标题栏吞掉 */
            ToggleVolPop();
        }

        void ToggleVolPop()
        {
            if (VolPop == null) return;
            if (VolPop.IsOpen) { CloseVolPop(); return; }
            VolPop.IsOpen = true;
            if (VolDbCaret != null) VolDbCaret.Text = "▴";   /* 展开时箭头向上 */
        }

        void CloseVolPop()
        {
            if (VolPop == null || !VolPop.IsOpen) return;
            VolPop.IsOpen = false;
            _volScrubbing = false;            /* 面板收起时清掉拖动态，防"卡住" */
            if (VolDbCaret != null) VolDbCaret.Text = "▾";
        }

        static bool IsInside(DependencyObject node, DependencyObject container)
        {
            while (node != null)
            {
                if (ReferenceEquals(node, container)) return true;
                node = ParentOf(node);
            }
            return false;
        }

        /* 面板打开时，在面板/读数之外按下鼠标就收起（在窗口里点别处、切页、切主题都算） */
        void Window_PreviewMouseDown(object s, MouseButtonEventArgs e)
        {
            if (VolPop == null || !VolPop.IsOpen) return;
            var src = e.OriginalSource as DependencyObject;
            if (IsInside(src, VolDbBtn) || IsInside(src, VolPop.Child)) return;
            CloseVolPop();
        }

        void VolPopSlider_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_syncingVol) return;
            SetVolume(e.NewValue);
        }

        /* 面板里的音量拖动：事件挂在面板 Border 上（滑杆模板里的 RepeatButton 会把
           轨道上的按下吃掉，挂在 Slider 上收不到），坐标一律换算到滑杆。
           按下即定位，按住继续跟随，松开结束；滚轮/方向键不受影响。 */
        bool _volScrubbing;

        void SetVolumeFromSliderX(double x)
        {
            var sl = VolPopSlider;
            if (sl == null || sl.ActualWidth <= 0) return;
            SetVolume(100.0 * Math.Max(0, Math.Min(1, x / sl.ActualWidth)));
        }

        void VolPanel_PreviewMouseDown(object s, MouseButtonEventArgs e)
        {
            var sl = VolPopSlider;
            if (sl == null || sl.ActualWidth <= 0) return;
            var p = e.GetPosition(sl);
            if (p.Y < -8 || p.Y > sl.ActualHeight + 8) return;   /* 只接管滑杆那一行 */
            _volScrubbing = true;
            var el = s as UIElement;
            if (el != null) el.CaptureMouse();
            sl.Focus();                     /* 让方向键也能调（SmallChange=2） */
            SetVolumeFromSliderX(p.X);
            e.Handled = true;
        }

        void VolPanel_PreviewMouseMove(object s, MouseEventArgs e)
        {
            if (!_volScrubbing || VolPopSlider == null) return;
            SetVolumeFromSliderX(e.GetPosition(VolPopSlider).X);
            e.Handled = true;
        }

        void VolPanel_PreviewMouseUp(object s, MouseButtonEventArgs e)
        {
            if (!_volScrubbing) return;
            _volScrubbing = false;
            var el = s as UIElement;
            if (el != null) el.ReleaseMouseCapture();
            e.Handled = true;
        }

        /* 面板打开时的键盘：上下左右都能调（WPF Slider 默认只认左右），PgUp/PgDn 大步，Esc 收起 */
        static bool VolKey(Key k, out double delta)
        {
            delta = 0;
            switch (k)
            {
                case Key.Up: delta = 2; return true;
                case Key.Right: delta = 2; return true;
                case Key.Down: delta = -2; return true;
                case Key.Left: delta = -2; return true;
                case Key.PageUp: delta = 10; return true;
                case Key.PageDown: delta = -10; return true;
            }
            return false;
        }

        /* 把面板内容渲染成 PNG（Popup 在独立窗口，PrintWindow 抓不到；自检用） */
        void SnapVolPop(string path)
        {
            try
            {
                var el = VolPop != null ? VolPop.Child as FrameworkElement : null;
                if (el == null || el.ActualWidth <= 0) return;
                var dpi = VisualTreeHelper.GetDpi(el);
                var rtb = new RenderTargetBitmap(
                    (int)Math.Ceiling(el.ActualWidth * dpi.DpiScaleX),
                    (int)Math.Ceiling(el.ActualHeight * dpi.DpiScaleY),
                    dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                rtb.Render(el);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
                using (var fs = System.IO.File.Create(path)) enc.Save(fs);
            }
            catch { }
        }

        void VolPanel_PreviewKeyDown(object s, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) { CloseVolPop(); e.Handled = true; return; }
            double d;
            if (!VolKey(e.Key == Key.System ? e.SystemKey : e.Key, out d)) return;
            SetVolume(_vol + d);
            e.Handled = true;
        }

        void SetVolume(double v)
        {
            v = Math.Max(0, Math.Min(100, v));
            bool changed = Math.Abs(v - _vol) > 0.01;
            _vol = v;
            if (_eng != null) _eng.SetVolume((float)(_vol / 100.0));
            ApplyVolumeUi();
            if (changed) Persist();
        }

        void VolHost_MouseWheel(object s, MouseWheelEventArgs e)
        {
            SetVolume(_vol + (e.Delta > 0 ? 2 : -2));
            e.Handled = true;
        }

        /* 电平条右端与走带行的竖线对齐：窗口拉宽时不再把 LEVEL 拉成整行 */
        void AlignLevelMeter()
        {
            if (MeterTrack == null || Sep == null || TransportCard == null) return;
            if (Sep.ActualWidth <= 0) return;      /* 还没排完版 */
            try
            {
                double sepX = Sep.TranslatePoint(new Point(0, 0), TransportCard).X;
                double meterX = MeterTrack.TranslatePoint(new Point(0, 0), TransportCard).X;
                double want = Math.Max(60, sepX - meterX);
                if (double.IsNaN(MeterTrack.Width) || Math.Abs(want - MeterTrack.Width) > 0.5)
                    MeterTrack.Width = want;
            }
            catch { }
        }

        void Vol_ValueChanged(object s, RoutedPropertyChangedEventArgs<double> e) { }

        /* 隧道阶段拦截：防 DataGrid/ComboBox 吃掉 T/1/2 等快捷键（单一处理路径防双触发） */
        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            if (HandleKey(e)) { e.Handled = true; return; }
            base.OnPreviewKeyDown(e);
        }

        bool HandleKey(KeyEventArgs e)
        {
            Key k = e.Key == Key.System ? e.SystemKey : e.Key;

            /* 音量面板打开时，方向键归它（焦点在主窗口也能调；面板内另有自己的 PreviewKeyDown） */
            if (VolPop != null && VolPop.IsOpen)
            {
                if (k == Key.Escape) { CloseVolPop(); return true; }
                double dv;
                if (VolKey(k, out dv)) { SetVolume(_vol + dv); return true; }
            }

            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "gsharpminor-crash.log"),
                    DateTime.Now + " [key] " + k + Environment.NewLine);
            }
            catch { }
            if (k == Key.D1) { SetPage("analyzer"); return true; }
            if (k == Key.D2) { SetPage("library"); return true; }
            if (k == Key.T) { BtnTheme_Click(null, null); return true; }
            if (k == Key.R) { BtnRange_Click(null, null); return true; }
            if (k == Key.D) { BtnDsdOut_Click(null, null); return true; }
            if (k == Key.N) { BtnNorm_Click(null, null); return true; }
            if (k == Key.Space) { if (!_loading) { _eng.Toggle(); SyncUI(); } return true; }
            if (k == Key.Left) { if (!_loading) _eng.Position = Math.Max(0, _eng.Position - 5); return true; }
            if (k == Key.Right) { if (!_loading) _eng.Position = Math.Min(_eng.Length, _eng.Position + 5); return true; }
            if (k == Key.F) { _frozen = !_frozen; SpecView.SetFrozen(_frozen); return true; }
            return false;
        }

        protected override void OnClosed(EventArgs e)
        {
            try { Persist(); } catch { }
            try { if (!_restorePending) SaveTracks(); } catch { }
            CompositionTarget.Rendering -= OnRenderingTick;
            _eng.Dispose();
            base.OnClosed(e);
        }
    }
}

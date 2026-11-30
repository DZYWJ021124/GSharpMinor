using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace Pa1.App
{
    public partial class App : Application
    {
        static App()
        {
            // 单文件发布也显式启用 WPF 的每显示器 DPI 布局。
            AppContext.SetSwitch("Switch.System.Windows.DoNotScaleForDpiChanges", false);
        }

        /* 系统定时器精度 15.6ms → 1ms：音频轮询线程的睡眠粒度、DispatcherTimer 量化都靠它 */
        [DllImport("winmm.dll")] internal static extern uint timeBeginPeriod(uint period);
        [DllImport("winmm.dll")] internal static extern uint timeEndPeriod(uint period);

        protected override void OnStartup(StartupEventArgs e)
        {
            /* 旧 PHOSPHOR-PA1 数据目录 → GSharpMinor（先于任何 Settings/Loudness/NativeSkia 路径读取） */
            DataDirs.MigrateLegacy();
            /* 必须先于任何 Skia 类型加载：单文件模式下从内嵌资源抽出 libSkiaSharp */
            NativeSkia.EnsureLoaded();
            /* 界面字体同理：内嵌 deflate → 解压到 %LOCALAPPDATA%，再按 file:// 基址挂载。
               必须赶在 StartupUri 的窗口解析之前写进 Resources——MainWindow 用的是
               {StaticResource UiFont}，键不存在会直接抛 XamlParseException，窗口起不来。
               解压失败就写系统字体兜底，宁可字形不对也不能白屏。 */
            var uiFont = UiFonts.Family;
            Resources["UiFont"] = (object)uiFont ?? new System.Windows.Media.FontFamily("Microsoft YaHei UI");
            base.OnStartup(e);
            try { timeBeginPeriod(1); } catch { }
            DispatcherUnhandledException += OnDispatcherUnhandled;
            AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandled;

            /* --uifont=<Family>：临时替换界面字体（对比观感用，必须在窗口创建前设）。
               MiSans 已内嵌，这里换成系统字体名即可对比。 */
            foreach (var a in e.Args)
            {
                if (a != null && a.StartsWith("--uifont=", StringComparison.Ordinal))
                {
                    string fam = a.Substring("--uifont=".Length).Trim('"', ' ');
                    fam = fam.Replace('_', ' ');       /* 字体名带空格时用下划线传参 */
                    if (fam.Length > 0)
                        Resources["UiFont"] = new System.Windows.Media.FontFamily(fam);
                }
            }
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "gsharpminor-crash.log"),
                    DateTime.Now + " [start] pid=" + System.Diagnostics.Process.GetCurrentProcess().Id + Environment.NewLine);
            }
            catch { }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try { timeEndPeriod(1); } catch { }
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "gsharpminor-crash.log"),
                    DateTime.Now + " [exit] code=" + e.ApplicationExitCode + Environment.NewLine);
            }
            catch { }
            base.OnExit(e);
        }

        static void Log(string kind, Exception ex)
        {
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "gsharpminor-crash.log"),
                    DateTime.Now + " [" + kind + "] " + ex + Environment.NewLine + Environment.NewLine);
            }
            catch { }
        }

        static void OnDispatcherUnhandled(object s, DispatcherUnhandledExceptionEventArgs e)
        {
            Log("dispatcher", e.Exception);
            MessageBox.Show("G# minor 发生错误：\n" + e.Exception.Message + "\n\n详情已写入 %TEMP%\\gsharpminor-crash.log",
                "G# minor", MessageBoxButton.OK, MessageBoxImage.Warning);
            e.Handled = true;
        }

        static void OnDomainUnhandled(object s, UnhandledExceptionEventArgs e)
        {
            Log("domain", e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject.ToString()));
        }
    }
}

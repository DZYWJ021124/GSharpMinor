using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TypeProbe
{
    /// <summary>字号探测窗（开发工具，不随包发布）。
    ///
    /// 目的：把一批候选字号用与主程序完全相同的文字栈（Noto Sans SC + ClearType +
    /// TextFormattingMode=Display + 同一组前景/背景色）一次性渲染出来，截图后逐行量
    /// 「顶边那一行的墨量」和「竖笔画能不能吃满一个像素」。
    ///
    /// 为什么需要它：小字号的观感由 cap 高与像素栅格的小数相位决定，
    /// 光看公式会算错（还要叠上 stem 宽度、hinting），必须一次看到全部候选再挑。
    ///
    /// 用法：dotnet build，然后
    ///   ScreenShot.exe out.png TypeProbe
    /// 字体取自 %LOCALAPPDATA%\GSharpMinor（主程序首次启动时解压出来的那几份）。</summary>
    static class Program
    {
        static readonly double[] Sizes =
        {
            8.0, 8.5, 9.0, 9.5, 10.0, 10.5, 11.0, 11.5, 12.0, 12.5, 13.0, 13.5, 14.0
        };

        [STAThread]
        static void Main()
        {
            var app = new Application();
            var root = new StackPanel { Margin = new Thickness(10, 8, 10, 8) };

            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GSharpMinor");
            string regular = Path.Combine(dir, "NotoSansSC-Regular.ttf");
            string bold = Path.Combine(dir, "NotoSansSC-Bold.ttf");

            FontFamily family;
            string note;
            if (File.Exists(regular) && File.Exists(bold))
            {
                family = new FontFamily(new Uri(dir + Path.DirectorySeparatorChar), "./#Noto Sans SC");
                note = "font: " + dir;
            }
            else
            {
                family = new FontFamily("Microsoft YaHei UI");
                note = "font: FALLBACK Microsoft YaHei UI (未找到解压字体)";
            }

            root.Children.Add(new TextBlock
            {
                Text = note,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 9,
                Foreground = Brushes.Gray,
                Margin = new Thickness(0, 0, 0, 6)
            });

            var muted = new SolidColorBrush(Color.FromRgb(0x8a, 0x88, 0x7b));
            var phos = new SolidColorBrush(Color.FromRgb(0x3d, 0xff, 0x85));

            foreach (double size in Sizes)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 3) };

                row.Children.Add(new TextBlock
                {
                    Text = size.ToString("0.0"),
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = 9,
                    Width = 32,
                    Foreground = Brushes.Gray,
                    VerticalAlignment = VerticalAlignment.Center
                });

                foreach (var pair in new[] { new { B = muted, T = "ANALYZER  LIBRARY  TRACK MANAGER" },
                                            new { B = phos,  T = "ANALYZER  LIBRARY  TRACK MANAGER" } })
                {
                    var tb = new TextBlock
                    {
                        Text = pair.T,
                        FontFamily = family,
                        FontSize = size,
                        FontWeight = FontWeights.Bold,
                        Foreground = pair.B,
                        Margin = new Thickness(0, 0, 26, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    TextOptions.SetTextRenderingMode(tb, TextRenderingMode.ClearType);
                    TextOptions.SetTextFormattingMode(tb, TextFormattingMode.Display);
                    row.Children.Add(tb);
                }

                root.Children.Add(row);
            }

            var win = new Window
            {
                Title = "TypeProbe · Noto Sans SC 字号探测",
                Background = new SolidColorBrush(Color.FromRgb(0xe9, 0xe5, 0xd6)),
                Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled },
                Width = 1100,
                Height = 620,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                UseLayoutRounding = true
            };
            TextOptions.SetTextRenderingMode(win, TextRenderingMode.ClearType);
            TextOptions.SetTextFormattingMode(win, TextFormattingMode.Display);
            app.Run(win);
        }
    }
}

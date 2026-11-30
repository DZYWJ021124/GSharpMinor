using System;
using System.IO;
using System.IO.Compression;

namespace Pa1.App
{
    /// <summary>内嵌字体的运行时引导（构建期 Deflate → 运行时解压到用户目录）。
    ///
    /// WPF 的 Resource 不压缩：9.8MB 的字库原样进包就是 9.8MB。几套 CJK 字体叠起来
    /// 能把 exe 从 20MB 顶到 43MB。所以统一走这条路：csproj 里 _PackTitleFont / _PackUiFonts
    /// 把 TTF 压成 .deflate 作为 EmbeddedResource，这里解压成真实文件再用。
    ///
    /// 解压成文件而非内存流，是因为两边的加载器都只认路径：
    ///   · WPF 的 FontFamily 要用 file:// 基址 + "#家族名"
    ///   · Skia 的 SKTypeface.FromFile 只吃路径
    /// 所以"Resource 内嵌 + pack:// URI"这条路对自绘文字根本走不通。
    ///
    /// 缓存戳 = 「资源长度|程序集版本|解压后长度」：任一变化才重解压，
    /// 平时的启动只是两次 FileInfo 读取。</summary>
    internal static class FontPack
    {
        /// <summary>把内嵌的 .deflate 解压成 %LOCALAPPDATA% 下的真实文件，返回路径；失败返回 null。</summary>
        internal static string Extract(string resName, string fileName)
        {
            var asm = typeof(FontPack).Assembly;
            using (var s = asm.GetManifestResourceStream(resName))
            {
                if (s == null) return null;          /* 老构建或资源被裁掉 → 由调用方回退 */

                string dir = DataDirs.Local;
                Directory.CreateDirectory(dir);
                string dst = Path.Combine(dir, fileName);
                string stamp = dst + ".stamp";
                string want = s.Length + "|" + asm.GetName().Version;

                long have = File.Exists(dst) ? new FileInfo(dst).Length : -1;
                if (have > 0 && ReadStamp(stamp) == want + "|" + have) return dst;

                string tmp = dst + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
                using (var fs = File.Create(tmp))
                using (var zip = new DeflateStream(s, CompressionMode.Decompress))
                {
                    zip.CopyTo(fs);
                }
                long len = new FileInfo(tmp).Length;

                try
                {
                    /* 运行中的实例会持有同名字体文件（WPF/Skia 内存映射），删不掉 */
                    if (File.Exists(dst)) File.Delete(dst);
                    File.Move(tmp, dst);
                }
                catch (IOException)
                {
                    return Unique(dir, fileName, tmp);
                }
                catch (UnauthorizedAccessException)
                {
                    return Unique(dir, fileName, tmp);
                }

                try { File.WriteAllText(stamp, want + "|" + len); } catch { }
                return dst;
            }
        }

        /// <summary>同名文件被占用时的退路：换个独立文件名，避免两个实例互相踩。</summary>
        static string Unique(string dir, string fileName, string tmp)
        {
            string p = Path.Combine(dir,
                Path.GetFileNameWithoutExtension(fileName) + "-" +
                Guid.NewGuid().ToString("N").Substring(0, 8) +
                Path.GetExtension(fileName));
            File.Move(tmp, p);
            return p;
        }

        static string ReadStamp(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path).Trim() : null; }
            catch { return null; }
        }
    }
}

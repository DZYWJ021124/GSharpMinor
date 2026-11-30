using System;
using System.IO;
using System.Windows.Media;

namespace Pa1.App
{
    /// <summary>界面字体（Noto Sans SC + Nanum Gothic）的运行时引导。
    ///
    /// 四份字库合计 23.4MB 未压缩，是 exe 从 30MB 涨到 43MB 的全部原因。
    /// 改成构建期 deflate（_PackUiFonts）+ 运行时解压（FontPack），压完约 10MB。
    ///
    /// 组合家族："Noto Sans SC, Nanum Gothic" —— 汉字/拉丁走 Noto，
    /// 谚文 Noto Sans SC 完全不含，必须由 Nanum 兜底，否则韩文会回退到系统 Malgun Gothic，
    /// 字重和骨架与中文对不上。两个家族的四个字面都解压到同一个目录，
    /// 因此可以用一个基址 + "./#家族名" 的写法一次性挂载。</summary>
    internal static class UiFonts
    {
        const string ResNotoRegular = "Pa1.App.fonts.NotoSansSC-Regular.ttf.deflate";
        const string ResNotoBold = "Pa1.App.fonts.NotoSansSC-Bold.ttf.deflate";
        const string ResNanumRegular = "Pa1.App.fonts.NanumGothic-Regular.ttf.deflate";
        const string ResNanumBold = "Pa1.App.fonts.NanumGothic-Bold.ttf.deflate";

        const string FamilySpec = "./#Noto Sans SC, ./#Nanum Gothic";

        static bool _tried;
        static FontFamily _family;
        static string _boldPath;

        /// <summary>Noto Sans SC Bold 的实体路径，供 Skia 小字渲染使用（SKTypeface 只认文件）。</summary>
        internal static string BoldFilePath
        {
            get { return Family != null ? _boldPath : null; }
        }

        /// <summary>已挂载的界面字体；任一步失败返回 null（调用方回退系统字体）。</summary>
        public static FontFamily Family
        {
            get
            {
                if (_tried) return _family;
                _tried = true;
                try { _family = Load(); }
                catch { _family = null; }
                return _family;
            }
        }

        static FontFamily Load()
        {
            string p0 = FontPack.Extract(ResNotoRegular, "NotoSansSC-Regular.ttf");
            string p1 = FontPack.Extract(ResNotoBold, "NotoSansSC-Bold.ttf");
            string p2 = FontPack.Extract(ResNanumRegular, "NanumGothic-Regular.ttf");
            string p3 = FontPack.Extract(ResNanumBold, "NanumGothic-Bold.ttf");
            if (p0 == null) return null;               /* 正体都取不到就没意义了 */
            if (p1 == null || p2 == null || p3 == null) return null;

            /* 目录形式的基址 + "./#家族名"：WPF 按家族名在该目录里解析字体文件。
               注意必须探一次 TryGetGlyphTypeface —— 家族名写错时 new FontFamily 不会抛异常，
               只会在渲染时静默回退到系统字体，表现为"字重/字形莫名其妙变了"。 */
            var dirUri = new Uri(Path.GetDirectoryName(p0) + Path.DirectorySeparatorChar.ToString());
            var ff = new FontFamily(dirUri, FamilySpec);
            foreach (var tf in ff.GetTypefaces())
            {
                GlyphTypeface gt;
                if (tf.TryGetGlyphTypeface(out gt))
                {
                    _boldPath = p1;
                    return ff;
                }
            }
            return null;
        }
    }
}

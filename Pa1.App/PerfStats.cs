using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Pa1.App
{
    /// <summary>渲染性能探针（仅 --perf 打开）：分帧计时 + 分段累计。
    ///
    /// 只在开启时读时间戳，平时零开销。MainWindow 每秒 Flush 一次到
    /// %TEMP%\GSharpMinor-perf.log，用来对比优化前后的帧率/各段耗时。</summary>
    internal sealed class PerfStats
    {
        public volatile bool On;

        /* 分段：0 网格+刻度  1 斜纹带  2 柱体  3 峰值线  4 空闲文字/其它  5 整帧 */
        public const int SecGrid = 0, SecHatch = 1, SecBars = 2, SecPeak = 3, SecMisc = 4, SecFrame = 5;
        const int SecN = 6;

        readonly double[] _sum = new double[SecN];
        readonly double[] _max = new double[SecN];
        readonly int[] _cnt = new int[SecN];
        long _secStart;

        public int UiTicks;          /* 每秒 UI tick 数（≈ 实际帧率上限） */
        public int Paints;           /* 每秒真正重绘的次数 */
        public int Skips;            /* 每秒因节流/无变化而跳过的重绘 */
        public double UiSum, UiMax;  /* TickCore 自身耗时（UI 线程） */
        int _uiCnt;
        public double PaintGapSum, PaintGapMax;   /* 相邻两次重绘的间隔（ms）：抖动指标 */
        int _gapCnt;
        long _lastPaintTs;

        static double Ms(long ticks) { return ticks * 1000.0 / Stopwatch.Frequency; }

        public void BeginSection() { if (On) _secStart = Stopwatch.GetTimestamp(); }

        public void EndSection(int section)
        {
            if (!On) return;
            long now = Stopwatch.GetTimestamp();
            Add(section, Ms(now - _secStart));
            _secStart = now;
        }

        public void AddFrame(long frameStartTs)
        {
            if (_lastPaintTs != 0)
            {
                double gap = Ms(frameStartTs - _lastPaintTs);
                PaintGapSum += gap; _gapCnt++;
                if (gap > PaintGapMax) PaintGapMax = gap;
            }
            _lastPaintTs = frameStartTs;
            Add(SecFrame, Ms(Stopwatch.GetTimestamp() - frameStartTs));
            Paints++;
        }

        void Add(int i, double ms)
        {
            _sum[i] += ms;
            _cnt[i]++;
            if (ms > _max[i]) _max[i] = ms;
        }

        public void AddUi(double ms)
        {
            if (!On) return;
            UiSum += ms; _uiCnt++;
            if (ms > UiMax) UiMax = ms;
        }

        public string Flush(int framesPerSecond)
        {
            var sb = new StringBuilder();
            sb.Append(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
            sb.Append(" fps=").Append(framesPerSecond);
            sb.Append(" ticks/s=").Append(UiTicks);
            sb.Append(" paints/s=").Append(Paints);
            sb.Append(" skips/s=").Append(Skips);
            sb.Append(" ui=").Append((_uiCnt > 0 ? UiSum / _uiCnt : 0).ToString("F2", CultureInfo.InvariantCulture))
              .Append('/').Append(UiMax.ToString("F2", CultureInfo.InvariantCulture));
            sb.Append(" gap=").Append((_gapCnt > 0 ? PaintGapSum / _gapCnt : 0).ToString("F1", CultureInfo.InvariantCulture))
              .Append('/').Append(PaintGapMax.ToString("F1", CultureInfo.InvariantCulture));
            for (int i = 0; i < SecN; i++)
            {
                string nm = i == SecGrid ? "grid" : i == SecHatch ? "hatch" : i == SecBars ? "bars"
                          : i == SecPeak ? "peak" : i == SecMisc ? "misc" : "frame";
                double avg = _cnt[i] > 0 ? _sum[i] / _cnt[i] : 0;
                sb.Append(' ').Append(nm).Append("=").Append(avg.ToString("F2", CultureInfo.InvariantCulture));
                if (_max[i] > 0) sb.Append('/').Append(_max[i].ToString("F2", CultureInfo.InvariantCulture));
            }
            for (int i = 0; i < SecN; i++) { _sum[i] = 0; _max[i] = 0; _cnt[i] = 0; }
            UiTicks = 0; Paints = 0; Skips = 0; UiSum = 0; UiMax = 0; _uiCnt = 0;
            PaintGapSum = 0; PaintGapMax = 0; _gapCnt = 0;
            return sb.ToString();
        }
    }
}

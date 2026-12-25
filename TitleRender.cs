using System;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CutKaroNative
{
    /// <summary>
    /// Title ko WPF se tasveer (PNG) banata hai. WPF Hindi akshar (matra, jodakshar) sahi dikhata hai,
    /// isliye ffmpeg ke drawtext ki jagah yeh tasveer video par chadhai jati hai.
    /// UI thread par hi chalana hai.
    /// </summary>
    public static class TitleRender
    {
        private static Color C(uint argb)
        {
            return Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
        }

        private static void SavePng(DrawingVisual dv, int w, int h, string path)
        {
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using (var fs = File.Create(path)) enc.Save(fs);
        }

        /// <summary>News ticker: lambi laal patti jisme likha hua chalta hai (patti ka size text ke hisaab se).</summary>
        public static void RenderTicker(TitleItem t, int W, int H, string path)
        {
            int s = Tables.TickerStyle;
            double scale = Math.Min(W, H) / 1080.0;
            double size = Tables.TitleSize[s] * scale;
            var typeface = new Typeface(new FontFamily("Nirmala UI, Segoe UI, Segoe UI Emoji"), FontStyles.Normal,
                FontWeights.Bold, FontStretches.Normal);
            string txt = (t.Text ?? "").Replace("\r\n", "   \u25CF   ").Replace("\n", "   \u25CF   ").Replace("\r", " ");
            var fill = new SolidColorBrush(C(Tables.TitleFg[s]));
            var ft = new FormattedText(txt, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, size, fill, 1.0);
            double pad = W * 0.06;
            int bw = (int)Math.Ceiling(ft.Width + pad * 2 + W * 0.1);
            int bh = (int)Math.Ceiling(size * 1.7);
            bw = Math.Max(16, Math.Min(16000, bw));
            if (bw % 2 != 0) bw++;
            if (bh % 2 != 0) bh++;
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(C(Tables.TitleBg[s])), null, new Rect(0, 0, bw, bh));
                dc.DrawText(ft, new Point(pad, (bh - ft.Height) / 2.0));
            }
            SavePng(dv, bw, bh, path);
        }

        public static void RenderTitle(TitleItem t, int W, int H, string path)
        {
            int s = t.Style;
            if (s < 0 || s >= Tables.TitleStyleNames.Length) s = 0;
            if (s == Tables.TickerStyle) { RenderTicker(t, W, H, path); return; }
            double scale = Math.Min(W, H) / 1080.0;
            double size = Tables.TitleSize[s] * scale;
            var typeface = new Typeface(new FontFamily("Nirmala UI, Segoe UI, Segoe UI Emoji"), FontStyles.Normal,
                Tables.TitleBold[s] ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
            double maxW = W * 0.88;
            var fill = new SolidColorBrush(C(Tables.TitleFg[s]));
            var ft = new FormattedText(t.Text ?? "", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                typeface, size, fill, 1.0);
            ft.MaxTextWidth = maxW;
            int pos = Tables.TitlePos[s];
            ft.TextAlignment = pos == 2 ? TextAlignment.Left : TextAlignment.Center;

            double x0 = pos == 2 ? W * 0.05 : (W - maxW) / 2.0;
            double th = ft.Height;
            double tw = ft.Width;
            double y;
            if (pos == 0) y = H - th - H * 0.08;
            else if (pos == 1) y = H * 0.08;
            else if (pos == 2) y = H * 0.78 - th;
            else y = (H - th) / 2.0;

            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                uint bg = Tables.TitleBg[s];
                if ((bg >> 24) > 0)
                {
                    double pad = size * 0.25;
                    double boxX = pos == 2 ? x0 : x0 + (maxW - tw) / 2.0;
                    dc.DrawRoundedRectangle(new SolidColorBrush(C(bg)), null,
                        new Rect(boxX - pad, y - pad * 0.5, tw + 2 * pad, th + pad), 14 * scale, 14 * scale);
                }
                if (Tables.TitleOutline[s])
                {
                    var geo = ft.BuildGeometry(new Point(x0, y));
                    var pen = new Pen(Brushes.Black, Math.Max(2, size * 0.14)) { LineJoin = PenLineJoin.Round };
                    dc.DrawGeometry(null, pen, geo);
                    dc.DrawGeometry(fill, null, geo);
                }
                else
                {
                    dc.DrawText(ft, new Point(x0, y));
                }
            }
            SavePng(dv, W, H, path);
        }

        /// <summary>Gol mask: beech ka gol hissa safed (dikhega), baaki kaala (chhup jayega).</summary>
        public static void RenderCircleMask(int W, int H, string path)
        {
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, W, H));
                double r = Math.Min(W, H) * 0.46;
                dc.DrawEllipse(Brushes.White, null, new Point(W / 2.0, H / 2.0), r, r);
            }
            SavePng(dv, W, H, path);
        }
    }
}

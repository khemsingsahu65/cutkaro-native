using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace CutKaroNative
{
    public class ExportPlan
    {
        public string Args;
        public string ScriptPath;
        public double TotalSec;
        public List<string> Temps = new List<string>();
    }

    /// <summary>
    /// Timeline + effects ko ek ffmpeg filter-script me badalta hai:
    /// har clip: kaato, speed, rotate/flip, zoom, 16:9/9:16/1:1 me baithao, Look (rang), gol mask;
    /// aawaz: volume/mute/speed; clip jodna: seedha jodna ya transition (xfade/acrossfade); upar se titles.
    /// UI thread par chalana hai (title/mask ki tasveer WPF se banti hai).
    /// </summary>
    public static class ExportBuilder
    {
        private static string F(double v)
        {
            return v.ToString("0.####", CultureInfo.InvariantCulture);
        }

        /// <summary>Mobile ke 13 Look ka ffmpeg roop (k = taakat 0.1..1).</summary>
        public static string LookFilter(int look, double k)
        {
            if (look <= 0) return "";
            Func<double, double, double, string> rgb = (r, g, b) =>
                "colorchannelmixer=rr=" + F(1 + (r - 1) * k) + ":gg=" + F(1 + (g - 1) * k) + ":bb=" + F(1 + (b - 1) * k);
            Func<double, string> sat = v => "eq=saturation=" + F(Math.Max(0, 1 + v * k / 100.0));
            Func<double, string> con = v => "eq=contrast=" + F(Math.Max(0.1, 1 + v * k));
            Func<double, string> bri = v => "eq=brightness=" + F(v * k);
            switch (look)
            {
                case 1: return bri(0.12);
                case 2: return con(0.25);
                case 3: return rgb(1.12, 1.0, 0.9);
                case 4: return "hue=s=0";
                case 5: return rgb(0.9, 1.0, 1.12);
                case 6: return rgb(1.1, 1.0, 0.8) + "," + con(-0.1) + "," + sat(-30);
                case 7: return con(0.2) + "," + rgb(1.05, 1.0, 1.1) + "," + sat(-15);
                case 8: return sat(45) + "," + con(0.1);
                case 9: return con(-0.2) + "," + bri(0.08) + "," + sat(-20);
                case 10: return con(0.4) + "," + bri(-0.05) + "," + sat(20);
                case 11: return "hue=s=0," + rgb(1.2, 1.0, 0.75);
                case 12: return sat(70) + "," + con(0.2);
                default: return "";
            }
        }

        private static string AudioTempo(double s)
        {
            if (Math.Abs(s - 1.0) < 0.001) return "";
            var sb = new StringBuilder();
            double r = s;
            while (r > 2.0) { sb.Append(",atempo=2.0"); r /= 2.0; }
            while (r < 0.5) { sb.Append(",atempo=0.5"); r /= 0.5; }
            sb.Append(",atempo=" + F(r));
            return sb.ToString();
        }

        public static ExportPlan Build(List<EditClip> clips, List<TitleItem> titles, Dictionary<string, bool> hasAudio,
            int W, int H, int fit, bool preview, string outPath, string tempDir, MasterSound master)
        {
            var plan = new ExportPlan();
            int n = clips.Count;
            string size = W + ":" + H;

            // lambai, shuruaat, aur transitions
            var outLen = new double[n];
            var seqStart = new double[n];
            double sacc = 0;
            for (int i = 0; i < n; i++)
            {
                outLen[i] = clips[i].Len / Math.Max(0.1, clips[i].Speed);
                seqStart[i] = sacc;
                sacc += clips[i].Len;
            }
            var dd = new double[n];
            var tr = new int[n];
            for (int i = 1; i < n; i++)
            {
                int t = clips[i].Trans;
                if (t > 0 && t < Tables.TransXfade.Length)
                {
                    double d = Math.Min(Tables.TransDur[t], 0.45 * Math.Min(outLen[i - 1], outLen[i]));
                    if (d >= 0.1) { tr[i] = t; dd[i] = d; }
                }
            }
            var expStart = new double[n];
            double cumOut = 0, cumD = 0;
            for (int i = 0; i < n; i++)
            {
                cumD += dd[i];
                expStart[i] = cumOut - cumD;
                cumOut += outLen[i];
            }
            plan.TotalSec = cumOut - cumD;

            // mask ki tasveer (ek baar)
            string maskPng = null;
            if (clips.Any(c => c.Mask == 1))
            {
                maskPng = System.IO.Path.Combine(tempDir, "cutkaro_mask_" + Guid.NewGuid().ToString("N") + ".png");
                TitleRender.RenderCircleMask(W, H, maskPng);
                plan.Temps.Add(maskPng);
            }

            var inputs = new StringBuilder();
            for (int i = 0; i < n; i++)
                inputs.Append("-ss " + F(clips[i].In) + " -t " + F(clips[i].Len) + " -i \"" + clips[i].Path + "\" ");
            int next = n;

            var st = new List<string>();

            // ---- har clip ka video aur audio
            for (int i = 0; i < n; i++)
            {
                var c = clips[i];
                var chain = new List<string>();
                chain.Add("setpts=(PTS-STARTPTS)/" + F(Math.Max(0.1, c.Speed)));
                if (c.Rot == 90) chain.Add("transpose=1");
                else if (c.Rot == 180) chain.Add("hflip,vflip");
                else if (c.Rot == 270) chain.Add("transpose=2");
                if (c.Flip) chain.Add("hflip");
                if (c.Zoom > 1.001)
                    chain.Add("crop=trunc(iw/" + F(c.Zoom) + "/2)*2:trunc(ih/" + F(c.Zoom) + "/2)*2");
                st.Add("[" + i + ":v]" + string.Join(",", chain) + "[s" + i + "]");

                // 16:9 / 9:16 / 1:1 me baithana
                if (fit == 0)
                {
                    st.Add("[s" + i + "]scale=" + size + ":force_original_aspect_ratio=increase,crop=" + size + ",setsar=1[f" + i + "]");
                }
                else if (fit == 1)
                {
                    st.Add("[s" + i + "]scale=" + size + ":force_original_aspect_ratio=decrease,pad=" + size
                        + ":(ow-iw)/2:(oh-ih)/2:black,setsar=1[f" + i + "]");
                }
                else
                {
                    st.Add("[s" + i + "]split=2[bg" + i + "][fg" + i + "]");
                    st.Add("[bg" + i + "]scale=" + size + ":force_original_aspect_ratio=increase,crop=" + size + ",boxblur=30:3,setsar=1[b" + i + "]");
                    st.Add("[fg" + i + "]scale=" + size + ":force_original_aspect_ratio=decrease,setsar=1[g" + i + "]");
                    st.Add("[b" + i + "][g" + i + "]overlay=(W-w)/2:(H-h)/2[f" + i + "]");
                }

                string cur = "[f" + i + "]";
                string lk = LookFilter(c.Look, c.LookK);
                if (!string.IsNullOrEmpty(c.Lut) && File.Exists(c.Lut) && c.Lut.IndexOf('\'') < 0)
                    lk = "lut3d=file='" + c.Lut.Replace('\\', '/') + "'" + (lk != "" ? "," + lk : "");
                if (lk != "")
                {
                    st.Add(cur + lk + "[l" + i + "]");
                    cur = "[l" + i + "]";
                }

                if (c.Mask == 1 && maskPng != null)
                {
                    int mi = next++;
                    inputs.Append("-loop 1 -framerate 30 -t " + F(outLen[i] + 0.5) + " -i \"" + maskPng + "\" ");
                    st.Add("[" + mi + ":v]format=gray,setpts=PTS-STARTPTS[mk" + i + "]");
                    st.Add(cur + "format=rgba[r" + i + "]");
                    st.Add("[r" + i + "][mk" + i + "]alphamerge[am" + i + "]");
                    st.Add("color=c=black:s=" + W + "x" + H + ":r=30:d=" + F(outLen[i] + 0.5) + "[bk" + i + "]");
                    st.Add("[bk" + i + "][am" + i + "]overlay=shortest=1[m" + i + "]");
                    cur = "[m" + i + "]";
                }

                string vf = "";
                if (c.FadeIn > 0.05) vf += "fade=t=in:st=0:d=" + F(c.FadeIn) + ",";
                if (c.FadeOut > 0.05) vf += "fade=t=out:st=" + F(Math.Max(0, outLen[i] - c.FadeOut)) + ":d=" + F(c.FadeOut) + ",";
                st.Add(cur + vf + "trim=duration=" + F(outLen[i]) + ",setpts=PTS-STARTPTS,fps=30,format=yuv420p,settb=1/30[v" + i + "]");

                // aawaz
                bool ha;
                if (!hasAudio.TryGetValue(c.Path, out ha)) ha = true;
                double vol = c.Mute ? 0.0 : c.Vol;
                if (ha)
                {
                    string af = "";
                    if (c.FadeIn > 0.05) af += ",afade=t=in:st=0:d=" + F(c.FadeIn);
                    if (c.FadeOut > 0.05) af += ",afade=t=out:st=" + F(Math.Max(0, outLen[i] - c.FadeOut)) + ":d=" + F(c.FadeOut);
                    st.Add("[" + i + ":a]asetpts=PTS-STARTPTS" + AudioTempo(Math.Max(0.1, c.Speed))
                        + ",aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo,volume=" + F(vol) + af
                        + ",apad,atrim=duration=" + F(outLen[i]) + "[a" + i + "]");
                }
                else
                {
                    st.Add("anullsrc=channel_layout=stereo:sample_rate=48000,atrim=duration=" + F(outLen[i]) + "[a" + i + "]");
                }
            }

            // ---- clip jodna: bina transition wale clip ek group me (concat), group ke beech transition (xfade)
            var groups = new List<List<int>>();
            for (int i = 0; i < n; i++)
            {
                if (i == 0 || tr[i] > 0) groups.Add(new List<int>());
                groups[groups.Count - 1].Add(i);
            }
            string accV = "", accA = "";
            double acc = 0;
            for (int g = 0; g < groups.Count; g++)
            {
                var m = groups[g];
                var cat = new StringBuilder();
                foreach (int i in m) cat.Append("[v" + i + "][a" + i + "]");
                cat.Append("concat=n=" + m.Count + ":v=1:a=1[gv" + g + "][ga" + g + "]");
                st.Add(cat.ToString());
                st.Add("[gv" + g + "]fps=30,settb=1/30,format=yuv420p[gw" + g + "]");
                double glen = m.Sum(i => outLen[i]);
                if (g == 0)
                {
                    accV = "[gw0]";
                    accA = "[ga0]";
                    acc = glen;
                }
                else
                {
                    int first = m[0];
                    double d = dd[first];
                    double off = acc - d;
                    st.Add(accV + "[gw" + g + "]xfade=transition=" + Tables.TransXfade[tr[first]]
                        + ":duration=" + F(d) + ":offset=" + F(off) + "[xv" + g + "]");
                    st.Add(accA + "[ga" + g + "]acrossfade=d=" + F(d) + ":c1=tri:c2=tri[xa" + g + "]");
                    accV = "[xv" + g + "]";
                    accA = "[xa" + g + "]";
                    acc = acc + glen - d;
                }
            }

            // ---- titles (upar se)
            Func<double, double> mapT = T =>
            {
                for (int i = 0; i < n; i++)
                {
                    double s0 = seqStart[i];
                    double s1 = s0 + clips[i].Len;
                    if (T < s1 || i == n - 1)
                    {
                        double loc = Math.Max(0, Math.Min(clips[i].Len, T - s0));
                        return expStart[i] + loc / Math.Max(0.1, clips[i].Speed);
                    }
                }
                return 0;
            };

            string curV = accV;
            int k = 0;
            foreach (var t in titles.Where(x => !string.IsNullOrWhiteSpace(x.Text) && x.Dur > 0.1).OrderBy(x => x.Start))
            {
                double s = Math.Max(0, mapT(t.Start));
                double e = Math.Min(plan.TotalSec, mapT(t.Start + t.Dur));
                if (e <= s) continue;
                string png = System.IO.Path.Combine(tempDir, "cutkaro_title_" + Guid.NewGuid().ToString("N") + ".png");
                TitleRender.RenderTitle(t, W, H, png);
                plan.Temps.Add(png);
                int ti = next++;
                inputs.Append("-loop 1 -framerate 30 -t " + F(plan.TotalSec + 1) + " -i \"" + png + "\" ");
                if (t.Style == Tables.TickerStyle)
                {
                    // chalti patti: neeche, daayen se baayen, baar-baar
                    st.Add("[" + ti + ":v]format=rgba,setpts=PTS-STARTPTS[t" + k + "]");
                    st.Add(curV + "[t" + k + "]overlay=x='W-mod((t-" + F(s) + ")*" + F(W * 0.18) + ",W+w)':y=H-h-" + F(H * 0.06)
                        + ":enable='between(t," + F(s) + "," + F(e) + ")'[tv" + k + "]");
                }
                else
                {
                    // title dheere aata aur dheere jata hai (0.3 sec)
                    string fd = "";
                    if (e - s > 0.9)
                        fd = ",fade=t=in:st=" + F(s) + ":d=0.3:alpha=1,fade=t=out:st=" + F(e - 0.3) + ":d=0.3:alpha=1";
                    st.Add("[" + ti + ":v]format=rgba" + fd + ",setpts=PTS-STARTPTS[t" + k + "]");
                    st.Add(curV + "[t" + k + "]overlay=x=0:y=0:enable='between(t," + F(s) + "," + F(e) + ")'[tv" + k + "]");
                }
                curV = "[tv" + k + "]";
                k++;
            }
            string finalA = accA;
            if (master != null && !master.IsOff)
            {
                var mf = new List<string>();
                if (master.Clarity > 0.05)
                {
                    mf.Add("highpass=f=80");
                    mf.Add("equalizer=f=3000:t=q:w=1:g=" + F(master.Clarity));
                }
                if (master.Bass > 0.05) mf.Add("bass=g=" + F(master.Bass) + ":f=110");
                if (master.Treble > 0.05) mf.Add("treble=g=" + F(master.Treble) + ":f=6000");
                if (master.Echo > 0.02) mf.Add("aecho=0.8:0.9:70|140:" + F(0.4 * master.Echo) + "|" + F(0.25 * master.Echo));
                if (master.Loud)
                {
                    mf.Add("acompressor=threshold=0.125:ratio=3:attack=10:release=250:makeup=2");
                    mf.Add("loudnorm=I=-14:TP=-1.5:LRA=11");
                    mf.Add("aresample=48000");
                }
                if (mf.Count > 0)
                {
                    st.Add(accA + string.Join(",", mf) + "[afinal]");
                    finalA = "[afinal]";
                }
            }
            st.Add(curV + "format=yuv420p[vfinal]");

            string script = string.Join(";\n", st);
            plan.ScriptPath = System.IO.Path.Combine(tempDir, "cutkaro_filter_" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(plan.ScriptPath, script, new UTF8Encoding(false));
            plan.Temps.Add(plan.ScriptPath);

            var sb = new StringBuilder();
            sb.Append("-y -hide_banner -loglevel error -nostdin -progress pipe:1 -nostats ");
            sb.Append(inputs.ToString());
            sb.Append("-filter_complex_script \"" + plan.ScriptPath + "\" -map [vfinal] -map " + finalA + " ");
            if (preview)
                sb.Append("-c:v libx264 -preset ultrafast -crf 30 -pix_fmt yuv420p -c:a aac -b:a 96k -movflags +faststart \"");
            else
                sb.Append("-c:v libx264 -preset veryfast -crf 20 -pix_fmt yuv420p -c:a aac -b:a 192k -movflags +faststart \"");
            sb.Append(outPath + "\"");
            plan.Args = sb.ToString();
            return plan;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using Microsoft.Win32;
using VlcMedia = LibVLCSharp.Shared.Media;
using VlcPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace CutKaroNative
{
    /// <summary>
    /// Step 3: kaatna aasan banaya.
    ///  - Har clip par aawaz ki lehar (chauda = aawaz, patla = chuppi), ffmpeg se
    ///  - Clip ke kinare mouse se kheench kar trim (cursor badal jata hai)
    ///  - Mouse wheel se timeline bada/chhota (Shift+wheel = aage-peeche), upar ki patti kheench kar scrub
    ///  - Auto chuppi kaato (shuru/ant ki chuppi), Undo (Ctrl+Z)
    /// Video ab bhi seedha VLC ki asli surface par chalta hai.
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly LibVLC _libVLC;
        private readonly VlcPlayer[] _pl = new VlcPlayer[2];     // do player: ek chal raha, ek agla clip taiyar rakhta hai
        private int _ai;                                         // abhi kaun sa chal raha hai (0 ya 1)
        private int _preIdx = -1;                                // standby me kaun sa clip taiyar hai
        private readonly System.Windows.Forms.Panel[] _pnl = new System.Windows.Forms.Panel[2];
        private VlcPlayer _mp { get { return _pl[_ai]; } }
        private VlcPlayer Standby { get { return _pl[1 - _ai]; } }
        private readonly List<EditClip> _clips = new List<EditClip>();
        private sealed class Snap
        {
            public List<EditClip> Clips;
            public List<TitleItem> Titles;
        }
        private readonly List<Snap> _undo = new List<Snap>();
        private readonly List<TitleItem> _titles = new List<TitleItem>();
        private int _selTitle = -1;
        private bool _updatingPanel;
        private bool _panelDirty = true;
        private long _loadTick;          // clip kab load hua (TickCount)
        private double _loadOff;         // load karte samay clip ke andar ka shuruaati hissa (seconds)
        private bool _timeRel;           // VLC ka samay clip ke shuru se ginta hai (True) ya poori file se (False)
        private bool _timeModeKnown;
        private MasterSound _master = new MasterSound();
        private readonly Dictionary<string, float[]> _peaks = new Dictionary<string, float[]>();
        private readonly HashSet<string> _peakFail = new HashSet<string>();
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };

        private int _cur = -1;      // jo clip VLC me abhi load hai
        private int _sel = -1;      // timeline par chuna hua clip
        private double _seqNow;     // sequence me abhi ka samay (seconds)
        private bool _advancing;
        private bool _atEnd;
        private Rectangle _playhead;

        // mouse se kaam
        private int _drag;          // 0 = kuch nahi, 1 = baayen kinare se trim, 2 = daayen kinare se trim
        private int _dragIdx;
        private double _dragStartX, _dragIn, _dragOut;
        private bool _scrub;
        private bool _suppressZoom;

        // ffmpeg
        private string _ffmpegPath = "ffmpeg";
        private bool _ffmpegOk;
        private bool _peaksRunning;

        // export
        private bool _exporting;
        private bool _expCancel;
        private Process _expProc;

        public MainWindow()
        {
            InitializeComponent();
            LookBox.ItemsSource = Tables.LookNames;
            TransBox.ItemsSource = Tables.TransNames;
            TitleStyleBox.ItemsSource = Tables.TitleStyleNames;
            MasterPresetBox.ItemsSource = Tables.MasterPresetNames;
            RotBox.ItemsSource = new string[] { "Seedha (0)", "90 degree", "180 degree", "270 degree" };
            Core.Initialize();
            _libVLC = new LibVLC("--file-caching=600");
            _pl[0] = new VlcPlayer(_libVLC);
            _pl[1] = new VlcPlayer(_libVLC);
            // Windows par VLC ki awaaz poore program ki ek hi saajhi awaaz hoti hai (audio session),
            // isliye kisi bhi player ki awaaz 0 NAHI karni: warna poore ऐप ki awaaz band ho jati hai.
            _pl[0].Volume = 80;
            _pl[1].Volume = 80;

            // video ki asli Windows surface: ek hi host ke andar do panel (do player ke liye), jo upar hai wahi dikhta hai
            var host = new System.Windows.Forms.Integration.WindowsFormsHost();
            var root = new System.Windows.Forms.Panel { Dock = System.Windows.Forms.DockStyle.Fill, BackColor = System.Drawing.Color.Black };
            for (int i = 0; i < 2; i++)
            {
                _pnl[i] = new System.Windows.Forms.Panel { Dock = System.Windows.Forms.DockStyle.Fill, BackColor = System.Drawing.Color.Black };
                root.Controls.Add(_pnl[i]);
            }
            _pnl[0].BringToFront();
            host.Child = root;
            VideoCell.Children.Add(host);
            Loaded += (s, e) =>
            {
                _pl[0].Hwnd = _pnl[0].Handle;
                _pl[1].Hwnd = _pnl[1].Handle;
            };

            // EndReached VLC ke apne thread par aata hai; wahan se player ko seedha mat chhuo.
            // Sirf wahi player gina jata hai jo abhi chal raha hai.
            // dhyan: LibVLCSharp "sender" me player nahi, uska event-manager deta hai, isliye sender se pehchaan nahi hoti.
            // Har player ke liye apna number (0 ya 1) pakad kar rakhte hain; sirf wahi gina jata hai jo abhi chal raha hai.
            for (int pi = 0; pi < 2; pi++)
            {
                int playerIndex = pi;
                _pl[playerIndex].EndReached += (s, e) =>
                {
                    ThreadPool.QueueUserWorkItem(_ => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (playerIndex == _ai) AdvanceOnce();
                    })));
                };
            }

            _timer.Tick += (s, e) => UpdateUi();
            _timer.Start();

            Closing += (s, e) =>
            {
                _timer.Stop();
                foreach (var pl in _pl)
                {
                    try { pl.Stop(); } catch { }
                    pl.Dispose();
                }
                _libVLC.Dispose();
            };

            RebuildTimeline();

            Task.Run(() =>
            {
                FindFfmpeg();
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_ffmpegOk) NameText.Text = "ffmpeg nahi mila: aawaz ki lehar nahi dikhegi (ffmpeg PATH me ya ffmpeg.exe app ke saath rakho)";
                    else ComputeAllPeaks();
                }));
            });
        }

        // ---------------------------------------------------------------- helpers

        private static string F(double v)
        {
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static string Fmt(double sec)
        {
            if (sec < 0) sec = 0;
            var ts = TimeSpan.FromSeconds(sec);
            return ((int)ts.TotalMinutes).ToString("00") + ":" + ts.Seconds.ToString("00");
        }

        private static string Natural(string s)
        {
            return Regex.Replace(s, @"\d+", m => m.Value.PadLeft(10, '0'));
        }

        private static Brush Br(string hex)
        {
            return (Brush)new BrushConverter().ConvertFromString(hex);
        }

        private double Total()
        {
            return _clips.Sum(c => c.Len);
        }

        private double ClipStart(int idx)
        {
            double acc = 0;
            for (int i = 0; i < idx && i < _clips.Count; i++) acc += _clips[i].Len;
            return acc;
        }

        private int IndexAt(double t, out double local)
        {
            double acc = 0;
            for (int i = 0; i < _clips.Count; i++)
            {
                double len = _clips[i].Len;
                if (t < acc + len || i == _clips.Count - 1)
                {
                    local = Math.Max(0, Math.Min(len, t - acc));
                    return i;
                }
                acc += len;
            }
            local = 0;
            return -1;
        }

        private void StopPlayer()
        {
            foreach (var pl in _pl)
            {
                try { pl.Stop(); } catch { }
            }
            _cur = -1;
            _atEnd = false;
            _preIdx = -1;
        }

        // ---------------------------------------------------------------- undo

        private void PushUndo()
        {
            _undo.Add(new Snap
            {
                Clips = _clips.Select(c => c.Clone()).ToList(),
                Titles = _titles.Select(t => t.Clone()).ToList()
            });
            if (_undo.Count > 100) _undo.RemoveAt(0);
        }

        private void OnUndo(object sender, RoutedEventArgs e)
        {
            if (_undo.Count == 0) { NameText.Text = "Undo ke liye kuch nahi"; return; }
            var prev = _undo[_undo.Count - 1];
            _undo.RemoveAt(_undo.Count - 1);
            _clips.Clear();
            _clips.AddRange(prev.Clips);
            _titles.Clear();
            _titles.AddRange(prev.Titles);
            RefreshTitleList();
            StopPlayer();
            if (_sel >= _clips.Count) _sel = _clips.Count - 1;
            _seqNow = _sel >= 0 ? ClipStart(_sel) : 0;
            RebuildTimeline();
            NameText.Text = "Undo ho gaya";
        }

        // ---------------------------------------------------------------- playback

        private int VolNow()
        {
            return (int)VolSlider.Value;
        }

        private void PlayInto(VlcPlayer p, EditClip c, double local, bool play)
        {
            using (var media = new VlcMedia(_libVLC, c.Path, FromType.FromPath))
            {
                media.AddOption(":start-time=" + F(c.In + local));
                media.AddOption(":stop-time=" + F(c.Out));
                if (!play) media.AddOption(":start-paused");
                p.Play(media);
            }
        }

        /// <summary>Seedha (naya) load: seek ya play shuru karne par. Agla clip phir standby me taiyar kar deta hai.</summary>
        private void LoadClip(int idx, double local, bool play)
        {
            if (idx < 0 || idx >= _clips.Count) return;
            _cur = idx;
            _advancing = false;
            _atEnd = false;
            _loadTick = Environment.TickCount64;
            _loadOff = local;
            _timeModeKnown = false;
            _timeRel = false;
            try { Standby.Stop(); } catch { }
            _preIdx = -1;
            _pnl[_ai].BringToFront();
            PlayInto(_mp, _clips[idx], local, play);
            _mp.Volume = VolNow();
            _seqNow = ClipStart(idx) + local;
            Preload(idx + 1);
        }

        /// <summary>Agla clip doosre player me pehle se khol kar (pause me) rakhta hai, taaki cut par jhatka na lage.</summary>
        private void Preload(int i)
        {
            _preIdx = -1;
            if (i < 0 || i >= _clips.Count) return;
            var sb = Standby;
            PlayInto(sb, _clips[i], 0, false);   // pause me khulta hai, isliye awaaz nahi aati
            _preIdx = i;
        }

        private void SwapToStandby(int next)
        {
            var nextP = Standby;
            var prevP = _mp;
            nextP.Volume = VolNow();
            nextP.Play();                          // pause se seedha chalu: koi nayi file nahi kholni
            _pnl[1 - _ai].BringToFront();          // naye clip ki surface upar
            _ai = 1 - _ai;
            _cur = next;
            _preIdx = -1;
            _advancing = false;
            _atEnd = false;
            _seqNow = ClipStart(next);
            _loadTick = Environment.TickCount64;
            _loadOff = 0;
            _timeModeKnown = false;
            _timeRel = false;
            // purane player ko peeche band karo (UI ko na roke), phir uske baad wale clip ko taiyar karo
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { prevP.Stop(); } catch { }
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_cur == next) Preload(next + 1);
                }));
            });
        }

        private void AdvanceOnce()
        {
            if (_advancing) return;
            _advancing = true;
            if (_cur >= 0 && _cur + 1 < _clips.Count)
            {
                int next = _cur + 1;
                _sel = next;
                if (_preIdx == next && Standby.State == VLCState.Paused) SwapToStandby(next);
                else LoadClip(next, 0, true);
                RebuildTimeline();
            }
            else
            {
                _atEnd = true;
                try { _mp.Stop(); } catch { }
            }
        }

        private void OnPlayPause(object sender, RoutedEventArgs e)
        {
            if (_clips.Count == 0) return;
            if (_cur < 0 || _atEnd)
            {
                double local;
                int start = _atEnd ? 0 : IndexAt(_seqNow, out local);
                if (start < 0) start = 0;
                double off = 0;
                if (!_atEnd) IndexAt(_seqNow, out off);
                _sel = start;
                LoadClip(start, off, true);
                RebuildTimeline();
                return;
            }
            if (_mp.IsPlaying) _mp.Pause(); else _mp.Play();
        }

        private void OnPrev(object sender, RoutedEventArgs e)
        {
            if (_clips.Count == 0) return;
            int i = Math.Max(0, (_cur < 0 ? _sel : _cur) - 1);
            _sel = i;
            LoadClip(i, 0, _mp.IsPlaying);
            RebuildTimeline();
        }

        private void OnNext(object sender, RoutedEventArgs e)
        {
            if (_clips.Count == 0) return;
            int i = Math.Min(_clips.Count - 1, (_cur < 0 ? _sel : _cur) + 1);
            if (i < 0) i = 0;
            _sel = i;
            LoadClip(i, 0, _mp.IsPlaying);
            RebuildTimeline();
        }

        private void SeekSeq(double t)
        {
            if (_clips.Count == 0) return;
            t = Math.Max(0, Math.Min(Total() - 0.05, t));
            double local;
            int idx = IndexAt(t, out local);
            if (idx < 0) return;
            _sel = idx;
            bool play = _mp.IsPlaying;
            if (idx == _cur && !_atEnd)
            {
                _mp.Time = (long)((_clips[idx].In + local) * 1000.0);
                _seqNow = t;
            }
            else
            {
                LoadClip(idx, local, play);
            }
            RebuildTimeline();
        }

        // ---------------------------------------------------------------- timeline drawing

        private void RebuildTimeline()
        {
            if (Tl == null || Zoom == null) return;
            Tl.Children.Clear();
            _panelDirty = true;
            double pps = Zoom.Value;
            double x = 0;

            for (int i = 0; i < _clips.Count; i++)
            {
                var c = _clips[i];
                double w = Math.Max(3, c.Len * pps);
                if (i > 0 && c.Trans > 0)
                {
                    var mk = new Border
                    {
                        Width = 18, Height = 16, CornerRadius = new CornerRadius(8), Background = Br("#FF6F00"),
                        IsHitTestVisible = false,
                        Child = new TextBlock { Text = "\u21C4", Foreground = Brushes.White, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center }
                    };
                    Canvas.SetLeft(mk, x - 9);
                    Canvas.SetTop(mk, 12);
                    Tl.Children.Add(mk);
                }
                var box = new Border
                {
                    Width = Math.Max(2, w - 1),
                    Height = 62,
                    Background = Br(i == _sel ? "#3D7DB3" : (i % 2 == 0 ? "#35506B" : "#2C4259")),
                    BorderBrush = Br(i == _sel ? "#FFEB3B" : "#0E1318"),
                    BorderThickness = new Thickness(i == _sel ? 2 : 1),
                    CornerRadius = new CornerRadius(3),
                    ClipToBounds = true,
                    IsHitTestVisible = false
                };
                box.Child = new TextBlock
                {
                    Text = ClipLabel(c),
                    Foreground = Brushes.White,
                    FontSize = 11,
                    Margin = new Thickness(4, 1, 2, 2),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Top
                };
                Canvas.SetLeft(box, x);
                Canvas.SetTop(box, 30);
                Tl.Children.Add(box);

                // aawaz ki lehar
                float[] pk;
                if (w >= 6 && _peaks.TryGetValue(c.Path, out pk))
                {
                    var geo = BuildWave(pk, c, pps, w - 2, 44);
                    if (geo != null)
                    {
                        var wp = new System.Windows.Shapes.Path
                        {
                            Data = geo,
                            Fill = Br(i == _sel ? "#DFF3FF" : "#8FC9F0"),
                            IsHitTestVisible = false
                        };
                        Canvas.SetLeft(wp, x + 1);
                        Canvas.SetTop(wp, 46);
                        Tl.Children.Add(wp);
                    }
                }

                x += c.Len * pps;
            }

            // titles ki patti (neeche)
            for (int k = 0; k < _titles.Count; k++)
            {
                var t = _titles[k];
                double tw = Math.Max(8, t.Dur * pps);
                var tb = new Border
                {
                    Width = tw,
                    Height = 20,
                    CornerRadius = new CornerRadius(4),
                    Background = Br(k == _selTitle ? "#FFB300" : "#C77700"),
                    IsHitTestVisible = false,
                    ClipToBounds = true,
                    Child = new TextBlock { Text = "T  " + (t.Text ?? "").Replace("\r", " ").Replace("\n", " "), Foreground = Brushes.White, FontSize = 11, Margin = new Thickness(4, 1, 2, 1), TextTrimming = TextTrimming.CharacterEllipsis }
                };
                Canvas.SetLeft(tb, t.Start * pps);
                Canvas.SetTop(tb, 96);
                Tl.Children.Add(tb);
            }

            // samay ki patti (ruler)
            double step = 300;
            foreach (double cand in new double[] { 1, 2, 5, 10, 15, 30, 60, 120, 300 })
            {
                if (cand * pps >= 60) { step = cand; break; }
            }
            for (double s = 0; s <= x / pps + step; s += step)
            {
                var tick = new Rectangle { Width = 1, Height = 10, Fill = Br("#8899AA"), IsHitTestVisible = false };
                Canvas.SetLeft(tick, s * pps);
                Canvas.SetTop(tick, 18);
                Tl.Children.Add(tick);
                var lab = new TextBlock { Text = Fmt(s), Foreground = Br("#8899AA"), FontSize = 10, IsHitTestVisible = false };
                Canvas.SetLeft(lab, s * pps + 3);
                Canvas.SetTop(lab, 2);
                Tl.Children.Add(lab);
            }

            Tl.Width = Math.Max(x + 300, 800);

            _playhead = new Rectangle { Width = 2, Height = 122, Fill = Brushes.Red, IsHitTestVisible = false };
            Tl.Children.Add(_playhead);
            UpdatePlayhead(false);
        }

        /// <summary>Clip ke hisse ki aawaz ki lehar: chauda = aawaz, patla = chuppi.</summary>
        private static StreamGeometry BuildWave(float[] pk, EditClip c, double pps, double width, double height)
        {
            int cols = (int)Math.Max(1, Math.Floor(width));
            int stepPx = cols > 3000 ? (int)Math.Ceiling(cols / 3000.0) : 1;
            double mid = height / 2.0;
            var top = new List<Point>();
            var bot = new List<Point>();
            for (int px = 0; px < cols; px += stepPx)
            {
                double t0 = c.In + px / pps;
                double t1 = c.In + (px + stepPx) / pps;
                int b0 = (int)(t0 * 100.0);
                int b1 = (int)(t1 * 100.0);
                if (b0 >= pk.Length) break;
                if (b1 >= pk.Length) b1 = pk.Length - 1;
                if (b1 < b0) b1 = b0;
                float m = 0;
                for (int b = b0; b <= b1; b++) if (pk[b] > m) m = pk[b];
                double a = Math.Min(1.0, m * 3.0);
                double h = Math.Max(0.6, a * mid);
                top.Add(new Point(px, mid - h));
                bot.Add(new Point(px, mid + h));
            }
            if (top.Count < 2) return null;
            bot.Reverse();
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(top[0], true, true);
                ctx.PolyLineTo(top.Skip(1).ToList(), true, false);
                ctx.PolyLineTo(bot, true, false);
            }
            g.Freeze();
            return g;
        }

        private void UpdatePlayhead(bool follow)
        {
            if (_playhead == null || Zoom == null) return;
            double px = _seqNow * Zoom.Value;
            Canvas.SetLeft(_playhead, px);
            if (follow)
            {
                double off = TlScroll.HorizontalOffset;
                double vw = TlScroll.ViewportWidth;
                if (px > off + vw - 30 || px < off)
                    TlScroll.ScrollToHorizontalOffset(Math.Max(0, px - vw * 0.2));
            }
        }

        // ---------------------------------------------------------------- mouse on timeline

        /// <summary>Mouse clip ke kinare ke paas hai? 1 = baayen kinara, 2 = daayen kinara, 0 = nahi.</summary>
        private int EdgeAt(double mx, double my, out int idx)
        {
            idx = -1;
            if (my < 30 || my > 92) return 0;
            double pps = Zoom.Value;
            double x = 0;
            for (int i = 0; i < _clips.Count; i++)
            {
                double x0 = x;
                double x1 = x + _clips[i].Len * pps;
                if (mx <= x1 && x1 - mx <= 6) { idx = i; return 2; }
                if (mx >= x0 && mx - x0 <= 6) { idx = i; return 1; }
                x = x1;
            }
            return 0;
        }

        private void TlDown(object sender, MouseButtonEventArgs e)
        {
            var p = e.GetPosition(Tl);
            double pps = Zoom.Value;
            if (p.Y < 28)
            {
                // upar ki patti: kheenchkar scrub
                _scrub = true;
                _seqNow = Math.Max(0, Math.Min(Total(), p.X / pps));
                UpdatePlayhead(false);
                Tl.CaptureMouse();
                return;
            }
            if (p.Y >= 94)
            {
                double tt = p.X / pps;
                for (int k = 0; k < _titles.Count; k++)
                {
                    if (tt >= _titles[k].Start && tt <= _titles[k].Start + _titles[k].Dur)
                    {
                        _selTitle = k;
                        TitleList.SelectedIndex = k;
                        RebuildTimeline();
                        return;
                    }
                }
                SeekSeq(tt);
                return;
            }
            int idx;
            int edge = EdgeAt(p.X, p.Y, out idx);
            if (edge != 0)
            {
                PushUndo();
                if (_mp.IsPlaying) _mp.Pause();
                _drag = edge;
                _dragIdx = idx;
                _dragStartX = p.X;
                _dragIn = _clips[idx].In;
                _dragOut = _clips[idx].Out;
                _sel = idx;
                Tl.CaptureMouse();
                return;
            }
            SeekSeq(p.X / pps);
        }

        private void TlMove(object sender, MouseEventArgs e)
        {
            var p = e.GetPosition(Tl);
            double pps = Zoom.Value;
            if (_scrub)
            {
                _seqNow = Math.Max(0, Math.Min(Total(), p.X / pps));
                UpdatePlayhead(false);
                return;
            }
            if (_drag != 0)
            {
                var c = _clips[_dragIdx];
                double dt = (p.X - _dragStartX) / pps;
                if (_drag == 1) c.In = Math.Max(0, Math.Min(_dragOut - 0.1, _dragIn + dt));
                else c.Out = Math.Max(_dragIn + 0.1, Math.Min(c.Src, _dragOut + dt));
                _cur = -1;
                RebuildTimeline();
                NameText.Text = c.Name + "   In " + F(c.In) + "s   Out " + F(c.Out) + "s   Lambai " + F(c.Len) + "s";
                return;
            }
            int idx;
            int edge = EdgeAt(p.X, p.Y, out idx);
            Tl.Cursor = p.Y < 28 ? Cursors.Hand : (edge != 0 ? Cursors.SizeWE : Cursors.Arrow);
        }

        private void TlUp(object sender, MouseButtonEventArgs e)
        {
            if (_scrub)
            {
                _scrub = false;
                Tl.ReleaseMouseCapture();
                SeekSeq(_seqNow);
                return;
            }
            if (_drag != 0)
            {
                _drag = 0;
                Tl.ReleaseMouseCapture();
                _atEnd = false;
                _seqNow = ClipStart(_dragIdx);
                RebuildTimeline();
            }
        }

        private void TlLeave(object sender, MouseEventArgs e)
        {
            if (_drag == 0 && !_scrub) Tl.Cursor = Cursors.Arrow;
        }

        /// <summary>Wheel = zoom (mouse ke neeche ka samay wahin tikta hai); Shift+wheel = aage-peeche.</summary>
        private void OnTlWheel(object sender, MouseWheelEventArgs e)
        {
            if (Keyboard.Modifiers == ModifierKeys.Shift)
            {
                TlScroll.ScrollToHorizontalOffset(TlScroll.HorizontalOffset - e.Delta);
                e.Handled = true;
                return;
            }
            double mouseX = e.GetPosition(TlScroll).X;
            double tUnder = (TlScroll.HorizontalOffset + mouseX) / Zoom.Value;
            double f = e.Delta > 0 ? 1.2 : 1.0 / 1.2;
            double nz = Math.Max(Zoom.Minimum, Math.Min(Zoom.Maximum, Zoom.Value * f));
            _suppressZoom = true;
            Zoom.Value = nz;
            _suppressZoom = false;
            RebuildTimeline();
            TlScroll.UpdateLayout();
            TlScroll.ScrollToHorizontalOffset(Math.Max(0, tUnder * nz - mouseX));
            e.Handled = true;
        }

        private void OnZoom(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppressZoom) return;
            RebuildTimeline();
        }

        // ---------------------------------------------------------------- editing

        private async void OnAdd(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Multiselect = true,
                Filter = "Video|*.mp4;*.mov;*.mkv;*.avi;*.webm|All files|*.*"
            };
            if (dlg.ShowDialog() != true) return;
            var files = dlg.FileNames.OrderBy(f => Natural(f), StringComparer.OrdinalIgnoreCase).ToArray();
            NameText.Text = "Files padh raha hun...";
            PushUndo();
            int added = 0;
            foreach (var f in files)
            {
                double dur = await GetDuration(f);
                if (dur <= 0.2) continue;
                _clips.Add(new EditClip
                {
                    Path = f,
                    Name = System.IO.Path.GetFileName(f),
                    Src = dur,
                    In = 0,
                    Out = dur
                });
                added++;
            }
            if (_sel < 0 && _clips.Count > 0) _sel = 0;
            RebuildTimeline();
            NameText.Text = added + " clip jude. Kul " + _clips.Count + " clip, " + Fmt(Total());
            ComputeAllPeaks();
        }

        private async Task<double> GetDuration(string path)
        {
            try
            {
                using (var m = new VlcMedia(_libVLC, path, FromType.FromPath))
                {
                    await m.Parse(MediaParseOptions.ParseLocal);
                    return m.Duration / 1000.0;
                }
            }
            catch
            {
                return 0;
            }
        }

        private void OnSplit(object sender, RoutedEventArgs e)
        {
            if (_clips.Count == 0) return;
            double local;
            int idx = IndexAt(_seqNow, out local);
            if (idx < 0) return;
            var c = _clips[idx];
            if (local < 0.2 || local > c.Len - 0.2) return;
            PushUndo();
            var b = c.Clone();
            b.In = c.In + local;
            b.Trans = 0;                 // doosre hisse ke aage transition nahi
            c.Out = c.In + local;
            _clips.Insert(idx + 1, b);
            if (_cur > idx) _cur++;
            _sel = idx + 1;
            RebuildTimeline();
        }

        private void OnDelete(object sender, RoutedEventArgs e)
        {
            if (_sel < 0 || _sel >= _clips.Count) return;
            PushUndo();
            _clips.RemoveAt(_sel);
            StopPlayer();
            if (_sel >= _clips.Count) _sel = _clips.Count - 1;
            _seqNow = _sel >= 0 ? ClipStart(_sel) : 0;
            RebuildTimeline();
        }

        private void OnMoveLeft(object sender, RoutedEventArgs e)
        {
            MoveSelected(-1);
        }

        private void OnMoveRight(object sender, RoutedEventArgs e)
        {
            MoveSelected(1);
        }

        private void MoveSelected(int dir)
        {
            int j = _sel + dir;
            if (_sel < 0 || j < 0 || j >= _clips.Count) return;
            PushUndo();
            var tmp = _clips[_sel];
            _clips[_sel] = _clips[j];
            _clips[j] = tmp;
            _sel = j;
            StopPlayer();
            _seqNow = ClipStart(_sel);
            RebuildTimeline();
        }

        // ---------------------------------------------------------------- auto chuppi kaato

        private int AutoTrim(EditClip c, float[] pk)
        {
            float thr = (float)(SilSlider.Value / 100.0);
            int b0 = Math.Max(0, (int)(c.In * 100.0));
            int b1 = Math.Min(pk.Length - 1, (int)(c.Out * 100.0));
            int first = -1, last = -1;
            for (int b = b0; b <= b1; b++)
            {
                if (pk[b] > thr)
                {
                    if (first < 0) first = b;
                    last = b;
                }
            }
            if (first < 0) return 2; // poori clip chuppi
            double newIn = Math.Max(c.In, first / 100.0 - 0.12);
            double newOut = Math.Min(c.Out, (last + 1) / 100.0 + 0.25);
            if (newOut - newIn < 0.3) return 0;
            bool changed = newIn > c.In + 0.01 || newOut < c.Out - 0.01;
            c.In = newIn;
            c.Out = newOut;
            return changed ? 1 : 0;
        }

        private void ApplyAutoTrim(int[] idxs)
        {
            if (!_ffmpegOk) { NameText.Text = "Auto chuppi ke liye ffmpeg chahiye (nahi mila)"; return; }
            if (idxs.Length == 0) { NameText.Text = "Pehle koi clip chuno"; return; }
            PushUndo();
            int changed = 0, noPeaks = 0, silent = 0;
            foreach (int i in idxs)
            {
                var c = _clips[i];
                float[] pk;
                if (!_peaks.TryGetValue(c.Path, out pk)) { noPeaks++; continue; }
                int r = AutoTrim(c, pk);
                if (r == 1) changed++;
                else if (r == 2) silent++;
            }
            StopPlayer();
            _seqNow = _sel >= 0 ? ClipStart(_sel) : 0;
            RebuildTimeline();
            NameText.Text = changed + " clip ki chuppi kati" + (silent > 0 ? ", " + silent + " clip poori chuppi (chhodi)" : "")
                + (noPeaks > 0 ? ", " + noPeaks + " ki lehar abhi ban rahi hai (thodi der baad dobara)" : "")
                + ".  Galat lage to Undo (Ctrl+Z).";
        }

        private void OnAutoTrimSel(object sender, RoutedEventArgs e)
        {
            ApplyAutoTrim(_sel >= 0 && _sel < _clips.Count ? new int[] { _sel } : new int[0]);
        }

        private void OnAutoTrimAll(object sender, RoutedEventArgs e)
        {
            ApplyAutoTrim(Enumerable.Range(0, _clips.Count).ToArray());
        }

        // ---------------------------------------------------------------- aawaz ki lehar (ffmpeg)

        private void FindFfmpeg()
        {
            var cands = new List<string>();
            string local = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe");
            if (File.Exists(local)) cands.Add(local);
            cands.Add("ffmpeg");
            foreach (var c in cands)
            {
                try
                {
                    var psi = new ProcessStartInfo(c, "-version")
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    using (var p = Process.Start(psi))
                    {
                        p.StandardOutput.ReadToEnd();
                        p.WaitForExit(3000);
                        if (p.ExitCode == 0)
                        {
                            _ffmpegPath = c;
                            _ffmpegOk = true;
                            return;
                        }
                    }
                }
                catch
                {
                }
            }
        }

        private async void ComputeAllPeaks()
        {
            if (_peaksRunning || !_ffmpegOk) return;
            _peaksRunning = true;
            try
            {
                while (true)
                {
                    string next = _clips.Select(c => c.Path).FirstOrDefault(p => !_peaks.ContainsKey(p) && !_peakFail.Contains(p));
                    if (next == null) break;
                    float[] pk = await Task.Run(() => ComputePeaksSync(next));
                    if (pk == null) _peakFail.Add(next); else _peaks[next] = pk;
                    RebuildTimeline();
                }
            }
            finally
            {
                _peaksRunning = false;
            }
        }

        /// <summary>Har 10 ms ka sabse bada aawaz-star (0..1). ffmpeg se 8 kHz mono nikalta hai.</summary>
        private float[] ComputePeaksSync(string path)
        {
            try
            {
                var psi = new ProcessStartInfo(_ffmpegPath, "-v error -nostdin -i \"" + path + "\" -vn -ac 1 -ar 8000 -f s16le -")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    p.ErrorDataReceived += (s, e) => { };
                    p.BeginErrorReadLine();
                    byte[] data;
                    using (var ms = new MemoryStream())
                    {
                        p.StandardOutput.BaseStream.CopyTo(ms);
                        data = ms.ToArray();
                    }
                    p.WaitForExit(3000);
                    int n = data.Length / 2;
                    int bins = n / 80; // 8000 Hz par 80 sample = 10 ms
                    if (bins <= 0) return null;
                    var res = new float[bins];
                    for (int b = 0; b < bins; b++)
                    {
                        int m = 0;
                        for (int k = 0; k < 80; k++)
                        {
                            int i = (b * 80 + k) * 2;
                            int v = (short)(data[i] | (data[i + 1] << 8));
                            if (v < 0) v = -v;
                            if (v > m) m = v;
                        }
                        res[b] = m / 32768f;
                    }
                    return res;
                }
            }
            catch
            {
                return null;
            }
        }

        // ---------------------------------------------------------------- export (ffmpeg)

        private bool HasAudioStream(string path)
        {
            try
            {
                var psi = new ProcessStartInfo(_ffmpegPath, "-hide_banner -i \"" + path + "\"")
                {
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    var drain = p.StandardOutput.ReadToEndAsync();
                    string err = p.StandardError.ReadToEnd();
                    p.WaitForExit(5000);
                    return err.Contains("Audio:");
                }
            }
            catch
            {
                return true;
            }
        }

        private async void OnExport(object sender, RoutedEventArgs e)
        {
            await DoExport(false);
        }

        private async void OnPreviewFx(object sender, RoutedEventArgs e)
        {
            await DoExport(true);
        }

        /// <summary>preview = true: chhota (360p) fast video bana kar aapke default player me kholta hai.</summary>
        private async Task DoExport(bool preview)
        {
            if (_exporting) return;
            if (_clips.Count == 0) { NameText.Text = "Pehle clips jodo"; return; }
            if (!_ffmpegOk) { NameText.Text = "Export ke liye ffmpeg chahiye (nahi mila)"; return; }

            int fmt = FmtBox.SelectedIndex < 0 ? 0 : FmtBox.SelectedIndex;
            int fit = FitBox.SelectedIndex < 0 ? 2 : FitBox.SelectedIndex;
            int W = fmt == 1 ? 1080 : 1920;
            int H = fmt == 0 ? 1080 : (fmt == 1 ? 1920 : 1080);
            if (fmt == 2) W = 1080;
            if (preview)
            {
                W = Math.Max(2, W / 3 / 2 * 2);
                H = Math.Max(2, H / 3 / 2 * 2);
            }

            string outPath;
            if (preview)
            {
                outPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                    "cutkaro_preview_" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".mp4");
            }
            else
            {
                var dlg = new SaveFileDialog
                {
                    Filter = "MP4 video|*.mp4",
                    DefaultExt = ".mp4",
                    FileName = "CutKaro_" + (fmt == 0 ? "16x9" : (fmt == 1 ? "9x16" : "1x1")) + ".mp4"
                };
                if (dlg.ShowDialog() != true) return;
                outPath = dlg.FileName;
            }

            try { _mp.Pause(); } catch { }

            List<EditClip> clips;
            List<TitleItem> titles;
            if (preview && PrevSelCk.IsChecked == true && _sel >= 0 && _sel < _clips.Count)
            {
                var one = _clips[_sel].Clone();
                one.Trans = 0;
                clips = new List<EditClip> { one };
                titles = new List<TitleItem>();
            }
            else
            {
                clips = _clips.Select(c => c.Clone()).ToList();
                titles = _titles.Select(t => t.Clone()).ToList();
            }

            _exporting = true;
            _expCancel = false;
            CancelBtn.IsEnabled = true;
            ExpBar.Value = 0;
            ExpText.Text = "Taiyari...";
            ExportPlan plan = null;
            try
            {
                var hasAudio = new Dictionary<string, bool>();
                foreach (var p in clips.Select(c => c.Path).Distinct().ToList())
                {
                    string pp = p;
                    hasAudio[pp] = await Task.Run(() => HasAudioStream(pp));
                }

                plan = ExportBuilder.Build(clips, titles, hasAudio, W, H, fit, preview, outPath, System.IO.Path.GetTempPath(), _master);
                if (plan.Args.Length > 30000)
                {
                    NameText.Text = "Bahut zyada clip hain (" + clips.Count + "): do hisson me export karo.";
                    return;
                }

                double total = plan.TotalSec;
                bool ok = false;
                string errText = "";
                var sw = Stopwatch.StartNew();
                string args = plan.Args;
                await Task.Run(() =>
                {
                    var psi = new ProcessStartInfo(_ffmpegPath, args)
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    var errSb = new StringBuilder();
                    using (var p = Process.Start(psi))
                    {
                        _expProc = p;
                        p.ErrorDataReceived += (s2, e2) =>
                        {
                            if (e2.Data != null && errSb.Length < 4000) errSb.AppendLine(e2.Data);
                        };
                        p.BeginErrorReadLine();
                        string line;
                        while ((line = p.StandardOutput.ReadLine()) != null)
                        {
                            long us = -1;
                            if (line.StartsWith("out_time_us=")) long.TryParse(line.Substring(12), out us);
                            else if (line.StartsWith("out_time_ms=")) long.TryParse(line.Substring(12), out us);
                            if (us >= 0 && total > 0)
                            {
                                double done = us / 1000000.0;
                                double frac = Math.Max(0, Math.Min(1, done / total));
                                double el = sw.Elapsed.TotalSeconds;
                                string eta = frac > 0.02 ? ("  ~" + Fmt(el / frac - el) + " baaki") : "";
                                Dispatcher.BeginInvoke(new Action(() =>
                                {
                                    ExpBar.Value = frac * 100.0;
                                    ExpText.Text = ((int)(frac * 100)) + "%" + eta;
                                }));
                            }
                        }
                        p.WaitForExit();
                        ok = p.ExitCode == 0 && !_expCancel;
                        errText = errSb.ToString();
                    }
                });

                if (_expCancel)
                {
                    try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
                    ExpText.Text = "Cancel ho gaya";
                    NameText.Text = "Cancel kiya";
                }
                else if (ok)
                {
                    ExpBar.Value = 100;
                    if (preview)
                    {
                        ExpText.Text = "Preview taiyar (" + Fmt(sw.Elapsed.TotalSeconds) + " lage)";
                        NameText.Text = "Effects preview aapke player me khul raha hai";
                        try { Process.Start(new ProcessStartInfo(outPath) { UseShellExecute = true }); } catch { }
                    }
                    else
                    {
                        ExpText.Text = "Ho gaya!  (" + Fmt(sw.Elapsed.TotalSeconds) + " lage)";
                        NameText.Text = "Export ho gaya: " + outPath;
                        try { Process.Start("explorer.exe", "/select,\"" + outPath + "\""); } catch { }
                    }
                }
                else
                {
                    ExpText.Text = "Fail";
                    string shortErr = errText.Length > 500 ? errText.Substring(errText.Length - 500) : errText;
                    NameText.Text = "Fail: " + shortErr.Replace("\r", " ").Replace("\n", " ");
                }
            }
            catch (Exception ex)
            {
                ExpText.Text = "Fail";
                NameText.Text = "Fail: " + ex.Message;
            }
            finally
            {
                _exporting = false;
                _expProc = null;
                CancelBtn.IsEnabled = false;
                if (plan != null)
                {
                    foreach (var f in plan.Temps) { try { File.Delete(f); } catch { } }
                }
            }
        }

        private void OnExportToggle(object sender, RoutedEventArgs e)
        {
            ExportPanel.Visibility = ExportPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        }

        private void OnCancelExport(object sender, RoutedEventArgs e)
        {
            _expCancel = true;
            try { if (_expProc != null && !_expProc.HasExited) _expProc.Kill(); } catch { }
        }

        // ---------------------------------------------------------------- save / load / keys

        private void OnSave(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog { Filter = "CutKaro project|*.cutkaro2", DefaultExt = ".cutkaro2" };
            if (dlg.ShowDialog() != true) return;
            var dto = new ProjectDto();
            foreach (var c in _clips)
                dto.Clips.Add(new ClipDto
                {
                    Path = c.Path, Src = c.Src, In = c.In, Out = c.Out, Speed = c.Speed, Vol = c.Vol, Mute = c.Mute,
                    Look = c.Look, LookK = c.LookK, Zoom = c.Zoom, Rot = c.Rot, Flip = c.Flip, Mask = c.Mask, Trans = c.Trans,
                    FadeIn = c.FadeIn, FadeOut = c.FadeOut, Lut = c.Lut
                });
            dto.Master = _master;
            foreach (var t in _titles)
                dto.Titles.Add(new TitleDto { Text = t.Text, Start = t.Start, Dur = t.Dur, Style = t.Style });
            File.WriteAllText(dlg.FileName, JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true }));
            NameText.Text = "Save ho gaya: " + dlg.FileName;
        }

        private void OnLoad(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Filter = "CutKaro project|*.cutkaro2" };
            if (dlg.ShowDialog() != true) return;
            ProjectDto dto;
            try
            {
                dto = JsonSerializer.Deserialize<ProjectDto>(File.ReadAllText(dlg.FileName));
            }
            catch (Exception ex)
            {
                NameText.Text = "Load nahi hua: " + ex.Message;
                return;
            }
            if (dto == null) return;
            StopPlayer();
            _undo.Clear();
            _clips.Clear();
            _titles.Clear();
            int missing = 0;
            foreach (var d in dto.Clips)
            {
                if (!File.Exists(d.Path)) { missing++; continue; }
                _clips.Add(new EditClip
                {
                    Path = d.Path,
                    Name = System.IO.Path.GetFileName(d.Path),
                    Src = d.Src, In = d.In, Out = d.Out,
                    Speed = d.Speed <= 0 ? 1.0 : d.Speed, Vol = d.Vol, Mute = d.Mute,
                    Look = d.Look, LookK = d.LookK, Zoom = d.Zoom < 1 ? 1.0 : d.Zoom,
                    Rot = d.Rot, Flip = d.Flip, Mask = d.Mask, Trans = d.Trans,
                    FadeIn = d.FadeIn, FadeOut = d.FadeOut, Lut = d.Lut
                });
            }
            if (dto.Titles != null)
                foreach (var t in dto.Titles)
                    _titles.Add(new TitleItem { Text = t.Text, Start = t.Start, Dur = t.Dur, Style = t.Style });
            if (dto.Master != null) _master = dto.Master;
            RefreshMasterUi();
            _sel = _clips.Count > 0 ? 0 : -1;
            _selTitle = -1;
            _seqNow = 0;
            RefreshTitleList();
            RebuildTimeline();
            NameText.Text = "Load ho gaya: " + _clips.Count + " clip" + (missing > 0 ? " (" + missing + " file nahi mili)" : "");
            ComputeAllPeaks();
        }

        // ---------------------------------------------------------------- clip ka panel (daayen taraf) + titles

        private static string ClipLabel(EditClip c)
        {
            string s = c.Name + "  " + Fmt(c.Len);
            if (Math.Abs(c.Speed - 1.0) > 0.001) s += "  x" + c.Speed.ToString("0.##", CultureInfo.InvariantCulture);
            if (c.Mute) s += "  \U0001F507";
            if (c.Look > 0) s += "  \U0001F3A8";
            if (c.Mask == 1) s += "  \u25EF";
            return s;
        }

        private void UpdatePanelLabels()
        {
            SpeedTx.Text = SpeedSl.Value.ToString("0.00", CultureInfo.InvariantCulture) + "x";
            LookKTx.Text = ((int)Math.Round(LookKSl.Value * 100)) + "%";
            ClipZoomTx.Text = ClipZoomSl.Value.ToString("0.00", CultureInfo.InvariantCulture) + "x";
            FadeInTx.Text = FadeInSl.Value.ToString("0.0", CultureInfo.InvariantCulture) + "s";
            FadeOutTx.Text = FadeOutSl.Value.ToString("0.0", CultureInfo.InvariantCulture) + "s";
        }

        private void RefreshPanel()
        {
            _updatingPanel = true;
            try
            {
                bool has = _sel >= 0 && _sel < _clips.Count;
                PanelBody.IsEnabled = has;
                if (!has)
                {
                    PanelTitle.Text = "Clip chuno";
                    return;
                }
                var c = _clips[_sel];
                PanelTitle.Text = (_sel + 1) + "/" + _clips.Count + "   " + c.Name;
                SpeedSl.Value = c.Speed;
                ClipVolSl.Value = c.Vol;
                MuteCk.IsChecked = c.Mute;
                LookBox.SelectedIndex = c.Look;
                LookKSl.Value = c.LookK;
                ClipZoomSl.Value = c.Zoom;
                FadeInSl.Value = c.FadeIn;
                FadeOutSl.Value = c.FadeOut;
                LutTx.Text = string.IsNullOrEmpty(c.Lut) ? "LUT nahi" : System.IO.Path.GetFileName(c.Lut);
                RotBox.SelectedIndex = Math.Max(0, Math.Min(3, c.Rot / 90));
                FlipCk.IsChecked = c.Flip;
                MaskCk.IsChecked = c.Mask == 1;
                TransBox.IsEnabled = _sel > 0;
                TransBox.SelectedIndex = c.Trans;
                UpdatePanelLabels();
            }
            finally
            {
                _updatingPanel = false;
            }
        }

        private void ApplyPanel()
        {
            if (_updatingPanel) return;
            if (_sel < 0 || _sel >= _clips.Count) return;
            var c = _clips[_sel];
            c.Speed = Math.Max(0.25, Math.Round(SpeedSl.Value * 20.0) / 20.0);
            c.Vol = ClipVolSl.Value;
            c.Mute = MuteCk.IsChecked == true;
            c.Look = Math.Max(0, LookBox.SelectedIndex);
            c.LookK = LookKSl.Value;
            c.Zoom = ClipZoomSl.Value;
            c.FadeIn = Math.Round(FadeInSl.Value * 10.0) / 10.0;
            c.FadeOut = Math.Round(FadeOutSl.Value * 10.0) / 10.0;
            c.Rot = Math.Max(0, RotBox.SelectedIndex) * 90;
            c.Flip = FlipCk.IsChecked == true;
            c.Mask = MaskCk.IsChecked == true ? 1 : 0;
            c.Trans = _sel > 0 ? Math.Max(0, TransBox.SelectedIndex) : 0;
            UpdatePanelLabels();
            RebuildTimeline();
            _panelDirty = false;
        }

        private void OnPanelSlider(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            ApplyPanel();
        }

        private void OnPanelCombo(object sender, SelectionChangedEventArgs e)
        {
            ApplyPanel();
        }

        private void OnPanelCheck(object sender, RoutedEventArgs e)
        {
            ApplyPanel();
        }

        private void OnLookAll(object sender, RoutedEventArgs e)
        {
            if (_sel < 0 || _sel >= _clips.Count) return;
            PushUndo();
            var src = _clips[_sel];
            foreach (var c in _clips) { c.Look = src.Look; c.LookK = src.LookK; }
            RebuildTimeline();
            NameText.Text = "Yahi Look sab " + _clips.Count + " clips par laga diya";
        }

        private void OnTransAll(object sender, RoutedEventArgs e)
        {
            if (_sel < 0 || _sel >= _clips.Count) return;
            PushUndo();
            int t = _clips[_sel].Trans;
            for (int i = 1; i < _clips.Count; i++) _clips[i].Trans = t;
            RebuildTimeline();
            NameText.Text = "Yahi transition sab cuts par laga diya";
        }

        private void RefreshTitleList()
        {
            _updatingPanel = true;
            try
            {
                int keep = _selTitle;
                TitleList.Items.Clear();
                foreach (var t in _titles)
                {
                    string txt = (t.Text ?? "").Replace("\r", " ").Replace("\n", " ");
                    if (txt.Length > 22) txt = txt.Substring(0, 22) + "...";
                    TitleList.Items.Add(Fmt(t.Start) + "   " + txt);
                }
                if (keep >= 0 && keep < _titles.Count) TitleList.SelectedIndex = keep;
            }
            finally
            {
                _updatingPanel = false;
            }
        }

        private void OnAddTitle(object sender, RoutedEventArgs e)
        {
            string txt = TitleText.Text;
            if (string.IsNullOrWhiteSpace(txt)) { NameText.Text = "Pehle title ka likha hua daalo"; return; }
            double dur;
            if (!double.TryParse((TitleDur.Text ?? "").Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out dur) || dur < 0.5)
                dur = 3;
            PushUndo();
            _titles.Add(new TitleItem { Text = txt.Trim(), Start = _seqNow, Dur = dur, Style = Math.Max(0, TitleStyleBox.SelectedIndex) });
            _selTitle = _titles.Count - 1;
            RefreshTitleList();
            RebuildTimeline();
            NameText.Text = "Title jud gaya (" + Fmt(_seqNow) + " par, " + F(dur) + " sec)";
        }

        private void OnDelTitle(object sender, RoutedEventArgs e)
        {
            if (_selTitle < 0 || _selTitle >= _titles.Count) { NameText.Text = "Pehle list se title chuno"; return; }
            PushUndo();
            _titles.RemoveAt(_selTitle);
            _selTitle = -1;
            RefreshTitleList();
            RebuildTimeline();
        }

        private void OnTitleSel(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingPanel) return;
            _selTitle = TitleList.SelectedIndex;
            RebuildTimeline();
        }

        // ---------------------------------------------------------------- naye kaam: copy, baayen/daayen hatao, LUT, Master Sound

        private void CutSide(bool left)
        {
            if (_clips.Count == 0) return;
            double local;
            int idx = IndexAt(_seqNow, out local);
            if (idx < 0) return;
            var c = _clips[idx];
            if (local < 0.1 || local > c.Len - 0.1) { NameText.Text = "Lal lakeer clip ke beech me rakho"; return; }
            PushUndo();
            if (left)
            {
                c.In += local;
                _seqNow = ClipStart(idx);
            }
            else
            {
                c.Out = c.In + local;
                _seqNow = ClipStart(idx) + c.Len;
            }
            _sel = idx;
            StopPlayer();
            RebuildTimeline();
        }

        private void OnDelLeft(object sender, RoutedEventArgs e)
        {
            CutSide(true);
        }

        private void OnDelRight(object sender, RoutedEventArgs e)
        {
            CutSide(false);
        }

        private void OnCopyClip(object sender, RoutedEventArgs e)
        {
            if (_sel < 0 || _sel >= _clips.Count) return;
            PushUndo();
            var b = _clips[_sel].Clone();
            b.Trans = 0;
            _clips.Insert(_sel + 1, b);
            _sel++;
            StopPlayer();
            _seqNow = ClipStart(_sel);
            RebuildTimeline();
        }

        private void OnLutPick(object sender, RoutedEventArgs e)
        {
            if (_sel < 0 || _sel >= _clips.Count) return;
            var dlg = new OpenFileDialog { Filter = "LUT (.cube)|*.cube|All files|*.*" };
            if (dlg.ShowDialog() != true) return;
            PushUndo();
            _clips[_sel].Lut = dlg.FileName;
            RebuildTimeline();
            NameText.Text = "LUT laga: " + System.IO.Path.GetFileName(dlg.FileName) + " (Effects Preview me dikhega)";
        }

        private void OnLutClear(object sender, RoutedEventArgs e)
        {
            if (_sel < 0 || _sel >= _clips.Count) return;
            PushUndo();
            _clips[_sel].Lut = null;
            RebuildTimeline();
        }

        private void OnLutAll(object sender, RoutedEventArgs e)
        {
            if (_sel < 0 || _sel >= _clips.Count) return;
            PushUndo();
            string lut = _clips[_sel].Lut;
            foreach (var c in _clips) c.Lut = lut;
            RebuildTimeline();
            NameText.Text = "Yahi LUT sab " + _clips.Count + " clips par laga diya";
        }

        private void UpdateMasterLabels()
        {
            MBassTx.Text = MBassSl.Value.ToString("0.0", CultureInfo.InvariantCulture) + " dB";
            MTrebleTx.Text = MTrebleSl.Value.ToString("0.0", CultureInfo.InvariantCulture) + " dB";
            MClarityTx.Text = MClaritySl.Value.ToString("0.0", CultureInfo.InvariantCulture) + " dB";
            MEchoTx.Text = MEchoSl.Value.ToString("0.00", CultureInfo.InvariantCulture);
        }

        private void RefreshMasterUi()
        {
            _updatingPanel = true;
            try
            {
                MBassSl.Value = _master.Bass;
                MTrebleSl.Value = _master.Treble;
                MClaritySl.Value = _master.Clarity;
                MEchoSl.Value = _master.Echo;
                MLoudCk.IsChecked = _master.Loud;
                UpdateMasterLabels();
            }
            finally
            {
                _updatingPanel = false;
            }
        }

        private void ReadMaster()
        {
            _master.Bass = MBassSl.Value;
            _master.Treble = MTrebleSl.Value;
            _master.Clarity = MClaritySl.Value;
            _master.Echo = MEchoSl.Value;
            _master.Loud = MLoudCk.IsChecked == true;
            UpdateMasterLabels();
        }

        private void OnMasterSlider(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_updatingPanel) return;
            ReadMaster();
        }

        private void OnMasterCheck(object sender, RoutedEventArgs e)
        {
            if (_updatingPanel) return;
            ReadMaster();
        }

        private void OnMasterPreset(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingPanel) return;
            int i = MasterPresetBox.SelectedIndex;
            if (i < 0 || i >= Tables.MasterPresets.Length) return;
            var p = Tables.MasterPresets[i];
            _master.Bass = p[0];
            _master.Treble = p[1];
            _master.Clarity = p[2];
            _master.Echo = p[3];
            _master.Loud = p[4] > 0.5;
            RefreshMasterUi();
            NameText.Text = "Master Sound: " + Tables.MasterPresetNames[i] + "  (Export / Effects Preview me sunai dega)";
        }

        private void OnVolume(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_pl[0] == null || _pl[1] == null) return;
            int v = (int)VolSlider.Value;       // dono player par ek jaisi
            _pl[0].Volume = v;
            _pl[1].Volume = v;
        }

        private void OnKey(object sender, KeyEventArgs e)
        {
            // title likhte samay (TextBox) ya list me chunte samay Space/S/Delete clip par na chalen
            if (Keyboard.FocusedElement is System.Windows.Controls.TextBox || Keyboard.FocusedElement is ListBoxItem) return;
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Z)
            {
                OnUndo(null, null);
                e.Handled = true;
                return;
            }
            if (Keyboard.Modifiers != ModifierKeys.None) return;
            if (e.Key == Key.Space) { OnPlayPause(null, null); e.Handled = true; }
            else if (e.Key == Key.S) { OnSplit(null, null); e.Handled = true; }
            else if (e.Key == Key.Delete) { OnDelete(null, null); e.Handled = true; }
            else if (e.Key == Key.Q) { CutSide(true); e.Handled = true; }
            else if (e.Key == Key.W) { CutSide(false); e.Handled = true; }
        }

        // ---------------------------------------------------------------- UI refresh

        private void UpdateUi()
        {
            if (_panelDirty && _drag == 0 && !_scrub)
            {
                _panelDirty = false;
                RefreshPanel();
            }
            if (_cur >= 0 && _cur < _clips.Count && _drag == 0 && !_scrub)
            {
                var c = _clips[_cur];
                double t = _mp.Time / 1000.0;
                // VLC samay poori file se de raha hai ya clip ke shuru se? Pehli baar chalte hi pehchan lo.
                if (!_timeModeKnown && _mp.IsPlaying && t > 0.05)
                {
                    double expAbs = c.In + _loadOff;
                    double expRel = _loadOff;
                    _timeRel = Math.Abs(t - expRel) < Math.Abs(t - expAbs);
                    _timeModeKnown = true;
                }
                double local = _timeRel ? t : t - c.In;
                local = Math.Max(0, Math.Min(c.Len, local));
                if (_mp.IsPlaying || _mp.State == VLCState.Paused)
                    _seqNow = ClipStart(_cur) + local;

                // agar VLC ne clip ke ant ka signal nahi diya to yahin se agle clip par jao
                // agla clip taiyar ho to thoda pehle (0.06 s) badal do taaki beech me khaali jagah na bane
                double lead = (_cur + 1 < _clips.Count && _preIdx == _cur + 1) ? 0.06 : 0.03;
                if (_mp.IsPlaying && !_advancing && local >= c.Len - lead)
                    AdvanceOnce();

                // aakhri suraksha: agar clip poori lambai + 1 sec se zyada pehle ho chuka aur player ruk chuka hai,
                // to (VLC ka "khatam" ka sanket na aaye tab bhi) agle clip par chalo
                var stt = _mp.State;
                if (!_advancing && !_atEnd && (stt == VLCState.Ended || stt == VLCState.Stopped)
                    && Environment.TickCount64 - _loadTick > (long)((c.Len + 1.0) * 1000.0))
                    AdvanceOnce();
            }
            UpdatePlayhead(_mp.IsPlaying);
            TimeText.Text = Fmt(_seqNow) + " / " + Fmt(Total());
            PlayBtn.Content = _mp.IsPlaying ? "\u23F8" : "\u25B6";
        }
    }
}

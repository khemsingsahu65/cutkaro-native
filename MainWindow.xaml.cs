using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using Microsoft.Win32;

namespace CutKaroNative
{
    /// <summary>
    /// Step 1: sirf yeh saabit karne ke liye ki native (Windows ka apna) tareeke se video isi PC par VLC jitna smooth chalta hai.
    /// Video seedha VLC ke hardware decode se, ek asli Windows surface par dikhta hai (beech me koi copy ya CPU-drawing nahi).
    /// Kai file chunne par woh ek ke baad ek (sequence ki tarah) chalti hain.
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly LibVLC _libVLC;
        private readonly MediaPlayer _mp;
        private string[] _files = new string[0];
        private int _idx = -1;
        private bool _dragging;
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };

        public MainWindow()
        {
            InitializeComponent();
            Core.Initialize();
            _libVLC = new LibVLC("--file-caching=600");
            _mp = new MediaPlayer(_libVLC);
            _mp.Volume = 80;

            Video.Loaded += (s, e) => Video.MediaPlayer = _mp;

            // EndReached VLC ke apne thread par aata hai; wahan se player ko seedha mat chhuo
            _mp.EndReached += (s, e) =>
                ThreadPool.QueueUserWorkItem(_ => Dispatcher.BeginInvoke(new Action(PlayNext)));

            _timer.Tick += (s, e) => UpdateUi();
            _timer.Start();

            Closing += (s, e) =>
            {
                _timer.Stop();
                try { _mp.Stop(); } catch { }
                _mp.Dispose();
                _libVLC.Dispose();
            };
        }

        private static string Natural(string s)
        {
            return Regex.Replace(s, @"\d+", m => m.Value.PadLeft(10, '0'));
        }

        private void OnOpen(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Multiselect = true,
                Filter = "Video/Audio|*.mp4;*.mov;*.mkv;*.avi;*.webm;*.mp3;*.wav;*.m4a|All files|*.*"
            };
            if (dlg.ShowDialog() != true) return;
            _files = dlg.FileNames.OrderBy(f => Natural(f), StringComparer.OrdinalIgnoreCase).ToArray();
            PlayIndex(0);
        }

        private void PlayIndex(int i)
        {
            if (i < 0 || i >= _files.Length) return;
            _idx = i;
            using (var media = new Media(_libVLC, _files[i], FromType.FromPath))
            {
                _mp.Play(media);
            }
        }

        private void PlayNext()
        {
            if (_idx + 1 < _files.Length) PlayIndex(_idx + 1);
        }

        private void OnPrev(object sender, RoutedEventArgs e)
        {
            if (_idx > 0) PlayIndex(_idx - 1);
        }

        private void OnNext(object sender, RoutedEventArgs e)
        {
            PlayNext();
        }

        private void OnPlayPause(object sender, RoutedEventArgs e)
        {
            if (_mp.IsPlaying) _mp.Pause(); else _mp.Play();
        }

        private void OnVolume(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_mp != null) _mp.Volume = (int)VolSlider.Value;
        }

        private void SeekDown(object sender, MouseButtonEventArgs e)
        {
            _dragging = true;
        }

        private void SeekUp(object sender, MouseButtonEventArgs e)
        {
            _mp.Position = (float)(Seek.Value / 1000.0);
            _dragging = false;
        }

        private static string Fmt(long ms)
        {
            if (ms < 0) ms = 0;
            var ts = TimeSpan.FromMilliseconds(ms);
            return ((int)ts.TotalMinutes).ToString("00") + ":" + ts.Seconds.ToString("00");
        }

        private void UpdateUi()
        {
            long len = _mp.Length;
            long t = _mp.Time;
            if (!_dragging && len > 0) Seek.Value = (double)t / len * 1000.0;
            TimeText.Text = Fmt(t) + " / " + Fmt(len);
            PlayBtn.Content = _mp.IsPlaying ? "Pause" : "Play";
            NameText.Text = _idx >= 0 && _idx < _files.Length
                ? (_idx + 1) + "/" + _files.Length + "   " + Path.GetFileName(_files[_idx])
                : "Koi file nahi chuni";
        }
    }
}

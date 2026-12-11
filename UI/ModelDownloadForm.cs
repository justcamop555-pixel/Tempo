using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using AutoClicker.Models;
using AutoClicker.Utils;

namespace AutoClicker.UI
{
    /// <summary>
    /// A small modal that downloads a speech model into the models folder with a progress bar, so users can set up Tempo's own
    /// captions with one click instead of finding and copying a file by hand. Returns <see cref="DialogResult.OK"/> on success.
    ///
    /// Round 62 (2026-12-08, the user: "issues with download models in live caption"), on the update window's pattern
    /// (UpdateDownloadForm):
    ///  · closing it with ✕ or Alt+F4 left the download running behind a window that no longer existed — and when it ended,
    ///    its BeginInvoke on the disposed window threw on the download's thread, which takes the whole app down. Closing is
    ///    Cancel now, and the window closes once the download has stopped (at once: Cancel aborts the read itself);
    ///  · Cancel sat on "Cancelling…" until the current read returned — up to two minutes on a stalled connection;
    ///  · a dropped or stalled connection is carried on by itself (ModelFetch), and says so: "Connection lost — resuming
    ///    (try 2 of 4)…", where it used to fail outright;
    ///  · the title named the model in English in every language, and was cut off for the longer names.
    /// </summary>
    public sealed class ModelDownloadForm : Form
    {
        private readonly WhisperModelInfo _model;
        private readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        private readonly Label _status;
        private readonly ThemedProgressBar _bar;
        private readonly Button _cancelBtn;
        private readonly System.Windows.Forms.Timer _tick;
        private Thread _worker;

        private WhisperModelManager.DownloadStep _step = WhisperModelManager.DownloadStep.Connecting;
        private int _attempt = 1, _attempts = ModelFetch.MaxAttempts;
        private long _read, _total = -1;
        private DateTime _stepStartedUtc = DateTime.UtcNow;

        // Speed as a moving average (UpdateDownloadForm's): the average since the start kept saying 4 MB/s long after the line
        // had dropped to a trickle, and the time left with it.
        private DateTime _lastSampleUtc;
        private long _lastSampleBytes = -1;
        private double _bytesPerSecond;

        public string Error { get; private set; }

        public ModelDownloadForm(Theme theme, WhisperModelInfo model)
        {
            // Built in 100% units; scaled with the screen at the end (UiFactory.ScaleToScreen).
            _model = model;
            var t = theme ?? Theme.ForKind(ThemeKind.Dark);

            Text = Localization.T("Downloading speech model");
            FormBorderStyle = FormBorderStyle.FixedSingle;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            // (Not ShowInTaskbar = false: with no owner, WinForms then makes a hidden owner window of its own, whose teardown
            // hung the closing window in a test — and the window it replaced never asked for it.)
            ClientSize = new Size(440, 166);
            BackColor = t.Background;
            // Title bar in the theme too, so the dialog matches the app.
            ThemeManager.ApplyWindowChrome(this, t);
            ForeColor = t.Text;
            Font = UiFactory.BodyFont;

            var accentStrip = new Panel { Left = 0, Top = 0, Width = 440, Height = 3, BackColor = t.Accent };
            Controls.Add(accentStrip);

            // The model's own name in the user's language (it was handed over in English), on up to two lines: "Getting the Large
            // Turbo Compact (fast, any language) model…" did not fit on one.
            var title = new Label
            {
                Text = model != null
                    ? Localization.F("Getting the {0} model…", Localization.T(model.Label))
                    : Localization.T("Downloading…"),
                Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
                ForeColor = t.Text,
                AutoSize = false,
                AutoEllipsis = true,
                Location = new Point(20, 14),
                Size = new Size(400, 42)
            };
            Controls.Add(title);

            _bar = new ThemedProgressBar
            {
                Left = 20,
                Top = 66,
                Width = 400,
                Height = 18,
                Maximum = 100,
                Value = 0
            };
            _bar.ApplyTheme(t);
            Controls.Add(_bar);

            _status = new Label
            {
                Text = Localization.T("Connecting…"),
                Font = new Font("Segoe UI", 9f),
                ForeColor = t.TextMuted,
                AutoSize = false,
                AutoEllipsis = true,
                Location = new Point(20, 92),
                Size = new Size(400, 34)
            };
            Controls.Add(_status);

            _cancelBtn = UiFactory.Button("Cancel", 340, 128, 80, 28);
            _cancelBtn.Click += (s, e) => CancelDownload();
            Controls.Add(_cancelBtn);
            // Escape cancels too. Assigning CancelButton quietly gives the button DialogResult.Cancel, which would close the
            // window at the click while the download is still stopping: the worker closes it instead.
            CancelButton = _cancelBtn;
            _cancelBtn.DialogResult = DialogResult.None;

            // Once a second: the unpacking step (about a minute, nothing to count) says how long it has been at it, and the
            // speed is kept honest while nothing arrives.
            _tick = new System.Windows.Forms.Timer { Interval = 1000 };
            _tick.Tick += (s, e) => RefreshStatus();
            UiFactory.ScaleToScreen(this);
        }

        private void CancelDownload()
        {
            if (_cancel.IsCancellationRequested) { return; }
            try { _cancel.Cancel(); } catch (ObjectDisposedException) { return; }
            _cancelBtn.Enabled = false;
            _status.Text = Localization.T("Cancelling…");
        }

        /// <summary>Set by the worker's last word, just before it closes the window: from then on a close is the worker's own.</summary>
        private volatile bool _finished;

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // ✕ or Alt+F4 while the download runs: that is Cancel, and the worker closes the window once the download has stopped.
            // (Not told apart by DialogResult: for a modal window WinForms has already set it to Cancel when ✕ is pressed — a test
            // caught the window closing in 9 ms with its download still running.)
            if (!_finished && _worker != null && _worker.IsAlive)
            {
                e.Cancel = true;
                CancelDownload();
                return;
            }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _tick.Stop(); _tick.Dispose(); } catch { }
                try { _cancel.Cancel(); } catch { }
                // Not disposed while the worker may still read its token; it goes with the window's finalisation otherwise.
                if (_worker == null || !_worker.IsAlive) { try { _cancel.Dispose(); } catch { } }
            }
            base.Dispose(disposing);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _tick.Start();
            _worker = new Thread(Work)
            {
                IsBackground = true,
                Name = "TempoModelDownload"
            };
            _worker.Start();
        }

        private void Work()
        {
            bool ok = false;
            string error = null;
            try
            {
                // Finished at the moment Cancel was pressed: the model IS installed then, and the window says so (OK).
                ok = WhisperModelManager.Download(_model, OnProgress, null, _cancel.Token, out error, OnStep);
            }
            catch (Exception ex)
            {
                // Nothing thrown here may reach the thread's top: an exception there ends the whole app.
                Logger.Swallow("ModelDownloadForm.Work", ex);
                error = Localization.F("Couldn't download the model: {0}", ex.Message);
            }

            Post(() =>
            {
                _finished = true;
                if (ok)
                {
                    DialogResult = DialogResult.OK;
                }
                else
                {
                    Error = error;
                    DialogResult = _cancel.IsCancellationRequested ? DialogResult.Cancel : DialogResult.Abort;
                }
                Close();
            });
        }

        private void Post(Action action)
        {
            try
            {
                if (!IsDisposed && IsHandleCreated) { BeginInvoke(action); }
            }
            catch (InvalidOperationException) { /* closing (ObjectDisposedException is one of these) */ }
        }

        private void OnStep(WhisperModelManager.DownloadStep step, int attempt, int attempts)
        {
            if (step != _step) { _stepStartedUtc = DateTime.UtcNow; }
            _step = step;
            if (attempt > 0) { _attempt = attempt; _attempts = attempts; }
            Post(RefreshStatus);
        }

        private long _lastPostTick;

        private void OnProgress(long read, long total)
        {
            _read = read;
            _total = total;
            // ModelFetch reports ~10 times a second; the last one (read == total) always goes through.
            long now = Environment.TickCount64;
            if (now - _lastPostTick < 90 && read < total) { return; }
            _lastPostTick = now;
            Post(RefreshStatus);
        }

        private void RefreshStatus()
        {
            if (IsDisposed || _cancel.IsCancellationRequested) { return; }

            DateTime now = DateTime.UtcNow;
            long read = _read;
            long total = _total;

            if (_lastSampleBytes < 0 || read < _lastSampleBytes)
            {
                _lastSampleBytes = read;
                _lastSampleUtc = now;
            }
            else
            {
                double secs = (now - _lastSampleUtc).TotalSeconds;
                if (secs >= 0.5)
                {
                    double sample = (read - _lastSampleBytes) / secs;
                    _bytesPerSecond = _bytesPerSecond <= 0 ? sample : _bytesPerSecond * 0.7 + sample * 0.3;
                    _lastSampleBytes = read;
                    _lastSampleUtc = now;
                }
            }

            if (total > 0)
            {
                int pct = (int)Math.Round(read * 100.0 / total);
                int v = Math.Max(0, Math.Min(100, pct));
                if (_bar.Value != v) { _bar.Value = v; }
            }

            switch (_step)
            {
                case WhisperModelManager.DownloadStep.Connecting:
                    _status.Text = Localization.T("Connecting…");
                    return;
                case WhisperModelManager.DownloadStep.Resuming:
                    // Try 1 is carrying on from an earlier session's bytes, not a connection that was lost.
                    _status.Text = (_attempt <= 1
                                       ? Localization.T("Connecting…")
                                       : Localization.F("Connection lost — resuming (try {0} of {1})…", _attempt, _attempts))
                                   + (read > 0 ? "  ·  " + Localization.F("{0} kept", FormatBytes(read)) : "");
                    return;
                case WhisperModelManager.DownloadStep.Checking:
                    if (_bar.Value != 100) { _bar.Value = 100; }
                    _status.Text = Localization.T("Checking the download…");
                    return;
                case WhisperModelManager.DownloadStep.Unpacking:
                    if (_bar.Value != 100) { _bar.Value = 100; }
                    int s = (int)(now - _stepStartedUtc).TotalSeconds;
                    _status.Text = Localization.T("Unpacking the model — about a minute…") + (s >= 2 ? "  (" + s + " s)" : "");
                    return;
            }

            string rate = _bytesPerSecond > 0 ? "  ·  " + FormatBytes((long)_bytesPerSecond) + "/s" : "";
            if (total > 0)
            {
                int pct = Math.Max(0, Math.Min(100, (int)Math.Round(read * 100.0 / total)));
                string eta = "";
                if (_bytesPerSecond > 1024 && total > read)
                {
                    eta = "  ·  " + Localization.F("{0} left", FormatEta((total - read) / _bytesPerSecond));
                }
                _status.Text = Localization.F("{0} of {1}  ({2}%){3}{4}", FormatBytes(read), FormatBytes(total), pct, rate, eta);
            }
            else
            {
                _status.Text = Localization.F("Downloaded {0}…{1}", FormatBytes(read), rate);
            }
        }

        private static string FormatEta(double seconds)
        {
            if (seconds < 1) { return "<1s"; }
            if (seconds < 60) { return (int)Math.Round(seconds) + "s"; }
            if (seconds >= 3600) { return ((int)(seconds / 3600)) + "h " + ((int)(seconds % 3600 / 60)) + "m"; }
            int m = (int)(seconds / 60);
            int sec = (int)Math.Round(seconds - m * 60);
            if (sec == 60) { m++; sec = 0; }
            return $"{m}m {sec:00}s";
        }

        private static string FormatBytes(long value)
        {
            string[] units = { "B", "KB", "MB", "GB" };
            double v = value;
            int unit = 0;
            while (v >= 1024 && unit < units.Length - 1)
            {
                v /= 1024;
                unit++;
            }
            return v.ToString(unit == 0 ? "0" : "0.0", Localization.NumberCulture) + " " + units[unit];
        }
    }
}

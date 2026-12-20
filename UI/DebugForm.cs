using System;
using System.Drawing;
using System.Text;
using System.Windows.Forms;
using AutoClicker.Models;

namespace AutoClicker.UI
{
    /// <summary>
    /// Live debug window: a real-time view of what Tempo's caption stack is doing
    /// RIGHT NOW (engine, model, pace, backlog, devices, speaker verdicts) plus the
    /// live event stream every subsystem already reports (device changes, language
    /// locks, watchdog fires, GPU/CPU engine choice, auto-recoveries…).
    ///
    /// Everything stays on the PC: the view reads the in-process log ring; nothing
    /// is sent anywhere unless the user presses Copy/Save themselves. Built for
    /// "what is it doing?" moments and for attaching context to bug reports.
    /// </summary>
    public sealed class DebugForm : Form
    {
        private Theme _titleTheme;

        /// <summary>
        /// Themes the scroll bars once every child control actually exists.
        ///
        /// SetWindowTheme needs a real window handle, and a Form's own HandleCreated
        /// fires before its children have theirs — so doing this any earlier silently
        /// themed nothing. The stats and log panes here are RichTextBoxes, which the
        /// main form's theming pass never covered either, so this window showed LIGHT
        /// scroll bars right beside the main window's dark ones.
        /// </summary>
        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            try
            {
                bool dark = _titleTheme == null || _titleTheme.Background.GetBrightness() < 0.5f;
                NativeChrome.ApplyAllScrollbarThemes(this, dark);
            }
            catch { }
        }

        /// <summary>Paints this window's title bar in the theme (Windows 11+).</summary>
        private void ApplyTitleBarTheme()
        {
            if (_titleTheme == null || !IsHandleCreated)
            {
                return;
            }
            try
            {
                bool dark = _titleTheme.Background.GetBrightness() < 0.5f;
                NativeChrome.SetTitleBarDark(Handle, dark);
                NativeChrome.TintTitleBar(Handle, _titleTheme.Surface, _titleTheme.Text, _titleTheme.Border);
                // Scroll bars are themed in OnShown, NOT here: this runs on the FORM's
                // HandleCreated, when the child controls have no handles yet and
                // SetWindowTheme has nothing to act on.
            }
            catch { /* older Windows — the default bar stays */ }
        }

        private readonly Func<string> _statsProvider;
        private readonly RichTextBox _stats;
        private readonly RichTextBox _log;
        // Sideways scrolling for both panes (SidewaysWheel); held so they live as long as the window.
        private readonly SidewaysWheel _statsSideways;
        private readonly SidewaysWheel _logSideways;
        private readonly TextBox _filter;
        private readonly CheckBox _pause;
        private readonly CheckBox _problemsOnly;
        private readonly CheckBox _earlier;   // round 41: the log file's lines from before the ring, and the runs before
        private readonly CheckBox _trace;
        private readonly CheckBox _moveTrace;
        private readonly CheckBox _onTop;
        private readonly System.Windows.Forms.Timer _statsTimer;
        private readonly Action<string> _onLine;
        private int _shownLines;
        private Color _infoColor;
        private Color _warnColor;
        private Color _errorColor;
        private Color _goodColor;
        private Color _statsLabelColor;

        // Distinct true-colour hues per subsystem, so the event stream can be scanned
        // at a glance: which lines are captions, which are movement, which are audio,
        // input, or the run itself. Errors and warnings still override everything.
        // TWO palettes: the pale set reads well on dark backgrounds but washes out
        // on white (Match-Windows light theme), so a saturated dark set is picked
        // when the theme background is light. System also moved off pale-cyan — it
        // was nearly the same hue as captions' sky blue.
        private Color CapColor;    // captions / speech — sky blue
        private Color MoveColor;   // camera movement — lavender
        private Color AudioColor;  // audio / voice / face — mint
        private Color InputColor;  // keyboard / hotkeys / hooks — gold
        private Color ClickColor;  // clicker engine / macros — soft orange
        private Color ScriptColor; // Python script steps — lime
        private Color SysColor;    // startup / settings / update — orchid
        private Color AcctColor;   // Roblox accounts, vault, launches, the local API — teal
        private Color TraceColor;  // per-chunk traces — dim grey
        private readonly CheckBox _colourByKind;   // toggles category colouring on/off
        private RichTextBox _legend;
        private Label _matchCount;                 // "142 of 2,310" beside the filter box

        /// <summary>
        /// What "Check layout" scans. Set by the main window, which knows about screens that
        /// exist but are not on screen (the detached Accounts panels); without it, only the
        /// window that owns this one is checked.
        /// </summary>
        public Func<System.Collections.Generic.IEnumerable<Control>> LayoutRoots { get; set; }
        private ToolTip _filterTip;                // the filter syntax, and what the query means
        private string _filterTipText;             // what _filterTip currently says
        private Color _matchBackColor;             // highlight behind a matched word
        private Color _matchForeColor;

        /// <summary>A subsystem category a log line belongs to, for colouring.</summary>
        private enum LineKind { Info, Error, Warn, Captions, Movement, Audio, Input, Clicker, Script, System, Accounts, Trace }
        // Last stats text rendered. The panel refreshes twice a second; rewriting a
        // RichTextBox that hasn't changed would throw away the user's selection (and
        // flicker) for nothing.
        private string _lastStats = "";

        private const int WM_SETREDRAW = 0x000B;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref Point lParam);

        // Rich-edit scroll position, so a refresh can put the view back where it was.
        private const int EM_GETSCROLLPOS = 0x04DD;   // WM_USER + 221
        private const int EM_SETSCROLLPOS = 0x04DE;   // WM_USER + 222

        /// <summary>
        /// Freezes/unfreezes painting on a control. The stats panel is rebuilt line by
        /// line with per-line colours; without this the user would watch it flicker
        /// twice a second.
        /// </summary>
        private static void SetRedraw(Control c, bool on)
        {
            try
            {
                if (c.IsHandleCreated)
                {
                    SendMessage(c.Handle, WM_SETREDRAW, (IntPtr)(on ? 1 : 0), IntPtr.Zero);
                    if (on) { c.Invalidate(); }
                }
            }
            catch { }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SystemParametersInfo(int action, int param, out int value, int winIni);

        /// <summary>
        /// Sideways scrolling for a pane whose lines run wider than it: the tilt wheel (a touchpad's sideways swipe
        /// arrives the same way) and Shift with the wheel, as in a browser. A rich edit box acts on neither —
        /// measured (scratchpad/debugscroll): its horizontal bar moved only by its own arrows and track, so the long
        /// event lines could not be read the way people reach for first ("it didn't move while I scroll left/right").
        /// Only while the pane has a horizontal bar; otherwise Shift+wheel stays the ordinary wheel.
        /// </summary>
        private sealed class SidewaysWheel : NativeWindow
        {
            private const int WM_MOUSEWHEEL = 0x020A, WM_MOUSEHWHEEL = 0x020E, MK_SHIFT = 0x0004;
            private const int SPI_GETWHEELSCROLLCHARS = 0x006C;
            private readonly Control _box;
            private int _carry;   // part of a notch not scrolled yet: high-resolution wheels and touchpads send small steps

            internal SidewaysWheel(Control box)
            {
                _box = box;
                box.HandleCreated += (s, e) => { try { AssignHandle(_box.Handle); } catch { } };
                box.HandleDestroyed += (s, e) => { try { ReleaseHandle(); } catch { } };
                if (box.IsHandleCreated) { AssignHandle(box.Handle); }
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WM_MOUSEHWHEEL || m.Msg == WM_MOUSEWHEEL)
                {
                    long wp = (long)m.WParam;
                    bool shifted = m.Msg == WM_MOUSEWHEEL && (wp & MK_SHIFT) != 0;
                    if ((m.Msg == WM_MOUSEHWHEEL || shifted) && HasSidewaysBar())
                    {
                        int delta = (short)(wp >> 16);
                        // Tilting right is positive. With Shift, turning the wheel towards you reads as "right".
                        Scroll(m.Msg == WM_MOUSEHWHEEL ? delta : -delta);
                        m.Result = IntPtr.Zero;
                        return;
                    }
                }
                base.WndProc(ref m);
            }

            private bool HasSidewaysBar()
            {
                try { return Handle != IntPtr.Zero && ScrollBarState.Read(Handle, false).Visible; }
                catch { return false; }
            }

            private void Scroll(int delta)
            {
                // Windows' "characters to scroll" for a sideways notch (3 by default), three times over in this font:
                // a notch moves about as far as a vertical notch moves a page of text.
                int chars = 3;
                try { if (SystemParametersInfo(SPI_GETWHEELSCROLLCHARS, 0, out int c, 0) && c > 0) { chars = c; } } catch { }
                int charWidth = Math.Max(4, TextRenderer.MeasureText("0000000000", _box.Font).Width / 10);
                int perNotch = chars * 3 * charWidth;
                _carry += delta * perNotch;
                int px = _carry / 120;
                _carry -= px * 120;
                if (px == 0) { return; }
                var pos = Point.Empty;
                SendMessage(Handle, EM_GETSCROLLPOS, IntPtr.Zero, ref pos);
                pos.X = Math.Max(0, pos.X + px);
                // Through the window, not straight to the box: Tempo's scroll bar watches the same window and redraws.
                SendMessage(Handle, EM_SETSCROLLPOS, IntPtr.Zero, ref pos);
            }
        }

        /// <summary>
        /// Picks the subsystem colour set for a theme's background.
        ///
        /// The pale hues read perfectly on dark themes but wash out on white (Match
        /// Windows → light), so a saturated dark-on-light set is used there. Same hue
        /// meanings either way. Extracted from the constructor so a LIVE theme change
        /// can recompute it — see <see cref="ApplyTheme"/>.
        /// </summary>
        private void ApplySemanticPalette(Theme theme)
        {
            if (theme.Background.GetBrightness() > 0.5f)
            {
                _warnColor = Color.FromArgb(178, 104, 0);
                _errorColor = Color.FromArgb(196, 32, 32);
                _goodColor = Color.FromArgb(22, 130, 70);
                CapColor = Color.FromArgb(0, 100, 190);     // captions — deep sky blue
                MoveColor = Color.FromArgb(112, 66, 200);   // movement — violet
                AudioColor = Color.FromArgb(12, 128, 84);   // audio — deep mint
                InputColor = Color.FromArgb(150, 108, 0);   // input — dark gold
                ClickColor = Color.FromArgb(180, 78, 22);   // clicker — burnt orange
                ScriptColor = Color.FromArgb(74, 130, 20);  // scripts — olive
                SysColor = Color.FromArgb(160, 44, 128);    // system — orchid
                AcctColor = Color.FromArgb(0, 124, 124);    // accounts — deep teal
                TraceColor = Color.FromArgb(130, 136, 148); // traces — grey
                // The search highlight. A fixed pair rather than a theme colour: it has to
                // stay readable over EVERY category hue a matched line might already be
                // wearing, and the accent of a red or green theme would not.
                _matchBackColor = Color.FromArgb(255, 226, 120);
                _matchForeColor = Color.FromArgb(28, 26, 12);
            }
            else
            {
                _warnColor = Color.FromArgb(255, 190, 90);
                _errorColor = Color.FromArgb(255, 120, 120);
                _goodColor = Color.FromArgb(120, 230, 160);
                CapColor = Color.FromArgb(120, 200, 255);   // captions — sky blue
                MoveColor = Color.FromArgb(190, 165, 255);  // movement — lavender
                AudioColor = Color.FromArgb(120, 230, 175); // audio — mint
                InputColor = Color.FromArgb(240, 205, 120); // input — gold
                ClickColor = Color.FromArgb(255, 170, 120); // clicker — soft orange
                ScriptColor = Color.FromArgb(170, 230, 110); // scripts — lime. Sits in the
                                                            // one wide gap left in the hue
                                                            // circle (~88°): 45° off gold
                                                            // and 62° off the audio mint.
                SysColor = Color.FromArgb(235, 150, 210);   // system — orchid (was pale
                                                            // cyan, colliding with captions)
                AcctColor = Color.FromArgb(64, 214, 200);   // accounts — teal: saturated and
                                                            // green-leaning, so it reads apart
                                                            // from the pale sky-blue captions
                TraceColor = Color.FromArgb(120, 128, 145); // traces — dim grey
                _matchBackColor = Color.FromArgb(120, 96, 0);
                _matchForeColor = Color.FromArgb(255, 244, 205);
            }
        }

        /// <summary>
        /// Re-themes this window in place.
        ///
        /// Live debug took its theme at construction and had no way to be told about a
        /// change, so switching theme with this window open left it in the OLD colours —
        /// including the light/dark semantic palette, which is picked from the background
        /// brightness and could end up pale-on-white and unreadable after a switch to a
        /// light theme. The main window re-themes every other long-lived window it owns;
        /// this one was simply missing from that list.
        /// </summary>
        public void ApplyTheme(Theme theme)
        {
            if (theme == null || IsDisposed) { return; }
            try
            {
                _titleTheme = theme;
                ApplySemanticPalette(theme);
                _infoColor = theme.Text;
                _statsLabelColor = theme.TextMuted;

                BackColor = theme.Background;
                ForeColor = theme.Text;
                ThemeManager.Apply(this, theme);

                // ThemeManager doesn't know about RichTextBox. The stats and the legend carry the panes'
                // surface colour; the event log is the input colour it is built with — this set it to the
                // surface, so the log changed colour at the first theme change and never matched a fresh window.
                if (_stats != null) { _stats.BackColor = theme.Surface; _stats.ForeColor = theme.Text; }
                if (_log != null) { _log.BackColor = theme.InputBackground; _log.ForeColor = theme.Text; }
                if (_legend != null) { _legend.BackColor = theme.Surface; _legend.ForeColor = theme.TextMuted; }
                if (_splitter != null) { _splitter.BackColor = theme.Border; }
                _sectionPicker?.ApplyTheme(theme);

                ApplyTitleBarTheme();
                try { NativeChrome.ApplyAllScrollbarThemes(this, theme.Background.GetBrightness() < 0.5f); }
                catch { }

                // Both panes hold text already coloured with the OLD palette, so repaint
                // their contents rather than leaving stale hues behind.
                BuildLegend();
                _lastStats = "";      // force the next tick to redraw with the new colours
                ReloadFromRing(keepPlace: true);
                RefreshStats();
                Invalidate(true);
            }
            catch (Exception ex) { Utils.Logger.Swallow("DebugForm.ApplyTheme", ex); }
        }

        public DebugForm(Theme theme, Func<string> statsProvider)
        {
            _statsProvider = statsProvider;
            theme = theme ?? Theme.ForKind(ThemeKind.Dark);

            ApplySemanticPalette(theme);

            Text = Utils.Localization.T("Tempo — Live debug");
            _baseTitle = Text;
            StartPosition = FormStartPosition.CenterScreen;
            // In screen pixels at the screen's scale (round 65). This window is not autoscaled (dock and flow layout), and
            // its 880 × 640 stayed 880 × 640 pixels at 150% — two thirds of its size at 100%, with text half as big again:
            // the round-65 dialog scan measured it. DeviceDpi before the handle is the system's (Tempo is system-aware).
            float scale = Math.Max(1f, DeviceDpi / 96f);
            Size = new Size((int)Math.Round(880 * scale), (int)Math.Round(640 * scale));
            MinimumSize = new Size((int)Math.Round(700 * scale), (int)Math.Round(420 * scale));
            // 640 tall is more than a 1366x768 laptop at 125% has room for, and this window is only
            // themed by ApplyTheme (on a theme change), not by the chrome call that fits the others.
            ScreenFit.Attach(this);
            BackColor = theme.Background;
            ForeColor = theme.Text;
            Font = new Font("Segoe UI", 9f);

            // Match the main window: paint the title bar in the theme rather than
            // leaving a black system bar above a themed window.
            _titleTheme = theme;
            HandleCreated += (s, e) => ApplyTitleBarTheme();

            _statsLabelColor = theme.TextMuted;
            // A RichTextBox, not a Label: the header now carries warnings that need to
            // stand out in colour, and — the reason users kept asking — its text can be
            // SELECTED and copied. A Label's text cannot.
            _stats = new RichTextBox
            {
                Dock = DockStyle.Top,
                Height = 196,
                ReadOnly = true,
                WordWrap = false,
                BorderStyle = BorderStyle.None,
                Font = new Font("Consolas", 9.5f),
                ForeColor = theme.Text,
                BackColor = theme.Surface,
                Text = "…"
            };
            Controls.Add(_stats);

            // Drag to give the stats more room (or less). The report runs to some 35 sections, and a
            // fixed 196 px showed about twelve lines of it. Remembered while Tempo runs.
            _splitter = new PaneSplitter(_stats, StatsLeastHeight,
                () => ClientSize.Height - (_legend?.Height ?? 0) - (_splitter?.Height ?? 0) - (_controlStrip?.Height ?? 0) - LogLeastHeight)
            {
                Dock = DockStyle.Top,
                Height = 5,
                BackColor = theme.Border,
            };
            _splitter.SplitterMoved += (s, e) =>
            {
                try
                {
                    _userStatsHeight = _stats.Height;
                    s_rememberedStatsHeight = _stats.Height;
                }
                catch (Exception ex) { Utils.Logger.Swallow("DebugForm.statsSplitter", ex); }
            };
            Controls.Add(_splitter);
            _userStatsHeight = s_rememberedStatsHeight;

            // Colour legend for the event stream below. A RichTextBox so each category
            // word can be shown in its own colour — a plain Label can't do multi-colour.
            _legend = new RichTextBox
            {
                Dock = DockStyle.Top,
                Height = 22,
                ReadOnly = true,
                WordWrap = false,
                BorderStyle = BorderStyle.None,
                Font = new Font("Segoe UI", 8.25f),
                BackColor = theme.Surface,
                ForeColor = theme.TextMuted,
                ScrollBars = RichTextBoxScrollBars.None
            };
            Controls.Add(_legend);

            // The control strip FLOWS and wraps instead of pinning each control at a fixed x. Pinned,
            // the longer languages ran them into each other ("Problèmes uniquement" over "Trace des
            // sous-titres", the hint under "Colorear por categoría"), "Toujours au premier plan" hung
            // off the right edge, and at the window's minimum width three controls sat outside it in
            // English too — 27 faults across six languages, measured by scratchpad/debugfit. The
            // strip's height follows whatever the wrap needs (FitControlStrip).
            // Tagged as a surface so a theme change repaints it. Untagged, ThemeManager left it in the colour
            // it was built with, and gave every label and box on it the PAGE colour (it walked past the strip
            // to the window): after a switch the strip stayed in the old theme with new-theme boxes on it.
            var bottom = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 72,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Padding = new Padding(6, 3, 6, 3),
                BackColor = theme.Surface,
                Tag = "surface"
            };
            _controlStrip = bottom;
            bottom.Layout += (s, e) => FitControlStrip();
            // A height-only resize doesn't lay the strip out again, and the stats/log share still has to follow.
            Resize += (s, e) => FitControlStrip();
            Controls.Add(bottom);

            _filter = new TextBox
            {
                Width = 220,
                Margin = new Padding(4, 6, 4, 4),
                BackColor = theme.InputBackground, ForeColor = theme.Text,
                BorderStyle = BorderStyle.FixedSingle
            };
            _filterDebounce = new System.Windows.Forms.Timer { Interval = 180 };
            _filterDebounce.Tick += Safe("filterDebounce", () =>
            {
                _filterDebounce.Stop();
                // Parsed ONCE per settled query, not once per line: a reload asks the filter
                // about 1500 lines, and re-parsing inside that loop is work for nothing.
                _parsedFilter = Utils.LogFilter.Parse(_filter.Text);
                ReloadFromRing();
            });
            _filter.TextChanged += Safe("filter", () =>
            {
                _filterDebounce.Stop();      // restart the countdown on each keystroke
                _filterDebounce.Start();
            });
            // Enter jumps to the first match instead of doing nothing (and instead of the
            // form's default button eating the key).
            _filter.KeyDown += (s, e) =>
            {
                // Escape clears the filter, as it does in the caption transcript's filter box (the same
                // query language) — it did nothing here.
                if (e.KeyCode == Keys.Escape && _filter.TextLength > 0)
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    _filter.Clear();
                    return;
                }
                if (e.KeyCode != Keys.Enter) { return; }
                e.Handled = true;
                e.SuppressKeyPress = true;
                try
                {
                    // Enter again on the same query: the next match (Shift+Enter the previous), as in a
                    // browser's find box, with the caret staying here. It is also the way through the
                    // matches when F3 is bound as a Tempo hotkey: a key Windows reserves for a hotkey
                    // never reaches this window, and with Shift/Ctrl versions on, Shift+F3 goes too.
                    if (_enterJumped && !_filterDebounce.Enabled
                        && string.Equals(_filter.Text, _parsedFilter.Query, StringComparison.Ordinal))
                    {
                        JumpToMatch(!e.Shift, focusLog: false);
                        return;
                    }
                    _filterDebounce.Stop();
                    _parsedFilter = Utils.LogFilter.Parse(_filter.Text);
                    ReloadFromRing();
                    _log.SelectionStart = 0;
                    JumpToMatch(true, focusLog: false);
                    _enterJumped = true;
                }
                catch { }
            };
            _filter.TextChanged += (s, e) => _enterJumped = false;
            bottom.Controls.Add(_filter);

            // What the box understands. It is a real query language now, and a syntax nobody
            // can see is a syntax nobody uses.
            _filterTip = new ToolTip { AutoPopDelay = 20000, InitialDelay = 350, ReshowDelay = 120 };
            TipStyle.Set(_filterTip, _filter, FilterHelp);

            var filterHint = new Label
            {
                AutoSize = true,
                Margin = new Padding(0, 9, 8, 4),
                Text = Utils.Localization.T("filter"),
                ForeColor = theme.TextMuted, BackColor = Color.Transparent
            };
            bottom.Controls.Add(filterHint);

            _matchCount = new Label
            {
                AutoSize = true,
                Margin = new Padding(0, 9, 12, 4),
                Text = "",
                ForeColor = theme.TextMuted, BackColor = Color.Transparent
            };
            // "N new below ↓" — the way back down to the newest lines, as in the captions transcript (see FlushPending).
            _matchCount.Click += Safe("newBelow", () => { if (_newBelow > 0) { JumpToNewest(); } });
            bottom.Controls.Add(_matchCount);

            _pause = new CheckBox
            {
                AutoSize = true, Margin = StripCheckMargin, Text = Utils.Localization.T("Pause"),
                ForeColor = theme.Text, BackColor = Color.Transparent
            };
            // Catching up on UNPAUSE is the whole point, and it was missing: FlushPending
            // drains the queue before it checks Pause, so everything logged while paused
            // was thrown away, and with no handler here nothing ever rebuilt the view.
            // Un-pausing left a silent, permanent hole in the stream — the events you
            // paused to go and read were the ones you lost. The ring still has them.
            // Pause holds the STATS still too: they changed twice a second under the reader.
            _pause.CheckedChanged += Safe("pause", () =>
            {
                if (!_pause.Checked) { ReloadFromRing(keepPlace: true); }
                RefreshStats();
            });
            bottom.Controls.Add(_pause);
            TipStyle.Set(_tips, _pause, Utils.Localization.T(
                "Holds the stats and the event log still so you can read them. Selecting text in the stats holds them too."));

            _problemsOnly = new CheckBox
            {
                AutoSize = true, Margin = StripCheckMargin, Text = Utils.Localization.T("Problems only"),
                ForeColor = theme.Text, BackColor = Color.Transparent
            };
            _problemsOnly.CheckedChanged += Safe("problemsOnly", () => ReloadFromRing());
            bottom.Controls.Add(_problemsOnly);

            // Round 41 (the user: "log tempo and live debug needs improve to see previous after restart tempo or
            // inactive"): the lines held in memory begin when this Tempo started — or later, once a long run has pushed
            // the oldest out (the ring keeps 1,500) — so after a restart, or a long spell away, what happened before was
            // not here at all. On (the default), the view starts with the log file's lines from before them: earlier in
            // this run, and the runs before, each run opened by a divider. Copy and Save take what is shown.
            _earlier = new CheckBox
            {
                AutoSize = true, Margin = StripCheckMargin, Text = Utils.Localization.T("Earlier runs"), Checked = true,
                ForeColor = theme.Text, BackColor = Color.Transparent
            };
            _earlier.CheckedChanged += Safe("earlier", () => ReloadFromRing());
            bottom.Controls.Add(_earlier);
            TipStyle.Set(_tips, _earlier, Utils.Localization.T(
                "Also show what happened before the lines kept in memory — earlier in this run, and before Tempo last "
                + "restarted — read from Tempo's log file, each run opened by a divider. The file holds the info, warning "
                + "and error lines; Live debug's detail lines are never written to it."));

            // Per-chunk pipeline trace: one [Trace] line per transcription pass
            // (chunk → inference time, real-time factor, backlog, gain, the text
            // shown). Lives in the transcriber as a static flag so no plumbing is
            // needed; switched off again when this window closes so the log ring
            // isn't quietly flooded afterwards.
            _trace = new CheckBox
            {
                AutoSize = true, Margin = StripCheckMargin, Text = Utils.Localization.T("Caption trace"),
                ForeColor = theme.Text, BackColor = Color.Transparent
            };
            _trace.CheckedChanged += Safe("captionTrace",
                () => Utils.TempoTranscriber.VerboseTrace = _trace.Checked);
            bottom.Controls.Add(_trace);

            // The movement equivalent: a [Move] line on every key change plus a 1 Hz
            // heartbeat, showing yaw, heading, and "you press W → Tempo sends A". This
            // is the only practical way to see WHY the character went the wrong way.
            _moveTrace = new CheckBox
            {
                AutoSize = true, Margin = StripCheckMargin, Text = Utils.Localization.T("Movement trace"),
                ForeColor = theme.Text, BackColor = Color.Transparent
            };
            _moveTrace.CheckedChanged += Safe("movementTrace",
                () => Engine.CameraRelativeMovement.VerboseTrace = _moveTrace.Checked);
            bottom.Controls.Add(_moveTrace);

            // Without this the window sits BEHIND the game you are trying to debug,
            // which made it useless for exactly the case it is most needed in.
            _onTop = new CheckBox
            {
                AutoSize = true, Margin = StripCheckMargin, Text = Utils.Localization.T("Always on top"),
                ForeColor = theme.Text, BackColor = Color.Transparent
            };
            _onTop.CheckedChanged += Safe("alwaysOnTop", () => TopMost = _onTop.Checked);
            bottom.Controls.Add(_onTop);

            // Colour each event by which subsystem it came from (captions, movement,
            // audio, input, …) so the stream can be read at a glance. On by default;
            // untick for the plain severity-only colouring. The legend strip above the
            // log shows what each colour means. It sits with the other view options now,
            // and the buttons start a row of their own after it.
            _colourByKind = new CheckBox
            {
                AutoSize = true, Margin = StripCheckMargin,
                Text = Utils.Localization.T("Colour by category"), Checked = true,
                ForeColor = theme.Text, BackColor = Color.Transparent
            };
            _colourByKind.CheckedChanged += Safe("colourByKind", () =>
            {
                BuildLegend();
                ReloadFromRing(keepPlace: true);
            });
            bottom.Controls.Add(_colourByKind);

            // Jump the stats to a section: the headings of the report as it stands ("Health",
            // "Captions", "Speakers", "Accounts", …), refreshed as sections come and go.
            // Tempo's own flat combo, drawn in the theme. The stock flat ComboBox framed itself in the system's
            // white and put a light-grey arrow button on the strip in every dark theme.
            _sectionPicker = new FlatComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = 170,
                Margin = new Padding(4, 3, 10, 3),
            };
            _sectionPicker.ApplyTheme(theme);
            _sectionPicker.Items.Add(Utils.Localization.T("Go to section…"));
            _sectionPicker.SelectedIndex = 0;
            // This window is not scaled by WinForms (its strips flow), so its numbers are the screen's
            // pixels: a fixed 170 cut "Aller à la section…" on a 150% screen.
            _sectionPicker.Width = _sectionPicker.LogicalToDeviceUnits(170);
            _sectionPicker.SelectedIndexChanged += Safe("sectionPicker", () =>
            {
                if (_sectionPicker.SelectedIndex <= 0) { return; }
                ScrollStatsTo(_sectionPicker.SelectedItem as string);
                // Back to the prompt, so choosing the same section again works too.
                BeginInvoke(new Action(() => { try { _sectionPicker.SelectedIndex = 0; } catch { } }));
            });
            bottom.Controls.Add(_sectionPicker);

            var copyBtn = MakeButton(theme, "Copy");
            LayoutFitter.DeclareCaptions(copyBtn, Utils.Localization.T("Copy"), Utils.Localization.T("Copied  ✓"));
            copyBtn.Click += Safe("copy", () =>
            {
                // The clipboard genuinely refuses sometimes — another app can hold it
                // open — and this used to swallow that silently: you pressed Copy,
                // nothing happened, and nothing said so. On a window whose whole purpose
                // is getting this text OUT to a bug report, that is the worst place to
                // fail quietly. Save… still works when the clipboard will not.
                try
                {
                    Clipboard.SetText(BuildExportText());
                    FlashButton(copyBtn, Utils.Localization.T("Copied  ✓"));
                }
                catch (Exception ex)
                {
                    Utils.Logger.Warn("[Debug] clipboard copy failed: " + ex.Message);
                    MessageBox.Show(this,
                        Utils.Localization.F("Couldn't copy to the clipboard — another app may be holding it.\n\n"
                            + "Use Save… instead.\n\n{0}", ex.Message),
                        "Tempo", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            });
            bottom.Controls.Add(copyBtn);

            var saveBtn = MakeButton(theme, "Save…");
            // Confirmed on the button, as Copy is: once the dialog closed, nothing said the file was written.
            LayoutFitter.DeclareCaptions(saveBtn, Utils.Localization.T("Save…"), Utils.Localization.T("Saved  ✓"));
            saveBtn.Click += Safe("save", () =>
            {
                if (SaveToFile()) { FlashButton(saveBtn, Utils.Localization.T("Saved  ✓")); }
            });
            bottom.Controls.Add(saveBtn);

            var clearBtn = MakeButton(theme, "Clear view");
            clearBtn.Click += Safe("clear", ClearView);
            bottom.Controls.Add(clearBtn);

            // The layout checker, on demand. At start-up it runs once, over the main window,
            // before anything has been used; this runs the same four checks over every
            // Tempo window that is open now, laid out as it really is, and filters the log
            // to what they found.
            var layoutBtn = MakeButton(theme, "Check layout");
            // What it flashes after a run: measured with the caption it has.
            LayoutFitter.DeclareCaptions(layoutBtn, Utils.Localization.T("Check layout"), Utils.Localization.T("No problems  ✓"),
                Utils.Localization.F("{0} found", 88));
            layoutBtn.Click += Safe("checkLayout", () =>
            {
                System.Collections.Generic.IEnumerable<Control> roots = LayoutRoots != null
                    ? LayoutRoots()
                    : new Control[] { Owner ?? (Control)this };
                LayoutFitter.Report rep = LayoutFitter.CheckNow(roots);

                // Show what it found where the eye already is: the log, narrowed to the
                // layout lines, with the faults highlighted.
                _filter.Text = "tag:layout";
                // Setting the text started the filter's countdown, which would rebuild the log a second
                // time 180 ms later; this rebuild already does it.
                _filterDebounce.Stop();
                _parsedFilter = Utils.LogFilter.Parse(_filter.Text);
                ReloadFromRing();
                FlashButton(layoutBtn, rep.Faults == 0
                    ? Utils.Localization.T("No problems  ✓")
                    : Utils.Localization.F("{0} found", rep.Faults));
            });
            bottom.Controls.Add(layoutBtn);
            TipStyle.Set(_tips, layoutBtn, Utils.Localization.T(
                "Checks every open Tempo window for text that overlaps, buttons that cut off their label, "
                + "and controls that stick out of their card."));

            // What Copy and Save put in the report, on the buttons themselves. It was a line of text
            // beside them, which in French alone needed 434 px — a whole extra row of the strip,
            // taken from the event log.
            string exportHint = Utils.Localization.T("Copy/Save include the stats above + the recent events.");
            TipStyle.Set(_tips, copyBtn, exportHint);
            TipStyle.Set(_tips, saveBtn, exportHint);

            _infoColor = theme.Text;
            _log = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                WordWrap = false,
                Font = new Font("Consolas", 9f),
                BackColor = theme.InputBackground,
                ForeColor = theme.Text,
                BorderStyle = BorderStyle.None,
                HideSelection = false
            };
            Controls.Add(_log);
            _log.BringToFront();
            _statsSideways = new SidewaysWheel(_stats);
            _logSideways = new SidewaysWheel(_log);
            // Named, so Live debug's own lines say which pane a scroll or a hold was in ("a text (RichTextBox liveDebugLog)").
            _log.Name = "liveDebugLog";
            _stats.Name = "liveDebugStats";
            // Round 67: a right-click menu on both panes — there was none at all, not even Copy.
            BuildPaneMenus(theme);

            // Top to bottom: stats, the splitter that resizes them, the colour legend, the event
            // log, the control strip. Docking goes by z-order, back to front, and the legend — the
            // key to the EVENT LOG's colours — used to dock first: it sat at the very top, above the
            // stats, 196 px away from the lines it explains.
            Controls.SetChildIndex(bottom, 4);
            Controls.SetChildIndex(_stats, 3);
            Controls.SetChildIndex(_splitter, 2);
            Controls.SetChildIndex(_legend, 1);
            Controls.SetChildIndex(_log, 0);

            // 2 Hz: fast enough that the level meter and backlog feel live, far too
            // slow to cost anything.
            _statsTimer = new System.Windows.Forms.Timer { Interval = 500 };
            _statsTimer.Tick += Safe("statsTick", RefreshStats);
            // Paused or not: the stats can be held still, the scroll bars' check goes on.
            _statsTimer.Tick += Safe("coverAudit", AuditCovers);
            _statsTimer.Start();

            // Live tail: every logger line lands here from any thread.
            //
            // Lines are QUEUED and flushed in batches rather than each one marshalling
            // its own BeginInvoke and doing its own RichTextBox append. Per line that was
            // a cross-thread post plus a SelectionStart/SelectionColor/AppendText round
            // trip — the slowest way to put text in a RichTextBox — so a burst (turning
            // on a verbose trace, the caption engine warming up, a macro replaying) sent
            // hundreds of those a second at the UI thread and the whole app hitched while
            // the debug window was open. Draining on a timer collapses a burst into one
            // append with painting frozen, and costs nothing when the log is quiet.
            _onLine = line =>
            {
                if (line == null) { return; }
                lock (_pendingLock)
                {
                    // Bound the queue: if the UI can't keep up, the ring buffer is still
                    // the source of truth and ReloadFromRing will catch us up.
                    if (_pending.Count < 4000) { _pending.Add(line); }
                    else { _pendingOverflow = true; }
                }
            };
            Utils.Logger.LineLogged += _onLine;

            _flushTimer = new System.Windows.Forms.Timer { Interval = 100 };
            _flushTimer.Tick += Safe("flushTick", FlushPending);
            _flushTimer.Start();

            Load += Safe("load", () => { BuildLegend(); ReloadFromRing(); RefreshStats(); });
            FormClosed += (s, e) =>
            {
                try { Utils.Logger.LineLogged -= _onLine; } catch { }
                try { _statsTimer.Stop(); _statsTimer.Dispose(); } catch { }
                try { _flushTimer?.Stop(); _flushTimer?.Dispose(); _flushTimer = null; } catch { }
                try { _filterDebounce?.Stop(); _filterDebounce?.Dispose(); _filterDebounce = null; } catch { }
                try { _tips.Dispose(); } catch { }
                try { _filterTip?.Dispose(); _filterTip = null; } catch { }
                DisposeMenu(ref _logMenu);
                DisposeMenu(ref _statsMenu);
                foreach (System.Windows.Forms.Timer flash in _flashTimers.Values)
                {
                    try { flash.Stop(); flash.Dispose(); } catch { }
                }
                _flashTimers.Clear();
                lock (_pendingLock) { _pending.Clear(); _pendingOverflow = false; }
                // Nobody is watching any more — stop both trace streams, or they would
                // quietly flood the log ring for the rest of the session.
                Utils.TempoTranscriber.VerboseTrace = false;
                Engine.CameraRelativeMovement.VerboseTrace = false;
            };
        }

        /// <summary>
        /// Paints the colour legend for the event stream. Each category name is drawn
        /// in the exact colour its log lines use, so the colours are self-explanatory.
        /// When category colouring is off, it shows only the severity key.
        /// </summary>
        private void BuildLegend()
        {
            if (_legend == null) { return; }
            SetRedraw(_legend, false);
            try
            {
                _legend.Clear();
                AppendChip("errors", _errorColor);
                AppendChip("warnings", _warnColor);
                if (_colourByKind == null || _colourByKind.Checked)
                {
                    AppendChip("captions", CapColor);
                    AppendChip("movement", MoveColor);
                    AppendChip("audio", AudioColor);
                    AppendChip("input", InputColor);
                    AppendChip("clicker", ClickColor);
                    AppendChip("scripts", ScriptColor);
                    AppendChip("system", SysColor);
                    AppendChip("accounts", AcctColor);
                    AppendChip("trace", TraceColor);
                }
            }
            finally
            {
                SetRedraw(_legend, true);
            }
        }

        private void AppendChip(string label, Color colour)
        {
            _legend.SelectionStart = _legend.TextLength;
            _legend.SelectionLength = 0;
            _legend.SelectionColor = colour;
            // Translated here rather than at each call site, so the legend cannot drift
            // out of the language the rest of the window is in.
            _legend.AppendText("● " + Utils.Localization.T(label) + "   ");   // ● swatch + name
        }

        private static Button MakeButton(Theme theme, string text)
        {
            var b = new Button
            {
                // Sized to its caption, never narrower than 80. A fixed 80 cut off "Limpiar la
                // vista", "Ansicht leeren", "Svuota la vista", "Limpar a vista" and "Effacer la vue".
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(80, 26),
                Padding = new Padding(6, 0, 6, 0),
                Margin = new Padding(4, 4, 4, 4),
                Text = Utils.Localization.T(text),
                FlatStyle = FlatStyle.Flat,
                BackColor = theme.Surface2, ForeColor = theme.Text
            };
            b.FlatAppearance.BorderColor = theme.Border;
            return b;
        }

        // The view options' spacing in the control strip: a gap after each, nudged down to sit
        // level with the filter box.
        private static readonly Padding StripCheckMargin = new Padding(4, 8, 10, 4);

        private FlowLayoutPanel _controlStrip;
        private bool _fittingStrip;
        private readonly ToolTip _tips = new ToolTip();

        // The stats pane's full height, and the least it gives up to on a short window.
        private const int StatsFullHeight = 196;
        private const int StatsLeastHeight = 96;
        // The least the event log keeps when the stats are dragged taller.
        private const int LogLeastHeight = 100;

        private readonly PaneSplitter _splitter;
        // A height the user chose by dragging the splitter (0 = the automatic share), and the same
        // for the next Live debug opened this session.
        private int _userStatsHeight;
        private static int s_rememberedStatsHeight;

        /// <summary>
        /// The bar between the stats and the event log, dragged to share the height between them. It was a WinForms
        /// Splitter until Tempo's own scroll bars (1.0.326): a Splitter resizes the first sibling, in z-order, whose edge
        /// meets its own — and the stats pane's scroll-bar covers sit in front of the pane with exactly that edge, so a
        /// drag resized a cover and the stats stayed put (196 → 196 px after a 60 px drag, scratchpad/arrowhold). This
        /// one resizes the pane it was given, as the pointer moves.
        /// </summary>
        private sealed class PaneSplitter : Control
        {
            private readonly Control _above;
            private readonly int _least;
            private readonly Func<int> _most;
            private int _grabY, _grabHeight;
            private bool _dragging;

            public event EventHandler SplitterMoved;

            public PaneSplitter(Control above, int least, Func<int> most)
            {
                _above = above;
                _least = least;
                _most = most;
                Cursor = Cursors.HSplit;
                TabStop = false;
                SetStyle(ControlStyles.Selectable, false);
                AccessibleRole = AccessibleRole.Separator;
            }

            protected override void OnMouseDown(MouseEventArgs e)
            {
                base.OnMouseDown(e);
                if (e.Button != MouseButtons.Left || _above == null || _above.IsDisposed) { return; }
                _dragging = true;
                // On the screen, not on this bar: the bar itself moves as the pane above it grows.
                _grabY = MousePosition.Y;
                _grabHeight = _above.Height;
                Capture = true;
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                if (!_dragging || _above.IsDisposed) { return; }
                int want = _grabHeight + (MousePosition.Y - _grabY);
                want = Math.Max(_least, Math.Min(Math.Max(_least, _most()), want));
                if (want != _above.Height) { _above.Height = want; }
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                base.OnMouseUp(e);
                EndDrag();
            }

            protected override void OnMouseCaptureChanged(EventArgs e)
            {
                base.OnMouseCaptureChanged(e);
                if (!Capture) { EndDrag(); }   // capture taken away (a window popping up): keep what was reached
            }

            private void EndDrag()
            {
                if (!_dragging) { return; }
                _dragging = false;
                Capture = false;
                SplitterMoved?.Invoke(this, EventArgs.Empty);
            }
        }

        private readonly FlatComboBox _sectionPicker;
        private string _sectionKey = "";          // the headings the picker lists, joined

        /// <summary>
        /// Gives the control strip the height its wrapped rows need at the window's current width,
        /// then shares what is left between the stats pane and the event log.
        ///
        /// A docked FlowLayoutPanel does not size itself to its own wrap — AutoSize measures the
        /// controls as one unbroken row — so the height is asked for at the real width and applied
        /// here, from the strip's Layout (a resize, a longer caption such as "Copied ✓"). The stats
        /// pane used to keep a fixed 196 px however short the window, which at the minimum size left
        /// the event log 91 px; now it gives way until the two are even.
        /// </summary>
        private void FitControlStrip()
        {
            var strip = _controlStrip;
            if (strip == null || strip.IsDisposed || _fittingStrip) { return; }
            try
            {
                _fittingStrip = true;
                int width = strip.ClientSize.Width;
                if (width <= 0) { return; }
                int want = strip.GetPreferredSize(new Size(width, 0)).Height;
                if (want > 0 && want != strip.Height) { strip.Height = want; }

                if (_stats != null && !_stats.IsDisposed)
                {
                    int legend = _legend != null ? _legend.Height : 0;
                    int splitter = _splitter != null ? _splitter.Height : 0;
                    int shared = ClientSize.Height - legend - splitter - strip.Height;
                    // The user's own split when they dragged one (the log always keeps its least);
                    // otherwise half, up to the full 196.
                    int stats = _userStatsHeight > 0
                        ? Math.Max(StatsLeastHeight, Math.Min(_userStatsHeight, shared - LogLeastHeight))
                        : Math.Max(StatsLeastHeight, Math.Min(StatsFullHeight, shared / 2));
                    if (shared > 0 && stats != _stats.Height) { _stats.Height = stats; }
                }
            }
            catch (Exception ex) { Utils.Logger.Swallow("DebugForm.FitControlStrip", ex); }
            finally { _fittingStrip = false; }
        }

        /// <summary>
        /// Wraps an event handler so a throw inside it cannot take Tempo down.
        ///
        /// WinForms invokes these on the UI thread, where an escaping exception ends the
        /// process — and this is the DIAGNOSTIC window: it is opened precisely when
        /// something is already misbehaving, and it reads live state from every
        /// subsystem while that state is churning. A window whose job is to explain a
        /// problem must not become a second one.
        /// </summary>
        private static EventHandler Safe(string where, Action body)
        {
            return (s, e) =>
            {
                try { body(); }
                catch (Exception ex) { Utils.Logger.Swallow("DebugForm." + where, ex); }
            };
        }

        /// <summary>
        /// Briefly confirms on the button itself that something happened, then restores
        /// its caption. Copy has no other visible result — the text goes somewhere the
        /// user cannot see — so without this a successful copy and a silently failed one
        /// looked exactly alike.
        /// </summary>
        private void FlashButton(Button b, string confirmation)
        {
            if (b == null) { return; }

            // A second press while the first confirmation is still up must restore the REAL
            // caption. Reading b.Text here used to capture the confirmation itself, so a
            // double-click on Copy left the button reading "Copied ✓" for good.
            if (!_flashOriginal.TryGetValue(b, out string original))
            {
                original = b.Text;
                _flashOriginal[b] = original;
            }
            if (_flashTimers.TryGetValue(b, out System.Windows.Forms.Timer running))
            {
                try { running.Stop(); running.Dispose(); } catch { }
            }

            b.Text = confirmation;
            var t = new System.Windows.Forms.Timer { Interval = 1400 };
            _flashTimers[b] = t;
            t.Tick += (s, e) =>
            {
                t.Stop();
                t.Dispose();
                _flashTimers.Remove(b);
                _flashOriginal.Remove(b);
                try { if (!IsDisposed && !b.IsDisposed) { b.Text = original; } } catch { }
            };
            t.Start();
        }

        // The caption each flashing button goes back to, and the timer that will put it back.
        // Stopped when the window closes (see the FormClosed handler), so no timer fires
        // against a disposed button.
        private readonly System.Collections.Generic.Dictionary<Button, string> _flashOriginal =
            new System.Collections.Generic.Dictionary<Button, string>();
        private readonly System.Collections.Generic.Dictionary<Button, System.Windows.Forms.Timer> _flashTimers =
            new System.Collections.Generic.Dictionary<Button, System.Windows.Forms.Timer>();

        /// <summary>
        /// Rebuilds the stats header, colouring each line by what it MEANS: warnings
        /// amber, hard failures red, healthy/armed states green. The plain-Label version
        /// rendered a wall of identical grey text in which a "⚠ RESTART TEMPO" line was
        /// no more visible than the frame rate.
        /// </summary>
        private void RefreshStats()
        {
            // Minimised, nobody can read them: the report is not built (it asks every subsystem) nor
            // repainted. Twice a second for as long as the window sat minimised, it was. They are rebuilt
            // within a tick of the restore (see FlushPending).
            if (WindowState == FormWindowState.Minimized)
            {
                _statsStale = true;
                return;
            }
            // Round 62: a hold in here is Live debug's own (UiStallWatch names it so).
            using var doing = UiStallWatch.Doing("Live debug rebuilding its stats");

            // Held still while paused, or while text in the stats is selected or being selected.
            // They are rebuilt from scratch twice a second and something in them changes every
            // time, so a selection was wiped within half a second: copying one line out of the
            // stats was a race nobody won. The title says when they are held.
            bool hold = (_pause != null && _pause.Checked) || StatsSelectionInProgress();
            SetStatsHeldTitle(hold);
            if (hold) { return; }

            string text;
            try
            {
                text = _statsProvider != null ? _statsProvider() : "";
            }
            catch (Exception ex)
            {
                text = "(stats error: " + ex.Message + ")";
            }

            // Say so when a tag has been seen that the colour table has no entry for.
            // Those lines render as ordinary Info and look like everything else, so the
            // table falling behind the code is otherwise invisible — which is exactly how
            // [Macros], [history] and [sidebar] went uncoloured without anyone noticing.
            string[] unknown = UncategorisedTags();
            if (unknown.Length > 0)
            {
                text += Environment.NewLine + "⚠ uncategorised log tags (shown without a colour): ["
                        + string.Join("], [", unknown) + "]";
            }

            if (text == _lastStats)
            {
                return;                     // unchanged — don't destroy the user's selection
            }
            _lastStats = text;

            // Remember where the user had scrolled to. Rebuilding the panel resets the
            // view to the top, and because parts of these stats change every half second
            // (times, counters) that happened CONSTANTLY — anything below the fold was
            // impossible to read, because it jumped back the moment you scrolled to it.
            // The event log below already preserved its position; the stats never did.
            var scroll = Point.Empty;
            bool captured = false;
            string anchor = null;
            int anchorY = 0;
            try
            {
                if (_stats.IsHandleCreated)
                {
                    SendMessage(_stats.Handle, EM_GETSCROLLPOS, IntPtr.Zero, ref scroll);
                    captured = true;
                    // Scrolled down: the section being read, so the view stays on IT when lines come or go above it.
                    if (scroll.Y > 0) { anchor = StatsAnchor(out anchorY); }
                }
            }
            catch { }

            SetRedraw(_stats, false);
            try
            {
                var lines = new System.Collections.Generic.List<string>();
                foreach (string line in text.Split('\n')) { lines.Add(line.TrimEnd('\r')); }
                _statsLines = lines;
                UpdateSectionPicker(lines);
                bool done = false;
                try
                {
                    // One assignment, not one append per line — ~2.5 ms instead of ~47 ms,
                    // twice a second (see BuildLinesRtf).
                    _stats.Rtf = BuildLinesRtf(lines, StatsColorFor, _stats.Font, false, warningTails: true);
                    done = true;
                }
                catch (Exception ex) { Utils.Logger.Swallow("DebugForm stats", ex); }

                if (!done)
                {
                    _stats.Clear();
                    foreach (string l in lines)
                    {
                        _stats.SelectionStart = _stats.TextLength;
                        _stats.SelectionLength = 0;
                        _stats.SelectionColor = StatsColorFor(l);
                        _stats.AppendText(l + Environment.NewLine);
                    }
                }

                // Back where the reader was BEFORE painting resumes. Put back after it, the new text was scrolled on the
                // screen from where the rebuild had left it: Windows moved the old picture by a line or two and the repaint
                // moved it back — the stats shook twice a second for anyone scrolled down (scratchpad/debugbars: ten of ten
                // rebuilds moved the text on show). Held, the view simply repaints where it was.
                try
                {
                    if (captured)
                    {
                        SendMessage(_stats.Handle, EM_SETSCROLLPOS, IntPtr.Zero, ref scroll);
                        // A line that came or went above the section being read (a Health warning, a line that shows only
                        // sometimes) moved that section by a line: the same pixel place showed other text, and what was read
                        // jumped. The view follows the section instead, to the pixel.
                        if (anchor != null) { KeepStatsAnchor(anchor, anchorY, scroll); }
                    }
                }
                catch { }
            }
            finally
            {
                SetRedraw(_stats, true);
            }
        }

        /// <summary>The stats' lines as last shown, one per line of the pane (WordWrap is off): for the section anchor.</summary>
        private System.Collections.Generic.List<string> _statsLines = new System.Collections.Generic.List<string>();

        /// <summary>
        /// The section heading at or above the first line in the stats' view — as its name and which one of that name it is
        /// ("Captions#0") — and where its line is now, in pixels from the top of the pane; null when there is none above.
        /// </summary>
        private string StatsAnchor(out int y)
        {
            y = 0;
            System.Collections.Generic.List<string> lines = _statsLines;
            if (lines == null || lines.Count == 0) { return null; }
            int first = (int)SendMessage(_stats.Handle, EM_GETFIRSTVISIBLELINE, IntPtr.Zero, IntPtr.Zero);
            for (int i = Math.Min(first, lines.Count - 1); i >= 0; i--)
            {
                var m = HeadingRx.Match(lines[i]);
                if (!m.Success) { continue; }
                int at = _stats.GetFirstCharIndexFromLine(i);
                if (at < 0) { return null; }
                y = _stats.GetPositionFromCharIndex(at).Y;
                return HeadingKey(lines, i, m.Groups[1].Value);
            }
            return null;
        }

        /// <summary>"Name#n": the heading's name and how many headings of that name come before it.</summary>
        private static string HeadingKey(System.Collections.Generic.List<string> lines, int index, string name)
        {
            int n = 0;
            for (int i = 0; i < index; i++)
            {
                var m = HeadingRx.Match(lines[i]);
                if (m.Success && m.Groups[1].Value == name) { n++; }
            }
            return name + "#" + n;
        }

        /// <summary>Scrolls the stats so the section <paramref name="key"/> is <paramref name="y"/> pixels from the top again.</summary>
        private void KeepStatsAnchor(string key, int y, Point scroll)
        {
            System.Collections.Generic.List<string> lines = _statsLines;
            var seen = new System.Collections.Generic.Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < lines.Count; i++)
            {
                var m = HeadingRx.Match(lines[i]);
                if (!m.Success) { continue; }
                string name = m.Groups[1].Value;
                seen.TryGetValue(name, out int n);
                seen[name] = n + 1;
                if (name + "#" + n != key) { continue; }
                int at = _stats.GetFirstCharIndexFromLine(i);
                if (at < 0) { return; }
                int moved = _stats.GetPositionFromCharIndex(at).Y - y;
                if (moved != 0)
                {
                    var want = new Point(scroll.X, Math.Max(0, scroll.Y + moved));
                    SendMessage(_stats.Handle, EM_SETSCROLLPOS, IntPtr.Zero, ref want);
                }
                return;
            }
            // The section is gone: the view stays where it was.
        }

        /// <summary>How many of the audit's findings in Live debug have gone to the log this session (the rest: Live debug only).</summary>
        private static int s_coverAuditLogged;

        /// <summary>
        /// The cover audit the main window runs over its own scroll bars twice a second (MainForm.RunCoverAudit), here over this
        /// window's: Tempo's bar over each pane compared with Windows' bar under it, and one that is not where its bar is — or
        /// shows with none under it, or is missing over one — put right and logged. Both panes are rebuilt all the time, and
        /// nothing in this window put a cover right if one was ever left behind (round 56).
        /// </summary>
        private void AuditCovers()
        {
            if (IsDisposed || !IsHandleCreated || !Visible || WindowState == FormWindowState.Minimized) { return; }
            var found = new System.Collections.Generic.List<string>();
            if (ScrollSkins.Audit(this, found) == 0) { return; }
            foreach (string what in found)
            {
                string line = "[layout] a scroll bar in Live debug was not where it belongs: " + what + ".";
                if (s_coverAuditLogged < 30)
                {
                    s_coverAuditLogged++;
                    Utils.Logger.Info(line + (s_coverAuditLogged == 30 ? " (The next ones this session go to Live debug only.)" : ""));
                }
                else { Utils.Logger.Debug(line); }
            }
        }

        /// <summary>True while text in the stats is selected (with the pane focused) or a selection is being dragged.</summary>
        private bool StatsSelectionInProgress()
        {
            try
            {
                if (_stats == null || _stats.IsDisposed || !_stats.IsHandleCreated) { return false; }
                if (_stats.ContainsFocus && _stats.SelectionLength > 0) { return true; }
                // A drag that began in the pane holds the mouse there (its thumb, its arrows, a selection), wherever the pointer
                // has gone since — off the bar's side, below the window (round 69: the bounds alone let a rebuild in mid-drag).
                if (_stats.Capture) { return true; }
                // Mid-drag the selection can still be empty: the button is down over the pane — its text or its scroll
                // bar. The bounds, as the log's check has it: the client area left out the bar, so the stats were
                // rebuilt under a thumb being dragged, and every rebuild put the view back where the drag began.
                return (Control.MouseButtons & MouseButtons.Left) != 0 && _stats.Parent != null
                       && _stats.Parent.RectangleToScreen(_stats.Bounds).Contains(Control.MousePosition);
            }
            catch { return false; }
        }

        private string _baseTitle;

        private void SetStatsHeldTitle(bool held)
        {
            if (_baseTitle == null) { return; }
            string want = held ? _baseTitle + "  ·  " + Utils.Localization.T("stats held") : _baseTitle;
            if (Text != want) { Text = want; }
        }

        // A section heading: a line that starts, unindented, with a short name and a colon —
        // "Health: …", "Local API: …", "2nd cursor: …".
        private static readonly System.Text.RegularExpressions.Regex HeadingRx =
            new System.Text.RegularExpressions.Regex(@"^([A-Z0-9][A-Za-z0-9 /&.\-]{1,22}):\s",
                                                     System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>Lists the report's section headings in the picker, when they change.</summary>
        private void UpdateSectionPicker(System.Collections.Generic.List<string> lines)
        {
            if (_sectionPicker == null || _sectionPicker.IsDisposed || _sectionPicker.DroppedDown) { return; }
            var headings = new System.Collections.Generic.List<string>();
            foreach (string l in lines)
            {
                var m = HeadingRx.Match(l);
                if (m.Success && !headings.Contains(m.Groups[1].Value)) { headings.Add(m.Groups[1].Value); }
            }
            string key = string.Join("|", headings);
            if (key == _sectionKey) { return; }
            _sectionKey = key;
            _sectionPicker.BeginUpdate();
            try
            {
                while (_sectionPicker.Items.Count > 1) { _sectionPicker.Items.RemoveAt(1); }
                foreach (string h in headings) { _sectionPicker.Items.Add(h); }
            }
            finally { _sectionPicker.EndUpdate(); }
        }

        private const int EM_GETFIRSTVISIBLELINE = 0x00CE;
        private const int EM_LINESCROLL = 0x00B6;

        /// <summary>
        /// Scrolls the stats so <paramref name="heading"/>'s line is at the top. The next rebuild keeps
        /// the view where it is (see RefreshStats), so the jump sticks.
        /// </summary>
        private void ScrollStatsTo(string heading)
        {
            if (string.IsNullOrEmpty(heading) || _stats == null || !_stats.IsHandleCreated) { return; }
            string[] lines = _stats.Lines;
            int target = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].StartsWith(heading + ":", StringComparison.Ordinal)) { target = i; break; }
            }
            if (target < 0) { return; }
            int first = (int)SendMessage(_stats.Handle, EM_GETFIRSTVISIBLELINE, IntPtr.Zero, IntPtr.Zero);
            SendMessage(_stats.Handle, EM_LINESCROLL, IntPtr.Zero, (IntPtr)(target - first));
        }

        private Color StatsColorFor(string line)
        {
            // Health markers win: ✗ = a hard error (red), ✓ = all-clear (green).
            if (line.StartsWith("✗", StringComparison.Ordinal)) { return _errorColor; }
            if (line.StartsWith("Health: ✓", StringComparison.Ordinal) ||
                line.StartsWith("✓", StringComparison.Ordinal)) { return _goodColor; }
            // Indented warnings count too. Detail lines such as "  ⚠ the watched window
            // returns a BLANK image" used to fall through to the indentation rule below
            // and render MUTED — the one kind of line meant to stand out came out
            // quieter than the heading above it.
            string lead = line.TrimStart(' ');
            if (lead.StartsWith("⚠", StringComparison.Ordinal) ||
                line.StartsWith("Health: ⚠", StringComparison.Ordinal)) { return _warnColor; }
            if (line.IndexOf("DROPPED", StringComparison.Ordinal) >= 0 ||
                line.IndexOf("too slow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                line.IndexOf("Couldn't", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return _errorColor;
            }
            if (line.IndexOf("ARMED", StringComparison.Ordinal) >= 0 ||
                line.IndexOf("[ACTING]", StringComparison.Ordinal) >= 0)
            {
                return _goodColor;
            }
            // Indented continuation lines are detail — mute them so the section
            // headings carry the eye down the panel.
            if (line.StartsWith("  ", StringComparison.Ordinal)) { return _statsLabelColor; }
            return _infoColor;
        }

        /// <summary>
        /// The parsed filter box. Rebuilt when the text settles rather than per line: a
        /// reload asks this question 1500 times, and re-parsing the query each time was pure
        /// waste on the UI thread.
        /// </summary>
        private Utils.LogFilter _parsedFilter = Utils.LogFilter.Parse("");

        private bool PassesFilter(string line)
        {
            if (_problemsOnly.Checked && !IsProblem(line))
            {
                return false;
            }
            return _parsedFilter.IsMatch(line);
        }

        /// <summary>
        /// A warning or an error, by the LEVEL the logger wrote — read from where it is, as the filter's
        /// level: reads it. Searching for "[WARN]" / "[ERROR]" anywhere in the line counted an INFO line
        /// that merely quoted one (a script's output, a window title) as a problem: Problems only listed
        /// it, the colours made it red, and level:error — the same question — said no.
        /// </summary>
        private static bool IsProblem(string line)
        {
            string level = Utils.LogLine.LevelOf(line);
            return level == "WARN" || level == "ERROR";
        }

        /// <summary>
        /// The subsystem tag a line carries ("Captions", "2nd cursor", …), or null when
        /// it has none.
        ///
        /// Parsed from a fixed position rather than searched for anywhere in the line.
        /// That distinction is the whole point: the old classifier asked "does this line
        /// CONTAIN the word 'Engine '/'update'/'profile'?", and log lines quote text the
        /// user can influence — translated UI captions, window titles, transcribed
        /// speech. In the shipped log, all 30 lines that matched the clicker's
        /// <c>"Engine "</c> test were German layout warnings quoting the caption
        /// setting "GPU-Engine ausprobieren". Not one was about the clicker. Reading the
        /// tag from where the tag actually is cannot be fooled that way.
        /// </summary>
        // One reader for the whole app, in Utils/LogLine.cs. It also fixed a blind spot this
        // copy had: anchoring on the literal "[INFO] " meant no WARNING and no ERROR line
        // carried a tag, so "which subsystem is complaining" — the question the window exists
        // to answer — had no answer for exactly those lines.
        private static string TagOf(string line) => Utils.LogLine.TagOf(line);

        /// <summary>
        /// Which subsystem each tag belongs to.
        ///
        /// This table is the contract between the app's logging and this window's
        /// colours, and it is deliberately EXHAUSTIVE over the tags Tempo emits. Half of
        /// them had no entry before and rendered in undifferentiated white — including
        /// [Python], [2nd cursor], [2nd mouse], [Model], [Overlay], [OwnVoice],
        /// [WordFix], [window] and [Tray] — while the legend advertised a "clicker"
        /// colour that nothing in the entire codebase could ever produce, because no line
        /// anywhere was tagged [Clicker].
        ///
        /// Ordinal-ignore-case, so [ui] and [UI] cannot drift apart. Indexer syntax
        /// rather than <c>{ "k", v }</c> pairs on purpose: a duplicate key here would
        /// throw inside a static constructor, i.e. crash the diagnostic window on open.
        /// Duplicates are caught by the source probe instead, where the cost of being
        /// wrong is a failed check rather than a failed launch.
        /// </summary>
        private static readonly System.Collections.Generic.Dictionary<string, LineKind> TagKinds =
            new System.Collections.Generic.Dictionary<string, LineKind>(StringComparer.OrdinalIgnoreCase)
            {
                // Speech and captions, end to end: the engine, the model manager, the
                // word fixer and the on-screen bar.
                ["Captions"] = LineKind.Captions,
                ["Captions tab"] = LineKind.Captions,
                ["TempoTranscriber"] = LineKind.Captions,
                ["Model"] = LineKind.Captions,
                ["WordFix"] = LineKind.Captions,
                ["Overlay"] = LineKind.Captions,

                ["Movement"] = LineKind.Movement,

                // Sound and who is making it.
                ["Audio"] = LineKind.Audio,
                ["Voice"] = LineKind.Audio,
                ["OwnVoice"] = LineKind.Audio,
                ["Face"] = LineKind.Audio,

                // Input Tempo READS: devices, the global hotkeys, the low-level hooks,
                // and the second physical mouse.
                ["Keyboard"] = LineKind.Input,
                ["Devices"] = LineKind.Input,
                ["Hotkeys"] = LineKind.Input,
                ["Hooks"] = LineKind.Input,
                // [Guard] is the shortcut guard (Native/ShortcutGuard): Windows' own shortcuts held back
                // while a run lasts, and the hook it does that with.
                ["Guard"] = LineKind.Input,
                // [RawInput] is the one shared raw-mouse registration (Native/RawMouseHub) the second mouse,
                // the macro recorder and the raw mouse readout listen through: registered, released, refused.
                ["RawInput"] = LineKind.Input,
                ["2nd mouse"] = LineKind.Input,
                // [Features] is Settings › Disable features: a feature turned off or on, and the hotkeys it lets go of —
                // which keys Tempo still answers is an input question.
                ["Features"] = LineKind.Input,

                // Input Tempo WRITES: the click engine, macro record/playback, and the
                // second cursor, which is a clicking automaton of its own.
                ["Clicker"] = LineKind.Clicker,
                ["Macro"] = LineKind.Clicker,
                // [Macros] as well as [Macro]: the ENGINE tags its lines with the
                // singular (MacroPlayer, MacroRecorder) and the TAB with the plural
                // (quick-play slots, delete, the recycle bin). Only the singular was
                // mapped, so every line about deleting or restoring a macro — exactly
                // what you open this window to check — rendered uncoloured.
                ["Macros"] = LineKind.Clicker,
                ["2nd cursor"] = LineKind.Clicker,
                // [Anti-Freeze] is the click engine holding its clicks while the window it clicks stops answering,
                // and letting them go again — a run's own story, so it reads in the clicker's colour.
                ["Anti-Freeze"] = LineKind.Clicker,

                // Script steps run a whole external process, with failure modes nothing
                // else here has — no interpreter, a timeout, a non-zero exit.
                ["Python"] = LineKind.Script,

                // Lifecycle and housekeeping.
                ["startup"] = LineKind.System,
                ["shutdown"] = LineKind.System,
                ["cleanup"] = LineKind.System,
                ["Restart"] = LineKind.System,
                ["SelfCheck"] = LineKind.System,
                ["Icon"] = LineKind.System,
                // [Logo] is the animated custom logo: how many frames it decoded, how
                // long the loop is, or why it is showing still. It sits beside [Icon] for
                // the same reason — "my logo isn't doing what I set" is one question, and
                // splitting its answer across a coloured tag and an uncoloured one would
                // hide half of it.
                ["Logo"] = LineKind.System,
                // [Install] is the Settings > Apps entry being corrected — the version
                // Windows shows, and a repaired Uninstall button. Rare, and exactly the
                // kind of line you go looking for when Control Panel disagrees with the
                // app.
                ["Install"] = LineKind.System,
                // [OS] names the Windows this is running on and says whether it is older
                // than Tempo supports. First line of any bug report.
                ["OS"] = LineKind.System,
                ["Notify"] = LineKind.System,
                ["Tray"] = LineKind.System,
                ["Update"] = LineKind.System,
                // [GitHub] is every request to GitHub's API (the update check, the release check behind
                // the Official ID): the answer, the requests left this hour, a rate-limit pause.
                ["GitHub"] = LineKind.System,
                ["Uninstall"] = LineKind.System,
                // [About] is the About box: its licences file, its update line (debugfit found it uncoloured, 2026-11-16).
                ["About"] = LineKind.System,

                // Trust and storage. Both were falling through to the uncategorised
                // safety net: [Integrity] is the tamper check's verdict — the one
                // subsystem a user is most likely to open this window to read — and
                // [Store] is every atomic file write, which is what you want when a
                // setting or a profile did not survive a restart.
                ["Integrity"] = LineKind.System,
                ["Store"] = LineKind.System,
                // [history] is the session-history store trimming or failing to write —
                // the other half of "where did my data go", alongside [Store].
                ["history"] = LineKind.System,
                ["Welcome"] = LineKind.System,
                ["Settings"] = LineKind.System,
                ["Profiles"] = LineKind.System,
                ["UI"] = LineKind.System,
                // [Overlays] is the running badges (clicking, playing, recording): moved, faded, put back.
                // Not [Overlay], which is the caption bar.
                ["Overlays"] = LineKind.System,
                // [Display] is the HDR colour correction switching on or off, as the window
                // moves between an HDR and an SDR screen or HDR is toggled in Windows.
                ["Display"] = LineKind.System,
                // [sidebar] is the nav-rail table check. It only ever warns, so severity
                // colours it anyway — but relying on that would leave it uncoloured the
                // day someone adds an Info line under the same tag.
                ["sidebar"] = LineKind.System,
                ["window"] = LineKind.System,
                // [TabWindow] is a tab opened in a window of its own and put back (MainForm.TabWindows.cs).
                ["TabWindow"] = LineKind.System,
                ["perf"] = LineKind.System,
                // [motion] is the animations (UI/Motion.cs, WindowMotion.cs): a way in or out slow to start.
                ["motion"] = LineKind.System,
                // [stall] is the window-freeze watch (UI/UiStallWatch): "the window did not respond for 2.4 s",
                // with what was running. It sits with [perf]: the same question, how long things take.
                ["stall"] = LineKind.System,
                // [scroll] is the wheel's autoscroll (UI/WheelAutoScroll.cs, round 67): started on what, ended by what. Debug only.
                ["scroll"] = LineKind.System,
                ["Debug"] = LineKind.System,
                // [Session] is Windows locked and unlocked (nothing can press a key while it is locked), [Power] the PC
                // going to sleep and waking — both written at Info and both plain until round 66, the only uncoloured
                // tags left (a source scan found them with [status]).
                ["Session"] = LineKind.System,
                ["Power"] = LineKind.System,
                // [Log] is the log file itself being switched back on from Settings.
                ["Log"] = LineKind.System,
                // [Data] is restore points: the copy taken when a new build first starts, and a
                // scheduled restore. It belongs with [Store] — "where did my data go" again.
                ["Data"] = LineKind.System,
                // [WebUI] is the experimental HTML Settings page; [Drag] is the window move loop
                // (the drag-lag work); [crash] is the crash-count warning at startup.
                ["WebUI"] = LineKind.System,
                ["Drag"] = LineKind.System,
                ["crash"] = LineKind.System,

                // The Roblox account manager, which arrived with ninety-odd log lines and no entry
                // here, so every one of them rendered uncoloured and the stats header listed five
                // "uncategorised" tags: the vault, sign-in through a real browser, launching and the
                // multi-instance lock closer, and the local API. It is the subsystem people now run
                // live beside a game, so it gets its own colour rather than a share of System's.
                ["Accounts"] = LineKind.Accounts,
                ["Vault"] = LineKind.Accounts,
                ["Roblox"] = LineKind.Accounts,
                ["RobloxLogin"] = LineKind.Accounts,
                ["AccountApi"] = LineKind.Accounts,
                // [AntiAfk] is the Roblox anti-AFK presses (Utils/RobloxAntiAfk.cs): pressed, held back and why, warned.
                ["AntiAfk"] = LineKind.Accounts,

                // High-frequency chatter, dimmed so the events above stand out.
                ["Trace"] = LineKind.Trace,
                ["Move"] = LineKind.Trace,
                ["layout"] = LineKind.Trace,
                // [status] is the status bar fitting its width (Debug, at every resize across a step): chatter, like [layout].
                ["status"] = LineKind.Trace,
            };

        /// <summary>
        /// Classifies a log line into a subsystem category. Severity wins first (an
        /// ERROR is red whatever it is about), then the subsystem tag the line carries.
        /// </summary>
        /// <summary>
        /// Tags seen in the log that TagKinds has no entry for.
        ///
        /// The table above claims to be exhaustive, and it was not: [Macros], [history]
        /// and [sidebar] were all being written and none of them had a colour. Nothing
        /// announced that — an uncategorised line looks like an ordinary one, so the only
        /// way to notice was to go looking. This records them instead, and the stats
        /// header says so, which turns "the table quietly fell behind the code" into
        /// something the window reports about itself.
        ///
        /// Deliberately not logged: this runs from the classifier while rendering the
        /// log, and writing a log line from there would feed the thing it is reading.
        /// </summary>
        private static readonly System.Collections.Generic.SortedSet<string> UnknownTags =
            new System.Collections.Generic.SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly object UnknownTagsSync = new object();

        internal static string[] UncategorisedTags()
        {
            lock (UnknownTagsSync)
            {
                var a = new string[UnknownTags.Count];
                UnknownTags.CopyTo(a);
                return a;
            }
        }

        private static LineKind KindOf(string line)
        {
            // By the level the logger wrote (see IsProblem), not by "[ERROR]" anywhere in the text.
            string level = Utils.LogLine.LevelOf(line);
            if (level == "ERROR") { return LineKind.Error; }
            if (level == "WARN") { return LineKind.Warn; }

            string tag = TagOf(line);
            if (tag != null && TagKinds.TryGetValue(tag, out LineKind kind))
            {
                return kind;
            }

            if (tag != null)
            {
                lock (UnknownTagsSync)
                {
                    // Capped: Logger.Swallow builds its tag from a method name, so a
                    // pathological run could otherwise add one entry per call site.
                    if (UnknownTags.Count < 40) { UnknownTags.Add(tag); }
                }
            }

            // No tag, or one added since this table was last reviewed. Every
            // Logger.Info call site in Tempo is tagged, so nothing routine lands here —
            // it is the safety net for a new tag and for text pasted in from elsewhere,
            // and it stays plain rather than guessing a subsystem from prose.
            return LineKind.Info;
        }

        private Color ColorForKind(LineKind kind)
        {
            switch (kind)
            {
                case LineKind.Error: return _errorColor;
                case LineKind.Warn: return _warnColor;
                case LineKind.Captions: return CapColor;
                case LineKind.Movement: return MoveColor;
                case LineKind.Audio: return AudioColor;
                case LineKind.Input: return InputColor;
                case LineKind.Clicker: return ClickColor;
                case LineKind.Script: return ScriptColor;
                case LineKind.System: return SysColor;
                case LineKind.Accounts: return AcctColor;
                case LineKind.Trace: return TraceColor;
                default: return _infoColor;
            }
        }

        private Color ColorFor(string line)
        {
            // A run's divider (round 41) in the accent, so a restart stands out in the stream.
            if (IsDivider(line))
            {
                return _titleTheme != null ? Theme.Readable(_titleTheme.Accent, _titleTheme.InputBackground, 3.0) : _infoColor;
            }
            LineKind kind = KindOf(line);
            // Errors/warnings always keep their severity colour. The per-subsystem hues
            // are optional — the checkbox lets the user fall back to the plain
            // severity-only scheme.
            if (kind == LineKind.Error) { return _errorColor; }
            if (kind == LineKind.Warn) { return _warnColor; }
            if (_colourByKind != null && !_colourByKind.Checked) { return _infoColor; }
            return ColorForKind(kind);
        }

        // ── Drawing many lines at once ─────────────────────────────────────────────
        //
        // BOTH panes used to be filled a line at a time: move the caret to the end, set a
        // colour, AppendText, then select each filter match and set its highlight. Every one
        // of those is a separate message to the RichEdit control, which re-lays-out after
        // each. Measured with the real window (scratchpad/debugcost):
        //   · the stats pane, rebuilt every 500 ms: ~47 ms a time, up to 105 ms — about a
        //     tenth of the UI thread, the whole time Live debug was open;
        //   · the event log's full reload, which OPENING the window and every pause in the
        //     filter box trigger: 2.6 s for a 1,500-line ring, 4.4 s when every line matched
        //     the filter — Tempo frozen for all of it.
        // Built as one RTF string and handed over in ONE assignment, the same content —
        // identical text, identical colours, highlights included — takes ~2.5 ms for the
        // stats pane. The per-line path stays as the fallback if RTF is ever refused.

        /// <summary>
        /// RTF for <paramref name="lines"/>: each line in the colour <paramref name="colourOf"/>
        /// gives it, with the filter's matches highlighted when <paramref name="highlight"/> is
        /// set, in <paramref name="font"/>. Each line ends with a paragraph mark, exactly as
        /// AppendText(line + NewLine) left it.
        /// </summary>
        private string BuildLinesRtf(System.Collections.Generic.IList<string> lines, Func<string, Color> colourOf,
                                     Font font, bool highlight, bool warningTails = false)
        {
            var rtf = new RtfBuilder(font, lines.Count * 96);
            foreach (string raw in lines)
            {
                string line = raw ?? "";
                Color fore = colourOf(line);
                // The stats' warnings written part-way along a line — "Macros: 21 in the library … ⚠ turned OFF in Settings",
                // "Display: … ⚠ HDR lightens Tempo's dark colours…" — were the colour of the line around them: a ⚠ coloured
                // the line only when it led it, so the warning read like any other detail (round 66, "missing textcolor").
                // From the mark to the end of the line in the warning's (or the error's) colour.
                int tail = warningTails ? WarningTailStart(line) : -1;
                if (tail > 0)
                {
                    bool error = line[tail] == '✗';
                    rtf.Run(line.Substring(0, tail), fore);
                    rtf.Run(line.Substring(tail), error ? _errorColor : _warnColor);
                }
                else if (highlight)
                {
                    int at = 0;
                    foreach (var span in _parsedFilter.Highlights(line))
                    {
                        int s = Math.Max(at, Math.Min(span.Key, line.Length));
                        int e = Math.Min(line.Length, span.Key + span.Value);
                        if (e <= s) { continue; }
                        rtf.Run(line.Substring(at, s - at), fore);
                        rtf.Run(line.Substring(s, e - s), _matchForeColor, _matchBackColor);
                        at = e;
                    }
                    rtf.Run(line.Substring(at), fore);
                }
                else
                {
                    rtf.Run(line, fore);
                }
                rtf.EndLine();
            }
            return rtf.ToRtf();
        }

        /// <summary>
        /// Where a warning (⚠) or an error mark (✗) starts part-way along a stats line, after a space — not at its start
        /// (StatsColorFor colours a line that leads with one whole); -1 when there is none.
        /// </summary>
        internal static int WarningTailStart(string line)
        {
            if (string.IsNullOrEmpty(line)) { return -1; }
            int lead = 0;
            while (lead < line.Length && line[lead] == ' ') { lead++; }
            for (int i = lead + 1; i < line.Length; i++)
            {
                if ((line[i] == '⚠' || line[i] == '✗') && line[i - 1] == ' ') { return i; }
            }
            return -1;
        }

        private void AppendColored(string line)
        {
            int start = _log.TextLength;
            _log.SelectionStart = start;
            _log.SelectionLength = 0;
            _log.SelectionColor = ColorFor(line);
            _log.AppendText(line + Environment.NewLine);

            // Mark WHY this line is here. On a filtered view of a busy log, a line can match
            // on a word buried 200 characters in, and picking it out by eye is the slow part
            // of reading the thing. Only the words actually searched for are marked — an
            // excluded term has, by definition, no hit to point at.
            if (!_parsedFilter.HasHighlightableText) { return; }
            foreach (var span in _parsedFilter.Highlights(line))
            {
                try
                {
                    _log.SelectionStart = start + span.Key;
                    _log.SelectionLength = span.Value;
                    _log.SelectionBackColor = _matchBackColor;
                    _log.SelectionColor = _matchForeColor;
                }
                catch { break; }
            }
            // Leave the caret past the end with default colours, or the NEXT append inherits
            // the highlight and paints an unmatched line as if it had matched.
            _log.SelectionStart = _log.TextLength;
            _log.SelectionLength = 0;
            _log.SelectionBackColor = _log.BackColor;
        }

        /// <summary>
        /// Moves the view to the next (or previous) highlighted match and selects it.
        /// Wraps around, because a search that silently stops at the end of a 1500-line log
        /// reads as "no more matches" when there are twenty above you.
        /// </summary>
        // Enter in the filter box has already jumped once on the current query (see its KeyDown).
        private bool _enterJumped;

        private void JumpToMatch(bool forward, bool focusLog = true)
        {
            if (_parsedFilter == null || !_parsedFilter.HasHighlightableText) { return; }
            string text = _log.Text;
            if (string.IsNullOrEmpty(text)) { return; }

            var hits = _parsedFilter.Highlights(text);
            if (hits.Count == 0) { return; }

            int caret = _log.SelectionStart;
            int target = -1;
            if (forward)
            {
                foreach (var h in hits) { if (h.Key > caret) { target = h.Key; break; } }
                if (target < 0) { target = hits[0].Key; }                 // wrap to the first
            }
            else
            {
                for (int i = hits.Count - 1; i >= 0; i--)
                {
                    if (hits[i].Key < caret) { target = hits[i].Key; break; }
                }
                if (target < 0) { target = hits[hits.Count - 1].Key; }    // wrap to the last
            }

            int len = 0;
            foreach (var h in hits) { if (h.Key == target) { len = h.Value; break; } }
            try
            {
                _log.SelectionStart = target;
                _log.SelectionLength = len;
                _log.ScrollToCaret();
                // The log keeps showing the selection without focus (HideSelection is off), so Enter in
                // the filter box can leave the caret where it is and be pressed again.
                if (focusLog) { _log.Focus(); }
            }
            catch { }
        }

        // ── The panes' right-click menus (round 67) ──────────────────────────────────────────────────────────────────────
        //
        // Neither pane had a menu: a right-click did nothing at all, not even Copy, in the window whose job is getting text out
        // to a bug report. Now the event log's menu copies the line under the pointer, steps to the next or the previous problem
        // (the warnings and errors, wherever they are in thousands of lines — without filtering away what came around them),
        // shows only the subsystem of that line or hides it, filters by the words selected, and goes back to the newest lines.
        // The stats' menu copies the section under the pointer whole (its heading and its detail lines), or jumps to a section.
        // Built afresh as each opens, for the line it opened on; opened from the keyboard (the menu key, Shift+F10) they act on
        // the caret's line.

        private ContextMenuStrip _logMenu, _statsMenu;
        private Point _menuAt;          // where the right button went down over a pane (its client point)
        private bool _menuByMouse;

        private void BuildPaneMenus(Theme theme)
        {
            _logMenu = MakePaneMenu(theme, _log, FillLogMenu);
            _statsMenu = MakePaneMenu(theme, _stats, FillStatsMenu);
        }

        private ContextMenuStrip MakePaneMenu(Theme theme, RichTextBox pane, Action<ContextMenuStrip> fill)
        {
            var menu = new ContextMenuStrip { ShowImageMargin = false };
            ThemeManager.ThemeMenu(menu, theme);
            try { MenuOpenAnimation.Attach(menu); } catch (Exception ex) { Utils.Logger.Swallow("DebugForm.menuAnimation", ex); }
            menu.Opening += (s, e) =>
            {
                try
                {
                    // Last time's items go, and with them any submenu's window.
                    var old = new ToolStripItem[menu.Items.Count];
                    menu.Items.CopyTo(old, 0);
                    menu.Items.Clear();
                    foreach (ToolStripItem item in old) { item.Dispose(); }
                    fill(menu);
                    e.Cancel = menu.Items.Count == 0;
                }
                catch (Exception ex)
                {
                    Utils.Logger.Swallow("DebugForm.paneMenu", ex);
                    e.Cancel = true;
                }
            };
            // Cleared as it closes, after its click has run (a click comes before Closed): the next opening starts again from the
            // pointer, or the caret.
            menu.Closed += (s, e) => _menuByMouse = false;
            pane.MouseDown += (s, e) =>
            {
                if (e.Button != MouseButtons.Right) { return; }
                _menuAt = e.Location;
                _menuByMouse = true;
            };
            pane.ContextMenuStrip = menu;
            return menu;
        }

        private static void DisposeMenu(ref ContextMenuStrip menu)
        {
            if (menu == null) { return; }
            try
            {
                // The renderer holds a timer; the getter hands back the SHARED default one when none was set — never disposed.
                ThemedMenuRenderer own = menu.RenderMode == ToolStripRenderMode.Custom ? menu.Renderer as ThemedMenuRenderer : null;
                menu.Dispose();
                own?.Dispose();
            }
            catch { }
            menu = null;
        }

        /// <summary>The line the menu is about: under the pointer when the right button opened it, else the caret's. -1: none.</summary>
        private int MenuLine(RichTextBox pane)
        {
            try
            {
                int at = _menuByMouse && pane.ClientRectangle.Contains(_menuAt)
                    ? pane.GetCharIndexFromPosition(_menuAt)
                    : pane.SelectionStart;
                return pane.TextLength == 0 ? -1 : pane.GetLineFromCharIndex(Math.Max(0, Math.Min(pane.TextLength, at)));
            }
            catch { return -1; }
        }

        private static string LineText(RichTextBox pane, int line)
        {
            if (line < 0) { return null; }
            string[] lines = pane.Lines;
            return line < lines.Length ? lines[line] : null;
        }

        private static ToolStripMenuItem Item(string text, Action onClick, bool enabled = true, string keys = null)
        {
            var item = new ToolStripMenuItem(text.Replace("&", "&&")) { Enabled = enabled };
            if (keys != null) { item.ShortcutKeyDisplayString = keys; }
            item.Click += (s, e) =>
            {
                try { onClick(); }
                catch (Exception ex) { Utils.Logger.Swallow("DebugForm.menuItem", ex); }
            };
            return item;
        }

        private void FillLogMenu(ContextMenuStrip menu)
        {
            int line = MenuLine(_log);
            string text = LineText(_log, line);
            bool selected = _log.SelectionLength > 0;
            menu.Items.Add(Item(Utils.Localization.T("Copy"), () => CopyToClipboard(_log.SelectedText), selected, Utils.Localization.T("Ctrl") + "+C"));
            menu.Items.Add(Item(Utils.Localization.T("Copy this line"), () => CopyToClipboard(text), !string.IsNullOrEmpty(text)));
            menu.Items.Add(Item(Utils.Localization.T("Select all"), () => _log.SelectAll(), _log.TextLength > 0, Utils.Localization.T("Ctrl") + "+A"));

            menu.Items.Add(new ToolStripSeparator());
            bool problems = CountProblems() > 0;
            menu.Items.Add(Item(Utils.Localization.T("Next problem ↓"), () => JumpToProblem(true, line), problems, "Alt+↓"));
            menu.Items.Add(Item(Utils.Localization.T("Previous problem ↑"), () => JumpToProblem(false, line), problems, "Alt+↑"));

            // The line's subsystem: only it, or everything but it.
            string tag = string.IsNullOrEmpty(text) ? null : TagOf(text);
            if (!string.IsNullOrEmpty(tag))
            {
                menu.Items.Add(new ToolStripSeparator());
                string term = TagTerm(tag);
                menu.Items.Add(Item(Utils.Localization.F("Show only [{0}] lines", tag), () => FilterTo(term)));
                menu.Items.Add(Item(Utils.Localization.F("Hide [{0}] lines", tag), () => FilterTo(Join(_filter.Text, "-" + term))));
            }

            // The words selected, as the filter: one line of them, and not too long to be a search.
            string words = selected ? _log.SelectedText.Trim() : "";
            bool oneLine = words.Length > 0 && words.Length <= 80 && words.IndexOf('\n') < 0 && words.IndexOf('\r') < 0;
            if (oneLine || _filter.TextLength > 0)
            {
                menu.Items.Add(new ToolStripSeparator());
                if (oneLine)
                {
                    string shown = words.Length > 40 ? words.Substring(0, 39) + "…" : words;
                    menu.Items.Add(Item(Utils.Localization.F("Filter by “{0}”", shown),
                        () => FilterTo(words.IndexOf(' ') >= 0 ? "\"" + words.Replace("\"", "") + "\"" : words.Replace("\"", ""))));
                }
                if (_filter.TextLength > 0) { menu.Items.Add(Item(Utils.Localization.T("Clear the filter"), () => FilterTo(""))); }
            }

            if (!FollowingTail())
            {
                menu.Items.Add(new ToolStripSeparator());
                // The key names as the keyboard and every other Tempo hotkey show them ("Strg+Ende" in German) — round 71.
                menu.Items.Add(Item(Utils.Localization.T("Jump to the newest ↓"), JumpToNewest, true, Utils.Localization.T("Ctrl") + "+" + Utils.Localization.T("End")));
            }
        }

        private void FillStatsMenu(ContextMenuStrip menu)
        {
            int line = MenuLine(_stats);
            menu.Items.Add(Item(Utils.Localization.T("Copy"), () => CopyToClipboard(_stats.SelectedText), _stats.SelectionLength > 0, Utils.Localization.T("Ctrl") + "+C"));
            string section = SectionAt(line, out string heading);
            menu.Items.Add(Item(heading != null ? Utils.Localization.T("Copy this section") + "  (" + heading + ")" : Utils.Localization.T("Copy this section"),
                                () => CopyToClipboard(section), section != null));
            menu.Items.Add(Item(Utils.Localization.T("Select all"), () => _stats.SelectAll(), _stats.TextLength > 0, Utils.Localization.T("Ctrl") + "+A"));

            // The sections, as the strip's picker lists them.
            if (_sectionPicker != null && _sectionPicker.Items.Count > 1)
            {
                menu.Items.Add(new ToolStripSeparator());
                var go = new ToolStripMenuItem(Utils.Localization.T("Go to section…"));
                for (int i = 1; i < _sectionPicker.Items.Count; i++)
                {
                    string name = _sectionPicker.Items[i] as string;
                    if (string.IsNullOrEmpty(name)) { continue; }
                    go.DropDownItems.Add(Item(name, () => ScrollStatsTo(name)));
                }
                // A submenu is a drop-down of its own, in the system's style unless it is handed the menu's own look.
                try
                {
                    go.DropDown.Renderer = menu.Renderer;
                    go.DropDown.BackColor = menu.BackColor;
                    go.DropDown.ForeColor = menu.ForeColor;
                    if (go.DropDown is ToolStripDropDownMenu dd) { dd.ShowImageMargin = false; }
                }
                catch (Exception ex) { Utils.Logger.Swallow("DebugForm.sectionsMenu", ex); }
                menu.Items.Add(go);
            }
        }

        /// <summary>
        /// The stats section the line <paramref name="line"/> is in: its heading's line and every line after it up to the next
        /// heading, as shown; null when the line is above the first heading.
        /// </summary>
        private string SectionAt(int line, out string heading)
        {
            heading = null;
            System.Collections.Generic.List<string> lines = _statsLines;
            if (line < 0 || lines == null || lines.Count == 0) { return null; }
            int start = -1;
            for (int i = Math.Min(line, lines.Count - 1); i >= 0; i--)
            {
                var m = HeadingRx.Match(lines[i]);
                if (m.Success) { start = i; heading = m.Groups[1].Value; break; }
            }
            if (start < 0) { return null; }
            var sb = new StringBuilder();
            for (int i = start; i < lines.Count; i++)
            {
                if (i > start && HeadingRx.IsMatch(lines[i])) { break; }
                sb.AppendLine(lines[i]);
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>"tag:Roblox", or tag:"2nd cursor" when the tag holds a space (the filter's quoting).</summary>
        private static string TagTerm(string tag) => tag.IndexOf(' ') >= 0 ? "tag:\"" + tag + "\"" : "tag:" + tag;

        private static string Join(string query, string term)
        {
            query = (query ?? "").Trim();
            return query.Length == 0 ? term : query + " " + term;
        }

        /// <summary>Puts <paramref name="query"/> in the filter box and shows what it lets through, at once.</summary>
        private void FilterTo(string query)
        {
            _filter.Text = query ?? "";
            // Setting the text started the box's countdown; this rebuild does its job now.
            _filterDebounce?.Stop();
            _parsedFilter = Utils.LogFilter.Parse(_filter.Text);
            ReloadFromRing();
        }

        private void CopyToClipboard(string text)
        {
            if (string.IsNullOrEmpty(text)) { return; }
            try { Clipboard.SetText(text); }
            catch (Exception ex)
            {
                // As Copy's button: the clipboard can be held by another app, and failing quietly is the worst way here.
                Utils.Logger.Warn("[Debug] clipboard copy failed: " + ex.Message);
                MessageBox.Show(this,
                    Utils.Localization.F("Couldn't copy to the clipboard — another app may be holding it.\n\n"
                        + "Use Save… instead.\n\n{0}", ex.Message),
                    "Tempo", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// <summary>The warnings and errors in the view now.</summary>
        private int CountProblems()
        {
            int n = 0;
            foreach (string l in _log.Lines) { if (IsProblem(l)) { n++; } }
            return n;
        }

        /// <summary>
        /// Selects the next (or previous) warning or error in the view after (before) <paramref name="from"/> — the caret's line
        /// when -1 — and brings it a few lines below the top, wrapping round at either end. False: none in the view.
        /// </summary>
        private bool JumpToProblem(bool forward, int from = -1)
        {
            string[] lines = _log.Lines;
            int n = lines.Length;
            if (n == 0) { return false; }
            if (from < 0) { from = _log.GetLineFromCharIndex(_log.SelectionStart); }
            from = Math.Max(0, Math.Min(n - 1, from));
            for (int step = 1; step <= n; step++)
            {
                int i = forward ? (from + step) % n : ((from - step) % n + n) % n;
                if (!IsProblem(lines[i])) { continue; }
                int start = _log.GetFirstCharIndexFromLine(i);
                if (start < 0) { return false; }
                // Placed while frozen, then shown once (round 56: a scroll after the thaw is a frame on the screen).
                SetRedraw(false);
                try
                {
                    _log.Select(start, lines[i].Length);
                    // A few lines of what led up to it above it, rather than wherever the selection left the view; and its start in
                    // view, for a reader scrolled sideways.
                    int first = (int)SendMessage(_log.Handle, EM_GETFIRSTVISIBLELINE, IntPtr.Zero, IntPtr.Zero);
                    SendMessage(_log.Handle, EM_LINESCROLL, IntPtr.Zero, (IntPtr)(Math.Max(0, i - 3) - first));
                    if (TryGetScrollPos(_log, out Point now) && now.X != 0) { SetScrollPos(_log, new Point(0, now.Y)); }
                }
                finally { SetRedraw(true); }
                _log.Invalidate();
                _log.Focus();
                return true;
            }
            return false;
        }

        /// <summary>
        /// True when the view is scrolled to (or near) the newest lines. Reading
        /// OLDER lines means the user scrolled UP — new lines must not yank the
        /// view back down (the reported "it forces me to the start" while reading).
        /// </summary>
        private bool FollowingTail()
        {
            try
            {
                // The character under the bottom edge of the viewport: if it's within
                // a couple of lines of the end, the user is at the tail.
                int lastVisible = _log.GetCharIndexFromPosition(
                    new Point(4, _log.ClientSize.Height - 4));
                return lastVisible >= _log.TextLength - 220;
            }
            catch
            {
                return true;
            }
        }

        private readonly System.Collections.Generic.List<string> _pending =
            new System.Collections.Generic.List<string>();
        private readonly object _pendingLock = new object();
        private bool _pendingOverflow;
        private System.Windows.Forms.Timer _flushTimer;

        // Rebuilding the view costs a full re-colour of the ring (up to 1500 lines), and
        // TextChanged fires per KEYSTROKE — so typing a six-letter filter used to do six
        // of them, back to back, on the UI thread. One rebuild once typing settles.
        private System.Windows.Forms.Timer _filterDebounce;

        /// <summary>
        /// Appends everything queued since the last tick in one pass, with the control's
        /// painting frozen so a burst costs a single repaint instead of one per line.
        /// </summary>
        private void FlushPending()
        {
            // Not while a selection is being dragged in the log: lines inserted under the mouse move the
            // text out from under it. They wait in the queue (bounded — the ring is the backstop).
            if (LogSelectionDragInProgress()) { return; }
            // Round 62: a hold in here is Live debug's (UiStallWatch names it so).
            using var doing = UiStallWatch.Doing("Live debug adding log lines");

            // Scrolled back down to the newest by hand: nothing is new below any more.
            if (_newBelow > 0 && FollowingTail())
            {
                _newBelow = 0;
                UpdateMatchCount(_shownLines, LinesSinceClear());
            }

            // Back from minimised: catch the stats and the log up now. Checked here, on this 100 ms tick,
            // rather than in a Resize handler — WindowState can still read Minimized while the restore's
            // own Resize is raised, and a missed restore left the log without what arrived meanwhile.
            if (IsHandleCreated && WindowState != FormWindowState.Minimized)
            {
                if (_statsStale) { _statsStale = false; RefreshStats(); }
                if (_reloadOnRestore && !_pause.Checked)
                {
                    _reloadOnRestore = false;
                    ReloadFromRing(keepPlace: true);   // it takes over the queue too
                    return;
                }
            }

            string[] batch;
            bool overflowed;
            lock (_pendingLock)
            {
                if (_pending.Count == 0 && !_pendingOverflow) { return; }
                batch = _pending.ToArray();
                _pending.Clear();
                overflowed = _pendingOverflow;
                _pendingOverflow = false;
            }

            if (IsDisposed || !IsHandleCreated || _pause.Checked) { return; }

            // Minimised, nobody is reading it: catch up once, from the ring, when it comes back.
            if (WindowState == FormWindowState.Minimized)
            {
                _reloadOnRestore = true;
                return;
            }

            // Dropped lines mean the view is behind the ring — rebuild from the ring,
            // which is authoritative, rather than showing a gap with no explanation.
            if (overflowed)
            {
                ReloadFromRing(keepPlace: true);
                return;
            }

            var passing = new System.Collections.Generic.List<string>(batch.Length);
            foreach (string line in batch)
            {
                if (PassesFilter(line)) { passing.Add(line); }
            }
            if (passing.Count == 0) { return; }

            // Past the cap, start again from the ring (which trims itself) rather than growing —
            // keeping the reader on the line they were reading. (3,200 since round 41: a rebuild fills the view to
            // ViewTarget with the earlier lines, so there is room for 200 more before the next.)
            if (_shownLines + passing.Count > ViewCap)
            {
                ReloadFromRing(keepPlace: true);
                return;
            }

            // The reader's place: the selection AND the scroll position, kept apart. Scrolling with the
            // wheel leaves the caret where it was (at the end, after a reload), so putting the caret back
            // dragged the view down to it — new lines pulled you away from the older ones you had
            // scrolled up to read — and SelectionLength = 0 wiped any text selected to copy. A
            // selection also stops the view following new lines, or they would carry it away.
            int selStart = _log.SelectionStart, selLen = _log.SelectionLength;
            bool follow = selLen == 0 && FollowingTail();
            bool haveScroll = TryGetScrollPos(_log, out Point scroll);

            SetRedraw(false);
            try
            {
                // An assigned .Rtf ends without a paragraph mark after its last line — that mark becomes
                // the document's own end — so text inserted at the end continued that line: the first
                // event after every reload (opening the window, a filter) was glued onto the one before.
                EnsureLogEndsWithBreak();
                int before = _log.TextLength;
                bool done = false;
                try
                {
                    // The whole batch as ONE insertion at the end (see BuildLinesRtf).
                    _log.Select(before, 0);
                    _log.SelectedRtf = BuildLinesRtf(passing, ColorFor, _log.Font, _parsedFilter.HasHighlightableText);
                    done = true;
                }
                catch (Exception ex)
                {
                    Utils.Logger.Swallow("DebugForm batch append", ex);
                    // A refused insert can leave the part before the fault behind; take it out first.
                    try
                    {
                        if (_log.TextLength > before)
                        {
                            _log.Select(before, _log.TextLength - before);
                            _log.SelectedText = "";
                        }
                    }
                    catch { }
                }

                if (!done)
                {
                    foreach (string line in passing) { AppendColored(line); }
                }
                _shownLines += passing.Count;

                // The reader's place, put back BEFORE painting resumes. The insert took the caret to the end, and the view
                // with it; put back after the thaw, Windows first showed the newest lines with the bar's thumb at the bottom,
                // then scrolled back up to the reader — the text and the thumb jumped down and back at every batch, up to ten
                // times a second, for anyone reading older lines (scratchpad/debugbars: 16 of 26 cover paints at the bottom
                // and 17 moves of the text on show in ten batches). Held, the view repaints once, where the reader is.
                if (follow)
                {
                    _log.SelectionStart = _log.TextLength;
                    _log.SelectionLength = 0;
                    _log.ScrollToCaret();
                    // Bringing the caret into view also brings its column into view — the left edge, on the empty last
                    // line: someone following the newest lines who had scrolled sideways to read the end of a long one was
                    // put back at the left edge by the next batch (debugbars L4). Down to the newest, but where they were
                    // sideways.
                    KeepSideways(haveScroll, scroll);
                }
                else
                {
                    try { _log.Select(selStart, selLen); } catch { }
                    if (haveScroll) { SetScrollPos(_log, scroll); }
                }
            }
            finally
            {
                SetRedraw(true);
            }

            if (follow)
            {
                _newBelow = 0;
            }
            else
            {
                // Read up the log, the reader is not carried down by new lines — so they arrived without a sign.
                // Counted beside the filter, where a click brings the view down to them.
                _newBelow += passing.Count;
            }
            _log.Invalidate();
            UpdateMatchCount(_shownLines, LinesSinceClear());
        }

        /// <summary>Lines added below the view since the reader scrolled up from the newest (see FlushPending).</summary>
        private int _newBelow;

        /// <summary>Down to the newest lines, from the "N new below" count.</summary>
        private void JumpToNewest()
        {
            _log.SelectionStart = _log.TextLength;
            _log.SelectionLength = 0;
            _log.ScrollToCaret();
            _newBelow = 0;
            UpdateMatchCount(_shownLines, LinesSinceClear());
        }

        // Work left while the window was minimised — lines that arrived, a stats rebuild — done on restore
        // (see FlushPending: the 100 ms tick notices, whatever order the restore's own events came in).
        private bool _reloadOnRestore;
        private bool _statsStale;

        private static bool TryGetScrollPos(RichTextBox box, out Point pos)
        {
            pos = Point.Empty;
            try
            {
                if (box == null || !box.IsHandleCreated) { return false; }
                SendMessage(box.Handle, EM_GETSCROLLPOS, IntPtr.Zero, ref pos);
                return true;
            }
            catch { return false; }
        }

        private static void SetScrollPos(RichTextBox box, Point pos)
        {
            try
            {
                if (box != null && box.IsHandleCreated) { SendMessage(box.Handle, EM_SETSCROLLPOS, IntPtr.Zero, ref pos); }
            }
            catch { }
        }

        /// <summary>
        /// Puts the log back where the reader had scrolled sideways (<paramref name="was"/>.X), wherever it is now up and
        /// down — after something that brought the caret into view, which brings its column into view as well.
        /// </summary>
        private void KeepSideways(bool known, Point was)
        {
            if (!known || was.X <= 0) { return; }
            if (TryGetScrollPos(_log, out Point now) && now.X != was.X) { SetScrollPos(_log, new Point(was.X, now.Y)); }
        }

        /// <summary>Gives the log a paragraph mark after its last line, when it has none (see FlushPending).</summary>
        private void EnsureLogEndsWithBreak()
        {
            int end = _log.TextLength;
            if (end == 0) { return; }
            // WordWrap is off, so the line holding the end is the last line of text: with content on it
            // there is no break after it yet.
            int last = _log.GetLineFromCharIndex(end);
            if (_log.GetFirstCharIndexFromLine(last) < end)
            {
                _log.Select(end, 0);
                _log.SelectedText = Environment.NewLine;
            }
        }

        /// <summary>
        /// True while the left button is down over the log — a selection being dragged, or its scroll bar
        /// (the bounds, not the client area, so the scroll thumb counts too).
        /// </summary>
        private bool LogSelectionDragInProgress()
        {
            try
            {
                if (_log == null || _log.IsDisposed || !_log.IsHandleCreated || _log.Parent == null) { return false; }
                // A drag that began in the log holds the mouse there, wherever the pointer is now (round 69; see StatsSelectionInProgress).
                if (_log.Capture) { return true; }
                return (Control.MouseButtons & MouseButtons.Left) != 0
                       && _log.Parent.RectangleToScreen(_log.Bounds).Contains(Control.MousePosition);
            }
            catch { return false; }
        }

        // SendMessage is already declared once for this form (the scroll-position
        // preservation around the stats rebuild) — reuse it.

        /// <summary>Freezes/thaws the log control's painting around a batch append.</summary>
        private void SetRedraw(bool on)
        {
            try
            {
                const int WM_SETREDRAW = 0x000B;
                SendMessage(_log.Handle, WM_SETREDRAW, (IntPtr)(on ? 1 : 0), IntPtr.Zero);
            }
            catch { }
        }

        // AppendLine used to live here: the pre-batching, one-line-at-a-time appender.
        // FlushPending replaced it and nothing has called it since, so it was dead code
        // carrying a SECOND copy of the follow-the-tail and 2200-line-cap rules — the
        // kind that gets faithfully updated alongside the real one for years without
        // ever running, or worse, drifts from it and misleads the next reader.

        /// <summary>
        /// Rebuilds the log from the ring. <paramref name="keepPlace"/>: a rebuild the reader did not ask
        /// for — the trim at 2,200 lines, a burst, unpausing, a theme or colour change — leaves them on the
        /// line they were reading, when they had scrolled up from the newest. It threw them to the bottom,
        /// and with a trace on the trim came round every minute or so.
        /// </summary>
        private void ReloadFromRing(bool keepPlace = false)
        {
            using var doing = UiStallWatch.Doing("Live debug reloading its log");
            try
            {
                string anchor = null;
                int anchorOffset = 0;
                if (keepPlace && _log.TextLength > 0 && !FollowingTail())
                {
                    anchor = TopEntryLine(out anchorOffset);
                }
                // And where they were sideways: the rebuild starts the text over at its left edge (debugbars L5).
                bool knownSideways = TryGetScrollPos(_log, out Point sideways) && keepPlace;

                // The ring already holds everything still waiting for the 100 ms append, so the queue is
                // emptied first: those lines were shown by this rebuild AND appended again a moment later —
                // every filter change, Problems only or unpause doubled the newest lines (with a trace on,
                // dozens of them).
                lock (_pendingLock) { _pending.Clear(); _pendingOverflow = false; }

                var shown = new System.Collections.Generic.List<string>();
                int total = 0;
                int dividers = 0;
                // The ring — and, with "Earlier runs" on, the log file's lines from before it (round 41), each run opened
                // by a divider that is shown whatever the filter (it says where one run ends and the next begins).
                foreach (string line in ViewSource())
                {
                    if (IsRunStart(line)) { shown.Add(RunDivider(line)); dividers++; }
                    total++;
                    if (PassesFilter(line)) { shown.Add(line); }
                }

                SetRedraw(false);
                try
                {
                    bool done = false;
                    try
                    {
                        // One assignment for the whole view — see BuildLinesRtf for what the
                        // line-at-a-time version cost (seconds, on every filter change).
                        _log.Rtf = BuildLinesRtf(shown, ColorFor, _log.Font, _parsedFilter.HasHighlightableText);
                        done = true;
                    }
                    catch (Exception ex) { Utils.Logger.Swallow("DebugForm reload", ex); }

                    if (!done)
                    {
                        _log.Clear();
                        foreach (string line in shown) { AppendColored(line); }
                    }

                    // Where the view goes — the line the reader was on, or the newest — decided BEFORE painting resumes. Done
                    // after the thaw, the new text was shown at its top, then (the caret put at the end) at the newest lines,
                    // then back at the reader's line: the bar's thumb flashed top, bottom, middle at every rebuild — a filter,
                    // Problems only, unpausing, a theme change, the trim (scratchpad/debugbars). Held, it repaints once, there.
                    _log.SelectionStart = _log.TextLength;
                    if (anchor == null || !ScrollLogTo(anchor, anchorOffset))
                    {
                        _log.ScrollToCaret();
                    }
                    KeepSideways(knownSideways, sideways);
                }
                finally
                {
                    SetRedraw(true);
                }

                _shownLines = shown.Count;
                _newBelow = 0;   // a fresh view: what is below the reader now is not "new" to them
                _log.Invalidate();
                UpdateMatchCount(shown.Count - dividers, total);
            }
            catch { }
        }

        /// <summary>
        /// The first line of the entry at the top of the view, and how many lines below it the view starts
        /// (an error's stack trace runs over several lines, and "   at …" repeats from entry to entry, so the
        /// entry's own first line — it begins with its time — is what is looked for after a rebuild).
        /// </summary>
        private string TopEntryLine(out int offset)
        {
            offset = 0;
            try
            {
                string[] lines = _log.Lines;
                int first = (int)SendMessage(_log.Handle, EM_GETFIRSTVISIBLELINE, IntPtr.Zero, IntPtr.Zero);
                for (int i = Math.Min(first, lines.Length - 1); i >= 0; i--)
                {
                    if (StartsWithTime(lines[i])) { offset = first - i; return lines[i]; }
                }
            }
            catch { }
            return null;
        }

        /// <summary>"2026-10-07 21:06:21.900 [" — a logger line's own first line.</summary>
        private static bool StartsWithTime(string line)
        {
            return line != null && line.Length > 25 && char.IsDigit(line[0]) && line[4] == '-' && line[10] == ' '
                   && line[19] == '.' && line[23] == ' ' && line[24] == '[';
        }

        /// <summary>Scrolls the log so <paramref name="entry"/>'s line, plus <paramref name="offset"/>, is at the top.</summary>
        private bool ScrollLogTo(string entry, int offset)
        {
            try
            {
                int at = Array.LastIndexOf(_log.Lines, entry);
                if (at < 0) { return false; }
                int first = (int)SendMessage(_log.Handle, EM_GETFIRSTVISIBLELINE, IntPtr.Zero, IntPtr.Zero);
                SendMessage(_log.Handle, EM_LINESCROLL, IntPtr.Zero, (IntPtr)(at + offset - first));
                return true;
            }
            catch { return false; }
        }

        // ── Clear view ───────────────────────────────────────────────────────────────
        //
        // It emptied the box and nothing else, so every rebuild — a filter, Problems only, a theme change,
        // the trim at 2,200 lines — read the whole ring again and put the cleared lines straight back. It
        // now remembers WHERE it cleared (the logger numbers its lines), and the rebuilds, the count beside
        // the filter, Copy and Save all start from there.
        private long _clearedBefore;
        private DateTime _clearedAt;

        // ── Earlier runs (round 41) ───────────────────────────────────────────────────────────────────
        // The view holds up to ViewCap lines; a rebuild fills it to ViewTarget, the ring's lines first (all of them, up to
        // its 1,500) and the log file's earlier lines before them for the rest.
        private const int ViewCap = 3200;
        private const int ViewTarget = 3000;

        /// <summary>
        /// What the view is built from, oldest first, before the filter: with "Earlier runs" on, the log file's lines from
        /// before the ring's first line (as many as fill the view to <see cref="ViewTarget"/>), then the ring. Not after Clear
        /// view: what was cleared stays out, and anything older with it.
        /// </summary>
        private System.Collections.Generic.List<string> ViewSource()
        {
            string[] ring = SnapshotSinceClear();
            var all = new System.Collections.Generic.List<string>(ring.Length + 512);
            if (_earlier != null && _earlier.Checked && _clearedBefore <= 0)
            {
                DateTime first = DateTime.MaxValue;
                foreach (string r in ring)
                {
                    if (TryLineTime(r, out DateTime t)) { first = t; break; }
                }
                all.AddRange(EarlierLines(first, Math.Max(0, ViewTarget - ring.Length)));
            }
            all.AddRange(ring);
            return all;
        }

        /// <summary>A line that starts a run of Tempo ("… [INFO] [startup] Tempo starting (version …").</summary>
        private static bool IsRunStart(string line) =>
            StartsWithTime(line) && line.IndexOf("[startup] Tempo starting", StringComparison.Ordinal) > 0;

        private const string DividerMark = "──────  ";

        /// <summary>The divider shown above a run's first line: "────── Tempo started · 2026-11-22 13:13:46 ──────".</summary>
        private static string RunDivider(string runStart) =>
            DividerMark + Utils.Localization.T("Tempo started") + " · " + runStart.Substring(0, 19) + "  ──────";

        private static bool IsDivider(string line) => line != null && line.StartsWith(DividerMark, StringComparison.Ordinal);

        /// <summary>The time a logger line starts with ("2026-11-22 13:13:46.638 [INFO] …"), local as written.</summary>
        private static bool TryLineTime(string line, out DateTime time)
        {
            time = default;
            return StartsWithTime(line) && DateTime.TryParseExact(line.Substring(0, 23), "yyyy-MM-dd HH:mm:ss.fff",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out time);
        }

        // The log files read so far: every line with the time of the entry it belongs to (a stack trace's lines carry their
        // entry's), kept until a file changes in a way that matters — it was rotated (shrank), or the view now wants lines
        // from after the end of what was read.
        private readonly System.Collections.Generic.List<(DateTime Time, string Line)> _fileLines =
            new System.Collections.Generic.List<(DateTime, string)>();
        private string _fileLinesPath;
        private long _fileLinesLength;
        private DateTime _fileLinesEnd = DateTime.MinValue;

        /// <summary>
        /// The last <paramref name="budget"/> lines of the log files from before <paramref name="before"/>: whole entries
        /// (a stack trace stays with its first line), from Tempo's log and the file before it (autoclicker.log.1) when the
        /// current one does not go back far enough.
        /// </summary>
        private System.Collections.Generic.List<string> EarlierLines(DateTime before, int budget)
        {
            var result = new System.Collections.Generic.List<string>();
            if (budget <= 0) { return result; }
            try
            {
                string path = Utils.Logger.GetLogPath();
                if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) { return result; }
                long length = new System.IO.FileInfo(path).Length;
                if (!string.Equals(path, _fileLinesPath, StringComparison.OrdinalIgnoreCase) || length < _fileLinesLength
                    || (before > _fileLinesEnd && length != _fileLinesLength))
                {
                    _fileLines.Clear();
                    ReadLogLines(path + ".1", _fileLines);   // older first
                    ReadLogLines(path, _fileLines);
                    _fileLinesPath = path;
                    _fileLinesLength = length;
                    _fileLinesEnd = _fileLines.Count > 0 ? _fileLines[_fileLines.Count - 1].Time : DateTime.MinValue;
                }
                // The lines before the ring's first, the last `budget` of them, starting at an entry's first line.
                int end = _fileLines.Count;
                while (end > 0 && _fileLines[end - 1].Time >= before) { end--; }
                int start = Math.Max(0, end - budget);
                while (start < end && !StartsWithTime(_fileLines[start].Line)) { start++; }
                for (int i = start; i < end; i++) { result.Add(_fileLines[i].Line); }
            }
            catch (Exception ex) { Utils.Logger.Swallow("DebugForm.EarlierLines", ex); }
            return result;
        }

        /// <summary>Appends a log file's lines to <paramref name="into"/>, each with its entry's time; shared with the writer.</summary>
        private static void ReadLogLines(string path, System.Collections.Generic.List<(DateTime, string)> into)
        {
            if (!System.IO.File.Exists(path)) { return; }
            using (var fs = new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read,
                                                     System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
            using (var sr = new System.IO.StreamReader(fs, Encoding.UTF8))
            {
                DateTime current = DateTime.MinValue;
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (TryLineTime(line, out DateTime t)) { current = t; }
                    else if (current == DateTime.MinValue || line.Length == 0) { continue; }   // nothing to belong to, or a blank
                    into.Add((current, line));
                }
            }
        }

        /// <summary>The ring, without what Clear view put away.</summary>
        private string[] SnapshotSinceClear()
        {
            string[] ring = Utils.Logger.Snapshot(out long firstNumber);
            if (_clearedBefore <= firstNumber) { return ring; }
            int skip = (int)Math.Min(ring.Length, _clearedBefore - firstNumber);
            var kept = new string[ring.Length - skip];
            Array.Copy(ring, skip, kept, 0, kept.Length);
            return kept;
        }

        /// <summary>How many lines the ring holds since Clear view (all of them when it wasn't used).</summary>
        private int LinesSinceClear()
        {
            int ring = Utils.Logger.BufferedCount;
            if (_clearedBefore <= 0) { return ring; }
            long since = Utils.Logger.WrittenCount - _clearedBefore;
            return (int)Math.Max(0, Math.Min(ring, since));
        }

        private void ClearView()
        {
            lock (_pendingLock) { _pending.Clear(); _pendingOverflow = false; }
            _clearedBefore = Utils.Logger.WrittenCount;
            _clearedAt = DateTime.Now;
            _log.Clear();
            _shownLines = 0;
            _newBelow = 0;
            UpdateMatchCount(0, 0);
        }

        /// <summary>
        /// "142 of 2,310 lines" beside the filter box.
        ///
        /// Without it a filter that matches nothing looks identical to a log that has gone
        /// quiet, and a typo in the query is indistinguishable from "the thing you are
        /// looking for never happened" — which is the wrong conclusion to hand someone
        /// debugging. Zero matches says so in the warning colour.
        /// </summary>
        private void UpdateMatchCount(int shown, int total)
        {
            if (_matchCount == null) { return; }
            bool filtering = !_parsedFilter.IsEmpty || _problemsOnly.Checked;
            string text;
            if (!filtering)
            {
                text = Utils.Localization.F("{0} lines", total.ToString("N0", Utils.Localization.NumberCulture));
                _matchCount.ForeColor = _statsLabelColor;
            }
            else
            {
                text = Utils.Localization.F("{0} of {1}", shown.ToString("N0", Utils.Localization.NumberCulture),
                                            total.ToString("N0", Utils.Localization.NumberCulture));
                _matchCount.ForeColor = shown == 0 ? _warnColor : _statsLabelColor;
            }
            // Say that older lines were put away, and when — or a cleared log reads as a quiet one.
            if (_clearedBefore > 0)
            {
                text += "  ·  " + Utils.Localization.F("cleared at {0}", _clearedAt.ToString("HH:mm:ss"));
            }
            // New lines below a reader who scrolled up: in the accent, and a click away (JumpToNewest).
            bool newBelow = _newBelow > 0;
            if (newBelow)
            {
                text += "  ·  " + Utils.Localization.F("{0} new below ↓", _newBelow.ToString("N0", Utils.Localization.NumberCulture));
                if (_titleTheme != null) { _matchCount.ForeColor = Theme.Readable(_titleTheme.Accent, _titleTheme.Surface, 4.5); }
            }
            _matchCount.Cursor = newBelow ? Cursors.Hand : Cursors.Default;
            if (_matchCount.Text != text) { _matchCount.Text = text; }
            // Only when the query changed. This runs after every batch of new lines, and
            // re-setting a tooltip that is on screen makes it flicker while the log streams.
            string tip = _parsedFilter.Describe() + Environment.NewLine + FilterHelp;
            if (!string.Equals(tip, _filterTipText, StringComparison.Ordinal))
            {
                _filterTipText = tip;
                try { TipStyle.Set(_filterTip, _filter, tip); }
                catch { }
            }
        }

        /// <summary>What the filter box understands, shown on hover — the syntax is no use unseen.</summary>
        private static string FilterHelp =>
            Utils.Localization.T("two words = both  ·  \"a phrase\"  ·  -hide  ·  tag:captions  ·  level:warn")
            + Environment.NewLine
            + Utils.Localization.T("F3 jumps to the next match, Shift+F3 the previous one.")
            + Environment.NewLine
            + Utils.Localization.T("Alt+↓ and Alt+↑ go to the next and the previous warning or error.")
            + Environment.NewLine
            + Utils.Localization.T("Esc clears the filter.");

        /// <summary>
        /// F3 / Shift+F3 step through the matches, the way every other search box works.
        /// ProcessCmdKey rather than a KeyDown handler so it fires wherever focus is —
        /// the filter box, the log, or a checkbox in the strip.
        /// </summary>
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if ((keyData & Keys.KeyCode) == Keys.F3)
            {
                JumpToMatch((keyData & Keys.Shift) != Keys.Shift);
                return true;
            }
            // Ctrl+F puts the caret in the filter box and selects what is there, so a new
            // query replaces the old one with one keystroke instead of needing it cleared.
            if (keyData == (Keys.Control | Keys.F))
            {
                try { _filter.Focus(); _filter.SelectAll(); } catch { }
                return true;
            }
            // Round 67: Alt+↓ / Alt+↑ step through the warnings and errors in the view (the log's menu has them too) — not F8,
            // which is one of Tempo's own hotkeys out of the box and never reaches a window. A combo box keeps Alt+↓ (it opens it).
            if ((keyData == (Keys.Alt | Keys.Down) || keyData == (Keys.Alt | Keys.Up)) && !(ActiveControl is ComboBox))
            {
                try { JumpToProblem(keyData == (Keys.Alt | Keys.Down)); } catch (Exception ex) { Utils.Logger.Swallow("DebugForm.problemKey", ex); }
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private string BuildExportText()
        {
            var sb = new StringBuilder();
            sb.AppendLine("== Tempo live debug export · " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ==");
            // Export the stats we last RENDERED, not _stats.Text: the RichTextBox
            // normalises newlines, and _lastStats is the exact provider output.
            sb.AppendLine(_lastStats);

            // Honour the filter. Someone who narrowed 1500 lines down to the eleven that
            // matter and then pressed Copy was handed all 1500 again — the filtering, which
            // is the work, was thrown away at exactly the moment they went to share it.
            // Clear view the same way: what was cleared to watch what happens next stays out.
            // What the view shows: with "Earlier runs" on, the log file's lines from before the ring first (round 41).
            var ring = new System.Collections.Generic.List<string>();
            foreach (string line in ViewSource())
            {
                if (IsRunStart(line)) { ring.Add(RunDivider(line)); }
                ring.Add(line);
            }
            string cleared = _clearedBefore > 0
                ? "lines before " + _clearedAt.ToString("HH:mm:ss") + " were cleared from the view and are not included."
                : null;
            bool filtering = !_parsedFilter.IsEmpty || _problemsOnly.Checked;
            if (filtering)
            {
                int shown = 0, total = 0;
                var kept = new StringBuilder();
                foreach (string line in ring)
                {
                    // A run's divider stays, as in the view, and is no line of the log.
                    if (IsDivider(line)) { kept.AppendLine(line); continue; }
                    total++;
                    if (!PassesFilter(line)) { continue; }
                    shown++;
                    kept.AppendLine(line);
                }
                sb.AppendLine("== recent events · filtered ==");
                sb.AppendLine("filter: " + (_parsedFilter.IsEmpty ? "(none)" : _parsedFilter.Query)
                              + (_problemsOnly.Checked ? "   + problems only" : ""));
                sb.AppendLine("showing " + shown + " of " + total + " line(s); "
                              + (total - shown) + " hidden by the filter.");
                if (cleared != null) { sb.AppendLine(cleared); }
                sb.Append(kept);
                return sb.ToString();
            }

            sb.AppendLine("== recent events ==");
            if (cleared != null) { sb.AppendLine(cleared); }
            foreach (string line in ring)
            {
                sb.AppendLine(line);
            }
            return sb.ToString();
        }

        /// <summary>Saves the report where the user picks; true when it was written.</summary>
        private bool SaveToFile()
        {
            try
            {
                using (var dlg = new SaveFileDialog
                {
                    FileName = "tempo-debug-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log",
                    Title = Utils.Localization.T("Save the live debug report"),
                    Filter = Utils.Localization.T("Log files (*.log)|*.log|All files (*.*)|*.*")
                })
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK)
                    {
                        System.IO.File.WriteAllText(dlg.FileName, BuildExportText());
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, Utils.Localization.F("Couldn't save: {0}", ex.Message), "Tempo",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            return false;
        }
    }
}

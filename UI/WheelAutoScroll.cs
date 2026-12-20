using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AutoClicker.UI
{
    /// <summary>
    /// Autoscroll by the wheel's press, as in a web browser (round 67, the user: "add scrollwheel for every tab that would useful
    /// because autoscroll for users"). Press the mouse wheel on anything in Tempo that scrolls — a page, the Statistics history,
    /// the macro list, the Accounts list, the captions transcript, Live debug's panes, a dialog too tall for the screen — and a
    /// round mark appears where it was pressed. Move the pointer away from it and what was under it scrolls by itself, faster the
    /// further away; back over the mark and it stands still. A click, a key, a turn of the wheel or another window taking the
    /// focus ends it. Held down and moved, the wheel scrolls only while it is held: letting go ends it.
    ///
    /// The settings pages run to 2,000 px and more, Live debug's log to thousands of lines: a press and a small movement reads
    /// down them at a steady pace with no wheel turned at all, which is what the feature is for in a browser too.
    ///
    /// One message filter on the UI thread sees every press before any control does, so it works over labels, cards, buttons and
    /// lists alike, and the controls never see the press that starts it nor the click that ends it (a click that ends it must not
    /// also press the button under it). What scrolls is the nearest thing under the press that can scroll now, as in a browser: a
    /// list with somewhere to go, else the page around it. Nothing starts where the press means something of its own: a Keybinds
    /// field that is listening binds the wheel's button, the click-speed test counts it, and a bound mouse hotkey never reaches a
    /// window at all (the hook takes it) — except hold-to-click's trigger, which is polled and does reach it, so a trigger on the
    /// wheel's button is refused by name (MiddleIsTaken). Tempo's own clicks (a clicker or a macro set to the middle button) never
    /// start it.
    /// </summary>
    internal static class WheelAutoScroll
    {
        // ── The switch, and the seams for the tests ───────────────────────────────────────────────────────────────────────

        /// <summary>Settings › Window: "Press the mouse wheel to autoscroll". Read at every press.</summary>
        internal static Func<bool> IsOn = () => true;

        /// <summary>
        /// Whether the wheel's button belongs to Tempo right now: hold-to-click with its trigger on the middle button. That
        /// trigger is polled, not hooked, so its press DOES reach the window — and started an autoscroll beside the clicking,
        /// left running "until a click" after a still hold (round 71). Read at every press.
        /// </summary>
        internal static Func<bool> MiddleIsTaken = () => false;

        /// <summary>
        /// For harnesses on a desktop of their own: where the pointer is, instead of GetCursorPos (which fails there — and must
        /// never read the person's real pointer anyway).
        /// </summary>
        internal static Func<Point> PointerForTest;

        /// <summary>For harnesses: the press is taken whatever the stamp on the message (a posted press reads as anyone's).</summary>
        internal static bool AnyStampForTest;

        private static bool _installed;

        /// <summary>Puts the filter on the calling (UI) thread, once. After SelfClickGuard: a run's own clicks are dropped first.</summary>
        internal static void Install()
        {
            if (_installed) { return; }
            _installed = true;
            try { Application.AddMessageFilter(new Filter()); }
            catch (Exception ex) { _installed = false; Utils.Logger.Swallow("WheelAutoScroll.Install", ex); }
        }

        /// <summary>True while an autoscroll is going on.</summary>
        internal static bool Active => _session != null;

        /// <summary>Ends an autoscroll going on (a tab switch, the window hidden, a test).</summary>
        internal static void Stop(string why)
        {
            Session s = _session;
            if (s != null) { End(s, why ?? "stopped"); }
        }

        // ── For Live debug ───────────────────────────────────────────────────────────────────────────────────────────────

        private static int _started, _refused;
        private static string _refusedWhy;
        private static string _lastWhat, _lastEndedBy;
        private static DateTime _lastAt;
        private static double _lastSeconds, _lastPeak;
        private static long _lastMoved;
        private static string _lastSteps = "";

        /// <summary>How many autoscrolls this session.</summary>
        internal static int StartedCount => _started;

        /// <summary>For the harnesses: a cost added to every step (a page that paints slowly), and the rest switched off (before/after).</summary>
        internal static Action StepCostForTest;
        internal static bool RestForTest = true;

        /// <summary>For the harnesses: the steps the scroll going on has taken, and the frames it rested after costly ones.</summary>
        internal static int StepsForTest => _session?.Steps ?? 0;
        internal static int RestedForTest => _session?.Rested ?? 0;

        /// <summary>" · N step(s), X ms on average, Y ms at worst · rested Z frame(s) after costly steps", or "".</summary>
        private static string StepsLine(Session s)
        {
            if (s.Steps == 0) { return ""; }
            return " · " + s.Steps + " step(s), " + (s.StepMsTotal / s.Steps).ToString("0.0") + " ms on average, "
                   + s.StepMsWorst.ToString("0.0") + " ms at worst"
                   + (s.Rested > 0 ? " · rested " + s.Rested + " frame(s) after steps over " + RestAfterMs + " ms" : "");
        }

        /// <summary>
        /// Live debug's line: "on · 3 this session · last: the Settings page at 21:40:12, 4.2 s, 1,830 px, up to 1,150 px/s, ended
        /// by a click", or what is going on now.
        /// </summary>
        internal static string Describe()
        {
            var sb = new System.Text.StringBuilder();
            bool on;
            try { on = IsOn(); } catch { on = true; }
            sb.Append(on ? "on" : "OFF in Settings").Append(" · ").Append(_started).Append(" this session");
            Session s = _session;
            if (s != null)
            {
                double secs = (Stopwatch.GetTimestamp() - s.StartTicks) / (double)Stopwatch.Frequency;
                sb.Append(" · going on: ").Append(s.Target.What).Append(" for ").Append(secs.ToString("0.0")).Append(" s, ")
                  .Append(s.Moved.ToString("N0")).Append(" px so far, now ").Append(((int)s.Speed).ToString("N0")).Append(" px/s (up to ")
                  .Append(((int)s.Peak).ToString("N0")).Append(")")
                  .Append(s.ButtonHeld ? (s.Dragged ? " · the wheel held: letting go ends it" : " · the wheel held") : " · until a click")
                  .Append(StepsLine(s));
                if (!s.HadCapture) { sb.Append(" · ⚠ the mouse could not be held for it"); }
            }
            else if (_lastWhat != null)
            {
                sb.Append(" · last: ").Append(_lastWhat).Append(" at ").Append(_lastAt.ToString("HH:mm:ss"))
                  .Append(", ").Append(_lastSeconds.ToString("0.0")).Append(" s, ").Append(_lastMoved.ToString("N0")).Append(" px, up to ")
                  .Append(((int)_lastPeak).ToString("N0")).Append(" px/s, ended by ").Append(_lastEndedBy).Append(_lastSteps);
            }
            if (_refused > 0)
            {
                sb.Append(" · ").Append(_refused).Append(" press(es) left alone (last: ").Append(_refusedWhy).Append(")");
            }
            return sb.ToString();
        }

        // ── The press, and what follows it ───────────────────────────────────────────────────────────────────────────────

        private const int WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104;
        private const int WM_MOUSEMOVE = 0x0200, WM_NCMOUSEMOVE = 0x00A0;
        private const int WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202, WM_LBUTTONDBLCLK = 0x0203;
        private const int WM_RBUTTONDOWN = 0x0204, WM_RBUTTONUP = 0x0205, WM_RBUTTONDBLCLK = 0x0206;
        private const int WM_MBUTTONDOWN = 0x0207, WM_MBUTTONUP = 0x0208, WM_MBUTTONDBLCLK = 0x0209;
        private const int WM_MOUSEWHEEL = 0x020A, WM_MOUSEHWHEEL = 0x020E;
        private const int WM_XBUTTONDOWN = 0x020B, WM_XBUTTONUP = 0x020C, WM_XBUTTONDBLCLK = 0x020D;
        private const int WM_NCLBUTTONDOWN = 0x00A1, WM_NCLBUTTONUP = 0x00A2, WM_NCLBUTTONDBLCLK = 0x00A3;
        private const int WM_NCRBUTTONDOWN = 0x00A4, WM_NCRBUTTONUP = 0x00A5, WM_NCRBUTTONDBLCLK = 0x00A6;
        private const int WM_NCMBUTTONDOWN = 0x00A7, WM_NCMBUTTONUP = 0x00A8, WM_NCMBUTTONDBLCLK = 0x00A9;
        private const int WM_NCXBUTTONDOWN = 0x00AB, WM_NCXBUTTONUP = 0x00AC, WM_NCXBUTTONDBLCLK = 0x00AD;

        // The buttons, as bits, for "its release is still to come and is ours to drop".
        private const int LeftBit = 1, RightBit = 2, MiddleBit = 4, XBit = 8;

        /// <summary>Within this many pixels of the mark (at 100%) nothing moves: a hand resting on the mouse is not a scroll.</summary>
        private const double DeadZone96 = 14;

        /// <summary>The fastest it goes (pixels a second at 100%): a page of Settings in a third of a second.</summary>
        private const double MaxSpeed96 = 12000;

        /// <summary>
        /// A step that took longer than this (ms) is followed by a rest as long as it (round 68). A Settings page's ordinary
        /// step is 7–10 ms (measured; r67check costly), so an ordinary page never rests and keeps every frame, and a page that
        /// paints slowly (a first paint of its cards, a slow PC) never holds Tempo to itself: half of the time stays Tempo's.
        /// </summary>
        internal const double RestAfterMs = 12;

        private static Session _session;

        // Releases still to come of presses this took for itself (the press that ended it, the wheel held as it ended): dropped
        // when they arrive, so a click that ended it never half-happens (a release with no press, a right-click's menu).
        private static int _owed;
        private static long _owedUntil;

        private sealed class Filter : IMessageFilter
        {
            public bool PreFilterMessage(ref Message m)
            {
                // Every message on the UI thread comes by here: nothing to do for nearly all of them.
                if (_session == null && _owed == 0 && m.Msg != WM_MBUTTONDOWN && m.Msg != WM_MBUTTONDBLCLK) { return false; }
                try { return Handle(ref m); }
                catch (Exception ex)
                {
                    Utils.Logger.Swallow("WheelAutoScroll", ex);
                    Session s = _session;
                    if (s != null) { End(s, "an error"); }
                    return false;
                }
            }
        }

        private static bool Handle(ref Message m)
        {
            int msg = m.Msg;
            Session s = _session;
            if (s != null)
            {
                switch (msg)
                {
                    case WM_MOUSEMOVE:
                    case WM_NCMOUSEMOVE:
                        // The pointer steers the scroll; nothing under it is hovered meanwhile (no tooltips, no hover tints going by).
                        return true;

                    case WM_MBUTTONUP:
                    case WM_NCMBUTTONUP:
                        if (s.ButtonHeld)
                        {
                            s.ButtonHeld = false;
                            // Held and moved: the scroll lasted as long as the wheel was held. Pressed and let go where it was: it
                            // goes on until a click, as in a browser.
                            if (s.Dragged) { End(s, "letting go of the wheel"); }
                            else { s.Mark?.Refresh(s); }
                            return true;
                        }
                        break;

                    case WM_MOUSEWHEEL:
                    case WM_MOUSEHWHEEL:
                        // Ends it. The turn itself is dropped: with the mouse held for the mark it would go to the mark, not
                        // the page, and the next turn scrolls as usual.
                        End(s, "turning the wheel");
                        return true;

                    case WM_KEYDOWN:
                    case WM_SYSKEYDOWN:
                        int vk = (int)((long)m.WParam & 0xFF);
                        End(s, vk == 0x1B ? "Esc" : "a key");
                        return vk == 0x1B;   // Esc only ends it; any other key goes on to do its job as well
                }
                if (IsPress(msg, out int pressed))
                {
                    End(s, pressed == MiddleBit ? "a press of the wheel" : "a click");
                    Owe(pressed);
                    return true;
                }
            }

            if (_owed != 0 && IsRelease(msg, out int released))
            {
                if (Environment.TickCount64 > _owedUntil) { _owed = 0; }
                else if ((_owed & released) != 0)
                {
                    _owed &= ~released;
                    return true;
                }
            }

            if (s == null && (msg == WM_MBUTTONDOWN || msg == WM_MBUTTONDBLCLK))
            {
                return TryStart(ref m);
            }
            return false;
        }

        private static void Owe(int bit)
        {
            _owed |= bit;
            _owedUntil = Environment.TickCount64 + 5000;
        }

        private static bool IsPress(int msg, out int bit)
        {
            switch (msg)
            {
                case WM_LBUTTONDOWN: case WM_LBUTTONDBLCLK: case WM_NCLBUTTONDOWN: case WM_NCLBUTTONDBLCLK: bit = LeftBit; return true;
                case WM_RBUTTONDOWN: case WM_RBUTTONDBLCLK: case WM_NCRBUTTONDOWN: case WM_NCRBUTTONDBLCLK: bit = RightBit; return true;
                case WM_MBUTTONDOWN: case WM_MBUTTONDBLCLK: case WM_NCMBUTTONDOWN: case WM_NCMBUTTONDBLCLK: bit = MiddleBit; return true;
                case WM_XBUTTONDOWN: case WM_XBUTTONDBLCLK: case WM_NCXBUTTONDOWN: case WM_NCXBUTTONDBLCLK: bit = XBit; return true;
            }
            bit = 0;
            return false;
        }

        private static bool IsRelease(int msg, out int bit)
        {
            switch (msg)
            {
                case WM_LBUTTONUP: case WM_NCLBUTTONUP: bit = LeftBit; return true;
                case WM_RBUTTONUP: case WM_NCRBUTTONUP: bit = RightBit; return true;
                case WM_MBUTTONUP: case WM_NCMBUTTONUP: bit = MiddleBit; return true;
                case WM_XBUTTONUP: case WM_NCXBUTTONUP: bit = XBit; return true;
            }
            bit = 0;
            return false;
        }

        /// <summary>A press of the wheel: starts an autoscroll when something under it scrolls, and takes the press. False: left alone.</summary>
        private static bool TryStart(ref Message m)
        {
            bool on;
            try { on = IsOn(); } catch { on = true; }
            if (!on) { return false; }
            // Tempo's own clicks — a clicker or a macro set to the middle button, the second cursor's relay — never start it.
            if (!AnyStampForTest)
            {
                IntPtr stamp = GetMessageExtraInfo();
                if (stamp == Engine.InputSimulator.ExtraInfo || stamp == Engine.InputSimulator.UserRelayExtraInfo) { return false; }
            }
            // In the middle of something else the mouse is doing (a drag with the left button): not now.
            if ((Control.MouseButtons & (MouseButtons.Left | MouseButtons.Right | MouseButtons.XButton1 | MouseButtons.XButton2)) != 0)
            {
                return Refuse("another button was held");
            }
            // Hold-to-click's trigger on the wheel's button: the press is the clicker's.
            bool taken;
            try { taken = MiddleIsTaken(); } catch { taken = false; }
            if (taken) { return Refuse("the middle button is hold-to-click's trigger"); }
            // Round 71: a menu open — the press is the menu's to close. This filter comes before the one WinForms adds while a
            // menu is open, so the autoscroll started under the open menu and took the presses and keys that would close it.
            if (AnyMenuOpen()) { return Refuse("a menu was open"); }

            Control hit = ControlUnder(m.HWnd);
            if (hit == null) { return false; }   // not one of Tempo's controls (an open combo list, a native popup)
            Form form = hit.FindForm();
            if (form == null || form.IsDisposed || !form.Visible || form.WindowState == FormWindowState.Minimized) { return false; }

            ScrollTarget target = FindTarget(hit, out string why);
            if (target == null) { return Refuse(why); }

            var at = new POINT { X = (short)((long)m.LParam & 0xFFFF), Y = (short)(((long)m.LParam >> 16) & 0xFFFF) };
            if (!ClientToScreen(m.HWnd, ref at)) { return false; }
            Start(target, new Point(at.X, at.Y), form);
            return true;
        }

        private static bool Refuse(string why)
        {
            _refused++;
            _refusedWhy = why;
            return false;
        }

        private delegate bool ThreadWindowProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint threadId, ThreadWindowProc proc, IntPtr lParam);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);

        /// <summary>A menu (any ToolStrip drop-down: a right-click menu, a ▾ menu, a menu bar's) is open on this thread.</summary>
        private static bool AnyMenuOpen()
        {
            bool open = false;
            try
            {
                EnumThreadWindows(GetCurrentThreadId(), (h, l) =>
                {
                    if (IsWindowVisible(h) && Control.FromHandle(h) is ToolStripDropDown) { open = true; return false; }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
            return open;
        }

        /// <summary>The control a window belongs to, through native parts (a spinner's edit box); null for a window that is no control of Tempo's.</summary>
        private static Control ControlUnder(IntPtr hwnd)
        {
            for (IntPtr h = hwnd; h != IntPtr.Zero;)
            {
                Control c = Control.FromHandle(h);
                if (c != null) { return c; }
                // A top-level window that is not Tempo's control (a combo box's open list) stops the walk: its "parent" would be the
                // window that owns it, and the press is the list's.
                if (((long)GetWindowLongPtr(h, GWL_STYLE) & WS_CHILD) == 0) { return null; }
                h = GetAncestor(h, GA_PARENT);
            }
            return null;
        }

        /// <summary>
        /// The nearest thing under the press that can scroll now: a list or a text with somewhere to go, else the page (or the
        /// dialog) around it. Null — and why, for Live debug — where nothing scrolls or the press means something of its own.
        /// </summary>
        private static ScrollTarget FindTarget(Control hit, out string why)
        {
            for (Control c = hit; c != null && !c.IsDisposed; c = c.Parent)
            {
                // A Keybinds field that is listening takes the wheel's button as the key to bind.
                if (c is HotkeyCaptureControl key && key.Focused) { why = "a Keybinds field listening for a button"; return null; }
                // The click-speed test counts the middle button.
                if (c is CpsTestForm) { why = "the click-speed test"; return null; }
                ScrollTarget t = TargetFor(c);
                if (t != null) { why = null; return t; }
            }
            why = "nothing there scrolls";
            return null;
        }

        private static ScrollTarget TargetFor(Control c)
        {
            if (!c.IsHandleCreated || !c.Visible) { return null; }
            ScrollTarget t = null;
            if (c is RichTextBox rich) { t = new RichEditTarget(rich); }
            else if (c is TextBoxBase box) { t = box.Multiline ? new EditTarget(box) : null; }
            else if (c is ListView list) { t = new ListViewTarget(list); }
            else if (c is ListBox lb) { t = new ListBoxTarget(lb); }
            else if (c is ScrollableControl sc && sc.AutoScroll) { t = new PanelTarget(sc); }
            return t != null && (t.CanScroll(true) || t.CanScroll(false)) ? t : null;
        }

        // ── A scroll going on ─────────────────────────────────────────────────────────────────────────────────────────────

        private sealed class Session
        {
            public ScrollTarget Target;
            public Form Owner;
            public Point Origin;
            public Point Pointer;
            public float Scale = 1f;
            public bool Vertical, Sideways;
            public bool ButtonHeld = true;
            public bool Dragged;
            public double AccX, AccY;
            public long StartTicks, LastTicks;
            public double Speed, Peak;
            public long Moved;
            // Round 68: the steps that moved it, their cost, and the frames it rested after a costly one (see Frame).
            public int Steps, Rested;
            public double StepMsTotal, StepMsWorst;
            public long RestUntilTicks;
            public OriginMark Mark;
            public IntPtr CaptureHwnd;
            public bool HadCapture, HadForeground;
            public int DirX, DirY;
            public Cursor Shown;
        }

        private static readonly Action TickAction = Tick;
        private static Timer _fallback;

        /// <summary>Set by the mark when a click reached it without this filter seeing it first; the next frame ends the scroll.</summary>
        private static bool _clickedPastFilter;

        private static void Start(ScrollTarget target, Point origin, Form owner)
        {
            var s = new Session
            {
                Target = target,
                Owner = owner,
                Origin = origin,
                Pointer = origin,
                Scale = Math.Max(1f, owner.DeviceDpi / 96f),
                Vertical = target.CanScroll(true),
                Sideways = target.CanScroll(false),
                StartTicks = Stopwatch.GetTimestamp(),
            };
            s.LastTicks = s.StartTicks;
            _session = s;
            _started++;
            _clickedPastFilter = false;

            try
            {
                s.Mark = new OriginMark();
                s.Mark.Show(owner, s);
            }
            catch (Exception ex)
            {
                Utils.Logger.Swallow("WheelAutoScroll.mark", ex);
                try { s.Mark?.Dispose(); } catch { }
                s.Mark = null;
            }

            // The mouse, held for the mark while it lasts: the pointer's shape stays the scroll's over every control, and clicks
            // anywhere in Tempo come here first. Where it can't be held (a test's own desktop), it still runs — it just isn't
            // ended by the mouse being taken.
            try
            {
                IntPtr capture = s.Mark != null && s.Mark.Handle != IntPtr.Zero ? s.Mark.Handle : owner.Handle;
                SetCapture(capture);
                s.CaptureHwnd = capture;
                s.HadCapture = GetCapture() == capture;
            }
            catch { s.HadCapture = false; }
            try { s.HadForeground = IsOurs(GetForegroundWindow()); } catch { s.HadForeground = false; }

            ShowPointer(s);
            Motion.Subscribe(TickAction);
            if (!Motion.IsSubscribed(TickAction))
            {
                // No frame clock (it was never started on this thread): a timer on Windows' 15.6 ms grid does the job.
                _fallback ??= new Timer { Interval = 15 };
                _fallback.Tick -= OnFallbackTick;
                _fallback.Tick += OnFallbackTick;
                _fallback.Start();
            }
            Utils.Logger.Debug("[scroll] autoscroll started on " + target.What + " (a press of the wheel" +
                               (s.Vertical && s.Sideways ? "; it scrolls both ways" : s.Sideways ? "; it scrolls sideways" : "") + ").");
        }

        private static void OnFallbackTick(object sender, EventArgs e) => Tick();

        private static void End(Session s, string why)
        {
            if (!ReferenceEquals(_session, s)) { return; }
            _session = null;
            try { Motion.Unsubscribe(TickAction); } catch { }
            try { _fallback?.Stop(); } catch { }
            // The press that started it is still down: its release is ours too.
            if (s.ButtonHeld) { Owe(MiddleBit); }
            try { if (s.CaptureHwnd != IntPtr.Zero && GetCapture() == s.CaptureHwnd) { ReleaseCapture(); } } catch { }
            try { s.Mark?.Dispose(); } catch { }
            s.Mark = null;
            PutPointerBack();

            double secs = (Stopwatch.GetTimestamp() - s.StartTicks) / (double)Stopwatch.Frequency;
            _lastWhat = s.Target.What;
            _lastAt = DateTime.Now;
            _lastSeconds = secs;
            _lastMoved = s.Moved;
            _lastPeak = s.Peak;
            _lastEndedBy = why;
            _lastSteps = StepsLine(s);
            Utils.Logger.Debug("[scroll] autoscroll on " + s.Target.What + " ended by " + why + " after " + secs.ToString("0.0") + " s: "
                               + s.Moved.ToString("N0") + " px, up to " + ((int)s.Peak).ToString("N0") + " px/s" + _lastSteps + ".");
        }

        /// <summary>One frame of it: where the pointer is from the mark decides which way and how fast.</summary>
        private static void Tick()
        {
            Session s = _session;
            if (s == null) { return; }
            // A frame that throws ends the scroll here, cleanly. Let out, the frame clock would drop this tick and say nothing,
            // and the mouse would stay held for a scroll that no longer moved.
            try { Frame(s); }
            catch (Exception ex)
            {
                Utils.Logger.Swallow("WheelAutoScroll.frame", ex);
                End(s, "an error");
            }
        }

        private static void Frame(Session s)
        {
            string gone = Gone(s);
            if (gone != null) { End(s, gone); return; }

            using var doing = UiStallWatch.Doing("autoscrolling " + s.Target.What);
            long now = Stopwatch.GetTimestamp();

            s.Pointer = Pointer(s);
            int dx = s.Pointer.X - s.Origin.X, dy = s.Pointer.Y - s.Origin.Y;
            double dead = DeadZone96 * s.Scale;
            if (s.ButtonHeld && !s.Dragged && (Math.Abs(dx) > dead || Math.Abs(dy) > dead)) { s.Dragged = true; }
            // The wheel let go where its release never reaches Tempo (over another program, the mouse not held for it there):
            // the button itself says so. Its release, should it come after all, is still ours to drop. (Not under a test: a
            // posted press never moves the button.)
            if (s.ButtonHeld && PointerForTest == null && (GetAsyncKeyState(VK_MBUTTON) & 0x8000) == 0)
            {
                s.ButtonHeld = false;
                Owe(MiddleBit);
                if (s.Dragged) { End(s, "letting go of the wheel"); return; }
            }

            // Round 68 — resting after a costly step. A step that costs more than a frame (a page whose cards all paint at
            // once, held still under its picture) used to be followed by the next straight away: the clock's next frame was
            // waiting before this one ended, and Tempo did nothing but scroll — clicks, keys, paints and its own health check
            // all waited until the wheel was let go (the user's log, 2026-12-12: "the window was held 1298 ms (1.3 s) —
            // autoscrolling the settings page"). Now a step that took longer than RestAfterMs is followed by a rest as long as
            // it: at least half of Tempo's time stays its own, and the distance of the next step still follows the clock.
            if (RestForTest && now < s.RestUntilTicks)
            {
                s.Rested++;
                ShowPointer(s);
                return;
            }

            // At most 100 ms a step: a window that was held a while must not jump the page by all of it at once (a step after a
            // rest covers the rest too).
            double dt = Math.Min(0.1, Math.Max(0, (now - s.LastTicks) / (double)Stopwatch.Frequency));
            s.LastTicks = now;

            double vx = s.Sideways ? Math.Sign(dx) * SpeedFor(Math.Abs(dx), s.Scale) : 0;
            double vy = s.Vertical ? Math.Sign(dy) * SpeedFor(Math.Abs(dy), s.Scale) : 0;
            s.Speed = Math.Sqrt(vx * vx + vy * vy);
            if (s.Speed > s.Peak) { s.Peak = s.Speed; }

            s.AccX += vx * dt;
            s.AccY += vy * dt;
            if (vx == 0) { s.AccX = 0; }
            if (vy == 0) { s.AccY = 0; }
            int mx = (int)s.AccX, my = (int)s.AccY;   // toward zero: the rest waits for the next frame
            if (mx != 0 || my != 0)
            {
                long stepStart = Stopwatch.GetTimestamp();
                Size moved = s.Target.ScrollBy(mx, my);
                StepCostForTest?.Invoke();
                long stepEnd = Stopwatch.GetTimestamp();
                // Ended while it stepped (whatever ran meanwhile stopped it): nothing more of this frame — no pointer shape or
                // mark for a scroll that is over.
                if (!ReferenceEquals(_session, s)) { return; }
                s.AccX -= mx;
                s.AccY -= my;
                // At an end nothing builds up: turning back answers at once.
                if (mx != 0 && moved.Width == 0) { s.AccX = 0; }
                if (my != 0 && moved.Height == 0) { s.AccY = 0; }
                s.Moved += Math.Abs(moved.Width) + Math.Abs(moved.Height);

                double stepMs = (stepEnd - stepStart) * 1000.0 / Stopwatch.Frequency;
                s.Steps++;
                s.StepMsTotal += stepMs;
                if (stepMs > s.StepMsWorst) { s.StepMsWorst = stepMs; }
                s.RestUntilTicks = stepMs > RestAfterMs ? stepEnd + (long)(stepMs * Stopwatch.Frequency / 1000.0) : 0;
            }

            s.DirX = vx > 0 ? 1 : vx < 0 ? -1 : 0;
            s.DirY = vy > 0 ? 1 : vy < 0 ? -1 : 0;
            ShowPointer(s);
            s.Mark?.Refresh(s);
        }

        /// <summary>Why it has to end now, or null: what it scrolls went away, the window was hidden, the mouse or the focus was taken.</summary>
        private static string Gone(Session s)
        {
            // A click that reached the mark without passing the filter: a message loop of Windows' own (a message box) was
            // running, and the mouse, held for the mark, took it there.
            if (_clickedPastFilter) { _clickedPastFilter = false; return "a click"; }
            Control c = s.Target.Control;
            if (c == null || c.IsDisposed || !c.IsHandleCreated) { return "what it scrolled going away"; }
            if (!c.Visible) { return c is TabPage ? "a switch to another tab" : "what it scrolled being hidden"; }
            if (s.Owner == null || s.Owner.IsDisposed || !s.Owner.Visible || s.Owner.WindowState == FormWindowState.Minimized)
            {
                return "the window being hidden";
            }
            if (s.HadCapture)
            {
                IntPtr cap = GetCapture();
                if (cap != s.CaptureHwnd) { return "another window taking the mouse"; }
            }
            if (s.HadForeground && !IsOurs(GetForegroundWindow())) { return "Tempo losing the focus"; }
            return null;
        }

        /// <summary>Pixels a second, <paramref name="distance"/> pixels from the mark: still inside the dead zone, then faster the further away.</summary>
        internal static double SpeedFor(int distance, float scale)
        {
            double d = distance / Math.Max(1f, scale) - DeadZone96;
            if (d <= 0) { return 0; }
            // About 75 px/s just past the mark (reading pace), 1,150 px/s at 100 px, 3,200 px/s at 200 px.
            double v = 7.0 * d + 0.045 * d * d;
            return Math.Min(MaxSpeed96, v) * Math.Max(1f, scale);
        }

        private static Point Pointer(Session s)
        {
            Func<Point> test = PointerForTest;
            if (test != null)
            {
                try { return test(); } catch { return s.Pointer; }
            }
            return GetCursorPos(out POINT p) ? new Point(p.X, p.Y) : s.Pointer;
        }

        /// <summary>The pointer's shape: at rest over the mark, or an arrow the way it scrolls — Windows' own autoscroll cursors.</summary>
        private static void ShowPointer(Session s)
        {
            Cursor want;
            if (s.DirX == 0 && s.DirY == 0)
            {
                want = s.Vertical && s.Sideways ? Cursors.NoMove2D : s.Sideways ? Cursors.NoMoveHoriz : Cursors.NoMoveVert;
            }
            else if (s.DirX == 0) { want = s.DirY < 0 ? Cursors.PanNorth : Cursors.PanSouth; }
            else if (s.DirY == 0) { want = s.DirX < 0 ? Cursors.PanWest : Cursors.PanEast; }
            else if (s.DirY < 0) { want = s.DirX < 0 ? Cursors.PanNW : Cursors.PanNE; }
            else { want = s.DirX < 0 ? Cursors.PanSW : Cursors.PanSE; }
            s.Shown = want;
            // Every frame, not only on a change: over another program's window (the mouse is ours there only while a button is
            // down) that program sets its own, and coming back must show this one again. Only while the pointer is over one of
            // Tempo's windows, though — set over another program's, the two shapes would take turns sixty times a second.
            try
            {
                if (PointerForTest == null)
                {
                    var p = new POINT { X = s.Pointer.X, Y = s.Pointer.Y };
                    if (!IsOurs(WindowFromPoint(p))) { return; }
                }
                Cursor.Current = want;
            }
            catch { }
        }

        /// <summary>The pointer's own shape again, at once, where it is (not at the next move).</summary>
        private static void PutPointerBack()
        {
            try
            {
                if (PointerForTest != null) { Cursor.Current = Cursors.Default; return; }
                if (!GetCursorPos(out POINT p)) { return; }
                IntPtr under = WindowFromPoint(p);
                // Over another program's window the shape is that program's to set: touching it would flash the arrow there.
                if (under == IntPtr.Zero || !IsOurs(under)) { return; }
                Cursor.Current = Cursors.Default;
                IntPtr where = (IntPtr)((p.Y << 16) | (p.X & 0xFFFF));
                int hit = (int)(long)SendMessage(under, WM_NCHITTEST, IntPtr.Zero, where);
                SendMessage(under, WM_SETCURSOR, under, (IntPtr)(((long)WM_MOUSEMOVE << 16) | (uint)(hit & 0xFFFF)));
            }
            catch { }
        }

        private static bool IsOurs(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) { return false; }
            GetWindowThreadProcessId(hwnd, out uint pid);
            return pid == (uint)Environment.ProcessId;
        }

        // ── What scrolls ─────────────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>Something that scrolls, moved by pixels: the scroll's own units (rows, lines) are made from them here.</summary>
        private abstract class ScrollTarget
        {
            public Control Control;
            protected ScrollTarget(Control c) { Control = c; }

            /// <summary>In words for Live debug: "the Settings page", "a list (SessionHistoryListView)" — never its text.</summary>
            public virtual string What => "a " + Control.GetType().Name;

            public abstract bool CanScroll(bool vertical);
            public abstract bool AtStart(bool vertical);
            public abstract bool AtEnd(bool vertical);

            /// <summary>Moves by about (dx, dy) pixels; what really moved.</summary>
            public abstract Size ScrollBy(int dx, int dy);

            protected IntPtr H => Control.Handle;

            protected bool Info(bool vertical, out SCROLLINFO si)
            {
                si = new SCROLLINFO { cbSize = Marshal.SizeOf(typeof(SCROLLINFO)), fMask = SIF_ALL };
                return GetScrollInfo(H, vertical ? SB_VERT : SB_HORZ, ref si);
            }

            /// <summary>Has a scroll bar that way with somewhere to go.</summary>
            protected bool BarRange(bool vertical)
            {
                long style = (long)GetWindowLongPtr(H, GWL_STYLE);
                if ((style & (vertical ? WS_VSCROLL : WS_HSCROLL)) == 0) { return false; }
                return Info(vertical, out SCROLLINFO si) && si.nMax - si.nMin + 1 > Math.Max(1, si.nPage);
            }

            protected bool BarAtStart(bool vertical) => !Info(vertical, out SCROLLINFO si) || si.nPos <= si.nMin;
            protected bool BarAtEnd(bool vertical) => !Info(vertical, out SCROLLINFO si) || si.nPos + Math.Max(1, si.nPage) > si.nMax;
        }

        /// <summary>A page, a panel or a dialog that scrolls by itself (AutoScroll): pixels, as the wheel moves it.</summary>
        private sealed class PanelTarget : ScrollTarget
        {
            private readonly ScrollableControl _sc;
            public PanelTarget(ScrollableControl sc) : base(sc) { _sc = sc; }

            public override string What
            {
                get
                {
                    if (_sc is TabPage page) { return "the " + (string.IsNullOrEmpty(page.Name) ? page.Text : page.Name) + " page"; }
                    if (_sc is Form) { return "a dialog (" + _sc.GetType().Name + ")"; }
                    return "a panel (" + _sc.GetType().Name + (string.IsNullOrEmpty(_sc.Name) ? "" : " " + _sc.Name) + ")";
                }
            }

            private int Range(bool vertical)
            {
                Rectangle d = _sc.DisplayRectangle;
                Size view = _sc.ClientSize;
                return Math.Max(0, vertical ? d.Height - view.Height : d.Width - view.Width);
            }

            private int Pos(bool vertical) => vertical ? -_sc.AutoScrollPosition.Y : -_sc.AutoScrollPosition.X;

            public override bool CanScroll(bool vertical) => _sc.AutoScroll && Range(vertical) > 0;
            public override bool AtStart(bool vertical) => Pos(vertical) <= 0;
            public override bool AtEnd(bool vertical) => Pos(vertical) >= Range(vertical);

            public override Size ScrollBy(int dx, int dy)
            {
                if (!_sc.AutoScroll) { return Size.Empty; }
                int x0 = Pos(false), y0 = Pos(true);
                int x = Math.Max(0, Math.Min(Range(false), x0 + dx));
                int y = Math.Max(0, Math.Min(Range(true), y0 + dy));
                if (x == x0 && y == y0) { return Size.Empty; }
                // A page takes the step as the wheel and the keys do — held still and painted at once, so it never smears.
                if (_sc is BackdropTabPage backdrop) { backdrop.ScrollToByAutoscroll(x, y); }
                else { _sc.AutoScrollPosition = new Point(x, y); }
                return new Size(Pos(false) - x0, Pos(true) - y0);
            }
        }

        /// <summary>A rich text (Live debug's panes, the captions transcript): pixels, by EM_GET/SETSCROLLPOS.</summary>
        private sealed class RichEditTarget : ScrollTarget
        {
            public RichEditTarget(RichTextBox box) : base(box) { }

            public override string What => "a text (" + Control.GetType().Name + (string.IsNullOrEmpty(Control.Name) ? "" : " " + Control.Name) + ")";
            public override bool CanScroll(bool vertical) => BarRange(vertical);
            public override bool AtStart(bool vertical) => BarAtStart(vertical);
            public override bool AtEnd(bool vertical) => BarAtEnd(vertical);

            public override Size ScrollBy(int dx, int dy)
            {
                var pos = new POINT();
                SendMessage(H, EM_GETSCROLLPOS, IntPtr.Zero, ref pos);
                var want = new POINT { X = Math.Max(0, pos.X + dx), Y = Math.Max(0, pos.Y + dy) };
                if (want.X == pos.X && want.Y == pos.Y) { return Size.Empty; }
                // Through the window: Tempo's scroll bar over it watches the same messages and follows.
                SendMessage(H, EM_SETSCROLLPOS, IntPtr.Zero, ref want);
                var now = new POINT();
                SendMessage(H, EM_GETSCROLLPOS, IntPtr.Zero, ref now);
                return new Size(now.X - pos.X, now.Y - pos.Y);
            }
        }

        /// <summary>A plain multi-line text box: by lines (EM_LINESCROLL), the pixels counted up into them.</summary>
        private sealed class EditTarget : ScrollTarget
        {
            private int _carryX, _carryY;
            public EditTarget(TextBoxBase box) : base(box) { }

            public override bool CanScroll(bool vertical) => BarRange(vertical);
            public override bool AtStart(bool vertical) => BarAtStart(vertical);
            public override bool AtEnd(bool vertical) => BarAtEnd(vertical);

            public override Size ScrollBy(int dx, int dy)
            {
                int lineH = Math.Max(4, Control.Font.Height);
                int charW = Math.Max(3, TextRenderer.MeasureText("0000000000", Control.Font).Width / 10);
                _carryY += dy;
                _carryX += dx;
                int lines = _carryY / lineH, chars = _carryX / charW;
                if (lines == 0 && chars == 0) { return Size.Empty; }
                _carryY -= lines * lineH;
                _carryX -= chars * charW;
                Info(true, out SCROLLINFO v0);
                Info(false, out SCROLLINFO h0);
                SendMessage(H, EM_LINESCROLL, (IntPtr)chars, (IntPtr)lines);
                Info(true, out SCROLLINFO v1);
                Info(false, out SCROLLINFO h1);
                var moved = new Size((h1.nPos - h0.nPos) * charW, (v1.nPos - v0.nPos) * lineH);
                if (lines != 0 && moved.Height == 0) { _carryY = 0; }
                if (chars != 0 && moved.Width == 0) { _carryX = 0; }
                return moved;
            }
        }

        /// <summary>
        /// A list view (Statistics' history, the step lists, Multi-Point's points, the Accounts list). A details list scrolls by
        /// whole rows (LVM_SCROLL rounds anything else to a row), so the pixels are counted up into rows; sideways by pixels.
        /// </summary>
        private sealed class ListViewTarget : ScrollTarget
        {
            private readonly ListView _list;
            private int _carryY;
            public ListViewTarget(ListView list) : base(list) { _list = list; }

            public override string What => "a list (" + Control.GetType().Name + (string.IsNullOrEmpty(Control.Name) ? "" : " " + Control.Name) + ")";
            public override bool CanScroll(bool vertical) => BarRange(vertical);
            public override bool AtStart(bool vertical) => BarAtStart(vertical);
            public override bool AtEnd(bool vertical) => BarAtEnd(vertical);

            private int RowHeight()
            {
                try
                {
                    int count = _list.VirtualMode ? _list.VirtualListSize : _list.Items.Count;
                    if (count > 0)
                    {
                        int h = _list.GetItemRect(0).Height;
                        if (h > 0) { return h; }
                    }
                }
                catch { }
                return Math.Max(8, _list.Font.Height + 4);
            }

            public override Size ScrollBy(int dx, int dy)
            {
                int rowH = RowHeight();
                _carryY += dy;
                int rows = _carryY / rowH;
                _carryY -= rows * rowH;
                if (rows == 0 && dx == 0) { return Size.Empty; }
                Info(true, out SCROLLINFO v0);
                Info(false, out SCROLLINFO h0);
                SendMessage(H, LVM_SCROLL, (IntPtr)dx, (IntPtr)(rows * rowH));
                Info(true, out SCROLLINFO v1);
                Info(false, out SCROLLINFO h1);
                var moved = new Size(h1.nPos - h0.nPos, (v1.nPos - v0.nPos) * rowH);
                if (rows != 0 && moved.Height == 0) { _carryY = 0; }
                return moved;
            }
        }

        /// <summary>A list box (the macro list): by rows, through the list's own line scroll — which Tempo's scroll bar takes without
        /// Windows' slow list animation (ScrollSkin).</summary>
        private sealed class ListBoxTarget : ScrollTarget
        {
            private readonly ListBox _list;
            private int _carryY;
            public ListBoxTarget(ListBox list) : base(list) { _list = list; }

            public override string What => "a list (" + Control.GetType().Name + (string.IsNullOrEmpty(Control.Name) ? "" : " " + Control.Name) + ")";
            public override bool CanScroll(bool vertical) => vertical && BarRange(true);
            public override bool AtStart(bool vertical) => !vertical || _list.TopIndex <= 0;
            public override bool AtEnd(bool vertical) => !vertical || BarAtEnd(true);

            public override Size ScrollBy(int dx, int dy)
            {
                int rowH = Math.Max(4, _list.ItemHeight);
                _carryY += dy;
                int rows = _carryY / rowH;
                _carryY -= rows * rowH;
                if (rows == 0) { return Size.Empty; }
                int top = _list.TopIndex;
                IntPtr dir = (IntPtr)(rows > 0 ? SB_LINEDOWN : SB_LINEUP);
                for (int i = 0; i < Math.Min(40, Math.Abs(rows)); i++) { SendMessage(H, WM_VSCROLL, dir, IntPtr.Zero); }
                SendMessage(H, WM_VSCROLL, (IntPtr)SB_ENDSCROLL, IntPtr.Zero);
                int moved = _list.TopIndex - top;
                if (moved == 0) { _carryY = 0; }
                return new Size(0, moved * rowH);
            }
        }

        // ── The mark where it was pressed ─────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// A round mark in the theme's colours where the wheel was pressed, with an arrow each way it can scroll: the way it is
        /// going in the accent, a way already at its end faint. A layered window of its own, owned by the window it is over, that
        /// never takes a click or the focus.
        /// </summary>
        private sealed class OriginMark : NativeWindow, IDisposable
        {
            private LayeredSurface _surface;
            private Point _topLeft;
            private string _drawn;   // what the picture shows now, so a frame that changes nothing costs nothing

            public void Show(Form owner, Session s)
            {
                int size = (int)Math.Round(40 * s.Scale) | 1;   // odd: the press is its middle pixel
                _topLeft = new Point(s.Origin.X - size / 2, s.Origin.Y - size / 2);
                var cp = new CreateParams
                {
                    Caption = string.Empty,
                    Style = unchecked((int)WS_POPUP),
                    ExStyle = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
                    Parent = owner.Handle,
                    X = _topLeft.X, Y = _topLeft.Y, Width = size, Height = size
                };
                CreateHandle(cp);
                try { int on = 1; DwmSetWindowAttribute(Handle, DWMWA_TRANSITIONS_FORCEDISABLED, ref on, sizeof(int)); } catch { }
                _surface = new LayeredSurface(size, size);
                Refresh(s);
                SetWindowPos(Handle, IntPtr.Zero, _topLeft.X, _topLeft.Y, size, size,
                             SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOOWNERZORDER);
            }

            public void Refresh(Session s)
            {
                if (_surface == null || Handle == IntPtr.Zero) { return; }
                ScrollTarget t = s.Target;
                bool up = s.Vertical && !Safe(() => t.AtStart(true)), down = s.Vertical && !Safe(() => t.AtEnd(true));
                bool left = s.Sideways && !Safe(() => t.AtStart(false)), right = s.Sideways && !Safe(() => t.AtEnd(false));
                Theme theme = TempoMessageForm.CurrentTheme ?? Theme.ForKind(Models.ThemeKind.Dark);
                string key = s.Vertical + "" + s.Sideways + up + down + left + right + s.DirX + s.DirY + theme.Accent.ToArgb() + theme.Surface.ToArgb();
                if (key == _drawn) { return; }
                _drawn = key;
                Draw(s, theme, up, down, left, right);
                _surface.Push(Handle, _topLeft);
            }

            private static bool Safe(Func<bool> f)
            {
                try { return f(); } catch { return false; }
            }

            private void Draw(Session s, Theme theme, bool up, bool down, bool left, bool right)
            {
                float k = s.Scale;
                int size = _surface.Width;
                float c = size / 2f;
                float r = 14f * k;
                Color surface = theme.Surface;
                Color ink = Theme.Readable(theme.Text, surface, 4.5);
                Color accent = Theme.Readable(theme.Accent, surface, 3.0);
                Color faint = Color.FromArgb(90, ink);
                Color ring = Theme.Readable(theme.Border, surface, 3.0);
                using (Graphics g = Graphics.FromImage(_surface.Bitmap))
                {
                    g.Clear(Color.Transparent);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    // A soft shadow, so it reads over any page colour and any wallpaper.
                    for (int i = 3; i >= 1; i--)
                    {
                        float sr = r + i * 1.3f * k;
                        using (var shadow = new SolidBrush(Color.FromArgb(26, 0, 0, 0)))
                        {
                            g.FillEllipse(shadow, c - sr, c - sr + 0.8f * k, sr * 2, sr * 2);
                        }
                    }
                    using (var body = new SolidBrush(Color.FromArgb(242, surface)))
                    {
                        g.FillEllipse(body, c - r, c - r, r * 2, r * 2);
                    }
                    using (var pen = new Pen(ring, Math.Max(1f, 1.2f * k)))
                    {
                        g.DrawEllipse(pen, c - r, c - r, r * 2, r * 2);
                    }
                    using (var dot = new SolidBrush(ink))
                    {
                        float d = 2.2f * k;
                        g.FillEllipse(dot, c - d, c - d, d * 2, d * 2);
                    }
                    float tip = 10.5f * k, baseAt = 6.2f * k, half = 3.6f * k;
                    if (s.Vertical)
                    {
                        Arrow(g, c, c, 0, -1, tip, baseAt, half, !up ? faint : s.DirY < 0 ? accent : ink);
                        Arrow(g, c, c, 0, 1, tip, baseAt, half, !down ? faint : s.DirY > 0 ? accent : ink);
                    }
                    if (s.Sideways)
                    {
                        Arrow(g, c, c, -1, 0, tip, baseAt, half, !left ? faint : s.DirX < 0 ? accent : ink);
                        Arrow(g, c, c, 1, 0, tip, baseAt, half, !right ? faint : s.DirX > 0 ? accent : ink);
                    }
                }
            }

            protected override void WndProc(ref Message m)
            {
                // The filter takes every click while it lasts — in Tempo's own message loops. A message box runs Windows' loop,
                // which passes no filter, and with the mouse held for the mark its OK button could not be clicked: a click
                // arriving here ends the scroll at the next frame instead (never from inside this window's own message).
                if (IsPress(m.Msg, out _)) { _clickedPastFilter = true; }
                base.WndProc(ref m);
            }

            /// <summary>A small filled triangle pointing (ux, uy) from the middle.</summary>
            private static void Arrow(Graphics g, float cx, float cy, int ux, int uy, float tip, float baseAt, float half, Color colour)
            {
                var pts = new PointF[3];
                pts[0] = new PointF(cx + ux * tip, cy + uy * tip);
                pts[1] = new PointF(cx + ux * baseAt - uy * half, cy + uy * baseAt - ux * half);
                pts[2] = new PointF(cx + ux * baseAt + uy * half, cy + uy * baseAt + ux * half);
                using (var b = new SolidBrush(colour)) { g.FillPolygon(b, pts); }
            }

            public void Dispose()
            {
                try { if (Handle != IntPtr.Zero) { DestroyHandle(); } } catch { }
                _surface?.Dispose();
                _surface = null;
            }
        }

        // ── Win32 ────────────────────────────────────────────────────────────────────────────────────────────────────────

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct SCROLLINFO { public int cbSize, fMask, nMin, nMax, nPage, nPos, nTrackPos; }

        private const int SIF_ALL = 0x17, SB_HORZ = 0, SB_VERT = 1;
        private const int SB_LINEUP = 0, SB_LINEDOWN = 1, SB_ENDSCROLL = 8;
        private const int WM_VSCROLL = 0x0115, WM_NCHITTEST = 0x0084, WM_SETCURSOR = 0x0020;
        private const int EM_LINESCROLL = 0x00B6, EM_GETSCROLLPOS = 0x04DD, EM_SETSCROLLPOS = 0x04DE;
        private const int LVM_SCROLL = 0x1000 + 20;
        private const int GWL_STYLE = -16;
        private const long WS_CHILD = 0x40000000L, WS_VSCROLL = 0x00200000L, WS_HSCROLL = 0x00100000L;
        private const uint WS_POPUP = 0x80000000;
        private const int WS_EX_LAYERED = 0x00080000, WS_EX_TRANSPARENT = 0x00000020, WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOOLWINDOW = 0x00000080;
        private const uint GA_PARENT = 1;
        private const uint SWP_NOACTIVATE = 0x0010, SWP_SHOWWINDOW = 0x0040, SWP_NOOWNERZORDER = 0x0200;
        private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;

        private const int VK_MBUTTON = 0x04;
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] private static extern IntPtr GetMessageExtraInfo();
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hWnd, ref POINT p);
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT p);
        [DllImport("user32.dll")] private static extern IntPtr SetCapture(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern IntPtr GetCapture();
        [DllImport("user32.dll")] private static extern bool ReleaseCapture();
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
        [DllImport("user32.dll")] private static extern bool GetScrollInfo(IntPtr hWnd, int bar, ref SCROLLINFO si);
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref POINT lParam);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    }
}

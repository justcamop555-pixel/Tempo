using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace AutoClicker.UI
{
    /// <summary>
    /// A still picture of an area of a window, held over it while the area repaints underneath, so the change
    /// reaches the screen in one piece.
    ///
    /// A tab switch repaints the page control by control, and the screen shows the window as it is at every
    /// refresh: until a control has painted, its rectangle still holds the OLD page's pixels. Recorded off the
    /// screen (scratchpad/tabframes), each switch passed through 2–11 half-drawn pictures — the Clicker tab's
    /// buttons and first card over the Macros page, stripes of new background through the old cards.
    /// Painting the tab area into one buffer (WS_EX_COMPOSITED) removed almost all of them but cannot draw a
    /// list view: every list view, even a plain one, comes out BLACK inside a composited window
    /// (scratchpad/lvprobe), and Multi-Point's points list was a black box for a frame.
    ///
    /// This needs nothing from the controls. The picture is copied from the window's own surface (not the
    /// screen, so a window over Tempo is not copied) the moment before the switch, shown in a layered,
    /// click-through, never-activated window sitting directly above Tempo, and taken away once the new page
    /// has painted completely. The picture is exactly what was already on screen, so putting it up changes
    /// nothing; taking it down shows the finished page.
    /// </summary>
    internal sealed class SwitchCurtain : NativeWindow, IDisposable
    {
        private bool _up;

        /// <summary>Whether the picture is up, waiting for the switch under it to finish painting.</summary>
        public bool IsUp => _up;

        /// <summary>Whether a change is playing on the picture (the old page leaving, a transition, a fade, a fold).</summary>
        public bool IsAnimating => Volatile.Read(ref _job) != null;

        // ── The transition (2026-11-08, the user: "make new animation for switch tab") ─────────────────────
        //
        // The picture used to come down in one go once the new page had painted: correct, but a cut. Now, once
        // the page under it is finished, the new page is copied off the window's own surface too (the picture
        // covers it on the screen, not on the surface) and the picture plays the change — the new page rising
        // into place from a little below while it fades in over the old one (falling from a little above when
        // the tab is higher up the sidebar), 220 ms, decelerating. Every frame is two whole pictures blended:
        // no control paints during it, so it can never show a half-drawn page, and the last frame IS the page
        // under it, so taking the picture away changes nothing. The page is live underneath throughout (the
        // picture lets clicks through). Switching again mid-way continues from the frame on screen.
        private const double TransitionMs = 220;
        private const int TransitionDistance96 = 20;

        // ── Round 59 (2026-12-04, the user: "improve; tab switch action") ─────────────────────────────────────
        //
        // Measured on the real window (scratchpad/tabswitch59): the click was answered at once by the sidebar, but the
        // page did not move until the new one was ready — 13–173 ms of page work, then 9–68 ms more before the first
        // frame — so a switch to Settings or Keybinds sat still for up to a quarter of a second. And every frame was drawn
        // on the UI thread: through the 225 ms of motion the window was busy 90–210 ms of it, so a click on the next tab
        // waited behind the frames, and the frames waited behind the page's own work (and behind the frame clock's sleeps
        // on Windows' 15.6 ms timer: three frames held 17–40 ms in every transition, Motion.cs).
        //
        // Now the frames are drawn on a thread of their own. The picture's window belongs to the UI thread, but handing
        // it a new picture at the place and size it already has waits for nothing on that thread (GdiDib.Push: filmed on
        // the real screen, ~0.2 ms and on the screen at once while the UI thread was busy), so no frame waits for the
        // window, and the window never waits for a frame. The place and size go with every frame: round 59 left them out
        // (NULL, "not changing"), Windows took every frame and showed none — the user saw the old page stand still for a
        // quarter of a second and the new one appear in one jump ("i dont see animation effect for tab switch", 2026-12-06;
        // the tests had counted the frames drawn, on a desktop nobody sees, never what reached a screen: scratchpad/tabfilm
        // films it now). And the old page starts to leave the moment the picture goes up (BeginLeave): it drifts a few pixels away
        // from where the new page will come in and dims toward the page's background — the click is answered by movement
        // in the next frame, however long the new page takes. When the new page is ready it rises into place over it as
        // before, the old page still on its way out underneath.
        private const double LeaveMs = 180;
        private const double LeaveDim = 0.30;
        private const int LeaveDistance96 = 8;

        // ── Round 64 (2026-12-09, the user: "tab switch action, i saw pre load freeze for under second") ─────────────────────
        //
        // The old page finished leaving in 180 ms and then stood still until the new page was ready. On a first visit whose
        // windows were made inside the click (333 and 488 ms in the user's log that evening) that is a frozen page for a few
        // hundred ms — the window's thread is busy, and nothing on screen said so. The frames are this thread's, not the
        // window's, so they go on now: the old page keeps dimming toward the page's background (to WaitDim over WaitDimMs), and
        // once the new page is RingDelayMs late a small ring turns in the middle of the page — the page is being made. The new
        // page comes in over both as before. A switch whose page is ready in time looks exactly as it did.
        private const double WaitDim = 0.55;
        private const double WaitDimMs = 700;
        private const double RingDelayMs = 220;
        private const double RingFadeMs = 200;
        private const double RingTurnMs = 900;
        /// <summary>Frames while waiting for the page: about 60 a second is plenty for a dim and a ring.</summary>
        private const double WaitFrameGapMs = 1000.0 / 60;
        private const double RingRadius96 = 14, RingThickness96 = 3.5;
        /// <summary>The soft disc of the page's colour under the ring, past its outer edge (so it reads over text and pictures).</summary>
        private const double RingDiscMargin96 = 9;
        /// <summary>The ring's own picture (premultiplied), drawn and blended on the frame thread only.</summary>
        private GdiDib _ringDib;
        private int[] _ringPixels;

        /// <summary>Switches that waited for their page past the old page's leaving, and those that showed the ring (Live debug, tests).</summary>
        internal static int Waits, RingsShown;

        private GdiDib _old, _new, _frame, _backDib;
        private bool _frameShown;   // the window shows _frame (a frame has been handed over from it), not _old
        private Rectangle _rect;
        private int _dir, _distance;

        // ── The frame thread ──────────────────────────────────────────────────────────────────────────────
        //
        // Everything the frames draw with — the pictures, the fold's measures, the pinned boxes — is touched only under
        // _gate, on either thread. The window itself is shown, placed, hidden and destroyed only by the UI thread; the
        // frame thread only hands it pictures in place, and asks the UI thread to take it down (WM_LIFT) when a change
        // has played to its end.
        private readonly object _gate = new object();
        private Job _job;
        private int _gen;                   // every picture put up and every change started or ended moves it on
        private Thread _thread;
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private volatile bool _exit;
        private static readonly Stopwatch _clock = Stopwatch.StartNew();
        private static double NowMs => _clock.Elapsed.TotalMilliseconds;
        private double _drawNowMs;          // the frame being drawn: its time (the leave runs on its own clock)
        private Job _drawJob;               // and its change

        /// <summary>What is playing on the picture. Made by the UI thread, then read and moved on by the frame thread under _gate.</summary>
        private sealed class Job
        {
            public string Kind;                 // "switch", "fade", "fold" — for Live debug
            public Action<double> Draw;         // the change's frame at t (0..1); null while the old page only leaves
            public double DurationMs;
            public double StartMs = -1;         // its clock starts at its first frame, as Motion's do (Animation.Clocked)
            public bool Leave;                  // the old page leaving underneath (a tab switch, BeginLeave)
            public double LeaveStartMs = -1;
            public int LeaveDir, LeaveDistance;
            // Round 64: the ring shown while the new page is late — its colour and size (pixels), and the frames of the wait.
            public bool Ring;
            public int RingR, RingG, RingB, RingSize;
            public double RingRadius, RingThickness, RingDisc;
            public int WaitFrames, RingFrames;
            public double MinGapMs;             // never two frames inside one refresh of the screen the window is on
            public IntPtr Hwnd;
            public Point At;                    // where the window is on the screen: every frame is handed over with it
            public int Gen;
            // For Live debug and the tests.
            public double CoveredAtMs, ArrivedAtMs = -1;
            public int LeaveFrames, Frames;
            public double LastFrameMs = -1, WorstGapMs;
        }

        /// <summary>Frames drawn off the UI thread so far, by every curtain (Live debug).</summary>
        internal static long FramesDrawn;

        /// <summary>Frames Windows would not take (UpdateLayeredWindow said no), by every curtain (Live debug; 0 when all is well).</summary>
        internal static long FramesRefused;

        /// <summary>How the last tab switch played (Live debug, the tests): when the page began to move, the frames, the worst gap.</summary>
        internal static volatile string LastSwitch;

        /// <summary>The last tab switch's numbers (the tests): ms from the picture going up to the first frame of the old page
        /// leaving, to the new page being handed over, frames of each, and the longest wait between two frames.</summary>
        internal static double LastFirstFrameMs = -1, LastArrivedMs = -1, LastWorstGapMs = -1;
        internal static int LastLeaveFrames, LastFrames;

        /// <summary>
        /// Puts up a picture of what <paramref name="area"/> shows now, over it. False (and nothing shown) when
        /// it cannot — no window yet, nothing on screen, the copy failed.
        /// </summary>
        public bool Cover(Control area, Form owner)
        {
            if (area == null || owner == null || !area.IsHandleCreated || !owner.IsHandleCreated)
            {
                Lift();
                return false;
            }
            Rectangle r = area.RectangleToScreen(area.ClientRectangle);

            // A switch while the last one is still moving: what is on the screen is that change's frame, so it is the
            // picture to hold — copied off the window instead, the page would jump to where it is going.
            lock (_gate)
            {
                if (_job != null && _old != null && r == _rect && Handle != IntPtr.Zero && IsWindowVisible(Handle))
                {
                    _job = null;
                    _gen++;
                    if (_frameShown && _frame != null)
                    {
                        GdiDib held = _old;
                        _old = _frame;
                        _frame = held;
                        _frameShown = false;
                    }
                    _new?.Dispose();
                    _new = null;
                    FreePinned();
                    _up = true;
                    StartSafety(2000);
                    return true;
                }
            }

            Lift();
            if (!owner.Visible || owner.WindowState == FormWindowState.Minimized || owner.Opacity <= 0.0) { return false; }
            if (r.Width <= 0 || r.Height <= 0) { return false; }

            if (Handle == IntPtr.Zero)
            {
                var cp = new CreateParams
                {
                    Caption = string.Empty,
                    Style = WS_POPUP,
                    // Layered (its picture is given whole, never painted a piece at a time), click-through,
                    // never activated, never in Alt-Tab or on the taskbar.
                    ExStyle = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
                    // Owned by Tempo's window, so it stays with it in the stacking order.
                    Parent = owner.Handle,
                    X = r.X, Y = r.Y, Width = r.Width, Height = r.Height
                };
                CreateHandle(cp);
                // No fade on show or hide: it has to be there, and gone, in the very next frame.
                try { int on = 1; DwmSetWindowAttribute(Handle, DWMWA_TRANSITIONS_FORCEDISABLED, ref on, sizeof(int)); } catch { }
            }

            IntPtr screenDc = IntPtr.Zero, areaDc = IntPtr.Zero;
            lock (_gate)
            {
                try
                {
                    screenDc = GetDC(IntPtr.Zero);
                    areaDc = GetDC(area.Handle);
                    if (screenDc == IntPtr.Zero || areaDc == IntPtr.Zero) { return false; }
                    // Kept while the picture is up: it is where the transition starts from.
                    _old = new GdiDib(r.Width, r.Height);
                    // What is on screen there now. From the window's own surface when it is opaque — whatever sits
                    // over Tempo on the screen is not copied. A see-through window (Settings › window opacity) is
                    // copied off the SCREEN, already blended with what is behind it: a see-through picture over a
                    // see-through window let the page being repainted underneath show through it (recorded at 85%,
                    // 58 half-drawn frames), and blended the old page twice.
                    bool seeThrough = owner.Opacity < 0.999;
                    bool copied = seeThrough ? _old.CopyFrom(screenDc, r.X, r.Y) : _old.CopyFrom(areaDc, 0, 0);
                    // Opaque (the copy has no alpha of its own): it must hide the repaint under it completely.
                    if (!copied || !_old.Push(Handle, r.Location, 255, false))
                    {
                        FreePictures();
                        return false;
                    }

                    SetWindowPos(Handle, PlaceAbove(owner.Handle), r.X, r.Y, r.Width, r.Height,
                                 SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOOWNERZORDER);
                    _rect = r;
                    _frameShown = false;
                    _gen++;
                    _up = true;
                    StartSafety(2000);
                    return true;
                }
                catch
                {
                    FreePictures();
                    return false;
                }
                finally
                {
                    if (areaDc != IntPtr.Zero) { ReleaseDC(area.Handle, areaDc); }
                    if (screenDc != IntPtr.Zero) { ReleaseDC(IntPtr.Zero, screenDc); }
                }
            }
        }

        /// <summary>
        /// The picture is up over a tab switch: the old page starts to leave at once — a few pixels away from where the new
        /// page will come in (<paramref name="direction"/>: 1, it will rise from below; -1, settle from above; 0, neither)
        /// while it dims toward <paramref name="background"/> — and keeps going while the new page is made ready under it.
        /// <see cref="Transition"/> then brings the new page in over it. Nothing moves where nothing may: animations off in
        /// Windows, a see-through window.
        /// </summary>
        public void BeginLeave(int direction, Color background, Form owner, Color? ring = null)
        {
            if (owner == null || !Motion.Enabled || owner.Opacity < 0.999) { return; }
            double minGap = MinFrameGap(owner);
            double scale = owner.DeviceDpi / 96.0;
            int distance = Math.Max(2, (int)Math.Round(LeaveDistance96 * scale));
            // Round 64: the ring for a late page (see the note above), at the window's scale, on its soft disc.
            double radius = RingRadius96 * scale, thickness = Math.Max(2.5, RingThickness96 * scale);
            double disc = radius + thickness / 2 + RingDiscMargin96 * scale;
            int ringSize = (int)Math.Ceiling(2 * disc) + 2;
            lock (_gate)
            {
                if (!_up || _old == null || _job != null || Handle == IntPtr.Zero) { return; }
                try
                {
                    SetBack(background);
                    EnsureFrame(_old.Width, _old.Height);
                }
                catch { return; }
                _job = new Job
                {
                    Kind = "switch",
                    Leave = true,
                    LeaveDir = Math.Sign(direction),
                    LeaveDistance = distance,
                    MinGapMs = minGap,
                    Hwnd = Handle,
                    At = _rect.Location,
                    Gen = ++_gen,
                    CoveredAtMs = NowMs,
                    Ring = ring.HasValue && ringSize < Math.Min(_old.Width, _old.Height),
                    RingR = ring?.R ?? 0,
                    RingG = ring?.G ?? 0,
                    RingB = ring?.B ?? 0,
                    RingSize = ringSize,
                    RingRadius = radius,
                    RingThickness = thickness,
                    RingDisc = disc
                };
            }
            WakeFrames();
        }

        /// <summary>
        /// The switch has finished painting the new page under the picture: plays the change from the old page to
        /// it (see the note on the fields), and takes the picture away at the end. <paramref name="direction"/>: 1 for
        /// a tab further down the sidebar (the page rises into place), -1 for one further up (it settles down), 0 for a
        /// change in place (a plain cross-fade — MainForm.FadeChange).
        /// False — nothing started, the caller lifts the picture — when it can't: animations off in Windows, a
        /// see-through window, the area moved, the copy failed.
        /// <paramref name="pinned"/>: windows lying over the area that are not part of the page (the startup safety note
        /// card) — both pictures hold them, so they would slide and fade with the page, a doubled card jumping 20 px at
        /// every switch. They are drawn where they are, from the new picture, in every frame: they stand still.
        /// </summary>
        public bool Transition(Control area, Form owner, int direction, params Control[] pinned)
            => Play(area, owner, direction, TransitionMs, pinned, null, "switch");

        /// <summary>
        /// A cross-fade in place (direction 0) over <paramref name="durationMs"/> — MainForm.FadeChange: a feature's cover, the
        /// safety note, the Accounts screens, a theme change (longer: the whole window changes colour).
        /// </summary>
        public bool Fade(Control area, Form owner, double durationMs) => Play(area, owner, 0, durationMs, null, null, "fade");

        // ── A folded section opening or closing (2026-11-16, the user: "add animation for hide/show advanced setting") ──
        //
        // The Clicker and Settings tabs' Advanced cards appeared and vanished in one frame. The curtain now plays the
        // change from its two whole pictures, as for a tab switch, so no frame can be half-drawn: opening, the section
        // unrolls down from under its header and pushes what lies below it down as it grows; closing, it rolls back up
        // into the header and what lies below rises after it. The page moving is played too, never shown as a jump:
        // closing usually makes the page shorter than where it was scrolled to (you scroll down to the cards to close
        // them) and it scrolls back at once — the header settles down into its new place; opening scrolls the page
        // just far enough to bring the cards into view when they would open out of sight below it — the header rises
        // while the cards come out under it. A section with nothing below it (the Clicker tab's) has only the page's
        // background under it, and fades as it unrolls.
        private Rectangle _foldBox;     // the page's own area, in the pictures' pixels: outside it, the finished picture
        private int _foldAnchor;        // the bottom of the section's header in the OLD picture
        private int _foldShift;         // how far that line moved in the new picture: down when closing scrolled the page
                                        // back, up (negative) when opening scrolled the cards into view
        private int _foldExtent;        // the section's height: how far what lies below it moves
        private bool _foldOpening, _foldPush;
        private int _back;              // the page's background (COLORREF): what no picture holds, what the old page dims toward

        /// <summary>How many folds have played (tests).</summary>
        internal static int FoldsPlayed;

        /// <summary>
        /// The section under the picture has opened or closed (see the note above). <paramref name="box"/>: the page's
        /// own area, in <paramref name="area"/>'s client pixels. <paramref name="anchorY"/>: the bottom of the section's
        /// header there BEFORE the change; <paramref name="shift"/>: how far it has moved since — down (positive) when
        /// closing made the page scroll back, up (negative) when opening scrolled the cards into view, 0 otherwise.
        /// <paramref name="extent"/>: the section's height. <paramref name="push"/>: what lies below the section moves
        /// with it (false: only background below it). <paramref name="background"/>: the page's colour. False — nothing
        /// started — when it can't; the caller cross-fades or lifts the picture.
        /// </summary>
        public bool Unfold(Control area, Form owner, Rectangle box, int anchorY, int shift, int extent,
                           bool opening, bool push, Color background, double durationMs)
        {
            lock (_gate)
            {
                if (!_up || _old == null || extent <= 0 || (opening ? shift > 0 : shift < 0)) { return false; }
                box = Rectangle.Intersect(box, new Rectangle(0, 0, _old.Width, _old.Height));
                // Where the header ends, before and after: some of the section must come out (or go in) inside the page.
                int before = anchorY, after = anchorY + shift;
                if (box.Width <= 0 || box.Height <= 0 || Math.Min(before, after) < box.Top || Math.Min(before, after) >= box.Bottom) { return false; }
                _foldBox = box;
                _foldAnchor = anchorY;
                _foldShift = shift;
                _foldExtent = extent;
                _foldOpening = opening;
                _foldPush = push;
                _back = background.R | (background.G << 8) | (background.B << 16);
            }
            if (!Play(area, owner, 0, durationMs, null, DrawFold, "fold")) { return false; }
            FoldsPlayed++;
            return true;
        }

        private bool Play(Control area, Form owner, int direction, double durationMs, Control[] pinned, Action<double> draw, string kind)
        {
            if (!_up || _old == null || area == null || owner == null || !area.IsHandleCreated
                || Handle == IntPtr.Zero || !Motion.Enabled || owner.Opacity < 0.999)
            {
                return false;
            }
            Rectangle r = area.RectangleToScreen(area.ClientRectangle);
            if (r != _rect || r.Width != _old.Width || r.Height != _old.Height) { return false; }
            double minGap = MinFrameGap(owner);
            int distance = Math.Max(6, (int)Math.Round(TransitionDistance96 * owner.DeviceDpi / 96.0));

            // The finished page, off the window's surface (the picture covers it only on the screen) — copied before the
            // gate is taken, into a picture of its own: the old page's frames go on meanwhile, not held up by the copy.
            GdiDib fresh = null;
            IntPtr areaDc = IntPtr.Zero;
            try
            {
                areaDc = GetDC(area.Handle);
                if (areaDc == IntPtr.Zero) { return false; }
                fresh = new GdiDib(r.Width, r.Height);
                if (!fresh.CopyFrom(areaDc, 0, 0)) { fresh.Dispose(); return false; }
            }
            catch
            {
                fresh?.Dispose();
                return false;
            }
            finally
            {
                if (areaDc != IntPtr.Zero) { ReleaseDC(area.Handle, areaDc); }
            }

            lock (_gate)
            {
                // Taken down meanwhile (nothing in between runs on this thread, but a picture's life is the gate's to say).
                if (!_up || _old == null)
                {
                    fresh.Dispose();
                    return false;
                }
                _new?.Dispose();
                _new = fresh;
                try { EnsureFrame(r.Width, r.Height); }
                catch { return false; }

                Pin(pinned, r);
                _dir = Math.Sign(direction);
                _distance = distance;
                Job leaving = _job;
                var job = new Job
                {
                    Kind = kind,
                    Draw = draw ?? DrawTransition,
                    DurationMs = Math.Max(60, durationMs),
                    MinGapMs = minGap,
                    Hwnd = Handle,
                    At = _rect.Location,
                    Gen = ++_gen,
                    CoveredAtMs = leaving?.CoveredAtMs ?? NowMs,
                    ArrivedAtMs = NowMs
                };
                // The old page already on its way out (BeginLeave) carries on underneath the new one, on its own clock.
                if (leaving != null && leaving.Leave && draw == null)
                {
                    job.Leave = true;
                    job.LeaveDir = leaving.LeaveDir;
                    job.LeaveDistance = leaving.LeaveDistance;
                    job.LeaveStartMs = leaving.LeaveStartMs;
                    job.LeaveFrames = leaving.LeaveFrames;
                    // Round 64: a wait's frames come at their own slower pace — no gap of the motion's, so not counted across.
                    job.LastFrameMs = leaving.WaitFrames > 0 ? -1 : leaving.LastFrameMs;
                    job.WorstGapMs = leaving.WorstGapMs;
                    // Round 64: the wait's ring goes on under the new page, fading out with the old picture.
                    job.Ring = leaving.Ring;
                    job.RingR = leaving.RingR;
                    job.RingG = leaving.RingG;
                    job.RingB = leaving.RingB;
                    job.RingSize = leaving.RingSize;
                    job.RingRadius = leaving.RingRadius;
                    job.RingThickness = leaving.RingThickness;
                    job.RingDisc = leaving.RingDisc;
                    job.WaitFrames = leaving.WaitFrames;
                    job.RingFrames = leaving.RingFrames;
                }
                _job = job;
                _up = false;            // the switch itself is over: what is left is the motion
            }
            // A frame thread that never finished must not leave the picture up for good.
            StartSafety(durationMs + 1500);
            WakeFrames();
            return true;
        }

        // ── The frame thread ──────────────────────────────────────────────────────────────────────────────

        private void WakeFrames()
        {
            if (_thread == null)
            {
                _thread = new Thread(RunFrames) { IsBackground = true, Name = "Tempo switch frames", Priority = ThreadPriority.AboveNormal };
                _thread.Start();
            }
            _wake.Set();
        }

        /// <summary>
        /// One frame per refresh of the screen, for as long as a change plays: paced by DWM (FramePacer), never two inside
        /// one refresh of the screen the window is on (a 180 Hz screen beside a 320 Hz one gets 180), never on Windows'
        /// coarse timer.
        /// </summary>
        private void RunFrames()
        {
            double lastFrame = -1;
            while (!_exit)
            {
                Job job = Volatile.Read(ref _job);
                if (job == null) { _wake.WaitOne(); continue; }
                // The old page has finished leaving and the new one is not ready yet. It used to stand still until it was; round
                // 64: it goes on dimming, and a ring turns once the page is late (see the note at WaitDim) — at a calmer pace.
                bool waiting = IsWaiting(job, NowMs);
                FramePacer.WaitFrame(20);
                double now = NowMs;
                // A wait past 5 s (the window's thread stuck on something long): 20 frames a second keep the ring turning for less.
                double gap = !waiting ? job.MinGapMs
                           : now - job.LeaveStartMs > 5000 ? Math.Max(job.MinGapMs, 50.0)
                           : Math.Max(job.MinGapMs, WaitFrameGapMs);
                if (lastFrame >= 0 && now - lastFrame < gap) { continue; }
                bool finished = false;
                int gen;
                lock (_gate)
                {
                    if (!ReferenceEquals(_job, job)) { continue; }
                    gen = job.Gen;
                    try { finished = Step(job, now); }
                    catch (Exception ex)
                    {
                        // A frame that fails ends its change: the page under the picture is finished already.
                        finished = true;
                        Utils.Logger.Swallow("SwitchCurtain.frame", ex);
                    }
                    if (finished) { _job = null; }
                }
                lastFrame = now;
                if (finished) { PostMessage(job.Hwnd, WM_LIFT, (IntPtr)gen, IntPtr.Zero); }
            }
        }

        /// <summary>Round 64: the old page has left and the new one is still not there — <paramref name="j"/> only waits for it.</summary>
        private static bool IsWaiting(Job j, double now) => j.Draw == null && j.Leave && j.LeaveStartMs >= 0 && now - j.LeaveStartMs > LeaveMs + 25;

        /// <summary>One frame of <paramref name="j"/> at <paramref name="now"/>, handed to the window. True at its last.</summary>
        private bool Step(Job j, double now)
        {
            if (_old == null || _frame == null) { return true; }
            _drawNowMs = now;
            _drawJob = j;
            if (j.Leave && j.LeaveStartMs < 0) { j.LeaveStartMs = now; }
            bool done = false;
            bool waiting = IsWaiting(j, now);
            if (j.Draw == null)
            {
                DrawLeaving(j, now);
                if (waiting)
                {
                    if (j.WaitFrames == 0) { Interlocked.Increment(ref Waits); }
                    j.WaitFrames++;
                }
                else { j.LeaveFrames++; }
            }
            else
            {
                double t;
                if (j.StartMs < 0) { j.StartMs = now; t = 0; }
                else { t = (now - j.StartMs) / j.DurationMs; }
                if (t >= 1.0) { t = 1.0; done = true; }
                j.Draw(t);
                j.Frames++;
            }
            // A wait's frames come at their own calmer pace: not a gap in the motion.
            if (j.LastFrameMs >= 0 && !waiting) { j.WorstGapMs = Math.Max(j.WorstGapMs, now - j.LastFrameMs); }
            j.LastFrameMs = now;
            // With the window's place and size, though neither changes: without them Windows takes the frame and never
            // shows it (see the note on round 59 above).
            if (!_frame.Push(j.Hwnd, j.At, 255, false)) { Interlocked.Increment(ref FramesRefused); }
            _frameShown = true;
            Interlocked.Increment(ref FramesDrawn);
            if (done && j.Kind == "switch")
            {
                LastFirstFrameMs = j.LeaveStartMs >= 0 ? j.LeaveStartMs - j.CoveredAtMs : (j.StartMs - j.CoveredAtMs);
                LastArrivedMs = j.ArrivedAtMs - j.CoveredAtMs;
                LastWorstGapMs = j.WorstGapMs;
                LastLeaveFrames = j.LeaveFrames;
                LastFrames = j.Frames;
                LastWaitFrames = j.WaitFrames;
                LastRingFrames = j.RingFrames;
                LastSwitch = (j.Leave
                                 ? "moving " + LastFirstFrameMs.ToString("0") + " ms after the click (the old page leaving, " + j.LeaveFrames + " frame(s)); "
                                 : "")
                             + "new page ready after " + LastArrivedMs.ToString("0") + " ms"
                             // Round 64: a late page — the old one kept dimming meanwhile, and the ring turned if it was late enough.
                             + (j.WaitFrames > 0 ? " (late: the old page kept fading for " + j.WaitFrames + " frame(s)"
                                                   + (j.RingFrames > 0 ? ", the ring turned in " + j.RingFrames : "") + ")" : "")
                             + ", in over " + j.Frames + " frame(s) in "
                             + (now - j.StartMs).ToString("0") + " ms · longest gap " + j.WorstGapMs.ToString("0.0") + " ms";
            }
            return done;
        }

        /// <summary>The last switch's wait for a late page (tests): its frames, and those with the ring.</summary>
        internal static int LastWaitFrames, LastRingFrames;

        /// <summary>The old page on its way out at <paramref name="now"/>: a few pixels away from where the new one comes in, dimmed toward
        /// the page's background — and, past its leaving while the new page is late, dimmed further, with the ring (round 64).</summary>
        private void DrawLeaving(Job j, double now)
        {
            int w = _frame.Width, h = _frame.Height;
            IntPtr f = _frame.Dc;
            double since = j.LeaveStartMs < 0 ? 0 : now - j.LeaveStartMs;
            double p = j.LeaveStartMs < 0 ? 0 : Motion.EaseOutCubic(since / LeaveMs);
            int shift = (int)Math.Round(-j.LeaveDir * j.LeaveDistance * p);
            if (shift == 0)
            {
                GdiDib.BitBlt(f, 0, 0, w, h, _old.Dc, 0, 0, GdiDib.SRCCOPY);
            }
            else if (shift < 0)
            {
                // Up: its top rows go, and the page's background shows under its bottom edge.
                GdiDib.BitBlt(f, 0, 0, w, h + shift, _old.Dc, 0, -shift, GdiDib.SRCCOPY);
                FillBackground(f, 0, h + shift, w, -shift);
            }
            else
            {
                GdiDib.BitBlt(f, 0, shift, w, h - shift, _old.Dc, 0, 0, GdiDib.SRCCOPY);
                FillBackground(f, 0, 0, w, shift);
            }
            // Round 64: past the leaving, still no new page — on toward the background, gently (ease in and out).
            double waited = since - LeaveMs;
            double dimShare = LeaveDim * p;
            if (waited > 0) { dimShare += (WaitDim - LeaveDim) * Motion.EaseInOutCubic(waited / WaitDimMs); }
            byte dim = (byte)Math.Round(255 * Math.Max(0.0, Math.Min(1.0, dimShare)));
            if (dim > 0 && _backDib != null)
            {
                var blend = new GdiDib.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = dim, AlphaFormat = 0 };
                GdiDib.AlphaBlend(f, 0, 0, w, h, _backDib.Dc, 0, 0, 1, 1, blend);
            }
            if (j.Ring && waited > RingDelayMs)
            {
                if (j.RingFrames == 0) { Interlocked.Increment(ref RingsShown); }
                DrawRing(j, now, Math.Min(1.0, (waited - RingDelayMs) / RingFadeMs));
                j.RingFrames++;
            }
        }

        /// <summary>
        /// Round 64: the ring for a late page, in the middle of the frame at <paramref name="fade"/> (0..1) — a short arc with a fading
        /// tail on a faint track, one turn every RingTurnMs. Drawn pixel by pixel into a small picture of its own, on this thread: not
        /// with GDI+, whose lock is the whole process's (the window's thread may be painting with it), and the blend is plain GDI.
        /// </summary>
        private void DrawRing(Job j, double now, double fade)
        {
            int size = j.RingSize;
            if (size <= 0 || fade <= 0 || _frame == null || size >= Math.Min(_frame.Width, _frame.Height)) { return; }
            if (_ringDib == null || _ringDib.Width != size)
            {
                _ringDib?.Dispose();
                _ringDib = new GdiDib(size, size);
                _ringPixels = new int[size * size];
            }
            GdiFlush();   // the last frame's blend out of this picture is done before its pixels change
            double c = size / 2.0, radius = j.RingRadius, half = j.RingThickness / 2.0, disc = j.RingDisc;
            const double Turn = 2 * Math.PI, Arc = 2 * Math.PI * 0.7, DiscAlpha = 0.92;
            double head = (now % RingTurnMs) / RingTurnMs * Turn;
            // The disc is the page's background (what the old page dims toward): the ring reads over text and pictures alike.
            int backR = _back & 0xFF, backG = (_back >> 8) & 0xFF, backB = (_back >> 16) & 0xFF;
            int i = 0;
            for (int y = 0; y < size; y++)
            {
                double dy = y + 0.5 - c;
                for (int x = 0; x < size; x++, i++)
                {
                    double dx = x + 0.5 - c;
                    double r = Math.Sqrt(dx * dx + dy * dy);
                    // The disc, its edge soft over a few pixels.
                    double d = Math.Max(0.0, Math.Min(1.0, (disc - r) / 3.0)) * DiscAlpha;
                    double cover = half + 0.5 - Math.Abs(r - radius);   // the ring's edges, antialiased
                    double a = 0;
                    if (cover > 0)
                    {
                        if (cover > 1) { cover = 1; }
                        // How far behind the head this pixel is, going round (screen y is down: the angle grows clockwise).
                        double behind = (head - Math.Atan2(dy, dx)) % Turn;
                        if (behind < 0) { behind += Turn; }
                        a = behind < Arc ? 1.0 - behind / Arc : 0.0;
                        a = (0.18 + 0.82 * a) * cover;
                    }
                    if (a <= 0 && d <= 0) { _ringPixels[i] = 0; continue; }
                    // The ring over the disc, premultiplied: colour = ring·a + disc·d·(1 − a), alpha = a + d·(1 − a).
                    double under = d * (1.0 - a);
                    double alpha = a + under;
                    int pr = (int)(j.RingR * a + backR * under + 0.5), pg = (int)(j.RingG * a + backG * under + 0.5), pb = (int)(j.RingB * a + backB * under + 0.5);
                    _ringPixels[i] = ((int)(alpha * 255 + 0.5) << 24) | (pr << 16) | (pg << 8) | pb;
                }
            }
            Marshal.Copy(_ringPixels, 0, _ringDib.Bits, _ringPixels.Length);
            var blend = new GdiDib.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = (byte)Math.Round(255 * Math.Min(1.0, fade)), AlphaFormat = 1 };
            GdiDib.AlphaBlend(_frame.Dc, (_frame.Width - size) / 2, (_frame.Height - size) / 2, size, size, _ringDib.Dc, 0, 0, size, size, blend);
        }

        /// <summary>One frame of the transition: the old page, and the new one over it, shifted and faded by <paramref name="t"/>.</summary>
        private void DrawTransition(double t)
        {
            if (_old == null || _new == null || _frame == null) { return; }
            int w = _frame.Width, h = _frame.Height;
            double move = Motion.EaseOutCubic(t);
            // The fade leads the move, so the page is all there before it has quite settled. A cross-fade in place has no
            // move to lead: it is spread over its whole time (ease in and out). Front-loaded, 80% of a theme's change was over
            // by the first tick, and a late tick showed the rest as one step.
            double fade = _dir == 0 ? Motion.EaseInOutCubic(t) : Motion.EaseOutCubic(Math.Min(1.0, t / 0.7));
            int dy = (int)Math.Round(_dir * _distance * (1.0 - move));
            byte alpha = (byte)Math.Round(255 * fade);

            if (alpha >= 255 && dy == 0)
            {
                GdiDib.BitBlt(_frame.Dc, 0, 0, w, h, _new.Dc, 0, 0, GdiDib.SRCCOPY);
            }
            else
            {
                // The old page: still, or still on its way out (BeginLeave).
                Job j = _drawJob;
                if (j != null && j.Leave) { DrawLeaving(j, _drawNowMs); }
                else { GdiDib.BitBlt(_frame.Dc, 0, 0, w, h, _old.Dc, 0, 0, GdiDib.SRCCOPY); }
                int rows = h - Math.Abs(dy);
                if (alpha > 0 && rows > 0)
                {
                    var blend = new GdiDib.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = alpha, AlphaFormat = 0 };
                    if (dy >= 0) { GdiDib.AlphaBlend(_frame.Dc, 0, dy, w, rows, _new.Dc, 0, 0, w, rows, blend); }
                    else { GdiDib.AlphaBlend(_frame.Dc, 0, 0, w, rows, _new.Dc, 0, -dy, w, rows, blend); }
                }
                // What lies over the page without belonging to it, still and whole, in its own shape.
                foreach (Pinned p in _pinned)
                {
                    if (p.Shape != IntPtr.Zero) { SelectClipRgn(_frame.Dc, p.Shape); }
                    GdiDib.BitBlt(_frame.Dc, p.Box.X, p.Box.Y, p.Box.Width, p.Box.Height, _new.Dc, p.Box.X, p.Box.Y, GdiDib.SRCCOPY);
                    if (p.Shape != IntPtr.Zero) { SelectClipRgn(_frame.Dc, IntPtr.Zero); }
                }
            }
        }

        /// <summary>
        /// One frame of a fold (see Unfold): the section out by EaseOutCubic(<paramref name="t"/>) of its height — or still
        /// in by that much, closing — with what lies below it right under it, and the page above it moving to its new place
        /// by the same share.
        /// </summary>
        private void DrawFold(double t)
        {
            if (_old == null || _new == null || _frame == null) { return; }
            int w = _frame.Width, h = _frame.Height;
            IntPtr f = _frame.Dc;
            // The finished picture whole: everything outside the page, all of the last frame.
            GdiDib.BitBlt(f, 0, 0, w, h, _new.Dc, 0, 0, GdiDib.SRCCOPY);
            if (t < 1.0)
            {
                Rectangle box = _foldBox;
                double e = Motion.EaseOutCubic(t);
                // A section with only background under it fades as it moves, the fade a little ahead of the motion.
                double fade = Motion.EaseOutCubic(Math.Min(1.0, t / 0.6));
                int a0 = _foldAnchor, a1 = a0 + _foldShift;   // the header's bottom before and after
                if (_foldOpening)
                {
                    // As much of the section as the finished page has room to show under its header.
                    int span = Math.Max(0, Math.Min(_foldExtent, box.Bottom - a1));
                    int d = (int)Math.Round(span * e);
                    int up = (int)Math.Round(-_foldShift * e);     // how far the page has risen so far
                    int a = a0 - up;                                // the header's bottom in this frame
                    if (_foldShift != 0)
                    {
                        // Above the line: the page on its way up — the rows the finished picture has scrolled past from the
                        // old one, the rest (the header, whose button already says what a click does now) from the new.
                        int fromOld = a - a1;
                        if (fromOld > 0) { PageRows(f, _old, box.Top, box.Top + up, fromOld); }
                        PageRows(f, _new, box.Top + fromOld, box.Top, a1 - box.Top);
                    }
                    // Below what has come out: the page as it was under the header, pushed down (with nothing below the
                    // section, only its background).
                    PageRows(f, _old, a + d, a0, box.Bottom - (a + d));
                    // The section, top first.
                    Section(f, _new, a, a1, d, fade);
                }
                else
                {
                    // As much of the section as the page had room to show under its header.
                    int span = Math.Max(0, Math.Min(_foldExtent, box.Bottom - a0));
                    int d = (int)Math.Round(span * (1.0 - e));
                    int o = (int)Math.Round(_foldShift * (1.0 - e));   // how far the page still has to settle
                    int a = a1 - o;                                     // the header's bottom in this frame
                    // Above the line: the finished page, still that much further up.
                    if (o > 0) { PageRows(f, _new, box.Top, box.Top + o, a - box.Top); }
                    // Below what is left of the section: what follows it in the finished page, right under it — and past the
                    // end of the finished page, which the page has not quite settled down to yet, its background.
                    PageRows(f, _new, a + d, a1, box.Bottom - (a + d));
                    Section(f, _old, a, a0, d, 1.0 - fade);
                }
            }
        }

        /// <summary>The <paramref name="rows"/> of the section that are out, from <paramref name="src"/>'s rows at <paramref name="srcY"/>, at <paramref name="y"/>.</summary>
        private void Section(IntPtr f, GdiDib src, int y, int srcY, int rows, double fade)
        {
            if (rows <= 0) { return; }
            // Content right below it, moving with it: whole, as a page's content is.
            if (_foldPush) { PageRows(f, src, y, srcY, rows); return; }
            PageRows(f, src, y, srcY, rows, (byte)Math.Round(255 * Math.Max(0.0, Math.Min(1.0, fade))), true);
        }

        /// <summary>
        /// <paramref name="rows"/> rows of <paramref name="src"/>'s page from its row <paramref name="srcY"/>, at <paramref name="dstY"/> —
        /// inside the page only, at <paramref name="alpha"/> over the page's background when <paramref name="overBackground"/>.
        /// Rows the picture does not hold (outside the page: past the end of a page that has not finished moving) are the background.
        /// </summary>
        private void PageRows(IntPtr f, GdiDib src, int dstY, int srcY, int rows, byte alpha = 255, bool overBackground = false)
        {
            Rectangle box = _foldBox;
            int top = Math.Max(dstY, box.Top), bottom = Math.Min(dstY + rows, box.Bottom);
            if (bottom <= top) { return; }
            int s0 = srcY + (top - dstY);   // the source row for 'top'
            int heldTop = Math.Max(top, top + (box.Top - s0)), heldBottom = Math.Min(bottom, top + (box.Bottom - s0));
            if (overBackground) { FillBackground(f, box.X, top, box.Width, bottom - top); }
            else
            {
                if (heldTop > top) { FillBackground(f, box.X, top, box.Width, Math.Min(heldTop, bottom) - top); }
                if (heldBottom < bottom) { int from = Math.Max(heldBottom, top); FillBackground(f, box.X, from, box.Width, bottom - from); }
            }
            if (heldBottom <= heldTop || alpha == 0) { return; }
            int sy = s0 + (heldTop - top), n = heldBottom - heldTop;
            if (alpha >= 255) { GdiDib.BitBlt(f, box.X, heldTop, box.Width, n, src.Dc, box.X, sy, GdiDib.SRCCOPY); }
            else
            {
                var blend = new GdiDib.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = alpha, AlphaFormat = 0 };
                GdiDib.AlphaBlend(f, box.X, heldTop, box.Width, n, src.Dc, box.X, sy, box.Width, n, blend);
            }
        }

        private void FillBackground(IntPtr dc, int x, int y, int w, int h)
        {
            if (w <= 0 || h <= 0) { return; }
            IntPtr brush = CreateSolidBrush(_back);
            if (brush == IntPtr.Zero) { return; }
            try
            {
                var r = new RECT { left = x, top = y, right = x + w, bottom = y + h };
                FillRect(dc, ref r, brush);
            }
            finally { DeleteObject(brush); }
        }

        /// <summary>The page's background, for what no picture holds and what the old page dims toward. Under _gate.</summary>
        private void SetBack(Color background)
        {
            _back = background.R | (background.G << 8) | (background.B << 16);
            if (_backDib == null) { _backDib = new GdiDib(1, 1); }
            _backDib.Fill(background);
        }

        /// <summary>The frame the changes are drawn into, at the pictures' size. Under _gate.</summary>
        private void EnsureFrame(int width, int height)
        {
            if (_frame == null || _frame.Width != width || _frame.Height != height)
            {
                _frame?.Dispose();
                _frame = new GdiDib(width, height);
                _frameShown = false;
            }
        }

        /// <summary>
        /// The shortest time between two frames on the screen <paramref name="owner"/> is on: three quarters of its refresh.
        /// Frames are paced by DWM, which composes at the fastest screen's rate — 320 Hz on a PC whose other screen, the one
        /// Tempo is on, shows 180: a frame drawn between two of that screen's refreshes is never seen.
        /// </summary>
        private static double MinFrameGap(Form owner)
        {
            try
            {
                int hz = Utils.EnvironmentInfo.GetRefreshHz(Screen.FromHandle(owner.Handle).DeviceName);
                return hz >= 24 ? 0.75 * 1000.0 / hz : 0;
            }
            catch { return 0; }
        }

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int left, top, right, bottom; }
        [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(int color);
        [DllImport("user32.dll")] private static extern int FillRect(IntPtr hdc, ref RECT rect, IntPtr brush);

        // ── Held still through the transition (see Transition's pinned) ───────────────────────────────────
        private struct Pinned
        {
            public Rectangle Box;   // in the pictures' pixels
            public IntPtr Shape;    // its window region there (rounded corners), or zero for the whole box
        }
        private readonly System.Collections.Generic.List<Pinned> _pinned = new System.Collections.Generic.List<Pinned>();

        /// <summary>Where each of <paramref name="controls"/> lies in the pictures of <paramref name="screen"/>, and its shape. Under _gate.</summary>
        private void Pin(Control[] controls, Rectangle screen)
        {
            FreePinned();
            if (controls == null) { return; }
            var whole = new Rectangle(0, 0, screen.Width, screen.Height);
            foreach (Control c in controls)
            {
                try
                {
                    if (c == null || c.IsDisposed || !c.IsHandleCreated || !c.Visible || c.Parent == null) { continue; }
                    // The window's own rectangle: a window region is measured from its corner, not its client area's.
                    Rectangle s = c.Parent.RectangleToScreen(c.Bounds);
                    var box = new Rectangle(s.X - screen.X, s.Y - screen.Y, s.Width, s.Height);
                    Rectangle seen = Rectangle.Intersect(box, whole);
                    if (seen.Width <= 0 || seen.Height <= 0) { continue; }
                    IntPtr shape = IntPtr.Zero;
                    if (c.Region != null)
                    {
                        using (Graphics g = c.CreateGraphics()) { shape = c.Region.GetHrgn(g); }
                        if (shape != IntPtr.Zero) { OffsetRgn(shape, box.X, box.Y); }
                    }
                    _pinned.Add(new Pinned { Box = seen, Shape = shape });
                }
                catch { }
            }
        }

        private void FreePinned()
        {
            foreach (Pinned p in _pinned)
            {
                if (p.Shape != IntPtr.Zero) { DeleteObject(p.Shape); }
            }
            _pinned.Clear();
        }

        /// <summary>Lets every picture go. Under _gate.</summary>
        private void FreePictures()
        {
            _old?.Dispose(); _old = null;
            _new?.Dispose(); _new = null;
            _frame?.Dispose(); _frame = null;
            _frameShown = false;
            _drawJob = null;
            FreePinned();
        }

        // ── Holding a page still while it scrolls (BackdropTabPage) ───────────────────────────────────────
        //
        // The same picture for a moment far shorter than a tab switch: over a page for one scroll step, while the step
        // slides the page and paints what it uncovered, and gone straight after. The screen then shows the page before
        // the step or after it — never the instant between, when the uncovered strip still holds the pixels slid out of
        // it (the smear). Called up to once a frame while a scroll goes on, so it keeps its picture's memory from one
        // step to the next and has no safety timer of its own: HoldEnd is always called by the step that held it.
        private GdiDib _hold;

        /// <summary>Puts up what <paramref name="area"/> shows now, over it, for one step. False when it can't.</summary>
        public bool HoldStart(Control area, Form owner)
        {
            if (_up || IsAnimating || area == null || owner == null || !area.IsHandleCreated || !owner.IsHandleCreated
                || !owner.Visible || owner.WindowState == FormWindowState.Minimized || owner.Opacity < 0.999)
            {
                return false;
            }
            Rectangle r = area.RectangleToScreen(area.ClientRectangle);
            if (r.Width <= 0 || r.Height <= 0) { return false; }
            if (Handle == IntPtr.Zero)
            {
                var cp = new CreateParams
                {
                    Caption = string.Empty,
                    Style = WS_POPUP,
                    ExStyle = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
                    Parent = owner.Handle,
                    X = r.X, Y = r.Y, Width = r.Width, Height = r.Height
                };
                CreateHandle(cp);
                try { int on = 1; DwmSetWindowAttribute(Handle, DWMWA_TRANSITIONS_FORCEDISABLED, ref on, sizeof(int)); } catch { }
            }
            IntPtr areaDc = IntPtr.Zero;
            try
            {
                if (_hold == null || _hold.Width != r.Width || _hold.Height != r.Height)
                {
                    _hold?.Dispose();
                    _hold = new GdiDib(r.Width, r.Height);
                }
                areaDc = GetDC(area.Handle);
                if (areaDc == IntPtr.Zero || !_hold.CopyFrom(areaDc, 0, 0) || !_hold.Push(Handle, r.Location, 255, false)) { return false; }
                SetWindowPos(Handle, PlaceAbove(owner.Handle), r.X, r.Y, r.Width, r.Height,
                             SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOOWNERZORDER);
                _holding = true;
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (areaDc != IntPtr.Zero) { ReleaseDC(area.Handle, areaDc); }
            }
        }

        private bool _holding;

        /// <summary>Takes the step's picture down: what is under it is finished.</summary>
        public void HoldEnd()
        {
            if (!_holding) { return; }
            _holding = false;
            try
            {
                GdiFlush();   // every drawing of the step on the window's surface, before its picture goes
                if (Handle != IntPtr.Zero && IsWindowVisible(Handle))
                {
                    SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
                                 SWP_NOACTIVATE | SWP_HIDEWINDOW | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOOWNERZORDER);
                }
            }
            catch { }
        }

        /// <summary>Lets the step picture's memory go (the scroll has been over a while).</summary>
        public void ReleaseHold()
        {
            HoldEnd();
            _hold?.Dispose();
            _hold = null;
        }

        [DllImport("gdi32.dll")] private static extern bool GdiFlush();

        /// <summary>
        /// What to put the picture after so it sits DIRECTLY above <paramref name="owner"/>: not on top of
        /// everything, where it would cover another program's window (or a dialog of Tempo's) lying over the tabs.
        /// </summary>
        private IntPtr PlaceAbove(IntPtr owner)
        {
            IntPtr above = GetWindow(owner, GW_HWNDPREV);
            if (above == Handle) { above = GetWindow(above, GW_HWNDPREV); }   // our own, hidden, from last time
            if (IsTopmost(owner))
            {
                // Tempo kept on top: among the always-on-top windows, directly above it.
                return above == IntPtr.Zero ? HWND_TOPMOST : above;
            }
            // An ordinary window, and never always-on-top itself — it may be left so from a time Tempo was
            // kept on top. Nothing ordinary above Tempo: the top of the ordinary windows is directly above it.
            if (above == IntPtr.Zero || IsTopmost(above)) { return HWND_NOTOPMOST; }
            return above;
        }

        private static bool IsTopmost(IntPtr hwnd) => (GetWindowLong(hwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;

        /// <summary>
        /// Takes the picture away. Safe to call at any time, as often as wanted.
        ///
        /// Decided by what is ON SCREEN, not by <see cref="_up"/> alone. The picture is a window of its own and
        /// does not follow Tempo's: one left showing while the flag said "down" could never be taken away again,
        /// and stayed behind as a stale copy of an old page — cut along its edges, with the real page offset
        /// beside it once the window had moved or resized (a friend's screenshots, 1.0.325).
        /// </summary>
        public void Lift()
        {
            _up = false;
            _safety?.Stop();
            // A change in progress ends here too (the window moved, resized or hid under it): the page under it is
            // already the finished one. Under _gate, so the frame thread has finished the frame it was drawing and draws
            // no other.
            lock (_gate)
            {
                _job = null;
                _gen++;
            }
            try
            {
                if (Handle != IntPtr.Zero && IsWindowVisible(Handle))
                {
                    if (!SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0,
                                      SWP_NOACTIVATE | SWP_HIDEWINDOW | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOOWNERZORDER))
                    {
                        ShowWindow(Handle, SW_HIDE);
                    }
                }
            }
            catch { }
            lock (_gate) { FreePictures(); }
        }

        /// <summary>
        /// A switch paints and takes the picture down in 20–100 ms (a first visit before the warm-up, up to about
        /// 1.4 s). Past that, something went wrong — take it down whatever the switch is doing.
        /// </summary>
        private System.Windows.Forms.Timer _safety;

        private void StartSafety(double ms)
        {
            if (_safety == null)
            {
                _safety = new System.Windows.Forms.Timer();
                _safety.Tick += (s, e) => Lift();
            }
            _safety.Stop();
            _safety.Interval = (int)Math.Max(500, Math.Min(10000, ms));
            _safety.Start();
        }

        protected override void WndProc(ref Message m)
        {
            // A change played to its end on the frame thread: the picture comes down — unless something newer has it now
            // (another switch put it up again, or a scroll step holds it).
            if (m.Msg == WM_LIFT)
            {
                if ((int)(long)m.WParam == _gen && Volatile.Read(ref _job) == null && !_up && !_holding) { Lift(); }
                return;
            }
            // Owned by Tempo's window, the picture is hidden WITH it when Tempo is minimised — and Windows shows
            // owned pop-ups it hid that way again on restore (SW_PARENTOPENING). A picture up at that moment came
            // back on restore: a frozen copy of the old page, floating where the window used to be. Shown only
            // by Cover().
            if (m.Msg == WM_SHOWWINDOW && m.WParam != IntPtr.Zero && (int)(long)m.LParam == SW_PARENTOPENING && !_up && !_holding)
            {
                return;
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            ReleaseHold();
            Lift();
            _exit = true;
            try { _wake.Set(); } catch { }
            try { _safety?.Dispose(); } catch { }
            _safety = null;
            lock (_gate)
            {
                _backDib?.Dispose();
                _backDib = null;
                _ringDib?.Dispose();
                _ringDib = null;
            }
            try { if (Handle != IntPtr.Zero) { DestroyHandle(); } } catch { }
        }

        // ── Win32 ──────────────────────────────────────────────────────────────────────────────────────
        private const int WS_POPUP = unchecked((int)0x80000000);
        private const int WS_EX_LAYERED = 0x00080000, WS_EX_TRANSPARENT = 0x00000020,
                          WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOOLWINDOW = 0x00000080;
        private const uint GW_HWNDPREV = 3;
        private const int GWL_EXSTYLE = -20, WS_EX_TOPMOST = 0x00000008;
        private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        private const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010,
                           SWP_SHOWWINDOW = 0x0040, SWP_HIDEWINDOW = 0x0080, SWP_NOOWNERZORDER = 0x0200;
        /// <summary>Posted by the frame thread to the picture's own window: a change has played to its end (wParam: which).</summary>
        private const int WM_LIFT = 0x8000 + 0x59;   // WM_APP + 0x59

        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr ho);
        [DllImport("gdi32.dll")] private static extern int SelectClipRgn(IntPtr hdc, IntPtr hrgn);
        [DllImport("gdi32.dll")] private static extern int OffsetRgn(IntPtr hrgn, int x, int y);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
        [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        private const int SW_HIDE = 0;
        private const int WM_SHOWWINDOW = 0x0018, SW_PARENTOPENING = 3;
    }
}

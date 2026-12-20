using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using AutoClicker.Utils;

namespace AutoClicker.UI
{
    /// <summary>
    /// Notices when the window stops answering and writes it down: for how long, and what had just been
    /// clicked or pressed — so a "Tempo is not responding when I …" report arrives with its answer in the
    /// log instead of needing the person's PC to reproduce it.
    ///
    /// Why it exists: "not responding for some users, the first time they click …" could not be seen on
    /// this machine. The causes found by reading and measuring — the install's copy, the vault's password
    /// hashing, the Roblox client check, ShellExecute's antivirus/SmartScreen wait — were each slow only on
    /// someone else's PC (a slower disk, a CPU without SHA extensions, a cold cache). The next one will be
    /// too; this is how it gets found.
    ///
    /// How: a background thread posts a no-op to the window every half second and waits for it. An answer
    /// that takes longer than <see cref="StallMs"/> is a stall, logged once the window answers. A message
    /// filter notes the last click or key press — its target's caption or name only, never what was typed
    /// (a text box is named, not read: it may be the master password). It costs one posted message per
    /// half second and a compare per message.
    ///
    /// Round 62 (2026-12-08, the user: "redraw and pre redraw cause lag or freeze on depend computers. users claim it"): the
    /// SHORT holds as well — the ones felt as lag, a tenth of a second and up, which never reached the 1.5 s stall line. While
    /// the window is on screen the post goes four times a second; an answer later than <see cref="HitchMs"/> is a hitch, and
    /// what the window was doing at that moment is noted WHILE it is held: the job Tempo said it was on (<see cref="Doing"/>,
    /// <see cref="Mark"/> — making pages ahead, opening a page, bringing the window back…), else the message being handled
    /// (WM_PAINT on the Settings page, a timer…), else what the window itself was in (being sized). Live debug shows them
    /// ("Responsiveness:"), and the long ones go to the log with their cause — the same answer for someone else's PC.
    /// </summary>
    internal static class UiStallWatch
    {
        private const int CheckEveryMs = 500;

        /// <summary>Round 62: the post's pace while the window is on screen, so a short hold is caught at all.</summary>
        private const int CheckEveryShownMs = 250;

        /// <summary>A pause a person notices. Windows calls a window "Not responding" after 5 s.</summary>
        private const int StallMs = 1500;

        /// <summary>Round 62: an answer this late is a hitch — felt as lag, though far short of a stall.</summary>
        internal const int HitchMs = 100;

        /// <summary>A hitch this long goes to the log (with its cause); shorter ones only to Live debug.</summary>
        private const int HitchLogMs = 300;

        /// <summary>While a stall lasts: a line at 5 s (Windows' "Not responding"), at 30 s, then every minute, at most this many.</summary>
        private const int StillStalledFirstMs = 5000, StillStalledStepMs = 250, StillStalledMaxLines = 10;

        private static Thread _thread;
        private static Control _owner;
        private static IntPtr _ownerHandle;
        private static volatile string _lastInput = "";
        private static long _lastInputAtMs;
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        // ONE event for every ping, set by the posted no-op. Each BeginInvoke result's own
        // AsyncWaitHandle would be a new kernel event every half second, left to the finalizer.
        private static readonly AutoResetEvent Answered = new AutoResetEvent(false);
        private static long _answeredAtMs;
        private static readonly Action Ping = () =>
        {
            Interlocked.Exchange(ref _answeredAtMs, Clock.ElapsedMilliseconds);
            Answered.Set();
        };

        // ── Round 62: what the window is doing, for a hold's cause ───────────────────────────────────────────────────────────

        // The job the window's thread said it is on, and since when (Clock ms). Written only on that thread.
        private static volatile string _activity;
        private static long _activityAtMs;
        // The message being handled: the last one Application's loop took (id and window). A message sent by Windows (a resize,
        // a paint inside the move loop) passes by the filter — those holds are named by <see cref="Context"/>.
        private static int _curMsg;
        private static long _curHwnd;
        private static long _curMsgAtMs;

        /// <summary>What the window is in, read off the watching thread (MainForm: "while the window was being moved or sized").</summary>
        internal static Func<string> Context;

        /// <summary>
        /// Says what the window's thread is doing until the returned scope ends — "making pages ahead", "bringing the window
        /// back". Nests (the inner one is named while it lasts). Costs two field writes. Call it on the window's thread only.
        /// </summary>
        internal static ActivityScope Doing(string what)
        {
            var scope = new ActivityScope(_activity, Interlocked.Read(ref _activityAtMs));
            _activity = what;
            Interlocked.Exchange(ref _activityAtMs, Clock.ElapsedMilliseconds);
            return scope;
        }

        /// <summary>The same for a job that spans two events (a page switch: Selecting … SelectedIndexChanged); <see cref="Unmark"/>
        /// ends it. One left behind is not believed after a few seconds.</summary>
        internal static void Mark(string what)
        {
            _activity = what;
            Interlocked.Exchange(ref _activityAtMs, Clock.ElapsedMilliseconds);
        }

        /// <summary>Ends a <see cref="Mark"/>, if it is still the one in force.</summary>
        internal static void Unmark(string what)
        {
            if (ReferenceEquals(_activity, what) || string.Equals(_activity, what, StringComparison.Ordinal)) { _activity = null; }
        }

        internal readonly struct ActivityScope : IDisposable
        {
            private readonly string _prev;
            private readonly long _prevAt;
            internal ActivityScope(string prev, long prevAt) { _prev = prev; _prevAt = prevAt; }
            public void Dispose()
            {
                _activity = _prev;
                Interlocked.Exchange(ref _activityAtMs, _prevAt);
            }
        }

        // ── Round 62: what was seen ───────────────────────────────────────────────────────────────────────────────────────

        private sealed class Hitch
        {
            public DateTime AtLocal;
            public long Ms;
            public string What;
        }

        private static readonly object Gate = new object();
        private static readonly Queue<Hitch> Recent = new Queue<Hitch>();     // the last few, newest last
        private static readonly int[] Latencies = new int[480];               // two minutes of answers on screen (ms)
        private static int _latencyCount, _latencyNext;
        private static int _hitches, _hitches250, _hitches500, _stalls;
        private static Hitch _worst;
        private static int _hitchLines;
        private static readonly Dictionary<string, long> WorstLoggedBy = new Dictionary<string, long>(StringComparer.Ordinal);

        // ── Round 67: the PC's sleep is not a hold ───────────────────────────────────────────────────────────────────────────
        //
        // The user's log, 2026-12-11: "[perf] the window was held 55332 ms (55.3 s) — a timer tick", "… 39420 ms … BeginInvoke",
        // "… 34596 ms", "… 1538 ms", and a "[stall] the window did not respond for 2.0 s" — every one of them written a few
        // milliseconds before "[Power] the PC woke up". A ping posted as the PC went to sleep is answered after it wakes, and the
        // clock this watch reads went on through the sleep; one posted just after the wake waits behind everything the window
        // catches up on then (the time changed, the screens came back). Nobody sat in front of either: the screen was off and
        // Windows locked. Each was counted as a hitch, went to the log, and stood in Live debug's Health for ten minutes as
        // "The window was held 55 s". Now a hold that the PC's sleep or its wake falls in — or that ends as it wakes — is set
        // aside: counted apart, written to Live debug only.

        /// <summary>When the PC last said it is going to sleep, and when it last woke (Clock ms), from the power events; long.MinValue: never.</summary>
        private static long _suspendAtMs = long.MinValue, _resumeAtMs = long.MinValue;
        private static int _sleepHolds;
        private static long _sleepHoldWorstMs;

        /// <summary>
        /// The PC is going to sleep (<paramref name="resume"/> false) or woke up (true). Any thread: MainForm's power handler calls it.
        /// </summary>
        internal static void NotePower(bool resume)
        {
            if (resume) { Interlocked.Exchange(ref _resumeAtMs, Clock.ElapsedMilliseconds); }
            else { Interlocked.Exchange(ref _suspendAtMs, Clock.ElapsedMilliseconds); }
        }

        /// <summary>Holds set aside this session because the PC's sleep or wake fell in them (Live debug).</summary>
        internal static int SleepHoldCount { get { lock (Gate) { return _sleepHolds; } } }

        /// <summary>
        /// Whether the PC's sleep or its wake falls in a hold from <paramref name="began"/> to <paramref name="ended"/>. Going to sleep:
        /// said within the 30 s before the hold began, or during it (on this PC the window stopped up to 8 s BEFORE the notice and
        /// 1.2 s after it). Waking: during the hold, within the 2 s before it (the window catching up on the wake's own messages),
        /// or just after it ended (the wake's notice comes on another thread, 9 to 70 ms after the window answered). A hold that
        /// starts later than that after a wake is a hold like any other: someone may be sitting in front of it by then.
        /// </summary>
        private static bool AroundSleep(long began, long ended)
        {
            long slept = Interlocked.Read(ref _suspendAtMs), woke = Interlocked.Read(ref _resumeAtMs);
            // A sleep that was over — woken from — before this hold began is not this hold's: a quick sleep and a real hold soon
            // after the unlock would otherwise fall in the 30 s.
            bool wokenBefore = woke != long.MinValue && woke > slept && woke < began - 2000;
            bool sleepIn = slept != long.MinValue && slept >= began - 30000 && slept <= ended && !wokenBefore;
            bool wakeIn = woke != long.MinValue && woke >= began - 2000 && woke <= ended + 3000;
            return sleepIn || wakeIn;
        }

        /// <summary>
        /// <see cref="AroundSleep"/>, asked again a little later for a hold of a second or more: the wake's notice comes from another
        /// thread, and on this PC it came 0 to 71 ms AFTER the window answered — the hold was always noticed first. Up to a second
        /// is waited for it (fourteen times the slowest seen). Only the long ones wait (every one the sleep made here was 1.5 s or
        /// more): the watch takes no new readings meanwhile, and the hold is counted that much later (at the time it ended).
        /// </summary>
        private static bool AroundSleepSettled(long began, long ended, long earliest = long.MaxValue)
        {
            if (AroundSleep(began, ended)) { return true; }
            // Round 71: long enough to wait for the wake's notice, counted from the EARLIEST the hold can have begun (the
            // window's last answer): a hold no message names is timed from the ping, which goes out part-way through it, and a
            // 1.2 s hold the wake ended read as under a second and was counted.
            if (ended - Math.Min(began, earliest) < 1000) { return false; }
            for (int waited = 0; waited < 1000; waited += 100)
            {
                Thread.Sleep(100);
                if (AroundSleep(began, ended)) { return true; }
            }
            return false;
        }

        private static void NoteSleepHold(long ms, string why = "as the PC went to sleep or woke up")
        {
            lock (Gate)
            {
                _sleepHolds++;
                if (ms > _sleepHoldWorstMs) { _sleepHoldWorstMs = ms; }
            }
            Logger.Debug("[perf] the window was held " + ms + " ms " + why + " — not counted (nobody was in front of it).");
        }

        /// <summary>When Windows last said it is ending the session (Clock ms); long.MinValue: never (round 71).</summary>
        private static long _sessionEndAtMs = long.MinValue;

        /// <summary>
        /// Windows is ending the session — a shutdown, a restart, a sign-out (round 71). Any thread. A hold around it is the close's
        /// own work, run from Windows' SENT message, which the message filter never sees: it was named after the last timer tick
        /// the window had taken, and timed from it ("held 320 ms — a timer tick" as the PC shut down).
        /// </summary>
        internal static void NoteSessionEnding() => Interlocked.Exchange(ref _sessionEndAtMs, Clock.ElapsedMilliseconds);

        /// <summary>The session's end was said within the 30 s before a hold began, during it, or just after it.</summary>
        private static bool AroundSessionEnd(long began, long ended)
        {
            long at = Interlocked.Read(ref _sessionEndAtMs);
            return at != long.MinValue && at >= began - 30000 && at <= ended + 3000;
        }

        /// <summary>Hitches this session (answers later than <see cref="HitchMs"/>), for Live debug's health check.</summary>
        internal static int HitchCount { get { lock (Gate) { return _hitches; } } }

        /// <summary>The longest hold in the last <paramref name="minutes"/> minutes (ms), and what it was; 0 when none.</summary>
        internal static long WorstSince(int minutes, out string what)
        {
            what = null;
            lock (Gate)
            {
                DateTime since = DateTime.Now.AddMinutes(-minutes);
                long worst = 0;
                foreach (Hitch h in Recent)
                {
                    if (h.AtLocal >= since && h.Ms > worst) { worst = h.Ms; what = h.What; }
                }
                return worst;
            }
        }

        /// <summary>
        /// Live debug's lines: "answers within 2 ms (median of the last 2 min on screen) · hitches over 100 ms: 3 (2 over 250, 1 over
        /// 500) · worst 340 ms at 19:48:49 — making pages ahead", then the last few, newest first.
        /// </summary>
        internal static string Describe(out string recentLines)
        {
            recentLines = null;
            lock (Gate)
            {
                var sb = new System.Text.StringBuilder();
                if (_latencyCount > 0)
                {
                    int n = Math.Min(_latencyCount, Latencies.Length);
                    var copy = new int[n];
                    Array.Copy(Latencies, copy, n);
                    Array.Sort(copy);
                    sb.Append("answers within ").Append(copy[n / 2]).Append(" ms (median), ").Append(copy[Math.Min(n - 1, (int)(n * 0.95))])
                      .Append(" ms (95%) over the last ").Append(n * CheckEveryShownMs / 60000.0 >= 1 ? ((int)(n * CheckEveryShownMs / 60000.0)) + " min" : (n * CheckEveryShownMs / 1000) + " s")
                      .Append(" on screen");
                }
                else
                {
                    sb.Append("not on screen yet");
                }
                sb.Append(" · hitches over ").Append(HitchMs).Append(" ms: ").Append(_hitches);
                if (_hitches > 0) { sb.Append(" (").Append(_hitches250).Append(" over 250, ").Append(_hitches500).Append(" over 500)"); }
                if (_stalls > 0) { sb.Append(" · stalls over ").Append(StallMs / 1000.0).Append(" s: ").Append(_stalls); }
                if (_worst != null)
                {
                    sb.Append(" · worst ").Append(_worst.Ms).Append(" ms at ").Append(_worst.AtLocal.ToString("HH:mm:ss"))
                      .Append(" — ").Append(_worst.What);
                }
                if (_sleepHolds > 0)
                {
                    sb.Append(" · ").Append(_sleepHolds).Append(" hold(s) as the PC slept or woke not counted (the longest ")
                      .Append((_sleepHoldWorstMs / 1000.0).ToString("0.0")).Append(" s)");
                }
                if (Recent.Count > 0)
                {
                    var lines = new System.Text.StringBuilder();
                    Hitch[] all = Recent.ToArray();
                    for (int i = all.Length - 1, shown = 0; i >= 0 && shown < 4; i--, shown++)
                    {
                        if (lines.Length > 0) { lines.Append("; "); }
                        lines.Append(all[i].AtLocal.ToString("HH:mm:ss")).Append(' ').Append(all[i].Ms).Append(" ms ").Append(all[i].What);
                    }
                    recentLines = lines.ToString();
                }
                return sb.ToString();
            }
        }

        /// <summary>Starts watching <paramref name="owner"/> (the main window). Idempotent.</summary>
        internal static void Start(Control owner)
        {
            if (_thread != null || owner == null) { return; }
            try
            {
                _owner = owner;
                try { if (owner.IsHandleCreated) { _ownerHandle = owner.Handle; } } catch { }
                owner.HandleCreated += (s, e) => { try { _ownerHandle = owner.Handle; } catch { } };
                // Start runs on the window's thread (the message filter below is that thread's): the hook callbacks on it
                // say where it is, so a stall inside one can be named.
                HookHealth.WatchThread(Environment.CurrentManagedThreadId);
                Application.AddMessageFilter(new InputNoter());
                // Round 71: a message is over once the window has nothing left to take: it is no hold's cause after that. The
                // filter only sees a message begin, so a timer tick that had long finished named — and timed — the next hold,
                // one from a SENT message the filter never sees (Windows ending the session, a hook, another program's).
                Application.Idle += (s, e) => Volatile.Write(ref _curMsg, 0);
                _thread = new Thread(Loop) { IsBackground = true, Name = "UiStallWatch", Priority = ThreadPriority.BelowNormal };
                _thread.Start();
            }
            catch (Exception ex) { Logger.Swallow("UiStallWatch.Start", ex); }
        }

        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);

        /// <summary>The window is on screen (shown, not minimised) — read off the watching thread without asking the window.</summary>
        private static bool OwnerOnScreen()
        {
            IntPtr h = _ownerHandle;
            return h != IntPtr.Zero && IsWindowVisible(h) && !IsIconic(h);
        }

        private static void Loop()
        {
            while (true)
            {
                bool shown = OwnerOnScreen();
                Thread.Sleep(shown ? CheckEveryShownMs : CheckEveryMs);
                Control owner = _owner;
                if (owner == null || owner.IsDisposed) { return; }
                if (!owner.IsHandleCreated) { continue; }
                try
                {
                    // The last time the window answered: a hold began after it.
                    long prevAnswer = Interlocked.Read(ref _answeredAtMs);
                    long sent = Clock.ElapsedMilliseconds;
                    owner.BeginInvoke(Ping);
                    if (Answered.WaitOne(HitchMs))
                    {
                        if (shown) { NoteLatency(Interlocked.Read(ref _answeredAtMs) - sent); }
                        continue;
                    }

                    // Late: what the window is doing NOW, while it is held (afterwards it is too late to ask) — and since when:
                    // the post only went out part-way through the hold (a 600 ms one read as 344 ms in a test), but the job or
                    // the message it is in says when it began.
                    string doing = WhatNow(sent, prevAnswer, out long began);
                    // The earliest the hold can have begun: the window's last answer (as WhatNow's floor).
                    long earliest = Math.Min(sent, Math.Max(prevAnswer, sent - 2 * CheckEveryMs));
                    if (Answered.WaitOne(StallMs - HitchMs))
                    {
                        long answered = Interlocked.Read(ref _answeredAtMs);
                        // Round 71: nor Windows ending the session.
                        if (AroundSessionEnd(began, answered)) { NoteSleepHold(answered - began, "as Windows ended the session"); continue; }
                        // Round 67: the PC going to sleep or waking up is no hold anyone sat through.
                        if (AroundSleepSettled(began, answered, earliest)) { NoteSleepHold(answered - began); continue; }
                        if (shown) { NoteLatency(answered - sent); }
                        NoteHitch(answered - began, doing, stalled: false, endedAgoMs: Clock.ElapsedMilliseconds - answered);
                        continue;
                    }

                    // Stalled. Note what came just before it, then wait for the window to come back — saying so WHILE
                    // it waits. This used to write nothing until the answer came, so a window that never came back left
                    // no line at all: on 2026-11-11 the second cursor's mouse hook held Tempo for thirteen minutes until
                    // it was killed, and the log stopped as if nothing had happened. Every ping is answered before the
                    // next is posted, so no late answer is left over.
                    string cause = _lastInput;
                    long causeAge = sent - Interlocked.Read(ref _lastInputAtMs);
                    string after = cause.Length > 0 && causeAge >= 0 && causeAge < 10000
                        ? " — just after " + cause : " (no click or key press just before it)";
                    // Counted in waits, not read off the clock: a PC that sleeps stops this thread too, and must not
                    // wake up to "still not responding after 8 hours".
                    int waitedMs = StallMs, sayAtMs = StillStalledFirstMs, said = 0;
                    while (!Answered.WaitOne(StillStalledStepMs))
                    {
                        waitedMs += StillStalledStepMs;
                        if (waitedMs < sayAtMs || said >= StillStalledMaxLines) { continue; }
                        said++;
                        string inside = HookHealth.InsideOnWatchedThread;
                        Logger.Warn("[stall] the window has not responded for " + (waitedMs / 1000) + " s and is still stuck" + after
                                    + (inside != null
                                        ? "; it is inside the " + inside + " hook, so every " + (inside.Contains("mouse") ? "mouse movement" : "key press")
                                          + " on this PC waits on it."
                                        : (doing != null ? "; it is busy with " + doing + "." : ".")));
                        sayAtMs = sayAtMs < 30000 ? 30000 : sayAtMs + 60000;
                    }
                    long ms = Clock.ElapsedMilliseconds - began;
                    // Minutes on end with nothing said while it lasted is a PC that slept or a debugger, not something
                    // anyone sat through.
                    if (ms > 10 * 60 * 1000 && said == 0) { continue; }
                    // Round 71: nor one Windows ending the session fell in.
                    if (AroundSessionEnd(began, began + ms)) { NoteSleepHold(ms, "as Windows ended the session"); continue; }
                    // Round 67: nor a stall the PC's sleep or wake fell in (the user's "did not respond for 2.0 s" at 17:38:40
                    // was written in the very millisecond the PC woke).
                    if (AroundSleepSettled(began, began + ms, earliest)) { NoteSleepHold(ms); continue; }
                    Logger.Warn("[stall] the window did not respond for " + (ms / 1000.0).ToString("0.0") + " s" + after
                                + (doing != null ? " (busy with " + doing + ")" : "") + ".");
                    // Round 71: one seen live (said while it lasted) counts however long it was: past 10 min it was written as a WARN
                    // but left out of Health and Responsiveness, which then said no stall at all.
                    NoteHitch(ms, doing, stalled: true, endedAgoMs: Clock.ElapsedMilliseconds - (began + ms), seenLive: said > 0);
                }
                catch (ObjectDisposedException) { return; }
                catch (InvalidOperationException) { /* the window is being made or closed */ }
                catch (Exception ex)
                {
                    Logger.Swallow("UiStallWatch", ex);
                    return;
                }
            }
        }

        /// <summary>
        /// What the window is doing at this moment, in words: the job it said it is on (said within the last few seconds), else
        /// what it is in (being sized…), else the message it took last (if taken lately) — or null when none of those holds.
        /// </summary>
        private static string WhatNow(long sent, long prevAnswer, out long began)
        {
            // When the hold began, at best: when the job or the message it is in began — never before the window last answered,
            // never after the post went out.
            began = sent;
            try
            {
                long now = Clock.ElapsedMilliseconds;
                long floor = Math.Min(sent, Math.Max(prevAnswer, sent - 2 * CheckEveryMs));
                string act = _activity;
                long actAt = Interlocked.Read(ref _activityAtMs);
                // A job said within the last few seconds is believed (a page switch's mark can outlive its switch if an event
                // never came); one older is a leftover.
                if (act != null && now - actAt < 5000)
                {
                    began = Math.Min(sent, Math.Max(floor, actAt));
                    return act;
                }
                int msg = Volatile.Read(ref _curMsg);
                long msgAt = Interlocked.Read(ref _curMsgAtMs);
                // Round 71: and taken after the window last answered — one taken before that was handled by then.
                bool msgFresh = msg != 0 && msgAt >= sent - 2000 && msgAt > prevAnswer;
                if (msgFresh) { began = Math.Min(sent, Math.Max(floor, msgAt)); }
                string context = null;
                try { context = Context?.Invoke(); } catch { }
                if (context != null) { return context; }
                if (msgFresh)
                {
                    Control c = WindowOf(new IntPtr(Interlocked.Read(ref _curHwnd)), out string where);
                    // A timer's tick goes to a hidden window of the timer's own, which is no control of Tempo's.
                    if (msg == 0x0113 && c == null) { return "a timer tick"; }
                    return MessageName(msg) + " on " + where;
                }
                return null;   // NoteHitch says "something Tempo doesn't name"
            }
            catch { return null; }
        }

        private static string MessageName(int msg)
        {
            switch (msg)
            {
                case 0x000F: return "a paint (WM_PAINT)";
                case 0x0113: return "a timer tick";
                case 0x0200: return "a mouse move";
                case 0x0201: case 0x0202: return "a click";
                case 0x0204: case 0x0205: return "a right-click";
                case 0x0203: return "a double-click";
                case 0x020A: return "a mouse-wheel turn";
                case 0x0100: case 0x0101: return "a key press";
                case 0x0102: return "a typed character";
                case 0x0104: case 0x0105: return "a system key";
                case 0x0312: return "a hotkey";
                case 0x0010: return "a close (WM_CLOSE)";
                default:
                    // WinForms' own posted message (Invoke/BeginInvoke) is a registered message, above 0xC000.
                    return msg >= 0xC000 ? "work posted to the window (BeginInvoke)" : "message 0x" + msg.ToString("X4");
            }
        }

        /// <summary>A window's control, and its type and name in words (never its text: the watching thread must not ask the window
        /// anything).</summary>
        private static Control WindowOf(IntPtr hwnd, out string where)
        {
            where = "a window";
            try
            {
                if (hwnd == IntPtr.Zero) { where = "the thread itself"; return null; }
                Control c = Control.FromHandle(hwnd);
                if (c == null) { where = "a window that is no control of Tempo's"; return null; }
                string page = null;
                for (Control p = c; p != null; p = p.Parent)
                {
                    if (p is TabPage tp) { page = tp.Name; break; }
                }
                where = c.GetType().Name + (string.IsNullOrEmpty(c.Name) ? "" : " " + c.Name) + (page != null && page != c.Name ? " (page " + page + ")" : "");
                return c;
            }
            catch { return null; }
        }

        private static void NoteLatency(long ms)
        {
            if (ms < 0 || ms > 60000) { return; }
            lock (Gate)
            {
                Latencies[_latencyNext] = (int)ms;
                _latencyNext = (_latencyNext + 1) % Latencies.Length;
                _latencyCount++;
            }
        }

        private static void NoteHitch(long ms, string what, bool stalled, long endedAgoMs = 0, bool seenLive = false)
        {
            // A PC that slept with the post on the way, or a debugger: not something anyone sat through — unless it was seen
            // live, said while it lasted (round 71).
            if (ms < HitchMs || (ms > 10 * 60 * 1000 && !seenLive)) { return; }
            what = what ?? "something Tempo doesn't name";
            bool log;
            lock (Gate)
            {
                _hitches++;
                if (ms >= 250) { _hitches250++; }
                if (ms >= 500) { _hitches500++; }
                if (stalled) { _stalls++; }
                // When it ended, not when it was written down: a long one is counted after a look for the PC's wake (round 67).
                var h = new Hitch { AtLocal = DateTime.Now.AddMilliseconds(-Math.Max(0, endedAgoMs)), Ms = ms, What = what };
                Recent.Enqueue(h);
                while (Recent.Count > 40) { Recent.Dequeue(); }
                if (_worst == null || ms > _worst.Ms) { _worst = h; }
                // The log gets the long ones: the first of each cause, and any that beats that cause's last logged one by half
                // again — not every page switch of a slow PC. Thirty a session, then Live debug only. (A stall has its own line.)
                string key = Key(what);
                bool beats = !WorstLoggedBy.TryGetValue(key, out long was) || ms >= was * 3 / 2;
                log = !stalled && ms >= HitchLogMs && beats && _hitchLines < 30;
                if (log) { WorstLoggedBy[key] = ms; _hitchLines++; }
            }
            string line = "[perf] the window was held " + ms + " ms" + (ms >= 1000 ? " (" + (ms / 1000.0).ToString("0.0") + " s)" : "")
                          + " — " + what + ".";
            if (log) { Logger.Info(line); }
            else if (!stalled) { Logger.Debug(line); }
        }

        /// <summary>A hold's cause without its numbers or names, for "the first of each cause".</summary>
        private static string Key(string what)
        {
            int cut = what.IndexOf(" (", StringComparison.Ordinal);
            return cut > 0 ? what.Substring(0, cut) : what;
        }

        /// <summary>Remembers the last click or key press and what it landed on, and which message the window took last. Never filters anything.</summary>
        private sealed class InputNoter : IMessageFilter
        {
            private const int WM_KEYDOWN = 0x0100, WM_LBUTTONUP = 0x0202, WM_RBUTTONUP = 0x0205;

            public bool PreFilterMessage(ref Message m)
            {
                // Round 62: the message being handled, for a hold's cause (two writes a message).
                Volatile.Write(ref _curMsg, m.Msg);
                Interlocked.Exchange(ref _curHwnd, (long)m.HWnd);
                Interlocked.Exchange(ref _curMsgAtMs, Clock.ElapsedMilliseconds);
                if (m.Msg != WM_LBUTTONUP && m.Msg != WM_RBUTTONUP && m.Msg != WM_KEYDOWN) { return false; }
                try
                {
                    Control c = Control.FromHandle(m.HWnd);
                    string what = m.Msg == WM_KEYDOWN ? KeyName((Keys)(int)m.WParam) : "a click";
                    _lastInput = what + " on " + Describe(c);
                    Interlocked.Exchange(ref _lastInputAtMs, Clock.ElapsedMilliseconds);
                }
                catch { }
                return false;
            }

            // Only keys that ACT (Enter, Esc, F-keys…): a letter or digit may be part of a password.
            private static string KeyName(Keys k)
            {
                switch (k)
                {
                    case Keys.Enter: return "Enter";
                    case Keys.Escape: return "Esc";
                    case Keys.Space: return "Space";
                    case Keys.Delete: return "Delete";
                    case Keys.Tab: return "Tab";
                    default: return k >= Keys.F1 && k <= Keys.F24 ? k.ToString() : "a key";
                }
            }

            private static string Describe(Control c)
            {
                if (c == null) { return "something outside Tempo's controls"; }
                string where = "";
                Form f = c.FindForm();
                if (f != null && !ReferenceEquals(f, c)) { where = " in \"" + Short(f.Text) + "\""; }
                // A text box's Text is what was typed into it — never logged.
                if (c is TextBoxBase || c is ComboBox)
                {
                    return "a text field" + (string.IsNullOrEmpty(c.AccessibleName) ? "" : " (" + Short(c.AccessibleName) + ")") + where;
                }
                string text = Short(c.Text);
                if (text.Length > 0) { return "\"" + text + "\"" + where; }
                return c.GetType().Name + (string.IsNullOrEmpty(c.Name) ? "" : " " + c.Name) + where;
            }

            private static string Short(string s)
            {
                if (string.IsNullOrEmpty(s)) { return ""; }
                s = s.Replace("\r", " ").Replace("\n", " ").Trim();
                return s.Length <= 48 ? s : s.Substring(0, 46) + "…";
            }
        }
    }
}

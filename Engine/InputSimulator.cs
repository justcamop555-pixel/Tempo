using System;
using System.Runtime.InteropServices;
using AutoClicker.Models;
using AutoClicker.Native;
using AutoClicker.Utils;

namespace AutoClicker.Engine
{
    /// <summary>
    /// Performs the actual mouse and keyboard actuation.
    ///
    /// The hot path is built around a few rules optimised for both speed and
    /// compatibility:
    ///
    ///   1. Every actuation goes through <c>SendInput</c>. SendInput delivers real
    ///      hardware-style input events, so games and apps that use raw input or
    ///      DirectInput see the click — unlike a bare <c>SetCursorPos</c> call.
    ///
    ///   2. Multi-event actuations (button-down + button-up, double/triple clicks,
    ///      and move + click) are submitted as a single batched <c>SendInput</c>
    ///      call rather than several. There is no blocking <c>Sleep</c> between the
    ///      events. The OS preserves the relative order while compressing the gap
    ///      between them to microseconds, which is what makes very high click
    ///      rates possible.
    ///
    ///   3. Movement uses absolute coordinates normalised across the entire virtual
    ///      desktop (<c>MOUSEEVENTF_VIRTUALDESK | MOUSEEVENTF_ABSOLUTE</c>). This
    ///      is the most reliable form of synthetic movement and works correctly on
    ///      multi-monitor setups with mixed DPI scaling.
    ///   4. If SendInput ever returns zero (blocked or filtered), the call falls
    ///      back to the legacy <c>mouse_event</c> API or <c>SetCursorPos</c>.
    /// </summary>
    public static class InputSimulator
    {
        private static readonly int InputStructSize = Marshal.SizeOf(typeof(NativeMethods.INPUT));

        /// <summary>
        /// Stamped into every event Tempo injects, so Tempo can recognise its OWN
        /// clicks when they come back round the input queue.
        ///
        /// Windows delivers injected input to whatever window is under the pointer —
        /// including Tempo's own. Leave the clicker running with the cursor over the
        /// Tempo window and it starts clicking its own interface: toggling checkboxes,
        /// switching tabs, and eventually landing on something destructive like Delete
        /// profile. A macro replaying recorded coordinates does the same if the window
        /// has moved since. Nothing distinguished those clicks from the user's, because
        /// this used to be GetMessageExtraInfo() — whatever value the thread happened to
        /// have last seen, i.e. no signature at all.
        ///
        /// The message filter in MainForm drops mouse messages carrying this value while
        /// a run is in progress. REAL clicks never carry it, so the Stop button, the tray
        /// and everything else keep working — which matters, because the user has to be
        /// able to stop a run that is misbehaving.
        /// </summary>
        internal static readonly IntPtr ExtraInfo = new IntPtr(0x54454D50);   // 'TEMP'

        /// <summary>
        /// The signature for input Tempo injects ON BEHALF OF A PHYSICAL BUTTON PRESS —
        /// today, the second-cursor relay: the user really did press a button on their
        /// second mouse, and Tempo only re-emits it at the second cursor's position.
        ///
        /// It has to be distinguishable from <see cref="ExtraInfo"/> because SelfClickGuard
        /// swallows THAT while a run is in progress. Without a separate tag, aiming the
        /// second cursor at Tempo's own window and clicking Stop mid-run did nothing —
        /// the guard could not tell a relayed human click from the automation it exists
        /// to block. Second-cursor SPAM deliberately keeps the automation tag: once it is
        /// auto-repeating it is exactly the runaway-clicks case the guard is for.
        /// </summary>
        internal static readonly IntPtr UserRelayExtraInfo = new IntPtr(0x54454D55);   // 'TEMU'

        // Depth rather than a bool so nested relay calls (MoveTo + ButtonDown inside one
        // press) can't have the inner scope clear the outer one. ThreadStatic because the
        // relay runs on the UI thread while the click engine injects from its own thread —
        // a shared flag would leak the user tag onto automation running concurrently.
        [ThreadStatic] private static int _relayDepth;

        private static IntPtr CurrentExtraInfo => _relayDepth > 0 ? UserRelayExtraInfo : ExtraInfo;

        // ── Round 64: input Windows refused ──────────────────────────────────────────────────────────
        //
        // SendInput returns 0 when Windows will not take the input: an app in front running as administrator (Windows lets no app
        // below its level send it input), or the secure desktop (a UAC prompt, the lock screen, Ctrl+Alt+Del). The fallbacks below
        // are refused there too, so a macro played into such an app did nothing at all, and said nothing either — one log line
        // per session, for the keyboard only. Every refusal is counted now, so a macro can say so while it plays (MacroPlayer),
        // and Live debug can show it.
        private static long _refused;
        private static long _refusedAtTick;

        /// <summary>SendInput calls Windows refused this session (returned 0).</summary>
        public static long RefusedCount => System.Threading.Interlocked.Read(ref _refused);

        /// <summary>When the last one was refused (Environment.TickCount64; 0: never).</summary>
        public static long LastRefusedTick => System.Threading.Interlocked.Read(ref _refusedAtTick);

        /// <summary>Test seam (round 64): stands in for SendInput inside <see cref="SendCounted"/> only. Tempo never sets it.</summary>
        internal static Func<uint, NativeMethods.INPUT[], int, uint> SendInputForTest;

        /// <summary>SendInput, with a refusal counted (see above).</summary>
        private static uint SendCounted(uint count, NativeMethods.INPUT[] inputs, int size)
        {
            Func<uint, NativeMethods.INPUT[], int, uint> seam = SendInputForTest;
            uint sent = seam != null ? seam(count, inputs, size) : NativeMethods.SendInput(count, inputs, size);
            if (sent == 0 && count > 0)
            {
                System.Threading.Interlocked.Increment(ref _refused);
                System.Threading.Interlocked.Exchange(ref _refusedAtTick, Environment.TickCount64);
            }
            return sent;
        }

        /// <summary>
        /// Marks everything injected inside the scope as a relayed physical action rather
        /// than automation. Use with <c>using</c>.
        /// </summary>
        internal static IDisposable RelayingUserInput()
        {
            _relayDepth++;
            return new RelayScope();
        }

        private sealed class RelayScope : IDisposable
        {
            private bool _done;
            public void Dispose()
            {
                if (_done) { return; }
                _done = true;
                if (_relayDepth > 0) { _relayDepth--; }
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Movement
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Moves the cursor to an absolute screen coordinate. Primary path uses
        /// <c>SendInput</c> with absolute virtual-desktop coordinates so games
        /// using raw input still see the move; if that ever fails, falls back to
        /// <c>SetCursorPos</c>.
        /// </summary>
        public static void MoveTo(int x, int y)
        {
            ScreenGeometry.Clamp(ref x, ref y);

            if (TrySendAbsoluteMove(x, y))
            {
                return;
            }

            // Fallback: bare cursor position update.
            if (!NativeMethods.SetCursorPos(x, y))
            {
                Logger.Warn($"[Clicker] all movement APIs failed for ({x}, {y}).");
            }
        }

        /// <summary>
        /// Moves the mouse BY (<paramref name="dx"/>, <paramref name="dy"/>) mouse counts — a
        /// relative move, the kind a physical mouse makes. A game reading raw input turns its
        /// camera by exactly these counts. An absolute move (<see cref="MoveTo"/>) reaches such
        /// a game as a screen coordinate, which it ignores or misreads, so no camera ever turned
        /// in playback. The pointer, where one is shown, moves by them with Windows' pointer
        /// speed applied, like a real mouse's would.
        /// </summary>
        public static void MoveRelative(int dx, int dy)
        {
            if (dx == 0 && dy == 0)
            {
                return;
            }

            var inputs = new NativeMethods.INPUT[1];
            inputs[0].type = NativeMethods.INPUT_MOUSE;
            inputs[0].U.mi = new NativeMethods.MOUSEINPUT
            {
                dx = dx,
                dy = dy,
                mouseData = 0,
                dwFlags = NativeMethods.MOUSEEVENTF_MOVE,
                time = 0,
                dwExtraInfo = CurrentExtraInfo
            };

            if (SendCounted(1, inputs, InputStructSize) == 0)
            {
                NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_MOVE, unchecked((uint)dx), unchecked((uint)dy), 0, CurrentExtraInfo);
            }
        }

        /// <summary>
        /// Submits a single batched SendInput containing an absolute move followed
        /// by all the down/up events that make up the requested click style. The
        /// whole actuation reaches the OS as one ordered burst, so there is no
        /// inter-event scheduler latency.
        /// </summary>
        public static void MoveAndClick(int x, int y, MouseButtonType button, ClickStyle style)
        {
            ScreenGeometry.Clamp(ref x, ref y);

            int clickCount = ClickCount(style);
            int total = 1 + 2 * clickCount; // 1 move + (down + up) per click

            var inputs = new NativeMethods.INPUT[total];
            int idx = 0;

            if (TryBuildAbsoluteMove(x, y, out NativeMethods.INPUT moveInput))
            {
                inputs[idx++] = moveInput;
            }
            else
            {
                // SetCursorPos cannot be batched into SendInput, so use it outside.
                NativeMethods.SetCursorPos(x, y);

                // Resize the array so the call below matches its element count.
                Array.Resize(ref inputs, total - 1);
            }

            uint downFlag = ButtonFlag(button, down: true);
            uint upFlag = ButtonFlag(button, down: false);

            for (int i = 0; i < clickCount; i++)
            {
                inputs[idx++] = MakeButton(downFlag);
                inputs[idx++] = MakeButton(upFlag);
            }

            uint sent = SendCounted((uint)inputs.Length, inputs, InputStructSize);
            if (sent == 0)
            {
                // Legacy fallback: emit one (down, up) pair per click in the style.
                for (int i = 0; i < clickCount; i++)
                {
                    NativeMethods.mouse_event(downFlag, 0, 0, 0, CurrentExtraInfo);
                    NativeMethods.mouse_event(upFlag, 0, 0, 0, CurrentExtraInfo);
                }
            }
        }

        /// <summary>
        /// A REAL wheel notch at a screen point: briefly warps the pointer there, sends
        /// a genuine SendInput wheel (Windows routes wheel input to the window under the
        /// pointer — with the OS's default "scroll inactive windows" this scrolls the
        /// target without focusing it), then puts the pointer at (<paramref name="restoreX"/>,
        /// <paramref name="restoreY"/>). Used by the second cursor so its mouse's wheel
        /// scrolls what's under the SECOND cursor, not whatever sits under the parked real
        /// pointer. Call it from one thread at a time: each call is one ordered batch.
        /// <paramref name="horizontal"/> sends the tilt wheel instead.
        /// </summary>
        public static void RealWheelAtAndRestore(int x, int y, int delta, int restoreX, int restoreY,
                                                 bool horizontal = false)
        {
            uint wheelFlag = horizontal ? NativeMethods.MOUSEEVENTF_HWHEEL : NativeMethods.MOUSEEVENTF_WHEEL;
            ScreenGeometry.Clamp(ref x, ref y);
            ScreenGeometry.Clamp(ref restoreX, ref restoreY);

            // ONE batch: there, the notch, and back, which Windows processes strictly in
            // order. The hand-back used to be SetCursorPos, which takes effect at once — while
            // the injected move and wheel can still be waiting in the input queue behind a
            // busy hook — so the notch could land after the pointer had already gone home, in
            // the window under the parked pointer instead.
            if (TryBuildAbsoluteMove(x, y, out NativeMethods.INPUT there) &&
                TryBuildAbsoluteMove(restoreX, restoreY, out NativeMethods.INPUT back))
            {
                var inputs = new NativeMethods.INPUT[3];
                inputs[0] = there;
                inputs[1].type = NativeMethods.INPUT_MOUSE;
                inputs[1].U.mi = new NativeMethods.MOUSEINPUT
                {
                    dx = 0,
                    dy = 0,
                    mouseData = unchecked((uint)delta),
                    dwFlags = wheelFlag,
                    time = 0,
                    dwExtraInfo = CurrentExtraInfo
                };
                inputs[2] = back;
                if (SendCounted(3, inputs, InputStructSize) != 0)
                {
                    return;
                }
            }

            MoveTo(x, y);
            SendWheel(wheelFlag, delta);
            NativeMethods.SetCursorPos(restoreX, restoreY);
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Clicking (batched, no inter-event Sleep)
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Performs a complete down + up click as a single batched SendInput call.
        /// No blocking sleep is inserted, so this is suitable for very high click
        /// rates. Apps still register the click because the OS preserves the event
        /// order within the batch.
        /// </summary>
        public static void Click(MouseButtonType button)
        {
            uint downFlag = ButtonFlag(button, down: true);
            uint upFlag = ButtonFlag(button, down: false);

            var inputs = new NativeMethods.INPUT[2];
            inputs[0] = MakeButton(downFlag);
            inputs[1] = MakeButton(upFlag);

            uint sent = SendCounted(2, inputs, InputStructSize);
            if (sent == 0)
            {
                NativeMethods.mouse_event(downFlag, 0, 0, 0, CurrentExtraInfo);
                NativeMethods.mouse_event(upFlag, 0, 0, 0, CurrentExtraInfo);
            }
        }

        /// <summary>
        /// Like <see cref="ClickStyled"/>, but holds each click's button down for
        /// <paramref name="holdMilliseconds"/> before releasing. Used for the optional
        /// "hold each click" feature; when hold is 0 the engine uses the faster
        /// batched <see cref="ClickStyled"/> instead, so normal clicking is unchanged.
        /// </summary>
        public static void ClickStyledHeld(MouseButtonType button, ClickStyle style, int holdMilliseconds,
                                           System.Threading.ManualResetEventSlim cancel = null)
        {
            if (holdMilliseconds <= 0)
            {
                ClickStyled(button, style);
                return;
            }

            int count = ClickCount(style);
            for (int i = 0; i < count; i++)
            {
                ButtonDown(button);
                bool cancelled = HoldFor(holdMilliseconds, cancel);
                // Released whatever happened during the hold — a stop must never leave the
                // button down.
                ButtonUp(button);
                if (cancelled) { return; }
            }
        }

        /// <summary>
        /// Waits out a hold, returning true early when <paramref name="cancel"/> is set.
        ///
        /// Holds used to be a plain Sleep. With "hold each click" up to 5 s — ×4 for a Quadruple
        /// click — Stop could not interrupt them: the engine gave up waiting for its worker after
        /// 2 s and reported "stopped" while the button was still held down, for up to 20 s.
        /// </summary>
        private static bool HoldFor(int milliseconds, System.Threading.ManualResetEventSlim cancel)
        {
            if (cancel == null)
            {
                System.Threading.Thread.Sleep(milliseconds);
                return false;
            }
            // On the high-resolution timer (PreciseWait), not the event's own Wait: that one is rounded to the
            // timer resolution, and Windows 11 stops honouring Tempo's 1 ms request while its window is hidden
            // or minimized — so the same 5 ms hold came out 5 ms with Tempo on screen and ~15.6 ms from the tray.
            try { return PreciseWait.Wait(milliseconds, cancel); }
            catch (ObjectDisposedException) { return true; }
        }

        /// <summary>
        /// Moves the pointer to (<paramref name="x"/>, <paramref name="y"/>) and presses — or
        /// releases — <paramref name="button"/> there as ONE batch, so nothing, a hand on the
        /// mouse included, can put the press or the release anywhere else. The second cursor's
        /// real clicks are made of these.
        /// </summary>
        public static void MoveAndButton(int x, int y, MouseButtonType button, bool down)
        {
            ScreenGeometry.Clamp(ref x, ref y);
            uint flag = ButtonFlag(button, down);
            if (TryBuildAbsoluteMove(x, y, out NativeMethods.INPUT move))
            {
                var inputs = new[] { move, MakeButton(flag) };
                if (SendCounted(2, inputs, InputStructSize) == 2)
                {
                    return;
                }
            }
            MoveTo(x, y);
            SendButton(button, down);
        }

        /// <summary>Presses (and holds) a button.</summary>
        public static void ButtonDown(MouseButtonType button)
        {
            SendButton(button, down: true);
        }

        /// <summary>Releases a previously pressed button.</summary>
        public static void ButtonUp(MouseButtonType button)
        {
            SendButton(button, down: false);
        }

        /// <summary>
        /// Presses (and holds) a side button: 1 = X1 (Back), 2 = X2 (Forward). Kept apart from
        /// <see cref="MouseButtonType"/>, which is the clicker's own choice of button and
        /// fills its button list.
        /// </summary>
        public static void XButtonDown(int which)
        {
            SendXButton(which, down: true);
        }

        /// <summary>Releases a side button pressed with <see cref="XButtonDown"/>.</summary>
        public static void XButtonUp(int which)
        {
            SendXButton(which, down: false);
        }

        private static void SendXButton(int which, bool down)
        {
            uint flag = down ? NativeMethods.MOUSEEVENTF_XDOWN : NativeMethods.MOUSEEVENTF_XUP;
            // mouseData names the button, where a wheel event carries its delta.
            uint data = which == 2 ? NativeMethods.XBUTTON2 : NativeMethods.XBUTTON1;
            var inputs = new NativeMethods.INPUT[1];
            inputs[0].type = NativeMethods.INPUT_MOUSE;
            inputs[0].U.mi = new NativeMethods.MOUSEINPUT
            {
                dx = 0,
                dy = 0,
                mouseData = data,
                dwFlags = flag,
                time = 0,
                dwExtraInfo = CurrentExtraInfo
            };

            uint sent = SendCounted(1, inputs, InputStructSize);
            if (sent == 0)
            {
                NativeMethods.mouse_event(flag, 0, 0, data, CurrentExtraInfo);
            }
        }

        /// <summary>
        /// Performs a click of the requested style (single, double or triple) in a
        /// single batched SendInput call.
        /// </summary>
        public static void ClickStyled(MouseButtonType button, ClickStyle style)
        {
            int count = ClickCount(style);
            uint downFlag = ButtonFlag(button, down: true);
            uint upFlag = ButtonFlag(button, down: false);

            var inputs = new NativeMethods.INPUT[count * 2];
            for (int i = 0; i < count; i++)
            {
                inputs[i * 2] = MakeButton(downFlag);
                inputs[i * 2 + 1] = MakeButton(upFlag);
            }

            uint sent = SendCounted((uint)inputs.Length, inputs, InputStructSize);
            if (sent == 0)
            {
                // Legacy fallback: walk the events manually.
                for (int i = 0; i < count; i++)
                {
                    NativeMethods.mouse_event(downFlag, 0, 0, 0, CurrentExtraInfo);
                    NativeMethods.mouse_event(upFlag, 0, 0, 0, CurrentExtraInfo);
                }
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Background clicking (no cursor movement)
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Clicks a screen point by POSTING the click straight to the window under
        /// that point, WITHOUT moving the real mouse cursor. This is the "second
        /// mouse" / AFK-on-another-monitor feature: Tempo clicks the target (e.g. a
        /// game on monitor 2) while you keep using your real mouse freely on monitor
        /// 1.
        ///
        /// Honest limitation: posted messages reach apps and many games that read the
        /// standard Windows mouse messages (windowed/borderless MMOs, idle/2D/browser
        /// games, ordinary desktop apps). Games that read the mouse through raw input
        /// or DirectInput — most competitive 3D/FPS titles — ignore posted clicks and
        /// only respond to real hardware input (which does move the cursor). There is
        /// no way around that from outside the game; for those, use the normal
        /// (cursor-moving) fixed-position mode instead.
        ///
        /// Returns false when there is no window at the point (caller can log it).
        /// </summary>
        public static bool BackgroundClick(int x, int y, MouseButtonType button, ClickStyle style)
        {
            return BackgroundClickHeld(x, y, button, style, 0);
        }

        /// <summary>
        /// Like <see cref="BackgroundClick"/>, but holds each click's button down for
        /// <paramref name="holdMilliseconds"/> before releasing.
        /// </summary>
        public static bool BackgroundClickHeld(int x, int y, MouseButtonType button, ClickStyle style, int holdMilliseconds,
                                               System.Threading.ManualResetEventSlim cancel = null)
        {
            IntPtr hwnd = ResolveWindowAt(x, y);
            if (hwnd == IntPtr.Zero)
            {
                WarnBackgroundNoWindow(x, y);
                return false;
            }

            // Convert the screen point to the target window's client coordinates —
            // that's what the mouse messages carry.
            var pt = new NativeMethods.POINT(x, y);
            NativeMethods.ScreenToClient(hwnd, ref pt);
            IntPtr lParam = MakeLParam(pt.X, pt.Y);

            uint downMsg, upMsg;
            int mk;
            ButtonMessages(button, out downMsg, out upMsg, out mk);

            int count = ClickCount(style);

            // A real double-click reaches a window as DOWN, UP, DBLCLK, UP: Windows turns the
            // second press into WM_xBUTTONDBLCLK for any window whose class asks for double-
            // clicks (CS_DBLCLKS) — a file list, an editor, most games' menus. Posting DOWN
            // twice never produces that, so a background "double click" arrived there as two
            // single clicks. The same substitution Windows makes is made here, and only for
            // the windows it would make it for.
            uint secondPress = downMsg;
            if (count > 1)
            {
                try
                {
                    if ((NativeMethods.GetClassLongValue(hwnd, NativeMethods.GCL_STYLE) & NativeMethods.CS_DBLCLKS) != 0)
                    {
                        secondPress = DoubleClickMessage(button);
                    }
                }
                catch { /* no class style to read: plain presses, as before */ }
            }

            for (int i = 0; i < count; i++)
            {
                // A move first so hover-aware controls register the pointer, then the
                // down/up pair. wParam on the down carries the "button held" flag.
                Post(hwnd, (uint)NativeMethods.WM_MOUSEMOVE, IntPtr.Zero, lParam);
                Post(hwnd, i == 1 ? secondPress : downMsg, (IntPtr)mk, lParam);
                bool cancelled = holdMilliseconds > 0 && HoldFor(holdMilliseconds, cancel);
                // The UP goes out even when a stop cut the hold short: the window must never be
                // left believing the button is still down.
                Post(hwnd, upMsg, IntPtr.Zero, lParam);
                if (cancelled) { break; }
            }
            return true;
        }

        private const int ERROR_NOT_ENOUGH_QUOTA = 1816;
        private static long _queueFullTick;
        private static long _queueFullLoggedTick;

        /// <summary>
        /// When a background click last found the window's message queue full (Environment.TickCount64; 0 =
        /// never). Read by Anti-Freeze.
        /// </summary>
        public static long LastQueueFullTick => System.Threading.Interlocked.Read(ref _queueFullTick);

        /// <summary>
        /// PostMessage, minding the answer. A window's queue holds 10,000 posted messages; a window that
        /// stops reading them (busy, loading, hung) fills it at three messages a click, and from then on
        /// every post fails. The results were ignored, so Tempo kept "clicking" into a full queue — the
        /// window chewed through thousands of stale clicks long after Stop — and nothing said so.
        /// </summary>
        private static void Post(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (NativeMethods.PostMessage(hwnd, msg, wParam, lParam)) { return; }
            if (Marshal.GetLastWin32Error() != ERROR_NOT_ENOUGH_QUOTA) { return; }
            long now = Environment.TickCount64;
            System.Threading.Interlocked.Exchange(ref _queueFullTick, now);
            if (now - System.Threading.Interlocked.Read(ref _queueFullLoggedTick) > 10000)
            {
                System.Threading.Interlocked.Exchange(ref _queueFullLoggedTick, now);
                Logger.Warn("[Clicker] the target window's message queue is full (10,000 messages) — it is not keeping up "
                            + "with background clicks; Anti-Freeze slows down, and clicks are lost until it catches up.");
            }
        }

        /// <summary>
        /// "Ignore Tempo's own window while clicking or playing a macro" (AppSettings.IgnoreOwnWindowWhileRunning),
        /// read live on the click thread; set by MainForm. While it holds, a background click at a point one of
        /// Tempo's own windows covers goes to the window underneath it — the one the point was picked on.
        ///
        /// OFF until MainForm says otherwise: a process without Tempo's window (the test harnesses) clicks its own
        /// windows on purpose, and looking through them would send those clicks to whatever lies beneath.
        /// </summary>
        public static Func<bool> SkipOwnWindows { get; set; } = () => false;

        /// <summary>
        /// A window of Tempo's own that takes its clicks on purpose — the CPS test's pad, there to measure the clicker
        /// (SelfClickGuard.WelcomeOwnInput keeps it). Never looked through. A handle, so the click thread can read it.
        /// </summary>
        public static IntPtr WelcomeWindow;

        /// <summary>
        /// The window a background click at this screen point is posted to — what Anti-Freeze watches, so it
        /// watches the window that is really being clicked.
        /// </summary>
        public static IntPtr TargetWindowAt(int x, int y) => ResolveWindowAt(x, y);

        private static long _ownWindowHeldBack;
        private static long _ownWindowHeldBackTick;

        /// <summary>Clicks the clicker held back this session because one of Tempo's own windows was at the point.</summary>
        public static long OwnWindowHeldBack => System.Threading.Interlocked.Read(ref _ownWindowHeldBack);

        /// <summary>When the last of them was held back (Environment.TickCount64); 0 = never.</summary>
        public static long OwnWindowHeldBackTick => System.Threading.Interlocked.Read(ref _ownWindowHeldBackTick);

        /// <summary>
        /// True — and counted — when a click Tempo is about to SEND at this screen point would land in one of Tempo's own
        /// windows while "Ignore Tempo's own window" is on (<see cref="SkipOwnWindows"/>): the click engine then holds it
        /// back instead of sending it. Asked on the click thread before each click's press, never between a press and
        /// its release, so a button is never left down.
        ///
        /// The guard used to act only where the click arrived (SelfClickGuard, on the window's thread): every click was
        /// sent and Tempo threw each one away. At a 1 ms interval with the pointer on Tempo's own Start button that was
        /// two thousand messages a second for the window to read and discard — painting waits until nothing else is
        /// queued, so the clicking badge that had just appeared stayed an empty grey box and the window froze — and the
        /// clicks still waiting in the queue when the run was stopped arrived after the guard had switched off and
        /// pressed whatever was under the pointer, Start included.
        /// </summary>
        public static bool HeldBackForOwnWindow(int x, int y)
        {
            bool skipOwn;
            try { skipOwn = SkipOwnWindows?.Invoke() ?? false; } catch { skipOwn = false; }
            if (!skipOwn) { return false; }
            // Where Windows would deliver it: the window at the point that takes the mouse (click-through overlays —
            // the badges, the caption bar, the second cursor's marker — are passed over, as Windows passes over them).
            IntPtr hwnd = NativeMethods.WindowFromPoint(new NativeMethods.POINT(x, y));
            if (hwnd == IntPtr.Zero) { return false; }
            // Its top-level window decides: a control of another program's inside one of Tempo's windows is Tempo's too.
            IntPtr root = GetAncestor(hwnd, GA_ROOT);
            if (!IsOwnWindow(root != IntPtr.Zero ? root : hwnd) || IsWelcome(hwnd)) { return false; }
            System.Threading.Interlocked.Increment(ref _ownWindowHeldBack);
            System.Threading.Interlocked.Exchange(ref _ownWindowHeldBackTick, Environment.TickCount64);
            return true;
        }

        /// <summary>
        /// The keyboard's <see cref="HeldBackForOwnWindow"/>: true — and counted — when a key Tempo is about to press would
        /// go to one of Tempo's own windows (it has the focus: Start was just clicked in it, say) while "Ignore Tempo's own
        /// window" is on. The CPS test's window is the exception: it counts Tempo's own presses on purpose.
        /// </summary>
        public static bool HeldBackForOwnFocus()
        {
            bool skipOwn;
            try { skipOwn = SkipOwnWindows?.Invoke() ?? false; } catch { skipOwn = false; }
            if (!skipOwn) { return false; }
            IntPtr fg = NativeMethods.GetForegroundWindow();
            if (fg == IntPtr.Zero || !IsOwnWindow(fg)) { return false; }
            IntPtr welcome = WelcomeWindow;
            if (welcome != IntPtr.Zero && GetAncestor(welcome, GA_ROOT) == fg) { return false; }
            System.Threading.Interlocked.Increment(ref _ownWindowHeldBack);
            System.Threading.Interlocked.Exchange(ref _ownWindowHeldBackTick, Environment.TickCount64);
            return true;
        }

        private const uint GA_ROOT = 2;
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

        /// <summary>
        /// Finds the window that should receive a click at a screen point: the
        /// top-level window under it, then the deepest visible, non-transparent child
        /// at that spot (so a click lands on the actual control, not just the frame).
        ///
        /// Background clicks are POSTED, and the guard that keeps a run off Tempo's own interface
        /// (SelfClickGuard) can only recognise INJECTED input by its signature — a posted message carries
        /// none. So with Tempo's window over the point (dragged there, or the point picked with Tempo on top),
        /// every background click went into Tempo's own controls: ticking boxes, switching tabs, and at
        /// 60 a second something like Delete profile soon enough. Tempo's own windows are now looked
        /// through instead, to the window the point was picked on.
        /// </summary>
        private static IntPtr ResolveWindowAt(int x, int y)
        {
            var pt = new NativeMethods.POINT(x, y);
            IntPtr hwnd = NativeMethods.WindowFromPoint(pt);
            if (hwnd == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }
            bool skipOwn;
            try { skipOwn = SkipOwnWindows?.Invoke() ?? false; } catch { skipOwn = false; }
            if (skipOwn && IsOwnWindow(hwnd) && !IsWelcome(hwnd))
            {
                hwnd = TopLevelUnderOwnAt(x, y);
                if (hwnd == IntPtr.Zero)
                {
                    return IntPtr.Zero;
                }
            }

            // Descend into child controls at the point (a few levels is plenty; guards
            // against a pathological cycle). WindowFromPoint already returns a fairly
            // deep window, but this reaches controls it can skip past.
            for (int depth = 0; depth < 8; depth++)
            {
                var cpt = new NativeMethods.POINT(x, y);
                NativeMethods.ScreenToClient(hwnd, ref cpt);
                IntPtr child = NativeMethods.ChildWindowFromPointEx(hwnd, cpt,
                    NativeMethods.CWP_SKIPINVISIBLE | NativeMethods.CWP_SKIPTRANSPARENT);
                if (child == IntPtr.Zero || child == hwnd)
                {
                    break;
                }
                hwnd = child;
            }
            return hwnd;
        }

        private static readonly uint OwnProcessId = (uint)Environment.ProcessId;

        private static bool IsOwnWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) { return false; }
            GetWindowThreadProcessId(hwnd, out uint pid);
            return pid == OwnProcessId;
        }

        private static bool IsWelcome(IntPtr hwnd)
        {
            IntPtr welcome = WelcomeWindow;
            return welcome != IntPtr.Zero && (hwnd == welcome || IsChild(welcome, hwnd));
        }

        [DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr hWnd);

        /// <summary>
        /// The window under the point once Tempo's own are taken away: the first top-level window, top of the
        /// z-order down, that is not Tempo's and that WindowFromPoint itself would stop at there — shown, not
        /// minimised, enabled, not click-through (WS_EX_TRANSPARENT, the overlays every app floats), not cloaked
        /// (a hidden Store-app frame, a window on another virtual desktop), and covering the point.
        /// </summary>
        private static IntPtr TopLevelUnderOwnAt(int x, int y)
        {
            int guard = 0;
            for (IntPtr h = GetTopWindow(IntPtr.Zero); h != IntPtr.Zero && guard < 4096; h = GetWindow(h, GW_HWNDNEXT), guard++)
            {
                if (!IsWindowVisible(h) || IsIconic(h) || !IsWindowEnabled(h) || IsOwnWindow(h)) { continue; }
                long ex = GetWindowLongPtr(h, GWL_EXSTYLE).ToInt64();
                if ((ex & WS_EX_TRANSPARENT) != 0) { continue; }
                if (DwmGetWindowAttribute(h, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) { continue; }
                if (!GetWindowRect(h, out RECT r) || x < r.Left || x >= r.Right || y < r.Top || y >= r.Bottom) { continue; }
                return h;
            }
            return IntPtr.Zero;
        }

        private const uint GW_HWNDNEXT = 2;
        private const int GWL_EXSTYLE = -20;
        private const long WS_EX_TRANSPARENT = 0x00000020;
        private const int DWMWA_CLOAKED = 14;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")] private static extern IntPtr GetTopWindow(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, out int value, int size);

        private static void ButtonMessages(MouseButtonType button, out uint down, out uint up, out int mk)
        {
            switch (button)
            {
                case MouseButtonType.Right:
                    down = (uint)NativeMethods.WM_RBUTTONDOWN; up = (uint)NativeMethods.WM_RBUTTONUP; mk = NativeMethods.MK_RBUTTON; break;
                case MouseButtonType.Middle:
                    down = (uint)NativeMethods.WM_MBUTTONDOWN; up = (uint)NativeMethods.WM_MBUTTONUP; mk = NativeMethods.MK_MBUTTON; break;
                default:
                    down = (uint)NativeMethods.WM_LBUTTONDOWN; up = (uint)NativeMethods.WM_LBUTTONUP; mk = NativeMethods.MK_LBUTTON; break;
            }
        }

        /// <summary>The WM_xBUTTONDBLCLK that Windows sends for the second press of a double-click.</summary>
        private static uint DoubleClickMessage(MouseButtonType button)
        {
            switch (button)
            {
                case MouseButtonType.Right: return (uint)NativeMethods.WM_RBUTTONDBLCLK;
                case MouseButtonType.Middle: return (uint)NativeMethods.WM_MBUTTONDBLCLK;
                default: return (uint)NativeMethods.WM_LBUTTONDBLCLK;
            }
        }

        private static IntPtr MakeLParam(int loWord, int hiWord)
        {
            return (IntPtr)((hiWord << 16) | (loWord & 0xFFFF));
        }

        private static bool _bgNoWindowWarned;

        private static void WarnBackgroundNoWindow(int x, int y)
        {
            if (_bgNoWindowWarned)
            {
                return;
            }
            _bgNoWindowWarned = true;
            try
            {
                Logger.Warn("[Clicker] background click found no window at (" + x + ", " + y + "). Pick the spot again "
                    + "over the target window, or turn off \"don't move my mouse\" to use a normal click.");
            }
            catch { }
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Wheel
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>Scrolls the mouse wheel by the given delta.</summary>
        public static void Wheel(int delta)
        {
            SendWheel(NativeMethods.MOUSEEVENTF_WHEEL, delta);
        }

        /// <summary>Tilts the wheel by the given delta: a horizontal scroll, positive to the right.</summary>
        public static void HWheel(int delta)
        {
            SendWheel(NativeMethods.MOUSEEVENTF_HWHEEL, delta);
        }

        private static void SendWheel(uint flag, int delta)
        {
            var inputs = new NativeMethods.INPUT[1];
            inputs[0].type = NativeMethods.INPUT_MOUSE;
            inputs[0].U.mi = new NativeMethods.MOUSEINPUT
            {
                dx = 0,
                dy = 0,
                mouseData = unchecked((uint)delta),
                dwFlags = flag,
                time = 0,
                dwExtraInfo = CurrentExtraInfo
            };

            uint sent = SendCounted(1, inputs, InputStructSize);
            if (sent == 0)
            {
                NativeMethods.mouse_event(flag, 0, 0, unchecked((uint)delta), CurrentExtraInfo);
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Keyboard
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>Presses a key down (does not release it).</summary>
        public static void KeyDown(int virtualKey)
        {
            SendKey((ushort)virtualKey, keyUp: false);
        }

        /// <summary>Releases a key.</summary>
        public static void KeyUp(int virtualKey)
        {
            SendKey((ushort)virtualKey, keyUp: true);
        }

        /// <summary>
        /// Presses or releases the key at a keyboard POSITION, by its scan code, whatever the layout
        /// prints on it. <see cref="KeyDown"/> goes by the letter: on a French AZERTY keyboard the
        /// letter W sits where QWERTY has Z, so "press W" pressed the wrong key for a game that steers
        /// by position (most read scan codes), and Windows hands a game reading letters the one the
        /// layout puts at that position, Z — the French forward key.
        /// </summary>
        public static void KeyAtPosition(int scanCode, bool down, bool extended = false)
        {
            uint flags = NativeMethods.KEYEVENTF_SCANCODE | (down ? 0u : NativeMethods.KEYEVENTF_KEYUP);
            if (extended) { flags |= NativeMethods.KEYEVENTF_EXTENDEDKEY; }
            var inputs = new NativeMethods.INPUT[1];
            inputs[0].type = NativeMethods.INPUT_KEYBOARD;
            inputs[0].U.ki = new NativeMethods.KEYBDINPUT
            {
                wVk = 0,
                wScan = (ushort)scanCode,
                dwFlags = flags,
                time = 0,
                dwExtraInfo = CurrentExtraInfo
            };
            if (SendCounted(1, inputs, InputStructSize) == 0)
            {
                WarnKeyboardBlocked();
            }
        }

        /// <summary>
        /// Presses and releases a key as a single batched SendInput call (no
        /// blocking sleep between events).
        /// </summary>
        public static void KeyPress(int virtualKey)
        {
            ushort vk = (ushort)virtualKey;

            var inputs = new NativeMethods.INPUT[2];
            inputs[0].type = NativeMethods.INPUT_KEYBOARD;
            inputs[0].U.ki = BuildKeyInput(vk, keyUp: false);
            inputs[1].type = NativeMethods.INPUT_KEYBOARD;
            inputs[1].U.ki = BuildKeyInput(vk, keyUp: true);

            // Checked like every other keyboard send: a rejected press was the one case the
            // "keyboard input is being blocked" warning could never explain.
            if (SendCounted(2, inputs, InputStructSize) == 0)
            {
                WarnKeyboardBlocked();
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Internals
        // ─────────────────────────────────────────────────────────────────────

        private static int ClickCount(ClickStyle style)
        {
            switch (style)
            {
                case ClickStyle.Single: return 1;
                case ClickStyle.Double: return 2;
                case ClickStyle.Triple: return 3;
                case ClickStyle.Quadruple: return 4;
                default: return 1;
            }
        }

        /// <summary>
        /// Attempts an absolute SendInput move. Returns true on success.
        /// </summary>
        private static bool TrySendAbsoluteMove(int x, int y)
        {
            if (!TryBuildAbsoluteMove(x, y, out NativeMethods.INPUT input))
            {
                return false;
            }

            var inputs = new NativeMethods.INPUT[] { input };
            uint sent = SendCounted(1, inputs, InputStructSize);
            return sent != 0;
        }

        /// <summary>
        /// Builds the INPUT record for an absolute move across the virtual desktop
        /// at the given screen coordinate. Returns false only when the virtual
        /// desktop is degenerate.
        /// </summary>
        private static bool TryBuildAbsoluteMove(int x, int y, out NativeMethods.INPUT input)
        {
            int vWidth = ScreenGeometry.VirtualWidth;
            int vHeight = ScreenGeometry.VirtualHeight;

            if (vWidth < 2 || vHeight < 2)
            {
                input = default;
                return false;
            }

            // Normalise (left/top, right/bottom) → (0, 0)..(65535, 65535).
            long nx = ((long)(x - ScreenGeometry.VirtualLeft) * 65535L) / (vWidth - 1);
            long ny = ((long)(y - ScreenGeometry.VirtualTop) * 65535L) / (vHeight - 1);

            if (nx < 0) nx = 0;
            if (ny < 0) ny = 0;
            if (nx > 65535) nx = 65535;
            if (ny > 65535) ny = 65535;

            input = new NativeMethods.INPUT
            {
                type = NativeMethods.INPUT_MOUSE,
                U = new NativeMethods.InputUnion
                {
                    mi = new NativeMethods.MOUSEINPUT
                    {
                        dx = (int)nx,
                        dy = (int)ny,
                        mouseData = 0,
                        dwFlags = NativeMethods.MOUSEEVENTF_MOVE
                                | NativeMethods.MOUSEEVENTF_ABSOLUTE
                                | NativeMethods.MOUSEEVENTF_VIRTUALDESK,
                        time = 0,
                        dwExtraInfo = CurrentExtraInfo
                    }
                }
            };

            return true;
        }

        private static NativeMethods.INPUT MakeButton(uint flag)
        {
            return new NativeMethods.INPUT
            {
                type = NativeMethods.INPUT_MOUSE,
                U = new NativeMethods.InputUnion
                {
                    mi = new NativeMethods.MOUSEINPUT
                    {
                        dx = 0,
                        dy = 0,
                        mouseData = 0,
                        dwFlags = flag,
                        time = 0,
                        dwExtraInfo = CurrentExtraInfo
                    }
                }
            };
        }

        private static void SendButton(MouseButtonType button, bool down)
        {
            uint flag = ButtonFlag(button, down);

            var inputs = new NativeMethods.INPUT[] { MakeButton(flag) };
            uint sent = SendCounted(1, inputs, InputStructSize);
            if (sent == 0)
            {
                NativeMethods.mouse_event(flag, 0, 0, 0, CurrentExtraInfo);
            }
        }

        private static void SendKey(ushort virtualKey, bool keyUp)
        {
            var inputs = new NativeMethods.INPUT[1];
            inputs[0].type = NativeMethods.INPUT_KEYBOARD;
            inputs[0].U.ki = BuildKeyInput(virtualKey, keyUp);

            uint sent = SendCounted(1, inputs, InputStructSize);
            if (sent == 0)
            {
                WarnKeyboardBlocked();
            }
        }

        private static bool _keyBlockedWarned;

        /// <summary>
        /// Logs, once per session, when a keyboard SendInput is rejected (returns 0).
        /// The usual cause is UI Privilege Isolation: an elevated / anti-cheat-protected
        /// game only accepts synthetic input from an equally-elevated process, so keys
        /// from a normal-user Tempo are dropped. Surfacing it makes the "macro does
        /// nothing in this game" case diagnosable from the log instead of a silent no-op.
        /// </summary>
        private static void WarnKeyboardBlocked()
        {
            if (_keyBlockedWarned)
            {
                return;
            }
            _keyBlockedWarned = true;
            try
            {
                Logger.Warn("[Clicker] keyboard SendInput was blocked (returned 0). The target window is "
                    + "likely elevated/anti-cheat protected — run Tempo as administrator so its "
                    + "integrity level matches the game, or use borderless-windowed mode.");
            }
            catch { /* logging is best effort */ }
        }

        /// <summary>
        /// Builds a KEYBDINPUT for one key transition, sent as a hardware SCAN CODE so
        /// games that read the keyboard through DirectInput / Raw Input (which look at
        /// scan codes, not virtual keys) actually receive WASD, arrows and every other
        /// movement key. The virtual key is mapped to its scan code with MapVirtualKey;
        /// extended keys (arrows, right-Ctrl/Alt, nav cluster, etc.) still get
        /// KEYEVENTF_EXTENDEDKEY so the OS prefixes the 0xE0 byte and they don't replay
        /// as the numpad equivalent. If a key has no scan code (some media / browser
        /// virtual keys) it falls back to sending the virtual key directly, which is
        /// how it worked before — those keys aren't used for game movement anyway.
        /// </summary>
        private static NativeMethods.KEYBDINPUT BuildKeyInput(ushort virtualKey, bool keyUp)
        {
            uint flags = keyUp ? NativeMethods.KEYEVENTF_KEYUP : 0u;
            if (IsExtendedKey(virtualKey))
            {
                flags |= NativeMethods.KEYEVENTF_EXTENDEDKEY;
            }

            ushort scan = (ushort)NativeMethods.MapVirtualKey(virtualKey, NativeMethods.MAPVK_VK_TO_VSC);
            if (scan != 0)
            {
                // Scan-code path: wVk is ignored by the OS when KEYEVENTF_SCANCODE is set,
                // so send 0 for it — this is the "real hardware key" form games respond to.
                flags |= NativeMethods.KEYEVENTF_SCANCODE;
                return new NativeMethods.KEYBDINPUT
                {
                    wVk = 0,
                    wScan = scan,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = CurrentExtraInfo
                };
            }

            // Fallback: no scan code available — send the virtual key as before.
            return new NativeMethods.KEYBDINPUT
            {
                wVk = virtualKey,
                wScan = 0,
                dwFlags = flags,
                time = 0,
                dwExtraInfo = CurrentExtraInfo
            };
        }

        // Keys that live in the "extended" block of the keyboard. They need the
        // KEYEVENTF_EXTENDEDKEY flag or they replay as the wrong key (e.g. an arrow
        // turns into a numpad digit, or right-Ctrl behaves like left-Ctrl).
        private static bool IsExtendedKey(ushort vk)
        {
            switch (vk)
            {
                case 0xA3: // VK_RCONTROL
                case 0xA5: // VK_RMENU (right Alt / AltGr)
                case 0x21: // VK_PRIOR (Page Up)
                case 0x22: // VK_NEXT (Page Down)
                case 0x23: // VK_END
                case 0x24: // VK_HOME
                case 0x25: // VK_LEFT
                case 0x26: // VK_UP
                case 0x27: // VK_RIGHT
                case 0x28: // VK_DOWN
                case 0x2D: // VK_INSERT
                case 0x2E: // VK_DELETE
                case 0x2C: // VK_SNAPSHOT (Print Screen)
                case 0x90: // VK_NUMLOCK
                case 0x6F: // VK_DIVIDE (numpad /)
                case 0x5B: // VK_LWIN
                case 0x5C: // VK_RWIN
                case 0x5D: // VK_APPS (menu key)
                    return true;
                default:
                    return false;
            }
        }

        private static uint ButtonFlag(MouseButtonType button, bool down)
        {
            switch (button)
            {
                case MouseButtonType.Left:
                    return down ? NativeMethods.MOUSEEVENTF_LEFTDOWN : NativeMethods.MOUSEEVENTF_LEFTUP;
                case MouseButtonType.Right:
                    return down ? NativeMethods.MOUSEEVENTF_RIGHTDOWN : NativeMethods.MOUSEEVENTF_RIGHTUP;
                case MouseButtonType.Middle:
                    return down ? NativeMethods.MOUSEEVENTF_MIDDLEDOWN : NativeMethods.MOUSEEVENTF_MIDDLEUP;
                default:
                    return down ? NativeMethods.MOUSEEVENTF_LEFTDOWN : NativeMethods.MOUSEEVENTF_LEFTUP;
            }
        }
    }
}

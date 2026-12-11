using System;
using System.Runtime.InteropServices;
using AutoClicker.Native;
using AutoClicker.Utils;

namespace AutoClicker.Engine
{
    /// <summary>
    /// Full speed while something runs — and Windows' own power management the rest of the time.
    ///
    /// Windows gives each process a Quality of Service level from its window's state: in focus = High,
    /// visible = Medium, minimized or fully covered = Low, and on battery Low means the most efficient CPU
    /// frequency and the efficient cores of a hybrid CPU (Microsoft Learn, "Quality of Service"). Tempo's runs
    /// happen exactly there: in the tray behind a game, or minimized ("Minimise window during macro record &
    /// playback" is on by default). On a laptop on battery the click thread was moved to slow cores at low
    /// clocks, and Windows 11 also stops honouring the timer resolution of a minimized or hidden window, so
    /// every hold and short wait not on the high-resolution timer was rounded up to ~15.6 ms.
    ///
    /// So for the length of a run Tempo tags itself HighQoS and asks for its timer requests to be honoured
    /// even while hidden (SetProcessInformation, ProcessPowerThrottling, EXECUTION_SPEED and
    /// IGNORE_TIMER_RESOLUTION switched OFF), and holds the 1 ms timer resolution. Between runs both are
    /// handed back — "let the system decide" and no timer request — instead of the 1 ms request Tempo used to
    /// hold for its whole life, which kept a laptop's timer firing a thousand times a second while Tempo sat
    /// in the tray doing nothing (and, before Windows 10 2004, for every other program too).
    /// </summary>
    internal static class RunQos
    {
        private static readonly object Sync = new object();
        private static bool _fullSpeed;
        private static bool _timerHeld;
        private static string _state = "Windows decides (idle)";

        /// <summary>True while a run holds full speed.</summary>
        public static bool FullSpeed { get { lock (Sync) { return _fullSpeed; } } }

        /// <summary>What was asked of Windows, for Live debug.</summary>
        public static string Describe() { lock (Sync) { return _state + _awakeState; } }

        /// <summary>
        /// Full speed on (something runs) or off (nothing does). Idempotent and cheap while unchanged, so it
        /// can be called on every busy-state change and every status tick.
        /// </summary>
        public static void SetRunning(bool running)
        {
            lock (Sync)
            {
                if (running == _fullSpeed) { return; }
                _fullSpeed = running;
                if (running)
                {
                    string qos = ApplyThrottling(highQos: true);
                    _timerHeld = BeginTimer();
                    _state = "full speed while running — " + qos + (_timerHeld ? ", 1 ms timer held" : ", timer request refused");
                }
                else
                {
                    if (_timerHeld) { EndTimer(); _timerHeld = false; }
                    string qos = ApplyThrottling(highQos: false);
                    _state = "Windows decides (idle) — " + qos;
                }
                // Every run said both lines again, word for word: a third of the log on a day of short runs (2026-11-14,
                // 64 of 368 lines). Each state is written to the file once a session; Live debug still sees every one.
                Logger.InfoIfChanged(running ? "perf.run" : "perf.idle", "[perf] " + _state + ".");
            }
        }

        // ── the process's power throttling ──────────────────────────────────────────────────────────

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_POWER_THROTTLING_STATE
        {
            public uint Version, ControlMask, StateMask;
        }

        private const int ProcessPowerThrottling = 4;   // PROCESS_INFORMATION_CLASS
        private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
        private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;
        private const uint PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION = 0x4;   // Windows 11

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PROCESS_POWER_THROTTLING_STATE info, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessInformation(IntPtr process, int infoClass, ref PROCESS_POWER_THROTTLING_STATE info, uint size);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        /// <summary>
        /// HighQoS: ControlMask names the features, StateMask 0 switches them OFF ("never throttle these").
        /// Idle: both masks 0 — "let the system manage all power throttling". Windows 10 does not know the
        /// timer-resolution feature and refuses the call, so it is retried with execution speed alone.
        /// </summary>
        private static string ApplyThrottling(bool highQos)
        {
            try
            {
                if (!highQos)
                {
                    return Set(0) ? "power throttling handed back to Windows" : "could not hand power throttling back";
                }
                if (Set(PROCESS_POWER_THROTTLING_EXECUTION_SPEED | PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION))
                {
                    return "HighQoS, timer kept when hidden";
                }
                return Set(PROCESS_POWER_THROTTLING_EXECUTION_SPEED) ? "HighQoS" : "power throttling unchanged (refused)";
            }
            catch (EntryPointNotFoundException)
            {
                return "power throttling not available on this Windows";
            }
        }

        private static bool Set(uint controlMask)
        {
            var s = new PROCESS_POWER_THROTTLING_STATE
            {
                Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = controlMask,
                StateMask = 0,
            };
            return SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref s, (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
        }

        /// <summary>For the tests: the masks Windows holds for Tempo now (control, state), or null.</summary>
        internal static (uint Control, uint State)? ReadThrottling()
        {
            try
            {
                var s = new PROCESS_POWER_THROTTLING_STATE { Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION };
                return GetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref s, (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>())
                    ? (s.ControlMask, s.StateMask)
                    : ((uint, uint)?)null;
            }
            catch { return null; }
        }

        // ── the timer resolution ────────────────────────────────────────────────────────────────────

        private static bool BeginTimer()
        {
            try { return NativeMethods.timeBeginPeriod(1) == NativeMethods.TIMERR_NOERROR; }
            catch { return false; }
        }

        private static void EndTimer()
        {
            try { NativeMethods.timeEndPeriod(1); } catch { }
        }

        // ── the PC kept awake through a run (round 61) ──────────────────────────────────────────────
        //
        // Windows' sleep timer counts keyboard and mouse input. A run in front keeps resetting it (its own clicks and keys
        // are input), but clicks sent to a window in the background are not, and neither is a macro's long wait: a PC
        // that went to sleep in the middle of an AFK run ended it, and nothing said why. So while the clicker runs or a
        // macro plays, Tempo asks Windows not to sleep — a power request, listed under Tempo with its reason in
        // "powercfg /requests"; the screen is left to its own timer — and lets go the moment nothing runs. A request,
        // not SetThreadExecutionState: that one belongs to the thread that made it and ends with it.

        private static IntPtr _awakeRequest;
        private static bool _awake;
        private static string _awakeState = "";

        /// <summary>Test seam: stands in for the power request (a harness must not keep the PC awake). Tempo never sets it.</summary>
        internal static Func<bool, bool> KeepAwakeForTest;

        /// <summary>True while Windows is asked to keep the PC awake for a run.</summary>
        public static bool KeepingAwake { get { lock (Sync) { return _awake; } } }

        /// <summary>
        /// Keeps the PC awake (a clicker run or a macro is going) or lets it sleep again. Idempotent and cheap while unchanged.
        /// </summary>
        public static void SetKeepAwake(bool keep, string what)
        {
            lock (Sync)
            {
                if (keep == _awake) { return; }
                bool ok;
                if (KeepAwakeForTest != null) { ok = KeepAwakeForTest(keep); }
                else { ok = keep ? RequestAwake() : ReleaseAwake(); }
                if (!ok && keep)
                {
                    Logger.InfoIfChanged("perf.awake", "[perf] Windows refused to keep the PC awake for the run (" + what + ").");
                    return;
                }
                _awake = keep;
                _awakeState = keep ? ", the PC kept awake (" + what + ")" : "";
                // A key each, as SetRunning's: each line reaches the file once a session, Live debug sees every one.
                if (keep)
                {
                    Logger.InfoIfChanged("perf.awake.on", "[perf] keeping the PC awake while " + what
                                         + " — Windows' sleep timer doesn't count clicks sent to a window in the background.");
                }
                else
                {
                    Logger.InfoIfChanged("perf.awake.off", "[perf] the PC may sleep again: nothing runs.");
                }
            }
        }

        /// <summary>", the PC kept awake (the clicker runs)" while it is, "" otherwise — for Live debug.</summary>
        public static string DescribeAwake() { lock (Sync) { return _awakeState; } }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct REASON_CONTEXT
        {
            public uint Version;
            public uint Flags;
            [MarshalAs(UnmanagedType.LPWStr)] public string SimpleReasonString;
        }

        private const uint POWER_REQUEST_CONTEXT_VERSION = 0;
        private const uint POWER_REQUEST_CONTEXT_SIMPLE_STRING = 0x1;
        private const int PowerRequestSystemRequired = 1;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr PowerCreateRequest(ref REASON_CONTEXT context);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool PowerSetRequest(IntPtr request, int type);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool PowerClearRequest(IntPtr request, int type);

        private static bool RequestAwake()
        {
            try
            {
                if (_awakeRequest == IntPtr.Zero || _awakeRequest == new IntPtr(-1))
                {
                    var reason = new REASON_CONTEXT
                    {
                        Version = POWER_REQUEST_CONTEXT_VERSION,
                        Flags = POWER_REQUEST_CONTEXT_SIMPLE_STRING,
                        SimpleReasonString = "Tempo: a clicker run or a macro is playing"
                    };
                    _awakeRequest = PowerCreateRequest(ref reason);
                    if (_awakeRequest == IntPtr.Zero || _awakeRequest == new IntPtr(-1)) { _awakeRequest = IntPtr.Zero; return false; }
                }
                return PowerSetRequest(_awakeRequest, PowerRequestSystemRequired);
            }
            catch { return false; }
        }

        private static bool ReleaseAwake()
        {
            try { return _awakeRequest == IntPtr.Zero || PowerClearRequest(_awakeRequest, PowerRequestSystemRequired); }
            catch { return true; }
        }
    }
}

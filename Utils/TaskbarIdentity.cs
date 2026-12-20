using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AutoClicker.Utils
{
    /// <summary>
    /// Lets Tempo's taskbar button PLAY an animated custom logo (round 39b: "need icon applied gif instead of one frame").
    ///
    /// Windows draws the button of a program that has a Start-menu shortcut with the SHORTCUT's icon and passes the
    /// window's own icon (WM_SETICON) over — so AnimatedLogo's frames reached the title bar and the tray while the taskbar
    /// held a still. A window carrying an AppUserModelID of its own, one no shortcut carries, is drawn with the window's
    /// icon, frame by frame. Measured on this PC with a stand-in program that has a Start-menu shortcut
    /// (scratchpad/traysnap, anim / animlnk2): no ID → the shortcut's icon, still; an ID of its own → the window's icon,
    /// animating, also when the program was started THROUGH the shortcut and with a relaunch command and name set (what
    /// "Pin to taskbar" uses); the ID taken away → the shortcut's icon again. A relaunch ICON wins over the window's icon
    /// again, so none is set.
    ///
    /// Taskbar pins: a pin made from the Start menu (or before this) knows Tempo by its exe path, and a window with an ID
    /// of its own no longer groups with it — a second Tempo button beside the pin. So while such a pin exists the windows
    /// keep the exe's identity (the pin's picture: the still logo ShellLogo gives it); a pin that carries Tempo's own ID
    /// (made from the running button) groups with the windows either way, and Windows draws pinned buttons from the pin.
    /// The pins folder is watched, so pinning or unpinning while Tempo runs switches at once. Nothing is needed at exit:
    /// each window's properties are cleared as it is destroyed.
    ///
    /// EVERY window, not only the main ones (round 42). WinForms puts a form on the taskbar unless ShowInTaskbar is false —
    /// owned dialogs too (WS_EX_APPWINDOW) — and only the main window, a tab in its own window and the update dialog
    /// followed the ID. About (where the logo is chosen), Live debug, the Recycle bin, the macro editors… kept the exe's
    /// identity, and Windows drew them as a second app beside the first (the user's screenshot, 2026-11-22: two Tempo
    /// buttons while About was open). A CBT hook on the UI thread (<see cref="WatchThisThread"/>) now sees every window as
    /// it is made, before it can show, and one that can reach the taskbar — WS_EX_APPWINDOW, or unowned and not a tool
    /// window — takes the same identity as the main window, whichever that is. A test that builds Tempo's windows inside
    /// another program leaves them alone: they are not Tempo, and must not join its button.
    ///
    /// AN ID PER LOGO (round 68, the user's screenshot 2026-12-12: the button kept the galaxy built into TempoClicker.exe
    /// after a new logo was chosen, twice). Windows had LEARNED the ID: its taskbar's app cache
    /// (%LOCALAPPDATA%\Microsoft\Windows\Caches\{3DA71D5A-…}.db) tied "Tempo.TempoClicker" to the Start-menu shortcut
    /// Tempo.lnk with the relaunch command's program as its picture (FeatureUsage\ShowJumpView held the ID: the button's
    /// jump list had been opened once). From then on every button under that ID wore that picture and nothing else —
    /// measured with a stand-in window carrying the ID: its own icon, a relaunch icon, a fresh button (ITaskbarList
    /// DeleteTab/AddTab) all still showed the galaxy, while the same window under any other ID showed its icon and followed
    /// every change. So the ID now names the logo: "Tempo.TempoClicker" with Tempo's own icon, ".L" + a tag of the logo's
    /// picture and of when it was chosen for a custom one (the same from one start to the next; chosen again, even the same
    /// picture, a new one). A new logo is a new ID Windows has never learned, and the window moves to it at once (Windows
    /// regroups it: one button, the new picture — measured: green, yellow, green again, and a change made while hidden).
    /// A still logo is also handed over as the RELAUNCH ICON (the file ShellLogo gives the shortcuts), the picture Windows
    /// keeps should it learn that ID too; a logo that plays has none, so its frames reach the button as before (a relaunch
    /// icon would freeze it on one).
    /// </summary>
    public static class TaskbarIdentity
    {
        /// <summary>
        /// The ID Tempo's windows carry with Tempo's own icon; a custom logo's is this + ".L" + a tag of its picture and of
        /// when it was chosen. No shortcut of Tempo's carries any of them (ShellLogo never sets one); a pin made from the
        /// running button does.
        /// </summary>
        public const string AppId = "Tempo.TempoClicker";

        private static readonly object Gate = new object();
        private static Task<bool> _check;
        private static volatile bool _useOwnId = true;
        private static volatile string _status = "not checked yet";
        private static string _lastLogged;
        private static SynchronizationContext _ui;
        private static readonly List<Form> Forms = new List<Form>();           // UI thread only
        // Windows with the ID set, and what they carry (Face.Key: the ID and the relaunch icon) — under Gate.
        private static readonly Dictionary<IntPtr, string> Carrying = new Dictionary<IntPtr, string>();
        private static readonly HashSet<IntPtr> Seen = new HashSet<IntPtr>();     // taskbar-able windows the hook saw made (under Gate)

        /// <summary>What Tempo's windows carry on the taskbar: the ID, the still picture handed over with it (or null), and a line saying which.</summary>
        private sealed class Face
        {
            public readonly string Id, Icon, What;
            public Face(string id, string icon, string what) { Id = id; Icon = icon; What = what; }
            public string Key => Id + "|" + Icon;
        }

        private static volatile Face _face;          // worked out off the UI thread (the logo's icon file); null until then
        private static volatile string _pinnedId;    // the ID a pin made from the running button carries, if there is one
        private static readonly object FaceGate = new object();
        private static string _lastFaceLogged;
        private static FileSystemWatcher _watcher;
        private static System.Threading.Timer _debounce;

        /// <summary>For the harnesses: another pins folder and another exe than this one.</summary>
        public static string PinsFolderForTest;
        public static string ExeForTest;

        /// <summary>
        /// For the harnesses: an ID of their own — never Tempo's, so a test's windows cannot join the running Tempo's
        /// button — and leave to act inside another program (otherwise Follow and WatchThisThread do nothing there).
        /// </summary>
        public static string IdForTest;
        public static bool WhenHostedForTest;

        private static string BaseId => IdForTest ?? AppId;
        private static string DisplayName => IdForTest == null ? "Tempo" : "Tempo test";

        /// <summary>How many of Tempo's windows carry the ID now (Live debug, the harnesses).</summary>
        public static int WindowsCarrying { get { lock (Gate) { return Carrying.Count; } } }

        /// <summary>The ID the windows carry now (or would, before the first one): for Live debug and the harnesses.</summary>
        public static string CurrentId => Wanted(wait: false)?.Id;

        /// <summary>The relaunch icon handed over with it, or null (Tempo's windows on the exe's identity, or a logo that plays).</summary>
        public static string CurrentIcon => Wanted(wait: false)?.Icon;

        /// <summary>Running inside another program — a test that builds Tempo's windows — rather than as Tempo.</summary>
        private static bool HostedElsewhere
        {
            get
            {
                if (WhenHostedForTest) { return false; }
                try
                {
                    System.Reflection.Assembly entry = System.Reflection.Assembly.GetEntryAssembly();
                    return entry != null && entry != typeof(TaskbarIdentity).Assembly;
                }
                catch { return false; }
            }
        }

        /// <summary>One line for Live debug and the log.</summary>
        public static string Status => _status;

        /// <summary>Live debug: the decision, what the button wears, under which ID, and how many windows carry it.</summary>
        public static string Describe()
        {
            Face f = Wanted(wait: false);
            string face = f == null ? "the exe's identity (no ID of Tempo's own)"
                                    : f.What + " · ID " + f.Id + (f.Icon != null ? " · picture " + Path.GetFileName(IconFile(f.Icon)) : "");
            return _status + " · " + face + " · " + WindowsCarrying + " window(s) carry it";
        }

        /// <summary>Whether Tempo's windows carry their own ID now (the logo plays on the button).</summary>
        public static bool UsingOwnId => _useOwnId;

        private static string PinsFolder => PinsFolderForTest ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar");

        private static string Exe => ExeForTest ?? Environment.ProcessPath ?? "";

        /// <summary>
        /// Looks at the taskbar pins and works out the logo's ID off the UI thread, early, so the first window has the
        /// answer waiting (and never moves to another ID a moment after it shows).
        /// </summary>
        public static void BeginCheck()
        {
            lock (Gate)
            {
                if (_check == null)
                {
                    _check = Task.Run(() =>
                    {
                        bool own = Decide("start-up");
                        RefreshFace("start-up");
                        return own;
                    });
                }
            }
        }

        /// <summary>
        /// The logo changed (or its animation): works the ID and picture out again off the UI thread and moves every
        /// window carrying the old one over. Windows regroups them under the new ID — one button, the new picture.
        /// </summary>
        public static void RefreshSoon(string why)
        {
            try { Task.Run(() => RefreshFace(why)); }
            catch (Exception ex) { Logger.Swallow("TaskbarIdentity.RefreshSoon", ex); }
        }

        private static void RefreshFace(string why)
        {
            Face now, before;
            lock (FaceGate)
            {
                try { now = ComputeFace(); }
                catch (Exception ex) { Logger.Swallow("TaskbarIdentity.Face", ex); return; }
                before = _face;
                _face = now;
            }
            string line = now.What + " — ID " + now.Id;
            if (!string.Equals(line, _lastFaceLogged, StringComparison.Ordinal))
            {
                _lastFaceLogged = line;
                Logger.Info("[Icon] taskbar button: " + line + " (" + why + ").");
            }
            if (before != null && string.Equals(before.Key, now.Key, StringComparison.Ordinal)) { return; }
            ReapplySoon();
        }

        /// <summary>
        /// The ID and picture for the logo on disk now. Tempo's own icon: the base ID, the exe's icon. A custom logo: the
        /// base ID + ".L" + the hash in its icon file's name (ShellLogo's file — the one the shortcuts wear), and that file
        /// as the relaunch icon unless the logo plays. Any thread; reads files.
        /// </summary>
        private static Face ComputeFace()
        {
            string exe = Exe;
            var own = new Face(BaseId, exe.Length > 0 ? exe + ",0" : null, "Tempo's own icon");
            string logo = null;
            try { logo = CustomLogo.GetPath(); } catch { }
            if (string.IsNullOrEmpty(logo)) { return own; }
            string file = ShellLogo.KeepIcon(AppIcon.CustomLogoIcoBytes(logo));
            if (file == null) { return own; }   // a logo that cannot be made into an icon: the windows wear Tempo's own too
            // Named after the picture AND the choice of it (the logo file is written anew each time one is chosen): the same
            // logo keeps its ID from one start to the next, and choosing it again is a NEW one — the way out, should Windows
            // ever tie one of these to a picture of its own as it did "Tempo.TempoClicker".
            string name = Path.GetFileNameWithoutExtension(file);
            long chosen = 0;
            try { chosen = File.GetLastWriteTimeUtc(logo).Ticks; } catch { }
            string tag = Tag(name.Substring(name.LastIndexOf('-') + 1) + "|" + chosen);
            bool plays = AnimatedLogo.CanAnimate(logo);
            return plays
                ? new Face(BaseId + ".L" + tag, null, "the logo's own ID — it plays on the button (no relaunch icon)")
                : new Face(BaseId + ".L" + tag, file + ",0", "the logo's own ID — its picture on the button");
        }

        /// <summary>12 hex characters naming <paramref name="s"/>.</summary>
        private static string Tag(string s) =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s)), 0, 6).ToLowerInvariant();

        /// <summary>
        /// What the windows should carry now: nothing while a pin made from the Start menu holds Tempo (the exe's
        /// identity), the pin's own ID while one made from the running button does, otherwise the logo's.
        /// </summary>
        private static Face Wanted(bool wait = true)
        {
            bool own;
            if (wait) { own = Decision(); }
            else
            {
                Task<bool> t;
                lock (Gate) { t = _check; }
                own = t != null && t.IsCompleted ? t.Result : _useOwnId;
            }
            if (!own) { return null; }
            Face f = _face ?? new Face(BaseId, null, "Tempo's own ID (the logo not read yet)");
            string pin = _pinnedId;
            return pin != null && !string.Equals(pin, f.Id, StringComparison.OrdinalIgnoreCase)
                ? new Face(pin, f.Icon, "the pin's ID (a pin made from the running button: Windows draws the pin's picture)")
                : f;
        }

        /// <summary>The file part of a "path,index" icon resource.</summary>
        private static string IconFile(string resource)
        {
            if (string.IsNullOrEmpty(resource)) { return ""; }
            int comma = resource.LastIndexOf(',');
            return comma > 0 ? resource.Substring(0, comma) : resource;
        }

        /// <summary>
        /// Gives <paramref name="form"/> Tempo's own taskbar identity whenever its window exists (and takes it away as
        /// the window goes), while no Start-menu-made pin holds Tempo. Call on the UI thread, before or after the handle.
        /// </summary>
        public static void Follow(Form form)
        {
            if (form == null || HostedElsewhere) { return; }
            if (_ui == null) { _ui = SynchronizationContext.Current; }
            WatchThisThread();
            if (Forms.Contains(form)) { return; }   // a second call would hook the events twice
            Forms.Add(form);
            form.HandleCreated += OnHandleCreated;
            form.HandleDestroyed += OnHandleDestroyed;
            form.Disposed += (s, e) => Forms.Remove(form);
            if (form.IsHandleCreated) { Apply(form.Handle); }
        }

        private static void OnHandleCreated(object sender, EventArgs e)
        {
            if (sender is Form f) { Apply(f.Handle); }
        }

        private static void OnHandleDestroyed(object sender, EventArgs e)
        {
            if (sender is Form f && f.IsHandleCreated) { Forget(f.Handle); }
        }

        /// <summary>
        /// Puts what the windows should carry now on <paramref name="h"/> — the ID, the relaunch command, name and icon —
        /// or takes it off. Nothing when it already carries exactly that (a window is moved to a new ID only when the
        /// logo, or the pins, changed).
        /// </summary>
        private static void Apply(IntPtr h)
        {
            if (h == IntPtr.Zero) { return; }
            try
            {
                Face want = Wanted();
                string has;
                lock (Gate) { Carrying.TryGetValue(h, out has); }
                if (string.Equals(want?.Key, has, StringComparison.Ordinal)) { return; }
                if (want != null)
                {
                    if (SetProps(h, want)) { lock (Gate) { Carrying[h] = want.Key; } }
                }
                else
                {
                    SetProps(h, null);
                    lock (Gate) { Carrying.Remove(h); }
                }
            }
            catch (Exception ex) { Logger.Swallow("TaskbarIdentity.Apply", ex); }
        }

        /// <summary>A window going: its properties are cleared while it still exists (the shell keeps them until emptied).</summary>
        private static void Forget(IntPtr h)
        {
            bool carried;
            lock (Gate)
            {
                Seen.Remove(h);
                carried = Carrying.Remove(h);
            }
            if (carried) { SetProps(h, null); }
        }

        /// <summary>Every window that follows the ID or that the hook saw made gets what it should carry now (on the UI thread).</summary>
        private static void ReapplySoon()
        {
            SynchronizationContext ui = _ui;
            if (ui == null) { return; }   // no window yet: each one takes the answer as it is made
            ui.Post(_ =>
            {
                foreach (Form f in Forms.ToArray())
                {
                    if (f != null && !f.IsDisposed && f.IsHandleCreated) { Apply(f.Handle); }
                }
                // And every other window the hook saw made: a dialog left on the exe's identity, or carrying an older ID
                // than the main window, is the second button all over again.
                IntPtr[] seen;
                lock (Gate)
                {
                    seen = new IntPtr[Seen.Count];
                    Seen.CopyTo(seen);
                }
                foreach (IntPtr h in seen)
                {
                    if (IsWindow(h)) { Apply(h); }
                    else { lock (Gate) { Seen.Remove(h); Carrying.Remove(h); } }
                }
            }, null);
        }

        // ── Every window the UI thread makes (round 42) ─────────────────────────────────────────────────────────────

        private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
        private static readonly HookProc CbtHook = OnCbt;   // a static field: the hook outlives any local
        [ThreadStatic] private static IntPtr t_hook;

        private const int WH_CBT = 5, HCBT_CREATEWND = 3, HCBT_DESTROYWND = 4;
        private const int WS_CHILD = 0x40000000, WS_EX_TOOLWINDOW = 0x00000080, WS_EX_APPWINDOW = 0x00040000;

        [StructLayout(LayoutKind.Sequential)]
        private struct CreateStruct
        {
            public IntPtr CreateParams, Instance, Menu, Parent;
            public int Cy, Cx, Y, X, Style;
            public IntPtr Name, Class;
            public int ExStyle;
        }

        [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, HookProc fn, IntPtr module, uint threadId);

        [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);

        /// <summary>For the harnesses: this thread's watch taken away again (A/B timing on one thread).</summary>
        public static void UnwatchThisThreadForTest()
        {
            if (t_hook == IntPtr.Zero) { return; }
            UnhookWindowsHookEx(t_hook);
            t_hook = IntPtr.Zero;
        }
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

        /// <summary>
        /// From now on every window this thread makes that can reach the taskbar carries the same identity as the main
        /// window (see the class note) — dialogs included, and ones added later without anybody remembering to ask.
        /// Once per thread; call on a UI thread before its first window. Does nothing inside another program.
        /// </summary>
        public static void WatchThisThread()
        {
            if (t_hook != IntPtr.Zero || HostedElsewhere) { return; }
            try
            {
                t_hook = SetWindowsHookEx(WH_CBT, CbtHook, IntPtr.Zero, GetCurrentThreadId());
                if (t_hook == IntPtr.Zero)
                {
                    Logger.Warn("[Icon] taskbar identity: could not watch this thread's windows (error "
                                + Marshal.GetLastWin32Error() + ") — a dialog may show as a second Tempo on the taskbar.");
                }
            }
            catch (Exception ex) { Logger.Swallow("TaskbarIdentity.WatchThisThread", ex); }
            StartWatching();
        }

        // Inside CreateWindowEx and DestroyWindow: quick, and nothing may escape into user32.
        private static IntPtr OnCbt(int code, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (code == HCBT_CREATEWND) { OnWindowMade(wParam, lParam); }
                else if (code == HCBT_DESTROYWND) { Forget(wParam); }
            }
            catch { }
            return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
        }

        private static void OnWindowMade(IntPtr hwnd, IntPtr lParam)
        {
            IntPtr cs = lParam == IntPtr.Zero ? IntPtr.Zero : Marshal.ReadIntPtr(lParam);   // CBT_CREATEWND.lpcs
            if (cs == IntPtr.Zero) { return; }
            // A control inside a window — nearly every window made — costs one read: CREATESTRUCT.style, past four
            // pointers and four ints.
            if ((Marshal.ReadInt32(cs, IntPtr.Size * 4 + 16) & WS_CHILD) != 0) { return; }
            CreateStruct c = Marshal.PtrToStructure<CreateStruct>(cs);
            bool appWindow = (c.ExStyle & WS_EX_APPWINDOW) != 0;
            // Owned from the start (a menu, a tip, a message box or file dialog with an owner) or a tool window: never on the
            // taskbar; HWND_MESSAGE-parented helpers have a parent too. A form with ShowInTaskbar false takes the ID anyway:
            // WinForms gives a form its owner only after the window is made (tbcheck), so here it still looks unowned —
            // harmless, it never reaches the taskbar, and deciding now is what keeps a second button from ever flashing up.
            if (!appWindow && (c.Parent != IntPtr.Zero || (c.ExStyle & WS_EX_TOOLWINDOW) != 0)) { return; }
            if (IsImeWindow(c.Class)) { return; }
            if (_ui == null) { _ui = SynchronizationContext.Current; }
            lock (Gate) { Seen.Add(hwnd); }
            Apply(hwnd);
        }

        // The input method's own windows are made on every UI thread; they never show on the taskbar.
        private static bool IsImeWindow(IntPtr cls)
        {
            if (cls == IntPtr.Zero || ((long)cls >> 16) == 0) { return false; }   // a class atom, not a name
            string name = Marshal.PtrToStringUni(cls);
            return name == "IME" || name == "MSCTFIME UI";
        }

        /// <summary>The answer of the start-up look at the pins — waited for briefly the first time, never again.</summary>
        private static bool Decision()
        {
            Task<bool> t;
            lock (Gate)
            {
                if (_check == null)
                {
                    _check = Task.Run(() =>
                    {
                        bool decided = Decide("first window");
                        RefreshFace("first window");
                        return decided;
                    });
                }
                t = _check;
            }
            if (!t.IsCompleted) { t.Wait(300); }
            return t.IsCompleted ? t.Result : _useOwnId;
        }

        /// <summary>
        /// Reads the pins and settles whether Tempo's windows carry their own ID — and which, when a pin made from the
        /// running button holds one of Tempo's (the base ID or a logo's: the windows keep the pin's, or they would leave
        /// its group for a second button). Any thread.
        /// </summary>
        internal static bool Decide(string why)
        {
            bool implicitPin = false, ownPin = false;
            string ownPinId = null;
            try
            {
                string folder = PinsFolder, me = Full(Exe);
                if (Directory.Exists(folder) && me.Length > 0)
                {
                    foreach (string lnk in Directory.GetFiles(folder, "*.lnk", SearchOption.TopDirectoryOnly))
                    {
                        string target = SelfInstaller.ReadShortcutTarget(lnk);
                        if (string.IsNullOrEmpty(target) || !string.Equals(Full(target), me, StringComparison.OrdinalIgnoreCase)) { continue; }
                        string pinId = ReadAppId(lnk);
                        if (IsOurs(pinId)) { ownPin = true; ownPinId = ownPinId ?? pinId; }
                        else { implicitPin = true; }
                    }
                }
            }
            catch (Exception ex) { Logger.Swallow("TaskbarIdentity.Decide", ex); }

            bool own = ownPin || !implicitPin;
            _pinnedId = ownPin ? ownPinId : null;
            _useOwnId = own;
            _status = own
                ? (ownPin ? "pinned (a pin made from the running button): Windows draws the pin's picture"
                          : "Tempo's own")
                : "the pin's — Tempo is pinned from the Start menu, so the button shows the pin's still picture (an own ID would add a second button)";
            if (!string.Equals(_status, _lastLogged, StringComparison.Ordinal))
            {
                _lastLogged = _status;
                Logger.Info("[Icon] taskbar identity: " + _status + " (" + why + ").");
            }
            return own;
        }

        // ── Pinning or unpinning while Tempo runs ───────────────────────────────────────────────────────────────────

        private static void StartWatching()
        {
            lock (Gate)
            {
                if (_watcher != null) { return; }
                try
                {
                    string folder = PinsFolder;
                    if (!Directory.Exists(folder)) { return; }
                    _watcher = new FileSystemWatcher(folder, "*.lnk")
                    {
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                        IncludeSubdirectories = false,
                    };
                    FileSystemEventHandler changed = (s, e) => Soon();
                    _watcher.Created += changed;
                    _watcher.Deleted += changed;
                    _watcher.Changed += changed;
                    _watcher.Renamed += (s, e) => Soon();
                    _watcher.EnableRaisingEvents = true;
                }
                catch (Exception ex)
                {
                    Logger.Swallow("TaskbarIdentity.StartWatching", ex);
                    _watcher = null;
                }
            }
        }

        // Explorer writes a pin in several steps: one look, a moment after the last of them.
        private static void Soon()
        {
            lock (Gate)
            {
                _debounce?.Dispose();
                _debounce = new System.Threading.Timer(_ => Recheck(), null, 800, Timeout.Infinite);
            }
        }

        private static void Recheck()
        {
            bool before = _useOwnId;
            string pinBefore = _pinnedId;
            bool now = Decide("the taskbar pins changed");
            lock (Gate) { _check = Task.FromResult(now); }
            // A new pin wears the exe's icon until ShellLogo gives it the logo.
            ShellLogo.SyncSoon("the taskbar pins changed");
            if (before == now && string.Equals(pinBefore, _pinnedId, StringComparison.OrdinalIgnoreCase)) { return; }
            ReapplySoon();
        }

        /// <summary>One of the IDs Tempo's windows carry: the base ID, or a logo's (base + ".L…").</summary>
        private static bool IsOurs(string id) =>
            !string.IsNullOrEmpty(id)
            && (string.Equals(id, BaseId, StringComparison.OrdinalIgnoreCase)
                || id.StartsWith(BaseId + ".L", StringComparison.OrdinalIgnoreCase));

        // ── The window's property store ─────────────────────────────────────────────────────────────────────────────

        [StructLayout(LayoutKind.Sequential)] private struct PropertyKey { public Guid FormatId; public int PropertyId; }
        [StructLayout(LayoutKind.Explicit, Size = 24)] private struct PropVariant { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public IntPtr Pointer; }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetAt(uint index, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
            [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
            [PreserveSig] int Commit();
        }

        [DllImport("shell32.dll")]
        private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr bindContext, int flags, ref Guid iid,
                                                                    [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);

        [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);

        // System.AppUserModel.*: RelaunchCommand 2, RelaunchIconResource 3, RelaunchDisplayNameResource 4, ID 5.
        private static readonly Guid AppUserModelProps = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
        private const ushort VT_EMPTY = 0, VT_LPWSTR = 31;

        /// <summary>
        /// Sets the window's ID with the relaunch command, name and icon a pin made from it uses — or, with
        /// <paramref name="face"/> null, empties them all.
        /// </summary>
        private static bool SetProps(IntPtr hwnd, Face face)
        {
            Guid iid = typeof(IPropertyStore).GUID;
            IPropertyStore store = null;
            try
            {
                if (SHGetPropertyStoreForWindow(hwnd, ref iid, out store) != 0 || store == null) { return false; }
                if (face != null)
                {
                    // The relaunch command, name and icon first: the shell reads them when the ID arrives (and a window
                    // moved to a new ID is regrouped with them — measured: the new picture at once).
                    Put(store, 2, "\"" + Exe + "\"");
                    Put(store, 4, DisplayName);
                    Put(store, 3, face.Icon);
                    return Put(store, 5, face.Id);
                }
                bool ok = Put(store, 5, null);
                Put(store, 2, null);
                Put(store, 4, null);
                Put(store, 3, null);
                return ok;
            }
            catch (Exception ex)
            {
                Logger.Swallow("TaskbarIdentity.SetProps", ex);
                return false;
            }
            finally
            {
                if (store != null) { try { Marshal.ReleaseComObject(store); } catch { } }
            }
        }

        private static bool Put(IPropertyStore store, int pid, string value)
        {
            var key = new PropertyKey { FormatId = AppUserModelProps, PropertyId = pid };
            var v = new PropVariant { Type = value == null ? VT_EMPTY : VT_LPWSTR, Pointer = value == null ? IntPtr.Zero : Marshal.StringToCoTaskMemUni(value) };
            try { return store.SetValue(ref key, ref v) == 0; }
            finally { if (v.Pointer != IntPtr.Zero) { Marshal.FreeCoTaskMem(v.Pointer); } }
        }

        /// <summary>The AppUserModelID a shortcut carries, or null (a shortcut without one: Windows uses its target's path).</summary>
        internal static string ReadAppId(string lnk)
        {
            Guid iid = typeof(IPropertyStore).GUID;
            IPropertyStore store = null;
            try
            {
                if (SHGetPropertyStoreFromParsingName(lnk, IntPtr.Zero, 0, ref iid, out store) != 0 || store == null) { return null; }
                var key = new PropertyKey { FormatId = AppUserModelProps, PropertyId = 5 };
                if (store.GetValue(ref key, out PropVariant v) != 0) { return null; }
                try { return v.Type == VT_LPWSTR && v.Pointer != IntPtr.Zero ? Marshal.PtrToStringUni(v.Pointer) : null; }
                finally { PropVariantClear(ref v); }
            }
            catch { return null; }
            finally
            {
                if (store != null) { try { Marshal.ReleaseComObject(store); } catch { } }
            }
        }

        private static string Full(string p)
        {
            try { return Path.GetFullPath(p.Trim().Trim('"')); }
            catch { return p ?? ""; }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace AutoClicker.Utils
{
    /// <summary>
    /// Why a program ended, from what Windows and the program itself left behind (2026-12-06, round 60 — the user: "Roblox
    /// crashed without reasons. tempo does nothing to help users").
    ///
    /// A game that crashes says nothing on screen: its window is simply gone. The reasons are written down all the same, in
    /// places a player never looks:
    ///   • the exit code — Windows' own status for what went wrong: an access violation, a fail-fast, out of memory, the
    ///     graphics device lost (<see cref="KindOf"/>);
    ///   • the crash report the program's crash handler wrote. Roblox's is Crashpad: a minidump in
    ///     %LOCALAPPDATA%\Roblox\logs\crashes (its "--database" on every client's command line). The report's exception record
    ///     gives the address it failed at, and its module list says whose code that address was in: the graphics driver, an
    ///     overlay that draws over games, the program's own (<see cref="ReadMinidump"/>);
    ///   • Windows Error Reporting's record ("Application Error" 1000 in the Application log), for a crash the program's own
    ///     handler never saw — a fail-fast goes straight to Windows;
    ///   • the graphics driver reset by Windows, or the driver's own errors, just before (System log: "Display" 4101,
    ///     nvlddmkm, amdkmdag, igfx);
    ///   • Windows' own low-memory warning (Resource-Exhaustion-Detector 2004);
    ///   • (round 70) the log of Roblox's crash handler, which says whether it caught a crash at all — whatever the exit code,
    ///     and also while the client is still there (<see cref="ReadHandlerLog"/>).
    ///
    /// Read only, best-effort and off the UI thread: what can't be read leaves less to say. Nothing is sent anywhere, and no
    /// path is kept — a module is named by its file name alone, since a folder can carry the user's name.
    /// </summary>
    public static class CrashClues
    {
        /// <summary>What an exit code (or a crash report's exception code) says went wrong — Windows' own status codes.</summary>
        public enum Kind
        {
            /// <summary>Not a crash's code.</summary>
            None,
            /// <summary>0xC0000005: code read or wrote memory it had no right to.</summary>
            MemoryAccess,
            /// <summary>0xC0000409 / 0xC0000602: the program found something wrong and stopped itself at once (fail-fast).</summary>
            FailFast,
            /// <summary>0xC00000FD.</summary>
            StackOverflow,
            /// <summary>0xC0000374.</summary>
            HeapCorruption,
            /// <summary>0xC0000017, 0xC000012D, 0x8007000E: memory could not be had.</summary>
            OutOfMemory,
            /// <summary>0xC0000006: Windows could not read a page of the program back from the disk.</summary>
            DiskRead,
            /// <summary>0xC000001D / 0xC0000096: the processor refused an instruction.</summary>
            BadInstruction,
            /// <summary>0x887A0005–7, 0x887A0020: DirectX lost the graphics card (a driver reset, hang or crash).</summary>
            GraphicsDevice,
            /// <summary>0xE…: a software exception nobody caught (C++ 0xE06D7363, .NET 0xE0434352).</summary>
            Unhandled,
            /// <summary>0x80000003.</summary>
            Breakpoint,
            /// <summary>0x40000015 (STATUS_FATAL_APP_EXIT): abort(), as a crash handler reports it. (A bare 3, the C runtime's
            /// quiet abort, is not taken: a program may exit with 3 for reasons of its own.)</summary>
            Abort,
            /// <summary>0xFFFF7001–3: Crashpad itself could not write the report.</summary>
            CrashReporterFailed,
            /// <summary>Any other crash's code.</summary>
            Other
        }

        /// <summary>Whose code a module is, as far as a crash goes.</summary>
        public enum ModuleClass
        {
            None,
            /// <summary>A graphics card maker's driver (<see cref="Found.ModuleOwner"/>: NVIDIA, AMD, Intel).</summary>
            GraphicsDriver,
            /// <summary>Windows' own graphics: DirectX, Vulkan's loader, OpenGL.</summary>
            GraphicsRuntime,
            /// <summary>Another program's code drawn into the game — an overlay or a recorder (<see cref="Found.ModuleOwner"/>).</summary>
            Overlay,
            /// <summary>The crashed program's own code.</summary>
            TheProgram,
            /// <summary>Windows' general code an error passes through (ntdll, KERNELBASE, the C runtime): says nothing by itself.</summary>
            Windows,
            /// <summary>Anything else.</summary>
            Other
        }

        /// <summary>What was found about one end.</summary>
        public sealed class Found
        {
            public int ExitCode;
            public Kind Kind;
            /// <summary>The module the failing address was in — its file name only — from the crash report or Windows' record;
            /// null when neither said.</summary>
            public string Module;
            public ModuleClass ModuleClass;
            /// <summary>A graphics driver's maker (NVIDIA, AMD, Intel), or an overlay's program (Discord, Steam…); null otherwise.</summary>
            public string ModuleOwner;
            /// <summary>The exception code the report or record gave (a crash handler can end the process with a code of its own).</summary>
            public uint ExceptionCode;
            /// <summary>The program's crash handler wrote a report for this end.</summary>
            public bool CrashReport;
            /// <summary>Windows recorded the crash (Application Error 1000).</summary>
            public bool WindowsRecord;
            /// <summary>Windows reset the graphics driver, or the driver logged an error, just before the end.</summary>
            public bool GraphicsReset;
            /// <summary>Whose driver that was (NVIDIA, AMD, Intel), when it can be told.</summary>
            public string GraphicsVendor;
            /// <summary>Windows warned that the PC was low on memory shortly before.</summary>
            public bool LowMemoryWarned;
            /// <summary>Roblox's own log said the graphics card was lost under it just before ("D3D11 FATAL ERROR: Device
            /// removed with reason 0x887a0006 …"): that code, 0 when it said nothing (round 70; RobloxGameWatcher reads it).</summary>
            public uint GraphicsLostCode;
            /// <summary>What was looked at and what came of it, in English, for the log.</summary>
            public string LogText = "";

            /// <summary>The module says something about the cause (not Windows' general code, nor nothing).</summary>
            public bool ModuleTells => Module != null && ModuleClass != ModuleClass.None && ModuleClass != ModuleClass.Windows;
        }

        /// <summary>The kind of an exit or exception code.</summary>
        public static Kind KindOf(int code) => KindOf(unchecked((uint)code));

        /// <summary>The kind of an exit or exception code.</summary>
        public static Kind KindOf(uint c)
        {
            switch (c)
            {
                case 0: case 1: case 0xFFFFFFFF: case 0xC000013A: case 0xCFFFFFFF: return Kind.None;
                case 0xC0000005: return Kind.MemoryAccess;
                case 0xC0000409: case 0xC0000602: return Kind.FailFast;
                case 0xC00000FD: return Kind.StackOverflow;
                case 0xC0000374: return Kind.HeapCorruption;
                case 0xC0000017: case 0xC000012D: case 0x8007000E: return Kind.OutOfMemory;
                case 0xC0000006: return Kind.DiskRead;
                case 0xC000001D: case 0xC0000096: return Kind.BadInstruction;
                case 0x887A0005: case 0x887A0006: case 0x887A0007: case 0x887A0020: return Kind.GraphicsDevice;
                case 0x80000003: return Kind.Breakpoint;
                case 0x40000015: return Kind.Abort;
                case 0xFFFF7001: case 0xFFFF7002: case 0xFFFF7003: return Kind.CrashReporterFailed;
            }
            if ((c & 0xF0000000) == 0xE0000000) { return Kind.Unhandled; }
            if ((c & 0xF0000000) == 0xC0000000 || (c & 0xF0000000) == 0x80000000) { return Kind.Other; }
            return Kind.None;
        }

        /// <summary>The kind in the log's words (English, like the log).</summary>
        public static string LogWords(Kind k)
        {
            switch (k)
            {
                case Kind.MemoryAccess: return "a memory access fault";
                case Kind.FailFast: return "a fail-fast (it stopped itself on an error it caught)";
                case Kind.StackOverflow: return "a stack overflow";
                case Kind.HeapCorruption: return "heap corruption";
                case Kind.OutOfMemory: return "out of memory";
                case Kind.DiskRead: return "a failed read from the disk";
                case Kind.BadInstruction: return "an instruction the processor refused";
                case Kind.GraphicsDevice: return "the graphics device lost";
                case Kind.Unhandled: return "an unhandled software exception";
                case Kind.Breakpoint: return "a breakpoint";
                case Kind.Abort: return "an abort";
                case Kind.CrashReporterFailed: return "a crash its crash reporter couldn't record";
                case Kind.Other: return "an error";
                default: return "no crash's code";
            }
        }

        // ── Modules ─────────────────────────────────────────────────────────────────────────────────────

        private static readonly string[] Nvidia =
        {
            "nvwgf2umx.dll", "nvwgf2um.dll", "nvd3dumx.dll", "nvd3dum.dll", "nvoglv64.dll", "nvldumdx.dll", "nvgpucomp64.dll",
            "nvumdshimx.dll", "nvapi64.dll", "nvdxgdmal64.dll", "nvppex.dll", "nvcuda64.dll"
        };
        private static readonly string[] Amd =
        {
            "atidxx64.dll", "atiumd64.dll", "atiumdag.dll", "atiuxp64.dll", "aticfx64.dll", "amdxx64.dll", "amdxc64.dll",
            "amdvlk64.dll", "atig6pxx.dll", "atio6axx.dll", "amdihk64.dll", "amdenc64.dll"
        };
        private static readonly string[] Intel =
        {
            "igd10iumd64.dll", "igd11dxva64.dll", "igd12umd64.dll", "igdumdim64.dll", "igc64.dll", "igdusc64.dll",
            "igdgmm64.dll", "ig9icd64.dll", "igvk64.dll", "igxelpicd64.dll", "igd12dxva64.dll", "igdml64.dll"
        };
        private static readonly string[] GraphicsRuntime =
        {
            "d3d11.dll", "d3d12.dll", "d3d12core.dll", "dxgi.dll", "d3d10warp.dll", "d3d9.dll", "vulkan-1.dll", "opengl32.dll",
            "d3dcompiler_47.dll", "dxcore.dll"
        };
        private static readonly string[] WindowsGeneral =
        {
            "ntdll.dll", "kernelbase.dll", "kernel32.dll", "ucrtbase.dll", "vcruntime140.dll", "vcruntime140_1.dll",
            "msvcp140.dll", "combase.dll", "user32.dll", "win32u.dll", "gdi32full.dll", "msvcrt.dll"
        };
        /// <summary>Overlays and recorders that load into games, by file name → the program a player knows them as.</summary>
        private static readonly Dictionary<string, string> Overlays = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "rtsshooks64.dll", "RivaTuner (MSI Afterburner)" },
            { "rtsshooks.dll", "RivaTuner (MSI Afterburner)" },
            { "gameoverlayrenderer64.dll", "Steam" },
            { "discordhook64.dll", "Discord" },
            { "graphics-hook64.dll", "OBS" },
            { "obs-vulkan64.dll", "OBS" },
            { "nvspcap64.dll", "NVIDIA overlay" },
            { "nvcamera64.dll", "NVIDIA overlay" },
            { "nvgsync64.dll", "NVIDIA overlay" },
            { "overwolf.dll", "Overwolf" },
            { "owexplorer.dll", "Overwolf" },
            { "medal-hook64.dll", "Medal" },
            { "reshade64.dll", "ReShade" },
            { "xsplit.core.dll", "XSplit" },
        };

        /// <summary>
        /// Whose code <paramref name="module"/> (a file name) is. <paramref name="programExe"/> is the crashed program's own exe
        /// name (RobloxPlayerBeta.exe), whose code — and a DLL of the same name — counts as the program's.
        /// </summary>
        public static ModuleClass ClassOf(string module, string programExe, out string owner)
        {
            owner = null;
            if (string.IsNullOrEmpty(module)) { return ModuleClass.None; }
            string m = module.Trim().ToLowerInvariant();
            if (Array.IndexOf(Nvidia, m) >= 0 || m.StartsWith("nvwgf2um", StringComparison.Ordinal) || m.StartsWith("nvoglv", StringComparison.Ordinal))
            {
                owner = "NVIDIA";
                return ModuleClass.GraphicsDriver;
            }
            if (Array.IndexOf(Amd, m) >= 0 || m.StartsWith("atiumd", StringComparison.Ordinal) || m.StartsWith("amdxx", StringComparison.Ordinal))
            {
                owner = "AMD";
                return ModuleClass.GraphicsDriver;
            }
            if (Array.IndexOf(Intel, m) >= 0 || m.StartsWith("igd1", StringComparison.Ordinal) || m.StartsWith("igdumd", StringComparison.Ordinal))
            {
                owner = "Intel";
                return ModuleClass.GraphicsDriver;
            }
            if (Array.IndexOf(GraphicsRuntime, m) >= 0) { return ModuleClass.GraphicsRuntime; }
            if (Overlays.TryGetValue(m, out string program))
            {
                owner = program;
                return ModuleClass.Overlay;
            }
            if (Array.IndexOf(WindowsGeneral, m) >= 0) { return ModuleClass.Windows; }
            if (!string.IsNullOrEmpty(programExe))
            {
                string exe = programExe.Trim().ToLowerInvariant();
                string stem = Path.GetFileNameWithoutExtension(exe);
                if (m == exe || (stem.Length > 0 && Path.GetFileNameWithoutExtension(m) == stem)) { return ModuleClass.TheProgram; }
            }
            return ModuleClass.Other;
        }

        // ── Gathering ───────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Everything that can be found about how process <paramref name="pid"/> (<paramref name="programExe"/>, started at
        /// <paramref name="startUtc"/>) ended at <paramref name="exitUtc"/> with <paramref name="exitCode"/>:
        /// its crash report in <paramref name="crashReportDir"/> (searched with its subfolders; null when it has none), Windows'
        /// record of the crash, the graphics driver, Windows' low-memory warning. When the report names no module and Windows'
        /// record isn't written yet, it is looked for again up to <paramref name="waitForWindowsMs"/> later (Windows writes it
        /// a few seconds after the crash). Never throws; takes the calling thread — run it off the UI thread.
        /// </summary>
        public static Found Gather(string programExe, int pid, DateTime startUtc, DateTime exitUtc, int exitCode,
                                   string crashReportDir, int waitForWindowsMs = 0)
        {
            var f = new Found { ExitCode = exitCode, Kind = KindOf(exitCode) };
            var said = new List<string>();
            try { ReadCrashReport(crashReportDir, programExe, pid, startUtc, exitUtc, f, said); }
            catch (Exception ex) { Logger.Swallow("CrashClues.ReadCrashReport", ex); }
            if (!f.ModuleTells)
            {
                bool found = false;
                try { found = ReadWindowsRecord(programExe, pid, startUtc, exitUtc, f, said); }
                catch (Exception ex) { Logger.Swallow("CrashClues.ReadWindowsRecord", ex); }
                // Windows Error Reporting writes its record once it has looked at the crash: seconds later.
                for (int waited = 0; !found && waited < waitForWindowsMs; waited += 1500)
                {
                    System.Threading.Thread.Sleep(1500);
                    try { found = ReadWindowsRecord(programExe, pid, startUtc, exitUtc, f, null); }
                    catch (Exception ex) { Logger.Swallow("CrashClues.ReadWindowsRecord", ex); }
                    if (found) { said.Add("Windows' record came " + (waited + 1500) / 1000.0 + " s later"); }
                }
                if (!found && !f.CrashReport) { said.Add("Windows recorded no crash"); }
            }
            try { ReadGraphicsReset(exitUtc, f, said); }
            catch (Exception ex) { Logger.Swallow("CrashClues.ReadGraphicsReset", ex); }
            try { ReadLowMemory(exitUtc, f, said); }
            catch (Exception ex) { Logger.Swallow("CrashClues.ReadLowMemory", ex); }
            f.LogText = said.Count == 0 ? "nothing recorded" : string.Join("; ", said);
            return f;
        }

        /// <summary>The crash report written for this process: a minidump of it (by its process id, when the report says) from
        /// the moments around its end.</summary>
        private static void ReadCrashReport(string dir, string programExe, int pid, DateTime startUtc, DateTime exitUtc,
                                            Found f, List<string> said)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) { return; }
            var candidates = new List<FileInfo>();
            foreach (string path in Directory.EnumerateFiles(dir, "*.dmp", SearchOption.AllDirectories))
            {
                try
                {
                    var fi = new FileInfo(path);
                    DateTime w = fi.LastWriteTimeUtc;
                    if (w < exitUtc.AddSeconds(-90) || w > exitUtc.AddSeconds(60) || w < startUtc.AddSeconds(-5)) { continue; }
                    candidates.Add(fi);
                }
                catch { }
            }
            if (candidates.Count == 0)
            {
                said.Add("no crash report");
                return;
            }
            candidates.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            foreach (FileInfo fi in candidates)
            {
                if (!ReadMinidump(fi.FullName, out uint code, out ulong address, out string module, out int dumpPid)) { continue; }
                if (dumpPid > 0 && pid > 0 && dumpPid != pid) { continue; }   // another client's report
                f.CrashReport = true;
                f.ExceptionCode = code;
                if (module != null)
                {
                    f.Module = module;
                    f.ModuleClass = ClassOf(module, programExe, out f.ModuleOwner);
                }
                said.Add("crash report: exception 0x" + code.ToString("X8", CultureInfo.InvariantCulture)
                         + (module != null ? " in " + module : address != 0 ? " at an address in no listed module" : ""));
                return;
            }
            said.Add("crash report(s) for other processes only");
        }

        /// <summary>
        /// Whether the program's crash handler wrote a report of process <paramref name="pid"/> around its end at
        /// <paramref name="exitUtc"/> — a crash, whatever the exit code says (round 70). Only a report that names this very
        /// process counts. Quick: the folder is empty but after a crash. Never throws.
        /// </summary>
        public static bool HasCrashReport(string dir, int pid, DateTime startUtc, DateTime exitUtc)
        {
            try
            {
                if (pid <= 0 || string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) { return false; }
                foreach (string path in Directory.EnumerateFiles(dir, "*.dmp", SearchOption.AllDirectories))
                {
                    DateTime w = File.GetLastWriteTimeUtc(path);
                    if (w < exitUtc.AddSeconds(-90) || w > exitUtc.AddSeconds(60) || w < startUtc.AddSeconds(-5)) { continue; }
                    if (ReadMinidump(path, out _, out _, out _, out int dumpPid) && dumpPid == pid) { return true; }
                }
            }
            catch (Exception ex) { Logger.Swallow("CrashClues.HasCrashReport", ex); }
            return false;
        }

        // ── Roblox's crash handler's own log (round 70) ────────────────────────────────────────────────────────
        //
        // Beside every client Roblox starts a crash handler (RobloxCrashHandler.exe), and it keeps a small log of its own in
        // the same folder: "<version>_<time>_Player_<hex>_CrashHandler_last.log". It writes down the command line it was started
        // with, and that names its client's log ("--attachment=attachment_<the client's log>=…"), so the two pair exactly: 44 of
        // 44 on this PC (2026-12-16, client 0.749–0.751).
        //
        // While its client runs, the log holds its start-up lines and nothing else. When the client ends without a crash it adds
        // two — "Windows Client CrashHandler session UniqueId is: …" and "Will not add to session state" — whatever the exit
        // code: the clients Roblox's installer ended with exit 1 (2026-12-09) say just that. When it deals with a crash it also
        // says what it gathers and counts; those phrases are the ones in RobloxCrashHandler.exe 0.751 itself. No real crash has
        // been seen on this PC, so each is looked for on its own, and any one is enough.
        //
        // So this tells a crash from a close, an End task or another program ending Roblox, where the exit code can't. It does not
        // say that the client is GONE: Roblox writes a report for a hang, too (the same exe's "HangDetectionReport"), and a client
        // that only hung for a moment plays on.

        /// <summary>What a client's crash handler has written down.</summary>
        public enum HandlerVerdict
        {
            /// <summary>No log of it, or it couldn't be read.</summary>
            Unknown,
            /// <summary>Its start-up lines only: its client runs, and nothing was caught.</summary>
            Quiet,
            /// <summary>It dealt with a crash, or wrote a report of a hang.</summary>
            Caught,
            /// <summary>Its client has ended, and it caught nothing.</summary>
            NoCrash
        }

        private const string HandlerTag = "[FLog::CrashpadHandlerLog]";

        /// <summary>What the handler says only while it deals with a crash: gathering what the report carries, counting the crash.</summary>
        private static readonly string[] HandlerCaughtWords =
        {
            "User callback gets ", "Add attribute: ", "RobloxCrashCounter reports ", "RobloxEphemeralCounter report",
            "No attributes to send", "Add session tracking field: ", "send session tracking report"
        };

        /// <summary>The most read of a handler's log: a quiet one is 3 KB, a crash's carries its attributes.</summary>
        private const int HandlerLogMax = 512 * 1024;

        private static readonly System.Text.RegularExpressions.Regex HandlerLogTime =
            new System.Text.RegularExpressions.Regex(@"_(\d{8}T\d{6}Z)_Player_[0-9A-Fa-f]+_(?:CrashHandler_)?last\.log$",
                                                     System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        /// <summary>
        /// The log of the crash handler of the client that writes <paramref name="clientLogName"/> (a file name) in
        /// <paramref name="dir"/>: the one whose command line names that log. Null while there is none. The handler starts with
        /// its client, within a second on this PC; a minute is allowed. Never throws.
        /// </summary>
        public static string FindHandlerLog(string dir, string clientLogName)
        {
            try
            {
                DateTime? opened = LogNameTime(clientLogName);
                if (opened == null || string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) { return null; }
                string wanted = "attachment_" + clientLogName;
                foreach (string path in Directory.EnumerateFiles(dir, "*_CrashHandler_last.log"))
                {
                    DateTime? at = LogNameTime(Path.GetFileName(path));
                    if (at == null || at.Value < opened.Value.AddSeconds(-5) || at.Value > opened.Value.AddSeconds(60)) { continue; }
                    if (ReadText(path, 16 * 1024).IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0) { return path; }
                }
            }
            catch (Exception ex) { Logger.Swallow("CrashClues.FindHandlerLog", ex); }
            return null;
        }

        /// <summary>The time in a Roblox log's name (when it was opened), client's or crash handler's; null without one.</summary>
        private static DateTime? LogNameTime(string fileName)
        {
            System.Text.RegularExpressions.Match m = string.IsNullOrEmpty(fileName) ? null : HandlerLogTime.Match(fileName);
            return m != null && m.Success
                   && DateTime.TryParseExact(m.Groups[1].Value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
                                             DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime t)
                ? t
                : (DateTime?)null;
        }

        /// <summary>What a crash handler's log says. <paramref name="reason"/>: Roblox's own word for the crash when it gives one
        /// ("RbxCrashReason"), for Tempo's log. <paramref name="caughtLines"/>: how many lines are about a crash — more than at the
        /// last look means it caught something since. Never throws.</summary>
        public static HandlerVerdict ReadHandlerLog(string path, out string reason, out int caughtLines)
        {
            reason = null;
            caughtLines = 0;
            try { return JudgeHandlerText(ReadText(path, HandlerLogMax), out reason, out caughtLines); }
            catch (IOException) { return HandlerVerdict.Unknown; }   // gone, or busy for a moment
            catch (Exception ex)
            {
                Logger.Swallow("CrashClues.ReadHandlerLog", ex);
                return HandlerVerdict.Unknown;
            }
        }

        /// <summary>The words alone (see <see cref="ReadHandlerLog"/>).</summary>
        internal static HandlerVerdict JudgeHandlerText(string text, out string reason, out int caughtLines)
        {
            reason = null;
            caughtLines = 0;
            bool any = false, ended = false;
            foreach (string line in (text ?? "").Split('\n'))
            {
                // Its own lines only: the command line it writes down runs on over lines without the tag.
                int tag = line.IndexOf(HandlerTag, StringComparison.Ordinal);
                if (tag < 0) { continue; }
                any = true;
                foreach (string w in HandlerCaughtWords)
                {
                    if (line.IndexOf(w, tag, StringComparison.Ordinal) >= 0) { caughtLines++; break; }
                }
                if (line.IndexOf("Will not add to session state", tag, StringComparison.Ordinal) >= 0) { ended = true; }
                int why = reason != null ? -1 : line.IndexOf("RbxCrashReason", tag, StringComparison.Ordinal);
                if (why >= 0)
                {
                    string said = line.Substring(why + "RbxCrashReason".Length).Trim(' ', '\t', '\r', '=', ':', ',', '"', '\'');
                    if (said.Length > 0) { reason = said.Length > 80 ? said.Substring(0, 80) : said; }
                }
            }
            return caughtLines > 0 ? HandlerVerdict.Caught : ended ? HandlerVerdict.NoCrash : any ? HandlerVerdict.Quiet : HandlerVerdict.Unknown;
        }

        /// <summary>The start of a file another program may be writing, as text.</summary>
        private static string ReadText(string path, int most)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var bytes = new byte[(int)Math.Min(most, Math.Max(0, fs.Length))];
                int got = 0;
                while (got < bytes.Length)
                {
                    int n = fs.Read(bytes, got, bytes.Length - got);
                    if (n <= 0) { break; }
                    got += n;
                }
                return System.Text.Encoding.UTF8.GetString(bytes, 0, got);
            }
        }

        /// <summary>
        /// The exception code, the failing address, the module that address is in (file name only; null when in none) and the
        /// process id (0 when the dump doesn't say) of a minidump — read by hand from its header, stream directory, exception
        /// stream (6), module list (4) and misc info (15). False when it is no minidump or has no exception record.
        /// </summary>
        public static bool ReadMinidump(string path, out uint code, out ulong address, out string module, out int processId)
        {
            code = 0;
            address = 0;
            module = null;
            processId = 0;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var r = new BinaryReader(fs))
            {
                long len = fs.Length;
                if (len < 32 || r.ReadUInt32() != 0x504D444D) { return false; }   // "MDMP"
                r.ReadUInt32();                                                    // version
                uint streams = r.ReadUInt32();
                uint dirRva = r.ReadUInt32();
                if (streams == 0 || streams > 4096 || dirRva + (long)streams * 12 > len) { return false; }
                long exRva = -1, modRva = -1, miscRva = -1;
                uint modSize = 0, miscSize = 0;
                fs.Position = dirRva;
                for (uint i = 0; i < streams; i++)
                {
                    uint type = r.ReadUInt32(), size = r.ReadUInt32(), rva = r.ReadUInt32();
                    if (type == 6 && size >= 32) { exRva = rva; }
                    else if (type == 4 && size >= 4) { modRva = rva; modSize = size; }
                    else if (type == 15 && size >= 12) { miscRva = rva; miscSize = size; }
                }
                if (miscRva >= 0 && miscRva + 12 <= len)
                {
                    fs.Position = miscRva;
                    r.ReadUInt32();                        // SizeOfInfo
                    uint flags = r.ReadUInt32();
                    uint id = r.ReadUInt32();
                    if ((flags & 1) != 0 && id > 0 && id < int.MaxValue) { processId = (int)id; }   // MINIDUMP_MISC1_PROCESS_ID
                }
                if (exRva < 0 || exRva + 32 > len) { return false; }
                fs.Position = exRva + 8;                   // past ThreadId and its alignment
                code = r.ReadUInt32();
                r.ReadUInt32();                            // ExceptionFlags
                r.ReadUInt64();                            // a nested ExceptionRecord
                address = r.ReadUInt64();
                if (modRva >= 0 && modRva + 4 <= len)
                {
                    fs.Position = modRva;
                    uint count = r.ReadUInt32();
                    const int ModuleSize = 108;            // MINIDUMP_MODULE, packed to 4
                    if (count <= 8192 && 4 + (long)count * ModuleSize <= modSize && modRva + 4 + (long)count * ModuleSize <= len)
                    {
                        for (uint i = 0; i < count; i++)
                        {
                            fs.Position = modRva + 4 + (long)i * ModuleSize;
                            ulong b = r.ReadUInt64();
                            uint s = r.ReadUInt32();
                            r.ReadUInt32();                // CheckSum
                            r.ReadUInt32();                // TimeDateStamp
                            uint nameRva = r.ReadUInt32();
                            if (address >= b && address - b < s)
                            {
                                module = ReadMinidumpString(fs, r, nameRva, len);
                                break;
                            }
                        }
                    }
                }
                return true;
            }
        }

        /// <summary>A MINIDUMP_STRING's file name (never its folder).</summary>
        private static string ReadMinidumpString(FileStream fs, BinaryReader r, uint rva, long len)
        {
            if (rva == 0 || rva + 4L > len) { return null; }
            fs.Position = rva;
            uint bytes = r.ReadUInt32();
            if (bytes == 0 || bytes > 4096 || rva + 4L + bytes > len) { return null; }
            string full = System.Text.Encoding.Unicode.GetString(r.ReadBytes((int)bytes)).TrimEnd('\0');
            int slash = Math.Max(full.LastIndexOf('\\'), full.LastIndexOf('/'));
            string name = slash >= 0 ? full.Substring(slash + 1) : full;
            return name.Length == 0 ? null : name;
        }

        /// <summary>Windows Error Reporting's record of this process's crash ("Application Error" 1000): the faulting module
        /// and the exception code. Matched by the exe's name, the process id and its start.</summary>
        private static bool ReadWindowsRecord(string programExe, int pid, DateTime startUtc, DateTime exitUtc, Found f, List<string> said)
        {
            bool found = false;
            ForEachEvent("Application", "Provider[@Name='Application Error'] and EventID=1000", exitUtc.AddSeconds(-30), exitUtc.AddSeconds(120), e =>
            {
                IList<EventProperty> p = e.Properties;
                if (p.Count < 9) { return false; }
                if (!string.Equals(Text(p[0].Value), programExe, StringComparison.OrdinalIgnoreCase)) { return false; }
                long recordPid = Number(p[8].Value);
                if (recordPid > 0 && pid > 0 && recordPid != pid) { return false; }
                if (p.Count > 9)
                {
                    long created = Number(p[9].Value);
                    if (created > 0 && startUtc > DateTime.MinValue)
                    {
                        try
                        {
                            if (Math.Abs((DateTime.FromFileTimeUtc(created) - startUtc).TotalSeconds) > 5) { return false; }
                        }
                        catch (ArgumentOutOfRangeException) { }
                    }
                }
                string module = Text(p[3].Value);
                int slash = Math.Max(module.LastIndexOf('\\'), module.LastIndexOf('/'));
                if (slash >= 0) { module = module.Substring(slash + 1); }
                f.WindowsRecord = true;
                f.ExceptionCode = unchecked((uint)Number(p[6].Value, hexWithoutPrefix: true));
                if (module.Length > 0)
                {
                    f.Module = module;
                    f.ModuleClass = ClassOf(module, programExe, out f.ModuleOwner);
                }
                said?.Add("Windows' record: exception 0x" + f.ExceptionCode.ToString("X8", CultureInfo.InvariantCulture)
                          + (module.Length > 0 ? " in " + module : ""));
                found = true;
                return true;
            });
            return found;
        }

        /// <summary>The graphics driver reset by Windows ("Display" 4101: "stopped responding and has successfully recovered"),
        /// or the driver's own errors, from two minutes before the end to moments after it.</summary>
        private static void ReadGraphicsReset(DateTime exitUtc, Found f, List<string> said)
        {
            const string Providers = "@Name='Display' or @Name='nvlddmkm' or @Name='amdkmdag' or @Name='amdkmdap' or @Name='amdwddmg'"
                                     + " or @Name='igfx' or @Name='igfxn' or @Name='igfxnd'";
            ForEachEvent("System", "Provider[" + Providers + "] and (Level=1 or Level=2 or Level=3)", exitUtc.AddSeconds(-120), exitUtc.AddSeconds(15), e =>
            {
                string provider = e.ProviderName ?? "";
                if (provider == "Display" && e.Id != 4101) { return false; }
                string driver = provider == "Display" && e.Properties.Count > 0 ? Text(e.Properties[0].Value) : provider;
                f.GraphicsReset = true;
                f.GraphicsVendor = VendorOfDriver(driver);
                DateTime at = e.TimeCreated?.ToUniversalTime() ?? exitUtc;
                said.Add("graphics driver " + (provider == "Display" ? "reset (" + driver + ")" : "error (" + provider + " " + e.Id + ")") + " "
                         + Math.Abs((exitUtc - at).TotalSeconds).ToString("0", CultureInfo.InvariantCulture) + " s "
                         + (at <= exitUtc ? "before" : "after") + " the end");
                return true;
            });
        }

        /// <summary>Windows' own warning that the PC ran low on memory (Resource-Exhaustion-Detector 2004), in the ten minutes before.</summary>
        private static void ReadLowMemory(DateTime exitUtc, Found f, List<string> said)
        {
            ForEachEvent("System", "Provider[@Name='Microsoft-Windows-Resource-Exhaustion-Detector'] and EventID=2004",
                         exitUtc.AddMinutes(-10), exitUtc.AddMinutes(1), e =>
            {
                f.LowMemoryWarned = true;
                said.Add("Windows warned of low memory");
                return true;
            });
        }

        /// <summary>A graphics kernel driver's maker, by its service name.</summary>
        private static string VendorOfDriver(string driver)
        {
            string d = (driver ?? "").Trim().ToLowerInvariant();
            if (d.StartsWith("nvlddmkm", StringComparison.Ordinal)) { return "NVIDIA"; }
            if (d.StartsWith("amd", StringComparison.Ordinal) || d.StartsWith("ati", StringComparison.Ordinal)) { return "AMD"; }
            if (d.StartsWith("igfx", StringComparison.Ordinal)) { return "Intel"; }
            return null;
        }

        /// <summary>
        /// Hands each event of <paramref name="log"/> matching <paramref name="systemFilter"/> (an XPath test inside System[…])
        /// between two UTC times to <paramref name="take"/>, until it says it is done. Each event is disposed after. Quiet when
        /// the log can't be read.
        /// </summary>
        private static void ForEachEvent(string log, string systemFilter, DateTime fromUtc, DateTime toUtc, Func<EventRecord, bool> take)
        {
            if (EventsForTest != null)
            {
                foreach (EventRecord e in EventsForTest(log, systemFilter, fromUtc, toUtc)) { using (e) { if (take(e)) { return; } } }
                return;
            }
            string xpath = "*[System[" + systemFilter + " and TimeCreated[@SystemTime>='" + Utc(fromUtc)
                           + "' and @SystemTime<='" + Utc(toUtc) + "']]]";
            try
            {
                using (var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, xpath)))
                {
                    EventRecord e;
                    int seen = 0;
                    while (seen++ < 200 && (e = reader.ReadEvent()) != null)
                    {
                        using (e)
                        {
                            bool done;
                            try { done = take(e); }
                            catch (Exception ex) { Logger.Swallow("CrashClues.ForEachEvent", ex); done = false; }
                            if (done) { return; }
                        }
                    }
                }
            }
            catch { }   // the log is missing, or not readable on this PC
        }

        /// <summary>Test seam: the events a query would return. Tempo never sets it.</summary>
        internal static Func<string, string, DateTime, DateTime, IEnumerable<EventRecord>> EventsForTest;

        private static string Utc(DateTime utc) => utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        private static string Text(object v) => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";

        /// <summary>An event's number, which Windows gives as a number on some builds and as text ("0x1a2b", "c0000005") on others.</summary>
        private static long Number(object v, bool hexWithoutPrefix = false)
        {
            if (v == null) { return 0; }
            if (v is string s)
            {
                s = s.Trim();
                if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                {
                    return long.TryParse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long h) ? h : 0;
                }
                if (hexWithoutPrefix)
                {
                    return long.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long h2) ? h2 : 0;
                }
                return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long d) ? d : 0;
            }
            try { return unchecked((long)Convert.ToUInt64(v, CultureInfo.InvariantCulture)); }
            catch
            {
                try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); }
                catch { return 0; }
            }
        }
    }
}

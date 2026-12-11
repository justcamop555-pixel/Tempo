using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace AutoClicker.Utils
{
    /// <summary>
    /// Microsoft's Visual C++ runtime for Whisper.net's native speech engine (round 47).
    ///
    /// whisper.dll and the ggml*.dll beside it import MSVCP140.dll, VCRUNTIME140.dll, VCRUNTIME140_1.dll and (the CPU
    /// build, for OpenMP) VCOMP140.DLL — read from their import tables, 2026-11-28. Windows does not ship them: they come
    /// with the "Visual C++ Redistributable", which most gaming PCs have and a fresh Windows or a virtual machine often has
    /// not (or has one too old: VCRUNTIME140_1.dll only came with Visual Studio 2019). There the engine could not load at
    /// all, Tempo said "the speech engine files are missing from the install" — they were not — and fell back to Windows Live
    /// Captions, which Windows 10 does not have: "Waiting for Windows captions…" for ever (a tester's screenshot,
    /// "not work install model for users on windows 10 and 11").
    ///
    /// Tempo carries Microsoft's own redistributable copies (vcrt\, from Visual Studio's VC\Redist folder, signed by
    /// Microsoft; app-local deployment as Microsoft documents it). Before the engine loads, Windows' copies are used when
    /// they are all there and at least as new; otherwise Tempo's are loaded first, by full path, and the engine's imports
    /// then bind to them. Nothing is installed or written anywhere. The Nemotron engine (sherpa-onnx, ONNX Runtime) links
    /// the runtime in and needs none of this.
    /// </summary>
    public static class VcRuntime
    {
        /// <summary>In load order: the other three need vcruntime140.dll.</summary>
        internal static readonly string[] Files = { "vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll", "vcomp140.dll" };

        private static readonly object Sync = new object();
        private static bool _done;
        private static string _problem;
        private static string _source;

        /// <summary>Where the runtime came from once <see cref="EnsureLoaded"/> ran: "Windows", "Tempo's copy", or null.</summary>
        public static string Source { get { lock (Sync) { return _source; } } }

        /// <summary>Why the runtime could not be made ready (English, for the log and to translate), or null.</summary>
        public static string Problem { get { lock (Sync) { return _problem; } } }

        /// <summary>Test seam: the folder Windows' copies are looked for in (System32 when null).</summary>
        internal static string SystemDirForTest;

        /// <summary>Test seam: the folder Tempo's copies are in (AppContext.BaseDirectory\vcrt when null).</summary>
        internal static string BundledDirForTest;

        /// <summary>Test seam: forget the last answer so the next call decides again (never in Tempo itself).</summary>
        internal static void ResetForTest() { lock (Sync) { _done = false; _problem = null; _source = null; } }

        private static string BundledDir => BundledDirForTest ?? Path.Combine(AppContext.BaseDirectory ?? "", "vcrt");
        private static string SystemDir => SystemDirForTest ?? Environment.SystemDirectory;

        /// <summary>
        /// Makes the runtime ready for the speech engine, once per run: true when it is (Windows' or Tempo's), false with
        /// <see cref="Problem"/> set when neither could be loaded. Cheap after the first call; safe from any thread.
        /// </summary>
        public static bool EnsureLoaded()
        {
            lock (Sync)
            {
                if (_done) { return _problem == null; }
                _done = true;
                try
                {
                    Version ours = VersionOf(Path.Combine(BundledDir, "msvcp140.dll"));
                    var missing = new List<string>();
                    var older = new List<string>();
                    foreach (string f in Files)
                    {
                        string sys = Path.Combine(SystemDir, f);
                        Version v = File.Exists(sys) ? VersionOf(sys) : null;
                        if (v == null) { missing.Add(f); }
                        else if (ours != null && v < ours) { older.Add(f + " " + v); }
                    }
                    if (missing.Count == 0 && older.Count == 0)
                    {
                        _source = "Windows";
                        return true;
                    }
                    if (ours == null)
                    {
                        // A build without Tempo's copy (a developer build of a fork): Windows' copies may still do.
                        if (missing.Count == 0) { _source = "Windows"; return true; }
                        _problem = "Microsoft's Visual C++ runtime isn't installed on this PC (" + string.Join(", ", missing)
                                   + "), and this copy of Tempo doesn't carry its own.";
                        Logger.Warn("[Captions] " + _problem);
                        return false;
                    }
                    foreach (string f in Files)
                    {
                        // Something in the process loaded Windows' copy already (a program that hooks into others can):
                        // a second copy would not be the one the engine binds to, so it is left as it is.
                        if (GetModuleHandle(f) != IntPtr.Zero) { continue; }
                        string mine = Path.Combine(BundledDir, f);
                        if (!NativeLibrary.TryLoad(mine, out IntPtr _))
                        {
                            int err = Marshal.GetLastWin32Error();
                            _problem = "Microsoft's Visual C++ runtime file " + f + " couldn't be loaded (Windows error " + err + ").";
                            Logger.Warn("[Captions] " + _problem);
                            return false;
                        }
                    }
                    _source = "Tempo's copy";
                    Logger.Info("[Captions] Microsoft's Visual C++ runtime "
                                + (missing.Count > 0
                                    ? "isn't installed on this PC (" + string.Join(", ", missing) + " missing)"
                                    : "on this PC is older than Tempo's (" + string.Join(", ", older) + ")")
                                + " — the speech engine uses the copy that comes with Tempo (" + ours + ").");
                    return true;
                }
                catch (Exception ex)
                {
                    _problem = "Microsoft's Visual C++ runtime couldn't be checked: " + ex.Message;
                    Logger.Warn("[Captions] " + _problem);
                    return false;
                }
            }
        }

        /// <summary>
        /// After the engine failed to load: the runtime file that is not in the process, if one is not — the likeliest
        /// reason — as an English sentence; null when all four are loaded (the cause is something else).
        /// </summary>
        public static string DiagnoseLoadFailure()
        {
            string p = Problem;
            if (p != null) { return p; }
            foreach (string f in Files)
            {
                if (GetModuleHandle(f) == IntPtr.Zero && !File.Exists(Path.Combine(SystemDir, f)))
                {
                    return "Microsoft's Visual C++ runtime file " + f + " is missing on this PC.";
                }
            }
            return null;
        }

        private static Version VersionOf(string path)
        {
            try
            {
                if (!File.Exists(path)) { return null; }
                var fv = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
                return new Version(fv.FileMajorPart, fv.FileMinorPart, fv.FileBuildPart, fv.FilePrivatePart);
            }
            catch { return null; }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string moduleName);
    }
}

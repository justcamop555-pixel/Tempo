using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;

namespace AutoClicker.Utils
{
    /// <summary>
    /// Fetches a model file — the speech models, the face recognizer, the voice model — into a ".part" file beside where it
    /// will live, resuming what an earlier attempt left there and carrying on by itself when the connection drops or stalls.
    ///
    /// Round 62 (2026-12-08, the user: "issues with download models in live caption"). The three downloaders each had their own
    /// HttpWebRequest loop, and each had the same faults:
    ///  · a stalled connection sat in a read for up to two minutes, and Cancel set a flag nothing looked at until that read
    ///    returned, so the dialog said "Cancelling…" for as long;
    ///  · one dropped connection failed the whole download — 1.6 GB on a flaky Wi-Fi meant pressing Download again and again;
    ///  · a ".part" file that was already WHOLE (the download had finished but the file could not be moved into place — an
    ///    antivirus holding the new file, Tempo closed at that moment) was resumed from its end, and the server answered
    ///    416 "Range Not Satisfiable": every later attempt failed the same way until the file was deleted by hand.
    /// This is the in-app updater's download (UpdateInstaller.Download), which was rebuilt for those reasons already: a
    /// header wait and a per-read stall limit bound every wait, Cancel aborts the read itself, a drop or stall is resumed from
    /// the last byte (up to <see cref="MaxAttempts"/> tries), and a 416 on a whole file is taken for what it is.
    /// </summary>
    internal static class ModelFetch
    {
        /// <summary>How long to wait for the server to start answering.</summary>
        internal static int HeaderTimeoutMs = 20000;

        /// <summary>How long a download may receive nothing before the connection is treated as dead and resumed.</summary>
        internal static int StallTimeoutMs = 30000;

        /// <summary>Tries per download: the first, then up to three resumes.</summary>
        internal const int MaxAttempts = 4;

        /// <summary>Pauses between attempts (internal: the tests shorten them). Cancel cuts them short.</summary>
        internal static int[] RetryPauseMs = { 1000, 3000, 8000 };

        /// <summary>What a fetch is doing, for a dialog's status line.</summary>
        internal enum Phase
        {
            /// <summary>Asking the server for the file.</summary>
            Connecting,
            /// <summary>Bytes are arriving.</summary>
            Downloading,
            /// <summary>The connection dropped or stalled; asking to carry on from where it stopped.</summary>
            Resuming
        }

        private static readonly Lazy<HttpClient> Http = new Lazy<HttpClient>(() =>
        {
            var handler = new SocketsHttpHandler
            {
                // A proxy set in Windows is used, automatic discovery (WPAD) on its own is not (SystemProxy).
                UseProxy = true,
                Proxy = SystemProxy.Live,
                DefaultProxyCredentials = CredentialCache.DefaultCredentials,
                AllowAutoRedirect = true,        // Hugging Face and GitHub both hand files out from a CDN
                MaxAutomaticRedirections = 10,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                AutomaticDecompression = DecompressionMethods.None,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            };
            // No overall timeout: a slow line downloading steadily is never cut off at an arbitrary total.
            var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            try { client.DefaultRequestHeaders.UserAgent.ParseAdd("Tempo/" + (UpdateChecker.CurrentVersion?.ToString() ?? "1.0")); } catch { }
            return client;
        });

        // ── For Live debug: what is being fetched now, and how the last one ended ─────────────────────────────────────────
        private static readonly object Gate = new object();
        private static string _nowWhat;
        private static long _nowHave, _nowTotal, _nowStartedHave;
        private static int _nowAttempt;
        private static string _nowPhase;
        private static readonly Stopwatch NowClock = new Stopwatch();
        private static string _lastOutcome;
        private static DateTime _lastOutcomeUtc;

        /// <summary>
        /// "ggml-base.en.bin: 45% of 141 MB at 3.2 MB/s (try 1 of 4)", or null when nothing is being fetched. Several can run at
        /// once (a speech model and the voice model): the one started last is described.
        /// </summary>
        internal static string Describe()
        {
            lock (Gate)
            {
                if (_nowWhat == null) { return null; }
                var sb = new System.Text.StringBuilder(_nowWhat).Append(": ");
                if (_nowPhase != null && _nowPhase != "downloading") { sb.Append(_nowPhase).Append(" · "); }
                if (_nowTotal > 0)
                {
                    sb.Append((int)(_nowHave * 100 / Math.Max(1, _nowTotal))).Append("% of ").Append(Mb(_nowTotal));
                }
                else
                {
                    sb.Append(Mb(_nowHave)).Append(" so far");
                }
                double secs = NowClock.Elapsed.TotalSeconds;
                if (secs > 1 && _nowHave > _nowStartedHave)
                {
                    sb.Append(" at ").Append(Mb((long)((_nowHave - _nowStartedHave) / secs))).Append("/s");
                }
                sb.Append(" (try ").Append(_nowAttempt).Append(" of ").Append(MaxAttempts).Append(')');
                return sb.ToString();
            }
        }

        /// <summary>How the last fetch ended — "ggml-base.en.bin: done, 141 MB in 38 s" — with how long ago; null before any.</summary>
        internal static string LastOutcome
        {
            get
            {
                lock (Gate)
                {
                    if (_lastOutcome == null) { return null; }
                    int ago = (int)(DateTime.UtcNow - _lastOutcomeUtc).TotalSeconds;
                    return _lastOutcome + ", " + (ago < 120 ? ago + " s" : (ago / 60) + " min") + " ago";
                }
            }
        }

        private static string Mb(long bytes) =>
            (bytes / 1048576.0).ToString(bytes >= 100L * 1048576 ? "0" : "0.0", System.Globalization.CultureInfo.InvariantCulture) + " MB";

        private static void NoteNow(string what, long have, long total, int attempt, string phase)
        {
            lock (Gate)
            {
                if (_nowWhat != what) { NowClock.Restart(); _nowStartedHave = have; }
                _nowWhat = what; _nowHave = have; _nowTotal = total; _nowAttempt = attempt; _nowPhase = phase;
            }
        }

        private static void NoteEnd(string what, string outcome)
        {
            lock (Gate)
            {
                if (_nowWhat == what) { _nowWhat = null; NowClock.Reset(); }
                _lastOutcome = what + ": " + outcome;
                _lastOutcomeUtc = DateTime.UtcNow;
            }
        }

        /// <summary>
        /// Fetches <paramref name="url"/> into <paramref name="partPath"/>, carrying on from what is already there. True when the
        /// whole file is in (it may have been whole already); false with <paramref name="error"/> (translated) when cancelled or
        /// when the server or the network kept failing — the partial file is then kept, so the next attempt carries on.
        /// <paramref name="expectedBytes"/> is the file's published size (0 when unknown): a partial file longer than that is
        /// thrown away, and one exactly that long is not fetched again. Blocking; call it on a background thread.
        /// </summary>
        internal static bool Fetch(string url, string partPath, long expectedBytes, Action<long, long> onProgress,
                                   Action<Phase, int, int> onPhase, Func<bool> isCancelled, CancellationToken cancel,
                                   string what, out string error)
        {
            error = null;
            what = string.IsNullOrEmpty(what) ? SafeName(url) : what;
            bool cancelled() => cancel.IsCancellationRequested || (isCancelled != null && isCancelled());

            long have = 0;
            try
            {
                var part = new FileInfo(partPath);
                if (part.Exists) { have = part.Length; }
                if (expectedBytes > 0 && have > expectedBytes)
                {
                    // Longer than the file can be: never a good start (a resume would ask for bytes past its end).
                    Logger.Info("[Model] " + what + ": the partial download was longer than the file (" + have + " of " + expectedBytes
                                + " bytes) — starting again.");
                    TryDelete(partPath);
                    have = 0;
                }
                if (expectedBytes > 0 && have == expectedBytes)
                {
                    // Whole already: an earlier attempt finished but could not move it into place. The caller checks it.
                    Logger.Info("[Model] " + what + ": already downloaded in full (" + have + " bytes) — checking it.");
                    onProgress?.Invoke(have, have);
                    NoteEnd(what, "was already whole on disk");
                    return true;
                }
            }
            catch (Exception ex) { Logger.Swallow("ModelFetch.part", ex); have = 0; }

            // Cancel aborts the read itself: the caller's flag is looked at four times a second and cancels the request's token,
            // so a read waiting on a silent connection ends at once instead of when the stall limit runs out.
            using (var userCancel = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            using (var watch = new Timer(_ => { try { if (isCancelled != null && isCancelled()) { userCancel.Cancel(); } } catch { } },
                                        null, 250, 250))
            {
                long total = expectedBytes > 0 ? expectedBytes : -1;
                var clock = Stopwatch.StartNew();
                long lastReportMs = -1000;
                if (have > 0)
                {
                    Logger.Info("[Model] " + what + ": carrying on from " + (have / 1048576) + " MB already on disk.");
                }

                for (int attempt = 1; ; attempt++)
                {
                    if (cancelled())
                    {
                        error = Localization.T("The download was cancelled.");
                        NoteEnd(what, "cancelled at " + Mb(have));
                        return false;
                    }
                    onPhase?.Invoke(attempt == 1 && have == 0 ? Phase.Connecting : Phase.Resuming, attempt, MaxAttempts);
                    NoteNow(what, have, total, attempt, attempt == 1 && have == 0 ? "connecting" : "resuming");
                    // Which limit ran out, for the log and the message: the wait for the server's answer, or a silent read.
                    bool awaitingAnswer = true;

                    try
                    {
                        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(userCancel.Token))
                        using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                        {
                            timeout.CancelAfter(HeaderTimeoutMs);
                            if (have > 0) { request.Headers.Range = new RangeHeaderValue(have, null); }

                            using (HttpResponseMessage response = Http.Value
                                       .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                                       .GetAwaiter().GetResult())
                            {
                                awaitingAnswer = false;
                                if (have > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                                {
                                    // Nothing after the bytes on disk. "bytes */N" says how long the file is: as long as what
                                    // is here, it is whole (a finished download that was never moved into place); otherwise
                                    // what is here is not a prefix of this file, and it goes.
                                    long serverLength = response.Content.Headers.ContentRange?.Length ?? -1;
                                    if (serverLength == have || (serverLength < 0 && expectedBytes > 0 && have == expectedBytes))
                                    {
                                        Logger.Info("[Model] " + what + ": the server says the " + have + " bytes on disk are the whole file.");
                                        onProgress?.Invoke(have, have);
                                        NoteEnd(what, "was already whole on disk");
                                        return true;
                                    }
                                    Logger.Info("[Model] " + what + ": the server refused to carry on from " + have + " bytes (its file is "
                                                + (serverLength >= 0 ? serverLength + " bytes" : "of unknown length") + ") — starting again.");
                                    TryDelete(partPath);
                                    have = 0;
                                    throw new IOException("the server refused the resume point");
                                }

                                bool resumed = have > 0 && response.StatusCode == HttpStatusCode.PartialContent;
                                if (have > 0 && !resumed && response.IsSuccessStatusCode)
                                {
                                    // A 200: the whole file is coming again, and appending it would splice two copies together.
                                    Logger.Info("[Model] " + what + ": the server ignored the request to carry on — starting again.");
                                    have = 0;
                                }

                                if (!response.IsSuccessStatusCode)
                                {
                                    int code = (int)response.StatusCode;
                                    // A missing or forbidden file will not come back by asking again; a busy server may.
                                    if (code >= 400 && code < 500 && code != 408 && code != 429)
                                    {
                                        error = Localization.F("Download failed: {0}",
                                            Localization.F("the server answered {0} ({1})", code, response.ReasonPhrase ?? ""));
                                        Logger.Warn("[Model] " + what + ": the server refused the download: " + code + " " + response.ReasonPhrase);
                                        NoteEnd(what, "refused by the server (" + code + ")");
                                        return false;
                                    }
                                    throw new HttpRequestException("the server answered " + code + " (" + response.ReasonPhrase + ")");
                                }

                                long? length = response.Content.Headers.ContentLength;
                                long serverTotal = resumed
                                    ? (response.Content.Headers.ContentRange?.Length ?? (length.HasValue ? have + length.Value : -1))
                                    : (length ?? -1);
                                if (serverTotal > 0) { total = serverTotal; }
                                if (resumed)
                                {
                                    Logger.Info("[Model] " + what + ": resumed at " + have + " of " + total + " bytes.");
                                }

                                onPhase?.Invoke(Phase.Downloading, attempt, MaxAttempts);
                                onProgress?.Invoke(have, total);
                                NoteNow(what, have, total, attempt, "downloading");

                                using (Stream source = response.Content.ReadAsStream(timeout.Token))
                                using (var dest = new FileStream(partPath, resumed ? FileMode.Append : FileMode.Create,
                                                                 FileAccess.Write, FileShare.None, 1 << 17))
                                {
                                    var buffer = new byte[1 << 17];
                                    while (true)
                                    {
                                        // The stall clock restarts at every read: a line that is slow but moving is never cut off,
                                        // one that has gone silent is.
                                        timeout.CancelAfter(StallTimeoutMs);
                                        int read = source.ReadAsync(buffer, 0, buffer.Length, timeout.Token).GetAwaiter().GetResult();
                                        if (read <= 0) { break; }
                                        dest.Write(buffer, 0, read);
                                        have += read;
                                        if (total > 0 && have > total)
                                        {
                                            throw new IOException("more bytes arrived than the server said the file holds");
                                        }
                                        long now = clock.ElapsedMilliseconds;
                                        if (now - lastReportMs >= 100)
                                        {
                                            lastReportMs = now;
                                            onProgress?.Invoke(have, total);
                                            NoteNow(what, have, total, attempt, "downloading");
                                        }
                                    }
                                }
                            }
                        }

                        onProgress?.Invoke(have, total);
                        // The server said how big it was: anything short is a connection that ended early — what a resume is for.
                        if (total > 0 && have < total)
                        {
                            throw new IOException("the connection ended at " + have + " of " + total + " bytes");
                        }
                        NoteEnd(what, "done, " + Mb(have) + " in " + (int)clock.Elapsed.TotalSeconds + " s"
                                      + (attempt > 1 ? " (" + attempt + " tries)" : ""));
                        return true;
                    }
                    catch (Exception) when (cancelled())
                    {
                        error = Localization.T("The download was cancelled.");
                        Logger.Info("[Model] " + what + ": download cancelled at " + have + " bytes (kept, to carry on next time).");
                        NoteEnd(what, "cancelled at " + Mb(have));
                        return false;
                    }
                    catch (Exception ex) when (IsDiskFull(ex))
                    {
                        error = Localization.T("The drive with Tempo's models folder is full. Free some space, then press Download again — what has arrived so far is kept.");
                        Logger.Warn("[Model] " + what + ": the disk is full at " + have + " bytes.");
                        NoteEnd(what, "the disk is full");
                        return false;
                    }
                    catch (Exception ex)
                    {
                        string why = (ex is OperationCanceledException
                            ? (awaitingAnswer ? "the server did not answer for " + (HeaderTimeoutMs / 1000) + " s"
                                              : "no data arrived for " + (StallTimeoutMs / 1000) + " s")
                            : Inner(ex).Message).TrimEnd('.', ' ');
                        if (attempt >= MaxAttempts)
                        {
                            error = Localization.F("The download kept failing, even after {0} tries ({1}). Please try again.", MaxAttempts, why)
                                    + " " + Localization.T("What has arrived so far is kept: pressing Download carries on from there.");
                            Logger.Warn("[Model] " + what + ": the download gave up after " + attempt + " tries at " + have + " bytes: " + why);
                            NoteEnd(what, "gave up after " + attempt + " tries (" + why + ")");
                            return false;
                        }
                        Logger.Warn("[Model] " + what + ": try " + attempt + " of " + MaxAttempts + " stopped at " + have
                                    + (total > 0 ? " of " + total : "") + " bytes (" + why + ") — carrying on.");
                        onPhase?.Invoke(Phase.Resuming, attempt + 1, MaxAttempts);
                        NoteNow(what, have, total, attempt + 1, "waiting to carry on");
                        int pause = RetryPauseMs[Math.Min(attempt - 1, RetryPauseMs.Length - 1)];
                        if (userCancel.Token.WaitHandle.WaitOne(pause) || cancelled())
                        {
                            error = Localization.T("The download was cancelled.");
                            NoteEnd(what, "cancelled at " + Mb(have));
                            return false;
                        }
                        // The loop asks again, from `have` onward when a partial file is there.
                        try { have = File.Exists(partPath) ? new FileInfo(partPath).Length : 0; } catch { have = 0; }
                    }
                }
            }
        }

        private static Exception Inner(Exception ex)
        {
            while (ex.InnerException != null && (ex is HttpRequestException || ex is AggregateException)) { ex = ex.InnerException; }
            return ex;
        }

        /// <summary>ERROR_DISK_FULL / ERROR_HANDLE_DISK_FULL: asking again cannot help.</summary>
        internal static bool IsDiskFull(Exception ex)
        {
            for (Exception e = ex; e != null; e = e.InnerException)
            {
                int code = e.HResult & 0xFFFF;
                if (e is IOException && (code == 112 || code == 39)) { return true; }
            }
            return false;
        }

        /// <summary>The file's SHA-256 (lower-case hex), or null when cancelled part-way.</summary>
        internal static string Sha256Of(string path, Func<bool> isCancelled)
        {
            using (var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256))
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan))
            {
                var buf = new byte[1 << 20];
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    if (isCancelled != null && isCancelled()) { return null; }
                    hash.AppendData(buf, 0, n);
                }
                return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            }
        }

        /// <summary>
        /// Moves a finished, checked download into place. An antivirus often holds a file it has just seen being written: the
        /// move is tried again for about two seconds before it gives up — and then the ".part" file stays, whole, so the next
        /// attempt finds it complete and only moves it.
        /// </summary>
        internal static void MoveIntoPlace(string partPath, string finalPath)
        {
            for (int i = 0; ; i++)
            {
                try
                {
                    if (File.Exists(finalPath)) { File.Delete(finalPath); }
                    File.Move(partPath, finalPath);
                    return;
                }
                catch (IOException) when (i < 10) { Thread.Sleep(200); }
                catch (UnauthorizedAccessException) when (i < 10) { Thread.Sleep(200); }
            }
        }

        private static string SafeName(string url)
        {
            try { return Path.GetFileName(new Uri(url).AbsolutePath); } catch { return "a model"; }
        }

        private static void TryDelete(string path)
        {
            try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) { File.Delete(path); } } catch { }
        }
    }
}

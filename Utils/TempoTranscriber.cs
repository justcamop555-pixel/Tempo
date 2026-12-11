using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Whisper.net;

namespace AutoClicker.Utils
{
    /// <summary>What audio Tempo's own caption engine listens to.</summary>
    public enum CaptureMode
    {
        /// <summary>Pick automatically: system audio if a speaker exists, else microphone.</summary>
        Auto = 0,
        /// <summary>The PC's audio output (loopback) - needs a playback device.</summary>
        SystemAudio = 1,
        /// <summary>A microphone / input device.</summary>
        Microphone = 2
    }

    /// <summary>
    /// Tempo's own Live Captions engine - an alternative to driving Windows Live
    /// Captions. It captures audio (the PC's output via WASAPI loopback, or a
    /// microphone), down-mixes and resamples to the 16 kHz mono PCM Whisper expects,
    /// and runs Whisper locally to turn it into text. Recognised text is raised on
    /// <see cref="TextRecognized"/> on a background thread; the UI marshals it onto
    /// the caption overlay.
    ///
    /// Important: loopback capture records what a *speaker/playback device* is
    /// playing. On a PC with no audio output device there is nothing to capture, so
    /// the engine now detects that, can fall back to a microphone, and reports an
    /// honest status instead of sitting silently on "Listening…".
    ///
    /// Everything is best-effort and offline: no audio leaves the machine. Whisper
    /// is processed in fixed windows (a few seconds each) on a worker thread, so a
    /// slow machine just produces captions a little behind rather than freezing.
    ///
    /// Note: this depends on NAudio and Whisper.net (NuGet) plus a Whisper model
    /// file on disk (see <see cref="WhisperModelManager"/>). Those restore on a
    /// normal Windows build.
    /// </summary>
    public sealed class TempoTranscriber : IDisposable
    {
        // Whisper requires 16 kHz, mono, 32-bit float samples.
        private const int WhisperSampleRate = 16000;
        // How many seconds of audio to transcribe per pass, and how much of the
        // previous pass to carry forward as context. Whisper is NOT a streaming
        // engine - it needs a couple of seconds of audio to recognise words - so
        // sub-second "live" updates like Windows 11 aren't possible. A ~2.0 s window
        // with ~0.5 s overlap (a fresh result roughly every ~1.5 s) is about as
        // responsive as a local Whisper model gets without hurting accuracy.
        // Window/overlap sizing is an accuracy-vs-latency trade. 2.0 s windows kept
        // captions snappy but gave Whisper so little context that words came out
        // garbled at times; 2.8 s materially improves recognition (whole phrases per
        // pass) while captions still update roughly every couple of seconds. The
        // overlap keeps boundary words seen whole by both passes — the SEAM is where
        // the most visible errors live ("sentence." re-heard as "sentence.
        // sentence"), so it was widened 0.6 → 0.75 s: each pass gets more shared
        // context at the join, and the step even shortens slightly (2.2 → 2.05 s,
        // marginally faster updates). Costs ~12% more compute; trivial for the GPU
        // and the light models, and the too-slow ladder still guards the rest.
        private const double WindowSeconds = 2.8;
        private const double OverlapSeconds = 0.75;
        // The furthest behind live audio captions are ever allowed to fall. Audio
        // older than this is discarded rather than queued (see TranscribeLoop): on an
        // engine that can't keep pace, a generous buffer doesn't rescue the words, it
        // just makes every word arrive late — permanently.
        private const double MaxBacklogSeconds = 3.0;
        // A chunk that took this many times its own length to decode is one no lighter decoding can rescue: the model
        // is stepped down at once instead of after the beam rung (see the too-slow ladder in TranscribeLoop).
        private const double HopelessFactor = 3.0;
        // How sure a slow language-detecting chunk must be (its average token probability) to lock its language at once
        // instead of after LanguageLock.LockAfter agreeing chunks (see the session language lock in TranscribeLoop).
        private const double FastLockProb = 0.5;
        // whisper.cpp skips any input shorter than one second outright ("input is too short - 914 ms < 1000 ms"), and a
        // whole second still counts as short. A word said on its own after a pause — "Testing.", "Two.", "Hello." — makes
        // a quick-start chunk of 0.8–1.0 s, so it came out as nothing at all: 3 of 7 isolated words, a whole "Can you hear
        // me?" and a quiet "Left channel" were lost in scratchpad/caprecall's audio-test clips. Shorter chunks are padded
        // to this with digital silence (Whisper pads every input to 30 s inside anyway).
        private const int MinDecodeSamples = WhisperSampleRate * 5 / 4;

        private IWaveIn _capture;
        private WhisperFactory _factory;
        private WhisperProcessor _processor;

        private readonly object _bufferLock = new object();
        private readonly List<float> _mono16k = new List<float>();
        // Wakes the transcribe worker the moment fresh audio lands. Without it the
        // worker polled the buffer on a fixed 50 ms timer, adding up to a whole
        // tick of dead waiting to every caption; signalled, the pass starts the
        // instant enough sound has arrived. Never disposed while a worker can
        // still be waiting on it (the instance is reused across start/stop).
        private readonly SemaphoreSlim _samplesReady = new SemaphoreSlim(0, 1);
        private CancellationTokenSource _cts;
        private Task _worker;

        /// <summary>
        /// Guards the hand-off of the native Whisper objects between StartCore (which
        /// creates them and the worker that owns them) and Stop (which decides whether
        /// anyone is left to free them). Held only around those few field assignments —
        /// never across model loading, inference or disposal.
        /// </summary>
        private readonly object _lifecycleLock = new object();
        private volatile bool _running;
        // True while the model is loading on a background thread (before listening
        // actually begins), so we don't double-start and Stop() can cancel a load.
        private volatile bool _starting;

        // Resampling state: the source format (from the capture device) varies, so
        // we convert each captured buffer to 16 kHz mono on the fly.
        private WaveFormat _sourceFormat;

        // Continuous-stream resampler state, carried ACROSS capture buffers. Each
        // 40 ms buffer used to be resampled in isolation, which threw away the
        // fractional read position at every buffer end — on non-integer ratios
        // (44.1 kHz → 16 kHz, the most common mic/speaker rate after 48 kHz) that
        // discarded a fraction of a sample ~25× per second, a periodic timing
        // discontinuity at every seam in the audio Whisper hears. Carrying the
        // phase (and the previous buffer's last sample for interpolation across
        // the boundary) makes the stream seamless, exactly as if the whole session
        // were resampled in one pass. Touched only on the capture thread.
        private double _resamplePos;
        private float _resampleTail;
        private bool _resampleHasTail;

        // Grow-only scratch buffers for the capture hot path (conversion → downmix
        // → resample). The capture callback fires ~25×/s and previously allocated
        // three fresh arrays each time (~1 MB/s of Gen0 garbage while captioning);
        // reusing scratch keeps the steady state allocation-free. Only ever touched
        // on the (single) capture thread.
        private float[] _convScratch = Array.Empty<float>();
        private float[] _monoScratch = Array.Empty<float>();
        private float[] _outScratch = Array.Empty<float>();

        // DC-offset / rumble removal: a one-pole ~20 Hz high-pass on the mono
        // stream. Cheap microphones ride on a DC bias and HVAC-grade rumble that
        // (a) waste auto-gain headroom and (b) inflate every RMS gate (silence,
        // hot-mic, level meter) with energy that carries no speech. R is derived
        // from the capture rate at (re)open; state carries across buffers so the
        // filter is seamless, like the resampler.
        private float _hpR = 0.9974f;
        private float _hpPrevIn, _hpPrevOut;
        private bool _hpFresh = true;

        /// <summary>Flat channel average of one frame (the mic-mode downmix).</summary>
        private static float FlatAverage(float[] samples, int offset, int channels)
        {
            float sum = 0f;
            for (int c = 0; c < channels && offset + c < samples.Length; c++)
            {
                sum += samples[offset + c];
            }
            return channels > 0 ? sum / channels : 0f;
        }

        // Input clipping detector: fraction of samples at the rail, smoothed.
        // Clipped audio transcribes BADLY and looks like an engine problem — the
        // Live debug flag tells the user the fix is upstream (lower the app/system
        // volume), not a model change.
        private float _clipEma;
        /// <summary>True while the captured audio is visibly clipping.</summary>
        public bool InputClipping => _clipEma > 0.02f;

        // Live-debug facts for the newest audio-path features: whether the
        // dialogue-forward surround mix is in force, and how many end-of-utterance
        // EARLY takes have fired (each one is up to a second of latency saved —
        // the counter proves the feature is actually engaging on real content).
        private volatile bool _surroundActive;
        private volatile int _earlyTakes;
        /// <summary>True while ≥6-channel loopback is being centre-mixed for dialogue.</summary>
        public bool SurroundMixActive => _surroundActive;
        /// <summary>End-of-utterance early decodes this session (latency saver).</summary>
        public int EarlyTakes => _earlyTakes;

        // Keep-up telemetry: the ONE number that says whether this model holds
        // real-time pace on this machine (decode time ÷ audio time, smoothed —
        // under 1.0 keeps up, over 1.0 falls behind), plus how many oversized
        // catch-up takes were used to drain a backlog after a hitch.
        private volatile int _rtfX100;
        private volatile int _catchUpTakes;
        /// <summary>Smoothed decode-time ÷ audio-time. Under 1.0 = keeping up. 0 = no data yet.</summary>
        public double RealTimeFactor => _rtfX100 / 100.0;

        /// <summary>
        /// How much audio one inference covers. This is the floor under caption delay:
        /// nothing can be transcribed until its window has finished arriving, so a word
        /// spoken at the START of a window waits this long before decoding even begins.
        /// </summary>
        public static double WindowSizeSeconds => WindowSeconds;

        /// <summary>
        /// Rough delay between a word being SPOKEN and its caption appearing, in seconds — the
        /// fallback until <see cref="MeasuredDelaySeconds"/> has a real figure.
        ///
        /// Three things add up, and separating them is what makes "captions are behind"
        /// diagnosable instead of a shrug:
        ///   • half a STEP on average, waiting for the new audio a pass takes to arrive (the
        ///     window also re-hears the overlap, but that audio was already waited for once),
        ///   • whatever audio is already queued behind that step (the backlog), and
        ///   • the decode itself.
        /// It used to take half the whole window AND count the step still being gathered as
        /// backlog, so the same wait was added twice: measured at 4.3 s against a true 2.0 s.
        /// A backlog that keeps growing means the model cannot hold real-time pace on this
        /// machine — see <see cref="RealTimeFactor"/>.
        /// </summary>
        public double EstimatedDelaySeconds
        {
            get
            {
                if (!IsRunning) { return 0; }
                int stepMs = _stepMsActive > 0 ? _stepMsActive : (int)((WindowSeconds - OverlapSeconds) * 1000);
                return (stepMs / 2000.0) + BacklogSeconds + (_avgInferMs / 1000.0);
            }
        }
        /// <summary>Oversized takes used to drain a queued backlog this session.</summary>
        public int CatchUpTakes => _catchUpTakes;

        // Tracks whether any audio bytes have actually arrived, so a "no audio"
        // watchdog can tell the user nothing is being heard (e.g. no speaker).
        private long _bytesSeen;
        // Whether any NON-silent audio has arrived. With the loopback keep-alive
        // pumping silence, bytes always flow - this flag is what tells "capture is
        // healthy but nothing is playing" from "we're hearing real sound".
        private volatile bool _loudSeen;
        // True while this engine holds the loopback keep-alive (system-audio mode).
        private bool _keepAliveHeld;
        private CaptureMode _activeMode = CaptureMode.Auto;

        // The speaker's volume slider and mute state at the moment capture opened.
        //
        // These matter because WASAPI loopback records the output stream AFTER Windows
        // has applied the volume slider. Captioning system audio at 10% volume hands
        // Whisper a signal roughly a tenth the size of the same video at full volume —
        // and captioning a MUTED speaker hands it digital silence, no matter how loud
        // the video actually is. Neither is visible from the samples alone (quiet and
        // "playing quietly" look identical), so the endpoint is asked directly and the
        // answer is used to explain an empty caption bar instead of leaving the user
        // staring at "Listening…". -1 means "not known / not applicable".
        private volatile float _systemVolume = -1f;
        private volatile bool _systemMuted;
        private long _lastVolumeCheckTick;
        // The last dozen words of the caption as shown (every emission joined, retractions
        // applied), used to strip the duplicated overlap that consecutive (overlapping)
        // chunks would otherwise produce — see JoinSeam and ShownTail.
        private string _lastEmitted = "";
        // Which native engine loaded ("Vulkan" = GPU, "Cpu" = fallback) — shown in
        // the start status so it's obvious why big models are fast (or not).
        private string _runtimeDesc;

        /// <summary>"Vulkan", "Cpu", … once the engine has loaded; null before.</summary>
        public string RuntimeDescription => _runtimeDesc;

        /// <summary>
        /// True while a fullscreen game/video owns the screen. The engine then eases
        /// off: full-length steps only (no earned fast cadence — which multiplies
        /// inference count exactly when the GPU is busiest) and beam search off.
        /// Both restore automatically when the game closes. Captions keep working
        /// throughout — a beat slower, in exchange for the game's frame rate.
        /// </summary>
        public static volatile bool LowImpactMode;

        // ── Live-debug stats (read by the Live Debug window, ~2 Hz) ─────────
        private volatile int _lastInferMs;      // how long the last chunk took
        private volatile int _lastChunkMs;      // how much audio that chunk covered
        private volatile string _langState = "auto-detect";
        private volatile int _levelDb = -60;    // loudness of the latest capture buffer
        // Loudest buffer since the meter last read it; see TakeLevelPeakDb.
        private volatile int _levelPeakDb = -60;
        private volatile int _gainX100 = 100;   // auto-gain applied to the last chunk
        private volatile int _chunksDone;       // transcription passes this session
        private volatile int _chunksSilent;     // chunks skipped as silence
        // Skipped chunks whose loudest moment was within 6 dB of the floor.
        private volatile int _chunksNearMiss;
        private volatile int _emits;            // captions actually shown
        private volatile int _avgInferMs;       // smoothed inference time
        private volatile int _droppedMs;        // audio thrown away by backlog trims
        private volatile int _captureBufMs = 100;
        private volatile string _srcDesc;       // "48 kHz · stereo float" etc.
        private long _lastEmitTick;             // TickCount64 of the last caption (Interlocked)
        private long _lastDropLogMs;            // rate-limits the "falling behind" warning

        // The "falling behind" warning, rolled up (2026-11-16, "improve … tempo log"): one session on the GPU wrote it 25
        // times in an hour, a line every two or three minutes. The first of a stretch is a WARN; the ones within the next
        // ten minutes go to Live debug only and are counted, and the next WARN (or the end of the session) says how many
        // there were and how much audio they cost.
        private const long DropWarnEveryMs = 10 * 60 * 1000;
        private long _dropWarnAtMs;
        private int _dropRollCount;
        private long _dropRollMs;
        private string _dropRollAdvice;

        /// <summary>
        /// When true, every transcription pass logs one [Trace] line (chunk length,
        /// inference time, real-time factor, backlog, gain, the text shown) so the
        /// Live Debug window can watch the pipeline beat by beat. Off by default —
        /// it writes a line every couple of seconds.
        /// </summary>
        public static volatile bool VerboseTrace;

        public int LastInferenceMs => _lastInferMs;
        public int LastChunkMs => _lastChunkMs;

        /// <summary>
        /// Audio already heard that has to wait for a LATER pass: whatever is in the buffer beyond
        /// the step the next pass will take. The audio still arriving to fill that step is not
        /// backlog — counting it, as this used to, reported a full step of "backlog" (~2 s) on an
        /// engine that was keeping up comfortably. Read live, so a decode that runs on shows its
        /// backlog growing instead of a figure frozen at the moment the decode began.
        /// </summary>
        public double BacklogSeconds => Math.Max(0, _bufferedSamples - _needSamples) / (double)WhisperSampleRate;
        public string LanguageState => _langState;
        /// <summary>Loudness Tempo is hearing right now, in dBFS (−60 silent … 0 max).</summary>
        public int LevelDb => _levelDb;

        /// <summary>
        /// The loudest level heard since this was last called, then reset — what an
        /// input meter should be fed.
        /// </summary>
        /// <remarks>
        /// <see cref="LevelDb"/> stays as the instantaneous value for Live debug, where a
        /// point reading is what you want. The METER needs the peak: it is sampled far
        /// more slowly than the audio arrives, so a plain read shows whichever moment it
        /// happened to land on rather than how loud the input actually was.
        ///
        /// Read-and-reset is deliberately non-atomic with the capture thread's write. The
        /// worst case is one buffer's peak landing in the next window instead of this
        /// one, which is invisible on a meter — and worth far more than a lock on the
        /// audio hot path.
        /// </remarks>
        public int TakeLevelPeakDb()
        {
            int v = _levelPeakDb;
            _levelPeakDb = -60;
            return v;
        }
        /// <summary>Auto-gain multiplier applied to the last transcribed chunk.</summary>
        public double AppliedGain => _gainX100 / 100.0;

        /// <summary>
        /// The speaker's volume as 0-1 while captioning system audio, or -1 when it
        /// isn't known (microphone mode, or a device that won't report it). Loopback is
        /// captured after this slider, so it directly sets how loud captions "hear".
        /// </summary>
        public double SystemVolume => _systemVolume;

        /// <summary>True when the speaker being captioned is muted (loopback = silence).</summary>
        public bool SystemMuted => _systemMuted;
        public int ChunksProcessed => _chunksDone;
        public int SilentChunksSkipped => _chunksSilent;
        /// <summary>Of the skipped chunks, how many were only marginally under the gate.</summary>
        public int NearMissSkips => _chunksNearMiss;
        public int CaptionsEmitted => _emits;
        public int AverageInferenceMs => _avgInferMs;
        /// <summary>Audio lost to backlog trims (engine fell behind), in seconds.</summary>
        public double BacklogDroppedSeconds => _droppedMs / 1000.0;
        /// <summary>WASAPI buffer length actually in use, ms (smaller = less delay).</summary>
        public int CaptureBufferMs => _captureBufMs;
        /// <summary>The capture device's native format ("48 kHz · stereo float").</summary>
        public string SourceFormatDescription => _srcDesc;
        /// <summary>Seconds since the last caption reached the screen; −1 if none yet.</summary>
        public double SecondsSinceLastCaption
        {
            get
            {
                long t = Interlocked.Read(ref _lastEmitTick);
                return t == 0 ? -1 : (Environment.TickCount64 - t) / 1000.0;
            }
        }
        // ── Caption SYNC, measured rather than estimated ─────────────────────
        // Every caption the engine puts out comes from a known stretch of audio: the step's first
        // and last sample, in TickCount64 time. So the delay between words being HEARD and their
        // text leaving the engine can be measured, instead of the old sum of guesses — which
        // counted the audio still being gathered for the next pass as "backlog" on top of an
        // average wait for that same audio, and read ~4.3 s while captions were really ~2 s behind
        // (measured with scratchpad/syncprobe, which feeds the real loop speech whose word timings
        // are known).
        private volatile int _syncDelayMs = -1;     // smoothed delay of a caption's middle word; -1 = none yet
        private volatile int _syncNewestMs = -1;    // the last caption's newest words
        private volatile int _syncOldestMs = -1;    // the last caption's oldest words
        private readonly object _syncLock = new object();
        private readonly Queue<KeyValuePair<long, int>> _syncRecent = new Queue<KeyValuePair<long, int>>();
        private long _lastSpokenUtcTicks;           // when the last caption's first word was heard (UTC ticks)
        private volatile int _stepMsActive;         // audio in the last step taken, ms
        private volatile int _needSamples;          // audio the next pass is waiting for
        private volatile int _bufferedSamples;      // audio sitting in the buffer right now
        private long _decodeStartTick;              // non-zero while a decode is running
        private long _lastRealDropTick;             // when audio with sound in it was last thrown away
        private volatile int _lastRealDropMs;
        private volatile int _worstInferMs;         // longest decode in roughly the last minute
        private long _worstInferTick;
        // For the session's line in the log (LogSessionSummary): the longest any word waited, how many captions
        // came late, and when a late one was last logged. "Captions came 15-30 s late" (2026-11-02) left nothing in
        // the log to tell a slow engine from words that were never heard.
        private volatile int _sessionWorstDelayMs;
        private volatile int _lateCaptions;
        private long _lastLateLogTick;
        private const int LateCaptionMs = 6000;

        /// <summary>
        /// Seconds between words being heard and their caption leaving the engine, smoothed over
        /// the last few captions (the middle word of each), or −1 before the first caption. The
        /// caption bar's word-by-word reveal comes on top of this.
        /// </summary>
        public double MeasuredDelaySeconds => _syncDelayMs < 0 ? -1 : _syncDelayMs / 1000.0;

        /// <summary>The most recent caption's NEWEST words: seconds after they were heard, or −1.</summary>
        public double LastCaptionNewestDelaySeconds => _syncNewestMs < 0 ? -1 : _syncNewestMs / 1000.0;

        /// <summary>The most recent caption's OLDEST words: seconds after they were heard, or −1.</summary>
        public double LastCaptionOldestDelaySeconds => _syncOldestMs < 0 ? -1 : _syncOldestMs / 1000.0;

        /// <summary>The longest any word waited, among captions from the last 30 seconds; −1 if none.</summary>
        public double WorstRecentDelaySeconds
        {
            get
            {
                lock (_syncLock)
                {
                    long now = Environment.TickCount64;
                    int worst = -1;
                    foreach (var kv in _syncRecent)
                    {
                        if (now - kv.Key <= 30000 && kv.Value > worst) { worst = kv.Value; }
                    }
                    return worst < 0 ? -1 : worst / 1000.0;
                }
            }
        }

        /// <summary>
        /// When the first word of the most recent caption was HEARD (local time), or
        /// DateTime.MinValue. Transcript lines and exported subtitles are stamped with this rather
        /// than with the moment the text arrived, which is seconds later.
        /// </summary>
        public DateTime LastCaptionSpokenAt
        {
            get
            {
                long t = Interlocked.Read(ref _lastSpokenUtcTicks);
                return t == 0 ? DateTime.MinValue : new DateTime(t, DateTimeKind.Utc).ToLocalTime();
            }
        }

        private volatile int _retractWords;

        /// <summary>
        /// How many of the PREVIOUS caption's last words the most recent caption replaces: 0 almost
        /// always, 1 when the new chunk heard the word the previous one was cut off on ("help" that
        /// was "helping"). Read inside the TextRecognized handler; see JoinSeam.
        /// </summary>
        public int LastCaptionRetractWords => _retractWords;

        /// <summary>When the LAST word of the most recent caption was heard (local time), or DateTime.MinValue.</summary>
        public DateTime LastCaptionSpokenEndAt
        {
            get
            {
                long t = Interlocked.Read(ref _lastSpokenEndUtcTicks);
                return t == 0 ? DateTime.MinValue : new DateTime(t, DateTimeKind.Utc).ToLocalTime();
            }
        }

        private long _lastSpokenEndUtcTicks;

        /// <summary>
        /// How long the decode in progress has been running, in seconds; 0 when none is. A decode
        /// that runs on is what freezes captions — nothing reaches the bar until it returns — and
        /// until now it was invisible for exactly as long as it lasted.
        /// </summary>
        public double CurrentDecodeSeconds
        {
            get
            {
                long t = Interlocked.Read(ref _decodeStartTick);
                return t == 0 ? 0 : (Environment.TickCount64 - t) / 1000.0;
            }
        }

        /// <summary>The longest decode in about the last minute, ms (0 when there has been none).</summary>
        public int WorstRecentInferenceMs =>
            Environment.TickCount64 - Interlocked.Read(ref _worstInferTick) > 60000 ? _lastInferMs : _worstInferMs;

        /// <summary>Seconds since audio that had sound in it was last thrown away, or −1 if never this session.</summary>
        public double SecondsSinceLastDrop
        {
            get
            {
                long t = Interlocked.Read(ref _lastRealDropTick);
                return t == 0 ? -1 : (Environment.TickCount64 - t) / 1000.0;
            }
        }

        /// <summary>How much audio the most recent drop threw away, in seconds.</summary>
        public double LastDropSeconds => _lastRealDropMs / 1000.0;

        /// <summary>Whether the current processor decodes with beam search.</summary>
        public bool BeamActive => _beamActive;
        private volatile string _cadenceTier = "standard";
        /// <summary>The earned caption cadence: standard / fast ×0.75 / very fast ×0.6.</summary>
        public string CadenceTier => _cadenceTier;

        // ── Own-voice filtering (optional) ───────────────────────────────────
        // When the host attaches a SelfVoiceGuard (mic envelope monitor), chunks
        // whose system-audio envelope matches the microphone's — the user's own
        // voice coming back through sidetone / "Listen to this device" / voice-chat
        // monitoring — are skipped instead of captioned as a phantom speaker.
        /// <summary>Attach/detach the mic-envelope guard; null = no filtering.</summary>
        public volatile SelfVoiceGuard OwnVoiceGuard;
        private volatile int _ownVoiceSkipped;
        private volatile int _lastOwnVoiceSimX100;
        private bool _echoNoted;   // "the mic hears the speakers" logged this session (worker thread only)
        /// <summary>Chunks skipped this session because they were the user's own voice.</summary>
        public int OwnVoiceSkippedChunks => _ownVoiceSkipped;
        /// <summary>Similarity (0..1) between the last checked chunk and the mic envelope.</summary>
        public double LastOwnVoiceSimilarity => _lastOwnVoiceSimX100 / 100.0;
        // Own-voice call: envelopes must clearly match. 0.55 is comfortably above
        // the ~0.2-0.3 an unrelated voice scores against a hot mic, and below the
        // ~0.7-0.9 a monitored copy of the same speech scores.
        private const double OwnVoiceSimilarity = 0.55;

        private static bool _runtimeOrderSet;
        private static bool _runtimeGpuRequested;

        /// <summary>
        /// True once the native engine order has been fixed for this process. After
        /// this, <see cref="ConfigureRuntime"/> is a no-op — the CPU/GPU choice can
        /// only change by restarting Tempo. Callers use this to tell the user their
        /// new setting won't take effect yet, instead of silently ignoring it.
        /// </summary>
        public static bool RuntimeLocked => _runtimeOrderSet;

        /// <summary>Whether the engine order this process locked in was GPU-first.</summary>
        public static bool RuntimeGpuRequested => _runtimeGpuRequested;

        private static string _gpuUnavailableReason;

        /// <summary>
        /// Why the GPU engine was declined this run, or null if it wasn't. Set when the
        /// user asked for the GPU but the machine can't provide one — the case that used
        /// to be an invisible fallback.
        /// </summary>
        public static string GpuUnavailableReason => _gpuUnavailableReason;

        /// <summary>
        /// Set once the CPU engine has had to give up quality to keep pace on a machine
        /// that has a usable GPU engine available. Surfaced in Live debug and used to
        /// offer the switch, instead of silently downgrading the model and leaving the
        /// user to conclude captions are just poor on this PC.
        /// </summary>
        public static bool GpuWouldHelp { get; private set; }

        /// <summary>
        /// Before quietly trading accuracy away, say whether this PC has a way out.
        ///
        /// Shrinking the model is a real loss of quality; a machine with a working
        /// Vulkan device can run the SAME model many times faster instead. Tempo already
        /// knew the answer and never told anyone, so people hit the downgrade and
        /// concluded captions were simply poor on their PC.
        ///
        /// Called from BOTH paths that give up on real time — the beam-drop ladder and
        /// the raw "inference is slower than the audio" check. Hooking only the first one
        /// missed the case that actually fires on a fast CPU with a big model, which is
        /// exactly the machine that has a GPU worth using.
        /// </summary>
        private static void NoteGpuCouldHelp()
        {
            try
            {
                if (GpuWouldHelp || RuntimeGpuRequested || !VulkanProbe.HasUsableDevice) { return; }
                GpuWouldHelp = true;
                Logger.Warn("[Captions] this PC HAS a usable GPU engine (" + VulkanProbe.Summary +
                            "). Ticking Settings → Advanced → More caption options → \"Use the graphics card for captions\" and " +
                            "restarting would run this model far faster instead of shrinking it.");
            }
            catch { }
        }

        /// <summary>
        /// Chooses which native engines the loader may use, BEFORE the first model
        /// load (the choice is fixed for the process lifetime). Default: CPU only —
        /// the proven path. With <paramref name="tryGpu"/>, the Vulkan GPU engine is
        /// put first and CPU stays as the automatic fallback if it can't initialise.
        /// </summary>
        public static void ConfigureRuntime(bool tryGpu)
        {
            if (_runtimeOrderSet)
            {
                return;                       // native library already chosen/loaded
            }
            // Ask Vulkan whether a GPU is really there before committing the process to
            // the GPU order. Without this the loader simply fell back to CPU and nothing
            // said so, so "Try GPU engine" could sit ticked forever on a machine that
            // has no Vulkan driver at all while the CPU quietly did all the work.
            if (tryGpu && !VulkanProbe.HasUsableDevice)
            {
                Logger.Warn("[Captions] GPU engine requested but unusable: " + VulkanProbe.Summary +
                            " — staying on the CPU engine.");
                _gpuUnavailableReason = VulkanProbe.Summary;
                tryGpu = false;
            }

            try
            {
                Whisper.net.LibraryLoader.RuntimeOptions.RuntimeLibraryOrder =
                    tryGpu
                        ? new List<Whisper.net.LibraryLoader.RuntimeLibrary>
                        {
                            Whisper.net.LibraryLoader.RuntimeLibrary.Vulkan,
                            Whisper.net.LibraryLoader.RuntimeLibrary.Cpu,
                            Whisper.net.LibraryLoader.RuntimeLibrary.CpuNoAvx
                        }
                        : new List<Whisper.net.LibraryLoader.RuntimeLibrary>
                        {
                            Whisper.net.LibraryLoader.RuntimeLibrary.Cpu,
                            Whisper.net.LibraryLoader.RuntimeLibrary.CpuNoAvx
                        };
                _runtimeOrderSet = true;
                _runtimeGpuRequested = tryGpu;
                Logger.Info("[Captions] engine order: " + (tryGpu ? "GPU (Vulkan) first" : "CPU only") +
                            " (fixed for this run — changing it needs a Tempo restart)");
            }
            catch (Exception ex)
            {
                Logger.Warn("[Captions] couldn't set engine order: " + ex.Message);
            }
        }

        /// <summary>Which audio source the engine should listen to.</summary>
        public CaptureMode Mode { get; set; } = CaptureMode.Auto;

        /// <summary>
        /// "auto" to detect the spoken language, or a Whisper language code ("en",
        /// "es", …) to pin it. Read when a run starts, and again before every step while it
        /// runs, so a new choice applies within a step (TranscribeLoop rebuilds the processor).
        /// </summary>
        public string PreferredLanguage
        {
            get => _preferredLanguage;
            set => _preferredLanguage = value ?? "auto";
        }
        private volatile string _preferredLanguage = "auto";

        // The language StartCore built the session's processor with, handed to TranscribeLoop (which
        // clears it): the choice can change while the model loads, and the loop must know what it HAS.
        private volatile string _builtLanguage;
        // ...and the CHOICE it was built for ("auto" when it was built locked to a carried language).
        private volatile string _builtChoice;

        /// <summary>
        /// The language a detecting session last locked onto, for the next session of this run to start from: every
        /// start of captions — the hotkey, a model stepped down for speed, a restart of the engine — began detecting
        /// again, and on a slow PC each detecting chunk costs a large model ~20 s of the speech (see FastLockProb).
        /// Cleared when a lock is given up (the audio changed language) or the spoken-language choice changes.
        /// </summary>
        private static volatile string _carriedLanguage;
        internal static string CarriedLanguage => _carriedLanguage;

        /// <summary>
        /// The language an EARLIER run of Tempo settled on (the host keeps it in AppSettings.CaptionLastLanguage). A start
        /// with nothing carried in this run begins in it — but only where the first speech can be checked against it
        /// quickly (LanguageCheckMaxMs: the GPU, the small models), so a video in another language moves the lock within a
        /// second instead of being written in the wrong one. Round 30: detecting from nothing took 7–60 s on the user's PC.
        /// </summary>
        public static volatile string RememberedLanguage;

        /// <summary>The language for the host to remember for the next run (what this run carries), or null.</summary>
        public static string LanguageToRemember => _carriedLanguage;

        /// <summary>A Whisper language code: two or three lower-case letters ("en", "haw", "yue").</summary>
        private static bool IsLanguageCode(string code)
        {
            if (string.IsNullOrEmpty(code) || code.Length < 2 || code.Length > 3) { return false; }
            foreach (char c in code) { if (c < 'a' || c > 'z') { return false; } }
            return true;
        }

        /// <summary>
        /// The language a run should BUILD its processor with: the pinned code when one
        /// is set, otherwise "auto". English-only models ignore this — they only ever
        /// speak "en" — which is handled at the call sites.
        /// </summary>
        private string StartLanguage()
        {
            string want = (PreferredLanguage ?? "auto").Trim().ToLowerInvariant();
            return (want.Length == 0 || want == "auto") ? "auto" : want;
        }

        /// <summary>True when the user pinned a specific language rather than "auto".</summary>
        private bool LanguagePinned => StartLanguage() != "auto";

        /// <summary>Raised with newly recognised caption text (background thread).</summary>
        public event Action<string> TextRecognized;

        /// <summary>Raised with a human-readable status/error (background thread).</summary>
        public event Action<string> Status;

        /// <summary>
        /// Raised (once per session) when the model repeatedly needs longer to
        /// transcribe a chunk than the chunk lasts — i.e. it can never keep up and
        /// captions would fall further behind forever. The host is expected to
        /// restart the engine with a smaller model.
        /// </summary>
        public event Action RealTimeTooSlow;

        /// <summary>
        /// Fired after MINUTES of sustained speed headroom (~60 consecutive chunks
        /// each finishing in under 30% of their audio length, game mode excluded).
        /// The other half of the too-slow ladder: a downgrade no longer ratchets —
        /// once whatever was hogging the machine stops, the host can step captions
        /// back up toward the model the user actually chose.
        /// </summary>
        public event Action RealTimeHeadroom;
        private int _headroomChunks;
        private int _slowChunks;
        private bool _slowFired;
        /// <summary>Hopeless chunks in a row (over HopelessFactor × their speech); two ask for a smaller model.</summary>
        private int _hopelessChunks;

        /// <summary>
        /// A language locked FAST (from one slow, confident chunk) that is not carried to the next session yet: it is once
        /// two more chunks have been written under it. A wrong fast guess — on music, a shout, a few words of another
        /// language — would otherwise start every later session in it ("locked: … (as last time)").
        /// </summary>
        private string _fastLockUnconfirmed;
        private int _fastLockConfirmations;

        /// <summary>
        /// Tempo is about to restart this engine itself (a faster model to keep pace): the speech has not changed, so a
        /// fast language lock not yet confirmed is carried to the next session anyway. Each rung of the ladder used to
        /// detect the language again — 22 s of the speech on the user's PC (2026-11-14), while nothing was captioned.
        /// </summary>
        public void CarryLanguageForRestart()
        {
            string fast = _fastLockUnconfirmed;
            if (fast == null || _carriedLanguage != null) { return; }
            _carriedLanguage = fast;
            _fastLockUnconfirmed = null;
            Logger.Info("[Captions] keeping the language '" + fast + "' for the faster model — no second detection.");
        }

        /// <summary>
        /// Checks of a language lock against the audio itself (round 25, 2026-11-15). A lock ended only when three chunks in
        /// a row came out unsure (LanguageLock), and once the audio changes language a lock never does that: decoded as
        /// Spanish, English speech comes out as a confident mix of both — "y luego walk to the Old Market", "El quick brown
        /// fox…", "Gracias por ver el video." at 0.49–0.87 (scratchpad/langcheck) — so the user's English video stayed
        /// captioned in "any language" after a Spanish one. Whisper's own detection on the SAME locked engine hears the
        /// change at once (English at 1.00 on every chunk of speech; music and noise 0.35–0.50), at a price that differs by
        /// two orders of magnitude: ~0.45 s with Large Turbo on the user's RTX 5060, ~24 s with Large Turbo Compact on the
        /// processor (it always runs the encoder over the whole 30 s window). So it is asked for when the audio may have
        /// changed — the sound moved to another app (the host), a session starting in the language of the last one, the
        /// written words looking like another language (EnglishShare), a long pause — and now and then, all by its
        /// measured cost (LanguageCheckAffordable). Attempts left; an unclear answer (music, a shout) spends one.
        /// </summary>
        private volatile int _langCheckAsked;
        private volatile string _langCheckWhy;
        private volatile string _langCheckLast = "";

        /// <summary>The last check of the language lock, for Live debug ("" before any).</summary>
        public string LanguageCheckState => _langCheckLast;

        /// <summary>When the last check ran (Environment.TickCount64; 0 = none yet).</summary>
        public long LanguageCheckTick => Interlocked.Read(ref _langCheckLastTick);
        private long _langCheckLastTick;

        /// <summary>
        /// The most a check may cost. The audio queued behind it is thrown away past MaxBacklogSeconds, so a check much
        /// longer than this costs speech — and 24 s (Large Turbo Compact on the processor) would cost the captions.
        /// </summary>
        private const double LanguageCheckMaxMs = 6000;

        /// <summary>
        /// What a check should cost before one has been measured this session: Whisper's detection runs the encoder over the
        /// whole 30 s window where a decode runs it over the chunk (WithAudioContextSize). Measured (scratchpad/langcheck):
        /// on the RTX 5060 ~0.45 s with Large Turbo (a decode 0.25 s) and 2.4 s with Large v3; on the processor ~7× a decode
        /// (Large Turbo Compact: 24.6 s against 3.4 s).
        /// </summary>
        private double EstimateLanguageCheckMs(bool gpu, string modelPath)
        {
            string file = System.IO.Path.GetFileName(modelPath ?? "").ToLowerInvariant();
            bool heavyDecoder = file.Contains("medium") || (file.Contains("large-v3") && !file.Contains("turbo"));
            if (gpu) { return heavyDecoder ? 2500 : 600; }
            if (_avgInferMs > 0) { return _avgInferMs * 7.0; }
            bool light = file.Contains("tiny") || file.Contains("base") || file.Contains("small");
            return light ? 2500 : 25000;
        }

        /// <summary>The audio may be in another language now (the sound moved to another app): check the lock on the next speech.</summary>
        public void RecheckLanguage(string why)
        {
            _langCheckWhy = why;
            _langCheckAsked = 3;
        }

        // Distinctly English words that make up much of any English sentence and next to none of the other languages Tempo
        // lists ("a", "i", "in", "on", "so", "come" left out: Spanish, Italian, German and French have them too).
        private static readonly HashSet<string> EnglishMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            // Not "he"/"me" (Spanish), "do" (Portuguese), "was"/"will" (German), "okay" (everyone's).
            "the", "and", "to", "of", "is", "you", "that", "it", "for", "with", "this", "are", "have", "not", "we",
            "they", "what", "my", "your", "at", "but", "just", "can", "there", "she", "his", "her",
            "our", "been", "were", "would", "could", "should", "about", "from", "which", "when", "where", "who", "how",
            "why", "if", "or", "all", "out", "up", "get", "like", "know", "think", "going", "really", "yeah",
            "well", "right", "now", "then", "them", "be", "he's", "it's", "that's", "i'm", "don't", "can't",
            "you're", "we're", "they're", "let's", "what's", "here", "over", "into", "after", "because", "some",
        };

        /// <summary>
        /// The share of <paramref name="text"/>'s words that are distinctly English (EnglishMarkers), or -1 with fewer than
        /// four words. Written under a lock to another language, English speech still comes out with its own small words
        /// ("y luego walk to the Old Market", "El quick brown fox jumps over the lazy dog.") — free evidence, no inference.
        /// </summary>
        internal static double EnglishShare(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) { return -1; }
            int words = 0, english = 0;
            foreach (string raw in text.Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string w = raw.Trim('.', ',', '!', '?', ';', ':', '"', '“', '”', '¿', '¡', '(', ')', '…', '-', '—', '\'')
                              .Replace('’', '\'');
                if (w.Length == 0) { continue; }
                words++;
                if (EnglishMarkers.Contains(w)) { english++; }
            }
            return words < 4 ? -1 : (double)english / words;
        }

        public bool IsRunning => _running;

        // True while the engine is running but its audio capture died for good (device
        // unplugged with no replacement, or the reopen budget exhausted). IsRunning
        // stays true, so the host's !IsRunning rescue can't see it — it watches this
        // instead and re-follows the default device when a speaker comes back.
        private volatile bool _captureLost;
        public bool CaptureLost => _captureLost;

        /// <summary>
        /// The capture actually in use, AFTER Auto has been resolved and after any
        /// fallback. <see cref="Mode"/> is only what the UI asked for; this is what the
        /// engine is really listening to.
        ///
        /// The difference is user-visible and was invisible: Auto picks system audio when
        /// a render endpoint exists and the microphone otherwise, and an explicit
        /// SystemAudio request ALSO falls back to the mic when no speaker is found. So a
        /// user on Auto with a disabled speaker gets captioned from their microphone —
        /// captioning the room instead of the video — and nothing said so.
        /// </summary>
        public CaptureMode ActiveMode => _activeMode;

        /// <summary>
        /// True while the model is loading/warming up but before audio is being
        /// transcribed. IsRunning is still false here, so a UI that only knows "on/off"
        /// reports a healthy running engine during what can be a ~20 s wait on the large
        /// model, or reports nothing at all.
        /// </summary>
        public bool IsStarting => _starting;

        /// <summary>
        /// Why the last start gave up (round 47) — what MainForm acts on, where it used to read words in the English status
        /// ("missing", "couldn't"…) and fall back to Windows Live Captions whatever the reason: also with no sound device at
        /// all (a virtual machine), where Windows' captions have nothing to hear either, and on Windows 10, which has none.
        /// </summary>
        public enum StartProblem { None, NoModel, EngineFiles, ModelLoad, NoSoundDevice, NoMicrophone, Capture }

        private volatile StartProblem _startProblem;
        /// <summary>Set by CreateCapture when it opens nothing: which device kind was missing.</summary>
        private volatile StartProblem _captureProblem;

        /// <summary>Why the last start gave up; None while starting, running, or after a start that worked.</summary>
        public StartProblem LastStartProblem => _startProblem;

        /// <summary>Test seam for the start's device check: (any speaker, any microphone) — a PC with none, played by a harness.</summary>
        internal static Func<(bool Render, bool Capture)> AudioPresenceForTest;

        /// <summary>
        /// A start that can't hear anything, told before a model of hundreds of MB is loaded for nothing: no device at all
        /// (a virtual machine often has none), or captions on the microphone and none connected. Null when there is one.
        /// </summary>
        private string NoDeviceProblem(out StartProblem kind)
        {
            kind = StartProblem.None;
            bool hasRender, hasCapture;
            try
            {
                if (AudioPresenceForTest != null)
                {
                    (hasRender, hasCapture) = AudioPresenceForTest();
                }
                else
                {
                    using (var en = new MMDeviceEnumerator())
                    {
                        hasRender = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).Count > 0;
                        hasCapture = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).Count > 0;
                    }
                }
            }
            catch { return null; }   // can't tell: CreateCapture finds out
            if (Mode == CaptureMode.Microphone)
            {
                if (hasCapture) { return null; }
                kind = StartProblem.NoMicrophone;
                return "No microphone is connected, so captions have nothing to hear. Plug one in or turn one on in Windows — "
                       + "captions start by themselves once it appears.";
            }
            if (hasRender || hasCapture) { return null; }   // no speaker: CreateCapture hears the microphone instead
            kind = StartProblem.NoSoundDevice;
            return "This PC has no speakers, headphones or microphone Windows can use, so there is no sound for captions to hear. "
                   + "A virtual machine often has none — turn on its sound in the VM's settings. Captions start by themselves once "
                   + "a sound device appears.";
        }

        // What a start is doing right now, for the start-up stall watch (ScreenStallWatch): which step held the screen.
        private volatile string _startStep = "";
        /// <summary>The start-up step under way ("loading the speech model onto the GPU", …), or "" between starts.</summary>
        public string StartStep => _startStep;

        /// <summary>
        /// Mean per-segment probability of the most recent decoded chunk (0..1), or -1
        /// before anything has been decoded.
        ///
        /// This is the most direct answer to "why is this transcription nonsense?", and
        /// it was being computed on every pass and thrown away: the processor is built
        /// .WithProbabilities() specifically to obtain it, but the running total lived in
        /// two method locals used only to feed the language lock.
        /// </summary>
        public double LastConfidence => _lastConfidenceX1000 < 0 ? -1.0 : _lastConfidenceX1000 / 1000.0;

        private volatile int _lastConfidenceX1000 = -1;

        /// <summary>
        /// Starts capturing system audio and transcribing with the model at
        /// <paramref name="modelPath"/>. Returns false (with a Status message) if it
        /// can't start - e.g. the model file is missing or audio capture fails.
        /// </summary>
        public bool Start(string modelPath)
        {
            if (_running || _starting) return true;
            _startProblem = StartProblem.None;
            _captureProblem = StartProblem.None;

            // A Whisper model is a file; a Nemotron streaming model (round 35) is a folder of ONNX files.
            bool streaming = !string.IsNullOrEmpty(modelPath) && System.IO.Directory.Exists(modelPath);
            if (string.IsNullOrEmpty(modelPath)
                || !(streaming ? NemotronStreaming.IsModelDir(modelPath) : System.IO.File.Exists(modelPath)))
            {
                // Where a model actually comes from: "Settings > Captions" is not a place.
                _startProblem = StartProblem.NoModel;
                RaiseStatus("No speech model is installed. Download one with Models… on the Captions tab.");
                return false;
            }

            // Nothing to hear at all: said now, not after the model has loaded (round 47).
            string noDevice = NoDeviceProblem(out StartProblem deviceKind);
            if (noDevice != null)
            {
                _startProblem = deviceKind;
                RaiseStatus(noDevice);
                return false;
            }

            // Load the model and set up audio on a BACKGROUND thread. The model can be
            // 100+ MB and take several seconds to load and build; doing that here on
            // the UI thread is what made Tempo go "Not Responding" while captions were
            // starting. Start returns immediately; status messages report progress.
            _starting = true;
            _cts = new CancellationTokenSource();
            CancellationToken token = _cts.Token;
            RaiseStatus("Loading the speech model\u2026");
            if (streaming) { Task.Run(() => StartStreamingCore(modelPath, token)); }
            else { Task.Run(() => StartCore(modelPath, token)); }
            return true;
        }

        /// <summary>
        /// The heavy part of starting captions, run off the UI thread: load and build
        /// the model, open audio capture, and kick off the transcription loop. Checks
        /// the cancellation token at each stage so a Stop() during loading is honoured.
        /// </summary>
        private void StartCore(string modelPath, CancellationToken token)
        {
            // ".en" models only understand English; a multilingual model (no ".en"
            // in the file name, e.g. Large Turbo) detects the spoken language, so
            // any game/video in any language gets captioned.
            bool englishOnly = modelPath != null &&
                modelPath.IndexOf(".en.", StringComparison.OrdinalIgnoreCase) >= 0;
            // Build the Whisper objects into LOCALS and publish to the fields only at
            // the very end. Two overlapping StartCores are possible (Stop() during a
            // multi-second model load, then an immediate re-Start passes the gate):
            // with shared fields, the cancelled run's cleanup used to dispose the NEW
            // run's freshly built engine — dead captions that still said "started" —
            // and Stop()'s null-the-fields-first order made its own cleanup a no-op,
            // leaking the loaded native model. Locals give each run sole ownership of
            // what it built until the moment it hands off to the worker.
            WhisperFactory factory = null;
            WhisperProcessor processor = null;
            // One native engine at a time (NativeEngineGate): wait for the previous one to be gone first.
            _startStep = "waiting for the last engine to close";
            EngineLease lease = EngineLease.Take(token);
            if (lease == null)
            {
                _starting = false;   // stopped while waiting
                return;
            }
            bool handedToWorker = false;
            try
            {
                // Everything from here until warm-up completes runs inside the NATIVE
                // engine. If it access-violates (seen with large-v3-turbo) the process
                // dies outright and no catch block below will ever run — so record which
                // model we are about to load FIRST. A marker left behind on the next
                // launch is proof this model killed us, and it gets quarantined.
                CaptionCrashGuard.MarkLoading(System.IO.Path.GetFileName(modelPath), RuntimeGpuRequested);

                try
                {
                    _startStep = "loading the speech model (" + System.IO.Path.GetFileName(modelPath)
                                 + (RuntimeGpuRequested ? ") onto the graphics card" : ") into memory");
                    // Microsoft's Visual C++ runtime before the engine's own files (round 47): Windows' copy, or the one
                    // Tempo carries when this PC has none or an old one.
                    VcRuntime.EnsureLoaded();
                    factory = WhisperFactory.FromPath(modelPath);
                    _startStep = "building the decoder";
                    // Detecting: start from the language the last session locked onto, if there is one (see
                    // CarriedLanguage) — still unlocking by itself if the audio turns out to be something else.
                    string choice = englishOnly ? "en" : StartLanguage();
                    string carried = CarriedLanguage;
                    if (carried == null && choice == "auto")
                    {
                        string remembered = RememberedLanguage;
                        if (IsLanguageCode(remembered)
                            && EstimateLanguageCheckMs(RuntimeGpuRequested, modelPath) <= LanguageCheckMaxMs)
                        {
                            carried = remembered;
                            Logger.Info("[Captions] starting in '" + remembered + "', the language the last run settled on — "
                                        + "checked against the first speech.");
                        }
                    }
                    string builtLanguage = choice == "auto" && carried != null ? carried : choice;
                    processor = BuildProcessor(factory, modelPath, builtLanguage);
                    _builtLanguage = builtLanguage;
                    _builtChoice = choice;

                    // Report which native engine actually loaded (GPU via Vulkan, or
                    // CPU fallback) — decides whether the big models run real-time.
                    try
                    {
                        var lib = Whisper.net.LibraryLoader.RuntimeOptions.LoadedLibrary;
                        _runtimeDesc = lib.ToString();
                        Logger.Info("[Captions] whisper runtime: " + _runtimeDesc);
                    }
                    catch { _runtimeDesc = null; }

                    // Warm-up: the FIRST inference is far slower than steady state —
                    // the CPU pages the whole model in (GPU: compiles pipelines and
                    // uploads weights). Paying that on live audio opened every
                    // session with a backlog spike and a "dropped n s to catch up"
                    // (measured live: medium on CPU dropped 5.6 s exactly once, at
                    // the start, then held pace). Pay it on 1.5 s of silence
                    // instead, while the status still says the model is loading.
                    try
                    {
                        _startStep = "the engine's first run (warm-up, " + (_runtimeDesc ?? "?") + ")";
                        var warmClock = System.Diagnostics.Stopwatch.StartNew();
                        var silence = new float[(int)(WhisperSampleRate * 1.5)];
                        // NO cancellation token here — for exactly the reason the main
                        // transcribe loop documents further down: cancelling a native
                        // inference mid-pass leaves the engine part-way through, and the
                        // dispose that follows then frees a context the native side is
                        // still unwinding out of. That is a hard access violation which
                        // no try/catch can intercept, and it was reproducible by turning
                        // captions OFF a few seconds after turning them on — right in the
                        // middle of the large model's ~20 s warm-up.
                        //
                        // The warm-up is one fixed 1.5 s buffer, so letting it finish
                        // costs a bounded wait on a background thread that the user never
                        // sees; the cancellation check immediately after it then disposes
                        // safely, once the native call has genuinely returned.
                        var warm = processor.ProcessAsync(silence).GetAsyncEnumerator();
                        try { while (warm.MoveNextAsync().AsTask().GetAwaiter().GetResult()) { } }
                        finally { warm.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                        warmClock.Stop();
                        // Survived the native load AND a real inference — this model is
                        // proven good, so clear the crash marker.
                        CaptionCrashGuard.MarkLoaded();
                        Logger.Info("[Captions] engine warmed up in " + warmClock.ElapsedMilliseconds +
                                    " ms — first real chunk starts at full speed.");
                    }
                    catch (OperationCanceledException)
                    {
                        // Stop() during warm-up: the cancellation check right after
                        // the load block exits cleanly — no error status needed.
                    }
                    catch (Exception wex)
                    {
                        Logger.Info("[Captions] warm-up skipped: " + wex.Message);
                    }
                }
                catch (Exception ex)
                {
                    string msg = ex.Message ?? "";
                    if (msg.IndexOf("runtime", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        msg.IndexOf("library", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        msg.IndexOf("native", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        ex is DllNotFoundException)
                    {
                        _startProblem = StartProblem.EngineFiles;
                        // The engine's files are there (they unpack with Tempo); what they need from Windows may not be
                        // (round 47): said by name rather than "reinstall Tempo", which never helped.
                        string runtime = VcRuntime.DiagnoseLoadFailure();
                        Logger.Warn("[Captions] the Whisper engine didn't load: " + msg + (runtime != null ? " · " + runtime : ""));
                        if (runtime != null)
                        {
                            RaiseStatus("Tempo's Whisper speech engine couldn't load: {0} Pick a Nemotron model with Models… (it doesn't "
                                        + "need it), or install Microsoft's Visual C++ Redistributable (x64).", runtime);
                        }
                        else
                        {
                            RaiseStatus("Tempo's Whisper speech engine couldn't load on this PC ({0}). Pick a Nemotron model with "
                                        + "Models… on the Captions tab — it runs on a different engine.", msg);
                        }
                    }
                    else
                    {
                        _startProblem = StartProblem.ModelLoad;
                        RaiseStatus("Couldn't load the speech model: {0}", ex.Message);
                    }
                    try { processor?.Dispose(); } catch { }
                    try { factory?.Dispose(); } catch { }
                    lease.Release();
                    _starting = false;
                    return;
                }

                // The user may have turned captions off while the model was loading.
                if (token.IsCancellationRequested)
                {
                    try { processor?.Dispose(); } catch { }
                    try { factory?.Dispose(); } catch { }
                    lease.Release();
                    _starting = false;
                    return;
                }

                ResetSessionStats();
                _streaming = false;
                _startStep = "opening the audio";
                _capture = CreateCapture(out string captureError, out string captureDesc);
                _startStep = "captioning";
                if (_capture == null)
                {
                    _startProblem = _captureProblem != StartProblem.None ? _captureProblem : StartProblem.Capture;
                    RaiseStatus(captureError ?? "No audio device is available to listen to.");
                    try { processor?.Dispose(); } catch { }
                    try { factory?.Dispose(); } catch { }
                    lease.Release();
                    _starting = false;
                    return;
                }

                if (token.IsCancellationRequested)
                {
                    try { _capture.Dispose(); } catch { }
                    _capture = null;
                    try { processor?.Dispose(); } catch { }
                    try { factory?.Dispose(); } catch { }
                    lease.Release();
                    _starting = false;
                    return;
                }

                _sourceFormat = _capture.WaveFormat;
                _srcDesc = DescribeFormat(_sourceFormat);
                ResetResampler();
                _capture.DataAvailable += OnDataAvailable;
                _capture.RecordingStopped += OnRecordingStopped;

                lock (_bufferLock) { _mono16k.Clear(); }

                _running = true;
                _starting = false;

                // Publishing the processor and CREATING THE WORKER must be atomic with
                // respect to Stop(). They used to be two separate statements, and a Stop
                // landing between them was a use-after-free:
                //
                //   Stop() read `_worker != null` -> false (not assigned yet), saw a
                //   published `_processor`, and disposed it immediately — then this
                //   method carried on and handed those freed native objects to the
                //   worker. The next inference wrote through a dangling pointer and the
                //   process died with an access violation inside ggml-cpu-whisper.dll.
                //
                // That is the "turn captions on, then off, and Tempo vanishes" crash,
                // and the large model's ~20 s load holds the window open the whole time
                // the user is waiting and most likely to change their mind.
                //
                // Under the lock Stop() can only ever see BOTH published (so the worker
                // owns disposal) or NEITHER (so Stop owns it) — never one without the
                // other.
                lock (_lifecycleLock)
                {
                    if (token.IsCancellationRequested)
                    {
                        // Stopped while we were still loading. Don't publish and don't
                        // start a worker for a session the user has already cancelled —
                        // clean up here instead.
                        try { processor?.Dispose(); } catch { }
                        try { factory?.Dispose(); } catch { }
                        lease.Release();
                        _running = false;
                        return;
                    }

                    _processor = processor;
                    _factory = factory;

                // Capture the Whisper objects this run owns. The worker uses these
                // locals and disposes them in its finally - AFTER transcription has
                // fully finished - so the processor is never disposed mid-inference
                // (the cause of intermittent crashes when stopping captions). Using
                // locals (not the fields) also means a quick stop+restart can't make
                // an old worker dispose the new run's processor.
                var holder = new ProcessorHolder { P = processor };
                WhisperFactory ownedFactory = factory;
                string ownedModelPath = modelPath;
                bool multilingual = !englishOnly;
                EngineLease ownedLease = lease;
                _worker = Task.Run(async () =>
                {
                    try { await TranscribeLoop(ownedFactory, holder, ownedModelPath, multilingual, token); }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { Logger.Warn("Transcribe worker stopped: " + ex.Message); }
                    finally
                    {
                        // holder.P is whatever processor is CURRENT at exit (the
                        // language lock may have swapped it mid-session).
                        try { holder.P?.Dispose(); } catch { }
                        try { ownedFactory?.Dispose(); } catch { }
                        // Only now, with its native objects gone, may the next engine load (NativeEngineGate).
                        ownedLease.Release();
                    }
                });
                handedToWorker = true;
                }   // end lock (_lifecycleLock)

                _capture.StartRecording();

                // Loopback goes silent-idle when nothing plays (see LoopbackKeepAlive);
                // hold the keep-alive so the very first moments of any sound are heard.
                EnsureKeepAlive();

                string engineTag = _runtimeDesc == null ? ""
                    : _runtimeDesc.StartsWith("Cpu", StringComparison.OrdinalIgnoreCase)
                        ? " \u00b7 CPU engine"
                        : " \u00b7 GPU engine (" + _runtimeDesc + ")";
                RaiseStatus("Tempo Live Captions started \u00b7 {0}{1}", captureDesc, engineTag);

                // Watchdog: if no audio arrives within a few seconds, say why instead
                // of leaving the bar on "Listening…" forever.
                StartNoAudioWatchdog();
            }
            catch (Exception ex)
            {
                _startProblem = StartProblem.Capture;
                RaiseStatus("Couldn't start audio capture: {0}", ex.Message);
                _starting = false;
                Stop();
                // The worker owns the engine (and the gate) once it exists; before that, this start still holds both.
                if (!handedToWorker)
                {
                    try { processor?.Dispose(); } catch { }
                    try { factory?.Dispose(); } catch { }
                    lease.Release();
                }
            }
        }

        /// <summary>
        /// One native speech engine alive at a time. Stop() never waits for the engine — its worker frees the native objects
        /// itself once the decode in flight returns (seconds, for a big model) — so a quick stop-and-start (the too-slow
        /// ladder's switch to a faster model) loaded the next model WHILE the last one was being freed. On the GPU that
        /// corrupted the process heap: 2026-11-15 02:36:33, Large v3 → Base on the RTX 5060, Tempo gone with 0xc0000374
        /// in ntdll the moment Base's Vulkan engine came up. A start now waits for the previous engine to be gone: up to a
        /// minute on the GPU (a decode in flight always ends), 5 s on the CPU, where two engines side by side have never
        /// failed and a slow decode should not hold the faster model back.
        /// </summary>
        private static readonly SemaphoreSlim NativeEngineGate = new SemaphoreSlim(1, 1);

        /// <summary>A start's hold on <see cref="NativeEngineGate"/>, given back exactly once, after its engine is freed.</summary>
        private sealed class EngineLease
        {
            private int _released;
            private bool _held;

            /// <summary>Waits for the gate (see NativeEngineGate). Null when stopped while waiting.</summary>
            public static EngineLease Take(CancellationToken token)
            {
                var lease = new EngineLease();
                int waitMs = RuntimeGpuRequested ? 60000 : 5000;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    lease._held = NativeEngineGate.Wait(waitMs, token);
                }
                catch (OperationCanceledException)
                {
                    return null;
                }
                if (!lease._held)
                {
                    Logger.Warn("[Captions] the previous speech engine was still finishing after " + waitMs / 1000
                                + " s — loading the next one beside it.");
                }
                else if (clock.ElapsedMilliseconds > 250)
                {
                    Logger.Info("[Captions] waited " + clock.ElapsedMilliseconds + " ms for the previous speech engine to finish before loading the next.");
                }
                return lease;
            }

            public void Release()
            {
                if (Interlocked.Exchange(ref _released, 1) != 0 || !_held) { return; }
                try { NativeEngineGate.Release(); } catch { }
            }
        }

        /// <summary>Every per-session counter and reading back to "nothing yet" — for both engines' starts.</summary>
        private void ResetSessionStats()
        {
            _bytesSeen = 0;
            _loudSeen = false;
            _lastEmitted = "";
            _echoNoted = false;
            _captureRestarts = 0;   // fresh session, fresh device-change budget
            _slowChunks = 0;
            _slowFired = false;
            _hopelessChunks = 0;
            _fastLockUnconfirmed = null;
            _fastLockConfirmations = 0;
            // Fresh session, fresh debug numbers.
            _chunksDone = 0;
            _chunksSilent = 0;
            _chunksNearMiss = 0;
            _noSpeechDropped = 0;
            _drafts = 0;
            _draftShowing = false;
            _vadSkipped = 0;
            _vadHistory = Array.Empty<float>();
            _emits = 0;
            _avgInferMs = 0;
            _droppedMs = 0;
            _dropWarnAtMs = 0;
            _dropRollCount = 0;
            _dropRollMs = 0;
            _rtfX100 = 0;
            _lastConfidenceX1000 = -1;
            _earlyTakes = 0;
            _catchUpTakes = 0;
            _syncDelayMs = -1;
            _syncNewestMs = -1;
            _syncOldestMs = -1;
            _sessionWorstDelayMs = 0;
            _lateCaptions = 0;
            Interlocked.Exchange(ref _lastLateLogTick, 0);
            lock (_syncLock) { _syncRecent.Clear(); }
            Interlocked.Exchange(ref _lastSpokenUtcTicks, 0);
            Interlocked.Exchange(ref _lastSpokenEndUtcTicks, 0);
            _stepMsActive = 0;
            _needSamples = 0;
            _bufferedSamples = 0;
            Interlocked.Exchange(ref _decodeStartTick, 0);
            Interlocked.Exchange(ref _lastRealDropTick, 0);
            _lastRealDropMs = 0;
            _worstInferMs = 0;
            Interlocked.Exchange(ref _worstInferTick, 0);
            _levelDb = -60;
            _gainX100 = 100;
            // Unknown until this session's capture actually opens — never report a
            // volume/mute reading left over from a previous run.
            _systemVolume = -1f;
            _systemMuted = false;
            Interlocked.Exchange(ref _lastEmitTick, 0);
            _streamDetail = "";
            _streamLines = 0;
        }

        // ── Nemotron streaming (round 35) ───────────────────────────────────────────────────────────────────────────────
        //
        // NVIDIA's Nemotron streaming models (NemotronStreaming) hear the sound as it arrives, 560 ms at a time, and their
        // words never change once out. None of the Whisper machinery applies — no windows, carries or seams, no beam, no
        // language lock, no too-slow ladder of decode settings — so they have a loop of their own (StreamLoop), fed from the
        // same capture (OnDataAvailable → _mono16k) and answering to the same gates: the voice detection (unless song lyrics
        // are let through), the own-voice filter, the backlog cap. A word goes on the bar as final once the next word has
        // begun or a punctuation mark has closed it; the word still growing shows as a draft.

        private volatile bool _streaming;
        private volatile string _streamDetail = "";
        private volatile int _streamLines;

        /// <summary>True when the session runs a Nemotron streaming model.</summary>
        public bool IsStreamingEngine => _streaming;

        /// <summary>Live debug: the streaming engine's own line ("2 threads · 560 ms chunks · 14 lines · hearing de"), or "".</summary>
        public string StreamingDetail => _streaming ? _streamDetail : "";

        // The longest line (the engine's endpoint rule 3) — a backstop: a line is started afresh at the first rest once it
        // is StreamSentenceResetSec long (policy 1), where rule 3 cuts wherever it is.
        private const float StreamMaxLineSec = 60f;

        /// <summary>
        /// What a pause (the engine's endpoint) does to the line: 0 = a new line in the same stream (sherpa-onnx's Reset);
        /// 1 = nothing — the words are out, the line goes on, and a long one is started afresh (a new stream) at the next
        /// rest; 2 = a new stream at every pause. Measured (scratchpad/nemocheck, 2026-11-21, the twelve caprecall clips):
        /// Reset lost the first word after a pause — "We", "two", "I can" (518 of 554 words, against 531 for 1 and 525 for
        /// 2). A new stream starts the engine cold, and with music under the speech it lost "Pack my" after a pause, and the
        /// 40-language model lost "The" (it detects the language again from nothing). So 1: nothing is restarted while
        /// sound goes on. (It wrote the sentence after a pause's full stop in lower case — "Testing. one two." — until
        /// the next words were given their capital: StreamLoop's Emit.) A harness switch (nemocheck --policy).
        /// </summary>
        internal static int StreamLinePolicy = 1;

        /// <summary>A pause after words the model left unpunctuated ends them with a full stop (nemocheck --nostops).</summary>
        internal static bool PauseFullStops = true;

        /// <summary>The engine's endpoint: quiet after the last word that counts as a pause (nemocheck --pause).</summary>
        internal static float StreamPauseSec = 1.2f;
        private const double StreamSentenceResetSec = 12;
        // A fresh stream at a pause once this much audio went through the current one: a stream keeps what it was fed, and
        // a session can run for hours.
        private const double StreamRenewSec = 120;
        // Quiet for this long with no words waiting for their line's end: the engine is not fed until there is sound again.
        private const double StreamRestAfterSec = 1.0;
        // Sound before the first block that has some: what the engine hears of a voice's lead-in after a rest.
        private const int StreamPrerollSamples = WhisperSampleRate * 3 / 10;
        // Audio is fed in blocks of at least this much (the engine decodes 560 ms at a time; a few ms per feed is waste).
        private const int StreamMinFeedSamples = WhisperSampleRate * 8 / 100;
        // The voice gate's window around a piece's tokens. The English model puts a token down up to 0.65 s BEFORE Silero
        // calls its word voice; the 40-language model anywhere from the word's start to half a second after the word has
        // ended (nemocheck "isolated" traces, 2026-11-21: "one", "Check" were dropped with 0.3 s before the token).
        private const double VoiceBeforeSec = 0.8;
        private const double VoiceAfterSec = 0.9;

        /// <summary>
        /// One thread. Measured on the user's i5-14400F (scratchpad/nemocheck --ortbench, 69 s of speech fed as it plays,
        /// 2026-11-21): ONE thread decodes at 0.40× real time for 0.41 cores of CPU; TWO decode at 0.25× — and cost 2.49
        /// cores, because ONNX Runtime's worker threads spin between the engine's many small calls (sherpa-onnx offers no
        /// way to turn that off). Captions run beside games: a tenth of a second of delay is the better trade by far. A
        /// PC too slow for one thread is what the too-slow ladder is for (a Whisper model).
        /// </summary>
        private static int StreamingThreads() => 1;

        /// <summary>
        /// StartCore for a Nemotron streaming model (a folder): load it, warm it up, open the audio, start StreamLoop. The
        /// same order and the same hand-over to the worker as the Whisper start (see StartCore for why each step is there).
        /// </summary>
        private void StartStreamingCore(string modelPath, CancellationToken token)
        {
            NemotronStreaming nem = null;
            _startStep = "waiting for the last engine to close";
            EngineLease lease = EngineLease.Take(token);
            if (lease == null)
            {
                _starting = false;   // stopped while waiting
                return;
            }
            bool handedToWorker = false;
            try
            {
                // Native code from here (ONNX Runtime): a model that takes the process down is not given to it again.
                CaptionCrashGuard.MarkLoading(System.IO.Path.GetFileName(modelPath), false);
                int threads = StreamingThreads();
                _startStep = "loading the speech model (" + System.IO.Path.GetFileName(modelPath) + ") into memory";
                var loadClock = System.Diagnostics.Stopwatch.StartNew();
                nem = NemotronStreaming.TryLoad(modelPath, threads, StreamPauseSec, StreamMaxLineSec, out string why);
                if (nem == null)
                {
                    _startProblem = StartProblem.ModelLoad;
                    RaiseStatus("Couldn't load the speech model: {0}", why ?? "?");
                    lease.Release();
                    _starting = false;
                    return;
                }
                long loadMs = loadClock.ElapsedMilliseconds;
                // Warm-up, as the Whisper start does: the first decodes page the model in. On silence, while the status still
                // says the model is loading.
                _startStep = "the engine's first run (warm-up, Nemotron on the processor)";
                var warmClock = System.Diagnostics.Stopwatch.StartNew();
                nem.Begin(nem.Multilingual ? "auto" : "en");
                var silence = new float[(int)(WhisperSampleRate * 1.2)];
                nem.Feed(silence, 0, silence.Length);
                CaptionCrashGuard.MarkLoaded();
                _runtimeDesc = "Cpu · Nemotron streaming, " + threads + (threads == 1 ? " thread" : " threads");
                Logger.Info("[Captions] Nemotron streaming loaded in " + loadMs + " ms, warmed up in " + warmClock.ElapsedMilliseconds
                            + " ms (" + (nem.Multilingual ? "40 languages" : "English") + ", " + threads + " thread(s), "
                            + (int)Math.Round(nem.ChunkSeconds * 1000) + " ms chunks).");

                if (token.IsCancellationRequested)
                {
                    try { nem.Dispose(); } catch { }
                    lease.Release();
                    _starting = false;
                    return;
                }

                ResetSessionStats();
                _startStep = "opening the audio";
                _capture = CreateCapture(out string captureError, out string captureDesc);
                _startStep = "captioning";
                if (_capture == null)
                {
                    _startProblem = _captureProblem != StartProblem.None ? _captureProblem : StartProblem.Capture;
                    RaiseStatus(captureError ?? "No audio device is available to listen to.");
                    try { nem.Dispose(); } catch { }
                    lease.Release();
                    _starting = false;
                    return;
                }
                if (token.IsCancellationRequested)
                {
                    try { _capture.Dispose(); } catch { }
                    _capture = null;
                    try { nem.Dispose(); } catch { }
                    lease.Release();
                    _starting = false;
                    return;
                }

                _sourceFormat = _capture.WaveFormat;
                _srcDesc = DescribeFormat(_sourceFormat);
                ResetResampler();
                _capture.DataAvailable += OnDataAvailable;
                _capture.RecordingStopped += OnRecordingStopped;
                lock (_bufferLock) { _mono16k.Clear(); }

                _running = true;
                _starting = false;

                // Published with its worker under the lifecycle lock, as the Whisper start publishes its processor (see there).
                lock (_lifecycleLock)
                {
                    if (token.IsCancellationRequested)
                    {
                        try { nem.Dispose(); } catch { }
                        lease.Release();
                        _running = false;
                        return;
                    }
                    _streaming = true;
                    NemotronStreaming owned = nem;
                    EngineLease ownedLease = lease;
                    _worker = Task.Run(async () =>
                    {
                        try { await StreamLoop(owned, token); }
                        catch (OperationCanceledException) { }
                        catch (Exception ex) { Logger.Warn("Transcribe worker stopped: " + ex.Message); }
                        finally
                        {
                            // Freed by the worker once its last decode has returned — never under a decode in flight.
                            try { owned.Dispose(); } catch { }
                            ownedLease.Release();
                        }
                    });
                    handedToWorker = true;
                }

                _capture.StartRecording();
                EnsureKeepAlive();
                RaiseStatus("Tempo Live Captions started · {0}{1}", captureDesc, " · Nemotron streaming (CPU)");
                StartNoAudioWatchdog();
            }
            catch (Exception ex)
            {
                _startProblem = StartProblem.Capture;
                RaiseStatus("Couldn't start audio capture: {0}", ex.Message);
                _starting = false;
                Stop();
                if (!handedToWorker)
                {
                    try { nem?.Dispose(); } catch { }
                    lease.Release();
                }
            }
        }

        /// <summary>
        /// The Nemotron worker: the audio as it arrives into the engine, and its words out — final as soon as they stand,
        /// the growing one as a draft — through the same gates the Whisper path applies. Times every word on the clock the
        /// audio arrived by (the caption's "said at", the measured sync), and keeps Live debug's numbers.
        /// </summary>
        private async Task StreamLoop(NemotronStreaming nem, CancellationToken token)
        {
            bool multilingual = nem.Multilingual;
            string applied = multilingual ? StartLanguage() : "en";
            nem.Begin(applied);
            // The states the Captions tab reads (CaptionLanguageStateText): "hearing: de" once the 40-language model has
            // named the language of a line — per line, nothing is locked.
            _langState = !multilingual ? "English model" : applied == "auto" ? "auto-detect" : "pinned: " + applied;
            string heardLang = null;

            // Voice detection, as the Whisper path's step gate (VadGate): words go out only where Silero heard a voice, unless
            // the user lets song lyrics through. An instance of its own, run along the stream frame after frame without resets.
            SileroVad vad = null;
            if (VadGate)
            {
                try { vad = SileroVad.LoadEmbedded(); }
                catch (Exception vex) { Logger.Swallow("Captions/VAD (streaming)", vex); }
            }
            const int VadRing = 4096;                                  // 512-sample frames: ~131 s of the stream
            var vadProb = new float[VadRing];
            long vadFrames = 0;                                        // frames judged since the stream began
            var vadPending = new float[SileroVad.ChunkSamples];
            int vadPendingCount = 0;

            // The sound's loudness every 20 ms of the stream (before any gain), for the own-voice check.
            const int EnvFrame = WhisperSampleRate / 50;
            const int EnvRing = 8192;                                  // ~164 s
            var envRms = new double[EnvRing];
            long envFrames = 0;
            double envSq = 0;
            int envCount = 0;

            // When the stream's samples arrived: (stream sample at the end of a block, TickCount64 when it was taken).
            var anchors = new Queue<KeyValuePair<long, long>>();

            double smoothGain = 1.0;
            long quietRun = 0;                                         // quiet samples in a row
            bool resting = false;                                      // not being fed: nothing to hear
            var preroll = new List<float>(StreamPrerollSamples);       // the last of what a rest skipped
            string shownDraft = "";
            bool capitalizeNext = false;                               // the last caption ended a sentence
            long paceAudio = 0, paceMs = 0;                            // the pace over the last few seconds fed
            int dropStrikes = 0;
            long lastDropTick = 0;
            long waitingSince = 0;

            void NewStreamBookkeeping()
            {
                anchors.Clear();
                vadFrames = 0;
                vadPendingCount = 0;
                envFrames = 0;
                envSq = 0;
                envCount = 0;
                try { vad?.Reset(); } catch { }
            }

            // The TickCount64 at which stream second `sec` arrived (linear within a block: audio arrives as fast as it plays).
            long TickAt(double sec)
            {
                long s = (long)Math.Round(sec * WhisperSampleRate);
                bool any = false;
                KeyValuePair<long, long> last = default;
                foreach (var a in anchors)
                {
                    any = true;
                    if (a.Key >= s) { return a.Value - (a.Key - s) * 1000L / WhisperSampleRate; }
                    last = a;
                }
                return any ? last.Value + (s - last.Key) * 1000L / WhisperSampleRate : Environment.TickCount64;
            }

            // Whether Silero heard a voice in [s0, s1] of the stream: two 32 ms frames at even odds, as a step must have.
            bool Voiced(double s0, double s1)
            {
                if (vad == null) { return true; }
                long f0 = Math.Max(0, (long)Math.Floor(s0 * WhisperSampleRate / SileroVad.ChunkSamples));
                long f1 = (long)Math.Ceiling(s1 * WhisperSampleRate / SileroVad.ChunkSamples);
                f0 = Math.Max(f0, vadFrames - VadRing);
                f1 = Math.Min(f1, vadFrames);
                if (f1 <= f0) { return true; }                         // not judged: let it through
                int voiced = 0;
                for (long f = f0; f < f1; f++)
                {
                    if (vadProb[f % VadRing] >= 0.5f && ++voiced >= 2) { return true; }
                }
                return false;
            }

            // For the trace: what Silero heard over [s0, s1].
            string VoiceDetail(double s0, double s1)
            {
                long f0 = Math.Max(0, (long)Math.Floor(s0 * WhisperSampleRate / SileroVad.ChunkSamples));
                long f1 = Math.Min((long)Math.Ceiling(s1 * WhisperSampleRate / SileroVad.ChunkSamples), vadFrames);
                f0 = Math.Max(f0, vadFrames - VadRing);
                float best = 0f;
                int over = 0;
                var sb = new System.Text.StringBuilder();
                for (long f = f0; f < f1; f++)
                {
                    float pv = vadProb[f % VadRing];
                    if (pv > best) { best = pv; }
                    if (pv >= 0.5f) { over++; }
                    sb.Append((int)Math.Round(pv * 9));
                }
                return "frames " + f0 + "–" + f1 + " of " + vadFrames + ", best " + best.ToString("0.00") + ", " + over + " voiced: " + sb;
            }

            // The 20 ms loudness over [s0, s1] of the stream.
            double[] Envelope(double s0, double s1)
            {
                long e0 = Math.Max(0, (long)Math.Floor(s0 * 50));
                long e1 = (long)Math.Ceiling(s1 * 50);
                e0 = Math.Max(e0, envFrames - EnvRing);
                e1 = Math.Min(e1, envFrames);
                if (e1 <= e0) { return Array.Empty<double>(); }
                var env = new double[e1 - e0];
                for (long e = e0; e < e1; e++) { env[e - e0] = envRms[e % EnvRing]; }
                return env;
            }

            void Emit(NemotronStreaming.Piece p, bool pause = false)
            {
                if (p == null || string.IsNullOrWhiteSpace(p.Text)) { return; }
                // The model puts a sentence's full stop down when the next sentence begins — with the line going on across
                // a pause, that is after the pause, at the front of the next words. The pause put one there already (below):
                // the model's own is dropped rather than shown as a stray " ." at the start of the next words (and with the
                // full stops at pauses off, it is lost: a mark cannot be put back on words already shown).
                string text = p.Text;
                {
                    // (Only words taken at a pause can be followed by a piece that opens with a mark: anywhere else the mark
                    // comes out together with the word it closes — NemotronStreaming.StablePoint.)
                    int lead = 0;
                    while (lead < text.Length && (".?!…,;:。，？！".IndexOf(text[lead]) >= 0 || text[lead] == ' ')) { lead++; }
                    text = text.Substring(lead);
                    if (text.Length == 0) { return; }
                }
                // A pause after words with no punctuation of the model's: the words end a sentence, as Whisper writes them
                // ("Testing." "Can you hear me." — the model's own "?" may follow, and is dropped as above). Not in scripts
                // written without spaces (their marks are the model's own).
                if (pause && PauseFullStops && text.Length > 0 && char.IsLetterOrDigit(text[text.Length - 1])
                    && !HasNoSpaceLetters(text))
                {
                    text += ".";
                }
                // After a full stop the next words begin a sentence. The model capitalises after its own; after one a pause
                // put down it goes on as within the sentence it was in ("Testing. one two." — nemocheck, policy 1).
                if (capitalizeNext && text.Length > 0 && char.IsLower(text[0]))
                {
                    text = char.ToUpperInvariant(text[0]) + text.Substring(1);
                }
                // No voice under the words (music, a game): not shown, as the step gate skips such a step. The window runs
                // well to both sides of the tokens (VoiceBeforeSec, VoiceAfterSec): a token and the voice Silero hears for
                // it can be more than half a second apart either way, and a tight window dropped four of seven isolated
                // words ("One", "Two", "Hello" — scratchpad/nemocheck "isolated").
                if (vad != null && _voiceGateOn && !Voiced(p.Start - VoiceBeforeSec, p.End + VoiceAfterSec))
                {
                    _vadSkipped++;
                    if (VerboseTrace)
                    {
                        Logger.Info("[Trace] stream: no voice under “" + p.Text + "” (" + p.Start.ToString("0.00") + "–" + p.End.ToString("0.00")
                                    + " s; " + VoiceDetail(p.Start - VoiceBeforeSec, p.End + VoiceAfterSec) + ") — not shown.");
                    }
                    return;
                }
                // The user's own voice coming back through the speakers (see the step's own-voice check in TranscribeLoop).
                var ownGuard = _activeMode == CaptureMode.Microphone ? null : OwnVoiceGuard;
                if (ownGuard != null && ownGuard.Running)
                {
                    // At least 1.5 s ending with the words: the mic is matched over a stretch, as a step is.
                    double from = Math.Max(0, Math.Min(p.Start - 0.3, p.End - 1.5));
                    double[] env = Envelope(from, p.End + 0.5);
                    if (env.Length >= 12)
                    {
                        double sim = ownGuard.Similarity(TickAt(from), env, out bool micHot);
                        _lastOwnVoiceSimX100 = (int)Math.Round(sim * 100);
                        if (!_echoNoted && ownGuard.EchoMatches > 0)
                        {
                            _echoNoted = true;
                            Logger.Info("[OwnVoice] the microphone (" + ownGuard.DeviceName + ") hears the speakers — the video's sound "
                                        + "reaches it after it plays, so it is the video, not your voice: captioned, not skipped.");
                        }
                        if (micHot && sim >= OwnVoiceSimilarity)
                        {
                            _ownVoiceSkipped++;
                            if (VerboseTrace) { Logger.Info("[Trace] stream: own voice skipped (similarity " + sim.ToString("0.00") + ", mic hot)."); }
                            return;
                        }
                    }
                }
                long now = Environment.TickCount64;
                Interlocked.Exchange(ref _lastEmitTick, now);
                _emits++;
                _retractWords = 0;
                // A token's time is about where its word begins (the said-at stamps came out 0.16–0.24 s early with 0.2 s
                // taken off, nemocheck); the last word lasts a few tenths past its token.
                NoteCaptionTiming(now, TickAt(p.Start), TickAt(p.End + 0.3));
                if (VerboseTrace)
                {
                    Logger.Info("[Trace] stream: “" + text + "” heard " + p.Start.ToString("0.00") + "–" + p.End.ToString("0.00")
                                + " s, out " + (Math.Max(0, now - TickAt(p.End)) / 1000.0).ToString("0.00") + " s after its last token ("
                                + VoiceDetail(p.Start - VoiceBeforeSec, p.End + VoiceAfterSec) + ")" + (pause ? " · at a pause" : "") + ".");
                }
                RaiseText(text);
                capitalizeNext = ".?!…".IndexOf(text[text.Length - 1]) >= 0;
                shownDraft = "";                                       // the caption replaced any draft
            }

            // Chinese, Japanese or Thai letters in the text (written without spaces between words).
            bool HasNoSpaceLetters(string s)
            {
                foreach (char c in s)
                {
                    if ((c >= '぀' && c <= 'ヿ') || (c >= '㐀' && c <= '鿿') || (c >= '฀' && c <= '๿')) { return true; }
                }
                return false;
            }

            void Draft()
            {
                if (!DraftWords) { return; }
                string tail = nem.Tail;
                if (tail.Length > 0 && vad != null && _voiceGateOn)
                {
                    // Shown until Silero has had its chance at the words (VoiceAfterSec) and heard no voice: a draft is
                    // meant to be early, and the final gate is still to come.
                    double t0 = nem.TailStart;
                    double now = nem.StreamSeconds;
                    if (t0 >= 0 && now - t0 >= VoiceAfterSec && !Voiced(t0 - VoiceBeforeSec, now)) { tail = ""; }
                }
                if (tail == shownDraft) { return; }
                shownDraft = tail;
                RaiseDraft(tail);
            }

            Logger.Info("[Captions] Nemotron streaming: " + (multilingual
                ? "40 languages, " + (applied == "auto" ? "the language heard on every line" : "in '" + applied + "'")
                : "English") + " · voice gate " + (vad != null ? "on" : "unavailable") + ".");

            while (!token.IsCancellationRequested)
            {
                // A different spoken language chosen while running: a fresh stream in it, from the next block (the 40-language
                // model; the English model has nothing to switch). The words waiting go out first.
                if (multilingual)
                {
                    string want = StartLanguage();
                    if (!string.Equals(want, applied, StringComparison.Ordinal))
                    {
                        Emit(nem.TakeFinal(true));
                        applied = want;
                        nem.Begin(applied);
                        NewStreamBookkeeping();
                        heardLang = null;
                        _langState = applied == "auto" ? "auto-detect" : "pinned: " + applied;
                        Logger.Info(applied == "auto"
                            ? "[Captions] spoken language changed to auto-detect — applied without a restart."
                            : "[Captions] spoken language changed to " + applied + " — applied without a restart.");
                    }
                }

                float[] block = null;
                int dropped = 0;
                bool lostReal = false;
                lock (_bufferLock)
                {
                    int have = _mono16k.Count;
                    if (have > 0 && waitingSince == 0) { waitingSince = Environment.TickCount64; }
                    // A block of 80 ms at least — or whatever has waited 150 ms (the sound stopped arriving).
                    bool take = have >= StreamMinFeedSamples || (have > 0 && Environment.TickCount64 - waitingSince >= 150);
                    if (take)
                    {
                        int max = (int)(WhisperSampleRate * MaxBacklogSeconds);
                        if (have > max)
                        {
                            // Behind by more than the backlog allows (a stall): the oldest goes, as on the Whisper path.
                            dropped = have - max;
                            double floor = _activeMode == CaptureMode.SystemAudio ? 0.0004 : 0.0015;
                            lostReal = !RangeIsMostlySilent(_mono16k, dropped, floor);
                            _mono16k.RemoveRange(0, dropped);
                        }
                        block = new float[_mono16k.Count];
                        _mono16k.CopyTo(0, block, 0, block.Length);
                        _mono16k.Clear();
                        _bufferedSamples = 0;
                        waitingSince = 0;
                    }
                    _needSamples = 0;
                }
                long takenTick = Environment.TickCount64;

                if (dropped > 0 && lostReal)
                {
                    long droppedMs = dropped * 1000L / WhisperSampleRate;
                    _droppedMs += (int)droppedMs;
                    _lastRealDropMs = (int)droppedMs;
                    Interlocked.Exchange(ref _lastRealDropTick, takenTick);
                    string advice = LowImpactMode
                        ? "The game has the processor right now — normal during play; captions catch up between fights."
                        : "Nemotron streaming runs on the processor: something else was using it, or this PC is too slow for it (a smaller Whisper model would keep up).";
                    string behind = "[Captions] engine is behind live audio — dropped " + droppedMs + " ms to catch up (total "
                                    + (_droppedMs / 1000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s). " + advice;
                    if (_dropWarnAtMs == 0 || takenTick - _dropWarnAtMs >= DropWarnEveryMs)
                    {
                        FlushDropRollUp();
                        _dropWarnAtMs = takenTick;
                        Logger.Warn(behind);
                    }
                    else
                    {
                        Logger.Debug(behind);
                        _dropRollCount++;
                        _dropRollMs += droppedMs;
                        _dropRollAdvice = advice;
                    }
                    // Speech lost over and over outside a game: the engine cannot keep up on this PC — the host moves to a
                    // Whisper model that can (OnTempoModelTooSlow). Three stretches with no minute's peace between them.
                    dropStrikes = lastDropTick != 0 && takenTick - lastDropTick > 60000 ? 1 : dropStrikes + 1;
                    lastDropTick = takenTick;
                    if (!LowImpactMode && dropStrikes >= 3 && !_slowFired)
                    {
                        _slowFired = true;
                        Logger.Warn("[Captions] Nemotron streaming keeps falling behind on this PC (pace "
                                    + (_rtfX100 / 100.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                                    + "× real time) — asking for a model that keeps up.");
                        try { RealTimeTooSlow?.Invoke(); } catch { }
                    }
                }

                if (block == null)
                {
                    try { await _samplesReady.WaitAsync(100, token); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }

                // Nothing to hear (silence, or the keep-alive's digital silence) and no words waiting for their line to end:
                // the engine rests — a second of quiet is fed first, so a line can end.
                double quietFloor = _activeMode == CaptureMode.SystemAudio ? 0.0004 : 0.0015;
                bool quiet = IsMostlySilent(block, quietFloor, out double _);
                quietRun = quiet ? quietRun + block.Length : 0;
                if (quiet && quietRun >= 4L * WhisperSampleRate && nem.HasUntaken)
                {
                    // Words, then four seconds of quiet the engine has not called a pause (a backstop): out they go.
                    Emit(nem.TakeFinal(true), pause: true);
                    Draft();
                }
                if (quiet && quietRun >= StreamRestAfterSec * WhisperSampleRate && !nem.HasUntaken)
                {
                    if (!resting)
                    {
                        resting = true;
                        _chunksSilent++;
                        // A rest after a long line, or a long stream: a fresh one, in the quiet, where nothing can be cut —
                        // the engine keeps every token of a line and what it was fed of a stream, and a session can run
                        // for hours.
                        if (StreamLinePolicy != 0 && (nem.LineSeconds >= StreamSentenceResetSec || nem.StreamSeconds >= StreamRenewSec))
                        {
                            nem.Begin(applied);
                            NewStreamBookkeeping();
                            _streamLines++;
                        }
                        else if (StreamLinePolicy == 0 && nem.StreamSeconds >= StreamRenewSec)
                        {
                            nem.Begin(applied);
                            NewStreamBookkeeping();
                        }
                    }
                    // Keep the last 0.3 s of it: the lead-in of whatever sound comes next.
                    preroll.AddRange(block);
                    if (preroll.Count > StreamPrerollSamples) { preroll.RemoveRange(0, preroll.Count - StreamPrerollSamples); }
                    continue;
                }
                if (resting && preroll.Count > 0)
                {
                    var joined = new float[preroll.Count + block.Length];
                    preroll.CopyTo(joined, 0);
                    Array.Copy(block, 0, joined, preroll.Count, block.Length);
                    // The lead-in arrived before the block: the stream's clock is kept by the anchor below (its end).
                    block = joined;
                }
                resting = false;
                preroll.Clear();

                // The loudness envelope first (the own-voice check compares the sound as it is, not as lifted).
                for (int i = 0; i < block.Length; i++)
                {
                    double v = block[i];
                    envSq += v * v;
                    if (++envCount == EnvFrame)
                    {
                        envRms[envFrames % EnvRing] = Math.Sqrt(envSq / EnvFrame);
                        envFrames++;
                        envSq = 0;
                        envCount = 0;
                    }
                }

                // Quiet sound lifted toward a healthy level, as the Whisper path does (loopback is captured after the volume
                // slider). Smoothed over about half a second, and held while the sound is quiet, so a voice that resumes has
                // the gain it had.
                {
                    double sq = 0;
                    float peak = 0f;
                    for (int i = 0; i < block.Length; i++)
                    {
                        float v = block[i];
                        sq += (double)v * v;
                        float a = v < 0 ? -v : v;
                        if (a > peak) { peak = a; }
                    }
                    double rms = Math.Sqrt(sq / Math.Max(1, block.Length));
                    bool loopback = _activeMode == CaptureMode.SystemAudio;
                    double liftFloor = loopback ? 0.00025 : 0.0015;
                    double maxLift = loopback ? 16.0 : 8.0;
                    if (rms > liftFloor)
                    {
                        double target = rms < 0.05 ? Math.Min(maxLift, 0.1 / rms) : 1.0;
                        double k = Math.Min(1.0, block.Length / (double)(WhisperSampleRate / 2));
                        smoothGain += (target - smoothGain) * k;
                    }
                    double applied2 = smoothGain;
                    if (peak > 0f && applied2 * peak > 0.95) { applied2 = 0.95 / peak; }
                    if (applied2 > 1.02)
                    {
                        float gain = (float)applied2;
                        for (int i = 0; i < block.Length; i++) { block[i] *= gain; }
                        _gainX100 = (int)Math.Round(applied2 * 100);
                    }
                    else
                    {
                        _gainX100 = 100;
                    }
                }
                // Finite and in range before native code sees it (see the same clamp in TranscribeLoop).
                for (int i = 0; i < block.Length; i++)
                {
                    float v = block[i];
                    if (float.IsNaN(v) || float.IsInfinity(v)) { block[i] = 0f; }
                    else if (v > 1f) { block[i] = 1f; }
                    else if (v < -1f) { block[i] = -1f; }
                }

                // Silero along the stream, 512 samples at a time.
                if (vad != null)
                {
                    try
                    {
                        int at = 0;
                        while (at < block.Length)
                        {
                            int n = Math.Min(SileroVad.ChunkSamples - vadPendingCount, block.Length - at);
                            Array.Copy(block, at, vadPending, vadPendingCount, n);
                            vadPendingCount += n;
                            at += n;
                            if (vadPendingCount == SileroVad.ChunkSamples)
                            {
                                vadProb[vadFrames % VadRing] = vad.Process(vadPending, 0);
                                vadFrames++;
                                vadPendingCount = 0;
                            }
                        }
                    }
                    catch (Exception vex)
                    {
                        Logger.Swallow("Captions/VAD (streaming)", vex);
                        vad = null;                                    // the gate goes; the captions stay
                    }
                }

                anchors.Enqueue(new KeyValuePair<long, long>(nem.StreamSamples + block.Length, takenTick));
                while (anchors.Count > 4000) { anchors.Dequeue(); }

                // The decode.
                Interlocked.Exchange(ref _decodeStartTick, Environment.TickCount64);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                try { nem.Feed(block, 0, block.Length); }
                finally { Interlocked.Exchange(ref _decodeStartTick, 0); }
                clock.Stop();

                // Live debug's numbers: a "decode" here is one feed of the audio that arrived.
                _lastInferMs = (int)clock.ElapsedMilliseconds;
                _lastChunkMs = (int)(block.Length * 1000L / WhisperSampleRate);
                _stepMsActive = _lastChunkMs;
                long doneTick = Environment.TickCount64;
                if (_lastInferMs >= _worstInferMs || doneTick - Interlocked.Read(ref _worstInferTick) > 60000)
                {
                    _worstInferMs = _lastInferMs;
                    Interlocked.Exchange(ref _worstInferTick, doneTick);
                }
                _chunksDone++;
                _avgInferMs = _avgInferMs == 0 ? _lastInferMs : (_avgInferMs * 7 + _lastInferMs) / 8;
                paceAudio += block.Length;
                paceMs += clock.ElapsedMilliseconds;
                if (paceAudio >= WhisperSampleRate * 3)
                {
                    int rtfNow = (int)(paceMs * 100 * WhisperSampleRate / (paceAudio * 1000));
                    _rtfX100 = _rtfX100 == 0 ? rtfNow : (_rtfX100 * 3 + rtfNow) / 4;
                    paceAudio = 0;
                    paceMs = 0;
                }

                // The 40-language model names the language it hears on each line.
                if (multilingual && applied == "auto")
                {
                    string lang = nem.DetectedLanguage;
                    if (lang != null && lang != heardLang)
                    {
                        heardLang = lang;
                        _langState = "hearing: " + lang;
                    }
                }

                // Words out: what stands — and at a pause (the engine's endpoint), all of it.
                bool endpoint = nem.AtEndpoint;
                Emit(nem.TakeFinal(endpoint), pause: endpoint);
                if (endpoint)
                {
                    if (StreamLinePolicy == 0 || nem.LineSeconds >= StreamMaxLineSec - 1)
                    {
                        // A new line in the same stream (policy 0), or the line at the engine's own cap (rule 3).
                        nem.NextLine();
                        _streamLines++;
                    }
                    else if (StreamLinePolicy == 2)
                    {
                        nem.Begin(applied);
                        NewStreamBookkeeping();
                        _streamLines++;
                    }
                    // Policy 1: the line goes on. The words are out; the engine keeps its context for the next sentence
                    // (see StreamLinePolicy), and a fresh stream comes at the next rest of a long line.
                }
                else if (StreamLinePolicy == 0 && nem.LineSeconds >= StreamSentenceResetSec && nem.AtSentenceEnd)
                {
                    // A long line without a pause: ended at its full stop, where the engine's own cap would cut a word.
                    nem.NextLine();
                    _streamLines++;
                }
                Draft();

                _streamDetail = nem.Threads + (nem.Threads == 1 ? " thread" : " threads") + " · "
                                + (int)Math.Round(nem.ChunkSeconds * 1000) + " ms chunks · " + _streamLines + " line(s) · stream "
                                + (int)nem.StreamSeconds + " s" + (heardLang != null ? " · hearing " + heardLang : "")
                                + (vad == null ? " · voice gate unavailable" : !_voiceGateOn ? " · voice gate off (lyrics)" : "");
            }

            // Stopped: the words still waiting go out as they are (a restart of the engine keeps the session).
            try { Emit(nem.TakeFinal(true), pause: true); } catch { }
            try { RaiseDraft(""); } catch { }
        }

        /// <summary>
        /// Builds a Whisper processor for <paramref name="language"/> ("auto", "en",
        /// "ja", …). Also used mid-session by the language lock, which re-builds with
        /// a FIXED language once detection has settled — the factory (the loaded
        /// model) is reused, so a rebuild costs a moment, not a model reload.
        ///
        /// Tuning for fewer wrong/garbled words on short caption chunks:
        ///  - A light temperature keeps it from inventing alternatives.
        ///  - "No context" stops one chunk's mistakes from poisoning the next
        ///    (our chunks already overlap, so we don't want cross-chunk drift).
        ///  - Thread count balances "can't keep up" against "starves the UI":
        ///    all PHYSICAL cores minus one, capped at 10 (see TunedThreads —
        ///    the old cap of 6 was starving big CPUs).
        ///  - Beam search on the light models (tiny/base/small, 6+ cores): weighs
        ///    several word paths instead of the first guess and hears clearly
        ///    better. (Whisper.net 1.5's beam was ~30 s per chunk — a runtime bug;
        ///    re-measured healthy on 1.8. The real-time watchdog still guards
        ///    slow PCs.) Medium/Large stay greedy to protect real-time pacing.
        /// </summary>
        // Whether the CURRENT processor decodes with beam search (better hearing,
        // ~2× decode cost). Dropped as the FIRST too-slow response — losing beam is
        // a far smaller sacrifice than shrinking the model or losing the GPU.
        private volatile bool _beamActive;

        [DllImport("kernel32.dll")]
        private static extern bool GetLogicalProcessorInformation(IntPtr buffer, ref uint length);

        private static int _physicalCores;

        /// <summary>
        /// PHYSICAL core count (cached). Hyperthreads share the physical core's
        /// math units — whisper's matrix work gains nothing from them, and
        /// oversubscribing logical cores actively hurts. Falls back to
        /// logical/2 if the OS query fails.
        /// </summary>
        private static int PhysicalCores()
        {
            if (_physicalCores > 0) { return _physicalCores; }
            int cores = 0;
            try
            {
                uint len = 0;
                GetLogicalProcessorInformation(IntPtr.Zero, ref len);
                if (len > 0)
                {
                    IntPtr buf = Marshal.AllocHGlobal((int)len);
                    try
                    {
                        if (GetLogicalProcessorInformation(buf, ref len))
                        {
                            // SYSTEM_LOGICAL_PROCESSOR_INFORMATION: ULONG_PTR mask,
                            // relationship (int, pointer-aligned), 16-byte union.
                            int size = IntPtr.Size * 2 + 16;
                            for (long off = 0; off + size <= len; off += size)
                            {
                                if (Marshal.ReadInt32(buf, (int)off + IntPtr.Size) == 0) // RelationProcessorCore
                                {
                                    cores++;
                                }
                            }
                        }
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
            }
            catch { }
            if (cores <= 0) { cores = Math.Max(1, Environment.ProcessorCount / 2); }
            _physicalCores = cores;
            return cores;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemCpuSetInformation(IntPtr information, uint bufferLength,
            out uint returnedLength, IntPtr process, uint flags);

        private static int _pCores = -1;   // -1 unknown, 0 = not hybrid, >0 = P-core count

        /// <summary>
        /// PERFORMANCE-core count on hybrid CPUs (Intel P+E designs), 0 when the CPU
        /// isn't hybrid or the query fails. Read from the CPU-set table's
        /// EfficiencyClass: P-cores carry the highest class; distinct CoreIndex
        /// values among them = physical P-cores.
        /// </summary>
        private static int HybridPCores()
        {
            if (_pCores >= 0) { return _pCores; }
            int result = 0;
            try
            {
                GetSystemCpuSetInformation(IntPtr.Zero, 0, out uint len, IntPtr.Zero, 0);
                if (len > 0 && len < 1 << 20)
                {
                    IntPtr buf = Marshal.AllocHGlobal((int)len);
                    try
                    {
                        if (GetSystemCpuSetInformation(buf, len, out len, IntPtr.Zero, 0))
                        {
                            // SYSTEM_CPU_SET_INFORMATION: Size(0), Type(4), Id(8),
                            // Group(12), LogicalProcessorIndex(14), CoreIndex(15),
                            // LastLevelCacheIndex(16), NumaNodeIndex(17),
                            // EfficiencyClass(18). Walk records by their Size field.
                            int off = 0;
                            byte maxClass = 0, minClass = byte.MaxValue;
                            var pCoreIds = new HashSet<int>();
                            var all = new List<(byte cls, int core)>();
                            while (off + 20 <= len)
                            {
                                int size = Marshal.ReadInt32(buf, off);
                                if (size < 20) { break; }
                                int type = Marshal.ReadInt32(buf, off + 4);
                                if (type == 0)             // CpuSetInformation
                                {
                                    byte core = Marshal.ReadByte(buf, off + 15);
                                    byte cls = Marshal.ReadByte(buf, off + 18);
                                    if (cls > maxClass) { maxClass = cls; }
                                    if (cls < minClass) { minClass = cls; }
                                    all.Add((cls, core));
                                }
                                off += size;
                            }
                            if (all.Count > 0 && maxClass > minClass)
                            {
                                foreach (var (cls, core) in all)
                                {
                                    if (cls == maxClass) { pCoreIds.Add(core); }
                                }
                                result = pCoreIds.Count;
                            }
                        }
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
            }
            catch { result = 0; }
            _pCores = result;
            return result;
        }

        /// <summary>
        /// Decode thread count for the current situation. The old fixed cap of 6
        /// STARVED big CPUs — a 12-core machine ran Large on 6 threads and
        /// "couldn't keep up" purely by configuration. Now: all physical cores
        /// minus one (the UI and audio capture keep a core), capped at 10 where
        /// whisper's scaling flattens into memory bandwidth. During a fullscreen
        /// game the engine takes HALF the cores instead — captions a beat slower,
        /// frame rate protected.
        ///
        /// HYBRID CPUs (Intel P+E): whisper's workers run in LOCK-STEP — every
        /// barrier waits for the slowest thread — so a thread landing on an
        /// E-core drags all the P-cores down to E-core pace. Measured widely in
        /// whisper.cpp: "physical cores − 1" on a 6P+4E chip (9 threads, 3 on
        /// E-cores) loses to 6 threads pinned by count to the P-cores. On hybrid
        /// chips the engine therefore takes exactly the P-core count (the
        /// E-cores are left to the UI and audio capture — better than a reserved
        /// P-core), and half the P-cores during a game.
        /// </summary>
        /// <summary>True when the native engine that loaded is the Vulkan (GPU) one.</summary>
        internal static bool GpuEngineLoaded()
        {
            try
            {
                return string.Equals(
                    Whisper.net.LibraryLoader.RuntimeOptions.LoadedLibrary.ToString(),
                    "Vulkan", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static int TunedThreads(bool lowImpact, bool gpu)
        {
            // On the GPU engine the matrix work is on the graphics card and these threads
            // only feed it — mel, sampling, the CPU-side glue. Handing that a core per
            // thread is waste, and it is waste taken from whatever else is running, which
            // during a game is the thing the captions are FOR. A small pool keeps the
            // encoder fed without bidding against the game for cores.
            if (gpu) { return lowImpact ? 2 : 4; }

            int p = HybridPCores();
            if (p >= 2)
            {
                // Leave one P-core free. The non-hybrid branch below has always reserved
                // a core ("physical cores minus one", per the policy documented on
                // BuildProcessor) and the hybrid branch quietly did not — so on this 6P
                // machine whisper claimed all six and left the foreground app none of
                // them. E-cores carrying the UI doesn't help a game that wants P-cores.
                return lowImpact ? Math.Max(2, p / 2) : Math.Max(2, Math.Min(10, p - 1));
            }
            int phys = PhysicalCores();
            return lowImpact ? Math.Max(2, phys / 2)
                             : Math.Max(2, Math.Min(10, phys - 1));
        }

        // What the CURRENT processor was built with, for the Live-debug stats and
        // for detecting when a game-mode transition needs a rebuild.
        private volatile int _threadsActive;
        public int ThreadsActive => _threadsActive;

        /// <summary>True when decode threads are pinned by count to the P-cores (hybrid CPU).</summary>
        public bool HybridThreadsActive => HybridPCores() >= 2;

        // The boundary-context carry currently in force (headroom-dependent) — an
        // accuracy fact that was previously invisible outside the source.
        private volatile int _carryMsActive;
        /// <summary>Seconds of previous-chunk context carried into each decode.</summary>
        public double CarryContextSeconds => _carryMsActive / 1000.0;

        /// <summary>
        /// The most tokens one decode pass may produce (see the cap in BuildProcessor). English
        /// speech runs about six tokens a second, so the few seconds of audio in a chunk never need
        /// more than a couple of dozen and 48 leaves twice that. Dense scripts — Chinese, Japanese,
        /// Korean, Thai and their neighbours — spend more tokens per second, and "auto" may turn out
        /// to be one of them, so those get 64. Ordinary speech never comes near either figure; only a
        /// decode that has run away into a loop does, and that is what the cap is there to end.
        /// </summary>
        /// <summary>
        /// How many tokens of the text already decoded whisper carries into the next pass as
        /// context (0 = none, each pass decoded as if it were the whole recording). Stays 0: tried
        /// at 64 (the way whisper_streaming prompts with its confirmed text), it doubled the words
        /// shown twice at seams on scratchpad/syncprobe (14 against 7). Whisper carries ALL of its
        /// last output, including the words the next window re-hears in its overlap, so it wrote
        /// variants of them the seam join cannot match ("the setup yesterday" … "That up
        /// yesterday"); whisper_streaming only prompts with text whose audio has left its window.
        /// The seam punctuation it was hoping to fix is handled by FixSeamPunctuation instead.
        /// </summary>
        internal static int ContextTokens = 0;

        /// <summary>The seam punctuation and one-word/number seam fixes (on; off only to measure them).</summary>
        internal static bool SeamRepairs = true;

        /// <summary>Dropping segments Whisper itself thinks are not speech (on; off only to measure it).</summary>
        internal static bool NoSpeechGate = true;

        // Segments dropped by the no-speech gate this session (Live debug; written by the worker only).
        private volatile int _noSpeechDropped;

        /// <summary>Segments dropped as words invented over non-speech this session.</summary>
        public int NoSpeechDropped => _noSpeechDropped;

        /// <summary>
        /// The shortest caption step an engine may earn by its measured speed: 2 = "very fast" (×0.6 of the standard
        /// step), 1 = "fast" (×0.75), 0 = the standard step only. A static so the harnesses can compare them.
        /// </summary>
        internal static int FastestCadence = 2;

        /// <summary>
        /// The decoder-level sound-tag ban (WithSuppressRegex, see BuildProcessor) — OFF. whisper.cpp tests the pattern
        /// against all 51,866 tokens at EVERY decoding step: measured 2026-11-16 (scratchpad/loadstall --beamcost, Large
        /// Turbo on the RTX 5060) 875 ms a decode with it, 400 ms without, every other setting free — the CPU pays the same
        /// per step. caprecall (regex-batch.ps1), with the ban → without: Large Turbo on the GPU 94.9 → 96.4 % of words, median
        /// latency 2.9 → 1.7 s, decode 1468 → 523 ms; under a music bed 94.4 → 97.4 %, 3.2 → 1.6 s; base.en on the CPU 93.6 →
        /// 93.1 %, 1.9 → 1.1 s, 787 → 232 ms; under music 92.9 → 93.9 %; the noise clip 6 → 0 invented words on the GPU, 0
        /// → 0 on the CPU. The bracketed tags it kept out ("[Music]", "(applause)") are scrubbed after the decode anyway
        /// (CleanWhisperArtifacts). A static so the harnesses can compare.
        /// </summary>
        internal static bool SuppressTagsInDecoder = false;

        /// <summary>Harnesses only: that cadence (0–2, as above) whatever the engine's measured speed; -1 = earned by speed.</summary>
        internal static int ForcedCadence = -1;

        // No prompt of any kind (round 32, 2026-11-16): the playing video's title and channel as Whisper's prompt was
        // built and measured (caprecall prompt-batch.ps1) — it fixed one name in the title (Garou 2/8 → 8/8) and broke another
        // (Saitama 8/9 → 4–6/9), doubled the extra words (names clip 22–49 → 70–120: "Sogenos. Sogenos. Sogenos.", "asks him to
        // come… and ask him to come"), and an unrelated title made it invent YouTube talk over pure noise ("RIP RIP INTRO",
        // "To be continued...") where it invents nothing without. Round 29's names list did the same. Whisper with a prompt
        // is less stable in these short windows; any future prompt needs those same three measurements first.

        /// <summary>
        /// Draft words (round 30, 2026-11-16 — the user's "always delay before arrive"): while a step's audio is still
        /// arriving, an engine with time to spare decodes what has come so far and raises it as <see cref="DraftRecognized"/>
        /// — shown at once, fainter, after the caption — until the step's own decode, with its whole window, gives the final
        /// words. The final words alone go to the transcript and the speaker labels. On; off only to measure it.
        /// </summary>
        internal static bool DraftWords = true;

        // A draft needs this much new audio (and this much more than the last draft): less is a word or two the step will
        // hear better anyway.
        private const int DraftMinSamples = WhisperSampleRate * 6 / 10;
        private const int DraftStepSamples = WhisperSampleRate * 45 / 100;
        // And room before the step is due, as a share of what a draft costs: 1.0 = it never holds up the step's decode. On
        // the Vulkan engine a decode costs ~0.85 s whatever it decodes (per-token round trips; greedy saves 10 %), so at
        // 1.0 a draft never fits a 2 s step there; below 1.0 it may make the step wait (DraftMaxHoldMs at most).
        internal static double DraftRoomFactor = 1.0;
        private const int DraftRoomSlackMs = 120;
        private const int DraftMaxHoldMs = 450;

        /// <summary>
        /// Raised (on the engine's thread) with the words heard so far in audio still arriving — a DRAFT, replaced by the next
        /// <see cref="TextRecognized"/> (which supersedes any draft) or by the next draft; "" takes a draft back (the step
        /// turned out to hold nothing new). Never retracts or repeats words already raised as text.
        /// </summary>
        public event Action<string> DraftRecognized;

        private volatile bool _draftShowing;
        private volatile int _drafts;
        /// <summary>Drafts raised this session (Live debug).</summary>
        public int DraftsShown => _drafts;

        private void RaiseDraft(string draft)
        {
            draft = draft ?? "";
            if (draft.Length == 0 && !_draftShowing) { return; }
            _draftShowing = draft.Length > 0;
            if (draft.Length > 0) { _drafts++; }
            try { DraftRecognized?.Invoke(draft); } catch { }
        }


        /// <summary>
        /// Voice detection (Silero VAD) on every step before Whisper hears it (on; off only to
        /// measure it). A step with sound but no VOICE — music, a fan, gunfire, a game's menus —
        /// is skipped like silence, because that is where Whisper writes the words nobody said.
        /// </summary>
        internal static bool VadGate = true;

        // The network, loaded once and reset for every step (worker thread only). Null when the
        // embedded model cannot be read: captions then simply run without the gate.
        private SileroVad _vad;
        private bool _vadLoaded;

        // Steps the voice detection skipped this session (Live debug; written by the worker only).
        private volatile int _vadSkipped;

        // The audio most recently taken for captioning, up to 2 s of it, heard or skipped. Silero
        // warms up on it before judging the next step, so its memory is of the sound that really
        // came before. Started cold on every step, it heard scratchpad/syncprobe's synthetic
        // melody as a voice in 3 steps of 10; warmed on the 2 s before, in none — and still every
        // step of the speech clip. Worker thread only; emptied wherever the stream breaks.
        private float[] _vadHistory = Array.Empty<float>();
        private const int VadHistorySamples = WhisperSampleRate * 2;

        /// <summary>Steps skipped this session because Silero heard no voice in them.</summary>
        public int VadSkipped => _vadSkipped;

        /// <summary>False only once loading the voice detection has been tried and failed.</summary>
        public bool VadAvailable => !_vadLoaded || _vad != null;

        private volatile bool _voiceGateOn = true;

        /// <summary>
        /// The user's side of the voice gate: false when they want song lyrics captioned, which
        /// the gate can skip as "no voice". Takes effect from the next step, mid-session.
        /// </summary>
        public bool VoiceGateEnabled
        {
            get => _voiceGateOn;
            set => _voiceGateOn = value;
        }

        // Sign-offs Whisper learned from video endings and writes over music and noise.
        private static readonly string[] OutroSignatures =
        {
            "see you in the next", "see you next time", "thanks for watching", "thank you for watching",
            "don't forget to subscribe", "like and subscribe", "please subscribe", "subscribe to my",
            "subscribe to the", "thumbs up", "hit the bell", "hit that bell", "in the next video"
        };

        /// <summary>True when a segment carries one of Whisper's learned video sign-offs.</summary>
        internal static bool HasOutroSignature(string text)
        {
            string t = (text ?? string.Empty).ToLowerInvariant().Replace('’', '\'');
            foreach (string sig in OutroSignatures)
            {
                if (t.Contains(sig)) { return true; }
            }
            return false;
        }

        /// <summary>How many of the last six decodes were speech (TranscribeLoop's speechBits).</summary>
        internal static int SpeechDecodes(int bits)
        {
            int n = 0;
            for (int i = 0; i < 6; i++) { if (((bits >> i) & 1) != 0) { n++; } }
            return n;
        }

        /// <summary>
        /// True for a decode LOOP rather than speech: one word or one pair of words making up most
        /// of a segment of at least four ("WOAH WOAH WOAH WOAH WOAH", "This is this is this is…").
        /// </summary>
        internal static bool IsDecodeLoop(string text)
        {
            string[] words = (text ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length < 4) { return false; }
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            int best = 0;
            for (int i = 0; i < words.Length; i++)
            {
                string one = Normalize(words[i]);
                if (one.Length == 0) { continue; }
                counts.TryGetValue(one, out int c1);
                counts[one] = ++c1;
                if (c1 > best) { best = c1; }
                if (i + 1 < words.Length)
                {
                    string two = one + " " + Normalize(words[i + 1]);
                    counts.TryGetValue(two, out int c2);
                    counts[two] = ++c2;
                    if (c2 * 2 > best) { best = c2 * 2; }     // a pair covers two words
                }
            }
            return best >= 4 && best * 10 >= words.Length * 6;
        }

        internal static int TokenCapFor(string language)
        {
            switch ((language ?? "auto").Trim().ToLowerInvariant())
            {
                case "zh":
                case "yue":
                case "ja":
                case "ko":
                case "th":
                case "lo":
                case "my":
                case "km":
                case "bo":
                case "auto":
                case "":
                    return 64;
                default:
                    return 48;
            }
        }

        private WhisperProcessor BuildProcessor(WhisperFactory factory, string modelPath, string language,
            bool allowBeam = true)
        {
            // Which engine actually loaded has to be known BEFORE the thread count is
            // chosen — it was read further down for the beam decision only, so the GPU
            // path was still being handed a full CPU thread pool it had no use for.
            bool gpuLoaded = GpuEngineLoaded();
            int threads = TunedThreads(LowImpactMode, gpuLoaded);
            _threadsActive = threads;
            // Encoder shortcut: Whisper pads EVERY chunk to 30 s and runs its encoder
            // over the whole padded window (1500 audio tokens) even though our chunks
            // are under 3 s. Capping the encoder context to what the audio actually
            // fills (plus generous margin) cuts inference several-fold — the
            // whisper.cpp streaming trick — which is what lets the bigger models keep
            // real-time pace instead of being auto-downgraded.
            int audioCtx = (int)Math.Ceiling((WindowSeconds + OverlapSeconds) / 30.0 * 1500.0) + 96;
            if (audioCtx < 192) { audioCtx = 192; }
            if (audioCtx > 1500) { audioCtx = 1500; }
            var builder = factory.CreateBuilder()
                .WithLanguage(string.IsNullOrEmpty(language) ? "auto" : language)
                .WithThreads(threads);
            if (ContextTokens > 0) { builder.WithMaxLastTextTokens(ContextTokens); }
            else { builder.WithNoContext(); }
            builder
                .WithAudioContextSize(audioCtx)
                // Per-segment confidence so obvious phantom words (noise the
                // model wasn't sure about) can be dropped before display.
                .WithProbabilities()
                .WithTemperature(0.0f)
                // BOUNDED DECODES — the caption freeze.
                //
                // A chunk that is mostly a pause plus the first word of the next sentence
                // ("clearly … If") sends the decoder into a repetition loop ("If the rate
                // may, if the rate may, …"). Uncapped, whisper runs a loop out to ~220
                // tokens, calls it failed, and re-decodes at five rising temperatures —
                // sampling several candidates each time. Measured on base.en with this
                // exact configuration (scratchpad/syncprobe): 10–73 SECONDS for a single
                // 2.8 s chunk, and it happened mid-sentence too (10 s on "Remember that
                // the bridge is closed…"). Nothing reaches the bar while that runs, then
                // the backlog trim throws the queued audio away — the "captions froze,
                // then skipped" report, and the 7.2 s drop in this PC's own log.
                //
                // No temperature fallback, and a per-pass token cap well above any real
                // speech in a few seconds of audio (English runs ~6 tokens a second; a
                // dense script or an unknown language gets more room). Across 124 chunks of
                // the test speech the slowest decode fell from 10.1 s (73 s with pauses)
                // to 2.1 s, and recall did not drop. The repetition that does reach the cap
                // is collapsed by CollapseRepeats before anything is shown.
                .WithTemperatureInc(0f)
                .WithMaxTokensPerSegment(TokenCapFor(language))
                // With no fallback left this only marks a low-entropy decode as degenerate
                // for whisper's own bookkeeping; kept at the value tuned before.
                .WithEntropyThreshold(2.8f);
            if (SuppressTagsInDecoder)
            {
                builder
                // Decoder-level sound-tag ban: tokens OPENING a bracketed
                // annotation ("[Music]", "(applause)") are suppressed at
                // sampling time, so the decoder spends its probability on real
                // words instead of Tempo scrubbing whole hallucinated segments
                // afterwards. The pattern is EXACTLY this shape for a hard
                // reason, proven in an offline harness: whisper's own special
                // tokens are bracketed too ("[_BEG_]", timestamp tokens), and a
                // naive "starts with [" regex suppresses the decoder's internal
                // machinery — first attempt produced ZERO output, second
                // produced hallucinated segment prefixes. "[_…" must stay
                // allowed ("\[($|[^_])"), and no multi-byte characters (♪) may
                // appear in the pattern (byte-level std::regex). Verified: with
                // this pattern, output is byte-identical to no-regex on clean
                // speech.
                .WithSuppressRegex("^ ?(\\[($|[^_])|\\().*");
            }
            string fileName = System.IO.Path.GetFileName(modelPath ?? "").ToLowerInvariant();
            bool lightModel = fileName.Contains("tiny") || fileName.Contains("base") ||
                              fileName.Contains("small");
            // Beam search hears clearly better than greedy at ~2× decode cost.
            // Affordable where speed is abundant: the light models on a multi-core
            // CPU — and on the GPU engine (Large Turbo measured ~10× real time here),
            // EXCEPT the models whose decoder is the heavy part: Large v3 (32 decoder
            // layers to Turbo's 4) and Medium (24). On the user's RTX 5060 Large v3 was
            // 2.3× SLOWER than the speech even greedy (2026-11-15); with beam it lost
            // the first ~20 s of captions before the ladder dropped it. The too-slow
            // ladder still drops beam first if a weaker GPU can't afford it after all.
            bool heavyDecoder = fileName.Contains("medium") ||
                                (fileName.Contains("large-v3") && !fileName.Contains("turbo"));
            bool beam = allowBeam && ((lightModel && Environment.ProcessorCount >= 6) || (gpuLoaded && !heavyDecoder));
            if (beam)
            {
                // Three beams, not whisper's default five. On the same 124 chunks, with the cap
                // above, three HEARD more (96.6% of the words in unbroken speech against 96.1%)
                // in three-quarters of the decode time, and reached the token cap far less often
                // (3 decodes over 1.5 s against 15) — the extra beams mostly explored loops.
                ((BeamSearchSamplingStrategyBuilder)builder.WithBeamSearchSamplingStrategy()).WithBeamSize(3);
                Logger.Info("[Captions] beam-search decoding enabled for " + fileName +
                            (gpuLoaded ? " (GPU headroom)." : "."));
            }
            _beamActive = beam;
            int pCores = HybridPCores();
            Logger.Info("[Captions] decode threads: " + threads + " of " + PhysicalCores() +
                        " physical cores" +
                        (gpuLoaded
                            ? " (GPU engine — the card does the work, so the CPU pool stays small)"
                            : (pCores >= 2
                                ? " (hybrid CPU — P-cores only, " + pCores + "P, one left free; E-cores to the UI)"
                                : "")) +
                        (LowImpactMode ? " (game mode — half the cores)" : "") + ".");
            return builder.Build();
        }

        /// <summary>Test seam: the capture an open makes, instead of a real device (a harness opens no microphone or speaker).
        /// Tempo itself never sets it.</summary>
        internal static Func<TempoTranscriber, IWaveIn> CaptureForTest;

        /// <summary>
        /// Creates the right capture object for the chosen mode, with detection and
        /// (in Auto) a fall back from system audio to a microphone. Returns null with
        /// a clear reason when there is nothing usable to listen to.
        /// </summary>
        private IWaveIn CreateCapture(out string error, out string description)
        {
            error = null;
            description = "";
            if (CaptureForTest != null) { return CaptureForTest(this); }

            bool hasRender = false;
            bool hasCapture = false;
            try
            {
                using (var en = new MMDeviceEnumerator())
                {
                    hasRender = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).Count > 0;
                    hasCapture = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).Count > 0;
                }
            }
            catch
            {
                // If enumeration fails, fall through and just try loopback.
                hasRender = true;
            }

            CaptureMode mode = Mode;
            if (mode == CaptureMode.Auto)
            {
                mode = hasRender ? CaptureMode.SystemAudio : CaptureMode.Microphone;
            }

            if (mode == CaptureMode.SystemAudio)
            {
                if (!hasRender)
                {
                    // No speaker/output device at all: loopback can't work. Try mic.
                    if (hasCapture)
                    {
                        _activeMode = CaptureMode.Microphone;
                        description = "microphone (no speaker found)";
                        return OpenMicCapture();
                    }
                    _captureProblem = StartProblem.NoSoundDevice;
                    error = "This PC has no speaker/playback device, so Tempo can't capture system audio. " +
                            "Plug in or enable an output device, or connect a microphone, to use Tempo's own captions.";
                    return null;
                }
                _activeMode = CaptureMode.SystemAudio;
                // Only the app that plays, when one is asked for and Windows can (round 27, see HearOnlyApp).
                IWaveIn app = OpenAppCapture();
                if (app != null)
                {
                    description = "system audio · only " + (_openAppName ?? "one app") +
                                  (_openDeviceName != null ? " (" + _openDeviceName + ")" : "");
                    return app;
                }
                // Name the actual device so the status line answers "which speaker
                // is Tempo hearing?" at a glance — the one OPENED (a picked speaker, or the
                // output captions followed the sound to), not Windows' default read beforehand.
                IWaveIn loopback = OpenLoopbackCapture();
                string spk = _openDeviceName ?? DefaultDeviceName(DataFlow.Render);
                description = spk == null ? "system audio" : "system audio · " + spk;
                return loopback;
            }

            // Microphone mode.
            if (!hasCapture)
            {
                _captureProblem = StartProblem.NoMicrophone;
                error = "No microphone or input device was found for Tempo's captions.";
                return null;
            }
            _activeMode = CaptureMode.Microphone;
            IWaveIn mic = OpenMicCapture();
            string micName = _openDeviceName ?? DefaultDeviceName(DataFlow.Capture);
            description = micName == null ? "microphone" : "microphone · " + micName;
            return mic;
        }

        // NAudio's stock capture classes are hard-wired to a 100 ms WASAPI buffer —
        // a tenth of a second every caption spends just WAITING inside the OS before
        // Whisper can even see the audio. 40 ms keeps the same shared-mode plumbing
        // (poll cadence becomes ~20 ms) while cutting that queue by more than half.
        // Small enough to matter, big enough to never glitch on a busy machine.
        private const int WantedCaptureBufferMs = 40;

        /// <summary>
        /// WASAPI loopback capture with a caller-chosen buffer length. This is
        /// exactly NAudio's WasapiLoopbackCapture (same Loopback stream flag on top
        /// of the base flags) except the buffer isn't fixed at 100 ms.
        /// </summary>
        private sealed class LowLatencyLoopbackCapture : WasapiCapture
        {
            public LowLatencyLoopbackCapture(MMDevice device, int bufferMs)
                : base(device, false, bufferMs) { }

            protected override AudioClientStreamFlags GetAudioClientStreamFlags()
            {
                return AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
            }
        }

        // ── Hearing only the app that plays (round 27, 2026-11-15) ─────────────────────────────────────────────────
        //
        // Loopback is the speaker's whole mix, so every other app's sound went into the words: the user's "my apps play
        // random [sounds] that interrupt live caption — that's why it appears late and misspelled while the streamers say
        // something" (Discord, Teams, Medal and Steam beside a stream in Edge). MainForm passes the app MediaDetector has
        // settled on (IsolationPid) and captions hear that app alone (AppAudioCapture); 0 = the whole speaker, as before.
        private volatile int _onlyAppPid;      // asked for
        private volatile int _openAppPid;      // what the open capture hears alone (0 = the speaker's whole mix)
        private volatile string _openAppName;
        private volatile int _appRefusedPid;   // the last app Windows would not let captions hear alone (not retried)

        /// <summary>The process captions hear alone, or 0 while they hear the speaker's whole mix.</summary>
        public int HearingOnlyApp => _activeMode == CaptureMode.SystemAudio ? _openAppPid : 0;

        /// <summary>Executable name of <see cref="HearingOnlyApp"/> ("msedge"), or null.</summary>
        public string HearingOnlyAppName => HearingOnlyApp != 0 ? _openAppName : null;

        /// <summary>
        /// Hear only the process <paramref name="pid"/> plays (with the processes it started); 0 = every app on the
        /// speaker. Applies at once while captions run — the capture is handed over without a gap — and at the next
        /// start otherwise. Microphone captions are not affected. Safe from any thread.
        /// </summary>
        public void HearOnlyApp(int pid)
        {
            if (pid < 0 || !AppAudioCapture.Supported) { pid = 0; }
            _onlyAppPid = pid;
            if (!_running || _activeMode != CaptureMode.SystemAudio || _openAppPid == pid) { return; }
            if (pid != 0 && pid == _appRefusedPid) { return; }   // refused once: the whole mix stays
            HandOverCapture();
        }

        /// <summary>The asked-for app's own capture, or null (none asked, or Windows refused: the whole mix then).</summary>
        private IWaveIn OpenAppCapture()
        {
            int pid = _onlyAppPid;
            if (pid <= 0 || pid == _appRefusedPid)
            {
                _openAppPid = 0;
                return null;
            }
            AppAudioCapture cap = AppAudioCapture.TryOpen(pid, out string why);
            if (cap == null)
            {
                _appRefusedPid = pid;
                _openAppPid = 0;
                Logger.Info("[Captions] can't hear process " + pid + " on its own (" + why + ") — hearing the whole speaker.");
                return null;
            }
            // The speaker it most likely plays to, for the volume and mute readings only: the capture hears the app on
            // whichever output it uses.
            try
            {
                using (var en = new MMDeviceEnumerator())
                {
                    MMDevice dev = AudioDeviceSelection.Resolve(en, DataFlow.Render, out _);
                    if (dev != null)
                    {
                        try { _openDeviceId = dev.ID; } catch { _openDeviceId = null; }
                        _openDeviceName = AudioDeviceSelection.NameOf(dev, DataFlow.Render);
                        ReadEndpointVolume(dev);
                    }
                }
            }
            catch { }
            _captureBufMs = 10;   // Windows hands the app's audio over every 10 ms
            _openAppName = cap.ProcessName.Length > 0 ? cap.ProcessName : "process " + pid;
            _openAppPid = pid;
            return cap;
        }

        /// <summary>Captions run on system audio and hear something other than what is asked for (and Windows has not refused it).</summary>
        private bool HandOverWanted()
        {
            int want = _onlyAppPid;
            return _running && _activeMode == CaptureMode.SystemAudio && _capture != null && !_captureLost
                   && want != _openAppPid && !(want != 0 && want == _appRefusedPid);
        }

        /// <summary>Two capture formats whose buffers read the same way (the resampler can carry straight on).</summary>
        private static bool SameLayout(WaveFormat a, WaveFormat b)
        {
            return a != null && b != null && a.Encoding == b.Encoding && a.SampleRate == b.SampleRate
                   && a.Channels == b.Channels && a.BitsPerSample == b.BitsPerSample;
        }

        /// <summary>
        /// Moves captions to the capture <see cref="_onlyAppPid"/> asks for — that app alone, or the whole speaker — without
        /// a gap: the new capture starts before the old one stops, and the engine takes the new one's buffers from its first
        /// on. Both are 48 kHz stereo float in the usual case, so nothing downstream restarts; a different layout takes the
        /// ordinary reopen path. A hand-over that cannot happen now (another reopen in flight) is asked again by MainForm.
        /// </summary>
        private void HandOverCapture()
        {
            Task.Run(() =>
            {
                if (Interlocked.CompareExchange(ref _reopening, 1, 0) != 0)
                {
                    // Another reopen is in flight (a device change): look again once it is through — it opens what is
                    // asked for by itself, and then there is nothing left to do.
                    Task.Delay(500).ContinueWith(_ => { if (HandOverWanted()) { HandOverCapture(); } });
                    return;
                }
                try
                {
                    if (!HandOverWanted()) { return; }
                    int was = _openAppPid;
                    string wasName = _openAppName;

                    IWaveIn fresh = CreateCapture(out string err, out string desc);
                    if (fresh == null)
                    {
                        _activeMode = CaptureMode.SystemAudio;   // CreateCapture may have looked at a microphone; the old capture stays
                        return;                                  // keep hearing what is heard now
                    }
                    if (AbandonReopenIfStopped(fresh, "app hand-over")) { return; }
                    if (_activeMode != CaptureMode.SystemAudio)
                    {
                        // The speaker went away and the mode fell back to a microphone: that is the device paths' business.
                        try { fresh.Dispose(); } catch { }
                        _activeMode = CaptureMode.SystemAudio;
                        return;
                    }

                    IWaveIn old = _capture;
                    WaveFormat now = fresh.WaveFormat;
                    if (old != null && SameLayout(_sourceFormat, now))
                    {
                        using (var first = new ManualResetEventSlim(false))
                        {
                            EventHandler<WaveInEventArgs> onFirst = (s, e) => { try { first.Set(); } catch { } };
                            fresh.DataAvailable += onFirst;
                            fresh.DataAvailable += OnDataAvailable;
                            fresh.RecordingStopped += OnRecordingStopped;
                            fresh.StartRecording();
                            first.Wait(300);
                            fresh.DataAvailable -= onFirst;
                        }
                        _capture = fresh;           // from here on only the new one's buffers are taken
                        _sourceFormat = now;
                        _srcDesc = DescribeFormat(now);
                    }
                    else
                    {
                        _capture = null;
                        _sourceFormat = now;
                        _srcDesc = DescribeFormat(now);
                        ResetResampler();
                        fresh.DataAvailable += OnDataAvailable;
                        fresh.RecordingStopped += OnRecordingStopped;
                        _capture = fresh;
                        fresh.StartRecording();
                    }
                    if (old != null)
                    {
                        try
                        {
                            old.DataAvailable -= OnDataAvailable;
                            old.RecordingStopped -= OnRecordingStopped;
                            old.StopRecording();
                            old.Dispose();
                        }
                        catch { }
                    }
                    _captureLost = false;
                    EnsureKeepAlive();
                    if (AbandonReopenIfStopped(fresh, "app hand-over")) { return; }
                    Logger.Info(_openAppPid != 0
                        ? "[Captions] hearing only " + _openAppName + " (process " + _openAppPid + ") — other apps' sounds are left out · " + desc
                        : "[Captions] hearing every app on the speaker again" + (was != 0 ? " (was only " + wasName + ")" : "") + " · " + desc);
                }
                catch (Exception ex)
                {
                    Logger.Warn("[Captions] app hand-over failed: " + ex.Message);
                }
                finally
                {
                    Volatile.Write(ref _reopening, 0);
                }
            });
        }

        /// <summary>
        /// Opens system-audio (loopback) capture with the small buffer, falling back
        /// to the stock 100 ms NAudio class if anything about the fast path fails —
        /// captions must keep working on every device, just possibly a beat slower.
        /// </summary>
        private IWaveIn OpenLoopbackCapture()
        {
            _openAppPid = 0;
            try
            {
                MMDevice dev;
                using (var en = new MMDeviceEnumerator())
                {
                    // The user's CHOSEN speaker when one is picked; Windows' default
                    // otherwise (or when the chosen device has been unplugged).
                    dev = AudioDeviceSelection.Resolve(en, DataFlow.Render, out bool fellBack);
                    if (fellBack)
                    {
                        Logger.Warn("[Captions] chosen speaker not found - capturing the default output instead.");
                    }
                }
                if (dev == null) { throw new InvalidOperationException("no playback device"); }
                try { _openDeviceId = dev.ID; } catch { _openDeviceId = null; }
                _openDeviceName = AudioDeviceSelection.NameOf(dev, DataFlow.Render);
                ReadEndpointVolume(dev);
                var cap = new LowLatencyLoopbackCapture(dev, WantedCaptureBufferMs);
                _captureBufMs = WantedCaptureBufferMs;
                return cap;
            }
            catch (Exception ex)
            {
                Logger.Warn("[Captions] low-latency loopback unavailable (" + ex.Message +
                            "); using the standard 100 ms capture.");
                _captureBufMs = 100;
                // NAudio's stock capture opens Windows' DEFAULT output by itself rather
                // than the resolved one, so no specific device can honestly be claimed.
                _openDeviceId = null;
                _openDeviceName = null;
                return new WasapiLoopbackCapture();
            }
        }

        /// <summary>
        /// Records the speaker's volume level and mute state so an empty caption bar can
        /// be explained. Best-effort: a device that refuses the volume interface simply
        /// leaves the values unknown, and nothing downstream depends on them.
        /// </summary>
        /// <summary>The output Tempo is actually capturing, so it can be named and compared.</summary>
        private volatile string _captureDeviceId;
        private volatile string _captureDeviceName;

        // The device a capture was OPENED on, recorded the moment it opens. The pair
        // above was also rewritten by the periodic volume refresh from whichever device
        // would be chosen NOW — so after a default-speaker switch that had not been
        // followed yet, "capturing X" (and X's volume and mute) named a device Tempo was
        // not listening to. Null when NAudio's stock capture picked the device itself.
        private volatile string _openDeviceId;
        private volatile string _openDeviceName;

        /// <summary>Friendly name of the device being captured, or null.</summary>
        public string CaptureDeviceName => _openDeviceName ?? _captureDeviceName;

        /// <summary>
        /// The device the capture was opened on — speaker or microphone — or null when NAudio's stock
        /// capture chose it. Unlike <see cref="CaptureDeviceName"/> it never falls back to the speaker the
        /// volume check last read, which in microphone mode is a different device.
        /// </summary>
        public string OpenedDeviceName => _openDeviceName;

        /// <summary>Endpoint id of the device being captured, or null when unknown.</summary>
        public string CaptureDeviceId => _openDeviceId ?? _captureDeviceId;

        /// <summary>
        /// Another output that is producing sound while the captured one is silent, or
        /// null. This is the "captions do nothing and I can't see why" case that neither
        /// mute nor volume explains: the audio is simply going somewhere else.
        /// </summary>
        private volatile string _audioElsewhereOn;
        public string AudioElsewhereOn => _audioElsewhereOn;

        private long _lastRoutingCheckTick;

        // The same other output found playing, look after look (CheckAudioRouting): how long the sound has been there.
        private string _elsewhereId;
        private int _elsewhereLooks;

        /// <summary>
        /// Looks in a row (<see cref="RoutingCheckMs"/> apart) the sound must stay on another output, with ours quiet,
        /// before captions follow it there: two, so it has held there for 1.5 s or more — a notification's ping does not,
        /// a game or a video does. A wrong follow corrects itself the same way, back.
        /// </summary>
        private const int FollowSoundAfterLooks = 2;
        private const int RoutingCheckMs = 1500;

        /// <summary>Output names CheckAudioRouting has read, by endpoint id.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> RoutingNames =
            new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Raised (on a worker thread) when captions moved to the output the sound is on — the voice profiler,
        /// which listens to the same speaker, follows too.</summary>
        public event Action SoundFollowed;

        /// <summary>
        /// Looks for sound on an output OTHER than the one being captured.
        ///
        /// Everything else in this class watches the captured endpoint — its volume, its
        /// mute state, its packets — and every one of those answers "silence" identically
        /// whether the video is paused or playing to a different device entirely. A game
        /// routed to a headset, a browser pinned to another output in Windows' per-app
        /// volume settings, or simply a Tempo speaker choice that no longer matches where
        /// sound goes: all of them look exactly like "nothing is playing", and the user is
        /// told to check a volume slider that is already correct.
        ///
        /// Only runs while OUR endpoint is quiet, and at most once every few seconds:
        /// enumerating endpoints and reading peak meters is not something to do per frame.
        /// </summary>
        private void CheckAudioRouting(bool ourEndpointQuiet)
        {
            if (!ourEndpointQuiet)
            {
                _audioElsewhereOn = null;
                _elsewhereId = null;
                _elsewhereLooks = 0;
                return;
            }
            if (Environment.TickCount64 - _lastRoutingCheckTick < RoutingCheckMs) { return; }
            _lastRoutingCheckTick = Environment.TickCount64;

            try
            {
                string ours = _captureDeviceId;
                // Which output is ours unknown: every output would count as "another", ours included, and following one
                // opened a second capture beside the first. A test harness feeding audio with no capture at all mixed the
                // PC's real sound into its clip this way whenever a video played (round 29, 2026-11-15).
                if (string.IsNullOrEmpty(ours)) { return; }
                string loudest = null, loudestId = null;
                float best = 0.02f;      // above the meter's noise floor

                using (var en = new MMDeviceEnumerator())
                {
                    foreach (MMDevice d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                    {
                        try
                        {
                            if (ours != null && string.Equals(d.ID, ours, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;   // that is the one we are already listening to
                            }
                            float peak = d.AudioMeterInformation.MasterPeakValue;
                            if (peak > best)
                            {
                                best = peak;
                                loudestId = d.ID;
                                // FriendlyName opens the device's whole property store (tens of ms — see AudioDeviceWatcher):
                                // read once per device, not on every look now that the looks come every 1.5 s.
                                if (!RoutingNames.TryGetValue(loudestId, out loudest))
                                {
                                    loudest = d.FriendlyName;
                                    RoutingNames[loudestId] = loudest;
                                }
                            }
                        }
                        catch { }
                        finally { try { d.Dispose(); } catch { } }
                    }
                }

                string was = _audioElsewhereOn;
                _audioElsewhereOn = loudest;
                if (loudestId != null && string.Equals(loudestId, _elsewhereId, StringComparison.OrdinalIgnoreCase)) { _elsewhereLooks++; }
                else { _elsewhereId = loudestId; _elsewhereLooks = loudestId != null ? 1 : 0; }

                // "Default (follow Windows)" means "where my sound is": with no speaker picked, and the sound staying on
                // another output while Windows' default is quiet, captions go to it (for this session) instead of
                // asking the user to find a setting. A speaker the user PICKED is theirs: they are told, as before.
                bool followable = string.IsNullOrEmpty(AudioDeviceSelection.SpeakerId)
                                  && _activeMode == CaptureMode.SystemAudio
                                  && (Mode == CaptureMode.SystemAudio || Mode == CaptureMode.Auto);
                if (followable && _elsewhereLooks >= FollowSoundAfterLooks && loudestId != null)
                {
                    AudioDeviceSelection.FollowedSpeakerId = loudestId;
                    _elsewhereId = null;
                    _elsewhereLooks = 0;
                    _audioElsewhereOn = null;
                    Logger.Info("[Captions] the sound has stayed on '" + loudest + "' while '" + (_captureDeviceName ?? "?")
                                + "' was quiet — following it there (the speaker is \"Default\"; for this session).");
                    RaiseStatus("Captions moved to “{0}”, where the sound is playing.", loudest);
                    FollowDefaultDevice();   // re-resolves: the followed output now
                    try { SoundFollowed?.Invoke(); } catch { }
                    return;
                }
                if (loudest != null && was == null)
                {
                    RaiseStatus("Sound is playing on “{0}”, but Tempo is listening to “{1}”. Pick that device under " +
                                "Settings → Live Captions, or move the app's audio back.",
                                loudest, _captureDeviceName ?? "the default output");
                    Logger.Warn("[Captions] audio is on '" + loudest + "' but capture is on '" +
                                (_captureDeviceName ?? "?") + "'.");
                }
            }
            catch (Exception ex) { Logger.Swallow("CheckAudioRouting", ex); }
        }

        private void ReadEndpointVolume(MMDevice dev)
        {
            try
            {
                try { _captureDeviceId = dev.ID; _captureDeviceName = dev.FriendlyName; } catch { }
                var vol = dev.AudioEndpointVolume;
                if (vol == null) { return; }
                _systemVolume = vol.MasterVolumeLevelScalar;
                _systemMuted = vol.Mute;
                if (_systemMuted)
                {
                    Logger.Warn("[Captions] the speaker is MUTED — loopback will only capture silence.");
                }
                else if (_systemVolume >= 0f && _systemVolume < 0.10f)
                {
                    Logger.Warn("[Captions] speaker volume is very low (" +
                                Math.Round(_systemVolume * 100) + "%) — system audio will be faint to caption.");
                }
            }
            catch
            {
                _systemVolume = -1f;
                _systemMuted = false;
            }
        }

        /// <summary>
        /// Re-reads the captured speaker's volume/mute; the slider can move mid-session.
        ///
        /// Reads the device that is actually OPEN. It used to re-resolve instead, which
        /// after a default-speaker switch that had not been followed yet read — and
        /// named as "capturing" — a device Tempo was not listening to, so a mute warning
        /// could describe a different speaker entirely.
        /// </summary>
        private void RefreshEndpointVolume()
        {
            if (_activeMode != CaptureMode.SystemAudio) { return; }
            try
            {
                using (var en = new MMDeviceEnumerator())
                {
                    MMDevice dev = null;
                    string open = _openDeviceId;
                    if (!string.IsNullOrEmpty(open))
                    {
                        try
                        {
                            dev = en.GetDevice(open);
                            if (dev != null && dev.State != DeviceState.Active)
                            {
                                dev.Dispose();
                                dev = null;
                            }
                        }
                        catch { dev = null; }
                    }
                    if (dev == null)
                    {
                        // Unknown or gone: fall back to what would be chosen now.
                        dev = AudioDeviceSelection.Resolve(en, DataFlow.Render, out _);
                    }
                    using (dev)
                    {
                        if (dev != null) { ReadEndpointVolume(dev); }
                    }
                }
            }
            catch { }
        }

        /// <summary>Microphone capture with the small buffer; same fallback story.</summary>
        private IWaveIn OpenMicCapture()
        {
            try
            {
                MMDevice dev;
                using (var en = new MMDeviceEnumerator())
                {
                    // The chosen microphone when picked; NAudio's default otherwise.
                    dev = AudioDeviceSelection.Resolve(en, DataFlow.Capture, out bool fellBack);
                    if (fellBack)
                    {
                        Logger.Warn("[Captions] chosen microphone not found - using the default input instead.");
                    }
                }
                if (dev == null) { throw new InvalidOperationException("no capture device"); }
                try { _openDeviceId = dev.ID; } catch { _openDeviceId = null; }
                _openDeviceName = AudioDeviceSelection.NameOf(dev, DataFlow.Capture);
                var cap = new WasapiCapture(dev, false, WantedCaptureBufferMs);
                _captureBufMs = WantedCaptureBufferMs;
                return cap;
            }
            catch (Exception ex)
            {
                Logger.Warn("[Captions] low-latency microphone capture unavailable (" + ex.Message +
                            "); using the standard 100 ms capture.");
                _captureBufMs = 100;
                _openDeviceId = null;       // the stock class picks the default input itself
                _openDeviceName = null;
                return new WasapiCapture();
            }
        }

        /// <summary>"48 kHz · stereo float" style summary of a capture format.</summary>
        private static string DescribeFormat(WaveFormat f)
        {
            if (f == null) { return null; }
            string ch = f.Channels == 1 ? "mono"
                      : f.Channels == 2 ? "stereo"
                      : f.Channels + " ch";
            string enc = f.Encoding == WaveFormatEncoding.IeeeFloat
                ? "float" : f.BitsPerSample + "-bit";
            return (f.SampleRate / 1000.0).ToString("0.#") + " kHz · " + ch + " " + enc;
        }

        /// <summary>Name of the device captions will actually use for a flow, or null.</summary>
        private static string DefaultDeviceName(DataFlow flow)
        {
            try
            {
                using (var en = new MMDeviceEnumerator())
                using (var dev = AudioDeviceSelection.Resolve(en, flow, out _))
                {
                    string name = dev?.FriendlyName;
                    return string.IsNullOrWhiteSpace(name) ? null : name;
                }
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Holds the loopback keep-alive while (and only while) this engine captures
        /// SYSTEM audio; a microphone capture doesn't need it. Balanced against
        /// <see cref="ReleaseKeepAlive"/> so Acquire/Release never drift.
        /// </summary>
        private void EnsureKeepAlive()
        {
            bool want = _activeMode == CaptureMode.SystemAudio;
            if (want && !_keepAliveHeld)
            {
                _keepAliveHeld = true;
                LoopbackKeepAlive.Acquire();
            }
            else if (!want && _keepAliveHeld)
            {
                _keepAliveHeld = false;
                LoopbackKeepAlive.Release();
            }
        }

        private void ReleaseKeepAlive()
        {
            if (_keepAliveHeld)
            {
                _keepAliveHeld = false;
                LoopbackKeepAlive.Release();
            }
        }

        private void StartNoAudioWatchdog()
        {
            CancellationToken token = _cts != null ? _cts.Token : CancellationToken.None;
            Task.Run(async () =>
            {
                try
                {
                    try { await Task.Delay(6000, token); } catch { return; }
                    if (!_running || token.IsCancellationRequested) return;
                    // Two distinct "nothing heard" cases: no bytes at all (capture is
                    // dead / no device) and bytes that are ALL silence (keep-alive is
                    // pumping but no app is actually playing sound). Both deserve the
                    // honest explanation instead of an eternal "Listening…".
                    if (System.Threading.Interlocked.Read(ref _bytesSeen) == 0 || !_loudSeen)
                    {
                        if (_activeMode == CaptureMode.SystemAudio)
                        {
                            // Re-read the slider first: it may well have moved since
                            // capture opened, and these two cases produce a perfectly
                            // healthy capture that carries nothing but silence \u2014 the
                            // single most confusing way for captions to "not work".
                            RefreshEndpointVolume();
                            if (_systemMuted)
                            {
                                RaiseStatus("Your speaker is MUTED, so there is no sound for Tempo to caption. " +
                                            "Unmute it (the speaker icon by the clock) and captions will start. " +
                                            "Tempo captions what your PC plays \u2014 muting silences that too.");
                            }
                            else if (_systemVolume >= 0f && _systemVolume < 0.08f)
                            {
                                RaiseStatus("Your speaker volume is only {0}%, which is too faint to caption reliably. " +
                                            "Turn it up, or switch the caption source to a microphone.",
                                            Math.Round(_systemVolume * 100));
                            }
                            else
                            {
                                RaiseStatus("No audio is playing, so there's nothing to caption yet. " +
                                            "Tempo hears your PC's sound \u2014 play something with audio. " +
                                            "(If this PC has no speaker, switch the caption source to a microphone.)");
                            }
                        }
                        else
                        {
                            RaiseStatus("No sound is reaching the microphone yet. Check it's connected and not muted.");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn("Caption watchdog error: " + ex.Message);
                }
            });
        }

        public void Stop()
        {
            if (_running) { LogSessionSummary(); }
            _running = false;
            _starting = false;
            ReleaseKeepAlive();
            try { _capture?.StopRecording(); } catch { }
            try { _cts?.Cancel(); } catch { }

            try
            {
                if (_capture != null)
                {
                    _capture.DataAvailable -= OnDataAvailable;
                    _capture.RecordingStopped -= OnRecordingStopped;
                    _capture.Dispose();
                }
            }
            catch { }
            _capture = null;
            _openAppPid = 0;
            _appRefusedPid = 0;   // a new session may try that app again

            // Do NOT dispose the Whisper processor here, and do NOT block the UI thread
            // waiting for the worker. The worker disposes its own Whisper objects in its
            // finally once transcription has actually finished, so we never dispose
            // mid-inference (the cause of the intermittent crash on stop) and the UI
            // never freezes. We only detach the fields. StartCore now builds on locals
            // and publishes late, so before the worker exists these fields are normally
            // null and its own paths clean up — the snapshot-dispose below covers the
            // narrow window where the fields were published but _worker wasn't assigned
            // yet (double-Dispose is try-swallowed on both sides, so the overlap with
            // the worker's finally is harmless).
            // Read the worker AND the Whisper objects together, under the same lock
            // StartCore publishes them under. Reading `_worker` separately (as this used
            // to, at the very top of Stop) let a start that had published its processor
            // but not yet assigned its worker look like "no worker owns this" — so Stop
            // freed the native objects and the worker then used them. Taking both at
            // once means we either see a worker (it disposes, after inference ends) or
            // no session at all (we dispose). There is no longer an in-between.
            Task worker;
            WhisperProcessor orphanP;
            WhisperFactory orphanF;
            lock (_lifecycleLock)
            {
                worker = _worker;
                orphanP = _processor;
                orphanF = _factory;
                _processor = null;
                _factory = null;
                _worker = null;
            }

            if (worker == null)
            {
                // No worker was ever started for these, so nothing else will free them.
                try { orphanP?.Dispose(); } catch { }
                try { orphanF?.Dispose(); } catch { }
            }

            // Stale-state hygiene: a session that STOPPED while clipping must not
            // keep reporting "input clipping" through the stopped period and the
            // next session's model load.
            _clipEma = 0f;
            _hpPrevIn = 0f;
            _hpPrevOut = 0f;
            _hpFresh = true;

            lock (_bufferLock) { _mono16k.Clear(); _bufferedSamples = 0; }
            Interlocked.Exchange(ref _decodeStartTick, 0);
        }

        private int _captureRestarts;

        // Serializes the two capture-reopen paths (default-device follow and the
        // stopped-with-error recovery). They used to run concurrently on separate
        // Task threads when a device unplug fired BOTH signals at once — each opened
        // its own capture, one got orphaned still recording with the data handler
        // attached, and two capture threads then corrupted the single-threaded
        // filter/scratch state until captions were toggled. One reopen at a time;
        // a second request while one is in flight is simply dropped (the winner is
        // already opening the current default device).
        private int _reopening;

        /// <summary>
        /// Tears down a capture opened by a reopen that raced <see cref="Stop"/>, and
        /// reports whether it did.
        ///
        /// Both reopen paths run on a task, and opening a WASAPI device is slow —
        /// device enumeration plus client init, comfortably long enough for the user
        /// to switch captions off in the middle of it. Stop() has by then already run
        /// past the point where it disposes the capture and releases the keep-alive,
        /// so it will never come back for one opened afterwards. Left alone that
        /// capture keeps recording with the session stopped: on a microphone the
        /// Windows "in use" indicator stays lit and the device stays held, the
        /// keep-alive ref taken beside it keeps rendering silence to the speaker, and
        /// nothing disposes either until Tempo exits (a later Start overwrites
        /// _capture, orphaning it for good). So the reopen has to clean up after
        /// itself.
        /// </summary>
        private bool AbandonReopenIfStopped(IWaveIn fresh, string where)
        {
            if (_running) { return false; }
            try
            {
                if (fresh != null)
                {
                    fresh.DataAvailable -= OnDataAvailable;
                    fresh.RecordingStopped -= OnRecordingStopped;
                    try { fresh.StopRecording(); } catch { }
                    fresh.Dispose();
                }
            }
            catch { }
            // Only clear the field if it is still OURS: a Start that came after the
            // Stop has every right to have published its own capture by now.
            if (ReferenceEquals(_capture, fresh)) { _capture = null; }
            ReleaseKeepAlive();
            Logger.Info("[Captions] " + where + " abandoned — captions were stopped while the device was opening.");
            return true;
        }

        /// <summary>
        /// Re-opens audio capture on the CURRENT default device. Called when the
        /// user switches the default output in Windows while the OLD device is
        /// still present: no RecordingStopped fires then (the old device is alive,
        /// just silent), so without this captions keep listening to the wrong
        /// device — deaf until toggled. Safe to call any time while running.
        /// </summary>
        public void FollowDefaultDevice()
        {
            if (!_running)
            {
                return;
            }
            System.Threading.Tasks.Task.Run(() =>
            {
                if (System.Threading.Interlocked.CompareExchange(ref _reopening, 1, 0) != 0)
                {
                    return;    // another reopen is mid-flight — it opens the same default
                }
                bool tornDown = false, recording = false;
                try
                {
                    // Stop() can land between the caller's _running check and this task
                    // being scheduled. The recovery path below has always re-checked
                    // here; this one did not, which is how a stopped session could be
                    // left with a live capture.
                    if (!_running) { return; }

                    // Nothing to follow when the capture is healthy and already on the
                    // speaker it would reopen. Every Windows default-speaker change lands
                    // here, and with a speaker PINNED that meant tearing a working capture
                    // down and opening the very same device again — dropping the audio in
                    // flight for nothing. Only system-audio captures are skipped: for a
                    // microphone, or a request that could change the capture mode, the
                    // old always-reopen path still runs.
                    if (_activeMode == CaptureMode.SystemAudio && !_captureLost && _capture != null
                        && (Mode == CaptureMode.SystemAudio || Mode == CaptureMode.Auto))
                    {
                        // One app heard alone is heard on any output: a new default speaker changes nothing it hears.
                        if (_openAppPid != 0) { return; }
                        string open = _openDeviceId;
                        string target = AudioDeviceSelection.ResolveId(DataFlow.Render);
                        if (open != null && target != null &&
                            string.Equals(open, target, StringComparison.OrdinalIgnoreCase))
                        {
                            return;
                        }
                    }
                    // The same for captions on the microphone (round 47): every change in Windows' list of sound devices now
                    // asks for a follow (a microphone plugged in or picked again), and the one already open, healthy and the
                    // one to hear is kept rather than reopened with a gap.
                    if (_activeMode == CaptureMode.Microphone && Mode == CaptureMode.Microphone && !_captureLost && _capture != null)
                    {
                        string open = _openDeviceId;
                        string target = AudioDeviceSelection.ResolveId(DataFlow.Capture);
                        if (open != null && target != null &&
                            string.Equals(open, target, StringComparison.OrdinalIgnoreCase))
                        {
                            return;
                        }
                    }

                    var old = _capture;
                    _capture = null;
                    tornDown = true;
                    try
                    {
                        if (old != null)
                        {
                            old.DataAvailable -= OnDataAvailable;
                            old.RecordingStopped -= OnRecordingStopped;
                            old.StopRecording();
                            old.Dispose();
                        }
                    }
                    catch { }

                    var fresh = CreateCapture(out string err, out string desc);
                    if (fresh == null)
                    {
                        _captureLost = true;   // still deaf — a later speaker arrival retries
                        RaiseStatus(err ?? "The default audio device changed and no replacement was found.");
                        return;
                    }
                    if (AbandonReopenIfStopped(fresh, "follow-device reopen")) { return; }

                    _sourceFormat = fresh.WaveFormat;
                    _srcDesc = DescribeFormat(_sourceFormat);
                    ResetResampler();
                    fresh.DataAvailable += OnDataAvailable;
                    fresh.RecordingStopped += OnRecordingStopped;
                    _capture = fresh;
                    fresh.StartRecording();
                    recording = true;
                    _captureLost = false;      // recovered
                    _captureRestarts = 0;      // fresh budget for the next incident
                    EnsureKeepAlive();
                    // Recording is live and the keep-alive ref is taken, so a Stop that
                    // lands here has to be UNDONE rather than merely skipped. Placed
                    // after EnsureKeepAlive so the release covers the ref it just took.
                    if (AbandonReopenIfStopped(fresh, "follow-device reopen")) { return; }
                    Logger.Info("[Captions] capture following new default device · " + desc);
                }
                catch (Exception ex)
                {
                    Logger.Warn("[Captions] follow-device reopen failed: " + ex.Message);
                    // The old capture was gone and the new one never started (a device busy or still connecting): flagged
                    // lost, so the next device change opens one again (round 53). Left as it was, the new capture looked
                    // healthy on the very device to hear, the check at the top skipped every later follow, and captions
                    // stayed deaf — saying nothing — until switched off and on.
                    if (tornDown && !recording && _running)
                    {
                        _captureLost = true;
                        RaiseStatus("Captions lost the audio device and couldn't reconnect. " +
                                    "Turn Live Captions off and on again to resume.");
                    }
                }
                finally
                {
                    System.Threading.Volatile.Write(ref _reopening, 0);
                }
            });
        }

        private void OnRecordingStopped(object sender, StoppedEventArgs e)
        {
            if (e?.Exception == null)
            {
                return;                             // normal Stop() — nothing to do
            }
            Logger.Warn("Audio capture stopped with error: " + e.Exception.Message);

            // The usual cause is the audio device changing while captions run (head-
            // phones plugged in, an app switching output). The Whisper engine and the
            // transcribe loop are still healthy — only the CAPTURE died — so reopen it
            // on the new default device instead of telling the user to toggle captions.
            if (_running && _captureRestarts < 3)
            {
                _captureRestarts++;
                int attempt = _captureRestarts;
                System.Threading.Tasks.Task.Run(async () =>
                {
                    bool tookGuard = false, recording = false;
                    try
                    {
                        await System.Threading.Tasks.Task.Delay(1200);
                        if (!_running)
                        {
                            return;                 // user turned captions off meanwhile
                        }
                        if (System.Threading.Interlocked.CompareExchange(ref _reopening, 1, 0) != 0)
                        {
                            return;                 // a follow-device reopen beat us to it
                        }
                        tookGuard = true;
                        var old = _capture;
                        _capture = null;
                        try
                        {
                            if (old != null)
                            {
                                old.DataAvailable -= OnDataAvailable;
                                old.RecordingStopped -= OnRecordingStopped;
                                old.Dispose();
                            }
                        }
                        catch { }

                        var fresh = CreateCapture(out string err, out string desc);
                        if (fresh == null)
                        {
                            _captureLost = true;   // deaf — a later speaker arrival retries
                            RaiseStatus(err ?? "The audio device changed and no replacement was found. " +
                                "Turn Live Captions off and on again once a device is back.");
                            return;
                        }
                        // The _running check above happens BEFORE CreateCapture, and
                        // opening a device is slow enough to lose the race on its own.
                        if (AbandonReopenIfStopped(fresh, "capture recovery")) { return; }

                        _sourceFormat = fresh.WaveFormat;
                        _srcDesc = DescribeFormat(_sourceFormat);
                        ResetResampler();
                        fresh.DataAvailable += OnDataAvailable;
                        fresh.RecordingStopped += OnRecordingStopped;
                        _capture = fresh;
                        fresh.StartRecording();
                        recording = true;
                        _captureLost = false;      // recovered
                        _captureRestarts = 0;      // fresh budget for the next incident
                        // Follow the device change: re-point the keep-alive at the new
                        // default speaker (mode may also have flipped system<->mic).
                        EnsureKeepAlive();
                        if (AbandonReopenIfStopped(fresh, "capture recovery")) { return; }
                        if (_keepAliveHeld) { LoopbackKeepAlive.Poke(); }
                        Logger.Info("[Audio] capture reopened after device change (attempt " + attempt + ") · " + desc);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn("Audio capture reopen failed: " + ex.Message);
                        // Deaf, as when no device was found above: flagged lost, so a later device change reconnects
                        // (round 53) — a capture that never started otherwise looked healthy to every follow after it.
                        if (tookGuard && !recording && _running) { _captureLost = true; }
                        RaiseStatus("Captions lost the audio device and couldn't reconnect. " +
                                    "Turn Live Captions off and on again to resume.");
                    }
                    finally
                    {
                        // Release only if WE took the guard — otherwise this would
                        // clobber the other reopen path's in-flight hold.
                        if (tookGuard) { System.Threading.Volatile.Write(ref _reopening, 0); }
                    }
                });
            }
            else if (_running)
            {
                _captureLost = true;   // budget exhausted — a later speaker arrival retries
                RaiseStatus("Captions stopped because the audio device kept changing. " +
                            "Turn Live Captions off and on again to resume.");
            }
        }

        /// <summary>
        /// Converts each captured buffer to 16 kHz mono float samples and appends
        /// them to the shared buffer the worker drains.
        /// </summary>
        private void OnDataAvailable(object sender, WaveInEventArgs e)
        {
            // This runs on an audio capture thread. Any exception that escapes here
            // would crash the whole app (unhandled background-thread exceptions are
            // fatal in .NET), so everything is wrapped defensively. A bad/short audio
            // buffer should just be skipped, never bring Tempo down.
            try
            {
                if (!_running || _sourceFormat == null || e.BytesRecorded <= 0) return;
                // Only the CURRENT capture may feed the pipeline. If a reopen ever
                // orphans an old capture with this handler still attached (the
                // reopen-race window), its callbacks go inert here instead of two
                // capture threads concurrently corrupting the single-threaded
                // scratch/filter/resampler state.
                if (!ReferenceEquals(sender, _capture)) return;

                System.Threading.Interlocked.Add(ref _bytesSeen, e.BytesRecorded);

                int sampleCount = ConvertToFloat(e.Buffer, e.BytesRecorded, _sourceFormat, out int channels);
                if (sampleCount <= 0 || channels < 1) return;
                float[] samples = _convScratch;

                // Down-mix to mono. STEREO and mono average as before; SURROUND
                // (5.1/7.1 over HDMI/DP — standard WAVE order FL FR C LFE RL RR …)
                // is centre-weighted instead: film/game DIALOGUE lives almost
                // entirely in the centre channel, and the old flat average diluted
                // it under music, effects and LFE rumble from the other five-plus
                // channels — audibly worse recognition on exactly the content
                // people caption. LFE is skipped outright (no speech below 120 Hz).
                // The same pass applies the ~20 Hz high-pass (DC/rumble removal),
                // counts rail-hitting samples for the clipping flag, and
                // accumulates the level meter — every sample is already in hand.
                int frames = sampleCount / channels;
                if (frames <= 0) return;
                if (_monoScratch.Length < frames) { _monoScratch = new float[frames]; }
                float[] mono = _monoScratch;
                // The 5.1 slot map is only trustworthy for LOOPBACK: a ≥6-channel
                // CAPTURE device is a multichannel interface (mixer, Scarlett-class),
                // where "channel 3" is someone's microphone, not an LFE — the
                // speaker-layout mix would zero-weight it and kill captions on a
                // perfectly working device. Mic mode always flat-averages.
                bool surround = channels >= 6 && _activeMode == CaptureMode.SystemAudio;
                _surroundActive = surround;
                double levelSq = 0;
                int clipped = 0;
                float hpR = _hpR, hpIn = _hpPrevIn, hpOut = _hpPrevOut;
                if (_hpFresh && frames > 0)
                {
                    // Prime the DC blocker: seeding x[n-1] with the first sample makes
                    // y0 = 0 for constant input, so a biased mic's DC never leaks one
                    // raw sample into _loudSeen / the level meter at (re)open.
                    _hpFresh = false;
                    hpIn = surround
                        ? samples[2] * 0.478f + (samples[0] + samples[1]) * 0.174f
                            + (samples[4] + samples[5]) * 0.087f
                        : FlatAverage(samples, 0, channels);
                }
                for (int i = 0; i < frames; i++)
                {
                    int b = i * channels;
                    float m;
                    // Clipping is judged on the CHANNELS, not the mix — one railed
                    // channel is real distortion even when the mono sum stays
                    // comfortably under the rail (and a >1-sum mix must never be the
                    // judge, or loud clean passages read as "clipping").
                    if (surround)
                    {
                        float fl = samples[b], fr = samples[b + 1], ce = samples[b + 2];
                        float rl = samples[b + 4], rr = samples[b + 5];
                        if (ce > 0.985f || ce < -0.985f || fl > 0.985f || fl < -0.985f ||
                            fr > 0.985f || fr < -0.985f || rl > 0.985f || rl < -0.985f ||
                            rr > 0.985f || rr < -0.985f) { clipped++; }
                        // Dialogue-forward 5.1 mix, weights normalised to sum 1.0 so
                        // legal input can never exceed the source's own peak (a 1.15
                        // sum pushed loud correlated passages past ±1 and the range
                        // clamp then manufactured the very distortion the clipping
                        // flag warns about).
                        m = ce * 0.478f + (fl + fr) * 0.174f + (rl + rr) * 0.087f;
                    }
                    else
                    {
                        float sum = 0f;
                        bool rail = false;
                        for (int c = 0; c < channels; c++)
                        {
                            float v = samples[b + c];
                            if (v > 0.985f || v < -0.985f) { rail = true; }
                            sum += v;
                        }
                        if (rail) { clipped++; }
                        m = sum / channels;
                    }
                    // One-pole high-pass, seamless across buffers.
                    float y = m - hpIn + hpR * hpOut;
                    hpIn = m;
                    hpOut = y;
                    mono[i] = y;
                    levelSq += (double)y * y;
                }
                _hpPrevIn = hpIn;
                _hpPrevOut = hpOut;
                _clipEma = _clipEma * 0.9f + (clipped / (float)frames) * 0.1f;
                double rmsNow = Math.Sqrt(levelSq / frames);
                double db = rmsNow > 0 ? 20.0 * Math.Log10(rmsNow) : -60.0;
                int dbNow = db < -60 ? -60 : db > 0 ? 0 : (int)db;
                _levelDb = dbNow;

                // Also keep the LOUDEST level since the meter last looked.
                //
                // This runs on every capture buffer — about 25 times a second — while the
                // input meter reads it on the 200 ms UI tick. So the meter was seeing one
                // buffer in five and simply not being shown the other four. Speech is
                // spiky at exactly that timescale: land on the gap between two syllables
                // and the bar reads near-silence while someone is plainly talking, and
                // the peak-hold marker above it holds the highest of those lucky samples
                // rather than the real one.
                if (dbNow > _levelPeakDb) { _levelPeakDb = dbNow; }

                // Feed the "have we heard anything real yet" watchdog flag. Strided
                // scan keeps this near-free on the hot capture path.
                if (!_loudSeen)
                {
                    for (int i = 0; i < frames; i += 16)
                    {
                        float v = mono[i];
                        if (v > 0.004f || v < -0.004f) { _loudSeen = true; break; }
                    }
                }

                // Resample mono to 16 kHz — SEAMLESSLY across buffer boundaries (the
                // fractional read position and the boundary sample carry over), so
                // Whisper hears one continuous stream, not 25 stitched snippets/s.
                int outCount = ResampleInto(mono, frames, _sourceFormat.SampleRate, WhisperSampleRate);
                if (outCount <= 0) return;

                lock (_bufferLock)
                {
                    _mono16k.AddRange(new ReadOnlySpan<float>(_outScratch, 0, outCount));
                    _bufferedSamples = _mono16k.Count;
                }

                // Nudge the worker: fresh audio is in. CurrentCount check keeps the
                // semaphore at most 1 (a wake-up flag, not a counter); the rare race
                // where two capture callbacks both pass the check is absorbed by the
                // catch — an extra wake-up is harmless, the loop re-checks the buffer.
                if (_samplesReady.CurrentCount == 0)
                {
                    try { _samplesReady.Release(); } catch (SemaphoreFullException) { }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("Audio capture buffer skipped: " + ex.Message);
            }
        }

        /// <summary>Mutable owner of the live processor so the language lock can swap it.</summary>
        private sealed class ProcessorHolder
        {
            public WhisperProcessor P;
        }

        /// <summary>
        /// Session language lock for multilingual models. Auto-detection runs per
        /// chunk and can FLIP on a noisy/musical chunk, transcribing a stretch in
        /// the wrong language. Once several consecutive chunks agree, the language
        /// is locked (also skipping per-chunk detection cost); if confidence later
        /// collapses for several chunks — the sign the locked language went wrong,
        /// e.g. the user switched to a video in another language — it unlocks and
        /// re-detects. Pure decision logic; the caller performs the actual swap.
        /// </summary>
        private sealed class LanguageLock
        {
            internal const int LockAfter = 4;       // votes the leader needs to win
            private const int UnlockAfter = 3;      // consecutive low-confidence chunks
            private const double LowProb = 0.35;
            private const int MaxVotes = 6;         // cap so a long session can still change its mind

            private readonly Dictionary<string, int> _votes =
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            private string _locked;                 // null = auto-detect
            private int _lowProbStreak;

            /// <summary>The language currently ahead in the vote, or null before any.</summary>
            public string Leading { get; private set; }

            /// <summary>How many votes <see cref="Leading"/> has, out of <see cref="LockAfter"/>.</summary>
            public int LeadingScore { get; private set; }

            /// <summary>
            /// Feed one emission's detected language + average confidence. Returns
            /// the language the processor SHOULD be rebuilt with ("auto" to resume
            /// detection, a code like "en" to lock), or null for no change.
            ///
            /// This used to require LockAfter chunks agreeing BACK TO BACK, which is a
            /// bar game audio never clears: one burst of gunfire or a music sting gets
            /// detected as something else, the streak resets to one, and the session
            /// stays on "auto-detect" forever — paying per-chunk detection the whole
            /// time and free to transcribe a stretch in the wrong language. Votes with
            /// decay keep the same evidence bar while tolerating stray chunks, so a
            /// steady majority still wins on a noisy mix.
            /// </summary>
            public string WantedLanguage(string lang, double avgProb)
            {
                if (_locked == null)
                {
                    // A chunk the engine itself isn't sure about doesn't get to vote —
                    // it neither backs a language nor erodes the leader. Those are the
                    // chunks that were flipping the old streak.
                    if (string.IsNullOrEmpty(lang) || avgProb < LowProb)
                    {
                        return null;
                    }

                    int cur;
                    _votes.TryGetValue(lang, out cur);
                    _votes[lang] = Math.Min(cur + 1, MaxVotes);
                    foreach (string other in new List<string>(_votes.Keys))
                    {
                        if (!string.Equals(other, lang, StringComparison.OrdinalIgnoreCase) &&
                            _votes[other] > 0)
                        {
                            _votes[other]--;
                        }
                    }

                    Leading = null;
                    LeadingScore = 0;
                    foreach (var kv in _votes)
                    {
                        if (kv.Value > LeadingScore) { Leading = kv.Key; LeadingScore = kv.Value; }
                    }
                    return LeadingScore >= LockAfter ? Leading : null;
                }

                _lowProbStreak = avgProb < LowProb ? _lowProbStreak + 1 : 0;
                return _lowProbStreak >= UnlockAfter ? "auto" : null;
            }

            /// <summary>The caller successfully rebuilt the processor for <paramref name="lang"/>.</summary>
            public void Applied(string lang)
            {
                if (lang == "auto")
                {
                    _locked = null;
                    _votes.Clear();
                    Leading = null;
                    LeadingScore = 0;
                    _lowProbStreak = 0;
                }
                else
                {
                    _locked = lang;
                    _lowProbStreak = 0;
                }
            }
        }

        /// <summary>
        /// Drains the audio buffer in fixed windows and runs Whisper on each,
        /// keeping a short overlap so words spanning a boundary aren't lost.
        /// </summary>
        /// <summary>
        /// True when the first <paramref name="count"/> samples of the buffer are below
        /// the silence floor — used to tell "we threw away speech" from "we threw away
        /// nothing" when the backlog is trimmed.
        ///
        /// Sampled rather than summed in full: the discarded span can be many seconds
        /// (19 s was measured), this runs on the decode thread, and a stride of a few
        /// hundred samples answers "was anything audible in here?" just as well as
        /// reading every one.
        /// </summary>
        private static bool RangeIsMostlySilent(System.Collections.Generic.List<float> buffer,
                                                int count, double floor)
        {
            if (buffer == null || count <= 0) { return true; }
            if (count > buffer.Count) { count = buffer.Count; }

            const int Samples = 4000;                       // plenty for an RMS estimate
            int stride = Math.Max(1, count / Samples);
            double sumSq = 0;
            int n = 0;
            for (int i = 0; i < count; i += stride)
            {
                double v = buffer[i];
                sumSq += v * v;
                n++;
            }
            if (n == 0) { return true; }
            return Math.Sqrt(sumSq / n) < floor;
        }

        private async Task TranscribeLoop(WhisperFactory factory, ProcessorHolder holder,
            string modelPath, bool multilingual, CancellationToken token)
        {
            var langLock = new LanguageLock();
            // The language the CURRENT processor was built with — needed when the
            // too-slow ladder rebuilds the processor (beam off) mid-session. What StartCore
            // built it with, not the choice now: a large model loads for up to ~20 s, and a
            // language picked meanwhile must still be switched to below, not taken as done.
            string activeLang = multilingual ? (_builtLanguage ?? StartLanguage()) : "en";
            _builtLanguage = null;
            // The language CHOICE that processor answers to ("auto" or a pinned code), so a new
            // choice made while the session runs is noticed at the next step (see below).
            string appliedPreference = multilingual ? (_builtChoice ?? activeLang) : activeLang;
            _builtChoice = null;
            // Detecting, but built locked to the language the last session settled on (CarriedLanguage): the lock
            // starts there, and unlocks back to detection if the audio says otherwise.
            bool carriedLock = multilingual && appliedPreference == "auto" && activeLang != "auto";
            if (carriedLock) { langLock.Applied(activeLang); }
            // A pinned language takes the lock out of the loop entirely: there is
            // nothing to detect, nothing to settle on, and nothing that can wander off
            // onto a burst of gunfire. It also shows as pinned rather than sitting on
            // "auto-detect" forever, which is what the readout did on game audio that
            // never produced four agreeing chunks in a row.
            if (!multilingual) { _langState = "English model"; }
            else if (carriedLock) { _langState = "locked: " + activeLang + " (as last time)"; }
            else if (activeLang != "auto") { _langState = "pinned: " + activeLang; }
            // Detection starts over with every run: the language the previous session locked onto
            // ("locked: es") was shown from the first moment of the next one, before anything was heard.
            else { _langState = "auto-detect"; }
            int windowSamples = (int)(WhisperSampleRate * WindowSeconds);
            int overlapSamples = (int)(WhisperSampleRate * OverlapSeconds);
            int stepSamples = windowSamples - overlapSamples;
            if (stepSamples < WhisperSampleRate / 2) stepSamples = WhisperSampleRate / 2;

            // Headroom buys ACCURACY, not only speed: carry MORE trailing context
            // into each chunk so words at chunk boundaries are decoded with more of
            // their sentence around them. GPU always affords the big carry (1.15 s);
            // a CPU engine that has EARNED a fast cadence (measured, chunk after
            // chunk) affords a 1.0 s carry — the boundary seam is where the most
            // visible errors live, so spend proven headroom exactly there. Engines
            // without headroom keep the baseline overlap; the audio-context budget
            // covers every combination (checked against the stretched worst case),
            // and the overlap dedupe strips the extra repeated words.
            bool gpuCarry = string.Equals(_runtimeDesc, "Vulkan", StringComparison.OrdinalIgnoreCase);
            int carryBig = (int)(WhisperSampleRate * 1.15);
            int carryFast = (int)(WhisperSampleRate * 1.0);
            int carryKeep = gpuCarry ? carryBig : overlapSamples;

            // Hard cap on how far behind live audio the captions may drift.
            //
            // This used to be three full windows — about 8.4 SECONDS. An engine that
            // can't quite keep up (a mid CPU on a big model) fills that buffer and then
            // just SITS at the cap: it's still transcribing every word, but every word
            // lands on screen many seconds after it was said, forever. That is the "it
            // works but it lags" state, and it was invisible.
            //
            // Live captions are worth more CURRENT than complete. Cap the backlog at a
            // few seconds and throw away the oldest audio past it, so what's on screen
            // tracks what's being said now. Dropped audio is counted and shown in Live
            // Debug ("DROPPED n s"), and the too-slow ladder still shrinks the model —
            // so a machine that genuinely can't cope gets fixed, not just hidden.
            int maxBuffer = (int)(WhisperSampleRate * MaxBacklogSeconds);
            int floorBuffer = stepSamples + stepSamples / 4;   // always room for one step
            if (maxBuffer < floorBuffer) { maxBuffer = floorBuffer; }

            // Carry the tail of the previous window forward as leading context so a
            // word split across a boundary is still seen whole by the next pass.
            float[] carry = Array.Empty<float>();
            // Whether the previous chunk put new words on screen, and how much of the carry it left came from its
            // own step. A chunk that added nothing (all it wrote was its carry over again) never captioned its step,
            // so that part of the next carry holds no words already shown (see carrySoundMs).
            bool lastAddedWords = true;
            int lastCarryFromStep = 0;

            // How quiet the audio was at the seam between the previous step and this one — the
            // previous step's quiet ending, any wholly silent steps skipped in between, and this
            // step's quiet opening. -1 = unknown (audio was dropped or skipped unheard). It decides
            // whether a full stop Whisper put at the end of a window is the speaker's or its own
            // (FixSeamPunctuation).
            int prevTailQuietMs = -1;
            int skippedQuietMs = 0;
            bool english = !multilingual || string.Equals(activeLang, "en", StringComparison.OrdinalIgnoreCase);

            // Checks of the language lock against the audio (see _langCheckAsked).
            long loopStartTick = Environment.TickCount64;
            long lastLangCheckTick = 0;
            double langCheckCostMs = -1;            // measured this session (smoothed); -1 = not yet
            string mismatchLang = null;             // another language heard once, not yet sure enough to move for
            int englishTextChunks = 0;              // chunks in a row written mostly in English words under another lock
            // Started in the language of the last session: the audio may not be in it any more (a Spanish video then, an
            // English one now). The first speech says.
            if (carriedLock && _langCheckAsked == 0)
            {
                _langCheckWhy = "the session started in the language of the last one";
                _langCheckAsked = 2;
            }

            // Moves the lock to another language: the processor rebuilt for it from the model already loaded (a moment, like
            // the lock's own rebuilds), and the next session starts in it.
            bool MoveLanguageLock(string lang, string evidence)
            {
                try
                {
                    var fresh = BuildProcessor(factory, modelPath, lang, _beamActive);
                    var old = holder.P;
                    holder.P = fresh;
                    try { old?.Dispose(); } catch { }
                    string was = activeLang;
                    langLock.Applied(lang);
                    activeLang = lang;
                    english = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
                    _carriedLanguage = lang;
                    _fastLockUnconfirmed = null;
                    _langState = "locked: " + lang;
                    mismatchLang = null;
                    englishTextChunks = 0;
                    _langCheckAsked = 0;
                    Logger.Info("[Captions] the audio is in '" + lang + "' now, not '" + was + "' (" + evidence +
                                ") — the language lock moved with it.");
                    return true;
                }
                catch (Exception ex)
                {
                    Logger.Warn("[Captions] language switch failed: " + ex.Message);
                    return false;
                }
            }

            // One check of the lock: Whisper's own detection on this audio (DetectLanguageWithProbability, on the same
            // locked processor — it leaves its settings alone, scratchpad/langcheck), and what to do about the answer.
            void CheckLanguageLock(float[] audio, bool asked, bool afterPause)
            {
                if (asked) { _langCheckAsked = Math.Max(0, _langCheckAsked - 1); }
                string why = asked ? (_langCheckWhy ?? "asked") : afterPause ? "after a pause" : "a routine check";
                var checkClock = System.Diagnostics.Stopwatch.StartNew();
                string heard = null;
                float sure = 0f;
                try
                {
                    var found = holder.P.DetectLanguageWithProbability(audio);
                    heard = found.Item1;
                    sure = found.Item2;
                }
                catch (Exception dex)
                {
                    Logger.Warn("[Captions] language check failed: " + dex.Message);
                }
                checkClock.Stop();
                lastLangCheckTick = Environment.TickCount64;
                langCheckCostMs = langCheckCostMs < 0 ? checkClock.ElapsedMilliseconds
                                : (langCheckCostMs * 3 + checkClock.ElapsedMilliseconds) / 4;
                string verdict;
                bool other = !string.IsNullOrEmpty(heard) && !string.Equals(heard, activeLang, StringComparison.OrdinalIgnoreCase);
                if (!other && sure >= 0.5f)
                {
                    verdict = "the lock holds";
                    mismatchLang = null;
                    englishTextChunks = 0;
                    _langCheckAsked = 0;
                }
                else if (other && sure >= 0.8f)
                {
                    // Clearly another language. Once is enough where a change was to be expected (asked, after a pause) and
                    // Whisper is all but certain; otherwise the next check must hear the same.
                    bool move = (sure >= 0.9f && (asked || afterPause))
                                || string.Equals(mismatchLang, heard, StringComparison.OrdinalIgnoreCase);
                    if (move)
                    {
                        verdict = MoveLanguageLock(heard, why + "; Whisper heard it " +
                            sure.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " sure")
                            ? "moved to " + heard : "move failed";
                    }
                    else
                    {
                        verdict = "heard " + heard + " — checking again";
                        mismatchLang = heard;
                        _langCheckWhy = "confirming " + heard;
                        _langCheckAsked = Math.Max(_langCheckAsked, 2);
                    }
                }
                else
                {
                    // Music, a shout, a few words: nothing either way. An asked check tries again (attempts left).
                    verdict = "unclear";
                }
                _langCheckLast = (heard ?? "?") + " " + sure.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                                 + " in " + checkClock.ElapsedMilliseconds + " ms (" + why + ") → " + verdict;
                Interlocked.Exchange(ref _langCheckLastTick, lastLangCheckTick);
                // Asked-for checks are logged whatever they found; routine ones only when they found something.
                if (VerboseTrace || asked || (verdict != "the lock holds" && verdict != "unclear"))
                {
                    Logger.Info("[Captions] language check: " + _langCheckLast + ".");
                }
            }

            // Auto-gain level carried across chunks (see below): smoothed so the
            // loudness Whisper hears doesn't pump 8× between chunks.
            double smoothGain = 1.0;

            // Fast start: waiting for a FULL 2.2 s step before the very first pass
            // meant ~3 s from "someone starts talking" to the first words on screen.
            // While nothing has been emitted recently (fresh session, or silence, or
            // a new speaker after a lull) a much shorter step is accepted so the
            // opening words land fast; once text is flowing, the full step returns —
            // long windows hear better mid-stream. Whisper pads every input to 30 s
            // internally, so a short chunk costs the same inference as a full one.
            int fastStartSamples = (int)(WhisperSampleRate * 1.2);
            long lastEmitMs = 0;
            // Cadence earned by measured speed: engines with real headroom take
            // shorter steps so captions update sooner. Two tiers — "fast" (mostly
            // the light models on CPU) and "very fast" (typically the GPU engine,
            // ~10× real time here) — while slow setups keep the full, stable step.
            bool engineFast = false;
            bool engineVeryFast = false;

            // The MARGINAL tier, the opposite of the earned-fast ones: an engine
            // running at ~0.95–1.4× real time (measured live: medium on a 10-core
            // CPU sits at ~1.05×) transcribes every word yet drifts behind and
            // sheds 100–350 ms of audio every few seconds, forever. The fix is
            // counter-intuitive: take BIGGER steps. The encoder's cost per chunk
            // is FLAT (fixed audio context), so a 1.5× window spreads it over 1.5×
            // more audio — ~30% less work per second of speech, which turns
            // "slowly losing" into "keeping up". Captions update a beat slower
            // while stretched; the tier drops out when real headroom returns.
            // (The existing audio context already covers the stretched chunk, so
            // no processor rebuild is needed — it's purely a pacing change.)
            bool engineSlow = false;
            int slowStreak = 0, fastStreak = 0;

            // Outcome-based escalation for the band the per-chunk watchdog can't
            // see. The too-slow ladder fires at >1.4× real time, but an engine at
            // 1.05–1.35× never trips it — it just sheds a few hundred ms of REAL
            // AUDIO every few seconds, forever (words silently missing from the
            // captions). Judge the OUTCOME instead: three separate drop stretches
            // (the 5 s-gated drop log below is the metronome) with no 30 s clean
            // gap means this configuration is losing words persistently — so
            // escalate exactly like the watchdog would: beam off first, then the
            // smaller-model ladder.
            int dropStrikes = 0;
            long lastDropTick = 0;
            // The last six decodes, newest in bit 0: 1 = it was speech (words kept, Whisper sure someone spoke, no decode
            // loop). The too-slow ladder judges the model's pace on those only (SpeechDecodes).
            int speechBits = 0;

            // Tracks which state the processor was last built for, so entering or
            // leaving a game rebuilds it (beam off/on) exactly once per transition.
            bool lowImpactApplied = false;
            // Beam dropped by the too-slow ladder (not by game mode). It used to stay
            // off for the REST of the session even after whatever hogged the machine
            // stopped; now sustained measured headroom brings it back — the first
            // thing sacrificed is the first thing restored.
            bool beamDroppedByLadder = false;
            int beamRestoreChunks = 0;
            // Draft words (DraftWords): how much of the step's audio the last draft heard, what a draft decode costs, and
            // whether the loop has just come back from one (see the step's take).
            int lastDraftHave = 0;
            double draftMsEma = -1;
            bool draftJustRan = false;

            while (!token.IsCancellationRequested)
            {
                bool lowImpact = LowImpactMode;
                if (lowImpact != lowImpactApplied)
                {
                    lowImpactApplied = lowImpact;
                    // Rebuild when the beam state OR the thread count needs to
                    // change. (Threads: game mode halves the cores the decoder
                    // takes — this is what makes the CPU engine courteous to
                    // games, the same way beam-off is.)
                    bool wantBeam = !lowImpact;
                    if (_beamActive != wantBeam ||
                        _threadsActive != TunedThreads(lowImpact, GpuEngineLoaded()))
                    {
                        try
                        {
                            var fresh = BuildProcessor(factory, modelPath, activeLang, allowBeam: wantBeam);
                            var old = holder.P;
                            holder.P = fresh;
                            try { old?.Dispose(); } catch { }
                        }
                        catch (Exception rex)
                        {
                            Logger.Warn("[Captions] low-impact rebuild failed: " + rex.Message);
                        }
                    }
                    Logger.Info(lowImpact
                        ? "[Captions] fullscreen game detected - low-impact captions (relaxed pace, beam off)."
                        : "[Captions] fullscreen closed - full caption quality restored.");
                }

                // A different spoken language picked while running (either language picker): the
                // processor is rebuilt for it from the model already loaded — a moment, as the
                // language lock's rebuilds are, not a model reload — and the session carries on.
                // The pickers used to say "restart captions to apply", and restarting started a NEW
                // session, which cleared the transcript. An English-only model has nothing to switch.
                if (multilingual)
                {
                    string wantLang = StartLanguage();
                    if (!string.Equals(wantLang, appliedPreference, StringComparison.Ordinal))
                    {
                        appliedPreference = wantLang;
                        try
                        {
                            var fresh = BuildProcessor(factory, modelPath, wantLang, _beamActive);
                            var old = holder.P;
                            holder.P = fresh;
                            try { old?.Dispose(); } catch { }
                            // Whatever detection had settled on belonged to the old choice.
                            langLock = new LanguageLock();
                            _carriedLanguage = null;
                            activeLang = wantLang;
                            english = wantLang == "en";
                            _langState = wantLang == "auto" ? "auto-detect" : "pinned: " + wantLang;
                            Logger.Info(wantLang == "auto"
                                ? "[Captions] spoken language changed to auto-detect — applied without a restart."
                                : "[Captions] spoken language changed to " + wantLang + " — applied without a restart.");
                        }
                        catch (Exception lex)
                        {
                            // Keep the current processor, and the state that describes it: the next
                            // start of captions builds with the new choice. Not retried every step —
                            // a rebuild that failed once would fill the log at the pace of the audio.
                            Logger.Warn("[Captions] spoken language change failed: " + lex.Message);
                        }
                    }
                }

                bool quickStart = Environment.TickCount64 - lastEmitMs > 3000;
                // A VERY fast engine also earns a shorter first-words threshold: the
                // onset-trim + minimum-speech guards still protect word integrity,
                // the take just happens ~0.3 s sooner after someone starts talking.
                // The shorter steps an engine has earned, up to the fastest cadence allowed (FastestCadence).
                bool veryFastStep = ForcedCadence >= 0 ? ForcedCadence == 2 : engineVeryFast && FastestCadence >= 2;
                bool fastStep = ForcedCadence >= 0 ? ForcedCadence == 1 : (engineFast || engineVeryFast) && FastestCadence >= 1;
                int fastNow = veryFastStep && !lowImpact ? (int)(WhisperSampleRate * 0.9) : fastStartSamples;
                int need = quickStart ? fastNow
                         : engineSlow ? (stepSamples * 3) / 2
                         : lowImpact ? stepSamples
                         : veryFastStep ? (stepSamples * 3) / 5
                         : fastStep ? (stepSamples * 3) / 4
                         : stepSamples;
                // Stretched steps need the buffer cap to sit ABOVE the take size,
                // or the backlog trim would starve the take forever.
                int takeCap = engineSlow && !quickStart ? (stepSamples * 3) / 2 : stepSamples;
                int maxBufNow = engineSlow ? maxBuffer + WhisperSampleRate : maxBuffer;

                float[] step = null;
                int droppedThisPass = 0;
                // Wall-clock span of the taken step, for the own-voice guard's
                // envelope correlation (which mic frames line up with this audio).
                long stepStartTick = 0, stepEndTick = 0;
                lock (_bufferLock)
                {
                    // END-OF-UTTERANCE early take — the biggest single latency lever
                    // for EVERY model. The keep-alive streams silence continuously,
                    // and silence counts toward the step quota: after a sentence
                    // ended, its audio used to sit in the buffer while up to a
                    // second of pure silence padded the step out. When the buffer
                    // holds real speech and its TAIL has gone quiet (the utterance
                    // is finished — nothing more is coming for this thought), decode
                    // NOW instead of waiting for the quota. Continuous speech never
                    // triggers this (the tail isn't quiet), so mid-stream accuracy
                    // pacing is untouched; stretched (marginal) engines skip it so
                    // their bigger-chunks-keep-pace strategy isn't undermined.
                    bool earlyTake = false;
                    int have = _mono16k.Count;
                    // Just back from a draft decode (DraftWords): the loop did not watch the buffer meanwhile, so the moment
                    // it would have taken the step — a pause after speech (the early take below), or the step coming due —
                    // may have passed. Take the step where it would have been, not where the buffer now ends: drafts must
                    // not move the steps' edges (they did, and the edges' new places made seam repeats — round 30).
                    bool backFromDraft = draftJustRan;
                    draftJustRan = false;
                    if (backFromDraft && !engineSlow && !quickStart)
                    {
                        int pauseAt = EarlyTakeSpot(_mono16k, Math.Min(have, Math.Min(need, stepSamples)));
                        if (pauseAt > 0) { need = pauseAt; earlyTake = true; _earlyTakes++; }
                    }
                    if (!backFromDraft && !engineSlow && !quickStart && have >= (int)(WhisperSampleRate * 0.8)
                        && have < stepSamples)
                    {
                        int tail = (int)(WhisperSampleRate * 0.25);
                        double sq = 0;
                        for (int i = have - tail; i < have; i++)
                        {
                            float v = _mono16k[i];
                            sq += (double)v * v;
                        }
                        bool tailSilent = Math.Sqrt(sq / tail) < 0.002;

                        if (tailSilent)
                        {
                            // Quiet tail — but only take if the BODY carries sound
                            // (a buffer of pure keep-alive silence must keep waiting).
                            for (int i = 0; i < have - tail; i += 16)
                            {
                                float v = _mono16k[i];
                                if (v > 0.004f || v < -0.004f) { earlyTake = true; break; }
                            }
                        }
                    }
                    if (earlyTake) { need = have; _earlyTakes++; }
                    _needSamples = need;

                    // CATCH-UP take — the missing recovery path after a transient
                    // hitch (game loading screen, an installer, a browser spike).
                    // The engine used to drain a queued backlog at only
                    // (1 − decode-rate) per chunk: a 2.5 s queue behind a 0.9×-RT
                    // engine took ~25 s of wall clock to clear, captions visibly
                    // trailing the whole time. The encoder's cost per chunk is FLAT,
                    // so one oversized take (the stretched tier's proven 1.5× size —
                    // same audio-context budget) drains the whole queue in a single
                    // pass at ~2/3 the compute of two normal chunks. Quick-start and
                    // stretched passes keep their own sizing; the counter feeds
                    // Live Debug.
                    bool pressureTake = false;
                    if (!quickStart && !earlyTake && takeCap < (stepSamples * 3) / 2
                        && _mono16k.Count >= stepSamples + stepSamples / 4)
                    {
                        takeCap = (stepSamples * 3) / 2;
                        pressureTake = true;
                    }

                    // Trim runaway backlog first (keep newest audio) so captions stay
                    // current instead of falling further behind with every chunk.
                    if (_mono16k.Count > maxBufNow)
                    {
                        int drop = _mono16k.Count - maxBufNow;

                        // Was any of what we're discarding actually SOUND?
                        //
                        // This trim measures how deep the buffer got, not whether words
                        // were lost — and the buffer fills with whatever the capture
                        // heard, silence included. So a single long decode, or any pause
                        // in the loop, would back up seconds of DIGITAL SILENCE, trim it,
                        // and report "engine is behind live audio — a smaller model, or
                        // the GPU engine, would keep up". Three of those in a row then
                        // dropped beam search and asked for a smaller model.
                        //
                        // Seen on this machine as drops of 6.8 s, 5.4 s and 19.4 s while
                        // nothing was playing at all: the user is told their model can't
                        // keep up, on the evidence of throwing away silence. Losing
                        // silence costs nothing and is not evidence of anything, so it
                        // is discarded quietly and counts towards nothing.
                        double floor = _activeMode == CaptureMode.SystemAudio ? 0.0004 : 0.0015;
                        bool lostRealAudio = !RangeIsMostlySilent(_mono16k, drop, floor);

                        _mono16k.RemoveRange(0, drop);

                        if (lostRealAudio)
                        {
                            // Surface the loss: "DROPPED n s" in Live Debug is the honest
                            // sign the engine can't keep pace on this machine.
                            _droppedMs += (int)(drop * 1000L / WhisperSampleRate);
                            droppedThisPass = drop;
                            // When, and how much: the session total alone kept a single
                            // hitch hours ago reading as "captions are behind" for good.
                            _lastRealDropMs = (int)(drop * 1000L / WhisperSampleRate);
                            Interlocked.Exchange(ref _lastRealDropTick, Environment.TickCount64);
                        }
                    }

                    if (_mono16k.Count >= need)
                    {
                        // Take everything available up to a full step, so a quick-start
                        // pass still uses all the audio that has already arrived.
                        // (CopyTo, not GetRange().ToArray() — one copy instead of two.)
                        int take = Math.Min(_mono16k.Count, takeCap);
                        // Back from a draft: the step it would have taken (see above), the rest left for the next.
                        if (backFromDraft && !pressureTake) { take = Math.Min(take, need); }
                        step = new float[take];
                        _mono16k.CopyTo(0, step, 0, take);
                        _mono16k.RemoveRange(0, take);
                        lastDraftHave = 0;   // the next step's drafts start from nothing
                        if (pressureTake && take > stepSamples) { _catchUpTakes++; }
                        _stepMsActive = (int)(take * 1000L / WhisperSampleRate);
                        // What's left in the buffer is newer than the step, so the
                        // step ENDS that much before now (± the ~40 ms capture
                        // buffer, which the guard's lag scan absorbs).
                        stepEndTick = Environment.TickCount64
                            - _mono16k.Count * 1000L / WhisperSampleRate;
                        stepStartTick = stepEndTick - take * 1000L / WhisperSampleRate;
                    }
                    _bufferedSamples = _mono16k.Count;
                }

                // Falling behind is a real, user-visible condition ("captions lag") that
                // used to happen in total silence. Say it once per stretch, not once per
                // chunk, so the log shows the problem without becoming the problem.
                if (droppedThisPass > 0 && Environment.TickCount64 - _lastDropLogMs > 5000)
                {
                    _lastDropLogMs = Environment.TickCount64;
                    // Honest advice: during a fullscreen game the GAME owns the
                    // GPU/CPU and no engine choice fixes that — don't tell the
                    // user to change settings that aren't the cause.
                    // A language check held the engine just now (see _langCheckAsked): the audio queued behind it says
                    // nothing about the model's pace, and must not count towards a smaller one.
                    bool afterLangCheck = lastLangCheckTick != 0 && Environment.TickCount64 - lastLangCheckTick < 6000;
                    string advice = LowImpactMode
                        ? "The game has the GPU/CPU right now — normal during play; captions catch up between fights."
                        : afterLangCheck ? "A check of the spoken language held the engine (" + (int)Math.Max(0, langCheckCostMs) + " ms) — not counted against the model."
                        // Already on the GPU engine: suggesting it (as this line did) sent the user looking for a switch
                        // that was already on.
                        : gpuCarry ? "Already on the GPU engine: something else was using the graphics card, or this model is at its limit there (a smaller one would keep up)."
                        : "A smaller model, or the GPU engine, would keep up.";
                    long droppedMsNow = droppedThisPass * 1000L / WhisperSampleRate;
                    string behind = "[Captions] engine is behind live audio — dropped " + droppedMsNow + " ms to catch up (total "
                                    + (_droppedMs / 1000.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " s). " + advice;
                    long nowMs = Environment.TickCount64;
                    if (_dropWarnAtMs == 0 || nowMs - _dropWarnAtMs >= DropWarnEveryMs)
                    {
                        FlushDropRollUp();
                        _dropWarnAtMs = nowMs;
                        Logger.Warn(behind);
                    }
                    else
                    {
                        // Within ten minutes of the last warning: the line to Live debug, the count to the roll-up.
                        Logger.Debug(behind);
                        _dropRollCount++;
                        _dropRollMs += droppedMsNow;
                        _dropRollAdvice = advice;
                    }

                    // Persistent word loss OUTSIDE a game is the marginal band the
                    // per-chunk watchdog can't see — escalate on the outcome. Only on SPEECH the engine was behind on
                    // (recentSpeechDecodes): over music or a game's noise a decode runs long writing words nobody said (and
                    // then throws them away), which is no sign the model can't keep up with someone talking — round 25: the
                    // user's "audio is playing but nobody is speaking, and Tempo picked another model".
                    if (!LowImpactMode && !afterLangCheck && SpeechDecodes(speechBits) >= 2 && ++dropStrikes >= 3)
                    {
                        dropStrikes = 0;
                        if (_beamActive)
                        {
                            try
                            {
                                var plain = BuildProcessor(factory, modelPath, activeLang, allowBeam: false);
                                var old = holder.P;
                                holder.P = plain;
                                try { old?.Dispose(); } catch { }
                                beamDroppedByLadder = true;
                                beamRestoreChunks = 0;
                                Logger.Info("[Captions] words were being dropped — decoding simplified (beam off) to keep pace.");
                            }
                            catch (Exception rex)
                            {
                                Logger.Warn("[Captions] beam drop failed: " + rex.Message);
                                _beamActive = false;          // don't retry in a loop
                            }
                        }
                        else if (!_slowFired)
                        {
                            _slowFired = true;
                            Logger.Warn("[Captions] still dropping audio with decoding already simplified — " +
                                        "asking for the next smaller model.");

                            NoteGpuCouldHelp();
                            try { RealTimeTooSlow?.Invoke(); } catch { }
                        }
                    }
                }
                if (droppedThisPass > 0)
                {
                    lastDropTick = Environment.TickCount64;
                    prevTailQuietMs = -1;          // the audio at the seam was thrown away unheard
                    skippedQuietMs = 0;
                    _vadHistory = Array.Empty<float>();   // and it is not "what came before" any more
                }

                // Neither mute nor volume explains a silent capture when the sound is simply going to another output
                // (a game on the headset, a browser pinned to the monitor's speakers). Checked only while OUR endpoint is
                // quiet, so a working session never pays for it — and on its OWN pace (CheckAudioRouting: every 1.5 s).
                // It sat inside the 15 s volume check below, so following the sound took three looks 15 s apart: the
                // first 30–45 s of a game or a video on another output went uncaptioned (round 24, 2026-11-15).
                // Not while one app is heard alone: that capture hears the app on whichever output it plays to, and its quiet
                // is the APP's quiet — another output being loud then is another app, which captions leave out on purpose.
                if (_activeMode == CaptureMode.SystemAudio && _openAppPid == 0) { CheckAudioRouting(_levelDb <= -60); }

                // Re-check the speaker's volume and mute while the session runs.
                //
                // These were read once, when capture opened, so turning the volume down
                // or muting mid-session made captions quietly stop working with the bar
                // still saying "Listening…" — loopback is captured after the slider, so
                // a muted speaker delivers digital silence no matter how loud the video
                // is. Cheap enough at once every 15 s to be worth it, and only ever says
                // something when the answer actually changes.
                if (_activeMode == CaptureMode.SystemAudio &&
                    Environment.TickCount64 - _lastVolumeCheckTick > 15000)
                {
                    _lastVolumeCheckTick = Environment.TickCount64;
                    bool wasMuted = _systemMuted;
                    float wasVol = _systemVolume;
                    RefreshEndpointVolume();
                    if (_systemMuted && !wasMuted)
                    {
                        RaiseStatus("Your speaker was just MUTED — there is no sound left for Tempo to caption. " +
                                    "Unmute it and captions carry on.");
                    }
                    else if (!_systemMuted && wasMuted)
                    {
                        RaiseStatus("Speaker unmuted — listening again.");
                    }
                    else if (!_systemMuted && _systemVolume >= 0f && _systemVolume < 0.08f && wasVol >= 0.08f)
                    {
                        RaiseStatus("Speaker volume dropped to {0}% — too faint to caption reliably. Turn it up, " +
                                    "or switch to a microphone.", Math.Round(_systemVolume * 100));
                    }
                }
                else if (dropStrikes > 0 && lastDropTick != 0
                         && Environment.TickCount64 - lastDropTick > 30000)
                {
                    dropStrikes = 0;   // 30 s clean — the squeeze has passed
                }

                if (step == null)
                {
                    // Draft words (DraftWords): the audio this step has so far, decoded and shown now, where the engine
                    // has the time — never while a game has the machine, nor on a marginal engine, nor while the language
                    // is still being detected (a draft would pay the detection too), and only when the decode fits before
                    // the step is due, by its own measured cost: the step's decode must not wait for it.
                    if (DraftWords && !quickStart && !lowImpact && !engineSlow && holder.P != null
                        && (gpuCarry || engineFast || engineVeryFast) && !(multilingual && activeLang == "auto"))
                    {
                        int haveNow;
                        lock (_bufferLock) { haveNow = _mono16k.Count; }
                        double expectMs = draftMsEma > 0 ? draftMsEma : Math.Max(150.0, _avgInferMs);
                        double roomMs = (need - haveNow) * 1000.0 / WhisperSampleRate;
                        // Room enough (DraftRoomFactor); never more hold than DraftMaxHoldMs, never with audio dropped in
                        // the last 30 s (the engine is short of time as it is).
                        bool roomy = roomMs >= expectMs * DraftRoomFactor + DraftRoomSlackMs
                                     && expectMs + DraftRoomSlackMs - roomMs <= DraftMaxHoldMs
                                     && (lastDropTick == 0 || Environment.TickCount64 - lastDropTick > 30000);
                        if (haveNow >= DraftMinSamples && haveNow >= lastDraftHave + DraftStepSamples && roomy)
                        {
                            float[] arrived;
                            lock (_bufferLock) { arrived = _mono16k.ToArray(); }
                            double draftFloor = _activeMode == CaptureMode.SystemAudio ? 0.0004 : 0.0015;
                            lastDraftHave = haveNow;
                            // Only while the speech goes on: on a quiet tail a sentence may be ending, and the step is then
                            // taken the moment it does (the end-of-utterance early take) — a draft decoding through that
                            // moment moved the step's edge into the next sentence, and the long60 clip got 12–13 words twice
                            // over instead of 1 (draft-batch, round 30).
                            if (!IsMostlySilent(arrived, draftFloor, out _) && !TailIsSilent(arrived))
                            {
                                // What the step's decode will hear: the carry it re-hears, then what has arrived — at the
                                // gain the last decode had (never stepping it: that is the step's to do).
                                var draftAudio = new float[carry.Length + arrived.Length];
                                Array.Copy(carry, 0, draftAudio, 0, carry.Length);
                                Array.Copy(arrived, 0, draftAudio, carry.Length, arrived.Length);
                                float draftPeak = 0f;
                                double draftSq = 0;
                                for (int i = 0; i < draftAudio.Length; i++)
                                {
                                    float v = draftAudio[i];
                                    if (float.IsNaN(v) || float.IsInfinity(v)) { draftAudio[i] = v = 0f; }
                                    draftSq += v * v;
                                    float a = v < 0 ? -v : v;
                                    if (a > draftPeak) { draftPeak = a; }
                                }
                                double draftRms = Math.Sqrt(draftSq / Math.Max(1, draftAudio.Length));
                                double draftGain = smoothGain;
                                if (draftPeak > 0f && draftGain * draftPeak > 0.95) { draftGain = 0.95 / draftPeak; }
                                if (draftGain > 1.02)
                                {
                                    for (int i = 0; i < draftAudio.Length; i++) { draftAudio[i] = Math.Max(-1f, Math.Min(1f, draftAudio[i] * (float)draftGain)); }
                                }
                                var draftClock = System.Diagnostics.Stopwatch.StartNew();
                                string draft = null;
                                try { draft = await DecodeDraftAsync(holder.P, draftAudio, token); }
                                catch (Exception dex) { Logger.Swallow("draft decode", dex); }
                                draftClock.Stop();
                                draftMsEma = draftMsEma < 0 ? draftClock.ElapsedMilliseconds : draftMsEma * 0.7 + draftClock.ElapsedMilliseconds * 0.3;
                                if (draft == null && token.IsCancellationRequested) { continue; }
                                draft = CollapseRepeats(CleanWhisperArtifacts(draft ?? "", draftRms));
                                // Only what the shown caption does not already hold: the carry re-heard is stripped as at a
                                // seam, and a word the seam would take back stays the caption's (a draft retracts nothing).
                                if (draft.Length > 0 && lastEmitMs != 0 && Environment.TickCount64 - lastEmitMs < 6000)
                                {
                                    int captionedDraft = lastAddedWords ? carry.Length : carry.Length - Math.Min(carry.Length, lastCarryFromStep);
                                    int draftCarrySound = carry.Length > 0 ? SoundMs(draftAudio, captionedDraft) : 0;
                                    draft = JoinSeam(_lastEmitted, draft, carry.Length > 0, draftCarrySound, out int draftRetract, prevTailQuietMs);
                                    if (draftRetract > 0) { draft = DropWords(draft, draftRetract, fromEnd: false); }
                                }
                                // The audio stops mid-speech (always, see above): its last word is most likely a piece of one
                                // ("…follows Saat").
                                if (draft.Length > 0) { draft = DropWords(draft, 1, fromEnd: true); }
                                // Not a sentence end: the window's own full stop.
                                if (draft.EndsWith(".", StringComparison.Ordinal) && !draft.EndsWith("..", StringComparison.Ordinal))
                                {
                                    draft = draft.Substring(0, draft.Length - 1);
                                }
                                if (draft.Length > 0)
                                {
                                    RaiseDraft(draft);
                                    if (VerboseTrace)
                                    {
                                        Logger.Info("[Trace] draft " + (int)(draftAudio.Length * 1000L / WhisperSampleRate) + " ms → "
                                                    + draftClock.ElapsedMilliseconds + " ms · “" + draft + "”");
                                    }
                                }
                                draftJustRan = true;
                                continue;   // straight back: the step may be due already
                            }
                        }
                    }
                    // Sleep until the capture callback signals fresh audio (100 ms
                    // timeout as a safety net) rather than polling every 50 ms — the
                    // pass now begins the moment enough sound has arrived instead of
                    // up to a whole poll tick later.
                    try { await _samplesReady.WaitAsync(100, token); } catch { }
                    continue;
                }

                // The pause this step OPENS with, measured before the quick-start trim removes it.
                int leadQuietMs = QuietRunMs(step, fromEnd: false);

                // With the loopback keep-alive, silence flows continuously, so a step
                // taken just as someone starts talking is mostly leading silence with
                // only the first syllable at its end - Whisper then mangles the
                // opening word. Trim the dead lead-in; and if what's left is a tiny
                // fragment of speech that hasn't paused yet, give it back and wait a
                // moment so the first word is transcribed WHOLE instead of clipped.
                if (quickStart)
                {
                    step = TrimLeadingSilence(step);
                    if (step == null || step.Length == 0)
                    {
                        // Pure silence — and the CARRY must not outlive it: left in
                        // place it held the last second of PRE-silence speech, and the
                        // first chunk after a long quiet spell re-heard (and re-showed)
                        // those old words — the seam dedup rightly refuses to strip
                        // repeats that far apart.
                        carry = Array.Empty<float>();
                        continue;
                    }
                    // The trim keeps the TAIL, so the step's start moved forward.
                    stepStartTick = stepEndTick - step.Length * 1000L / WhisperSampleRate;
                    // Too short to decode while the speech is still going: wait for the rest of it. This gave a
                    // fragment back only under 0.6 s, so 0.6–1.0 s of speech cut mid-word went to whisper.cpp, which
                    // skips anything under a second — and once the short input was padded instead, Whisper filled the
                    // cut word in ("Testing, testing" came back as "testing testing testing testing", a 2.6 s decode).
                    // A step whose tail is already quiet is a whole utterance: it is decoded now, padded.
                    if (step.Length + carry.Length < MinDecodeSamples && !TailIsSilent(step))
                    {
                        lock (_bufferLock) { _mono16k.InsertRange(0, step); _bufferedSamples = _mono16k.Count; }
                        // Same event-driven wait: resume as soon as more audio lands.
                        try { await _samplesReady.WaitAsync(80, token); } catch { }
                        continue;                       // speech just began - let it build
                    }
                }

                // Cut the step at a natural PAUSE instead of mid-word when one exists
                // near its end: scan the last ~0.8 s for the quietest 20 ms frame and,
                // if it's genuinely quiet, hand the audio after it back to the buffer.
                // Whisper then sees whole words at chunk boundaries, which removes the
                // "chopped word becomes a wrong word" class of errors. Quick-start
                // chunks are already short — shortening them further just delays the
                // opening words, so they skip the cut.
                if (step.Length >= stepSamples)
                {
                    int before = step.Length;
                    step = CutAtSilence(step);
                    // The audio after the cut went back into the buffer, so this step now
                    // ends EARLIER. Left alone, every caption cut this way would be measured
                    // as arriving up to 0.8 s sooner after its words than it really did.
                    stepEndTick -= (before - step.Length) * 1000L / WhisperSampleRate;
                }

                if (holder.P == null) break;

                // Silence gate on the STEP — the part that is actually NEW. The old
                // gate looked at the assembled chunk, whose loud CARRY tail made a
                // silent step read as sound: a full inference then re-decoded audio
                // that was already transcribed — one wasted decode (CPU or GPU) after
                // EVERY pause in speech, producing text the dedup had to throw away.
                // Real silence also makes the carry worthless as context, and holding
                // it across the quiet spell is what re-surfaced old words later.
                // System audio gets a lower floor than a microphone, and it has to be
                // lower than the auto-gain's own floor further down — otherwise the two
                // disagree and the gain work is unreachable. Loopback is captured after
                // the volume slider, so ordinary dialogue at a modest volume lands at
                // roughly 0.0004-0.0013 RMS: under the 0.0015 default, where it was
                // thrown away as "silence" BEFORE the gain stage could lift it. That is
                // the real reason quiet system audio produced no captions at all rather
                // than poor ones. Digital silence (RMS 0, what the keep-alive streams
                // when nothing plays) stays comfortably below either floor, and a
                // microphone keeps the stricter number so room hiss is still rejected.
                double gateFloor = _activeMode == CaptureMode.SystemAudio ? 0.0004 : 0.0015;
                if (IsMostlySilent(step, gateFloor, out double gatePeak))
                {
                    _chunksSilent++;
                    // Was it actually silent, or only just under the bar? A pile of
                    // near-misses means the floor is too high for THIS source and real
                    // speech is being dropped — the difference between "nothing was
                    // said" and "Tempo could not hear it", which the old counter could
                    // not tell apart.
                    if (gatePeak > gateFloor * 0.5) { _chunksNearMiss++; }
                    _prevStepVoiced = false;   // a pause ends the speech: the next voice starts at the full bar again
                    carry = Array.Empty<float>();
                    skippedQuietMs += (int)(step.Length * 1000L / WhisperSampleRate);   // all of it pause
                    RememberForVad(step, step.Length);
                    RaiseDraft("");            // a draft of nothing goes too
                    continue;
                }

                // Voice gate on the same step: sound is not speech. Over music, a fan or gunfire
                // Whisper writes words nobody said — 15–35 in 30 seconds of scratchpad/syncprobe's
                // noise clip before the no-speech gate, 1–5 after it. Silero, a network trained for
                // exactly this question, heard a voice in no step of that clip and in every step of
                // the speech clip, down to 1/100 of its volume. Skipped like silence: no carry into
                // the next pass, and it counts as a pause at the next seam.
                if (VadGate && _voiceGateOn && !StepHasVoice(step))
                {
                    _vadSkipped++;
                    // Its last 256 ms go back to the buffer rather than away: a word that starts
                    // there has too little of itself in this step to be heard as a voice, and the
                    // next step then begins with its onset instead of 30 ms into it.
                    int back = Math.Min(step.Length / 4, 8 * SileroVad.ChunkSamples);
                    lock (_bufferLock)
                    {
                        _mono16k.InsertRange(0, new ArraySegment<float>(step, step.Length - back, back));
                        _bufferedSamples = _mono16k.Count;
                    }
                    if (VerboseTrace)
                    {
                        Logger.Info("[Trace] no voice in " + (step.Length * 1000L / WhisperSampleRate)
                            + " ms of sound — skipped (" + (back * 1000L / WhisperSampleRate) + " ms kept for the next step).");
                    }
                    carry = Array.Empty<float>();
                    skippedQuietMs += (int)((step.Length - back) * 1000L / WhisperSampleRate);
                    RememberForVad(step, step.Length - back);
                    RaiseDraft("");            // no voice: a draft written over it goes
                    continue;
                }
                RememberForVad(step, step.Length);

                // The pause this step ENDS on (after the cut above), and so the whole pause at the
                // seam with the previous step: its quiet ending, silent steps between, this opening.
                int tailQuietMs = QuietRunMs(step, fromEnd: true);
                int seamPauseMs = prevTailQuietMs < 0 ? -1 : prevTailQuietMs + skippedQuietMs + leadQuietMs;
                // The quiet the PREVIOUS step ended on, kept before it is replaced by this step's below: how JoinSeam
                // knows the previous caption's last word finished before its window did (it was heard whole).
                int prevEndQuietMs = prevTailQuietMs;

                // Build the chunk to transcribe: previous tail (context) + new step.
                // Whether it re-hears the previous chunk's tail decides how its opening
                // words may be joined onto the previous caption (JoinSeam).
                bool overlapped = carry.Length > 0;
                float[] chunk;
                if (carry.Length > 0)
                {
                    chunk = new float[carry.Length + step.Length];
                    Array.Copy(carry, 0, chunk, 0, carry.Length);
                    Array.Copy(step, 0, chunk, carry.Length, step.Length);
                }
                else
                {
                    chunk = step;
                }
                // How much of the re-heard carry is sound that was captioned. A pause holds no words, and nor does
                // a step the previous chunk wrote nothing new for, so a phrase said again is new speech however
                // exactly it repeats the caption before it ("Can you hear me?" twice, 2 s apart, lost the second
                // time — its first 360 ms sat in such a carry): JoinSeam strips only what this sound could hold.
                int captioned = lastAddedWords ? carry.Length : carry.Length - Math.Min(carry.Length, lastCarryFromStep);
                int carrySoundMs = overlapped ? SoundMs(chunk, captioned) : 0;

                // Keep the tail of this chunk as context for the next pass. The keep
                // length follows the engine's MEASURED headroom: a CPU engine on the
                // earned fast tiers affords the bigger carry; one that loses its
                // headroom drops back to the baseline overlap automatically.
                carryKeep = gpuCarry ? carryBig
                          : (engineFast || engineVeryFast) && !engineSlow ? carryFast
                          : overlapSamples;
                _carryMsActive = (int)(carryKeep * 1000L / WhisperSampleRate);
                if (chunk.Length > carryKeep)
                {
                    carry = new float[carryKeep];
                    Array.Copy(chunk, chunk.Length - carryKeep, carry, 0, carryKeep);
                }
                else
                {
                    // COPY, never alias: the auto-gain below multiplies `chunk` in
                    // place, and an aliased carry would bake this pass's gain (up to
                    // 8×) into next pass's context — the seam then gets gained TWICE
                    // (g1·g2 context against g2 speech), a loudness step exactly at
                    // the chunk boundary, and the inflated carry peak makes the peak
                    // guard under-lift the next chunk's genuinely quiet speech. The
                    // sibling branch above already copies; this one must match it.
                    carry = new float[chunk.Length];
                    Array.Copy(chunk, carry, chunk.Length);
                }
                lastCarryFromStep = Math.Min(carry.Length, step.Length);
                lastAddedWords = true;   // until this chunk's decode says otherwise

                // (The silence gate now runs on the STEP above, before assembly — a
                // chunk whose step passed it cannot be silent, so no re-check here.)

                // Own voice? When the guard is attached, compare this step's loudness
                // envelope with the microphone's over the same wall-clock span. A
                // clear match while the mic is hot means the audio is the user's own
                // voice coming back through the speakers (sidetone / "Listen to this
                // device" / chat monitoring) — skip it instead of captioning the user
                // as a phantom speaker. The other side of a call never matches: they
                // are loud while the mic is quiet.
                // NEVER while the engine itself is capturing the MICROPHONE: the user's
                // voice is then the CONTENT, and correlating the mic against itself
                // (similarity ≈ 1) would skip every spoken chunk — captions dead. This
                // covers the sneaky path too: Auto mode silently falls back to the mic
                // when no speaker exists, which the UI's mode check can't see.
                var ownGuard = _activeMode == CaptureMode.Microphone ? null : OwnVoiceGuard;
                if (ownGuard != null && ownGuard.Running && stepStartTick != 0)
                {
                    double[] env = EnvelopeOf(step);
                    double sim = ownGuard.Similarity(stepStartTick, env, out bool micHot);
                    _lastOwnVoiceSimX100 = (int)Math.Round(sim * 100);
                    if (!_echoNoted && ownGuard.EchoMatches > 0)
                    {
                        // Once a session: why the "own voice" filter is letting loud matching stretches through (round 27).
                        _echoNoted = true;
                        Logger.Info("[OwnVoice] the microphone (" + ownGuard.DeviceName + ") hears the speakers — the video's sound "
                                    + "reaches it after it plays, so it is the video, not your voice: captioned, not skipped.");
                    }
                    if (micHot && sim >= OwnVoiceSimilarity)
                    {
                        _ownVoiceSkipped++;
                        if (VerboseTrace)
                        {
                            Logger.Info("[Trace] own voice skipped (similarity "
                                + sim.ToString("0.00") + ", mic hot).");
                        }
                        // Skipped audio must not become next chunk's context: it was
                        // never emitted, so the seam dedup can't strip it — the user's
                        // own last words would open the OTHER party's first caption.
                        // Mirrors the silence gate's carry reset above.
                        carry = Array.Empty<float>();
                        prevTailQuietMs = -1;      // speech went unheard: the seam is unknown
                        skippedQuietMs = 0;
                        continue;
                    }
                }

                // This step is being heard: the next seam starts from ITS quiet ending.
                prevTailQuietMs = tailQuietMs;
                skippedQuietMs = 0;

                // Automatic gain: Whisper hears QUIET audio badly (videos at low
                // volume, distant voices). Lift soft chunks toward a healthy level —
                // capped at 8× so noise isn't amplified into phantom speech, and never
                // touching already-loud audio. The clamp below keeps samples in range.
                double chunkRms;
                {
                    double sq = 0;
                    float peak = 0f;
                    for (int i = 0; i < chunk.Length; i++)
                    {
                        float v = chunk[i];
                        sq += v * v;
                        float a = v < 0 ? -v : v;
                        if (a > peak) { peak = a; }
                    }
                    chunkRms = Math.Sqrt(sq / Math.Max(1, chunk.Length));

                    // Smooth the gain ACROSS chunks instead of recomputing it fresh
                    // each time: a level that jumps 8× between consecutive chunks
                    // (quiet dialogue, loud effect, quiet dialogue) transcribes worse
                    // than a steady one. Loud/silent chunks pull the gain back toward
                    // 1, and a peak guard stops residual gain from clipping a loud
                    // chunk that follows quiet ones.
                    // System audio needs a wider window than a microphone.
                    //
                    // Loopback is captured AFTER the volume slider, so a video at 15%
                    // volume arrives about a seventh of the size of the same video at
                    // full volume — frequently under the 0.0015 floor, where the old
                    // rule applied NO lift at all and handed Whisper something close to
                    // silence. That is the "captions do nothing while a video is clearly
                    // playing" case. A microphone keeps the tighter numbers: it has a
                    // real analogue noise floor, and lifting that hard would transcribe
                    // hiss into phantom speech.
                    //
                    // Loopback has no such floor — when nothing plays it is digital
                    // silence at RMS 0, which sits below the floor and is still never
                    // lifted — so the extra headroom costs nothing and buys back every
                    // quiet source. The peak guard below keeps it clear of clipping.
                    bool loopback = _activeMode == CaptureMode.SystemAudio;
                    double quietFloor = loopback ? 0.00025 : 0.0015;
                    double maxLift = loopback ? 16.0 : 8.0;
                    double target = (chunkRms > quietFloor && chunkRms < 0.05)
                        ? Math.Min(maxLift, 0.1 / chunkRms)
                        : 1.0;
                    smoothGain = smoothGain * 0.6 + target * 0.4;
                    double applied = smoothGain;
                    if (peak > 0f && applied * peak > 0.95)
                    {
                        applied = 0.95 / peak;
                    }
                    if (applied > 1.02)
                    {
                        float gain = (float)applied;
                        for (int i = 0; i < chunk.Length; i++) { chunk[i] *= gain; }
                        _gainX100 = (int)Math.Round(applied * 100);
                    }
                    else
                    {
                        _gainX100 = 100;                // no lift applied this chunk
                    }
                }

                // Sanitise the audio before handing it to the native engine. A stray
                // NaN/Infinity (from an odd device buffer or a resample edge) or an
                // out-of-range sample can crash the native Whisper code rather than
                // throw a catchable exception - which is exactly the kind of hard crash
                // that took the whole app down. Clamp everything to finite [-1, 1].
                for (int i = 0; i < chunk.Length; i++)
                {
                    float v = chunk[i];
                    if (float.IsNaN(v) || float.IsInfinity(v)) { chunk[i] = 0f; }
                    else if (v > 1f) { chunk[i] = 1f; }
                    else if (v < -1f) { chunk[i] = -1f; }
                }

                // The language lock against the audio (see _langCheckAsked). An ASKED check — the sound moved to another app,
                // a session started in the last one's language, English words written under another lock — runs BEFORE
                // this chunk is decoded: a lock that moves is then already right for the chunk that showed it. From 1.0 s of
                // voice: a session's first chunk is a quick 1.2 s one, and checked only from the second it came out in the
                // old language ("Este es un test de audio." for "This is an audio test.", caprecall --carry es); an unclear
                // answer only spends one of the attempts. The routine and after-a-pause checks run AFTER the caption is out
                // (below), so they never hold a caption back. Outside a game, and only within the check's measured cost.
                bool langAfterPause = lastEmitMs != 0 && Environment.TickCount64 - lastEmitMs >= 10000;
                if (_langCheckAsked > 0 && multilingual && !LanguagePinned && activeLang != "auto" && !lowImpact
                    && holder.P != null && chunk.Length >= WhisperSampleRate
                    && Environment.TickCount64 - lastLangCheckTick >= 1500
                    && (langCheckCostMs >= 0 ? langCheckCostMs : EstimateLanguageCheckMs(gpuCarry, modelPath)) <= LanguageCheckMaxMs)
                {
                    CheckLanguageLock(chunk, asked: true, afterPause: langAfterPause);
                }

                try
                {
                    var inferClock = System.Diagnostics.Stopwatch.StartNew();
                    // Decoded while the language is still being detected: Whisper's language pass makes such a chunk
                    // far slower than the model itself is (see FastLockProb), so it says nothing about the model's pace.
                    bool detectingThisChunk = multilingual && activeLang == "auto";
                    Interlocked.Exchange(ref _decodeStartTick, Environment.TickCount64);
                    var sb = new System.Text.StringBuilder();
                    string segLang = null;
                    double probSum = 0;
                    int probCount = 0;
                    // IMPORTANT: do NOT pass the cancellation token into ProcessAsync.
                    // Cancelling the native inference mid-pass can leave the native
                    // engine in a bad state or crash the process (native crashes bypass
                    // try/catch). Instead we let each ~2s chunk finish cleanly and stop
                    // BETWEEN chunks via the while-loop's token check. Worst case,
                    // stopping captions waits one chunk - far better than a crash.
                    //
                    // And for the same reason we must never ABANDON this enumerable
                    // early. Breaking out of an `await foreach` disposes the enumerator,
                    // which runs Whisper.net's cleanup — it removes its segment handler
                    // from a list that the still-running native inference thread is
                    // concurrently enumerating to raise OnNewSegment. That threw
                    // "Collection was modified; enumeration operation may not execute"
                    // inside Whisper.net on a thread we no longer awaited, so it
                    // surfaced as an unobserved task exception on every engine restart
                    // (a model downgrade, a caption toggle). Instead, once cancelled we
                    // keep DRAINING the enumerable to its natural end — just ignoring
                    // the segments — and leave the while-loop afterwards.
                    bool cancelledMidChunk = false;
                    // Too short for whisper.cpp to look at (see MinDecodeSamples): the same audio with silence after it.
                    float[] input = chunk;
                    bool padded = chunk.Length < MinDecodeSamples;
                    if (padded)
                    {
                        input = new float[MinDecodeSamples];
                        Array.Copy(chunk, input, chunk.Length);
                    }
                    // How sure Whisper was, over the segments kept, that someone is speaking: the quiet-audio phrase
                    // filter below only needs to second-guess what it was unsure of.
                    float keptNoSpeech = 0f;
                    await foreach (var seg in holder.P.ProcessAsync(input))
                    {
                        if (cancelledMidChunk || token.IsCancellationRequested)
                        {
                            cancelledMidChunk = true;
                            continue;                   // drain, never break
                        }
                        if (seg == null || string.IsNullOrWhiteSpace(seg.Text)) continue;

                        // Language + confidence stats for the session language lock
                        // (over ALL segments, so wrong-language garbage counts too).
                        if (!string.IsNullOrEmpty(seg.Language)) { segLang = seg.Language; }
                        float p = seg.Probability;
                        if (!float.IsNaN(p) && p > 0f) { probSum += p; probCount++; }
                        if (VerboseTrace)
                        {
                            Logger.Info("[Trace] segment p " + p.ToString("0.00") + " · no-speech "
                                + seg.NoSpeechProbability.ToString("0.00") + " · “" + seg.Text.Trim() + "”");
                        }

                        // Words invented over NON-speech — music, gunfire, a fan. Whisper's own
                        // estimate that nobody is speaking is what gives them away: OpenAI's reference
                        // transcriber (and faster-whisper, both MIT) drops a segment when that estimate
                        // is over 0.6 and the words were unsure. The small models Tempo runs rarely get
                        // that sure: on scratchpad/syncprobe's noise.wav (synthetic music, fan noise,
                        // gunfire — nobody speaking) the invented segments read 0.05–0.59 while every
                        // segment of real speech read 0.00–0.01. So the bar is lower, and it still
                        // needs the unsure words (or a decode loop, "WOAH WOAH WOAH WOAH") to drop one.
                        // Whisper's YouTube sign-offs ("…see you in the next one", "thanks for
                        // watching") need only a hint of doubt: it learned them from millions of
                        // video endings and writes them over any sound at all.
                        float noSpeech = seg.NoSpeechProbability;
                        if (NoSpeechGate && !float.IsNaN(noSpeech)
                            && ((noSpeech >= 0.2f && !float.IsNaN(p) && p < 0.6f)
                                || (noSpeech >= 0.05f && (IsDecodeLoop(seg.Text) || HasOutroSignature(seg.Text)))))
                        {
                            _noSpeechDropped++;
                            continue;
                        }

                        // Confidence gate: a SHORT segment the model itself was very
                        // unsure of is almost always noise heard as words ("phantom
                        // words"). Long low-confidence segments stay — real mumbled
                        // speech is better shown than swallowed. Quick-start chunks
                        // get a gentler bar: their fragments are naturally shakier,
                        // and the OPENING words of speech are the costliest to lose
                        // (observed live: a first chunk's real words were eaten).
                        float dropBelow = quickStart ? 0.12f : 0.20f;
                        if (!float.IsNaN(p) && p > 0f && p < dropBelow)
                        {
                            string t = seg.Text.Trim();
                            int spaces = 0;
                            for (int i = 0; i < t.Length; i++) { if (t[i] == ' ') spaces++; }
                            if (spaces <= 2)                    // 1-3 words
                            {
                                continue;
                            }
                        }
                        if (!float.IsNaN(noSpeech) && noSpeech > keptNoSpeech) { keptNoSpeech = noSpeech; }
                        sb.Append(seg.Text);
                    }
                    Interlocked.Exchange(ref _decodeStartTick, 0);

                    // Cancelled during the chunk: the enumerable has now drained fully
                    // (so Whisper's own cleanup runs with no native work in flight) and
                    // it is safe to leave. Nothing from this chunk is emitted or used to
                    // retune — the session is over.
                    if (cancelledMidChunk)
                    {
                        break;
                    }

                    // Session language lock (multilingual models only): settle on the
                    // detected language once it's consistent; drop back to detection
                    // if confidence collapses (wrong lock, or the content switched).
                    // Keep the figure the language lock computes anyway, so the UI can
                    // show how sure the engine is of what it just wrote.
                    if (probCount > 0)
                    {
                        _lastConfidenceX1000 = (int)Math.Round((probSum / probCount) * 1000.0);
                    }

                    if (multilingual && !LanguagePinned && probCount > 0)
                    {
                        double avgProb = probSum / probCount;
                        string want = langLock.WantedLanguage(segLang, avgProb);
                        // Detection is the expensive part on a slow PC: Whisper runs its language pass over the whole
                        // 30 s window, every chunk, and on the processor that cost a large model ~20 s a chunk — the
                        // engine then threw nearly everything away (caprecall 2026-11-12, Large Turbo q5 on the CPU:
                        // 0 of 17 words detecting the language, 13–17 of 17 with English pinned; the user's own large-v3
                        // sessions dropped ~19 s at a time). Waiting for LockAfter agreeing chunks cost a minute or more
                        // of lost speech. A slow chunk with a confident answer locks it NOW; three unsure chunks after
                        // it unlock it again, as for any lock, so a wrong guess does not stick.
                        double chunkAudioMs = chunk.Length * 1000.0 / WhisperSampleRate;
                        // Only on SPEECH: words kept after the noise filters, every one of them in segments Whisper itself
                        // thought were speech (no-speech under 0.05 — real speech reads 0.00–0.01, invented words over
                        // music and noise 0.05–0.59, see the gate above). A guess made on a music bed or a shout is
                        // exactly the one that would lock the session into the wrong language.
                        bool fastLock = false;
                        if (want == null && detectingThisChunk && !string.IsNullOrEmpty(segLang) && avgProb >= FastLockProb
                            && chunkAudioMs >= 500 && inferClock.ElapsedMilliseconds > chunkAudioMs * 1.4
                            && sb.Length > 0 && keptNoSpeech < 0.05f)
                        {
                            want = segLang;
                            fastLock = true;
                            Logger.Info("[Captions] detecting the language takes longer than the speech on this PC (" +
                                        inferClock.ElapsedMilliseconds + " ms for " + (int)chunkAudioMs + " ms) — locking '" +
                                        segLang + "' now (confidence " +
                                        avgProb.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + ").");
                        }
                        // A fast lock that keeps being written under, with words and a fair confidence, has earned its
                        // carry to the next session.
                        if (want == null && _fastLockUnconfirmed != null)
                        {
                            if (activeLang != _fastLockUnconfirmed) { _fastLockUnconfirmed = null; }
                            else if (sb.Length > 0 && avgProb >= FastLockProb && ++_fastLockConfirmations >= 2)
                            {
                                _carriedLanguage = _fastLockUnconfirmed;
                                _fastLockUnconfirmed = null;
                                Logger.Info("[Captions] the fast language lock held for two more chunks — the next session starts in it.");
                            }
                        }
                        // Show what detection is CURRENTLY leaning towards, not just the
                        // end state. While unsettled this used to read "auto-detect" and
                        // nothing else, so on audio that never settles — most game mixes
                        // — the language readout never said anything at all.
                        if (want == null && langLock.Leading != null)
                        {
                            _langState = "detecting: " + langLock.Leading +
                                         " (" + langLock.LeadingScore + "/" + LanguageLock.LockAfter + ")";
                        }
                        if (want != null)
                        {
                            try
                            {
                                var fresh = BuildProcessor(factory, modelPath, want, _beamActive);
                                var old = holder.P;
                                holder.P = fresh;
                                try { old?.Dispose(); } catch { }
                                langLock.Applied(want);
                                activeLang = want;
                                // English's own repairs (laughter, seam punctuation) follow the language the text is now in:
                                // a session that started detecting kept them off after it had locked onto English.
                                english = string.Equals(want, "en", StringComparison.OrdinalIgnoreCase);
                                mismatchLang = null;
                                englishTextChunks = 0;
                                // The next session of this run starts from it (CarriedLanguage); an unlock forgets it. A fast
                                // lock is carried only once two more chunks have been written under it (_fastLockUnconfirmed).
                                if (want == "auto")
                                {
                                    _carriedLanguage = null;
                                    _fastLockUnconfirmed = null;
                                }
                                else if (fastLock)
                                {
                                    _fastLockUnconfirmed = want;
                                    _fastLockConfirmations = 0;
                                }
                                else
                                {
                                    _carriedLanguage = want;
                                    _fastLockUnconfirmed = null;
                                }
                                _langState = want == "auto" ? "auto-detect" : "locked: " + want;
                                Logger.Info(want == "auto"
                                    ? "[Captions] language unlocked - re-detecting (confidence fell)."
                                    : "[Captions] language locked: " + want);
                            }
                            catch (Exception ex)
                            {
                                // Keep the current processor; the lock will ask again.
                                Logger.Warn("[Captions] language switch failed: " + ex.Message);
                            }
                        }
                    }
                    string text = sb.ToString().Trim();
                    // Scrub Whisper's non-speech artifacts ("[Music]", "(applause)",
                    // "[BLANK_AUDIO]") and its classic quiet-audio hallucinations
                    // ("Thanks for watching!") before anything reaches the screen.
                    // A voice the voice gate heard, in words Whisper was sure were speech (no-speech under 0.05), is
                    // not one of those inventions however quietly it played: a quiet "Thank you." (no-speech 0.00, a
                    // voice in its step) was being thrown away as one. The phrase filter keeps its say over audio
                    // nothing vouched for — the voice gate off for song lyrics, or Whisper itself in doubt.
                    bool heardAsVoice = VadGate && _voiceGateOn && keptNoSpeech < 0.05f;
                    text = CleanWhisperArtifacts(text, heardAsVoice ? double.MaxValue : chunkRms);
                    // Laughter written as fives ("Hahaha 5, 5, 5" — see NormalizeLaughter); before the repeat
                    // collapse below, which would leave seven of them as one lone "5".
                    if (english) { text = NormalizeLaughter(_lastEmitted, text); }
                    // And its decode-loop stutter: the same 3+ word phrase emitted
                    // twice (or more) back-to-back on noisy audio.
                    text = CollapseRepeats(text);
                    // A padded chunk is one short phrase going into silence, and on those Whisper repeats a
                    // word it heard once: "Thank Thank you", a single "Testing" written four times (caprecall).
                    if (padded) { text = CollapseStutter(text); }
                    if (text.Length > 0)
                    {
                        // Because consecutive chunks overlap, the start of this result
                        // often repeats the end of the previous one ("sat on" / "on the
                        // mat" -> "...on on..."). Strip the duplicated overlap so the
                        // caption reads cleanly instead of stuttering words.
                        //
                        // ONLY while the chunks can PHYSICALLY overlap, though: the
                        // carry window is ~1 s, so against an emission older than a few
                        // seconds there is no shared audio and a match is a GENUINE
                        // repeat — "Okay." said again a minute later was being stripped
                        // as an artifact and silently vanished from the captions.
                        bool chunksAdjacent = lastEmitMs != 0 &&
                            Environment.TickCount64 - lastEmitMs < 6000;
                        int retract = 0;
                        if (chunksAdjacent)
                        {
                            text = JoinSeam(_lastEmitted, text, overlapped, carrySoundMs, out retract, prevEndQuietMs);
                        }
                        // A decode loop that wrapped back to an earlier point and ran on to the
                        // token cap leaves a tail that repeats what is already on screen.
                        text = TrimRepeatedTail(chunksAdjacent ? ShownTail(_lastEmitted, retract, string.Empty) : string.Empty, text, carrySoundMs);
                        // Full stops the WINDOW put in, not the speaker: each ~3 s window is decoded as
                        // if it were a whole recording, so Whisper ends every one with a stop ("…from
                        // the west. this morning."). The pause in the audio at the seam tells them apart.
                        string beforeSeamFix = text;
                        text = FixSeamPunctuation(chunksAdjacent ? _lastEmitted : string.Empty, text,
                            chunksAdjacent ? seamPauseMs : int.MaxValue, english, ref retract);
                        if (VerboseTrace)
                        {
                            Logger.Info("[Trace] seam pause " + (chunksAdjacent ? seamPauseMs + " ms" : "(after a gap)")
                                + " · carry sound " + carrySoundMs + " ms"
                                + " · " + (text == beforeSeamFix ? "as heard" : "fixed → “" + text + "”"));
                        }
                        if (text.Length > 0)
                        {
                            // Read by the host inside its handler, like the spoken times below.
                            _retractWords = retract;
                            // What the next chunk is compared against: the END of the caption as
                            // shown, not only this emission — which can be two words ("at 9.")
                            // while the next chunk re-hears further back ("gate at 9, and then…").
                            _lastEmitted = ShownTail(_lastEmitted, retract, text);
                            lastEmitMs = Environment.TickCount64;   // back to full-step cadence
                            Interlocked.Exchange(ref _lastEmitTick, lastEmitMs);
                            _emits++;
                            // Before RaiseText: the host reads LastCaptionSpokenAt inside its
                            // handler to stamp the transcript line with when this was SAID.
                            NoteCaptionTiming(lastEmitMs, stepStartTick, stepEndTick);
                            RaiseText(text);
                        }
                    }
                    lastAddedWords = text.Length > 0;
                    // The step's whole hearing added nothing: whatever a draft showed of it is taken back.
                    if (text.Length == 0) { RaiseDraft(""); }
                    // Speech, for the too-slow ladder (speechBits): words kept, Whisper sure someone spoke, no decode loop.
                    bool speechDecode = text.Length > 0 && keptNoSpeech < 0.2f && !IsDecodeLoop(sb.ToString());
                    speechBits = ((speechBits << 1) | (speechDecode ? 1 : 0)) & 0x3F;

                    // The lock's routine check, and the one after a long pause (where one video ends and the next begins):
                    // now that this caption is out, on the speech it was made from (at least 1.5 s of it). Now and then
                    // means at most ~1/40 of the engine's time, every 20 s at the most often; after a pause only where a
                    // check is quick (≤ 1 s — the GPU), or the first caption after every pause would wait for it.
                    if (speechDecode && _langCheckAsked == 0 && multilingual && !LanguagePinned && activeLang != "auto"
                        && !LowImpactMode && holder.P != null && chunk.Length >= WhisperSampleRate * 3 / 2)
                    {
                        long nowTick = Environment.TickCount64;
                        double costMs = langCheckCostMs >= 0 ? langCheckCostMs : EstimateLanguageCheckMs(gpuCarry, modelPath);
                        double periodMs = Math.Min(600000, Math.Max(20000, costMs * 40));
                        bool due = nowTick - Math.Max(lastLangCheckTick, loopStartTick) >= periodMs;
                        bool pauseCheck = langAfterPause && costMs <= 1000;
                        if (nowTick - lastLangCheckTick >= 8000 && (due || pauseCheck) && costMs <= LanguageCheckMaxMs)
                        {
                            // Not the decode's time: the pace the too-slow ladder reads must not include it.
                            inferClock.Stop();
                            CheckLanguageLock(chunk, asked: false, afterPause: langAfterPause);
                            inferClock.Start();
                        }
                    }

                    // Written under a lock to another language, English speech keeps its own small words (EnglishShare) —
                    // free evidence the audio changed, put to Whisper's own detection where that is affordable.
                    if (multilingual && !LanguagePinned && activeLang != "auto" && text.Length > 0
                        && !string.Equals(activeLang, "en", StringComparison.OrdinalIgnoreCase))
                    {
                        double share = EnglishShare(text);
                        if (share >= 0.25) { englishTextChunks++; }
                        else if (share >= 0) { englishTextChunks = 0; }
                        if (englishTextChunks >= 1)
                        {
                            double cost = langCheckCostMs >= 0 ? langCheckCostMs : EstimateLanguageCheckMs(gpuCarry, modelPath);
                            if (cost <= LanguageCheckMaxMs)
                            {
                                if (_langCheckAsked == 0)
                                {
                                    _langCheckWhy = "the words read as English";
                                    _langCheckAsked = 2;
                                }
                            }
                            else if (englishTextChunks >= 2)
                            {
                                // Too costly to ask Whisper on this PC: two chunks in a row of English words are the answer.
                                MoveLanguageLock("en", "two chunks in a row written in English words; asking Whisper would cost ~"
                                                       + (int)Math.Round(cost / 1000) + " s on this PC");
                            }
                        }
                    }

                    // Real-time watchdog: if transcribing a chunk keeps taking longer
                    // than the audio it covers, this model can NEVER catch up on this
                    // PC — captions drift minutes behind (measured ~40 s per chunk
                    // with Large Turbo on a mid CPU). Tell the host once so it can
                    // drop to a smaller model instead of silently lagging forever.
                    inferClock.Stop();
                    double audioMs = chunk.Length * 1000.0 / WhisperSampleRate;
                    _lastInferMs = (int)inferClock.ElapsedMilliseconds;
                    _lastChunkMs = (int)audioMs;
                    // The worst decode of the last minute or so. The smoothed average hides a
                    // single runaway decode completely, and that one decode is the freeze.
                    long inferDone = Environment.TickCount64;
                    if (_lastInferMs >= _worstInferMs || inferDone - Interlocked.Read(ref _worstInferTick) > 60000)
                    {
                        _worstInferMs = _lastInferMs;
                        Interlocked.Exchange(ref _worstInferTick, inferDone);
                    }
                    _chunksDone++;
                    // Smoothed inference time (EMA ~ last 8 chunks) for Live Debug —
                    // one steady number instead of a jittering per-chunk reading.
                    _avgInferMs = _avgInferMs == 0
                        ? _lastInferMs
                        : (_avgInferMs * 7 + _lastInferMs) / 8;
                    // Smoothed real-time factor for Live Debug — only meaningful
                    // chunks count (a short quick-start chunk's flat encoder cost
                    // makes its ratio look far worse than the engine really is).
                    // On speech only (speechDecode): a decode over music that runs on writing words nobody said — to the
                    // token cap, then thrown away — is no measure of how the model keeps up with a voice, and this pace is
                    // what the too-slow ladder sizes its jump by.
                    if (audioMs >= 800 && speechDecode)
                    {
                        int rtfNow = (int)(inferClock.ElapsedMilliseconds * 100 / audioMs);
                        _rtfX100 = _rtfX100 == 0 ? rtfNow : (_rtfX100 * 7 + rtfNow) / 8;
                    }
                    // Plenty of headroom? Earn the shorter step (snappier updates).
                    // Judged only on meaningful chunks — a short quick-start chunk's
                    // flat encoder cost would revoke a tier the engine has genuinely
                    // earned, so after EVERY pause the second caption paid a full-step
                    // wait (+0.3–0.5 s) and the seam carry shrank for that pass. Same
                    // gate the marginal tier below uses; short chunks leave the flags
                    // untouched (neither earned nor revoked).
                    if (audioMs >= WindowSeconds * 600)
                    {
                        engineFast = inferClock.ElapsedMilliseconds < audioMs * 0.35;
                        engineVeryFast = inferClock.ElapsedMilliseconds < audioMs * 0.15;
                    }

                    // Marginal detection for the stretched tier — judged only on
                    // full-size chunks (quick-start chunks are short, so their flat
                    // encoder cost makes the ratio look far worse than it is).
                    if (audioMs >= WindowSeconds * 600)   // ≥60% of a full window
                    {
                        // A slow decode counts only on speech (speechDecode), like the too-slow ladder below: the stretch drops
                        // beam search with it, and music that loops the decoder to its token cap is not the model's pace.
                        if (inferClock.ElapsedMilliseconds > audioMs * 0.95) { if (speechDecode) { slowStreak++; fastStreak = 0; } }
                        else if (inferClock.ElapsedMilliseconds < audioMs * 0.75) { fastStreak++; slowStreak = 0; }
                        // Between the two thresholds: HOLD both streaks. A marginal
                        // engine hovers around 1.0× and constantly dips through this
                        // band — resetting here meant "3 consecutive slow chunks"
                        // never happened and the stretch never engaged (seen live).
                        if (!engineSlow && slowStreak >= 3)
                        {
                            engineSlow = true;
                            slowStreak = 0;
                            Logger.Info("[Captions] engine is marginal on this model — stretching to 1.5× " +
                                        "windows (fewer, bigger chunks keep pace; captions update a beat slower).");
                            // A marginal engine needs every point of headroom NOW:
                            // beam-off buys ~20–30% on its own, often the whole gap
                            // between "sheds words forever" and "keeps up". It was
                            // the first thing the >1.4× watchdog sacrificed anyway —
                            // don't make the 1.0–1.4× band wait to lose words first.
                            // Restored automatically by the sustained-headroom check.
                            if (_beamActive && !LowImpactMode)
                            {
                                try
                                {
                                    var plain = BuildProcessor(factory, modelPath, activeLang, allowBeam: false);
                                    var old = holder.P;
                                    holder.P = plain;
                                    try { old?.Dispose(); } catch { }
                                    beamDroppedByLadder = true;
                                    beamRestoreChunks = 0;
                                    Logger.Info("[Captions] decoding simplified (beam off) alongside the stretch.");
                                }
                                catch (Exception rex)
                                {
                                    Logger.Warn("[Captions] beam drop failed: " + rex.Message);
                                }
                            }
                        }
                        else if (engineSlow && fastStreak >= 6)
                        {
                            engineSlow = false;
                            fastStreak = 0;
                            Logger.Info("[Captions] engine has headroom again — normal caption pace restored.");
                        }
                    }

                    _cadenceTier = LowImpactMode ? "low-impact (game)"
                                 : engineSlow ? "stretched ×1.5 (marginal engine)"
                                 : (ForcedCadence >= 0 ? ForcedCadence == 2 : engineVeryFast && FastestCadence >= 2) ? "very fast ×0.6"
                                 : (ForcedCadence >= 0 ? ForcedCadence == 1 : (engineFast || engineVeryFast) && FastestCadence >= 1) ? "fast ×0.75"
                                 : "standard";

                    // Beat-by-beat pipeline trace for the Live Debug window (opt-in).
                    if (VerboseTrace)
                    {
                        double rtf = audioMs > 0 ? inferClock.ElapsedMilliseconds / audioMs : 0;
                        string shown = text.Length == 0 ? "(nothing shown)"
                            : "“" + (text.Length > 60 ? text.Substring(0, 60) + "…" : text) + "”";
                        string heard = text.Length == 0 || _syncNewestMs < 0 ? ""
                            : " · out " + (_syncNewestMs / 1000.0).ToString("0.0") + "–"
                              + (_syncOldestMs / 1000.0).ToString("0.0") + " s after heard";
                        Logger.Info("[Trace] chunk " + (int)audioMs + " ms → " + _lastInferMs +
                                    " ms (" + rtf.ToString("0.00") + "×RT) · backlog " +
                                    BacklogSeconds.ToString("0.0") + " s · gain " +
                                    (_gainX100 / 100.0).ToString("0.0") + "×" + heard + " · " + shown);
                    }
                    // Sustained headroom → restore what the ladder gave up. Beam comes
                    // back FIRST (cheap rebuild, it was the first thing dropped): ~25
                    // consecutive comfortably-fast chunks proves the squeeze is over.
                    // If the ladder immediately drops it again, the too-slow guard
                    // handles it — no oscillation, the 25-chunk bar re-arms each time.
                    if (!LowImpactMode && beamDroppedByLadder && !_beamActive
                        && inferClock.ElapsedMilliseconds < audioMs * 0.45)
                    {
                        beamRestoreChunks++;
                        if (beamRestoreChunks >= 25)
                        {
                            beamRestoreChunks = 0;
                            try
                            {
                                var withBeam = BuildProcessor(factory, modelPath, activeLang, allowBeam: true);
                                var old = holder.P;
                                holder.P = withBeam;
                                try { old?.Dispose(); } catch { }
                                if (_beamActive)
                                {
                                    beamDroppedByLadder = false;
                                    Logger.Info("[Captions] headroom returned — beam-search decoding restored.");
                                }
                            }
                            catch (Exception rex)
                            {
                                Logger.Warn("[Captions] beam restore failed: " + rex.Message);
                                beamDroppedByLadder = false;   // don't retry in a loop
                            }
                        }
                    }
                    else
                    {
                        beamRestoreChunks = 0;
                    }

                    // Sustained headroom → tell the host it can try stepping a
                    // too-slow downgrade back up. Only counted OUTSIDE game mode
                    // (a game's absence of load proves nothing about after), and
                    // any single slow chunk resets the streak.
                    if (!LowImpactMode && inferClock.ElapsedMilliseconds < audioMs * 0.30)
                    {
                        _headroomChunks++;
                        if (_headroomChunks >= 60)
                        {
                            _headroomChunks = 0;
                            try { RealTimeHeadroom?.Invoke(); } catch { }
                        }
                    }
                    else
                    {
                        _headroomChunks = 0;
                    }

                    // A chunk that kept pace (or was only marginally slow) ends a run of hopeless ones.
                    if (!(audioMs >= 500 && inferClock.ElapsedMilliseconds > audioMs * HopelessFactor)) { _hopelessChunks = 0; }

                    if (LowImpactMode)
                    {
                        // A fullscreen game owns the GPU/CPU: slow chunks are the
                        // GAME's doing, not the model's. Escalating now would
                        // hot-load a different model file mid-match (a guaranteed
                        // freeze-length hitch) and downgrade quality for a
                        // temporary cause. Hold the too-slow ladder until the game
                        // closes — the backlog drop above already keeps captions
                        // live in the meantime.
                        _slowChunks = 0;
                    }
                    else if (detectingThisChunk)
                    {
                        // Slow because Whisper was detecting the language, not because the model can't keep pace: the
                        // fix for that is locking the language (above), and stepping the model down instead would have
                        // traded accuracy for nothing — large-v3 → Turbo → Turbo q5, each still detecting just as slowly.
                    }
                    else if (!speechDecode)
                    {
                        // Not speech (speechDecode): music, a game's noise, a decode loop run out to the token cap. How long
                        // that took says nothing about keeping up with someone talking — round 25, the user's "audio is
                        // playing but nobody is speaking, and Tempo thought it wasn't working and picked another model".
                        // Neither counted nor forgiven: the next speech decides.
                    }
                    else if (!_slowFired && audioMs >= 500 && inferClock.ElapsedMilliseconds > audioMs * HopelessFactor
                             && ++_hopelessChunks >= 2)
                    {
                        // Twice in a row, not once. A session's first chunk — and the first after the engine is rebuilt —
                        // carries one-off costs (the model's first touch of its weights, the GPU engine compiling its
                        // shaders) that can take several times the speech without the model being slow at all; stepped
                        // down on that alone, a fine model was traded for a smaller one for the whole session. A first
                        // hopeless chunk falls through to the ladder below as an ordinary slow one.
                        // Hopeless, not marginal. Beam search off buys about 1.5×; it cannot close a gap of three times
                        // and more, and every chunk spent finding that out throws its own length of speech away. The
                        // user's large-v3 on the processor (2026-11-03): ~20 s a 2 s chunk, 38.6 s of speech dropped in
                        // a minute, two captions — the two-rung ladder below needed four such chunks before it asked for
                        // a smaller model. Straight to the next one.
                        _slowFired = true;
                        // Tagged (2026-11-16): untagged, Live debug's "tag:captions" filter and its colours missed it.
                        Logger.Warn("[Captions] model far too slow for real time: " + inferClock.ElapsedMilliseconds + " ms for " +
                                    (int)audioMs + " ms of audio — asking for the next smaller model now.");
                        NoteGpuCouldHelp();
                        try { RealTimeTooSlow?.Invoke(); } catch { }
                    }
                    else if (inferClock.ElapsedMilliseconds > audioMs * 1.4)
                    {
                        _slowChunks++;
                        if (_slowChunks >= 2 && _beamActive)
                        {
                            // FIRST rung of the too-slow ladder: give up beam search
                            // (a small accuracy trim) before anything drastic like
                            // shrinking the model or abandoning the GPU engine.
                            try
                            {
                                var plain = BuildProcessor(factory, modelPath, activeLang, allowBeam: false);
                                var old = holder.P;
                                holder.P = plain;
                                try { old?.Dispose(); } catch { }
                                _slowChunks = 0;
                                beamDroppedByLadder = true;
                                beamRestoreChunks = 0;
                                Logger.Info("[Captions] decoding simplified (beam off) to hold real-time pace.");
                            }
                            catch (Exception rex)
                            {
                                Logger.Warn("[Captions] beam drop failed: " + rex.Message);
                                _beamActive = false;          // don't retry in a loop
                            }
                        }
                        else if (_slowChunks >= 2 && !_slowFired)
                        {
                            _slowFired = true;
                            Logger.Warn("[Captions] model too slow for real time: " +
                                inferClock.ElapsedMilliseconds + " ms for " + (int)audioMs + " ms of audio.");
                            NoteGpuCouldHelp();
                            try { RealTimeTooSlow?.Invoke(); } catch { }
                        }
                    }
                    else if (_slowChunks > 0)
                    {
                        _slowChunks--;
                    }
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Exchange(ref _decodeStartTick, 0);
                    break;
                }
                catch (Exception ex)
                {
                    Interlocked.Exchange(ref _decodeStartTick, 0);
                    RaiseStatus("Transcription error: {0}", ex.Message);
                    try { await Task.Delay(500, token); } catch { }
                }
            }
        }

        /// <summary>
        /// Drops the silent lead-in from a chunk, keeping a short 0.12 s ramp before
        /// the first real sound so the onset isn't clipped. Returns null when the
        /// whole chunk is silence. Threshold matches the keep-alive's "loud" gate.
        /// </summary>
        private static float[] TrimLeadingSilence(float[] step)
        {
            const float gate = 0.004f;
            int onset = -1;
            for (int i = 0; i < step.Length; i++)
            {
                float v = step[i];
                if (v > gate || v < -gate) { onset = i; break; }
            }
            if (onset < 0)
            {
                return null;                                   // nothing but silence
            }
            int leadIn = (int)(WhisperSampleRate * 0.12);
            int start = Math.Max(0, onset - leadIn);
            if (start <= 0)
            {
                return step;                                   // already starts with sound
            }
            var trimmed = new float[step.Length - start];
            Array.Copy(step, start, trimmed, 0, trimmed.Length);
            return trimmed;
        }

        /// <summary>
        /// Loudness envelope of a step at the own-voice guard's 20 ms resolution —
        /// one RMS per frame, matching the mic monitor's ring so the two series can
        /// be cross-correlated directly.
        /// </summary>
        private static double[] EnvelopeOf(float[] step)
        {
            int frame = WhisperSampleRate / 50;                    // 20 ms
            int frames = Math.Max(1, step.Length / frame);
            var env = new double[frames];
            for (int f = 0; f < frames; f++)
            {
                double sq = 0;
                int start = f * frame;
                int end = Math.Min(step.Length, start + frame);
                for (int i = start; i < end; i++) { sq += (double)step[i] * step[i]; }
                env[f] = Math.Sqrt(sq / Math.Max(1, end - start));
            }
            return env;
        }

        /// <summary>Adds the first <paramref name="count"/> samples of a step to what Silero warms up on.</summary>
        private void RememberForVad(float[] step, int count)
        {
            if (step == null || count <= 0) { return; }
            float[] old = _vadHistory;
            int keepOld = Math.Min(old.Length, Math.Max(0, VadHistorySamples - count));
            int takeNew = Math.Min(count, VadHistorySamples);
            var next = new float[keepOld + takeNew];
            Array.Copy(old, old.Length - keepOld, next, 0, keepOld);
            Array.Copy(step, count - takeNew, next, keepOld, takeNew);
            _vadHistory = next;
        }

        /// <summary>
        /// Whether Silero hears a voice in <paramref name="step"/>: at least 64 ms of it (two 32 ms
        /// frames) at even odds or better, after warming up on the 2 s of audio that came before it.
        ///
        /// Quiet audio is lifted first, to a peak of 0.05 (at most 30x): loopback dialogue at a modest
        /// volume arrives at 0.0004-0.0013 RMS, and at 1/100 of the speech clip's level one step in 29
        /// went unheard without that. Louder audio is left alone — lifting everything to a fixed peak
        /// made the synthetic melody read as a voice more often. True whenever the model is missing
        /// or fails: then this gate simply is not there.
        /// </summary>
        /// <summary>
        /// Whether the step before this one was heard as a voice (cleared by a silent step) — for the continuation bar,
        /// which is off (see <see cref="VadHysteresis"/>).
        /// </summary>
        private bool _prevStepVoiced;

        /// <summary>
        /// A lower bar for a step that follows a voiced one (Silero's own continuation rule). OFF: measured 2026-11-15
        /// (caprecall, Large Turbo Compact on the GPU, speech with a music bed under it and music alone, two batches),
        /// it caught no more words — 240 / 241 / 240 of 276 at 0.35×2, 0.35×4 and 0.42×2 frames against 239 without —
        /// while 30 s of music alone gave 14 invented words in every variant against 4 without. A harness switch now
        /// (caprecall --vadbar / --vadframes; --nohyst is the default).
        /// </summary>
        internal static bool VadHysteresis = false;
        /// <summary>The continuation bar, and how many 32 ms frames must reach it (caprecall --vadbar / --vadframes).</summary>
        internal static float VadContinueBar = 0.35f;
        internal static int VadContinueFrames = 2;

        private bool StepHasVoice(float[] step)
        {
            bool continuing = _prevStepVoiced && VadHysteresis;
            bool voicedNow = StepHasVoiceAt(step, continuing ? VadContinueBar : 0.5f, continuing ? VadContinueFrames : 2);
            _prevStepVoiced = voicedNow;
            return voicedNow;
        }

        private bool StepHasVoiceAt(float[] step, float threshold, int needFrames)
        {
            if (!_vadLoaded)
            {
                _vadLoaded = true;
                _vad = SileroVad.LoadEmbedded();
                Logger.Info(_vad != null
                    ? "[Captions] voice detection: Silero VAD " + _vad.Version + " loaded."
                    : "[Captions] voice detection unavailable — captions run without it.");
            }
            SileroVad vad = _vad;
            if (vad == null || step == null || step.Length == 0) { return true; }
            try
            {
                float[] history = _vadHistory;
                int warm = history.Length - history.Length % SileroVad.ChunkSamples;
                var x = new float[warm + step.Length];
                if (warm > 0) { Array.Copy(history, history.Length - warm, x, 0, warm); }
                Array.Copy(step, 0, x, warm, step.Length);

                float peak = 0f;
                for (int i = 0; i < x.Length; i++)
                {
                    float a = x[i] < 0 ? -x[i] : x[i];
                    if (a > peak) { peak = a; }
                }
                if (peak <= 0f) { return false; }
                float gain = peak < 0.05f ? Math.Min(0.05f / peak, 30f) : 1f;
                if (gain > 1f)
                {
                    for (int i = 0; i < x.Length; i++) { x[i] *= gain; }
                }

                vad.Reset();
                int voiced = 0;
                float best = 0f;
                bool trace = VerboseTrace;
                for (int i = 0; i < x.Length; i += SileroVad.ChunkSamples)
                {
                    float p = vad.Process(x, i);
                    if (i < warm) { continue; }
                    if (p > best) { best = p; }
                    if (p >= threshold && ++voiced >= needFrames && !trace) { return true; }
                }
                if (trace)
                {
                    Logger.Info("[Trace] voice check: " + voiced + " voiced frame(s) of " + ((x.Length - warm + 511) / 512)
                        + ", best " + best.ToString("0.00") + ", gain " + gain.ToString("0.0") + "x, warm-up " + warm + " samples.");
                }
                return voiced >= needFrames;
            }
            catch (Exception ex)
            {
                Logger.Swallow("Captions/VAD", ex);
                return true;
            }
        }

        /// <summary>True when the last ~0.15 s of the chunk is quiet (utterance ended).</summary>
        private static bool TailIsSilent(float[] step)
        {
            int tail = Math.Min(step.Length, (int)(WhisperSampleRate * 0.15));
            if (tail <= 0) return true;
            double sq = 0;
            for (int i = step.Length - tail; i < step.Length; i++) { sq += step[i] * step[i]; }
            return Math.Sqrt(sq / tail) < 0.002;
        }

        /// <summary>
        /// Finds the quietest 20 ms frame in the tail of <paramref name="step"/> and,
        /// when it is a real pause (much quieter than the step overall) and cutting
        /// there keeps at least half the step, splits the step at that point and puts
        /// the remainder back at the FRONT of the shared buffer for the next pass.
        /// </summary>
        private float[] CutAtSilence(float[] step)
        {
            try
            {
                const int frame = WhisperSampleRate / 50;                  // 20 ms
                int tail = Math.Min(step.Length / 2, (int)(WhisperSampleRate * 0.8));
                if (tail < frame * 4)
                {
                    return step;
                }

                double totalSq = 0;
                for (int i = 0; i < step.Length; i++) { totalSq += step[i] * step[i]; }
                double stepRms = Math.Sqrt(totalSq / step.Length);
                if (stepRms <= 0)
                {
                    return step;
                }

                int bestCut = -1;
                double bestRms = double.MaxValue;
                for (int start = step.Length - tail; start + frame <= step.Length; start += frame)
                {
                    double sq = 0;
                    for (int i = start; i < start + frame; i++) { sq += step[i] * step[i]; }
                    double rms = Math.Sqrt(sq / frame);
                    if (rms < bestRms)
                    {
                        bestRms = rms;
                        bestCut = start + frame / 2;                       // middle of the quiet frame
                    }
                }

                // Only cut at a genuine pause — a merely-quieter patch of speech stays.
                if (bestCut <= step.Length / 2 || bestRms > stepRms * 0.35)
                {
                    return step;
                }

                int remainder = step.Length - bestCut;
                if (remainder > 0)
                {
                    var back = new float[remainder];
                    Array.Copy(step, bestCut, back, 0, remainder);
                    lock (_bufferLock)
                    {
                        _mono16k.InsertRange(0, back);
                        _bufferedSamples = _mono16k.Count;
                    }
                    var cut = new float[bestCut];
                    Array.Copy(step, 0, cut, 0, bestCut);
                    return cut;
                }
                return step;
            }
            catch
            {
                return step;                                               // never let tuning break capture
            }
        }

        // Sound-descriptor words Whisper wraps in [brackets]/(parens) when it hears
        // non-speech. Tags made of these are noise on a caption bar, not words.
        private static readonly string[] SoundTagWords =
        {
            "music", "applause", "laugh", "laughter", "laughs", "noise", "silence",
            "blank", "blank_audio", "inaudible", "cough", "coughs", "clap", "clapping",
            "cheer", "cheering", "static", "beep", "click", "typing", "keyboard",
            "wind", "breath", "breathing", "sigh", "sighs", "hum", "humming",
            "singing", "instrumental", "foreign", "speaking", "speaks", "sound",
            "sounds", "audio", "crowd", "footsteps", "door", "engine", "birds",
            "chirping", "barking", "phone", "ringing", "sirens", "explosion", "gunshot"
        };

        // Phrases Whisper famously invents out of near-silence (YouTube-outro style).
        // Dropped ONLY when the audio really was very quiet, so genuinely spoken
        // versions of these still caption fine at normal volume.
        private static readonly string[] QuietHallucinations =
        {
            "thank you", "thank you.", "thanks for watching", "thanks for watching.",
            "thanks for watching!", "thank you for watching", "thank you for watching.",
            "thank you for watching!", "please subscribe", "subscribe",
            "you", "you.", "bye", "bye.", "thank you very much.", "thank you so much.",
            // More of Whisper's classic outro repertoire (still quiet-audio +
            // exact-whole-emission matches only, so genuinely spoken versions at
            // normal volume caption fine).
            "see you next time", "see you next time.", "see you in the next video",
            "see you in the next video.", "don't forget to subscribe",
            "don't forget to subscribe.", "like and subscribe",
            "thanks for listening", "thanks for listening."
        };

        // Subtitle-credit lines Whisper memorised from its training data and emits
        // on quiet/musical audio in MANY languages ("Subtitles by the Amara.org
        // community", "ご視聴ありがとうございました", …). Nobody ever SAYS these on a
        // soundtrack — they're safe to drop at any volume, matched anywhere in the
        // text. Kept to distinctive signatures so real speech can't collide.
        private static readonly string[] SubtitleCreditSignatures =
        {
            "amara.org", "opensubtitles", "untertitelung des zdf",
            "ご視聴ありがとうございました", "字幕by", "字幕志愿者",
            "subtítulos realizados por", "sous-titres réalisés",
            "sottotitoli creati dalla", "legendas pela comunidade",
            // Further memorised credit lines the community has catalogued — each one
            // a distinctive full signature no one ever SAYS on a soundtrack.
            "untertitel im auftrag des zdf", "sous-titrage société radio-canada",
            "sottotitoli a cura di qtss", "subtítulos por la comunidad",
            "legendas pela equipe", "untertitel von stephanie geiges"
        };

        /// <summary>True when a tag's words are a short sound descriptor ("Music", "outro music", "clapping").</summary>
        /// <summary>A bracketed run short enough to be one of Whisper's sound notes (see CleanWhisperArtifacts).</summary>
        private static bool ShortBracketRun(string run)
        {
            if (string.IsNullOrEmpty(run) || run.Length < 3) { return false; }
            string inner = run.Substring(1, run.Length - 2);
            int words = inner.Split(new[] { ' ', '_' }, StringSplitOptions.RemoveEmptyEntries).Length;
            if (words == 0) { return true; }
            if (run[0] == '[') { return words <= 6; }
            foreach (char c in inner) { if (char.IsDigit(c)) { return false; } }
            return words <= 4;
        }

        private static bool IsSoundTag(string inner)
        {
            string[] words = inner.Trim().ToLowerInvariant().Split(new[] { ' ', '_', '-' },
                StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0 || words.Length > 4)
            {
                return false;                              // long content: real words, keep
            }
            foreach (string w in words)
            {
                foreach (string tag in SoundTagWords)
                {
                    if (w == tag) { return true; }
                }
            }
            return false;
        }

        /// <summary>
        /// Strips Whisper's non-speech tags anywhere in the text ("[Music]",
        /// "(applause)", "*clap*", "♪♪") and suppresses whole-chunk hallucinated outro phrases
        /// when the audio was near-silent. Returns "" when nothing real remains.
        /// </summary>
        private static string CleanWhisperArtifacts(string text, double chunkRms)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";

            // Remove [tag] / (tag) runs whose content is a short sound descriptor. Since round 30 the decoder no longer
            // bans the tokens that open them (SuppressTagsInDecoder: it cost ~450 ms a decode), so any short bracketed run
            // goes: Whisper writes square brackets only round sounds ("[indistinct chatter]", "[BLANK_AUDIO]"), and round
            // brackets round sounds and stage directions ("(gasps)", "(speaking in foreign language)") — never round words
            // somebody said. Up to six words in square brackets; up to four in round ones, and none with a digit in it
            // ("(2020)" may be a year read out).
            text = System.Text.RegularExpressions.Regex.Replace(text,
                @"[\[\(]([^\]\)]{1,40})[\]\)]",
                m => IsSoundTag(m.Groups[1].Value) || ShortBracketRun(m.Value) ? "" : m.Value);
            // Sound effects between asterisks — how the English-only models write them ("*outro
            // music*", "*clap*", "*boom*", "*DUN DUN DUN DUN*"), which went straight onto the bar —
            // and asterisks left on their own ("* * * *"). Whisper never wraps spoken words in
            // asterisks, so any short run of them is a sound, whatever it names. Seen on
            // scratchpad/syncprobe's noise.wav; so was a bare "Inaudible".
            text = System.Text.RegularExpressions.Regex.Replace(text,
                @"\*([^*]{1,40})\*",
                m => m.Groups[1].Value.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Length <= 5 ? "" : m.Value);
            text = System.Text.RegularExpressions.Regex.Replace(text, @"(^|\s)\*+(?=\s|$)", "$1");
            text = System.Text.RegularExpressions.Regex.Replace(text, @"(^|\s)inaudible[.!,]?(?=\s|$)", "$1",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            // Musical-note-only output means "I heard music", not words.
            string bare = text.Replace("♪", "").Replace("♫", "").Trim();
            if (bare.Length == 0) return "";
            // Nothing but punctuation left (a lone "." or "!") is not a caption either.
            bool anyWord = false;
            foreach (char c in bare) { if (char.IsLetterOrDigit(c)) { anyWord = true; break; } }
            if (!anyWord) return "";
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\s{2,}", " ").Trim();

            // Memorised subtitle-credit lines: never real speech, any volume.
            string lowered = text.ToLowerInvariant();
            foreach (string sig in SubtitleCreditSignatures)
            {
                if (lowered.Contains(sig)) { return ""; }
            }

            // Quiet-audio hallucinations: exact, whole-emission matches only.
            if (chunkRms < 0.004)
            {
                string norm = text.Trim().ToLowerInvariant();
                foreach (string h in QuietHallucinations)
                {
                    if (norm == h) { return ""; }
                }
            }
            return text;
        }

        /// <summary>
        /// Removes a leading run of words in <paramref name="next"/> that simply
        /// repeats the trailing words of <paramref name="prev"/> (an artefact of the
        /// overlapping transcription windows). Compares up to the last/first 8 words,
        /// and only as many as <paramref name="carrySoundMs"/> of re-heard sound could hold.
        /// </summary>
        private static string StripDuplicateOverlap(string prev, string next, int carrySoundMs = int.MaxValue)
        {
            if (string.IsNullOrWhiteSpace(prev) || string.IsNullOrWhiteSpace(next))
            {
                return next;
            }

            string[] prevWords = prev.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string[] nextWords = next.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            int maxK = Math.Min(8, Math.Min(prevWords.Length, nextWords.Length));
            int bestK = 0;
            for (int k = maxK; k >= 1; k--)
            {
                if (!FitsInCarry(nextWords, k, carrySoundMs)) { continue; }
                bool match = true;
                for (int i = 0; i < k; i++)
                {
                    string a = Normalize(prevWords[prevWords.Length - k + i]);
                    string b = Normalize(nextWords[i]);
                    // A count re-heard is often written the other way: "1. 2." then "One, two, three". One number
                    // alone is JoinSeam's to join, keeping the new hearing ("at nine." then "9, and then…").
                    if (a != b && !(SeamRepairs && k >= 2 && SameNumber(a, b))) { match = false; break; }
                }
                if (match) { bestK = k; break; }
            }

            if (bestK > 0)
            {
                return string.Join(" ", nextWords, bestK, nextWords.Length - bestK).Trim();
            }

            // Fuzzy pass: the two passes often SEGMENT the boundary differently
            // ("keep alive" re-heard as "keep a live"), which the word-by-word
            // compare above can never see. Compare LETTERS instead: the tail of
            // prev vs the head of next, joined and stripped of spaces/punctuation.
            int maxJ = Math.Min(8, nextWords.Length);
            int maxT = Math.Min(8, prevWords.Length);
            for (int j = maxJ; j >= 1; j--)
            {
                if (!FitsInCarry(nextWords, j, carrySoundMs)) { continue; }
                string head = LettersOf(nextWords, 0, j);
                if (head.Length < 4) { continue; }         // too little signal to trust
                for (int t = maxT; t >= 1; t--)
                {
                    string tail = LettersOf(prevWords, prevWords.Length - t, t);
                    if (tail == head)
                    {
                        return string.Join(" ", nextWords, j, nextWords.Length - j).Trim();
                    }
                }
            }
            return next;
        }

        /// <summary>
        /// Laughter Whisper wrote as fives. Thai writes "hahaha" as "555" (5 is "ha"), and Whisper learned it: a long
        /// "Hahahahahaha" read aloud came back "5, 5, 5, 5, 5, 5, 5" from base.en (scratchpad/caprecall's laugh clips),
        /// and the user's bar read "Hahaha 5, 5, 5 Fiver" over a translator reading "hahahaha". A run of two or more
        /// bare 5s (or one "555") becomes laughter again when there is laughter beside it — in this caption, or ending
        /// the one before — and is left alone otherwise ("5, 5, 5" with no laugh near it is someone counting). The
        /// "Fiver" or "five" straight after such a run is the same laugh's last "ha". English only: in Thai, 555 IS how
        /// a laugh is written. Joins an adjacent laugh rather than standing beside it ("Hahaha hahaha"), eight "ha" at most.
        ///
        /// First, three or more single "ha"s in a row become one laugh word ("Ha, ha, ha, ha, ha, ha." → "Hahahahahaha.").
        /// The repeat rules that run next cannot tell a laugh from a loop: CollapseRepeats left "ha." of six of them and
        /// a padded chunk's CollapseStutter "Ha." of "Ha ha ha." (caprecall's laugh clips).
        /// </summary>
        internal static string NormalizeLaughter(string prevShown, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) { return text; }
            string[] w = JoinHaRuns(text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries), out bool joined);
            if (text.IndexOf('5') < 0) { return joined ? string.Join(" ", w) : text; }
            if (!HasLaugh(w, 0, w.Length))
            {
                string[] p = (prevShown ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (!HasLaugh(p, Math.Max(0, p.Length - 2), p.Length)) { return joined ? string.Join(" ", w) : text; }   // how the last caption ENDED
            }

            var result = new List<string>(w.Length);
            bool changed = false;
            int i = 0;
            while (i < w.Length)
            {
                int j = i, fives = 0;
                while (j < w.Length && FivesIn(w[j]) > 0) { fives += FivesIn(w[j]); j++; }
                if (fives > 0 && j < w.Length && LaughLetters(w[j], out string heard) && (heard == "five" || heard == "fiver" || heard == "fives"))
                {
                    fives++;
                    j++;
                }
                if (fives < 2)
                {
                    result.Add(w[i]);
                    i++;
                    continue;
                }
                // The run's closing punctuation stays ("5, 5, 5." ends a sentence).
                string last = w[j - 1];
                int cut = last.Length;
                while (cut > 0 && !char.IsLetterOrDigit(last[cut - 1])) { cut--; }
                string tail = last.Substring(cut);
                string before = result.Count > 0 ? result[result.Count - 1] : null;
                if (before != null && IsLaughWord(before) && char.IsLetter(before[before.Length - 1]))
                {
                    LaughLetters(before, out string had);
                    int haves = had.Length - had.Replace("h", string.Empty).Length;
                    result[result.Count - 1] = before + Ha(Math.Max(0, Math.Min(fives, 8 - haves))) + tail;   // one laugh, not two side by side
                }
                else
                {
                    string ha = Ha(Math.Min(8, fives));
                    result.Add((result.Count == 0 ? "Ha" + ha.Substring(2) : ha) + tail);
                }
                changed = true;
                i = j;
            }
            return changed || joined ? string.Join(" ", result) : text;
        }

        private static string Ha(int count) => string.Concat(System.Linq.Enumerable.Repeat("ha", count));

        /// <summary>Three or more single "ha" / "he" / "hah" side by side as one word — "Ha, ha, ha." → "Hahaha.",
        /// "he he he" → "hehehe" — keeping the run's closing punctuation; eight at most.</summary>
        private static string[] JoinHaRuns(string[] w, out bool joined)
        {
            joined = false;
            var result = new List<string>(w.Length);
            int i = 0;
            while (i < w.Length)
            {
                int j = i;
                while (j < w.Length && OneHa(w[j])) { j++; }
                if (j - i < 3)
                {
                    result.Add(w[i]);
                    i++;
                    continue;
                }
                var laugh = new System.Text.StringBuilder();
                for (int k = i; k < j && k - i < 8; k++)
                {
                    LaughLetters(w[k], out string l);
                    laugh.Append(l.StartsWith("he", StringComparison.Ordinal) ? "he" : "ha");
                }
                if (char.IsUpper(w[i][0])) { laugh[0] = char.ToUpperInvariant(laugh[0]); }
                string last = w[j - 1];
                int cut = last.Length;
                while (cut > 0 && !char.IsLetterOrDigit(last[cut - 1])) { cut--; }
                result.Add(laugh + last.Substring(cut));
                joined = true;
                i = j;
            }
            return joined ? result.ToArray() : w;
        }

        /// <summary>The fives in a word Whisper wrote for a laugh it took for "555": 1 for "5", "5," or "5.", the count
        /// for "555" and longer, 0 for anything else — "55" too, an age or a price more often than a laugh.</summary>
        private static int FivesIn(string word)
        {
            string t = word.Trim(',', '.', '!', '?', ';', ':');
            if (t == "5") { return 1; }
            if (t.Length < 3) { return 0; }
            foreach (char c in t) { if (c != '5') { return 0; } }
            return t.Length;
        }

        /// <summary>A laugh written out in one word: "Hahaha", "ahaha", "A-ha-ha-ha", "hehe" — two syllables at least,
        /// so "he" and "ha" alone are not (one is a pronoun); see <see cref="HasLaugh"/> for "ha ha".</summary>
        private static bool IsLaughWord(string word) => LaughLetters(word, out string l)
            && System.Text.RegularExpressions.Regex.IsMatch(l, "^a?(h[ae]+){2,}h?$");

        /// <summary>A laugh among <paramref name="w"/>[from..to): one laugh word, or two single "ha"s side by side.</summary>
        private static bool HasLaugh(string[] w, int from, int to)
        {
            for (int k = from; k < to; k++)
            {
                if (IsLaughWord(w[k])) { return true; }
                if (k + 1 < to && OneHa(w[k]) && OneHa(w[k + 1])) { return true; }
            }
            return false;
        }

        private static bool OneHa(string word) => LaughLetters(word, out string l) && (l == "ha" || l == "he" || l == "hah");

        /// <summary>The word's letters, lowered — false when it carries anything but letters and a laugh's punctuation.</summary>
        private static bool LaughLetters(string word, out string letters)
        {
            var sb = new System.Text.StringBuilder(word.Length);
            foreach (char c in word)
            {
                if (char.IsLetter(c)) { sb.Append(char.ToLowerInvariant(c)); }
                else if (c != '-' && c != ',' && c != '.' && c != '!' && c != '?') { letters = null; return false; }
            }
            letters = sb.ToString();
            return letters.Length >= 2;
        }

        /// <summary>
        /// One copy of a word Whisper wrote twice or more with nothing between the copies, no comma or stop
        /// ("Thank Thank you" → "Thank you", "Testing testing testing testing" → "Testing"). For a padded chunk
        /// only (see MinDecodeSamples): one short phrase into silence, where Whisper repeats a word it heard once.
        /// A word the speaker doubled is written with its comma ("Yes, yes.", "Testing, testing") and stays.
        /// </summary>
        private static string CollapseStutter(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) { return text; }
            var words = new List<string>(text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
            bool changed = false;
            int i = 0;
            while (i + 1 < words.Count)
            {
                string w = words[i];
                string norm = Normalize(w);
                if (norm.Length > 0 && char.IsLetterOrDigit(w[w.Length - 1]) && Normalize(words[i + 1]) == norm)
                {
                    // The first copy's opening (its capital) with the later copy's ending (its punctuation).
                    string later = words[i + 1];
                    int end = later.Length;
                    while (end > 0 && !char.IsLetterOrDigit(later[end - 1])) { end--; }
                    words[i] = w + later.Substring(end);
                    words.RemoveAt(i + 1);
                    changed = true;
                    continue;
                }
                i++;
            }
            return changed ? string.Join(" ", words) : text;
        }

        /// <summary>
        /// Collapses an immediately-repeated phrase down to one copy — a classic
        /// Whisper decode/seam stutter. 3-6 word repeats always collapse ("and the
        /// bird flies and the bird flies"); 2-word repeats collapse ONLY when the
        /// first copy ends a sentence ("…the new build. new build", seen live) or the
        /// pair comes round three times running (a loop: "1 2 1 2 1 2 …"), so
        /// natural doubled speech like "I know, I know" is never touched. Repeats
        /// collapse fully (a triple becomes one); clean text passes unchanged.
        /// </summary>
        private static string CollapseRepeats(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return text;
            var words = new List<string>(text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
            if (words.Count < 6) return text;

            bool changed = false;

            // SINGLE-word decode loops first: the same word ≥3 times in a row is a
            // decoder stutter, not speech (seen live: "blue-hipped" × 5 from clean
            // TTS audio — hyphenated tokens dodge every other dedupe). Natural
            // doubles ("I know, I know" → 2 copies) are untouched; runs of 3+
            // collapse to one copy. Normalized compare, so punctuation variants of
            // the same word still count as the run.
            {
                int r = 0;
                while (r < words.Count)
                {
                    int runEnd = r + 1;
                    string baseWord = Normalize(words[r]);
                    while (runEnd < words.Count && baseWord.Length > 0 &&
                           Normalize(words[runEnd]) == baseWord)
                    {
                        runEnd++;
                    }
                    int runLen = runEnd - r;
                    if (runLen >= 3)
                    {
                        // Keep the LAST copy — it carries the run's closing
                        // punctuation ("dog. dog. dog," keeps the final form).
                        words.RemoveRange(r, runLen - 1);
                        changed = true;
                    }
                    r++;
                }
            }

            int i = 0;
            // Where a pair of words comes round a THIRD time in a row: like one word three times above, that
            // is the decoder going in circles ("1 2 1 2 1 2 …" to the token cap on a counted test, caprecall),
            // not "I know, I know". Noted before any collapse here, so the longer copies collapsing first
            // can't leave two behind that look like speech.
            int pairLoopAt = -1;
            while (i < words.Count)
            {
                bool hit = false;
                if (pairLoopAt != i && i + 6 <= words.Count
                    && Normalize(words[i]) == Normalize(words[i + 2]) && Normalize(words[i + 1]) == Normalize(words[i + 3])
                    && Normalize(words[i]) == Normalize(words[i + 4]) && Normalize(words[i + 1]) == Normalize(words[i + 5]))
                {
                    pairLoopAt = i;
                }
                // Up to 8-gram loops: decoder repetition loops on noisy audio can
                // cycle phrases longer than the old 6-word cap caught.
                for (int g = 8; g >= 2; g--)
                {
                    if (i + 2 * g > words.Count) { continue; }
                    // Two-word repeats are only collapsed when the first copy ends a
                    // SENTENCE ("…the new build. new build" — a seam stutter, seen
                    // live), or in a loop (above). Natural doubled speech ("I know,
                    // I know") uses a comma or no punctuation and is left alone.
                    if (g == 2 && pairLoopAt != i)
                    {
                        string w1 = words[i + 1];
                        char last = w1.Length > 0 ? w1[w1.Length - 1] : ' ';
                        if (last != '.' && last != '!' && last != '?')
                        {
                            continue;
                        }
                    }
                    bool same = true;
                    for (int k = 0; k < g; k++)
                    {
                        if (Normalize(words[i + k]) != Normalize(words[i + g + k]))
                        {
                            same = false;
                            break;
                        }
                    }
                    if (same)
                    {
                        words.RemoveRange(i + g, g);   // drop the second copy; stay
                        hit = true;                    // put to catch triple repeats
                        changed = true;
                        break;
                    }
                }
                if (!hit) { i++; }
            }
            return changed ? string.Join(" ", words) : text;
        }

        /// <summary>
        /// Joins a new chunk's text onto the previous caption. Returns what to show, and in
        /// <paramref name="retractWords"/> how many of the previous caption's last words it replaces.
        ///
        /// Chunks overlap by up to a second, so each opens by re-hearing the words the previous
        /// caption ended on. Heard IDENTICALLY, StripDuplicateOverlap drops them. Heard a little
        /// differently, nothing matched and both hearings went on screen: 9 of 33 captions in
        /// scratchpad/syncprobe opened that way ("…at the harbour gate. the Harbor Gate at 9",
        /// "Thank you all for help. all for helping with…"). Two edges explain nearly all of it —
        /// the previous chunk's LAST word is often cut short ("help", "note", "warmth"), and the
        /// new chunk's FIRST word often loses its front ("Graphs", "Other"). So on a near match
        /// the previous caption's hearing is kept for the overlap, except its last word, which the
        /// new chunk heard whole.
        ///
        /// Only for a chunk that really re-heard the previous one's audio
        /// (<paramref name="overlapped"/>); otherwise a similar opening is new speech. The rules are
        /// deliberately narrow — an exact word must anchor the match, a middle word may differ by
        /// one or two letters at most, and only the edge words get more room — so a sentence that
        /// merely resembles the last one ("the red car" … "the blue car") is left alone.
        /// scratchpad/seamtest holds both kinds of case.
        ///
        /// Every rule also needs the words it takes as re-heard to fit in <paramref name="carrySoundMs"/>, the
        /// sound in the audio the chunk re-heard (int.MaxValue: not measured). Across a pause the carry is
        /// quiet, and the same words again are the speaker saying them again.
        ///
        /// And the new hearing of the previous caption's last word wins only when that word may have been CUT:
        /// when the previous window ended mid-speech. One that ended in a pause (<paramref name="prevEndQuietMs"/>
        /// of quiet, at least <see cref="WholeWordQuietMs"/>) heard its last word whole, and a different hearing of it
        /// is not a repair — a spelling game said "Please spell sagacious.", the caption showed it, and the next
        /// window's re-hearing ("Please spell sigation.") replaced it on screen. -1: not measured (as before).
        /// </summary>
        private static string JoinSeam(string prev, string next, bool overlapped, int carrySoundMs, out int retractWords,
                                       int prevEndQuietMs = -1)
        {
            bool prevWhole = prevEndQuietMs >= WholeWordQuietMs;
            retractWords = 0;
            string exact = StripDuplicateOverlap(prev, next, carrySoundMs);
            if (!string.Equals(exact, next, StringComparison.Ordinal) || !overlapped
                || string.IsNullOrWhiteSpace(prev) || string.IsNullOrWhiteSpace(next))
            {
                return exact;
            }

            string[] p = prev.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string[] n = next.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            int maxK = Math.Min(6, Math.Min(p.Length, n.Length));
            for (int k = maxK; k >= 2; k--)
            {
                if (!FitsInCarry(n, k, carrySoundMs)) { continue; }
                int same = 0, letters = 0, misheard = 0, exactLetters = 0;
                bool ok = true, shortFront = false, firstFree = false;
                for (int i = 0; i < k; i++)
                {
                    string a = LettersOf(p, p.Length - k + i, 1);
                    string b = LettersOf(n, i, 1);
                    if (a.Length == 0 || b.Length == 0) { ok = false; break; }
                    letters += Math.Max(a.Length, b.Length);
                    if (a == b) { same++; exactLetters += a.Length; continue; }
                    bool last = i == k - 1;
                    int longer = Math.Max(a.Length, b.Length);
                    int allowed = last ? (longer >= 4 ? 2 : 0) : (longer >= 7 ? 2 : longer >= 4 ? 1 : 0);
                    if (allowed > 0 && EditDistance(a, b, allowed) <= allowed) { continue; }
                    // The previous chunk's last word, cut off at its edge: "note" / "notebook",
                    // or misheard longer from its opening letters: "warmth" / "warm".
                    if (last && (StartsWithWord(b, a) || StartsWithWord(a, b))) { continue; }
                    // ...or a number it cut short: "forty" written "40" before "two" arrived ("42").
                    if (SeamRepairs && last && a[0] == b[0] && AllDigits(a) && AllDigits(b)) { continue; }
                    // ...or heard as something else entirely, behind two or more exact words that
                    // are real evidence (8+ letters — "jacket, some", not "then the"): the window's
                    // edge cut into it ("…a warm jacket, some form" / "jacket, some water").
                    if (SeamRepairs && last && same == i && !firstFree && k >= 3 && exactLetters >= 8) { continue; }
                    // The new chunk's first word, missing its front: "photographs" / "Graphs".
                    if (i == 0 && b.Length >= 3 && a.EndsWith(b, StringComparison.Ordinal)) { continue; }
                    // ...or a number's: "forty-two" written "42", then only its "two" re-heard.
                    if (SeamRepairs && i == 0 && AllDigits(a) && NumberWordEndsNumeral(b, a)) { continue; }
                    // ...or heard as something else entirely, when every word after it is exact
                    // ("We counted 42." / "They counted 42 boats").
                    if (SeamRepairs && i == 0 && k >= 3) { firstFree = true; continue; }
                    // ...cut down to two letters ("setup" / "up") — needs every other word exact.
                    if (i == 0 && b.Length == 2 && a.Length > 2 && a.EndsWith(b, StringComparison.Ordinal))
                    {
                        shortFront = true;
                        continue;
                    }
                    // ONE word misheard outright ("weather" / "Other", "Harbor" / "Harvard",
                    // "or" / "early") — only in a match of four or more words, three of them exact.
                    if (k >= 4 && misheard == 0) { misheard++; continue; }
                    ok = false;
                    break;
                }
                if (!ok || same == 0 || letters < 8) { continue; }
                if (shortFront && same < k - 1) { continue; }
                // Every word after the free one exact, and enough of them to be evidence.
                if (firstFree && (same < k - 1 || exactLetters < 8)) { continue; }
                if (misheard > 0 && same < Math.Max(3, k - 2)) { continue; }

                bool lastSame = LettersOf(p, p.Length - 1, 1) == LettersOf(n, k - 1, 1);
                // Heard whole before a pause: the caption keeps its word, and this chunk's hearing of it goes.
                if (lastSame || prevWhole)
                {
                    return string.Join(" ", n, k, n.Length - k).Trim();
                }
                retractWords = 1;
                return string.Join(" ", n, k - 1, n.Length - (k - 1)).Trim();
            }

            // The previous chunk heard its last word in PIECES ("…for the map X or", then "for the map
            // exercise."): the new chunk's opening matches the words just before the caption's end,
            // not at it. Three or more words, all exact; the pieces (one or two words) come off. Never after a
            // pause: a window that ended on quiet did not cut its last word into pieces.
            if (SeamRepairs && !prevWhole)
            {
                for (int j = 1; j <= 2; j++)
                {
                    int maxK2 = Math.Min(6, Math.Min(p.Length - j, n.Length - 1));
                    for (int k = maxK2; k >= 3; k--)
                    {
                        // The re-hearing is the k words and the word the pieces were: all of them were in the carry.
                        if (!FitsInCarry(n, k + 1, carrySoundMs)) { continue; }
                        bool all = true;
                        for (int i = 0; i < k; i++)
                        {
                            string a = LettersOf(p, p.Length - j - k + i, 1);
                            if (a.Length == 0 || a != LettersOf(n, i, 1)) { all = false; break; }
                        }
                        if (all)
                        {
                            retractWords = j;
                            return string.Join(" ", n, k, n.Length - k).Trim();
                        }
                    }
                }
            }

            // The re-hearing lined up word by word (round 27): garbled at its front, a word added or dropped, the
            // caption's last word heard differently — what real fast speech did at most seams (see AlignedSeam).
            if (SeamRepairs && AlignedSeam(p, n, carrySoundMs, prevWhole, out int alignedDrop, out int alignedRetract))
            {
                retractWords = alignedRetract;
                return string.Join(" ", n, alignedDrop, n.Length - alignedDrop).Trim();
            }

            // A single word of overlap, spelled differently: the new chunk re-heard only the previous
            // caption's last word ("…boats in the harbour." then "harbor, which is…"), and nothing
            // above looks at one word. Long words, one letter apart, only — the new hearing stays.
            string prevLast = LettersOf(p, p.Length - 1, 1);
            string nextFirst = LettersOf(n, 0, 1);
            if (!FitsInCarry(n, 1, carrySoundMs)) { return next; }
            // The new chunk's first word is the END of the caption's last word: the carry began inside that word, so the
            // window heard only its tail as a word of its own ("…then Chatsumaki." + "Tsumaki shows up", round 29's names
            // clip). The k ≥ 2 rule above has this for a longer overlap ("photographs" / "Graphs"); alone it needs four
            // letters and half the word at least — "classroom" / "room" could be two words someone said.
            if (SeamRepairs && n.Length >= 2 && nextFirst.Length >= 4 && prevLast.Length > nextFirst.Length
                && nextFirst.Length * 2 >= prevLast.Length && prevLast.EndsWith(nextFirst, StringComparison.Ordinal))
            {
                return string.Join(" ", n, 1, n.Length - 1).Trim();
            }
            if (SeamRepairs && prevLast.Length >= 5 && nextFirst.Length >= 5 && prevLast != nextFirst
                && EditDistance(prevLast, nextFirst, 1) <= 1)
            {
                if (prevWhole) { return string.Join(" ", n, 1, n.Length - 1).Trim(); }   // heard whole: kept
                retractWords = 1;
                return next;
            }
            // ...or the same number, once in words and once in digits ("…at nine." then "9, and then…").
            if (SeamRepairs && SameNumber(prevLast, nextFirst))
            {
                if (prevWhole) { return string.Join(" ", n, 1, n.Length - 1).Trim(); }
                retractWords = 1;
                return next;
            }
            return next;
        }

        /// <summary>A window that ended on at least this much quiet heard its last word whole: speech has gaps of
        /// 50–150 ms between words, and a pause this long is the word over (JoinSeam).</summary>
        private const int WholeWordQuietMs = 250;

        /// <summary>
        /// The syllable pace AlignedSeam allows the re-heard words: stricter than FitsInCarry's 100 ms floor, because its
        /// matching is looser — a phrase said again straight after needs more sound in the carry than it had to pass.
        /// </summary>
        private const int AlignedMsPerSyllable = 120;

        /// <summary>
        /// The new chunk's opening lined up word by word with the caption's last 2–8 words (round 27, 2026-11-15). The
        /// user's OPM review — one fast talker, Large Turbo on the GPU, a 1.15 s carry — put both hearings on screen at
        /// most seams, every one a shape the rules above do not look for:
        ///  • garbled at its front, then the caption's own last words: "…kind of cool but" + "We're kind cool, but I guess"
        ///    (a word dropped as well), "…weird, and silly" + "and weird and silly. He just…";
        ///  • a word added: "…I was looking where he was," + "I was looking at where he was and…";
        ///  • the caption's last word heard differently behind exact ones: "…back to the right place." + "Bring them back
        ///    to the right path and…", "…waste of potential cruel," + "the potential crew, and then…".
        /// Up to three words of garble in front; then a word-level alignment (exact 0, one letter off 0.5, another word or
        /// a word added or dropped 1) ending on the caption's last word, which may be dropped but never followed by an
        /// extra word of the new text. Accepted only with real evidence — half the caption's words exact, 8+ exact letters,
        /// little else wrong — and only when every word taken as re-heard fits the MEASURED sound of the carry at
        /// <see cref="AlignedMsPerSyllable"/>. When the caption's last word was heard differently, the new hearing replaces
        /// it (<paramref name="retract"/> = 1) unless its window ended in a pause (<paramref name="prevWhole"/>).
        /// </summary>
        internal static bool AlignedSeam(string[] p, string[] n, int carrySoundMs, bool prevWhole, out int drop, out int retract)
        {
            drop = 0;
            retract = 0;
            if (carrySoundMs == int.MaxValue || carrySoundMs <= 0 || p == null || n == null || p.Length < 2 || n.Length < 2)
            {
                return false;
            }
            double bestScore = double.MinValue;
            bool found = false;
            for (int m = Math.Min(8, p.Length); m >= 2; m--)
            {
                var a = new string[m];
                bool okA = true;
                for (int i = 0; i < m; i++)
                {
                    a[i] = LettersOf(p, p.Length - m + i, 1);
                    if (a[i].Length == 0) { okA = false; }
                }
                if (!okA) { continue; }
                double maxCost = m <= 3 ? 1.0 : m <= 5 ? 1.5 : 2.0;
                for (int g = 0; g <= 3; g++)
                {
                    for (int len = Math.Max(1, m - 2); len <= m + 2 && g + len <= n.Length; len++)
                    {
                        int taken = g + len;
                        if (!FitsAtPace(n, taken, carrySoundMs, AlignedMsPerSyllable)) { break; }
                        var b = new string[len];
                        bool okB = true;
                        for (int i = 0; i < len; i++)
                        {
                            b[i] = LettersOf(n, g + i, 1);
                            if (b[i].Length == 0) { okB = false; }
                        }
                        if (!okB) { continue; }
                        if (!AlignWords(a, b, out double cost, out int exactWords, out int exactLetters, out int longestExact,
                                        out int lastOp))
                        {
                            continue;
                        }
                        if (cost > maxCost || exactLetters < 8 || exactWords * 2 < m) { continue; }
                        bool lastHeardOtherwise = lastOp == OpFuzzy || lastOp == OpSameFirst;
                        if (lastOp == OpOther || lastOp == OpInsert) { continue; }
                        // The caption's last word left out only because the pace cut the new words short, the new text
                        // going on with that very word: "Can you hear me?" + "Can you hear me now?" lined up as "can you
                        // hear", "me" dropped (round 29) — the whole phrase said again, too long for the carry to hold.
                        if (lastOp == OpDropped && g + len < n.Length && LettersOf(n, g + len, 1) == a[m - 1]) { continue; }
                        if (exactWords < 2 && !(m == 2 && longestExact >= 7 && lastHeardOtherwise)) { continue; }
                        // Three words or fewer are too little to stretch: no word added or dropped, and every word but the
                        // last exact. "…we should go." + "Should we go now?" lined up "should … go" around an added "we".
                        if (m <= 3)
                        {
                            if (len != m) { continue; }
                            bool headExact = true;
                            for (int i = 0; i < m - 1; i++) { if (a[i] != b[i]) { headExact = false; break; } }
                            if (!headExact) { continue; }
                        }
                        // The most exact letters wins; then the cheaper alignment; then the longer one; then the one that
                        // takes the new hearing of the caption's last word ("place" / "path") over leaving it out.
                        double score = exactLetters - 3 * cost + 0.01 * m + 0.001 * taken;
                        if (score <= bestScore) { continue; }
                        bestScore = score;
                        found = true;
                        if (lastHeardOtherwise && !prevWhole)
                        {
                            drop = taken - 1;     // the new hearing of the caption's last word stays…
                            retract = 1;          // …in place of the caption's
                        }
                        else
                        {
                            drop = taken;
                            retract = 0;
                        }
                    }
                }
            }
            return found && drop > 0;
        }

        private const int OpExact = 0, OpFuzzy = 1, OpSameFirst = 2, OpOther = 3, OpDropped = 4, OpInsert = 5;

        /// <summary>
        /// Word-level alignment of <paramref name="a"/> (the caption's last words) with <paramref name="b"/> (the new text's
        /// opening): exact 0, one letter off (4+ letters) 0.5, another word 1, a word of either side unmatched 1. Ties go
        /// to more exact letters. <paramref name="lastOp"/> is how the alignment ENDS: the caption's last word exact, one
        /// letter off, another word with its first letter (<see cref="OpSameFirst"/>) or not, dropped by the new hearing,
        /// or the new text going on past it (<see cref="OpInsert"/> — then the alignment does not end on that word).
        /// </summary>
        private static bool AlignWords(string[] a, string[] b, out double cost, out int exactWords, out int exactLetters,
                                       out int longestExact, out int lastOp)
        {
            int m = a.Length, k = b.Length;
            var c = new double[m + 1, k + 1];
            var ew = new int[m + 1, k + 1];
            var el = new int[m + 1, k + 1];
            var lx = new int[m + 1, k + 1];
            var op = new int[m + 1, k + 1];
            for (int i = 0; i <= m; i++)
            {
                for (int j = 0; j <= k; j++)
                {
                    if (i == 0 && j == 0) { op[i, j] = -1; continue; }
                    double best = double.MaxValue;
                    int bw = 0, bl = 0, bx = 0, bo = -1;
                    void Take(double cc, int w, int l, int x, int o)
                    {
                        if (cc < best - 1e-9 || (Math.Abs(cc - best) < 1e-9 && l > bl)) { best = cc; bw = w; bl = l; bx = x; bo = o; }
                    }
                    if (i > 0 && j > 0)
                    {
                        string x = a[i - 1], y = b[j - 1];
                        if (x == y)
                        {
                            Take(c[i - 1, j - 1], ew[i - 1, j - 1] + 1, el[i - 1, j - 1] + x.Length,
                                 Math.Max(lx[i - 1, j - 1], x.Length), OpExact);
                        }
                        else
                        {
                            bool near = Math.Min(x.Length, y.Length) >= 4 && EditDistance(x, y, 1) <= 1;
                            int o = near ? OpFuzzy : x[0] == y[0] ? OpSameFirst : OpOther;
                            Take(c[i - 1, j - 1] + (near ? 0.5 : 1.0), ew[i - 1, j - 1], el[i - 1, j - 1], lx[i - 1, j - 1], o);
                        }
                    }
                    if (i > 0) { Take(c[i - 1, j] + 1.0, ew[i - 1, j], el[i - 1, j], lx[i - 1, j], OpDropped); }
                    if (j > 0) { Take(c[i, j - 1] + 1.0, ew[i, j - 1], el[i, j - 1], lx[i, j - 1], OpInsert); }
                    c[i, j] = best; ew[i, j] = bw; el[i, j] = bl; lx[i, j] = bx; op[i, j] = bo;
                }
            }
            cost = c[m, k];
            exactWords = ew[m, k];
            exactLetters = el[m, k];
            longestExact = lx[m, k];
            lastOp = op[m, k];
            return m > 0 && k > 0;
        }

        /// <summary>Whether the first <paramref name="count"/> words could have been said in <paramref name="soundMs"/> at
        /// <paramref name="msPerSyllable"/> (FitsInCarry with its own pace).</summary>
        private static bool FitsAtPace(string[] words, int count, int soundMs, int msPerSyllable)
        {
            int syllables = 0;
            for (int i = 0; i < count && i < words.Length; i++) { syllables += Syllables(words[i]); }
            return syllables * msPerSyllable <= soundMs + CarrySlackMs;
        }

        /// <summary>True for one number written once in words and once in digits ("nine" / "9").</summary>
        private static bool SameNumber(string a, string b)
        {
            int wa = Array.IndexOf(NumberWords, a), wb = Array.IndexOf(NumberWords, b);
            return (wa >= 0 && AllDigits(b) && b == wa.ToString()) || (wb >= 0 && AllDigits(a) && a == wb.ToString());
        }

        private static bool AllDigits(string s)
        {
            if (string.IsNullOrEmpty(s)) { return false; }
            foreach (char c in s) { if (!char.IsDigit(c)) { return false; } }
            return true;
        }

        private static readonly string[] NumberWords =
        {
            "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten",
            "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen"
        };

        /// <summary>True when an English number word is how <paramref name="numeral"/> ENDS ("two" / "42", "twelve" / "112").</summary>
        private static bool NumberWordEndsNumeral(string word, string numeral)
        {
            int value = Array.IndexOf(NumberWords, word);
            return value >= 0 && numeral.Length > value.ToString().Length
                   && numeral.EndsWith(value.ToString(), StringComparison.Ordinal);
        }

        /// <summary>
        /// How long a step stays quiet from its start (<paramref name="fromEnd"/> false: the pause
        /// before its first word) or from its end (the pause after its last). Quiet is judged
        /// against the step's OWN speech level, so a pause under a video's background music still
        /// counts as the pause it is. Whole 20 ms frames; the full length if nothing is loud.
        /// </summary>
        internal static int QuietRunMs(float[] step, bool fromEnd)
        {
            const int frame = WhisperSampleRate / 50;
            if (step == null) { return 0; }
            int frames = step.Length / frame;
            if (frames < 2) { return 0; }
            var rms = new double[frames];
            for (int f = 0; f < frames; f++)
            {
                double sq = 0;
                int at = f * frame;
                for (int i = at; i < at + frame; i++) { sq += (double)step[i] * step[i]; }
                rms[f] = Math.Sqrt(sq / frame);
            }
            var sorted = (double[])rms.Clone();
            Array.Sort(sorted);
            double speech = sorted[Math.Min(frames - 1, (int)(frames * 0.85))];
            double quiet = Math.Max(0.0006, speech * 0.18);
            int run = 0;
            if (fromEnd)
            {
                for (int f = frames - 1; f >= 0 && rms[f] < quiet; f--) { run++; }
            }
            else
            {
                for (int f = 0; f < frames && rms[f] < quiet; f++) { run++; }
            }
            return run * 20;
        }

        /// <summary>
        /// How much of the first <paramref name="length"/> samples of <paramref name="chunk"/> (the carry it opens with)
        /// is sound, in whole 20 ms frames. Judged against the WHOLE chunk's speech level, since a carry that is all
        /// pause has no level of its own, and at 8 % of it rather than QuietRunMs' 18 %: this decides what the seam may
        /// strip, so a soft last word must still count as sound.
        /// </summary>
        internal static int SoundMs(float[] chunk, int length)
        {
            const int frame = WhisperSampleRate / 50;
            if (chunk == null || length <= 0) { return 0; }
            int frames = chunk.Length / frame;
            if (frames < 2) { return (int)(length * 1000L / WhisperSampleRate); }
            var rms = new double[frames];
            for (int f = 0; f < frames; f++)
            {
                double sq = 0;
                int at = f * frame;
                for (int i = at; i < at + frame; i++) { sq += (double)chunk[i] * chunk[i]; }
                rms[f] = Math.Sqrt(sq / frame);
            }
            var sorted = (double[])rms.Clone();
            Array.Sort(sorted);
            double speech = sorted[Math.Min(frames - 1, (int)(frames * 0.95))];
            double quiet = Math.Max(0.0006, speech * 0.08);
            int inCarry = Math.Min(frames, (length + frame - 1) / frame);
            int loud = 0;
            for (int f = 0; f < inCarry; f++)
            {
                if (rms[f] >= quiet) { loud++; }
            }
            return loud * 20;
        }

        // Three kinds of seam, by the pause in the audio. Measured on the syncprobe speech: seams
        // inside a phrase paused 0–80 ms, seams at its commas 260–460 ms, and seams between its
        // sentences about 2.4 s. Under the first figure a full stop there is the window's alone;
        // up to the second it is where a comma goes; past it, a sentence really ended.
        private const int SeamStopIsWindowsMs = 200;
        private const int SeamIsSentenceEndMs = 700;

        // English words that carry a sentence on rather than start one — lowered when a window
        // opened on them with a capital ("…on Friday. So check…"). Pronouns and articles are left
        // out on purpose: those start real sentences too often to second-guess.
        private static readonly HashSet<string> ContinuingWords = new HashSet<string>(StringComparer.Ordinal)
        {
            "so", "and", "but", "or", "nor", "then", "which", "that", "who", "whom", "whose", "where",
            "when", "while", "because", "if", "though", "although", "as", "to", "for", "with", "of",
            "in", "on", "at", "by", "from", "into", "onto", "about", "after", "before", "until", "since",
            "than", "like", "together", "tonight", "today", "yesterday", "tomorrow", "too", "also",
            "instead", "again"
        };

        // Words whose full stop belongs to them.
        private static readonly HashSet<string> Abbreviations = new HashSet<string>(StringComparer.Ordinal)
        {
            "mr.", "mrs.", "ms.", "dr.", "st.", "jr.", "sr.", "vs.", "etc.", "inc.", "ltd.", "co.", "no.",
            "a.m.", "p.m.", "e.g.", "i.e.", "u.s.", "u.k.", "approx.", "dept.", "fig.", "vol.", "mt.",
            "ft.", "lt.", "gen.", "col.", "sgt.", "prof."
        };

        /// <summary>
        /// Fixes the punctuation at the seam between the caption already shown
        /// (<paramref name="prevShown"/>) and the next window's <paramref name="text"/>, from how
        /// long the audio paused there (<paramref name="pauseMs"/>; -1 unknown, int.MaxValue for a
        /// caption after a long gap).
        ///
        /// Each window is decoded as though it were a whole recording, so Whisper closes every one
        /// with a full stop, and the next opens as if mid-thought. On the syncprobe speech every
        /// mid-sentence seam read like "…from the west. this morning." or "…on Friday. So check the
        /// board…", while a real sentence end once came out "…clearly. if the rain…".
        ///  • A stop, and the next window opening in lower case (or on an English word that carries
        ///    a sentence on): the stop is the window's, unless the pause says a sentence ended. The
        ///    last word is taken back (<paramref name="retract"/> = 1) and goes out again joined on —
        ///    with nothing between if the pause was a breath, with a comma if it was a comma's.
        ///  • A real sentence-end pause, and the next window opening in lower case: a new sentence,
        ///    so it gets its capital.
        /// A word JoinSeam is already re-hearing is left to it.
        /// </summary>
        internal static string FixSeamPunctuation(string prevShown, string text, int pauseMs, bool english, ref int retract)
        {
            if (string.IsNullOrWhiteSpace(text) || !SeamRepairs) { return text; }
            text = text.Trim();
            int space = text.IndexOf(' ');
            string first = space < 0 ? text : text.Substring(0, space);
            string rest = space < 0 ? string.Empty : text.Substring(space + 1);
            bool firstAllLower = first.Length > 0 && char.IsLower(first[0]);
            for (int i = 1; i < first.Length && firstAllLower; i++)
            {
                if (char.IsUpper(first[i])) { firstAllLower = false; }     // "iPhone" keeps its shape
            }

            string[] prev = (prevShown ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (prev.Length == 0 || pauseMs == int.MaxValue)
            {
                // Nothing on screen to join (or a long gap since): these words start something new.
                return firstAllLower ? char.ToUpperInvariant(first[0]) + text.Substring(1) : text;
            }
            if (retract != 0 || pauseMs < 0) { return text; }

            string last = prev[prev.Length - 1];
            char end = last[last.Length - 1];
            bool endsStop = end == '.' && !last.EndsWith("..", StringComparison.Ordinal);
            bool endsSentence = end == '.' || end == '!' || end == '?';

            // A window that trailed off ("…the quiz winners will be..." then "announced at…", or
            // "…the bridge is.." then "closed for…"): the dots are the window running out, not the
            // speaker, and nothing can be an abbreviation.
            if ((last.EndsWith("..", StringComparison.Ordinal) || end == '…') && firstAllLower
                && pauseMs < SeamIsSentenceEndMs)
            {
                string stem = last.TrimEnd('.', '…');
                if (stem.Length > 0)
                {
                    retract = 1;
                    return stem + (pauseMs < SeamStopIsWindowsMs ? string.Empty : ",") + " " + text;
                }
                return text;
            }

            if (endsStop && pauseMs < SeamIsSentenceEndMs)
            {
                string lastLower = last.ToLowerInvariant();
                int letters = 0;
                foreach (char c in last) { if (char.IsLetter(c)) { letters++; } }
                bool initial = letters == 1 && char.IsUpper(last[0]);                // "J." of "J. Smith"
                bool carriesOn = english && char.IsUpper(first[0])
                                 && ContinuingWords.Contains(first.TrimEnd('.', ',', '!', '?', ';', ':').ToLowerInvariant());
                if ((firstAllLower || carriesOn) && !Abbreviations.Contains(lastLower) && !initial && last.Length > 1)
                {
                    string joinedFirst = carriesOn ? char.ToLowerInvariant(first[0]) + first.Substring(1) : first;
                    string mark = pauseMs < SeamStopIsWindowsMs ? string.Empty : ",";
                    retract = 1;
                    return last.Substring(0, last.Length - 1) + mark + " " + joinedFirst
                           + (rest.Length > 0 ? " " + rest : string.Empty);
                }
                return text;
            }

            if (endsSentence && pauseMs >= SeamIsSentenceEndMs && firstAllLower)
            {
                return char.ToUpperInvariant(first[0]) + text.Substring(1);
            }
            return text;
        }

        /// <summary>
        /// The last twelve words of the caption as shown after <paramref name="text"/> joins it
        /// (minus any words it retracted) — what the next chunk's opening is compared against.
        /// </summary>
        private static string ShownTail(string tail, int retract, string text)
        {
            var words = new List<string>((tail ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
            if (retract > 0 && words.Count > retract) { words.RemoveRange(words.Count - retract, retract); }
            words.AddRange((text ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
            if (words.Count > 12) { words.RemoveRange(0, words.Count - 12); }
            return string.Join(" ", words);
        }

        /// <summary>
        /// Drops a run of five or more words at the END of a new caption that repeats words already
        /// shown (<paramref name="shownTail"/>) or said earlier in the same caption — the shape a
        /// decode loop takes when it wraps back to the start of a sentence and runs on to the token
        /// cap: "Remember that the bridge is" then "closed for repairs until the end of the bridge is
        /// closed for repairs" (scratchpad/syncprobe, twice in four runs). Back-to-back repeats are
        /// CollapseRepeats' job; this is the loop that restarts further back. Five words is well
        /// past what ordinary speech repeats within a few seconds.
        ///
        /// Except a caption that is nothing BUT words just shown, more of them than the carry's
        /// <paramref name="carrySoundMs"/> could hold: that is the speaker saying them again ("This is
        /// a test of the emergency alert system." twice lost five words of the second), where a loop
        /// runs on from new words.
        /// </summary>
        private static string TrimRepeatedTail(string shownTail, string text, int carrySoundMs = int.MaxValue)
        {
            if (string.IsNullOrWhiteSpace(text)) { return text; }
            string[] t = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (t.Length < 6) { return text; }
            string[] shown = (shownTail ?? string.Empty).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            // Everything in normalised letters, the shown tail first, then the new caption.
            var all = new List<string>(shown.Length + t.Length);
            foreach (string w in shown) { all.Add(LettersOf(new[] { w }, 0, 1)); }
            foreach (string w in t) { all.Add(LettersOf(new[] { w }, 0, 1)); }

            if (!FitsInCarry(t, t.Length, carrySoundMs))
            {
                for (int s = 0; s + t.Length <= shown.Length; s++)
                {
                    bool same = true;
                    for (int k = 0; k < t.Length; k++)
                    {
                        if (all[s + k].Length == 0 || all[s + k] != all[shown.Length + k]) { same = false; break; }
                    }
                    if (same) { return text; }
                }
            }

            for (int run = Math.Min(10, t.Length - 1); run >= 5; run--)
            {
                int runStart = all.Count - run;
                // An earlier copy must end before this run begins (no self-overlap).
                for (int s = 0; s + run <= runStart; s++)
                {
                    bool match = true;
                    for (int k = 0; k < run; k++)
                    {
                        if (all[s + k].Length == 0 || all[s + k] != all[runStart + k]) { match = false; break; }
                    }
                    if (match)
                    {
                        int keep = t.Length - run;
                        return keep <= 0 ? string.Empty : string.Join(" ", t, 0, keep);
                    }
                }
            }
            return text;
        }

        // The least sound a syllable leaves, and an allowance for the 20 ms frames it is measured in. Fast speech runs
        // about 7 syllables a second (140 ms each) and the measure misses its quietest consonants, so 100 ms stays under
        // any real speaker — while "Can you hear me?" said again, its start (240 ms) caught at the end of the carry, no
        // longer passes for the four syllables of a re-hearing (it did at 70; Whisper's segment times, 1.00–2.00 or
        // 0.00–30.00 s with this audio context, are no help in telling the two apart).
        private const int MsPerSyllableLeast = 100;
        private const int CarrySlackMs = 60;

        /// <summary>
        /// Whether the first <paramref name="count"/> of <paramref name="words"/> could have been said in
        /// <paramref name="soundMs"/> of sound (int.MaxValue: not measured, anything fits). Words that need longer
        /// were not in the carry the chunk re-heard: the speaker has just said them.
        /// </summary>
        private static bool FitsInCarry(string[] words, int count, int soundMs)
        {
            if (soundMs == int.MaxValue) { return true; }
            int syllables = 0;
            for (int i = 0; i < count && i < words.Length; i++) { syllables += Syllables(words[i]); }
            return syllables * MsPerSyllableLeast <= soundMs + CarrySlackMs;
        }

        /// <summary>
        /// A floor on the syllables a written word takes to say: its vowel groups in Latin letters (less an ending that
        /// is usually silent, see SilentEnding), one per digit, one per character of a script written by syllable (kana,
        /// Han, Hangul), a third of the letters of any other script — and at least one.
        /// </summary>
        private static int Syllables(string word)
        {
            int groups = 0, digits = 0, syllabic = 0, other = 0;
            bool inVowel = false;
            foreach (char raw in word)
            {
                char c = char.ToLowerInvariant(raw);
                bool vowel = "aeiouyàáâãäåèéêëìíîïòóôõöùúûüýÿæœ".IndexOf(c) >= 0;
                if (vowel && !inVowel) { groups++; }
                inVowel = vowel;
                if (char.IsDigit(c)) { digits++; }
                else if ((c >= '぀' && c <= 'ヿ') || (c >= '一' && c <= '鿿') || (c >= '가' && c <= '힯')) { syllabic++; }
                else if (char.IsLetter(c) && c > 'ɏ') { other++; }
            }
            if (groups >= 2 && SilentEnding(word)) { groups--; }
            return Math.Max(1, groups + digits + syllabic + other / 3);
        }

        /// <summary>
        /// A last vowel group that is usually not said: a final "e" after a consonant ("some", "are", "there", "home" —
        /// English, and French), and "-es"/"-ed" after most consonants ("makes", "named"; not "boxes", "places",
        /// "wanted"). Counted, it lifted the floor ABOVE the word, which is what a floor must never be: round 29's names
        /// clip re-heard "Some are worried about" in a carry with 720 ms of sound, 8 syllables by vowel groups (6 said),
        /// and the seam kept both copies on screen. Where the ending is said (Spanish "grande", English "people") the
        /// floor is only lower, as a floor may be.
        /// </summary>
        private static bool SilentEnding(string word)
        {
            int end = word.Length - 1;
            while (end >= 0 && !char.IsLetter(word[end])) { end--; }
            if (end < 2) { return false; }
            const string vowels = "aeiouy";
            char last = char.ToLowerInvariant(word[end]);
            if (last == 'e')
            {
                // Not after a vowel: "free", "agree", "blue" end in a sound.
                return char.IsLetter(word[end - 1]) && vowels.IndexOf(char.ToLowerInvariant(word[end - 1])) < 0;
            }
            if ((last == 's' || last == 'd') && end >= 3 && char.ToLowerInvariant(word[end - 1]) == 'e')
            {
                char before = char.ToLowerInvariant(word[end - 2]);
                if (!char.IsLetter(word[end - 2]) || vowels.IndexOf(before) >= 0) { return false; }
                // "-es" is said after a hiss ("boxes", "places", "judges", "wishes"), "-ed" after t or d ("wanted").
                return last == 's' ? "sxzcgh".IndexOf(before) < 0 : before != 't' && before != 'd';
            }
            return false;
        }

        /// <summary>True when <paramref name="longer"/> is <paramref name="start"/> carried on (3+ letters in common).</summary>
        private static bool StartsWithWord(string longer, string start)
        {
            return start.Length >= 3 && longer.Length > start.Length
                   && longer.StartsWith(start, StringComparison.Ordinal);
        }

        /// <summary>Levenshtein distance, giving up (returning limit + 1) once it must exceed <paramref name="limit"/>.</summary>
        private static int EditDistance(string a, string b, int limit)
        {
            if (Math.Abs(a.Length - b.Length) > limit) { return limit + 1; }
            var prevRow = new int[b.Length + 1];
            var row = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) { prevRow[j] = j; }
            for (int i = 1; i <= a.Length; i++)
            {
                row[0] = i;
                int best = row[0];
                for (int j = 1; j <= b.Length; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    row[j] = Math.Min(Math.Min(row[j - 1] + 1, prevRow[j] + 1), prevRow[j - 1] + cost);
                    if (row[j] < best) { best = row[j]; }
                }
                if (best > limit) { return limit + 1; }
                var swap = prevRow; prevRow = row; row = swap;
            }
            return prevRow[b.Length];
        }

        /// <summary>Lower-case letters/digits of a word range, all else stripped.</summary>
        private static string LettersOf(string[] words, int start, int count)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = start; i < start + count && i < words.Length; i++)
            {
                foreach (char c in words[i])
                {
                    if (char.IsLetterOrDigit(c)) { sb.Append(char.ToLowerInvariant(c)); }
                }
            }
            return sb.ToString();
        }

        private static string Normalize(string w)
        {
            return w.Trim().Trim('.', ',', '!', '?', ';', ':', '"', '\'').ToLowerInvariant();
        }

        /// <summary>
        /// Returns true when a chunk is essentially silence, using a simple RMS
        /// threshold, so we don't waste time transcribing (and mis-transcribing)
        /// quiet audio.
        /// </summary>
        /// <summary>
        /// True when a chunk holds nothing worth transcribing — judged by its LOUDEST
        /// moment, not its average.
        ///
        /// This used to take the mean RMS across the whole chunk, and that is the wrong
        /// question. A chunk is ~2.8 s; a short reply, the last word of a sentence, or a
        /// quiet speaker occupies a fraction of it and the rest is silence. Averaging
        /// pulls the figure down until it falls under the floor, and then the WHOLE
        /// chunk is discarded — speech included. That is the "captions skip sometimes"
        /// report: not random, but specifically short or quiet phrases surrounded by
        /// quiet, which is most of ordinary conversation.
        ///
        /// Measured across 25 synthetic chunks that all contained speech (system-audio
        /// floor 0.0004):
        ///
        ///     mean-RMS gate    discarded 6 of 25
        ///     peak-window gate discarded 0 of 25
        ///
        /// e.g. 0.25 s of speech at 0.0015 RMS averages to 0.00032 — under the floor,
        /// dropped — while its loudest 100 ms reads 0.00130 and is plainly audible.
        ///
        /// The floor now means "the loudest 100 ms must reach this", which is the
        /// question actually being asked. True silence is still rejected: a chunk of
        /// dither at ~0.00002 peaks at 0.000024, far below any floor.
        ///
        /// Also reports the loudest 100 ms level it measured.
        /// </summary>
        private static bool IsMostlySilent(float[] samples, double floor, out double peak)
        {
            peak = 0;
            if (samples == null || samples.Length == 0) return true;

            // Measured over 100 ms windows — shorter than a syllable, so a word cannot be
            // averaged away — and judged by the SECOND loudest, not the loudest.
            //
            // The plain maximum was wrong in the other direction: two samples of a click
            // give a 100 ms window an RMS of 0.03, so one notification ping or a pop in
            // the stream passed a chunk of otherwise-silence and bought a wasted decode
            // and a likely hallucinated caption. Speech fills many consecutive windows;
            // an impulse fills exactly one. Requiring two means the energy has to last
            // at least ~200 ms, which every real utterance does and no click does.
            int win = WhisperSampleRate / 10;
            if (samples.Length <= win * 2)
            {
                double sq = 0;
                for (int i = 0; i < samples.Length; i++) { sq += (double)samples[i] * samples[i]; }
                peak = Math.Sqrt(sq / Math.Max(1, samples.Length));
                return peak < floor;
            }

            double best = 0, second = 0;
            for (int start = 0; start + win <= samples.Length; start += win)
            {
                double sum = 0;
                for (int i = start; i < start + win; i++) { sum += (double)samples[i] * samples[i]; }
                double rms = Math.Sqrt(sum / win);
                if (rms > best) { second = best; best = rms; }
                else if (rms > second) { second = rms; }
            }
            peak = second;
            return second < floor;
        }

        // ── Sample conversion helpers (capture thread only) ──────────────────

        /// <summary>
        /// Converts a captured byte buffer to float samples into <see cref="_convScratch"/>
        /// (grow-only — no per-callback allocation). Returns the sample count, or 0
        /// for an unsupported format.
        /// </summary>
        private int ConvertToFloat(byte[] buffer, int bytes, WaveFormat fmt, out int channels)
        {
            channels = fmt.Channels < 1 ? 1 : fmt.Channels;

            // IEEE float (most common for loopback).
            if (fmt.Encoding == WaveFormatEncoding.IeeeFloat && fmt.BitsPerSample == 32)
            {
                int n = bytes / 4;
                if (_convScratch.Length < n) { _convScratch = new float[n]; }
                Buffer.BlockCopy(buffer, 0, _convScratch, 0, n * 4);
                return n;
            }

            // 16-bit PCM.
            if (fmt.Encoding == WaveFormatEncoding.Pcm && fmt.BitsPerSample == 16)
            {
                int n = bytes / 2;
                if (_convScratch.Length < n) { _convScratch = new float[n]; }
                for (int i = 0; i < n; i++)
                {
                    short s = (short)(buffer[i * 2] | (buffer[i * 2 + 1] << 8));
                    _convScratch[i] = s / 32768f;
                }
                return n;
            }

            // 24-bit PCM (packed 3-byte) — some external interfaces and older
            // drivers present this; it used to fall through to "unsupported" and
            // the capture sat silently dead. Sign-extend via a <<8 then >>8 shift.
            if (fmt.Encoding == WaveFormatEncoding.Pcm && fmt.BitsPerSample == 24)
            {
                int n = bytes / 3;
                if (_convScratch.Length < n) { _convScratch = new float[n]; }
                for (int i = 0; i < n; i++)
                {
                    int o = i * 3;
                    int s = (buffer[o] << 8 | buffer[o + 1] << 16 | buffer[o + 2] << 24) >> 8;
                    _convScratch[i] = s / 8388608f;
                }
                return n;
            }

            // 32-bit PCM.
            if (fmt.Encoding == WaveFormatEncoding.Pcm && fmt.BitsPerSample == 32)
            {
                int n = bytes / 4;
                if (_convScratch.Length < n) { _convScratch = new float[n]; }
                for (int i = 0; i < n; i++)
                {
                    int s = buffer[i * 4] | (buffer[i * 4 + 1] << 8) |
                            (buffer[i * 4 + 2] << 16) | (buffer[i * 4 + 3] << 24);
                    _convScratch[i] = s / 2147483648f;
                }
                return n;
            }

            // Unsupported format - skip.
            return 0;
        }

        /// <summary>Clears the cross-buffer resampler state (call whenever capture (re)opens).</summary>
        /// <summary>
        /// One 2nd-order (biquad) section in transposed direct-form II — the numerically
        /// well-behaved arrangement for float state, and it needs only two state values.
        /// </summary>
        private sealed class Biquad
        {
            private float _b0, _b1, _b2, _a1, _a2;
            private float _z1, _z2;

            /// <summary>Low-pass at <paramref name="cutoff"/> Hz with the given Q.</summary>
            public void SetLowPass(double sampleRate, double cutoff, double q)
            {
                if (sampleRate <= 0 || cutoff <= 0) { return; }
                if (cutoff > sampleRate * 0.49) { cutoff = sampleRate * 0.49; }
                double w0 = 2.0 * Math.PI * cutoff / sampleRate;
                double cos = Math.Cos(w0), sin = Math.Sin(w0);
                double alpha = sin / (2.0 * q);
                double a0 = 1.0 + alpha;
                _b0 = (float)(((1.0 - cos) / 2.0) / a0);
                _b1 = (float)((1.0 - cos) / a0);
                _b2 = _b0;
                _a1 = (float)((-2.0 * cos) / a0);
                _a2 = (float)((1.0 - alpha) / a0);
                Reset();
            }

            public void Reset() { _z1 = 0f; _z2 = 0f; }

            public float Process(float x)
            {
                float y = _b0 * x + _z1;
                _z1 = _b1 * x - _a1 * y + _z2;
                _z2 = _b2 * x - _a2 * y;
                return y;
            }
        }

        // Two cascaded Butterworth sections = 4th order, 24 dB/octave. The Q values are
        // the standard Butterworth pair for a 4th-order cascade; using 0.707 twice would
        // sag the passband instead of keeping it flat.
        private readonly Biquad _aa1 = new Biquad();
        private readonly Biquad _aa2 = new Biquad();
        private int _aaFromRate, _aaToRate;

        /// <summary>Configures the anti-alias pair for a rate pair, only when it changes.</summary>
        private void EnsureAntiAlias(int fromRate, int toRate)
        {
            if (fromRate == _aaFromRate && toRate == _aaToRate) { return; }
            double cutoff = toRate * 0.45;
            _aa1.SetLowPass(fromRate, cutoff, 0.54119610);
            _aa2.SetLowPass(fromRate, cutoff, 1.30656296);
            _aaFromRate = fromRate;
            _aaToRate = toRate;
        }

        private void ResetResampler()
        {
            _aaFromRate = 0;          // force a re-design on the next buffer
            _aaToRate = 0;
            _aa1.Reset();
            _aa2.Reset();
            _resamplePos = 0;
            _resampleTail = 0f;
            _resampleHasTail = false;
            // High-pass: recompute the pole for the device's rate and clear state.
            int rate = _sourceFormat != null && _sourceFormat.SampleRate > 0
                ? _sourceFormat.SampleRate : 48000;
            _hpR = (float)Math.Max(0.90, Math.Min(0.9999, 1.0 - 2.0 * Math.PI * 20.0 / rate));
            _hpPrevIn = 0f;
            _hpPrevOut = 0f;
            _hpFresh = true;      // prime on the first sample — no DC warm-up leak
            _clipEma = 0f;
        }

        /// <summary>
        /// Resamples <paramref name="frames"/> mono samples from <paramref name="fromRate"/>
        /// to <paramref name="toRate"/> into <see cref="_outScratch"/>, treating the
        /// buffers as ONE continuous stream: the fractional read position and the
        /// previous buffer's final sample carry across calls, so non-integer ratios
        /// (44.1 kHz → 16 kHz) produce no dropped fractions or seams at buffer
        /// boundaries. Includes the same box low-pass as before when downsampling
        /// (sized to the decimation ratio, now a sliding sum — O(n) at any ratio).
        /// Returns the output sample count.
        /// </summary>
        private int ResampleInto(float[] mono, int frames, int fromRate, int toRate)
        {
            if (frames <= 0 || fromRate <= 0 || toRate <= 0) { return 0; }

            if (fromRate == toRate)
            {
                if (_outScratch.Length < frames) { _outScratch = new float[frames]; }
                Array.Copy(mono, _outScratch, frames);
                return frames;
            }

            // Anti-alias low-pass when downsampling.
            //
            // This was a centred moving average sized to the decimation ratio. A box
            // average is a poor filter for the job in BOTH directions that matter here.
            // Its response is a sinc: the passband droops long before the corner, and
            // the stopband leaks through sidelobes only ~13 dB down. At 48 kHz → 16 kHz
            // the window is 3 samples, which measurably rolls off the 4–8 kHz band —
            // exactly where the consonants live that separate "s" from "f" from "t" —
            // while still folding some of the 8–24 kHz content (cymbals, gunfire,
            // sibilance) back down into the speech band as alias noise.
            //
            // A cascaded pair of 2nd-order Butterworth sections is the same order of
            // cost per sample and behaves properly: flat to the corner, then 24 dB per
            // octave. Phase is no longer linear, which whisper does not care about —
            // it sees a mel spectrogram.
            float[] src = mono;
            if (toRate < fromRate)
            {
                if (_monoLpScratch.Length < frames) { _monoLpScratch = new float[frames]; }
                float[] lp = _monoLpScratch;
                // Corner just under Nyquist of the TARGET rate: 0.45 × 16 kHz = 7.2 kHz,
                // above the top of the speech band and below the 8 kHz fold point.
                EnsureAntiAlias(fromRate, toRate);
                for (int i = 0; i < frames; i++)
                {
                    lp[i] = _aa2.Process(_aa1.Process(src[i]));
                }
                src = lp;
            }

            double step = (double)fromRate / toRate;
            // Worst-case output count for this buffer, +2 for the carried fraction.
            int cap = (int)(frames / step) + 2;
            if (_outScratch.Length < cap) { _outScratch = new float[cap]; }

            double p = _resamplePos;                    // source-sample position; -1 ≤ p
            int outCount = 0;
            while (p <= frames - 1)
            {
                int i0 = (int)Math.Floor(p);
                double frac = p - i0;
                float s0 = i0 < 0 ? (_resampleHasTail ? _resampleTail : src[0]) : src[i0];
                int i1 = i0 + 1;
                float s1 = i1 < 0 ? s0 : (i1 >= frames ? src[frames - 1] : src[i1]);
                _outScratch[outCount++] = (float)(s0 * (1 - frac) + s1 * frac);
                p += step;
            }
            _resamplePos = p - frames;                  // in [-1, step) for the next buffer
            _resampleTail = src[frames - 1];
            _resampleHasTail = true;
            return outCount;
        }

        private float[] _monoLpScratch = Array.Empty<float>();

        /// <summary>
        /// Records how long after its words were heard a caption is leaving the engine.
        ///
        /// <paramref name="startTick"/>/<paramref name="endTick"/> are when the step's first and last
        /// samples arrived. A sample arrives when its capture buffer is delivered, which on average
        /// is half a buffer after it was played, so that half is added. The carry re-heard at the
        /// front of a chunk is not counted: its words were already shown by the previous caption
        /// and the seam dedupe strips them.
        /// </summary>
        private void NoteCaptionTiming(long emitTick, long startTick, long endTick)
        {
            try
            {
                if (startTick <= 0 || endTick <= 0) { return; }
                int half = Math.Max(0, _captureBufMs / 2);
                int newest = (int)Math.Max(0, emitTick - endTick) + half;
                int oldest = (int)Math.Max(0, emitTick - startTick) + half;
                int middle = (newest + oldest) / 2;
                _syncNewestMs = newest;
                _syncOldestMs = oldest;
                _syncDelayMs = _syncDelayMs < 0 ? middle : (_syncDelayMs * 3 + middle) / 4;
                lock (_syncLock)
                {
                    _syncRecent.Enqueue(new KeyValuePair<long, int>(emitTick, oldest));
                    while (_syncRecent.Count > 0 && emitTick - _syncRecent.Peek().Key > 30000) { _syncRecent.Dequeue(); }
                }
                DateTime nowUtc = DateTime.UtcNow;
                Interlocked.Exchange(ref _lastSpokenUtcTicks, nowUtc.AddMilliseconds(-oldest).Ticks);
                Interlocked.Exchange(ref _lastSpokenEndUtcTicks, nowUtc.AddMilliseconds(-newest).Ticks);

                if (oldest > _sessionWorstDelayMs) { _sessionWorstDelayMs = oldest; }
                if (oldest >= LateCaptionMs)
                {
                    _lateCaptions++;
                    // Once a stretch: what was slow while it happens, in the log where a report can find it.
                    long last = Interlocked.Read(ref _lastLateLogTick);
                    if (emitTick - last > 30000)
                    {
                        Interlocked.Exchange(ref _lastLateLogTick, emitTick);
                        var ci = System.Globalization.CultureInfo.InvariantCulture;
                        // Before the first decode has finished there is no average yet: the line said "decode 0.00 s on average"
                        // beside a 26 s wait (11-14, a start on the CPU after a GPU crash) — the audio heard while the model loaded.
                        string decode = _avgInferMs > 0
                            ? "decode " + (_avgInferMs / 1000.0).ToString("0.00", ci) + " s on average"
                            : "the session's first decode — the audio heard while the engine was starting waited for it";
                        Logger.Warn("[Captions] a caption left the engine " + (oldest / 1000.0).ToString("0.0", ci)
                                    + " s after its first words were heard (" + decode
                                    + ", backlog " + BacklogSeconds.ToString("0.0", ci)
                                    + " s" + (LowImpactMode ? ", game mode" : "") + ").");
                    }
                }
            }
            catch { /* a diagnostic must never cost a caption */ }
        }

        /// <summary>
        /// One line for the log when a session ends: how many captions came out, how late the latest of them was, and
        /// what was heard but not captioned — sound the voice gate found no voice in, lines the no-speech gate dropped,
        /// audio thrown away to catch up. A word reported missing or late can then be told apart from the log alone:
        /// never heard as a voice, dropped as a phantom, or decoded late.
        /// </summary>
        /// <summary>The "falling behind" warnings held back since the last one written (see DropWarnEveryMs), as one line.</summary>
        private void FlushDropRollUp()
        {
            if (_dropRollCount <= 0) { return; }
            var ci = System.Globalization.CultureInfo.InvariantCulture;
            Logger.Warn("[Captions] the engine fell behind " + _dropRollCount + " more time(s) after that, "
                        + _dropRollMs + " ms of audio in all (session total " + (_droppedMs / 1000.0).ToString("0.0", ci) + " s); each is in Live debug. "
                        + (_dropRollAdvice ?? ""));
            _dropRollCount = 0;
            _dropRollMs = 0;
            _dropRollAdvice = null;
        }

        private void LogSessionSummary()
        {
            try
            {
                FlushDropRollUp();
                if (_chunksDone == 0 && _vadSkipped == 0 && _chunksSilent == 0) { return; }
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                Logger.Info("[Captions] session: " + _emits + " caption(s) from " + _chunksDone + " decode(s)"
                            + " · longest wait " + (_sessionWorstDelayMs / 1000.0).ToString("0.0", ci) + " s"
                            + (_lateCaptions > 0 ? " · " + _lateCaptions + " came " + (LateCaptionMs / 1000) + " s or more after the words" : "")
                            + " · no voice heard in " + _vadSkipped + " step(s) with sound"
                            + " · " + _noSpeechDropped + " line(s) dropped as not speech"
                            + " · " + _chunksSilent + " silent step(s)"
                            + (_droppedMs > 0 ? " · " + (_droppedMs / 1000.0).ToString("0.0", ci) + " s of audio skipped to catch up" : "")
                            + (_avgInferMs > 0 ? " · decode " + (_avgInferMs / 1000.0).ToString("0.00", ci) + " s on average" : "")
                            + ".");
            }
            catch { }
        }

        /// <summary>
        /// Where the end-of-utterance early take would have taken the step had the loop been watching (it was decoding a
        /// draft): the first point, from 0.8 s of audio and at most <paramref name="limit"/> samples, where the last 250 ms
        /// were quiet (RMS under 0.002) after sound (a sample over 0.004 before them) — the same test the loop makes as audio
        /// arrives. 0 when there is none.
        /// </summary>
        private static int EarlyTakeSpot(List<float> buffer, int limit)
        {
            int tail = (int)(WhisperSampleRate * 0.25);
            int from = (int)(WhisperSampleRate * 0.8);
            limit = Math.Min(limit, buffer.Count);
            if (limit < from) { return 0; }
            // Running sum of squares over the 250 ms ending at e, and whether any sound came before that window.
            double sq = 0;
            for (int i = from - tail; i < from; i++) { float v = buffer[i]; sq += (double)v * v; }
            bool soundBefore = false;
            int scannedBody = 0;
            for (int e = from; e <= limit; e++)
            {
                if (e > from)
                {
                    float add = buffer[e - 1], drop = buffer[e - 1 - tail];
                    sq += (double)add * add - (double)drop * drop;
                    if (sq < 0) { sq = 0; }
                }
                // The body before the window, every 16th sample as the loop looks at it.
                for (; scannedBody < e - tail; scannedBody += 16)
                {
                    float v = buffer[scannedBody];
                    if (v > 0.004f || v < -0.004f) { soundBefore = true; }
                }
                if (soundBefore && Math.Sqrt(sq / tail) < 0.002) { return e; }
            }
            return 0;
        }

        /// <summary><paramref name="text"/> without its first (or last) <paramref name="count"/> words.</summary>
        internal static string DropWords(string text, int count, bool fromEnd)
        {
            if (string.IsNullOrWhiteSpace(text) || count <= 0) { return text ?? ""; }
            string[] w = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (w.Length <= count) { return ""; }
            return fromEnd ? string.Join(" ", w, 0, w.Length - count) : string.Join(" ", w, count, w.Length - count);
        }

        /// <summary>
        /// One draft decode (see DraftWords): <paramref name="audio"/> through the session's processor with the same gates
        /// the step's decode applies to what it heard — Whisper's no-speech estimate, short unsure segments — but none of
        /// its bookkeeping (pace, language lock, the too-slow ladder). Null when the session was stopped meanwhile.
        /// </summary>
        private async Task<string> DecodeDraftAsync(WhisperProcessor processor, float[] audio, CancellationToken token)
        {
            var sb = new System.Text.StringBuilder();
            bool cancelled = false;
            float[] input = audio;
            if (input.Length < MinDecodeSamples)
            {
                input = new float[MinDecodeSamples];
                Array.Copy(audio, input, audio.Length);
            }
            Interlocked.Exchange(ref _decodeStartTick, Environment.TickCount64);
            try
            {
                // Never break out of this enumerable, nor cancel it: the native pass must end on its own (see the step's
                // decode in TranscribeLoop for why).
                await foreach (var seg in processor.ProcessAsync(input))
                {
                    if (cancelled || token.IsCancellationRequested) { cancelled = true; continue; }
                    if (seg == null || string.IsNullOrWhiteSpace(seg.Text)) { continue; }
                    float p = seg.Probability;
                    float noSpeech = seg.NoSpeechProbability;
                    if (NoSpeechGate && !float.IsNaN(noSpeech)
                        && ((noSpeech >= 0.2f && !float.IsNaN(p) && p < 0.6f)
                            || (noSpeech >= 0.05f && (IsDecodeLoop(seg.Text) || HasOutroSignature(seg.Text)))))
                    {
                        continue;
                    }
                    if (!float.IsNaN(p) && p > 0f && p < 0.20f)
                    {
                        string t = seg.Text.Trim();
                        int spaces = 0;
                        for (int i = 0; i < t.Length; i++) { if (t[i] == ' ') { spaces++; } }
                        if (spaces <= 2) { continue; }
                    }
                    sb.Append(seg.Text);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _decodeStartTick, 0);
            }
            return cancelled ? null : sb.ToString().Trim();
        }

        private void RaiseText(string text)
        {
            // The host's caption replaces any draft of these words.
            _draftShowing = false;
            try { TextRecognized?.Invoke(text); } catch { }
        }

        /// <summary>
        /// The latest status in the reader's language: what the caption bar shows. <see cref="Status"/>
        /// carries it in English — that is logged, and the host reads it to tell a hard failure from a
        /// passing note. Read inside the Status handler, on the engine's thread, the way
        /// LastCaptionSpokenAt is read inside TextRecognized's: the next status may have replaced it by
        /// the time a UI thread looks.
        /// </summary>
        public string LastStatusShown => _lastStatusShown;
        private volatile string _lastStatusShown;

        /// <param name="format">English, with {0}… where the values go: logged as it is, and translated
        /// for the screen. These used to reach the caption bar in English in every language.</param>
        private void RaiseStatus(string format, params object[] args)
        {
            bool values = args != null && args.Length > 0;
            string english = values ? string.Format(System.Globalization.CultureInfo.InvariantCulture, format, args) : format;
            string shown = english;
            try { shown = values ? Localization.F(format, args) : Localization.T(format); } catch { }
            // Logged here, once, when it happens (the host used to log it again under [Captions] once its UI thread got to
            // it: every status twice in the file, "[TempoTranscriber] Loading the speech model…" then "[Captions] …").
            Logger.Info("[Captions] " + english);
            _lastStatusShown = shown;
            try { Status?.Invoke(english); } catch { }
        }

        public void Dispose()
        {
            // Capture the worker before Stop() detaches it. Stop() deliberately doesn't
            // wait (to keep the start/stop toggle responsive).
            //
            // This runs ONLY on shutdown — stopping captions normally goes through
            // Stop(). It used to wait up to 2000ms here so the worker could free its
            // native Whisper objects "cleanly", and with a model actually loaded that
            // is exactly what it cost: the worker sits inside a native decode call it
            // cannot abandon, so the wait ran its full length, on the UI thread, every
            // single time. Measured: Tempo's window stayed on screen 2072ms after the
            // user asked it to close, against 44ms with captions off.
            //
            // The wait bought nothing. The process is a moment from exiting, and the OS
            // reclaims the model's memory, the whisper context and the audio capture
            // device whether or not the worker got there first. So give the worker just
            // long enough to notice the stop signal if it happens to be between chunks,
            // then let go and let the process die.
            Task worker = _worker;
            Stop();
            try { worker?.Wait(150); } catch { }
        }
    }
}

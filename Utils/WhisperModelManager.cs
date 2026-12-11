using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using AutoClicker.Persistence;

namespace AutoClicker.Utils
{
    /// <summary>
    /// One selectable Whisper speech model: its on-disk file name, a friendly
    /// label, the rough download size and a one-line accuracy/speed note, plus the
    /// URL Tempo can fetch it from. Tempo ships/downloads the small "base.en"
    /// model; the larger ones can be added later.
    /// </summary>
    public sealed class WhisperModelInfo
    {
        public string Key { get; }
        public string FileName { get; }
        public string Label { get; }
        public string Note { get; }
        public string DownloadUrl { get; }

        /// <summary>
        /// True for the ".en" models, which only understand English. Multilingual
        /// models (no ".en" in the file name) auto-detect the spoken language, so
        /// they can caption anything. A streaming model says so itself.
        /// </summary>
        public bool EnglishOnly => IsStreaming
            ? _englishOnly
            : FileName != null && FileName.IndexOf(".en.", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>
        /// True for a Nemotron streaming model (round 35): <see cref="FileName"/> is then a FOLDER of ONNX files, run by
        /// sherpa-onnx (NemotronStreaming) on the processor, and the download is a .tar.bz2 archive that is checked against
        /// <see cref="ArchiveSha256"/> before it is unpacked.
        /// </summary>
        public bool IsStreaming { get; }

        /// <summary>
        /// The download's SHA-256 (lower-case hex) and size in bytes, as published: a streaming model's archive, or a Whisper
        /// model's file (round 62 — read from the Hugging Face repository's own listing on 2026-12-08, and checked against the
        /// files already on the user's PC). Null / 0 when not known: the download is then only checked for being a model.
        /// </summary>
        public string Sha256 { get; }
        public long DownloadBytes { get; }

        /// <summary>A streaming model's archive checksum (the same as <see cref="Sha256"/>).</summary>
        public string ArchiveSha256 => Sha256;

        private readonly bool _englishOnly;

        public WhisperModelInfo(string key, string fileName, string label, string note, string downloadUrl)
        {
            Key = key;
            FileName = fileName;
            Label = label;
            Note = note;
            DownloadUrl = downloadUrl;
        }

        /// <summary>A Whisper model whose published SHA-256 and size are known.</summary>
        public WhisperModelInfo(string key, string fileName, string label, string note, string downloadUrl, string sha256, long bytes)
            : this(key, fileName, label, note, downloadUrl)
        {
            Sha256 = sha256;
            DownloadBytes = bytes;
        }

        /// <summary>A Nemotron streaming model: <paramref name="dirName"/> is the folder its archive unpacks to.</summary>
        public WhisperModelInfo(string key, string dirName, string label, string note, string archiveUrl,
                                string archiveSha256, long downloadBytes, bool englishOnly)
            : this(key, dirName, label, note, archiveUrl)
        {
            IsStreaming = true;
            Sha256 = archiveSha256;
            DownloadBytes = downloadBytes;
            _englishOnly = englishOnly;
        }
    }

    /// <summary>
    /// Knows where Tempo keeps its Whisper speech models and which ones are
    /// installed. Models live in a "models" folder next to Tempo's settings, so
    /// they survive updates and don't need admin rights to add.
    /// </summary>
    public static class WhisperModelManager
    {
        /// <summary>
        /// The models Tempo offers, smallest/fastest first. The ".en" files are
        /// English-only; Large Turbo is multilingual (auto-detects the language) and
        /// is the distilled v3-turbo build \u2014 near large-v3 accuracy at several times
        /// the speed, which is what makes "best accuracy" usable for LIVE captions.
        /// </summary>
        // Every URL and size below was checked against the host, not copied from
        // documentation \u2014 the sizes are the actual Content-Length in MiB.
        //
        // The list used to be English-only for everything except Large Turbo, which
        // quietly made "pick a smaller model" and "caption another language" mutually
        // exclusive: choosing Small to keep pace also forced English, whatever the
        // spoken-language setting said. Each size now comes in both builds, plus the
        // quantised ones \u2014 same hearing, a third of the size and the CPU \u2014 which are
        // the genuinely useful middle of this range and were missing entirely.
        private const string Repo = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/";

        // Round 62: each file's SHA-256 and size as the repository publishes them (its tree listing, 2026-12-08); the five on the
        // user's PC (base.en, medium.en, large-v3-turbo and its q5_0, large-v3) have exactly those sizes, and base.en and the
        // turbo q5_0 those hashes. A download is checked against them before it is used: a speech model that is cut short or
        // corrupted is not an error whisper.cpp reports politely.
        public static readonly IReadOnlyList<WhisperModelInfo> Available = new List<WhisperModelInfo>
        {
            new WhisperModelInfo("tiny",   "ggml-tiny.en.bin",  "Tiny (fastest, English)",
                "74 MB \u00b7 instant even on weak PCs; rough accuracy. English only.",
                Repo + "ggml-tiny.en.bin",
                "921e4cf8686fdd993dcd081a5da5b6c365bfde1162e72b08d75ac75289920b1f", 77704715),
            new WhisperModelInfo("tiny-ml", "ggml-tiny.bin",    "Tiny (fastest, any language)",
                "74 MB \u00b7 the same speed as Tiny, but understands 90+ languages.",
                Repo + "ggml-tiny.bin",
                "be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21", 77691713),
            new WhisperModelInfo("base",   "ggml-base.en.bin",  "Base (fast, English)",
                "141 MB \u00b7 fast with fair accuracy. English only.",
                Repo + "ggml-base.en.bin",
                "a03779c86df3323075f5e796cb2ce5029f00ec8869eee3fdfb897afe36c6d002", 147964211),
            new WhisperModelInfo("base-ml", "ggml-base.bin",    "Base (fast, any language)",
                "141 MB \u00b7 Base speed and accuracy across 90+ languages.",
                Repo + "ggml-base.bin",
                "60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe", 147951465),
            // Quantised Small: Small's hearing at Base's footprint. The best
            // accuracy-per-megabyte in the whole list and the first thing to try when
            // a bigger model can't hold real time.
            new WhisperModelInfo("small-q5", "ggml-small-q5_1.bin", "Small Compact (any language)",
                "181 MB \u00b7 Small's accuracy at a third of the size and CPU. 90+ languages.",
                Repo + "ggml-small-q5_1.bin",
                "ae85e4a935d7a567bd102fe55afc16bb595bdb618e11b2fc7591bc08120411bb", 190085487),
            new WhisperModelInfo("small",  "ggml-small.en.bin", "Small (balanced, English)",
                "465 MB \u00b7 better accuracy, a bit more CPU. English only.",
                Repo + "ggml-small.en.bin",
                "c6138d6d58ecc8322097e0f987c32f1be8bb0a18532a3f88f734d1bbf9c41e5d", 487614201),
            new WhisperModelInfo("small-ml", "ggml-small.bin",  "Small (balanced, any language)",
                "465 MB \u00b7 Small accuracy across 90+ languages.",
                Repo + "ggml-small.bin",
                "1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b", 487601967),
            new WhisperModelInfo("medium-q5", "ggml-medium-q5_0.bin", "Medium Compact (any language)",
                "514 MB \u00b7 Medium's accuracy at a third of the size. 90+ languages.",
                Repo + "ggml-medium-q5_0.bin",
                "19fea4b380c3a618ec4723c3eef2eb785ffba0d0538cf43f8f235e7b3b34220f", 539212467),
            // The compressed (5-bit quantised) build of Large Turbo: near-identical
            // hearing at a third of the size and noticeably less CPU per chunk \u2014
            // the pick when full Large Turbo can't hold real time (busy/mid PCs).
            new WhisperModelInfo("large-q5", "ggml-large-v3-turbo-q5_0.bin", "Large Turbo Compact (fast, any language)",
                "547 MB \u00b7 Large Turbo hearing at a third of the size and less CPU \u2014 great when the full one lags. 90+ languages.",
                Repo + "ggml-large-v3-turbo-q5_0.bin",
                "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2", 574041195),
            new WhisperModelInfo("large-v3-q5", "ggml-large-v3-q5_0.bin", "Large v3 Compact (accurate, any language)",
                "1.0 GB \u00b7 full Large v3 hearing, compressed. Slower than Turbo but hears more. 90+ languages.",
                Repo + "ggml-large-v3-q5_0.bin",
                "d75795ecff3f83b5faa89d1900604ad8c780abd5739fae406de19f23ecd98ad1", 1081140203),
            new WhisperModelInfo("medium", "ggml-medium.en.bin","Medium (accurate, English)",
                "1.4 GB \u00b7 high accuracy, needs a strong CPU/GPU. English only.",
                Repo + "ggml-medium.en.bin",
                "cc37e93478338ec7700281a7ac30a10128929eb8f427dda2e865faa8f6da4356", 1533774781),
            new WhisperModelInfo("medium-ml", "ggml-medium.bin", "Medium (accurate, any language)",
                "1.4 GB \u00b7 Medium accuracy across 90+ languages. Needs a strong CPU/GPU.",
                Repo + "ggml-medium.bin",
                "6c14d5adee5f86394037b4e4e8b59f1673b6cee10e3cf0b11bbdbee79c156208", 1533763059),
            new WhisperModelInfo("large",  "ggml-large-v3-turbo.bin", "Large Turbo (best all-round, any language)",
                "1.5 GB \u00b7 near Large v3 accuracy at several times the speed \u2014 the pick for live captions. 90+ languages.",
                Repo + "ggml-large-v3-turbo.bin",
                "1fc70f774d38eb169993ac391eea357ef47c88757ef72ee5943879b7e8e2bc69", 1624555275),
            // The full, undistilled v3. Hears the most of anything here and is far too
            // slow for live captions on a CPU \u2014 it earns its place only on the GPU
            // engine, which is why it sits last rather than being called "best".
            new WhisperModelInfo("large-v3", "ggml-large-v3.bin", "Large v3 (most accurate, GPU recommended)",
                "2.9 GB \u00b7 hears the most, decodes the slowest. Realistic only on the GPU engine. 90+ languages.",
                Repo + "ggml-large-v3.bin",
                "64d182b440b98d5203c4f9bd541544d84c605196c4f7b845dfa11fb23594d1e2", 3095033483),
            // Round 35 (2026-11-17, the user: "add Nemotron streaming \u2026 because it is strongest overall for local model"):
            // NVIDIA's streaming models in sherpa-onnx's int8 exports \u2014 folders, run by NemotronStreaming on the processor,
            // whatever the GPU setting. Their words come out ~0.6 s after they are said and never change (Whisper: 1.7\u20133 s,
            // rewritten at the seams). Sizes and SHA-256 as published on the sherpa-onnx release (asr-models), checked
            // against the archives downloaded 2026-11-17. Outside the speed and accuracy ladders: those are Whisper's.
            new WhisperModelInfo("nemotron-en", "sherpa-onnx-nemotron-speech-streaming-en-0.6b-560ms-int8-2026-04-25",
                "Nemotron Streaming (live, English)",
                "442 MB download \u00b7 NVIDIA's live captions: each word about half a second after it's said, punctuated. On the processor. English only.",
                SherpaReleases + "sherpa-onnx-nemotron-speech-streaming-en-0.6b-560ms-int8-2026-04-25.tar.bz2",
                "78e2b79fcf7271553a74402a76b771b09ea40117a39566a79f52235b23db6358", 463945051, englishOnly: true),
            new WhisperModelInfo("nemotron-ml", "sherpa-onnx-nemotron-3.5-asr-streaming-0.6b-560ms-int8-2026-06-11",
                "Nemotron 3.5 Streaming (live, 40 languages)",
                "453 MB download \u00b7 the same live captions in 40 languages, detected line by line. On the processor.",
                SherpaReleases + "sherpa-onnx-nemotron-3.5-asr-streaming-0.6b-560ms-int8-2026-06-11.tar.bz2",
                "c6bf5e0df765f9d5b43bc9e0536d4b4b3e7d40bdf5ecf13e45f134c51c05ae3a", 475271763, englishOnly: false),
        };

        // The sherpa-onnx project's model releases on GitHub (k2-fsa/sherpa-onnx, tag asr-models).
        private const string SherpaReleases = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/";

        /// <summary>True when <paramref name="key"/> names a Nemotron streaming model.</summary>
        public static bool IsStreamingKey(string key)
        {
            if (string.IsNullOrEmpty(key)) { return false; }
            foreach (var m in Available)
            {
                if (m.IsStreaming && string.Equals(m.Key, key, StringComparison.OrdinalIgnoreCase)) { return true; }
            }
            return false;
        }

        /// <summary>
        /// About how much of the PC's memory a model takes while captions run, in MB (round 47; measured with
        /// scratchpad/ramcheck on 2026-11-28): Nemotron 0.6b int8 ~780 MB once it has heard half a minute; Whisper on the
        /// processor its file and a little more (base.en +151 MB, Large Turbo q5 +555 MB); on the graphics card its weights go
        /// to video memory instead. Everything goes back when captions stop (two loads in a row: no growth).
        /// </summary>
        public static long EstimatedMemoryMb(string modelPath, bool onGpu)
        {
            try
            {
                if (IsStreamingPath(modelPath)) { return 800; }
                if (string.IsNullOrEmpty(modelPath) || !File.Exists(modelPath)) { return 0; }
                long file = new FileInfo(modelPath).Length / 1048576;
                return onGpu ? 150 : file + 30;
            }
            catch { return 0; }
        }

        /// <summary>True when <paramref name="path"/> is where a streaming model lives (a folder).</summary>
        public static bool IsStreamingPath(string path)
        {
            try { return !string.IsNullOrEmpty(path) && Directory.Exists(path); }
            catch { return false; }
        }

        /// <summary>Bytes an installed model takes on disk (a streaming model: its folder), or 0.</summary>
        public static long InstalledBytes(WhisperModelInfo model)
        {
            try
            {
                string p = PathFor(model);
                if (model != null && model.IsStreaming) { return NemotronStreaming.BytesOnDisk(p); }
                var fi = new FileInfo(p);
                return fi.Exists ? fi.Length : 0;
            }
            catch { return 0; }
        }

        /// <summary>
        /// Every model key from slowest/most accurate to fastest — the order the
        /// too-slow ladder steps DOWN. Not the same as the size order the combo uses:
        /// Large Turbo is distilled, so it decodes faster than Medium despite being the
        /// bigger file, and the full Large v3 is slower than everything.
        ///
        /// One list, because there were four copies of it in MainForm and each had
        /// drifted: they disagreed about whether Medium sat between Large Compact and
        /// Small, and none of them knew about any model added since.
        /// </summary>
        public static readonly IReadOnlyList<string> SpeedOrder = new List<string>
        {
            "large-v3", "medium-ml", "medium", "large-v3-q5", "large",
            "large-q5", "medium-q5", "small-ml", "small", "small-q5",
            "base-ml", "base", "tiny-ml", "tiny",
        };

        /// <summary>Position in <see cref="SpeedOrder"/>, or -1 for an unknown key.</summary>
        public static int IndexInSpeedOrder(string key)
        {
            for (int i = 0; i < SpeedOrder.Count; i++)
            {
                if (string.Equals(SpeedOrder[i], key, StringComparison.OrdinalIgnoreCase)) { return i; }
            }
            return -1;
        }

        /// <summary>
        /// Every model key from the most accurate to the least — the order the too-slow ladder CHOOSES in (FastEnoughInstalled)
        /// and climbs back in (MainForm.OnTempoEngineHeadroom); <see cref="SpeedOrder"/> is how fast they run on a processor.
        /// The two disagree where it matters: Medium decodes slower than Large Turbo everywhere and hears less (Turbo is the
        /// distilled Large v3, about Large v2's accuracy), yet sat above it in the speed order — so on the GPU the ladder took
        /// Large v3 to Medium (English-only, at that) where Large Turbo keeps up six times over (2026-11-15). The English-only
        /// build of a size sits just above its multilingual twin: it hears English a little better, and is skipped anyway
        /// wherever English-only models are not allowed.
        /// </summary>
        public static readonly IReadOnlyList<string> AccuracyOrder = new List<string>
        {
            "large-v3", "large-v3-q5", "large", "large-q5", "medium", "medium-ml", "medium-q5",
            "small", "small-ml", "small-q5", "base", "base-ml", "tiny", "tiny-ml",
        };

        /// <summary>Position in <see cref="AccuracyOrder"/> (0 = the most accurate), or -1 for an unknown key.</summary>
        public static int IndexInAccuracyOrder(string key)
        {
            for (int i = 0; i < AccuracyOrder.Count; i++)
            {
                if (string.Equals(AccuracyOrder[i], key, StringComparison.OrdinalIgnoreCase)) { return i; }
            }
            return -1;
        }

        /// <summary>The engine's speed table: <see cref="RelativeSpeedGpu"/> on the GPU, <see cref="RelativeSpeed"/> on the processor.</summary>
        public static double SpeedOn(string key, bool gpu) => gpu ? RelativeSpeedGpu(key) : RelativeSpeed(key);

        /// <summary>True when this model key is an English-only (".en") build.</summary>
        public static bool IsEnglishOnly(string key)
        {
            var m = FindByKey(key);
            return m != null && m.EnglishOnly;
        }

        /// <summary>
        /// The next INSTALLED model down the speed ladder from <paramref name="currentKey"/>,
        /// or null when nothing faster is installed.
        ///
        /// English-only builds are skipped when the current model understands any
        /// language. Stepping down to keep pace should not silently stop captioning the
        /// language being listened to — before the multilingual builds existed that was
        /// unavoidable below Large, and the ladder simply did it.
        /// </summary>
        /// <summary>
        /// Roughly how many times faster than Large v3 a model decodes (the same order as <see cref="SpeedOrder"/>): a
        /// guide for how far down the ladder to jump, not a promise. 0 for an unknown key.
        /// </summary>
        public static double RelativeSpeed(string key)
        {
            switch ((key ?? "").ToLowerInvariant())
            {
                case "large-v3": return 1.0;
                case "medium-ml": case "medium": return 1.3;
                case "large-v3-q5": return 1.5;
                case "large": return 2.0;
                case "large-q5": return 2.5;
                case "medium-q5": return 2.8;
                case "small-ml": case "small": return 6.0;
                case "small-q5": return 7.0;
                case "base-ml": case "base": return 14.0;
                case "tiny-ml": case "tiny": return 28.0;
                default: return 0;
            }
        }

        /// <summary>
        /// The model to move to when <paramref name="currentKey"/> decodes <paramref name="realTimeFactor"/> times slower
        /// than the audio: the most accurate installed model expected to keep pace with a margin, or — when none is —
        /// the fastest installed one. Stepping one rung at a time took minutes on a slow PC (2026-11-14: large-v3 → large
        /// → large-q5, each a model load plus a language detection, all of them still far too slow), and dropped the
        /// speech all that time. Unknown pace (≤ 0): the most accurate faster model. English-only models only when
        /// <paramref name="allowEnglishOnly"/> (English pinned) or the current model is English-only itself.
        /// </summary>
        public static string FastEnoughInstalled(string currentKey, double realTimeFactor, bool allowEnglishOnly)
            => FastEnoughInstalled(currentKey, realTimeFactor, allowEnglishOnly, gpu: false);

        /// <summary>
        /// The same on the GPU engine (<paramref name="gpu"/>), where the speeds differ: the CPU spends most of a chunk in the
        /// ENCODER, which every Large shares, while the GPU runs the encoder fast and spends it in the DECODER — 32 layers in
        /// Large v3, 4 in Large Turbo. Measured on the user's RTX 5060 (2026-11-15): Large v3 2.3× slower than the speech,
        /// Large Turbo Compact 0.33–0.42× (round 21). The CPU table sent that Large v3 straight to Base, the least accurate
        /// model there is, where Large Turbo would have kept up with nearly the same words.
        /// </summary>
        public static string FastEnoughInstalled(string currentKey, double realTimeFactor, bool allowEnglishOnly, bool gpu)
            => FastEnoughInstalled(currentKey, realTimeFactor, allowEnglishOnly, gpu, englishLastResort: false);

        /// <summary>
        /// Round 25 (2026-11-15): chosen by ACCURACY among the installed models that are faster here (<see cref="AccuracyOrder"/>),
        /// the first expected to keep pace with a margin; unknown pace, the most accurate faster one. English-only models only
        /// when <paramref name="allowEnglishOnly"/> (English pinned) or the current model is English-only itself — and with
        /// <paramref name="englishLastResort"/> (English detected, not pinned) only when no model for every language keeps
        /// pace: auto-detected English locked the user's session onto Medium (English-only), and the next video in another
        /// language could only have come out as English.
        /// </summary>
        public static string FastEnoughInstalled(string currentKey, double realTimeFactor, bool allowEnglishOnly, bool gpu,
                                                 bool englishLastResort)
        {
            double from = SpeedOn(currentKey, gpu);
            if (from <= 0)
            {
                return NextFasterInstalled(currentKey, allowEnglishOnly);   // a key with no speed: one rung, as before
            }
            bool currentEnglishOnly = currentKey != null && IsEnglishOnly(currentKey);
            bool paceKnown = realTimeFactor > 0;
            double need = Math.Max(1.0, realTimeFactor) * 1.25;   // down to ~0.8 of real time
            string pick = null, fastest = null, pickEn = null, fastestEn = null;
            double fastestSpeed = 0, fastestEnSpeed = 0;
            foreach (string key in AccuracyOrder)
            {
                var m = FindByKey(key);
                if (m == null || m.Key != key || !IsInstalled(m)) { continue; }
                // Only something actually faster on this engine (on the GPU the speed order is not the processor's).
                double s = SpeedOn(key, gpu);
                if (s <= from) { continue; }
                bool keepsPace = !paceKnown || s / from >= need;
                if (!IsEnglishOnly(key) || allowEnglishOnly || currentEnglishOnly)
                {
                    if (pick == null && keepsPace) { pick = key; }
                    if (s > fastestSpeed) { fastestSpeed = s; fastest = key; }
                }
                else if (englishLastResort)
                {
                    if (pickEn == null && keepsPace) { pickEn = key; }
                    if (s > fastestEnSpeed) { fastestEnSpeed = s; fastestEn = key; }
                }
            }
            if (pick != null) { return pick; }
            // Nothing for every language keeps pace: English that keeps up beats captions that cannot (the English is what
            // is being said); failing that, whatever is fastest.
            if (pickEn != null) { return pickEn; }
            return fastestEnSpeed > fastestSpeed ? fastestEn : fastest;
        }

        /// <summary>
        /// Roughly how many times faster than Large v3 a model decodes on the GPU engine (see above). Measured on the user's
        /// RTX 5060 (scratchpad/langcheck, 3 s of speech, greedy, 2026-11-15): Large v3 2.25–2.79 s, Medium (English)
        /// 0.28–0.32 s, Large Turbo 0.23–0.24 s, Large Turbo Compact 0.22 s, Base 0.14–0.15 s. Large v3 is far slower than
        /// its decoder alone explains (Medium's 24 layers to its 32 are not 8×) — it is the one model whose weights crowd
        /// the card — so the table now says what was measured, not what the layer counts suggest (Medium 1.6 and Turbo 6
        /// before; the climb back up took Turbo at 0.15× for Large v3 at 0.9×, where it runs at 0.8–1.1×).
        /// </summary>
        public static double RelativeSpeedGpu(string key)
        {
            switch ((key ?? "").ToLowerInvariant())
            {
                case "large-v3": return 1.0;
                case "large-v3-q5": return 1.3;
                case "medium-ml": case "medium": return 8.0;
                case "medium-q5": return 8.5;
                case "large": return 10.0;
                case "large-q5": return 11.0;
                case "small-ml": case "small": return 14.0;
                case "small-q5": return 15.0;
                case "base-ml": case "base": return 18.0;
                case "tiny-ml": case "tiny": return 30.0;
                default: return 0;
            }
        }

        public static string NextFasterInstalled(string currentKey) => NextFasterInstalled(currentKey, false);

        /// <summary>The next faster installed model; English-only ones too when <paramref name="allowEnglishOnly"/>.</summary>
        public static string NextFasterInstalled(string currentKey, bool allowEnglishOnly)
        {
            int cur = -1;
            for (int i = 0; i < SpeedOrder.Count; i++)
            {
                if (string.Equals(SpeedOrder[i], currentKey, StringComparison.OrdinalIgnoreCase))
                {
                    cur = i;
                    break;
                }
            }
            bool keepMultilingual = currentKey != null && !IsEnglishOnly(currentKey) && !allowEnglishOnly;
            for (int i = cur + 1; i < SpeedOrder.Count; i++)
            {
                string key = SpeedOrder[i];
                if (keepMultilingual && IsEnglishOnly(key)) { continue; }
                var m = FindByKey(key);
                if (m != null && m.Key == key && IsInstalled(m)) { return key; }
            }
            return null;
        }

        /// <summary>What a model download is doing, for the download window's status line.</summary>
        public enum DownloadStep
        {
            /// <summary>Asking the server for the file (try 1).</summary>
            Connecting,
            /// <summary>Bytes are arriving.</summary>
            Downloading,
            /// <summary>The connection dropped or stalled, or an earlier download is being carried on (try N of M).</summary>
            Resuming,
            /// <summary>Every byte is in; its SHA-256 is being compared with the published one.</summary>
            Checking,
            /// <summary>A streaming model's archive is being unpacked.</summary>
            Unpacking
        }

        /// <summary>
        /// Downloads the given model into the models folder, reporting progress and
        /// honouring a cancel check. Writes to a temp file and renames on success so
        /// a partial/failed download never leaves a half file that looks installed.
        /// </summary>
        public static bool Download(WhisperModelInfo model, Action<long, long> onProgress,
            Func<bool> isCancelled, out string error)
            => Download(model, onProgress, isCancelled, out error, null);

        /// <summary>
        /// The same, telling <paramref name="onPhase"/> (English, to translate) when the download moves on to being checked
        /// (and a streaming model's archive to being unpacked).
        /// </summary>
        public static bool Download(WhisperModelInfo model, Action<long, long> onProgress,
            Func<bool> isCancelled, out string error, Action<string> onPhase)
            => Download(model, onProgress, isCancelled, System.Threading.CancellationToken.None, out error,
                        onPhase == null ? null : (Action<DownloadStep, int, int>)((step, attempt, of) =>
                        {
                            if (step == DownloadStep.Checking) { onPhase("Checking the download…"); }
                            else if (step == DownloadStep.Unpacking) { onPhase("Unpacking the model — about a minute…"); }
                        }));

        /// <summary>
        /// Round 62: the download through <see cref="ModelFetch"/> — resumed by itself when the connection drops or stalls (up to
        /// four tries), cancelled at once by <paramref name="cancel"/> or <paramref name="isCancelled"/>, and checked against the
        /// file's published size and SHA-256 before it takes the model's name. <paramref name="onStep"/> hears each step with
        /// the try it is on. <paramref name="error"/> comes back translated.
        /// </summary>
        public static bool Download(WhisperModelInfo model, Action<long, long> onProgress, Func<bool> isCancelled,
            System.Threading.CancellationToken cancel, out string error, Action<DownloadStep, int, int> onStep)
        {
            error = null;
            if (model == null || string.IsNullOrWhiteSpace(model.DownloadUrl))
            {
                error = Localization.T("No download link for this model.");
                return false;
            }
            Action<ModelFetch.Phase, int, int> fetchPhase = onStep == null ? null : (p, attempt, of) =>
                onStep(p == ModelFetch.Phase.Connecting ? DownloadStep.Connecting
                     : p == ModelFetch.Phase.Resuming ? DownloadStep.Resuming : DownloadStep.Downloading, attempt, of);
            if (model.IsStreaming)
            {
                return DownloadStreaming(model, onProgress, isCancelled, cancel, onStep, fetchPhase, out error);
            }

            string finalPath = PathFor(model);
            string tempPath = finalPath + ".part";
            bool cancelled() => cancel.IsCancellationRequested || (isCancelled != null && isCancelled());

            try
            {
                if (!RoomFor(model.DownloadBytes, tempPath, out error)) { return false; }
                if (!ModelFetch.Fetch(model.DownloadUrl, tempPath, model.DownloadBytes, onProgress, fetchPhase, isCancelled, cancel,
                                      model.FileName, out error))
                {
                    return false;
                }

                var info = new FileInfo(tempPath);
                if (!info.Exists || info.Length < 1024 * 1024)
                {
                    // A real model is tens of MB: an error page, or nothing.
                    error = Localization.T("The downloaded model looks incomplete.") + " " + Localization.T("Press Download to try again.");
                    TryDelete(tempPath);
                    return false;
                }

                if (model.DownloadBytes > 0 && info.Length == model.DownloadBytes && !string.IsNullOrEmpty(model.Sha256))
                {
                    // The published file's size: it must be the published file, byte for byte.
                    onStep?.Invoke(DownloadStep.Checking, 0, 0);
                    string sha = ModelFetch.Sha256Of(tempPath, cancelled);
                    if (sha == null)
                    {
                        error = Localization.T("The download was cancelled.");
                        return false;
                    }
                    if (!string.Equals(sha, model.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDelete(tempPath);
                        Logger.Warn("[Model] " + model.FileName + ": SHA-256 " + sha + " where " + model.Sha256 + " was published — deleted.");
                        error = Localization.T("The downloaded model isn't the one that was published (its checksum differs), so it was deleted. Press Download to try again.");
                        return false;
                    }
                }
                else
                {
                    // Not the size Tempo knows (the repository may have replaced the file since): it must at least be a
                    // ggml speech model, or whisper.cpp would be handed something it cannot read.
                    WhisperModelFacts facts = ReadFacts(tempPath);
                    if (!facts.Valid)
                    {
                        TryDelete(tempPath);
                        Logger.Warn("[Model] " + model.FileName + ": the download (" + info.Length + " bytes) is not a speech model: "
                                    + facts.Problem + " — deleted.");
                        error = Localization.T("The downloaded file isn't a speech model, so it was deleted. Press Download to try again.");
                        return false;
                    }
                    if (model.DownloadBytes > 0)
                    {
                        Logger.Warn("[Model] " + model.FileName + ": " + info.Length + " bytes where " + model.DownloadBytes
                                    + " were published — the host may have replaced the file; it reads as a " + facts.Name + " model, so it is kept.");
                    }
                }

                ModelFetch.MoveIntoPlace(tempPath, finalPath);
                Logger.Info("[Model] " + model.Key + " downloaded and checked (" + (info.Length / 1048576) + " MB).");
                return true;
            }
            catch (Exception ex)
            {
                // What has arrived stays on disk (a whole file too, when only the move failed): the next attempt carries on.
                Logger.Warn("[Model] " + model.FileName + ": " + ex.GetType().Name + ": " + ex.Message);
                error = Localization.F("Couldn't download the model: {0}", ex.Message) + " "
                        + Localization.T("Press Download again to carry on from where it stopped.");
                return false;
            }
        }

        /// <summary>
        /// Whether the drive with the models folder has room for what is still to come (plus 64 MB), with the reason when not.
        /// A drive that cannot say is given the benefit of the doubt.
        /// </summary>
        private static bool RoomFor(long bytes, string partPath, out string error)
        {
            error = null;
            if (bytes <= 0) { return true; }
            try
            {
                long have = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
                long need = Math.Max(0, bytes - have) + 64L * 1024 * 1024;
                long free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(partPath))).AvailableFreeSpace;
                if (free >= need) { return true; }
                error = Localization.F("There isn't room for the model: it needs about {0} MB free on the drive with Tempo's models folder, and {1} MB are. Free some space and press Download again.",
                                       need / 1048576, free / 1048576);
                return false;
            }
            catch { return true; }
        }

        /// <summary>
        /// A Nemotron streaming model (round 35): its .tar.bz2 archive fetched (resumable, like a Whisper file), checked
        /// against the SHA-256 published with it, unpacked by Windows' own tar into a scratch folder of the models folder and
        /// moved into place in one step — a folder that is there is a whole model. The archive goes once it is unpacked; a
        /// cancel while unpacking keeps it, so Download picks up from the check instead of fetching 450 MB again.
        /// </summary>
        private static bool DownloadStreaming(WhisperModelInfo model, Action<long, long> onProgress, Func<bool> isCancelled,
                                              System.Threading.CancellationToken cancel, Action<DownloadStep, int, int> onStep,
                                              Action<ModelFetch.Phase, int, int> fetchPhase, out string error)
        {
            error = null;
            string models = GetModelsDirectory();
            string archiveName = Path.GetFileName(new Uri(model.DownloadUrl).AbsolutePath);
            string tempPath = Path.Combine(models, archiveName + ".part");
            string unpackDir = Path.Combine(models, ".unpack-" + model.Key);
            string finalDir = PathFor(model);
            bool cancelled() => cancel.IsCancellationRequested || (isCancelled != null && isCancelled());
            try
            {
                // An unpack Tempo was closed in the middle of (any model's) leaves a scratch folder of up to 700 MB.
                foreach (string stale in Directory.GetDirectories(models, ".unpack-*")) { TryDeleteDir(stale); }
                if (!RoomFor(model.DownloadBytes, tempPath, out error)) { return false; }
                // A whole archive already there (cancelled while unpacking, or the unpack failed) is not fetched again.
                if (!ModelFetch.Fetch(model.DownloadUrl, tempPath, model.DownloadBytes, onProgress, fetchPhase, isCancelled, cancel,
                                      archiveName, out error))
                {
                    return false;
                }

                onStep?.Invoke(DownloadStep.Checking, 0, 0);
                string sha = ModelFetch.Sha256Of(tempPath, cancelled);
                if (sha == null)
                {
                    error = Localization.T("The download was cancelled.");
                    return false;
                }
                if (!string.Equals(sha, model.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(tempPath);
                    Logger.Warn("[Model] " + archiveName + ": SHA-256 " + sha + " where " + model.Sha256 + " was published — deleted.");
                    error = Localization.T("The downloaded model isn't the one that was published (its checksum differs), so it was deleted. Press Download to try again.");
                    return false;
                }

                // Room to unpack: the folder is about half as big again as the archive (442 MB → 662 MB).
                try
                {
                    long free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(models))).AvailableFreeSpace;
                    long need = model.DownloadBytes * 3 / 2 + 64L * 1024 * 1024;
                    if (free < need)
                    {
                        error = Localization.F("There isn't room to unpack the model: it needs about {0} MB free on the drive with Tempo's models folder, and {1} MB are. The download is kept — free some space and press Download again.",
                                               need / 1048576, free / 1048576);
                        return false;
                    }
                }
                catch { /* a drive that can't say: try anyway */ }

                onStep?.Invoke(DownloadStep.Unpacking, 0, 0);
                if (!Unpack(tempPath, unpackDir, cancelled, out error))
                {
                    TryDeleteDir(unpackDir);
                    return false;
                }
                string inner = Path.Combine(unpackDir, model.FileName);
                if (!NemotronStreaming.IsModelDir(inner))
                {
                    TryDeleteDir(unpackDir);
                    error = Localization.T("The downloaded archive didn't hold the model's files.");
                    return false;
                }
                // The model's own sample recordings: not needed.
                TryDeleteDir(Path.Combine(inner, "test_wavs"));
                if (Directory.Exists(finalDir)) { TryDeleteDir(finalDir); }
                Directory.Move(inner, finalDir);
                TryDeleteDir(unpackDir);
                TryDelete(tempPath);
                Logger.Info("[Model] " + model.Key + " unpacked into the models folder (" + (NemotronStreaming.BytesOnDisk(finalDir) / 1048576) + " MB).");
                return true;
            }
            catch (Exception ex)
            {
                TryDeleteDir(unpackDir);
                Logger.Warn("[Model] " + archiveName + ": " + ex.GetType().Name + ": " + ex.Message);
                error = Localization.F("Couldn't download the model: {0}", ex.Message) + " "
                        + Localization.T("Press Download again to carry on from where it stopped.");
                return false;
            }
        }

        /// <summary>
        /// Unpacks a .tar.bz2 into <paramref name="intoDir"/> with Windows' own tar (bsdtar, in System32 since Windows 10
        /// 1803; .NET reads tar but not bzip2). Its window is never shown; a cancel stops it.
        /// </summary>
        private static bool Unpack(string archive, string intoDir, Func<bool> isCancelled, out string error)
        {
            error = null;
            string tar = Path.Combine(Environment.SystemDirectory, "tar.exe");
            if (!File.Exists(tar))
            {
                error = Localization.F("Windows' own tar (tar.exe) is missing, so the model can't be unpacked here. Unpack {0} into the models folder with 7-Zip instead.",
                                       Path.GetFileName(archive));
                return false;
            }
            TryDeleteDir(intoDir);
            Directory.CreateDirectory(intoDir);
            var psi = new System.Diagnostics.ProcessStartInfo(tar)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                // The folders are given to tar as its working directory, never on its command line: a user name with
                // letters outside the ANSI code page (C:\Users\José…) would not survive tar's own argument decoding, and
                // the archive sits right beside the scratch folder under a name that is plain ASCII.
                WorkingDirectory = intoDir,
            };
            string relativeArchive = Path.GetDirectoryName(Path.GetFullPath(archive))
                                         .Equals(Path.GetDirectoryName(Path.GetFullPath(intoDir).TrimEnd('\\')), StringComparison.OrdinalIgnoreCase)
                ? Path.Combine("..", Path.GetFileName(archive))
                : archive;
            psi.ArgumentList.Add("-xjf");
            psi.ArgumentList.Add(relativeArchive);
            var errText = new System.Text.StringBuilder();
            using (var p = System.Diagnostics.Process.Start(psi))
            {
                if (p == null) { error = Localization.T("Windows' tar didn't start."); return false; }
                p.ErrorDataReceived += (s, e) => { if (e.Data != null) { lock (errText) { errText.AppendLine(e.Data); } } };
                p.OutputDataReceived += (s, e) => { };
                p.BeginErrorReadLine();
                p.BeginOutputReadLine();
                while (!p.WaitForExit(250))
                {
                    if (isCancelled != null && isCancelled())
                    {
                        try { p.Kill(true); } catch { }
                        try { p.WaitForExit(5000); } catch { }
                        error = Localization.T("The download was cancelled.");
                        return false;
                    }
                }
                p.WaitForExit();
                if (p.ExitCode != 0)
                {
                    string why;
                    lock (errText) { why = errText.ToString().Trim(); }
                    if (why.Length > 300) { why = why.Substring(0, 300) + "…"; }
                    error = Localization.F("Unpacking the model failed (tar exit {0}).", p.ExitCode) + (why.Length > 0 ? " " + why : "");
                    Logger.Warn("[Model] tar exit " + p.ExitCode + (why.Length > 0 ? ": " + why : ""));
                    return false;
                }
            }
            return true;
        }

        private static void TryDeleteDir(string dir)
        {
            try { if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) { Directory.Delete(dir, true); } }
            catch { }
        }

        // (The fetch itself — resumed, retried, stall-limited and cancellable — is ModelFetch.Fetch since round 62.)

        private static void TryDelete(string path)
        {
            try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); }
            catch { }
        }

        /// <summary>Base stays the default — the best speed/accuracy floor for most PCs.</summary>
        public static WhisperModelInfo Default
        {
            get
            {
                foreach (var m in Available)
                {
                    if (m.Key == "base")
                    {
                        return m;
                    }
                }
                return Available[0];
            }
        }

        /// <summary>
        /// What Tempo worked out about a model file by reading it. Produced by
        /// <see cref="WhisperModelManager.ReadFacts"/>; see there for how each field is
        /// derived and what it was verified against.
        /// </summary>
        public sealed class WhisperModelFacts
        {
            public string Path;
            public long Bytes;
            public bool Valid;
            /// <summary>Plain-English reason this file can't be used. Null when Valid.</summary>
            public string Problem;

            public int Vocab, AudioState, AudioLayers, TextLayers, Mels, RawFtype;

            public string Family = "Unknown size";
            public string Generation = "";      // "v3" or ""
            public bool IsTurbo;
            public bool IsMultilingual;
            public string Precision = "";
            public bool IsQuantised;

            public string FileName
            {
                get { try { return System.IO.Path.GetFileName(Path); } catch { return Path ?? ""; } }
            }

            public string SizeText
            {
                get
                {
                    return Bytes >= 1024L * 1024 * 1024
                        ? (Bytes / (1024.0 * 1024 * 1024)).ToString("0.00", Localization.NumberCulture) + " GB"
                        : (Bytes / (1024.0 * 1024)).ToString("0", Localization.NumberCulture) + " MB";
                }
            }

            /// <summary>"Large v3 Turbo" — the model's identity, ignoring its filename.</summary>
            public string Name
            {
                get
                {
                    // The sizes are names ("Large"); only the fallback is a phrase to translate.
                    string s = Family == "Unknown size" ? Localization.T(Family) : Family;
                    if (Generation.Length > 0) { s += " " + Generation; }
                    if (IsTurbo) { s += " Turbo"; }
                    return s;
                }
            }

            // These read in the user's language: the model dialog and the Models… menu show them as they
            // are, and every one of them was English in all six languages.
            public string LanguageText
            {
                get { return Localization.T(IsMultilingual ? "any language" : "English only"); }
            }

            /// <summary>One line for a menu: "Large v3 Turbo · any language · Q5_0 · 547 MB".</summary>
            public string Headline
            {
                get { return Name + "  ·  " + LanguageText + "  ·  " + Precision + "  ·  " + SizeText; }
            }

            /// <summary>
            /// What this model will feel like live. Said in terms of the thing the user
            /// cares about — whether captions keep up — rather than parameter counts.
            /// </summary>
            public string SpeedHint
            {
                get
                {
                    if (IsTurbo) { return Localization.T("Fast for its accuracy — the decoder is cut down, so it keeps up far better than a full Large."); }
                    switch (Family)
                    {
                        case "Tiny": return Localization.T("Instant even on weak PCs; accuracy is rough.");
                        case "Base": return Localization.T("Quick on any modern PC; decent accuracy.");
                        case "Small": return Localization.T("A good middle ground — noticeably better than Base, still real-time on most PCs.");
                        case "Medium": return Localization.T("Accurate, but needs a strong CPU or the GPU engine to stay live.");
                        case "Large": return Localization.T("The most accurate, and the heaviest — realistically needs the GPU engine for live captions.");
                        default: return Localization.T("Tempo doesn't recognise this size, so it can't predict whether it will keep up.");
                    }
                }
            }

            /// <summary>Extra note when the file is quantised — the least-understood part.</summary>
            public string PrecisionHint
            {
                get
                {
                    return IsQuantised
                        ? Localization.F("Quantised ({0}) — about a third of the size and CPU of the full model, with almost no accuracy lost.", Precision)
                        : Localization.F("Full precision ({0}) — the original weights, largest and slowest of this size.", Precision);
                }
            }
        }

        /// <summary>Folder that holds the model files (created on demand).</summary>
        public static string GetModelsDirectory()
        {
            string dir = Path.Combine(SettingsManager.GetSettingsDirectory(), "models");
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }

        public static WhisperModelInfo FindByKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return Default;
            foreach (var m in Available)
            {
                if (string.Equals(m.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    return m;
                }
            }
            return Default;
        }

        /// <summary>Full path the given model would live at (whether or not present).</summary>
        public static string PathFor(WhisperModelInfo model)
        {
            if (model == null) return null;
            return Path.Combine(GetModelsDirectory(), model.FileName);
        }

        /// <summary>
        /// Cheap validity check on a candidate model file, so a wrong pick fails HERE with
        /// a clear message instead of inside the native whisper library, where a bad file
        /// is an access violation that takes the process with it rather than an exception
        /// anything can catch.
        ///
        /// Every ggml whisper model starts with the 32-bit magic 0x67676D6C, which on disk
        /// is the byte sequence 6C 6D 67 67 — verified against the four models installed on
        /// this machine (base.en, medium.en, large-v3-turbo and its q5_0 quantisation), all
        /// of which begin with exactly those bytes. This deliberately does NOT accept GGUF
        /// ("GGUF" in ASCII): whisper.net loads ggml, and quietly taking a file it cannot
        /// read would just move the failure somewhere less explicable.
        /// </summary>
        public static bool LooksLikeModelFile(string path)
        {
            return ReadFacts(path).Valid;
        }

        /// <summary>
        /// What a ggml model file actually IS, read out of the file rather than guessed
        /// from its name.
        ///
        /// A name proves nothing — it is whatever the person who saved it typed, and a
        /// model that came from somewhere other than Tempo is exactly the case where it
        /// cannot be trusted. The header, though, carries the real shape of the network,
        /// and every field below was verified against the four models installed on this
        /// machine (base.en, medium.en, large-v3-turbo and its q5_0 quantisation):
        ///
        ///     file                          a_layer  t_layer   state   mels   ftype
        ///     ggml-base.en.bin                    6        6     512     80       1
        ///     ggml-medium.en.bin                 24       24    1024     80       1
        ///     ggml-large-v3-turbo.bin            32        4    1280    128       1
        ///     ggml-large-v3-turbo-q5_0.bin       32        4    1280    128    2008
        ///
        /// From which: n_audio_state gives the size class, n_vocab separates English-only
        /// (51864) from multilingual (51865+), n_mels of 128 marks the v3 generation, a
        /// text-layer count BELOW the audio-layer count marks a turbo model's distilled
        /// decoder, and ftype names the precision. The q5_0 file reading 2008 is what pins
        /// ftype's meaning: it is a ggml_ftype (where 8 is Q5_0), not a ggml_type (where 8
        /// would be Q8_0), plus a quantisation-version factor of 1000.
        /// </summary>
        public static WhisperModelFacts ReadFacts(string path)
        {
            var f = new WhisperModelFacts { Path = path };
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    f.Problem = "That file no longer exists.";
                    return f;
                }

                var fi = new FileInfo(path);
                f.Bytes = fi.Length;
                // Even Tiny is ~75 MB, so anything smaller is a partial or aborted download.
                if (fi.Length < 1024 * 1024)
                {
                    f.Problem = "The file is far too small to be a speech model — it looks like " +
                                "an interrupted download.";
                    return f;
                }

                using (var fs = File.OpenRead(path))
                using (var br = new BinaryReader(fs))
                {
                    var head = br.ReadBytes(4);
                    if (head.Length != 4 ||
                        head[0] != 0x6C || head[1] != 0x6D || head[2] != 0x67 || head[3] != 0x67)
                    {
                        f.Problem = "This isn't a ggml speech model. Tempo needs the .bin files " +
                                    "whisper.cpp uses — a GGUF file or an archive won't load.";
                        return f;
                    }

                    f.Vocab = br.ReadInt32();
                    br.ReadInt32();                    // n_audio_ctx
                    f.AudioState = br.ReadInt32();
                    br.ReadInt32();                    // n_audio_head
                    f.AudioLayers = br.ReadInt32();
                    br.ReadInt32();                    // n_text_ctx
                    br.ReadInt32();                    // n_text_state
                    br.ReadInt32();                    // n_text_head
                    f.TextLayers = br.ReadInt32();
                    f.Mels = br.ReadInt32();
                    f.RawFtype = br.ReadInt32();
                }

                f.Family = FamilyFor(f.AudioState);
                f.IsMultilingual = f.Vocab >= 51865;
                f.IsTurbo = f.TextLayers > 0 && f.TextLayers < f.AudioLayers;
                f.Generation = f.Mels >= 128 ? "v3" : "";
                f.Precision = PrecisionName(f.RawFtype % 1000);
                f.IsQuantised = (f.RawFtype % 1000) > 1;
                f.Valid = true;
                return f;
            }
            catch (Exception ex)
            {
                f.Problem = "That file couldn't be read (" + ex.Message + ").";
                return f;
            }
        }

        private static string FamilyFor(int audioState)
        {
            switch (audioState)
            {
                case 384: return "Tiny";
                case 512: return "Base";
                case 768: return "Small";
                case 1024: return "Medium";
                case 1280: return "Large";
                default: return "Unknown size";
            }
        }

        /// <summary>
        /// ggml_ftype → a name people recognise. Confirmed by the q5_0 model on this
        /// machine reporting 2008 (version 2, ftype 8): in ggml_ftype, 8 is Q5_0.
        /// </summary>
        private static string PrecisionName(int ftype)
        {
            switch (ftype)
            {
                case 0: return "F32";
                case 1: return "F16";
                case 2: return "Q4_0";
                case 3: return "Q4_1";
                case 4: return "Q4_1/F16";
                case 7: return "Q8_0";
                case 8: return "Q5_0";
                case 9: return "Q5_1";
                case 10: return "Q2_K";
                case 11: return "Q3_K";
                case 12: return "Q4_K";
                case 13: return "Q5_K";
                case 14: return "Q6_K";
                default: return "type " + ftype;
            }
        }

        /// <summary>
        /// Model files sitting in the models folder that are NOT one of the known
        /// downloads. Tempo has always offered an "Open models folder" button, which
        /// invites people to put files there — but nothing ever read anything except the
        /// fourteen exact filenames in <see cref="Available"/>. A model copied over from
        /// whisper.cpp, a quantisation with a different suffix, a fine-tune, or simply a
        /// renamed file was invisible, and Tempo would report that no model was installed
        /// while sitting in a folder containing one.
        /// </summary>
        public static List<string> DiscoverExtraModelFiles()
        {
            var found = new List<string>();
            try
            {
                var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var m in Available) { known.Add(m.FileName); }

                foreach (string p in Directory.GetFiles(GetModelsDirectory(), "*.bin"))
                {
                    if (known.Contains(Path.GetFileName(p))) { continue; }
                    if (LooksLikeModelFile(p)) { found.Add(p); }
                }
                found.Sort(StringComparer.OrdinalIgnoreCase);
            }
            catch { }
            return found;
        }

        /// <summary>
        /// The human-browsable page for the SAME repository the built-in downloads come
        /// from. Derived from <see cref="Repo"/> rather than written out again, so the
        /// link Tempo sends people to can never drift from the one it downloads from —
        /// which is exactly how a "get more models" link ends up pointing somewhere
        /// abandoned, and how someone ends up downloading a file that will not load.
        /// </summary>
        public static string OfficialModelsPageUrl
        {
            get { return Repo.Replace("/resolve/main/", "/tree/main"); }
        }

        /// <summary>
        /// Folders where OTHER speech apps keep their ggml models, plus Downloads.
        ///
        /// Someone who already has a model rarely knows the path to it: it was put there
        /// by Subtitle Edit or whisper.cpp, or it is one of forty things in Downloads.
        /// Telling them to "browse for the file" assumes the one piece of knowledge they
        /// are missing, so Tempo looks in the handful of places it is actually likely to
        /// be. Deliberately a SHALLOW, fixed list — never a disk sweep, which would be
        /// slow, surprising, and would read folders that are none of Tempo's business.
        /// </summary>
        private static IEnumerable<string> ModelSearchFolders()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

            yield return Path.Combine(home, "Downloads");
            yield return Path.Combine(roaming, "Subtitle Edit", "Whisper", "Purfview-Whisper-Faster");
            yield return Path.Combine(roaming, "Subtitle Edit", "Whisper", "whispercpp");
            yield return Path.Combine(roaming, "Subtitle Edit", "Whisper");
            yield return Path.Combine(local, "Programs", "Subtitle Edit", "Whisper");
            yield return Path.Combine(local, "Buzz", "models");
            yield return Path.Combine(home, ".cache", "whisper");
            yield return Path.Combine(home, ".cache", "whisper.cpp");
            yield return Path.Combine(home, "whisper.cpp", "models");
            yield return Path.Combine(progFiles, "whisper.cpp", "models");
        }

        /// <summary>
        /// Valid ggml models sitting somewhere else on this PC. Each candidate is verified
        /// by reading its header, so a stray .bin that happens to share the extension is
        /// never offered. Capped, because this feeds a menu.
        /// </summary>
        public static List<string> FindModelsElsewhere(int max = 12)
        {
            var found = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string ownFolder = GetModelsDirectory();

            foreach (string dir in ModelSearchFolders())
            {
                if (found.Count >= max) { break; }
                try
                {
                    if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) { continue; }
                    // Already covered by DiscoverExtraModelFiles — don't list it twice.
                    if (string.Equals(Path.GetFullPath(dir).TrimEnd('\\'),
                                      Path.GetFullPath(ownFolder).TrimEnd('\\'),
                                      StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    foreach (string p in Directory.GetFiles(dir, "*.bin"))
                    {
                        if (found.Count >= max) { break; }
                        if (!seen.Add(Path.GetFullPath(p))) { continue; }
                        if (LooksLikeModelFile(p)) { found.Add(p); }
                    }
                }
                catch
                {
                    // A folder we can't read is simply not a place a model was found.
                }
            }
            return found;
        }

        /// <summary>"ggml-my-finetune.bin (1,463 MB)" — for menus and status lines.</summary>
        public static string DescribeModelFile(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                return fi.Name + "  (" + (fi.Length / (1024 * 1024)).ToString("N0", Localization.NumberCulture) + " MB)";
            }
            catch { return path ?? ""; }
        }

        /// <summary>Whether the given model's file is present on disk.</summary>
        public static bool IsInstalled(WhisperModelInfo model)
        {
            try
            {
                string p = PathFor(model);
                if (string.IsNullOrEmpty(p)) { return false; }
                // A streaming model is a folder: installed when all its files are there.
                if (model.IsStreaming) { return NemotronStreaming.IsModelDir(p); }
                return File.Exists(p) && new FileInfo(p).Length > 1024;
            }
            catch { return false; }
        }

        /// <summary>
        /// Returns the path to the best installed model, preferring the requested
        /// key and falling back to any other installed model. Null if none are
        /// installed (the caller then tells the user to install one).
        /// </summary>
        public static string ResolveInstalledPath(string preferredKey)
        {
            var preferred = FindByKey(preferredKey);
            if (IsInstalled(preferred))
            {
                return PathFor(preferred);
            }
            foreach (var m in Available)
            {
                if (IsInstalled(m))
                {
                    return PathFor(m);
                }
            }

            // Last resort: a model file the user put in the folder themselves. Reaching
            // here means none of the known downloads is present, and the alternative is
            // telling someone no model is installed while a perfectly good one sits in the
            // folder Tempo's own button just opened for them.
            foreach (string extra in DiscoverExtraModelFiles())
            {
                Logger.Info("[Captions] using a model found in the models folder: " + Path.GetFileName(extra));
                return extra;
            }
            return null;
        }
    }
}

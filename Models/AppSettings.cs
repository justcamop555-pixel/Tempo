using System;

namespace AutoClicker.Models
{
    /// <summary>
    /// Global application settings, persisted to disk between runs. Distinct from
    /// <see cref="ClickProfile"/>, which holds the clicking configuration.
    /// </summary>
    public sealed class AppSettings
    {
        /// <summary>
        /// Fields this build does not know, kept and written back untouched.
        ///
        /// They come from a NEWER Tempo sharing this data folder — a portable copy still lying around
        /// after installing, or a version someone went back to. System.Text.Json drops unknown fields on
        /// load, so an older copy used to erase every setting a newer one had added simply by saving. The
        /// same bag is on every model that is saved to disk. This build never reads it.
        /// </summary>
        [System.Text.Json.Serialization.JsonExtensionData]
        public System.Collections.Generic.Dictionary<string, System.Text.Json.JsonElement> UnknownFields { get; set; }

        // ── Appearance ────────────────────────────────────────────────────────
        public ThemeKind Theme { get; set; } = ThemeKind.Dark;

        /// <summary>
        /// When true, Tempo follows Windows' light/dark app mode (Dark when Windows is
        /// dark, Light when it's light) and updates live, ignoring the manual Theme
        /// pick. A custom accent still applies on top.
        /// </summary>
        public bool FollowSystemTheme { get; set; } = false;

        /// <summary>When true, <see cref="CustomAccentArgb"/> overrides the theme accent.</summary>
        public bool CustomAccentEnabled { get; set; } = false;

        /// <summary>ARGB of the user's custom accent colour.</summary>
        public int CustomAccentArgb { get; set; } = unchecked((int)0xFF7C5CFF);
        public bool StartMinimizedToTray { get; set; } = false;
        public bool MinimizeToTrayOnClose { get; set; } = true;
        /// <summary>
        /// Routine "here's what just happened" notifications — minimised to tray, run
        /// finished, captions started, a device came back, and so on.
        ///
        /// OFF for a fresh install. A brand-new user has not asked to be told about any
        /// of this, and a clicker that starts talking the moment it is installed reads as
        /// noise rather than helpfulness; it is opt-in under Settings → Notifications.
        /// This only changes the DEFAULT: anyone who already has a settings file keeps
        /// whatever they chose, because the value is written there explicitly.
        ///
        /// Messages a user genuinely must see are deliberately NOT gated on this — the
        /// first close-to-tray still explains where the window went, or Tempo would look
        /// like it had quit.
        /// </summary>
        public bool ShowTrayNotifications { get; set; } = false;

        // ── Custom notification pop-ups ──────────────────────────────────────────
        /// <summary>
        /// Show Tempo's own notifications as animated pop-up cards in a screen
        /// corner instead of the plain grey Windows balloon tips — and use that
        /// same style for any mirrored Windows notifications. Master switch for
        /// the custom notification UI; when off, Tempo falls back to tray balloons.
        /// </summary>
        public bool CustomNotifications { get; set; } = true;

        /// <summary>
        /// Whether an animated custom logo (a GIF) plays in the title bar, the taskbar,
        /// the tray and the header, or is shown as a still first frame.
        ///
        /// On by default: someone who chooses an animated logo has already said what they
        /// want. The switch exists because an icon that moves in the corner of the eye is
        /// exactly the kind of thing that is delightful to one person and distracting to
        /// the next, and because it is the honest off-ramp for anyone who would otherwise
        /// have to convert their logo to a PNG to make it stop.
        /// </summary>
        public bool AnimateCustomLogo { get; set; } = true;

        /// <summary>
        /// Playback speed for an animated logo, as a percentage of the file's own frame
        /// delays. 100 plays it exactly as authored.
        ///
        /// Worth having because a logo GIF is authored for a web page, not for a 16px tray
        /// icon: the same timing that reads well at 400px is often a blur at icon size, and
        /// a slow ambient loop can be too sleepy to notice. Clamped in AnimatedLogo, which
        /// also re-applies its frame-rate floor after scaling.
        /// </summary>
        public int LogoAnimationSpeed { get; set; } = 100;

        /// <summary>
        /// Pre-compensate the theme's surface colours when Windows HDR is tone-mapping
        /// Tempo's output, so dark themes stop looking milky.
        ///
        /// On by default, but it only does anything when a display actually has HDR
        /// switched on — on an SDR machine the setting is inert, so defaulting it on costs
        /// those users nothing and saves everyone else from hunting for it.
        /// </summary>
        public bool CompensateForHdr { get; set; } = true;

        /// <summary>
        /// The newest crash report the user has already been told about (UTC, ISO 8601).
        ///
        /// Crash reports have always been written to disk, but only a UI-thread crash ever
        /// showed a dialog — a background-thread one wrote the file in silence, and NOTHING
        /// mentioned it on the next launch. Six real reports had accumulated unnoticed on
        /// the machine this was written for. This watermark is what lets Tempo say "that
        /// happened" exactly once per report instead of never, or every launch.
        /// </summary>
        public string LastCrashAcknowledgedUtc { get; set; } = "";

        /// <summary>
        /// The user answered "no" to installing a portable copy of Tempo, so the offer is not
        /// repeated at every launch; the Settings button stays available either way. Machine
        /// state, not a preference: a settings file imported from another PC says nothing about
        /// whether the copy running HERE should be installed.
        /// </summary>
        public bool InstallOfferDeclined { get; set; } = false;

        /// <summary>
        /// Capture OTHER apps' Windows notifications and re-show them in Tempo's
        /// style. Requires Windows to grant notification-listener access (asked
        /// once); availability depends on the Windows build. Off by default.
        /// </summary>
        public bool MirrorWindowsNotifications { get; set; } = false;

        /// <summary>
        /// After mirroring a Windows notification into a Tempo card, also remove it
        /// from the Windows Action Center so the same message isn't kept twice.
        /// </summary>
        public bool MirrorClearFromActionCenter { get; set; } = false;

        /// <summary>
        /// Apps whose notifications are NOT mirrored, by display name.
        ///
        /// Mirroring is all-or-nothing otherwise, and one chatty app is all it takes to
        /// make the whole feature unusable — the choice was "put up with it" or "turn
        /// mirroring off". Muting is per app and reversible: right-click that app's card,
        /// or Settings → Notifications → Muted apps. A muted notification is still written
        /// to the history with the reason, so nothing disappears without a trace.
        /// </summary>
        public System.Collections.Generic.List<string> MirrorMutedApps { get; set; }
            = new System.Collections.Generic.List<string>();

        /// <summary>Corner the pop-up stack grows from: 0 top-right, 1 top-left,
        /// 2 bottom-right, 3 bottom-left.</summary>
        public int NotificationCorner { get; set; } = 0;

        /// <summary>Seconds each pop-up stays before it auto-dismisses (2–20).</summary>
        public int NotificationDurationSeconds { get; set; } = 5;

        /// <summary>
        /// Pop a Tempo card showing the picture the moment an image is copied to the
        /// clipboard (a screenshot via Snip/PrintScreen, an image copied from a page).
        /// A real photo notification — reads the clipboard image locally, nothing leaves
        /// the PC. Opt-in because it watches the clipboard for images.
        /// </summary>
        public bool NotifyOnClipboardImage { get; set; } = false;

        /// <summary>
        /// Draw the ✕ on notification cards. Off = a cleaner card; it still dismisses on
        /// click and still auto-closes, so nothing becomes unreachable.
        /// </summary>
        public bool NotificationShowClose { get; set; } = true;

        /// <summary>
        /// Check on every start that Tempo.exe is still the file that was installed,
        /// and say so if it is not. Costs one background hash of the exe (~120 ms off
        /// the UI thread) and nothing else; nothing is sent anywhere.
        /// </summary>
        public bool IntegrityCheckEnabled { get; set; } = true;

        // The fingerprint of the executable as it was the first time this version ran.
        // Version is stored alongside the hash so an ordinary update re-records the
        // fingerprint instead of being reported as tampering.
        public string IntegrityBaselineHash { get; set; } = "";
        public string IntegrityBaselineVersion { get; set; } = "";
        public long IntegrityBaselineSize { get; set; } = 0;
        public string IntegrityBaselineUtc { get; set; } = "";

        /// <summary>
        /// Which BUILD the baseline was taken from ("260903-0217"), or "" for a baseline
        /// recorded before build IDs existed.
        ///
        /// The version alone cannot identify a build — every test build of 1.0.320 calls
        /// itself 1.0.320 — so when the hash stops matching, this is what turns "the file
        /// was replaced or edited" into a sentence naming which build you had and which
        /// you have now.
        /// </summary>
        public string IntegrityBaselineBuild { get; set; } = "";

        // The exact file GitHub has confirmed as the published build. Remembered so the
        // question is asked once per distinct executable rather than once per launch —
        // the answer cannot change while the bytes do not.
        public string IntegrityVerifiedHash { get; set; } = "";
        public string IntegrityVerifiedUtc { get; set; } = "";

        /// <summary>
        /// The last verdict the user was warned about, so one damaged install does not
        /// pop the same card at every launch. Cleared when the verdict changes.
        /// </summary>
        public string IntegrityLastWarned { get; set; } = "";

        // Set once the very first time the app hides to the tray, so the one-time
        // "where did the window go" intro is shown exactly once.
        public bool HasShownTrayIntro { get; set; } = false;
        public bool AlwaysOnTop { get; set; } = false;

        /// <summary>Register the app to launch when the user signs in to Windows.</summary>
        public bool LaunchAtStartup { get; set; } = false;

        /// <summary>
        /// When Windows starts Tempo at sign-in, open its window instead of starting quietly in
        /// the tray. Only the sign-in launch: a launch the user makes follows StartMinimizedToTray.
        /// </summary>
        public bool OpenWindowAtSignIn { get; set; } = false;

        /// <summary>Automatically hide the window to the tray when clicking starts.</summary>
        public bool HideWhenClicking { get; set; } = false;

        /// <summary>Check for a newer Tempo version when the app starts.</summary>
        public bool CheckForUpdatesOnLaunch { get; set; } = true;

        /// <summary>When the last update check ran (UTC); used to throttle launch checks.</summary>
        public DateTime? LastUpdateCheckUtc { get; set; }

        /// <summary>A version the user chose to skip; the launch check won't nag about it.</summary>
        public string SkippedUpdateVersion { get; set; } = "";

        /// <summary>
        /// Ask Roblox, every couple of hours while Roblox is installed, whether it has released a newer client than the
        /// one on this PC — and say so, with the choice of when to update. It asks the same public address Roblox's own
        /// client asks; nothing about the user or their accounts goes with it.
        /// </summary>
        public bool CheckRobloxUpdates { get; set; } = true;

        /// <summary>
        /// Name the Roblox game being played: Tempo reads which game each client is in from Roblox's own log on this PC,
        /// and asks Roblox for that game's NAME — one public request per game, carrying only the game's number. Off,
        /// the game is still known by its number; nothing goes online for it.
        /// </summary>
        public bool RobloxGameNames { get; set; } = true;

        /// <summary>When Roblox's version list last answered (UTC) — the next automatic check counts from it.</summary>
        public DateTime? LastRobloxCheckUtc { get; set; }

        /// <summary>What that answer said: the released version and its folder…</summary>
        public string RobloxReleaseVersion { get; set; } = "";
        public string RobloxReleaseFolder { get; set; } = "";

        /// <summary>…and a newer build Roblox had uploaded but not released ("" for none), with when it was uploaded.</summary>
        public string RobloxUpcomingVersion { get; set; } = "";
        public DateTime? RobloxUpcomingUtc { get; set; }

        /// <summary>"Keep this version": the Roblox release the user chose not to be reminded about.</summary>
        public string RobloxSkippedVersion { get; set; } = "";

        /// <summary>"Later": the Roblox release to stay quiet about, and until when (UTC).</summary>
        public string RobloxLaterVersion { get; set; } = "";
        public DateTime? RobloxLaterUntilUtc { get; set; }

        /// <summary>Best clicks-per-second ever recorded in the CPS test.</summary>
        public double CpsTestBest { get; set; } = 0;

        /// <summary>
        /// The CPS test's best for each input and length, keyed "left-10", "right-5", "space-30": a
        /// 5-second spacebar burst and a 30-second click test are not the same contest, and one best
        /// for all of them meant a short test's record could never be beaten in a long one.
        /// <see cref="CpsTestBest"/> stays the best of them all.
        /// </summary>
        public System.Collections.Generic.Dictionary<string, double> CpsTestBests { get; set; }
            = new System.Collections.Generic.Dictionary<string, double>(System.StringComparer.OrdinalIgnoreCase);

        /// <summary>When false, Tempo writes nothing to its on-disk log (privacy).</summary>
        public bool WriteLogFile { get; set; } = true;

        /// <summary>
        /// When false, finished runs are not written to the session history and the
        /// lifetime totals are left untouched — Tempo keeps no record of your activity.
        /// </summary>
        public bool RecordSessionHistory { get; set; } = true;

        /// <summary>Show a small on-screen overlay while the clicker is running.</summary>
        public bool ShowClickingIndicator { get; set; } = true;

        /// <summary>Chime + tray notice when a fixed-count/duration run finishes on its own.</summary>
        public bool NotifyOnRepeatFinish { get; set; } = false;

        /// <summary>How the user last sent a bug report (chooser pre-selects it).</summary>
        public string LastBugReportChannel { get; set; } = "";

        /// <summary>While hidden in the tray AND idle, pause global hotkeys and the
        /// cursor trail so a forgotten Tempo can't start clicking invisibly.</summary>
        public bool TraySleepEnabled { get; set; } = true;

        // OfficialSourceNoticeShown was removed. It gated the official-source notice to
        // the first run; that notice now shows once per LAUNCH by request (see
        // MainForm.MaybeShowOfficialSourceNotice), so nothing has read or written the
        // flag since. Old files keep the key harmlessly — deserialisation ignores what
        // it does not know.

        /// <summary>
        /// SPIKE ONLY — renders the Settings tab as HTML in WebView2 instead of WinForms.
        ///
        /// Deliberately has no switch in the UI: this is a measurement, not a supported
        /// way to run Tempo, and a setting people can find is a setting people will turn
        /// on. Edit settings.json by hand to try it. See UI/WebSettingsHost.cs.
        /// </summary>
        public bool ExperimentalWebUi { get; set; } = false;

        /// <summary>
        /// A specific python.exe to run script steps with; "" decides automatically.
        ///
        /// Point this at a virtual environment when a script needs packages that are not
        /// in the system Python — the usual cause of "my script does nothing".
        /// </summary>
        public string PythonInterpreterPath { get; set; } = "";

        /// <summary>Show Tempo's own caption overlay bar when Live Captions is toggled on.</summary>
        public bool CaptionOverlayEnabled { get; set; } = true;

        /// <summary>
        /// Which engine produces the caption text. Windows uses Windows 11 Live
        /// Captions (mirrored into Tempo's bar); Tempo uses Tempo's own offline
        /// Whisper engine. Either way the text is shown in Tempo's overlay.
        /// </summary>
        public CaptionSource CaptionSource { get; set; } = CaptionSource.Auto;

        /// <summary>
        /// How many lines of caption text the bar keeps on screen.
        ///
        /// The bar used to hold three, and everything older was dropped — so a phrase
        /// survived only a few seconds before the next one pushed it off, and anyone who
        /// glanced away had lost it. More lines means the last thing said is still there
        /// to read back. Six by default; 1–12 allowed, because a taller bar covers more
        /// of what's underneath and that trade is the user's to make.
        /// </summary>
        public int CaptionMaxLines { get; set; } = 6;

        /// <summary>Whisper model key for Tempo's own engine (e.g. "base", "small").</summary>
        public string CaptionModelKey { get; set; } = "base";

        /// <summary>
        /// Absolute path to a speech model file living ANYWHERE on disk, used instead of
        /// the built-in downloads. Empty (the default) means "use CaptionModelKey".
        ///
        /// Whisper models are big — large-v3 is about 3 GB — and people who already run
        /// whisper.cpp, Subtitle Edit, Buzz or their own fine-tune usually have one on a
        /// drive somewhere. Making Tempo the only app that needs its own copy is a real
        /// cost, so it can point at an existing file instead of duplicating it.
        /// </summary>
        public string CaptionCustomModelPath { get; set; } = "";

        /// <summary>
        /// Transient hand-over flag: captions were running when Tempo restarted itself
        /// to apply a caption setting, so the next launch should switch them back on.
        /// Written just before a restart and cleared by the launch that consumes it —
        /// never something the user sets.
        /// </summary>
        public bool CaptionResumeAfterRestart { get; set; } = false;

        /// <summary>
        /// The language to transcribe in: "auto" to detect it, or a Whisper language
        /// code ("en", "es", "ja", …) to pin it for the session.
        ///
        /// Auto-detection re-runs per chunk until it settles, and on noisy audio —
        /// gunfire, music, a game mix — it may never settle, so the language readout
        /// sits on "auto-detect" indefinitely and every chunk pays the detection cost.
        /// Pinning skips detection entirely: faster, steadier, and it can't wander into
        /// the wrong language on one bad chunk. Most people watch content in one
        /// language, so this is usually the better setting.
        /// </summary>
        public string CaptionLanguage { get; set; } = "auto";

        /// <summary>
        /// The spoken language the last detecting session settled on ("en", "es", …; null before any), so the next start
        /// of Tempo begins in it instead of detecting from nothing — 7 to 60 s on the user's PC, every chunk of it slower
        /// (round 30). The first speech is still checked against it where that check is quick (the GPU, the small models),
        /// and a different language moves the lock. Not a choice in Settings; Reset to defaults clears it.
        /// </summary>
        public string CaptionLastLanguage { get; set; }

        /// <summary>
        /// Prefix caption lines with "Speaker 1:", "Speaker 2:" ... based on
        /// pause-detected speaker turns (see Utils.SpeakerTurnLabeler), sharpened by
        /// on-device voice matching (Utils.VoiceProfiler) when audio is available.
        /// </summary>
        public bool CaptionSpeakerTurns { get; set; } = true;

        /// <summary>
        /// Start captions automatically when a video site (YouTube, TikTok, Twitch,
        /// Netflix, ...) or a game (Roblox, COD, Rainbow Six, ...) is in the
        /// foreground with audio playing (see Utils.MediaDetector).
        ///
        /// OFF for a fresh install (it used to be on). The detector runs from the very first
        /// launch, so a brand-new user who had never opened the Captions tab got a caption bar
        /// over the first video or game they played — plus the CPU cost of transcribing, and a
        /// speech-pack download on first use — without having asked for any of it. Captions are
        /// one click or hotkey away; having them switch on by themselves is an opt-in. This only
        /// changes the default: an existing settings file keeps the value written in it.
        /// </summary>
        public bool CaptionAutoStart { get; set; } = false;

        // ── Camera-relative movement (see Engine/CameraRelativeMovement) ────────

        /// <summary>
        /// Turn the movement system on as soon as Tempo starts. Off by default: it
        /// takes over W/A/S/D system-wide, which is not something to switch on behind
        /// the user's back. The hotkey is the normal way to arm it.
        /// </summary>
        public bool MovementEnabled { get; set; } = false;

        /// <summary>0 = World-locked (re-mixes keys as the camera turns), 1 = Camera-relative pass-through.</summary>
        public int MovementFrame { get; set; } = 0;

        /// <summary>
        /// Degrees of in-game camera yaw per unit of raw mouse movement. THE value
        /// that must match your game — use the calibration button, don't guess.
        /// </summary>
        public double MovementDegreesPerCount { get; set; } = 0.06;

        /// <summary>Direction smoothing time constant, seconds. 0 = instant (no added latency).</summary>
        public double MovementTurnSmoothing { get; set; } = 0.0;

        /// <summary>Degrees past a sector boundary before the key combo flips (anti-jitter).</summary>
        public double MovementHysteresisDegrees { get; set; } = 8.0;

        /// <summary>Movement update rate in Hz.</summary>
        public int MovementUpdateHz { get; set; } = 120;

        /// <summary>Radial gamepad stick deadzone, 0..1.</summary>
        public double MovementStickDeadzone { get; set; } = 0.20;

        /// <summary>Camera yaw speed at full right-stick deflection, degrees/second.</summary>
        public double MovementGamepadYawDps { get; set; } = 220.0;

        /// <summary>
        /// Which mouse movement counts as turning the camera: 0 = only while the game hides or holds
        /// the pointer (Roblox turns its camera only then; otherwise the mouse moves a pointer),
        /// 1 = every movement (Engine.MovementTurnDetection).
        /// </summary>
        public int MovementTurnDetection { get; set; } = 0;

        /// <summary>Pulse the keys to aim between the 8 directions W/A/S/D can make (Engine.MovementTuning.FineSteering).</summary>
        public bool MovementFineSteering { get; set; } = false;

        /// <summary>
        /// One-time notice shown when a portable copy runs as Tempo.exe — Discord takes a program
        /// by that name for the Steam game "Tempo". A new name on purpose: the old notice
        /// (DiscordPathHintShown, still in older settings files) advised renaming the FOLDER,
        /// which does not stop the match, and its flag must not hide the corrected advice.
        /// </summary>
        public bool DiscordNameHintShown { get; set; } = false;

        /// <summary>
        /// One-time notice before speaker labels are first used, explaining the
        /// "Speaker 1/2" numbers are AI guesses that make plenty of mistakes.
        /// </summary>
        public bool SpeakerLabelsNoticeShown { get; set; } = false;

        /// <summary>
        /// Use the OS's on-device face detector to watch the foreground video and
        /// attribute speech to the face whose mouth is moving (experimental; feeds
        /// the speaker labels; see Utils.FaceSpeakerAnalyzer).
        /// </summary>
        public bool CaptionFaceAnalysis { get; set; } = false;

        /// <summary>
        /// Save each caption session's transcript (with timestamps) to
        /// %LOCALAPPDATA%\AutoClicker\transcripts when captions turn off.
        /// Off by default — it writes spoken content to disk.
        /// </summary>
        public bool CaptionSaveTranscripts { get; set; } = false;

        /// <summary>
        /// Show the "♪ YouTube ·" audio-source name on the caption bar. Some users
        /// want to know where the sound comes from; others find it clutter — their
        /// choice. On by default (the long-standing behaviour).
        /// </summary>
        public bool CaptionShowSourceTag { get; set; } = true;

        /// <summary>
        /// The user asked for the GPU (Vulkan) speech engine: used even on an integrated GPU. Applies when the engine
        /// next loads (restart Tempo). Without it the engine still runs on the GPU by itself when this PC has a discrete
        /// graphics card (since 2026-11-15, see <see cref="CaptionCpuOnly"/>): the CPU engine ran the large models 6×
        /// slower than real time on the user's PC, beside an idle RTX 5060, and dropped most of what was said.
        /// </summary>
        public bool CaptionTryGpu { get; set; } = false;

        /// <summary>
        /// The user turned the GPU speech engine OFF: captions stay on the processor even with a graphics card.
        /// Also set by Tempo after the GPU engine stopped Tempo twice while starting (<see cref="CaptionGpuCrashes"/>).
        /// </summary>
        public bool CaptionCpuOnly { get; set; } = false;

        /// <summary>Times the GPU speech engine has stopped Tempo while starting (CaptionCrashGuard); two turn it off.</summary>
        public int CaptionGpuCrashes { get; set; } = 0;

        /// <summary>
        /// The chosen model this PC has proven too slow for live audio on one engine ("gpu"/"cpu"), and the faster model the
        /// ladder moved to then: the next start goes straight to that one instead of losing the first half-minute of speech
        /// finding out again (2026-11-15: Large v3 on the RTX 5060). The saved choice is untouched; stepping back up to it
        /// when there is room again (OnTempoEngineHeadroom) clears this.
        /// </summary>
        public string CaptionSlowModelKey { get; set; } = "";
        public string CaptionSlowModelEngine { get; set; } = "";
        public string CaptionSlowModelFallback { get; set; } = "";

        /// <summary>
        /// How many times slower than the speech <see cref="CaptionSlowModelKey"/> decoded then (0 = not recorded): the next
        /// start chooses its fallback again from it, by the ladder of the day — a record from before round 25 named Medium
        /// (English-only) for Large v3 on the GPU, where the ladder now takes Large Turbo.
        /// </summary>
        public double CaptionSlowModelPace { get; set; } = 0;

        /// <summary>
        /// Skip captioning the user's OWN voice when it comes back through the
        /// speakers (mic sidetone, "Listen to this device", voice-chat monitoring).
        /// Uses a lightweight local mic-envelope monitor — the mic-in-use indicator
        /// will show while captions run, which is why this is opt-in.
        /// </summary>
        public bool CaptionFilterOwnVoice { get; set; } = false;

        /// <summary>
        /// Caption song lyrics: let music through to the speech engine. Off by default, when
        /// Tempo's voice detection (Silero VAD) skips sound with no voice in it — music, a fan,
        /// gunfire — because that is where Whisper invents words; singing can count as "no
        /// voice" too. On, everything with sound is transcribed, lyrics included, and
        /// instrumental music can bring stray invented words back. Applies at once.
        /// </summary>
        public bool CaptionLyrics { get; set; } = false;

        /// <summary>
        /// Hear only the app that's playing (round 27, 2026-11-15): captions of system audio listen to the app making the
        /// sound — the one the caption bar names — and leave other apps' sounds out (notification pings, music, a game in
        /// the background), so they can't break into the words. On by default. Needs Windows 10 build 20348 or Windows 11;
        /// older Windows always hears every app. Applies at once.
        /// </summary>
        public bool CaptionOnlyPlayingApp { get; set; } = true;

        /// <summary>
        /// Endpoint id of the SPEAKER captions listen through (loopback). Empty =
        /// follow Windows' default output, the long-standing behaviour. Only
        /// meaningful on PCs with more than one playback device.
        /// </summary>
        public string CaptionSpeakerDeviceId { get; set; } = "";

        /// <summary>
        /// Endpoint id of the MICROPHONE used when captions listen to a mic.
        /// Empty = Windows' default input.
        /// </summary>
        public string CaptionMicDeviceId { get; set; } = "";

        /// <summary>
        /// What Tempo's own engine listens to: 0 = Auto (system audio, or mic if no
        /// speaker), 1 = System audio, 2 = Microphone.
        /// </summary>
        public int CaptionCaptureMode { get; set; } = 0;

        /// <summary>Caption overlay text size in points (10-48).</summary>
        public int CaptionFontSize { get; set; } = 20;

        /// <summary>Caption overlay text opacity, 10-100 (background stays transparent). Default 50%.</summary>
        public int CaptionOpacity { get; set; } = 50;

        /// <summary>Caption overlay font family name.</summary>
        public string CaptionFontFamily { get; set; } = "Segoe UI";

        /// <summary>Use a fixed caption colour (true) instead of the theme text colour.</summary>
        public bool CaptionUseCustomColor { get; set; } = true;

        /// <summary>Draw the rounded background panel behind captions (false = text only).</summary>
        public bool CaptionShowBackground { get; set; } = true;

        /// <summary>
        /// How big the background panel is (round 40, "need small or medium than big"): 0 = Small — it hugs the words;
        /// 1 = Medium (default) — a calm, steady width, only as tall as the lines shown; 2 = Large — the whole bar, as
        /// it always was (80 % of the screen wide and every kept line tall, even for one line of words).
        /// </summary>
        public int CaptionPanelSize { get; set; } = 1;

        /// <summary>Caption colour as an ARGB int. Default = bright amber/yellow.</summary>
        public int CaptionColorArgb { get; set; } = unchecked((int)0xFFF4BF4F);

        /// <summary>
        /// Saved live-caption bar position. X AND Y both -1 means "use default (bottom centre)"; one
        /// negative coordinate on its own is a real place — a monitor left of or above the main one.
        /// </summary>
        public int CaptionBarX { get; set; } = -1;
        public int CaptionBarY { get; set; } = -1;

        /// <summary>Saved history overlay position; X and Y both -1 means "use default (top left)".</summary>
        public int CaptionHistoryX { get; set; } = -1;
        public int CaptionHistoryY { get; set; } = -1;

        /// <summary>
        /// The history overlay's size once the user has resized it in move mode, in 96-DPI pixels;
        /// -1 means "follow the caption font" (42% of the screen wide, seven lines tall).
        /// </summary>
        public int CaptionHistoryWidth { get; set; } = -1;
        public int CaptionHistoryHeight { get; set; } = -1;

        /// <summary>Fun: draw a colourful trail following the mouse cursor.</summary>
        public bool CursorTrailEnabled { get; set; } = false;

        /// <summary>Minimise the window automatically while recording a macro.</summary>
        public bool MinimizeWhileRecording { get; set; } = true;

        /// <summary>
        /// While a click run or macro is playing, ignore Tempo's OWN injected input when it
        /// lands on Tempo's own window, so a run cannot operate the interface that controls it.
        ///
        /// This overlaps with <see cref="MinimizeWhileRecording"/> on purpose but does not
        /// replace it: minimising only covers macros, only when a stop hotkey is bound, and
        /// the clicker never minimises at all. Real clicks and keys are never affected either
        /// way, so Stop always stays reachable. On by default; off restores the pre-1.0.318
        /// behaviour for anyone who deliberately automates Tempo's own UI.
        /// </summary>
        public bool IgnoreOwnWindowWhileRunning { get; set; } = true;

        /// <summary>
        /// While the clicker runs or a macro plays or records, hold back Windows' own shortcuts — the
        /// Windows key (Start) and Win+anything, Ctrl+Esc, and the Sticky / Filter / Toggle Keys
        /// questions — so only Tempo's keybinds act (Native/ShortcutGuard). Alt+Tab, Ctrl+Shift+Esc and
        /// Tempo's own hotkeys are never held back. Recordings leave those shortcuts out too.
        /// </summary>
        public bool GuardWindowsShortcuts { get; set; } = true;

        /// <summary>Capture mouse movement when recording a macro (Macros tab checkbox).</summary>
        public bool RecordMacroMovements { get; set; } = true;

        /// <summary>
        /// Record that movement as camera turns — how far the mouse moved, from raw input —
        /// instead of where the pointer was ("…as camera turns (games)" on the Macros tab).
        /// Off by default: positions are what clicking on screens and menus needs.
        /// </summary>
        public bool RecordMacroCameraMovement { get; set; } = false;

        /// <summary>
        /// The Macros tab's Live Monitor lists one row per step ("Show every step"). Off by
        /// default: a run of mouse travel — the moves and the short waits between them — is one
        /// row, and so is a run of camera turns.
        /// </summary>
        public bool LiveMonitorEveryStep { get; set; } = false;

        /// <summary>Capture keyboard input when recording a macro (Macros tab checkbox).</summary>
        public bool RecordMacroKeyboard { get; set; } = true;

        /// <summary>Seconds of "3, 2, 1" countdown before macro recording actually starts,
        /// so you can switch to the target window first (0 = start immediately).</summary>
        public int RecordCountdownSeconds { get; set; } = 0;

        /// <summary>Optional path to an animated GIF shown as the header backdrop ("" = none).</summary>
        public string BackgroundGifPath { get; set; } = "";

        /// <summary>Optional second GIF shown as a backdrop band along the bottom ("" = none).</summary>
        public string BackgroundGifPath2 { get; set; } = "";
        public string FullBackgroundGifPath { get; set; } = "";

        // ── Hotkeys ───────────────────────────────────────────────────────────
        // Legacy single hotkeys, kept only so older settings files can be migrated
        // into the unified Bindings list below. New code reads Bindings.
        public HotkeyDefinition StartStopHotkey { get; set; } =
            new HotkeyDefinition(System.Windows.Forms.Keys.F6);

        public HotkeyDefinition PickPositionHotkey { get; set; } =
            new HotkeyDefinition(System.Windows.Forms.Keys.F7);

        public HotkeyDefinition EmergencyStopHotkey { get; set; } =
            new HotkeyDefinition(System.Windows.Forms.Keys.F8);

        /// <summary>The full set of action-to-hotkey bindings.</summary>
        public System.Collections.Generic.List<HotkeyBinding> Bindings { get; set; }
            = new System.Collections.Generic.List<HotkeyBinding>();

        /// <summary>
        /// Which macro each of the three quick-play hotkeys fires, BY NAME.
        ///
        /// These used to be positions: PlayMacro1 ran whatever happened to be first in
        /// the list. The Macros tab sorts that list in place and saves it — A-Z, most
        /// played, newest — and Move up / Move down and Delete shift it too, so the
        /// macro behind a hotkey changed without the hotkey being touched. Pressing
        /// "play macro 1" into a game and getting a different recording is the sort of
        /// surprise a hotkey must never spring.
        ///
        /// Empty means "not assigned"; playback then falls back to the old positional
        /// behaviour so existing setups keep working.
        /// </summary>
        public string MacroSlot1 { get; set; } = "";
        public string MacroSlot2 { get; set; } = "";
        public string MacroSlot3 { get; set; } = "";

        /// <summary>
        /// Amount (milliseconds) added or removed by the increase/decrease-interval
        /// hotkeys.
        /// </summary>
        public int IntervalStepMilliseconds { get; set; } = 10;

        /// <summary>
        /// Hotkeys on a function key, a side or middle mouse button, a media key, Pause or Scroll
        /// Lock also fire while Shift and/or Ctrl are held on top of their own combination: F6 still
        /// works while you hold Shift to sprint or Ctrl to crouch. A combination bound exactly to
        /// something else still does that. Keys that type or edit (letters, digits, arrows, Enter…)
        /// always need their exact combination, so typing and text shortcuts are untouched.
        /// On the Keybinds tab; kept by "Reset settings" like the bindings themselves.
        /// </summary>
        public bool HotkeysIgnoreExtraShiftCtrl { get; set; } = true;

        /// <summary>
        /// Features turned off in Settings → Disable features (2026-11-08, the user: "disable feature for every tab …
        /// it would not accidentally press exactly shortcut game and tempo conflict"). A feature that is off stops, can't
        /// be started by any button, hotkey or tray item, and its hotkeys are let go of — Windows gives those keys back
        /// to the game. Turning the Clicker off stops Multi-Point runs too: they are the clicker's. All on by default.
        /// Kept by "Reset settings" with the keybinds they decide over (KeepSeparatelyManagedFrom): a reset must not
        /// quietly make a game's keys fire Tempo again.
        /// </summary>
        public bool ClickerDisabled { get; set; }

        /// <summary>See <see cref="ClickerDisabled"/>: no recording, no playback, the macro hotkeys let go.</summary>
        public bool MacrosDisabled { get; set; }

        /// <summary>See <see cref="ClickerDisabled"/>: no run in Multi-Point mode, its hotkeys let go.</summary>
        public bool MultiPointDisabled { get; set; }

        /// <summary>See <see cref="ClickerDisabled"/>: no captions (nor their automatic start), the caption key let go.</summary>
        public bool CaptionsDisabled { get; set; }

        /// <summary>
        /// Seconds of countdown shown before clicking begins from the Start button
        /// or the Start/Toggle hotkey (not Hold mode). Zero starts immediately.
        /// </summary>
        public int ClickerStartDelaySeconds { get; set; } = 0;

        // ── Anti-freeze protection ────────────────────────────────────────────
        /// <summary>
        /// When enabled, the engine never exceeds <see cref="MaxClicksPerSecond"/>, slows down while the app
        /// being clicked is slow to answer (or the PC's CPU or memory is full), and holds the clicks while it
        /// does not answer at all (Engine.ClickEngine.Decide, Utils.SystemHealthMonitor).
        /// </summary>
        public bool AntiFreezeEnabled { get; set; } = true;

        /// <summary>Hard ceiling on clicks per second (the anti-freeze cap).</summary>
        public int MaxClicksPerSecond { get; set; } = 200;

        /// <summary>
        /// No longer read: a threshold on Tempo's OWN CPU use, which one click thread never reached on a
        /// multi-core PC. Kept so settings files that carry it still load and save it unchanged.
        /// </summary>
        public int AntiFreezeCpuThreshold { get; set; } = 80;

        // ── Behaviour ─────────────────────────────────────────────────────────
        public string LastProfileName { get; set; } = string.Empty;
        // Default OFF so Tempo opens centered on every launch. Users who prefer the
        // window to reopen where they left it can turn this on in Settings.
        public bool RememberWindowPosition { get; set; } = false;
        public int WindowOpacity { get; set; } = 100;
        public bool AdvancedUnlockSpeed { get; set; } = false;

        /// <summary>
        /// Round 67: a press of the mouse wheel on anything in Tempo that scrolls starts a browser-style autoscroll (UI/WheelAutoScroll):
        /// move the pointer away from the mark and the page scrolls by itself. On by default, as in a browser; Settings › Window.
        /// </summary>
        public bool WheelAutoScroll { get; set; } = true;

        // How strongly the full-window background GIF is dimmed for readability,
        // as a percentage (0 = image at full strength, higher = more dimmed).
        public int BackgroundDim { get; set; } = 55;
        public int WindowLeft { get; set; } = -1;
        public int WindowTop { get; set; } = -1;
        public int WindowWidth { get; set; } = -1;
        public int WindowHeight { get; set; } = -1;
        public bool ConfirmBeforeExitWhileRunning { get; set; } = true;
        public bool SafetyStopOnEscape { get; set; } = true;

        // ── Roblox Account Manager ────────────────────────────────────────────
        /// <summary>
        /// The account manager stores real Roblox logins (passwords, cookies) in an encrypted
        /// vault, so it is OFF until the user turns it on from the Accounts page. Public,
        /// unsigned downloads should not begin holding credentials on anyone's behalf without
        /// an explicit, informed opt-in — the page shows an antivirus-flagging warning first.
        /// This only changes the default; an existing settings file keeps whatever it holds.
        /// </summary>
        public bool AccountsEnabled { get; set; } = false;

        /// <summary>
        /// Tab or its own window. Defaults to Tab — the shape everyone already has — and the
        /// page itself is built the same either way; only which container it is parented to
        /// changes, so switching costs no restart.
        ///
        /// Remembered separately from the window's own size and position below, because a
        /// user who docks it back to a tab and later detaches it again expects the window to
        /// return where they left it.
        /// </summary>
        public AccountsPlacement AccountsPlacement { get; set; } = AccountsPlacement.Tab;

        /// <summary>Last bounds of the detached Accounts window. -1 = never placed; centre it.</summary>
        public int AccountsWindowLeft { get; set; } = -1;
        public int AccountsWindowTop { get; set; } = -1;
        public int AccountsWindowWidth { get; set; } = -1;
        public int AccountsWindowHeight { get; set; } = -1;

        /// <summary>
        /// Keep the detached Accounts window above other windows. Off by default: it is a
        /// convenience for watching session dots while a game is up, not something to impose.
        /// </summary>
        public bool AccountsWindowTopMost { get; set; } = false;

        /// <summary>
        /// The tabs kept in a window of their own, by key ("macros", "statistics"…), chosen from a sidebar
        /// row's right-click menu. A tab named here opens its window when its row is clicked; every other
        /// tab is an ordinary tab. Accounts is never listed: it keeps <see cref="AccountsPlacement"/>, which
        /// its window has always used.
        /// </summary>
        public System.Collections.Generic.List<string> WindowedTabs { get; set; }
            = new System.Collections.Generic.List<string>();

        /// <summary>
        /// Where each tab's own window was last, by key, and whether it was kept on top. A place on THESE
        /// monitors, so a reset and an import keep it (KeepMachineStateFrom), like the Accounts window's.
        /// </summary>
        public System.Collections.Generic.Dictionary<string, TabWindowPlace> TabWindowPlaces { get; set; }
            = new System.Collections.Generic.Dictionary<string, TabWindowPlace>(System.StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Hold Roblox's single-instance lock so several accounts can run at once. OFF, and
        /// deliberately so: it is the most Terms-sensitive part of the account manager and can
        /// get accounts banned. Only takes effect while the account manager is enabled, and the
        /// UI warns before turning it on. Persisted so the choice survives a restart.
        /// </summary>
        public bool RobloxMultiInstance { get; set; } = false;

        /// <summary>
        /// Bring back a Roblox client that crashes or freezes: the same account, into the same game. Roblox's own crash
        /// handler only reports a crash; it brings nothing back. On by default — it touches clients Tempo started, and
        /// (since 2026-11-01) clients started elsewhere that play as an account saved in the vault, and only when they end
        /// with a crash or stop responding.
        /// </summary>
        public bool RobloxCrashGuard { get; set; } = true;

        /// <summary>
        /// Rejoin the game when Roblox says a client lost its connection — a Wi-Fi or Ethernet drop, or the server going
        /// quiet — and leaves it open on its Disconnected screen: once the PC is online again and the saved session still
        /// works, that client is closed and the same account joins the same game again. The clients it covers are the
        /// crash guard's (launched by Tempo, or playing as an account saved in the open vault). On by default (asked for,
        /// 2026-11-07); Reconnect or Leave pressed in Roblox within a few seconds of the drop is left to stand.
        /// </summary>
        public bool RobloxRejoinOnDrop { get; set; } = true;

        /// <summary>
        /// A notice — Tempo's card, or the Windows one when the cards are off — when a Roblox client joins a game, is
        /// disconnected from it, crashes in it, or turns out too old to run, whoever started it: Tempo, a browser's
        /// Play button, the Roblox app or a launcher. Watching for it reads Roblox's own logs on this PC and nothing
        /// else. On by default (asked for, 2026-11-01); only while the account manager is on.
        /// </summary>
        public bool RobloxGameNotices { get; set; } = true;

        /// <summary>
        /// Smoother play: with several Roblox clients open, every one but the client in front runs in Windows' efficiency
        /// mode at below-normal priority (Task Manager's "Efficiency mode"), and Tempo holds back its own animations while
        /// a Roblox window is in front. Process settings only — nothing goes into Roblox — and all put back when off or on
        /// exit. On by default (asked for, 2026-11-01); only while the account manager is on (round 71: it ran with the
        /// manager off too, where its switch cannot be reached).
        /// </summary>
        public bool RobloxSmootherPlay { get; set; } = true;

        /// <summary>
        /// Keep Roblox's links working: when Windows' roblox-player: and roblox: links name a Roblox version that Roblox's
        /// own update deleted (it moves on to a new version folder and does not always rewrite them), Play buttons in every
        /// browser start nothing. On, Tempo points them at the Roblox installed on this PC as soon as it sees that — at
        /// start, after a Roblox update, and every 30 minutes — and only ever a link that opens nothing. On by default
        /// (asked for, 2026-11-11: "repair the roblox links now and add auto"); only while the account manager is on.
        /// </summary>
        public bool RobloxRepairLinks { get; set; } = true;

        /// <summary>
        /// Anti-AFK on the Accounts page: every <see cref="RobloxAntiAfkMinutes"/> minutes, each Roblox client in a game
        /// is brought to the front for a moment and gets one key press no game uses (F13), so Roblox doesn't disconnect it
        /// for idling (it does after 20 minutes). OFF by default: it takes the focus for a moment, which nobody should
        /// meet without having asked for it.
        /// </summary>
        public bool RobloxAntiAfk { get; set; } = false;

        /// <summary>Anti-AFK's interval, 1–18 minutes (Roblox disconnects at 20; the last two are the margin).</summary>
        public int RobloxAntiAfkMinutes { get; set; } = 15;

        /// <summary>The Roblox user ids anti-AFK leaves alone (the account list's "Anti-AFK for this account").</summary>
        public System.Collections.Generic.List<long> RobloxAntiAfkSkip { get; set; } = new System.Collections.Generic.List<long>();

        /// <summary>
        /// The last games any Roblox client joined, newest first, at most 8 — the Accounts page's "Recent games" list,
        /// one pick from a straight join (a home launch then a pick in Roblox's app took 15–60 s on 2026-11-01). Each is
        /// "placeId\tuniverseId\tname". Kept on this PC only, with the rest of the settings; kept by Reset.
        /// </summary>
        public System.Collections.Generic.List<string> RecentRobloxGames { get; set; } = new System.Collections.Generic.List<string>();

        /// <summary>
        /// A localhost HTTP server that lets other tools on this PC list accounts and trigger
        /// launches. OFF by default — it is an automation surface, so it is opt-in, loopback-only and
        /// token-gated; while the vault is locked it refuses every account call (and says why). It never
        /// exposes stored secrets.
        /// </summary>
        public bool AccountApiEnabled { get; set; } = false;
        public int AccountApiPort { get; set; } = 7963;
        /// <summary>Shared secret required on every API request. Generated on first enable.</summary>
        public string AccountApiToken { get; set; } = "";

        /// <summary>
        /// Lock the account vault automatically the moment the user switches AWAY from the Accounts
        /// tab, so an unlocked vault is never left sitting on a tab they walked away from. OFF by
        /// default — it's the user's call (they turn it on in the account list).
        /// </summary>
        public bool AutoLockOnTabSwitch { get; set; } = false;

        /// <summary>
        /// Auto-lock the vault after this many minutes with no keyboard or mouse activity on the PC,
        /// so an unlocked vault is never left open when you walk away — the moment that matters most
        /// if something on the machine goes looking for saved sessions. Measured from the real system
        /// idle time (so it never fires while you are using the PC, even in another app), 0 = off.
        /// Defaults to 15 minutes: a protective default is the right call for a store of live logins,
        /// and it is one number to change on the Accounts page. The vault ALSO locks the instant
        /// Windows locks or the machine sleeps, which is not optional and has no setting.
        /// </summary>
        public int VaultIdleLockMinutes { get; set; } = 15;

        /// <summary>
        /// Which browser opens for Roblox sign-in: "" = Automatic (pick the best installed), or a
        /// specific one by its name — "Chrome", "Edge", "Brave", "Opera", "Opera GX", "Vivaldi", or any
        /// other Chromium browser found on the PC (RealBrowser.DetectAll). Automatic prefers Chrome (no
        /// sign-in/sync friction), then Edge, Brave, Opera, Opera GX, Vivaldi, then any other. A chosen
        /// browser that isn't installed falls back to Automatic. Only Chromium browsers can be driven for
        /// the capture, so a Firefox-only machine gets the "install a Chromium browser" message.
        /// </summary>
        public string LoginBrowser { get; set; } = "";

        /// <summary>
        /// The Roblox client account launches start: a RobloxPlayerBeta.exe already on this PC, picked under
        /// "Roblox version" on the Accounts page — or "" for Automatic, whatever roblox-player: links open. Only
        /// copies Tempo found in Roblox's or a bootstrapper's own folders can be picked, and a pick that is gone
        /// or not signed by Roblox is passed over (RobloxInstall.WithChoice). A path on THIS PC, so Reset and
        /// Import keep it (KeepMachineStateFrom).
        /// </summary>
        public string RobloxLaunchClient { get; set; } = "";

        // ── Second cursor ("second mouse") ────────────────────────────────────
        // A visible, Tempo-controlled second pointer the user grabs (hotkey) to aim,
        // parks anywhere on either monitor, and spam-clicks — while the real mouse
        // stays free. See SecondCursorController / SecondCursorOverlay.
        public bool SecondCursorEnabled { get; set; } = false;
        public int SecondCursorShape { get; set; } = 0;              // SecondCursorShape enum
        public int SecondCursorColorArgb { get; set; } = unchecked((int)0xFFFF4040);
        public int SecondCursorScale { get; set; } = 100;           // 50..250 %
        public int SecondCursorSpamButton { get; set; } = 0;        // MouseButtonType (Left)
        public int SecondCursorSpamCps { get; set; } = 10;          // clicks per second
        // Spam with REAL clicks: the pointer jumps to the second cursor for each one, and only
        // while the program it is aimed at is in front. Off = posted clicks, which leave the
        // pointer alone but never reach a game that reads the mouse itself.
        public bool SecondCursorSpamRealClicks { get; set; } = false;
        // When a SECOND physical mouse is plugged in, let it drive the second cursor
        // directly (move it; its buttons click at it; middle-click = start/stop spam),
        // while your main mouse keeps controlling the normal Windows cursor. Off by
        // default; needs two mice. See SecondMouseListener.
        public bool SecondCursorUsePhysicalMouse { get; set; } = false;
        public int SecondCursorMouseSensitivity { get; set; } = 100;   // 10..400 % (100 = 1:1)
        // Raw device path of the mouse the user chose to drive the second cursor. Empty =
        // ask by wiggling. Persisted so the same mouse re-binds automatically next time.
        public string SecondCursorMouseDeviceName { get; set; } = "";
        // Where the second cursor was last parked, in screen pixels; int.MinValue = never
        // placed. It used to start at (400, 400) on every launch, so each update, restart or
        // sign-in threw away the spot it had been aimed at.
        public int SecondCursorX { get; set; } = int.MinValue;
        public int SecondCursorY { get; set; } = int.MinValue;

        // ── Start-delay countdown ───────────────────────────────────────────────
        /// <summary>Play a soft beep on each second of the start-delay count-in.</summary>
        public bool StartDelayBeep { get; set; } = false;

        // ── Update checking ─────────────────────────────────────────────────────
        /// <summary>
        /// How often the automatic launch-time update check may actually run, when
        /// <see cref="CheckForUpdatesOnLaunch"/> is on: 0 = every launch, 1 = at most
        /// daily, 2 = at most weekly. The master on/off stays CheckForUpdatesOnLaunch,
        /// so existing installs behave exactly as before until this is changed.
        /// </summary>
        public int UpdateCheckFrequency { get; set; } = 1;

        /// <summary>
        /// CACHE ONLY — the newest version the last SUCCESSFUL update check saw on
        /// GitHub. Null before any check.
        ///
        /// This is NOT a record of what has been released, and must never be read as
        /// one. It is only refreshed when a check actually reaches GitHub: if the last
        /// check failed (no network, DNS down, rate-limited) this keeps whatever it
        /// last saw, which can be several releases behind reality. Pair it with
        /// <see cref="LastUpdateCheckUtc"/> and <see cref="LastUpdateCheckFailed"/> —
        /// a value with an old or failed check behind it means nothing.
        /// </summary>
        public string LastKnownLatestVersion { get; set; } = null;

        /// <summary>
        /// True when the most recent update check could NOT reach GitHub. Exists so a
        /// stale <see cref="LastKnownLatestVersion"/> is self-evidently stale instead of
        /// looking like fact — Live Debug shows it, and it is the reason a cached value
        /// should never be treated as "the released version".
        /// </summary>
        public bool LastUpdateCheckFailed { get; set; } = false;

        /// <summary>Whether the last successful check found a newer version.</summary>
        public bool LastCheckFoundUpdate { get; set; } = false;

        // ── Startup ─────────────────────────────────────────────────────────────
        /// <summary>
        /// When Tempo is launched by Windows at sign-in, wait this many extra seconds
        /// before its launch-time network update check, so it doesn't compete for the
        /// network with everything else starting up. 0 = no delay. Ignored when Tempo
        /// is launched manually.
        /// </summary>
        public int StartupDelaySeconds { get; set; } = 0;

        // ── Running overlay (see UI/ClickingIndicatorForm) ──────────────────────
        /// <summary>Screen corner for the running badge: 0 top-centre, 1 top-left,
        /// 2 top-right, 3 bottom-left, 4 bottom-right, 5 bottom-centre.</summary>
        public int OverlayCorner { get; set; } = 0;
        /// <summary>Badge opacity, 40–100 %.</summary>
        public int OverlayOpacity { get; set; } = 96;
        /// <summary>Show the live clicks-per-second on the badge.</summary>
        public bool OverlayShowCps { get; set; } = true;
        /// <summary>Show the running click total on the badge.</summary>
        public bool OverlayShowClicks { get; set; } = true;
        /// <summary>Show elapsed run time on the badge.</summary>
        public bool OverlayShowElapsed { get; set; } = false;

        /// <summary>
        /// "Not dragged anywhere": the badge sits in its corner. Not -1 (or any other place a monitor
        /// left of or above the main one can genuinely have — see the caption bar's history with that).
        /// </summary>
        public const int OverlayUnplaced = int.MinValue;

        /// <summary>
        /// Where the user dragged each running badge (tray ▸ Overlays ▸ Move overlays): its top-left on
        /// THIS PC's monitors (kept through Reset and Import, like the caption bar's place), or
        /// <see cref="OverlayUnplaced"/>. The clicking badge, the "playing macro" badge and the
        /// recording badge each have their own.
        /// </summary>
        public int ClickingOverlayX { get; set; } = OverlayUnplaced;
        public int ClickingOverlayY { get; set; } = OverlayUnplaced;
        public int MacroOverlayX { get; set; } = OverlayUnplaced;
        public int MacroOverlayY { get; set; } = OverlayUnplaced;
        public int RecordingOverlayX { get; set; } = OverlayUnplaced;
        public int RecordingOverlayY { get; set; } = OverlayUnplaced;

        // ── Statistics ────────────────────────────────────────────────────────
        public long LifetimeClicks { get; set; } = 0;
        public long LifetimeSessions { get; set; } = 0;

        /// <summary>Highest clicks-per-second ever observed across all sessions.</summary>
        public double LifetimePeakCps { get; set; } = 0;

        /// <summary>Total accumulated active clicking time across all runs, in seconds.</summary>
        public long LifetimeRuntimeSeconds { get; set; } = 0;

        /// <summary>Most clicks performed in a single run.</summary>
        public long LifetimeMostClicksRun { get; set; } = 0;

        /// <summary>Optional target clicks for the current session (0 = no goal).</summary>
        public long SessionGoalClicks { get; set; } = 0;

        /// <summary>The tab that was active when the app last closed.</summary>
        public int LastTabIndex { get; set; } = 0;

        /// <summary>
        /// The remembered tab as a STABLE KEY ("clicker", "captions", …) rather than a
        /// position. <see cref="LastTabIndex"/> alone silently changed meaning whenever a
        /// tab was inserted — adding Captions in 1.0.319 turned a remembered "5 = Settings"
        /// into "5 = Captions" for everyone. Empty on settings written before that, which
        /// is what tells the loader to migrate the old index once.
        /// </summary>
        public string LastTabKey { get; set; } = "";

        /// <summary>
        /// Reopen on the tab that was in use last (<see cref="LastTabIndex"/>) instead of
        /// always landing on Clicker. On by default: after a long unattended run, a reboot
        /// or a launch-at-startup restart, coming back to the Clicker tab instead of the
        /// Macros tab you were actually using reads as "Tempo lost my page".
        /// </summary>
        public bool RememberLastTab { get; set; } = true;

        /// <summary>
        /// Whether the Settings page shows its Advanced section (HDR colours and the logo animation, the
        /// experimental caption options, camera-relative movement). Closed by default: most people never need
        /// them. Remembered once opened, and kept by Reset to defaults like the tab — where the page is
        /// folded is not a preference.
        /// </summary>
        public bool SettingsAdvancedOpen { get; set; } = false;

        /// <summary>
        /// The same for the Clicker tab's Advanced section (the second mouse, background clicking, start/stop
        /// sounds). Closed by default, remembered once opened, kept by Reset to defaults.
        /// </summary>
        public bool ClickerAdvancedOpen { get; set; } = false;

        /// <summary>
        /// Whether the sidebar's Clicker row is opened out to show the rows it holds (Profiles) — the user, 2026-11-13: "tab
        /// Clicker needs add expand > Profiles". Folded by default; remembered once opened or closed with its chevron, and
        /// kept by Reset to defaults like the other folds. The rail opens it by itself whenever Profiles is the open tab.
        /// </summary>
        public bool SidebarClickerOpen { get; set; } = false;

        /// <summary>UI language.</summary>
        public Language Language { get; set; } = Language.English;

        /// <summary>True once Tempo has auto-matched the OS display language on first run.</summary>
        public bool LanguageAutoDetected { get; set; } = false;

        /// <summary>Longest single run, in seconds.</summary>
        public long LifetimeLongestRunSeconds { get; set; } = 0;

        // ── Rolling lifetime aggregates ───────────────────────────────────────
        // These accumulate as runs complete so the "all-time" insight cards stay
        // accurate even after the session history reaches its 200-entry cap and
        // starts trimming old runs. Seeded once from existing history on upgrade.
        public bool LifetimeAggregatesSeeded { get; set; } = false;
        /// <summary>Clicks by hour-of-day (0..23), all time.</summary>
        public long[] LifetimeByHour { get; set; } = new long[24];
        /// <summary>Clicks by weekday (0=Sunday .. 6=Saturday), all time.</summary>
        public long[] LifetimeByWeekday { get; set; } = new long[7];
        /// <summary>Clicks per profile name, all time.</summary>
        public System.Collections.Generic.Dictionary<string, long> LifetimeByProfile { get; set; }
            = new System.Collections.Generic.Dictionary<string, long>(System.StringComparer.OrdinalIgnoreCase);
        /// <summary>Number of distinct calendar days with any clicks, all time.</summary>
        public long LifetimeActiveDays { get; set; } = 0;
        /// <summary>The most recent active day (local, "yyyy-MM-dd"); empty if none.</summary>
        public string LifetimeLastActiveDay { get; set; } = "";
        /// <summary>Clicks accumulated on <see cref="LifetimeLastActiveDay"/> so far.</summary>
        public long LifetimeCurrentDayClicks { get; set; } = 0;
        /// <summary>Most clicks in a single calendar day, all time.</summary>
        public long LifetimeBestDayClicks { get; set; } = 0;
        /// <summary>The day of <see cref="LifetimeBestDayClicks"/> (local, "yyyy-MM-dd").</summary>
        public string LifetimeBestDay { get; set; } = "";
        /// <summary>Current consecutive-day clicking streak.</summary>
        public int LifetimeCurrentStreak { get; set; } = 0;
        /// <summary>Longest consecutive-day clicking streak, all time.</summary>
        public int LifetimeLongestStreak { get; set; } = 0;
        /// <summary>Clicks in the calendar year <see cref="LifetimeYearOf"/>.</summary>
        public long LifetimeYearClicks { get; set; } = 0;
        /// <summary>The year that <see cref="LifetimeYearClicks"/> is counting.</summary>
        public int LifetimeYearOf { get; set; } = 0;

        public AppSettings()
        {
        }

        /// <summary>Returns a fresh settings object with default values.</summary>
        public static AppSettings CreateDefault()
        {
            return new AppSettings();
        }

        /// <summary>
        /// "Reset to defaults": every preference goes back to its default, and what is not a
        /// preference survives.
        ///
        /// The button used to swap in <see cref="CreateDefault"/> wholesale, and this class holds
        /// much more than preferences. One click on the Settings page therefore also zeroed every
        /// lifetime statistic (which the Statistics tab guards behind "this cannot be undone"),
        /// wiped the integrity baseline so the next launch re-trusted whatever exe was there,
        /// reset the crash watermark so every old crash report was announced again, reset every
        /// keybind although the Keybinds tab has its own reset, turned the account manager off and
        /// threw away the local API token its scripts use, forgot a skipped update and the
        /// language the user reads, and cleared which macro each quick-play hotkey fires.
        ///
        /// Kept: records, this PC's state, answers already given, the language, and the settings
        /// that live on their own page (keybinds, the Roblox account manager). Everything else —
        /// every switch, slider and choice on the Settings page — goes back to its default.
        /// </summary>
        public static AppSettings CreateResetFrom(AppSettings current)
        {
            AppSettings fresh = CreateDefault();
            if (current != null)
            {
                fresh.KeepMachineStateFrom(current);
                fresh.KeepRecordsFrom(current);
                fresh.KeepAnswersFrom(current);
                fresh.KeepSeparatelyManagedFrom(current);
            }
            fresh.EnsureConsistency();
            return fresh;
        }

        /// <summary>
        /// Facts about THIS PC and THIS copy of Tempo, which neither a reset nor a settings file
        /// from elsewhere should overwrite: the integrity baseline and verdicts, the crash-report
        /// watermark, the update-check cache, the window's place on these monitors and the
        /// restart hand-over flag. Import uses it too — a file exported on another machine or by
        /// another build carries that machine's answers, and adopting them would raise a false
        /// tamper warning (or quietly accept a real one) and put the window off-screen.
        /// </summary>
        public void KeepMachineStateFrom(AppSettings local)
        {
            if (local == null)
            {
                return;
            }
            IntegrityBaselineHash = local.IntegrityBaselineHash;
            IntegrityBaselineVersion = local.IntegrityBaselineVersion;
            IntegrityBaselineSize = local.IntegrityBaselineSize;
            IntegrityBaselineUtc = local.IntegrityBaselineUtc;
            IntegrityBaselineBuild = local.IntegrityBaselineBuild;
            IntegrityVerifiedHash = local.IntegrityVerifiedHash;
            IntegrityVerifiedUtc = local.IntegrityVerifiedUtc;
            IntegrityLastWarned = local.IntegrityLastWarned;
            LastCrashAcknowledgedUtc = local.LastCrashAcknowledgedUtc;
            LastUpdateCheckUtc = local.LastUpdateCheckUtc;
            LastKnownLatestVersion = local.LastKnownLatestVersion;
            LastUpdateCheckFailed = local.LastUpdateCheckFailed;
            LastCheckFoundUpdate = local.LastCheckFoundUpdate;
            // Roblox's last answer, which is about the Roblox on THIS PC: another machine's would say its client is
            // up to date, or not, whatever this one has.
            LastRobloxCheckUtc = local.LastRobloxCheckUtc;
            RobloxReleaseVersion = local.RobloxReleaseVersion;
            RobloxReleaseFolder = local.RobloxReleaseFolder;
            RobloxUpcomingVersion = local.RobloxUpcomingVersion;
            RobloxUpcomingUtc = local.RobloxUpcomingUtc;
            WindowLeft = local.WindowLeft;
            WindowTop = local.WindowTop;
            WindowWidth = local.WindowWidth;
            WindowHeight = local.WindowHeight;
            // The detached Accounts window's place is this PC's too — a file exported from a
            // three-monitor desk would otherwise open it off-screen here.
            AccountsWindowLeft = local.AccountsWindowLeft;
            AccountsWindowTop = local.AccountsWindowTop;
            AccountsWindowWidth = local.AccountsWindowWidth;
            AccountsWindowHeight = local.AccountsWindowHeight;
            // Every other tab's window too.
            TabWindowPlaces = new System.Collections.Generic.Dictionary<string, TabWindowPlace>(System.StringComparer.OrdinalIgnoreCase);
            if (local.TabWindowPlaces != null)
            {
                foreach (var kv in local.TabWindowPlaces)
                {
                    if (!string.IsNullOrEmpty(kv.Key) && kv.Value != null) { TabWindowPlaces[kv.Key] = kv.Value.Clone(); }
                }
            }
            // So is the second cursor's parked spot — a point on THESE monitors.
            SecondCursorX = local.SecondCursorX;
            SecondCursorY = local.SecondCursorY;
            // And where the caption bar and the caption history were put. A file from another
            // desk carried that desk's spots (a bar parked on a monitor this PC hasn't got), and
            // Reset to defaults threw them away with the preferences — "Default place" in either
            // window's move-mode menu is the way to reset those.
            CaptionBarX = local.CaptionBarX;
            CaptionBarY = local.CaptionBarY;
            CaptionHistoryX = local.CaptionHistoryX;
            CaptionHistoryY = local.CaptionHistoryY;
            CaptionHistoryWidth = local.CaptionHistoryWidth;
            CaptionHistoryHeight = local.CaptionHistoryHeight;
            // The running badges' places too — "Default places" in the tray's Overlays menu resets those.
            ClickingOverlayX = local.ClickingOverlayX;
            ClickingOverlayY = local.ClickingOverlayY;
            MacroOverlayX = local.MacroOverlayX;
            MacroOverlayY = local.MacroOverlayY;
            RecordingOverlayX = local.RecordingOverlayX;
            RecordingOverlayY = local.RecordingOverlayY;
            CaptionResumeAfterRestart = local.CaptionResumeAfterRestart;
            InstallOfferDeclined = local.InstallOfferDeclined;
            // The Roblox version account launches start: a file on THIS PC, which another machine's export would
            // name a copy that isn't here (and which a reset of the Settings page has no business with).
            RobloxLaunchClient = local.RobloxLaunchClient;
        }

        /// <summary>Statistics and records — what the Statistics tab's own resets guard.</summary>
        private void KeepRecordsFrom(AppSettings s)
        {
            LifetimeClicks = s.LifetimeClicks;
            LifetimeSessions = s.LifetimeSessions;
            LifetimePeakCps = s.LifetimePeakCps;
            LifetimeRuntimeSeconds = s.LifetimeRuntimeSeconds;
            LifetimeMostClicksRun = s.LifetimeMostClicksRun;
            LifetimeLongestRunSeconds = s.LifetimeLongestRunSeconds;
            LifetimeAggregatesSeeded = s.LifetimeAggregatesSeeded;
            LifetimeByHour = s.LifetimeByHour != null ? (long[])s.LifetimeByHour.Clone() : new long[24];
            LifetimeByWeekday = s.LifetimeByWeekday != null ? (long[])s.LifetimeByWeekday.Clone() : new long[7];
            LifetimeByProfile = new System.Collections.Generic.Dictionary<string, long>(System.StringComparer.OrdinalIgnoreCase);
            if (s.LifetimeByProfile != null)
            {
                // Merged, not copied: a loaded file's dictionary compares case-SENSITIVELY, so
                // "Default" and "default" can both be in it, and the case-insensitive copy would
                // throw on the second.
                foreach (var kv in s.LifetimeByProfile)
                {
                    if (kv.Key == null) { continue; }
                    LifetimeByProfile.TryGetValue(kv.Key, out long had);
                    LifetimeByProfile[kv.Key] = had + kv.Value;
                }
            }
            LifetimeActiveDays = s.LifetimeActiveDays;
            LifetimeLastActiveDay = s.LifetimeLastActiveDay;
            LifetimeCurrentDayClicks = s.LifetimeCurrentDayClicks;
            LifetimeBestDayClicks = s.LifetimeBestDayClicks;
            LifetimeBestDay = s.LifetimeBestDay;
            LifetimeCurrentStreak = s.LifetimeCurrentStreak;
            LifetimeLongestStreak = s.LifetimeLongestStreak;
            LifetimeYearClicks = s.LifetimeYearClicks;
            LifetimeYearOf = s.LifetimeYearOf;
            CpsTestBest = s.CpsTestBest;
            CpsTestBests = new System.Collections.Generic.Dictionary<string, double>(System.StringComparer.OrdinalIgnoreCase);
            if (s.CpsTestBests != null)
            {
                // Merged, not copied, for the same reason as LifetimeByProfile above.
                foreach (var kv in s.CpsTestBests)
                {
                    if (kv.Key == null) { continue; }
                    CpsTestBests.TryGetValue(kv.Key, out double had);
                    CpsTestBests[kv.Key] = Math.Max(had, kv.Value);
                }
            }
            SessionGoalClicks = s.SessionGoalClicks;
        }

        /// <summary>
        /// Questions already answered and state no switch on the Settings page represents:
        /// notices shown once, a skipped update, the last bug-report channel, the active profile
        /// and tab — and the language, which must never be reset out from under someone who
        /// can't read the default one.
        /// </summary>
        private void KeepAnswersFrom(AppSettings s)
        {
            HasShownTrayIntro = s.HasShownTrayIntro;
            DiscordNameHintShown = s.DiscordNameHintShown;
            SpeakerLabelsNoticeShown = s.SpeakerLabelsNoticeShown;
            SkippedUpdateVersion = s.SkippedUpdateVersion;
            // The answers given about Roblox updates: "keep this version" and "later".
            RobloxSkippedVersion = s.RobloxSkippedVersion;
            RobloxLaterVersion = s.RobloxLaterVersion;
            RobloxLaterUntilUtc = s.RobloxLaterUntilUtc;
            LastBugReportChannel = s.LastBugReportChannel;
            LastProfileName = s.LastProfileName;
            LastTabIndex = s.LastTabIndex;
            LastTabKey = s.LastTabKey;
            SettingsAdvancedOpen = s.SettingsAdvancedOpen;
            ClickerAdvancedOpen = s.ClickerAdvancedOpen;
            SidebarClickerOpen = s.SidebarClickerOpen;
            Language = s.Language;
            LanguageAutoDetected = s.LanguageAutoDetected;
            // A fact about this PC, not a choice: the GPU speech engine stopped Tempo while starting. Reset must not
            // hand the automatic GPU choice back to a driver that has already taken Tempo down twice.
            CaptionGpuCrashes = s.CaptionGpuCrashes;
        }

        /// <summary>
        /// Settings with their own page and their own reset: the keybinds (with which macro each
        /// quick-play key fires and the step the interval keys nudge by), the Roblox account
        /// manager's switches, which live with the vault on the Accounts page, and which tabs open
        /// in a window of their own, which is chosen on the sidebar.
        /// </summary>
        private void KeepSeparatelyManagedFrom(AppSettings s)
        {
            WindowedTabs = s.WindowedTabs != null
                ? new System.Collections.Generic.List<string>(s.WindowedTabs)
                : new System.Collections.Generic.List<string>();

            Bindings = new System.Collections.Generic.List<HotkeyBinding>();
            if (s.Bindings != null)
            {
                foreach (HotkeyBinding b in s.Bindings)
                {
                    if (b != null) { Bindings.Add(b.Clone()); }
                }
            }
            StartStopHotkey = s.StartStopHotkey?.Clone() ?? StartStopHotkey;
            PickPositionHotkey = s.PickPositionHotkey?.Clone() ?? PickPositionHotkey;
            EmergencyStopHotkey = s.EmergencyStopHotkey?.Clone() ?? EmergencyStopHotkey;
            MacroSlot1 = s.MacroSlot1;
            MacroSlot2 = s.MacroSlot2;
            MacroSlot3 = s.MacroSlot3;
            IntervalStepMilliseconds = s.IntervalStepMilliseconds;
            HotkeysIgnoreExtraShiftCtrl = s.HotkeysIgnoreExtraShiftCtrl;
            // Which features are off decides which of those keys are live: a reset must not re-arm them.
            ClickerDisabled = s.ClickerDisabled;
            MacrosDisabled = s.MacrosDisabled;
            MultiPointDisabled = s.MultiPointDisabled;
            CaptionsDisabled = s.CaptionsDisabled;

            AccountsEnabled = s.AccountsEnabled;
            AccountsPlacement = s.AccountsPlacement;
            AccountsWindowTopMost = s.AccountsWindowTopMost;
            RobloxMultiInstance = s.RobloxMultiInstance;
            RobloxCrashGuard = s.RobloxCrashGuard;
            RobloxRejoinOnDrop = s.RobloxRejoinOnDrop;
            RobloxGameNotices = s.RobloxGameNotices;
            RobloxSmootherPlay = s.RobloxSmootherPlay;
            RobloxRepairLinks = s.RobloxRepairLinks;
            RobloxAntiAfk = s.RobloxAntiAfk;
            RobloxAntiAfkMinutes = s.RobloxAntiAfkMinutes;
            RobloxAntiAfkSkip = s.RobloxAntiAfkSkip != null
                ? new System.Collections.Generic.List<long>(s.RobloxAntiAfkSkip)
                : new System.Collections.Generic.List<long>();
            RecentRobloxGames = s.RecentRobloxGames != null
                ? new System.Collections.Generic.List<string>(s.RecentRobloxGames)
                : new System.Collections.Generic.List<string>();
            AccountApiEnabled = s.AccountApiEnabled;
            AccountApiPort = s.AccountApiPort;
            AccountApiToken = s.AccountApiToken;
            AutoLockOnTabSwitch = s.AutoLockOnTabSwitch;
            VaultIdleLockMinutes = s.VaultIdleLockMinutes;
            LoginBrowser = s.LoginBrowser;
        }

        /// <summary>
        /// Guards against missing nested objects after deserialization of an older
        /// or partial settings file.
        /// </summary>
        public void EnsureConsistency()
        {
            if (StartStopHotkey == null)
            {
                StartStopHotkey = new HotkeyDefinition(System.Windows.Forms.Keys.F6);
            }

            if (PickPositionHotkey == null)
            {
                PickPositionHotkey = new HotkeyDefinition(System.Windows.Forms.Keys.F7);
            }

            if (EmergencyStopHotkey == null)
            {
                EmergencyStopHotkey = new HotkeyDefinition(System.Windows.Forms.Keys.F8);
            }

            if (LastProfileName == null)
            {
                LastProfileName = string.Empty;
            }

            // A hand-edited or older settings file can carry a port the server would refuse to bind
            // (privileged, or not a port at all). Put it back on the default rather than leaving the
            // API permanently unable to start with nothing on screen to explain why.
            if (AccountApiPort < 1024 || AccountApiPort > 65535)
            {
                AccountApiPort = 7963;
            }

            // Anti-AFK presses at least every 18 minutes: Roblox disconnects at 20 (a hand-edited 0 pressed every look).
            if (RobloxAntiAfkMinutes < 1 || RobloxAntiAfkMinutes > 18) { RobloxAntiAfkMinutes = 15; }
            if (RobloxAntiAfkSkip == null) { RobloxAntiAfkSkip = new System.Collections.Generic.List<long>(); }
            // Test builds of round 46 learned accounts to launch on the newest Roblox copy for good ("RobloxNewestClientUsers").
            // Round 63 found the cause was a picked version Roblox no longer plays, for every account alike: launches now start
            // the version Roblox plays, and the old list is dropped rather than carried along as an unknown field.
            UnknownFields?.Remove("RobloxNewestClientUsers");

            // One entry per tab, in lower case, and never Accounts (AccountsPlacement says where that one lives).
            var windowed = new System.Collections.Generic.List<string>();
            if (WindowedTabs != null)
            {
                foreach (string key in WindowedTabs)
                {
                    if (string.IsNullOrWhiteSpace(key)) { continue; }
                    string k = key.Trim().ToLowerInvariant();
                    if (k == "accounts" || windowed.Contains(k)) { continue; }
                    windowed.Add(k);
                }
            }
            WindowedTabs = windowed;
            // A loaded file's dictionary compares case-SENSITIVELY; this one is looked up by tab key.
            var places = new System.Collections.Generic.Dictionary<string, TabWindowPlace>(System.StringComparer.OrdinalIgnoreCase);
            if (TabWindowPlaces != null)
            {
                foreach (var kv in TabWindowPlaces)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null) { places[kv.Key.Trim()] = kv.Value; }
                }
            }
            TabWindowPlaces = places;

            EnsureBindings();
        }

        /// <summary>
        /// Makes sure <see cref="Bindings"/> is populated. If it is empty (a fresh
        /// install or an older settings file), it is seeded from the factory
        /// defaults and then overridden with any legacy single-hotkey values so the
        /// user's previous Start/Pick/Emergency keys carry over. Any actions missing
        /// from a partial list are added with their default binding.
        /// </summary>
        public void EnsureBindings()
        {
            if (Bindings == null)
            {
                Bindings = new System.Collections.Generic.List<HotkeyBinding>();
            }

            bool freshlySeeded = Bindings.Count == 0;
            if (freshlySeeded)
            {
                Bindings = HotkeyActions.DefaultBindings();

                // Carry over legacy values from pre-Bindings settings files.
                ApplyLegacy(HotkeyAction.ToggleStartStop, StartStopHotkey);
                ApplyLegacy(HotkeyAction.PickPosition, PickPositionHotkey);
                ApplyLegacy(HotkeyAction.EmergencyStop, EmergencyStopHotkey);
            }

            // Add any actions that are not present yet (e.g. new actions added in a
            // later version) using their defaults, and drop null entries.
            Bindings.RemoveAll(b => b == null);
            foreach (var info in HotkeyActions.All)
            {
                if (GetBinding(info.Action) == null)
                {
                    Bindings.Add(new HotkeyBinding(info.Action, info.Default.Clone()));
                }
            }

            foreach (var b in Bindings)
            {
                if (b.Hotkey == null)
                {
                    b.Hotkey = new HotkeyDefinition();
                }
            }
        }

        /// <summary>
        /// Writes the three legacy single-hotkey properties back from <see cref="Bindings"/>.
        ///
        /// Those properties are the pre-Bindings format. Nothing in Tempo READS them any
        /// more — <see cref="EnsureBindings"/> migrates them in once, on the first load of
        /// an old settings file, and after that they were never touched again. So they sat
        /// in settings.json frozen at whatever the keys were before the migration,
        /// disagreeing with the real bindings forever, for two bad outcomes:
        ///
        ///   * anyone reading settings.json — the user, a support question, a backup diff —
        ///     sees a Start/Pick/Emergency key that is simply not the one in use;
        ///   * they are still the migration fallback. Should Bindings ever come back empty
        ///     from a partial or hand-edited file, EnsureBindings would seed from these and
        ///     silently RESURRECT keys the user changed long ago.
        ///
        /// Keeping them current costs three assignments per save and fixes both. It also
        /// keeps the downgrade path honest: an older Tempo reading this file gets the keys
        /// the user actually has, which matters here because moving between a test build
        /// and the release is routine.
        /// </summary>
        public void SyncLegacyHotkeys()
        {
            // Populate first, ALWAYS. Deriving from an empty Bindings would hand back the
            // unbound fallback for all three and blank the legacy properties — destroying
            // the very migration source they exist to be. That is reachable: SettingsManager
            // returns CreateDefault() un-ensured when there is no file or it cannot be read,
            // and MainForm saves immediately after load for the language auto-detect, so the
            // first save of a fresh install would run this against a Bindings list that
            // nothing had seeded yet. EnsureBindings is idempotent and cheap.
            EnsureBindings();

            StartStopHotkey = HotkeyFor(HotkeyAction.ToggleStartStop).Clone();
            PickPositionHotkey = HotkeyFor(HotkeyAction.PickPosition).Clone();
            EmergencyStopHotkey = HotkeyFor(HotkeyAction.EmergencyStop).Clone();
        }

        private void ApplyLegacy(HotkeyAction action, HotkeyDefinition legacy)
        {
            if (legacy == null || !legacy.IsValid)
            {
                return;
            }

            HotkeyBinding binding = GetBinding(action);
            if (binding != null)
            {
                binding.Hotkey = legacy.Clone();
            }
        }

        /// <summary>Returns the binding for an action, or null if absent.</summary>
        public HotkeyBinding GetBinding(HotkeyAction action)
        {
            if (Bindings == null)
            {
                return null;
            }

            foreach (var b in Bindings)
            {
                if (b != null && b.Action == action)
                {
                    return b;
                }
            }

            return null;
        }

        /// <summary>Returns the hotkey for an action, or an empty (unbound) one.</summary>
        public HotkeyDefinition HotkeyFor(HotkeyAction action)
        {
            HotkeyBinding b = GetBinding(action);
            return b != null && b.Hotkey != null ? b.Hotkey : new HotkeyDefinition();
        }
    }
}

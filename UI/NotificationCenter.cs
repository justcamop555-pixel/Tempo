using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace AutoClicker.UI
{
    /// <summary>
    /// Owns Tempo's custom notification pop-ups: a stack of <see cref="NotificationToastForm"/>
    /// cards anchored to a screen corner. Anything in the app — a milestone, a caption
    /// warning, or a MIRRORED Windows notification from another app — calls
    /// <see cref="Notify"/>, and the centre creates a card, animates it in, and reflows
    /// the stack as cards come and go.
    ///
    /// Thread-safe entry point: <see cref="Notify"/> may be called from any thread (the
    /// notification mirror polls on a background timer). It marshals onto the owner's UI
    /// thread before touching any Form. A small cap keeps at most a handful of cards on
    /// screen at once; the rest queue and appear as slots free up, so a burst of toasts
    /// can't paper over the whole screen.
    /// </summary>
    public sealed class NotificationCenter : IDisposable
    {
        private readonly Form _owner;
        private readonly Func<Theme> _theme;
        private readonly Func<int> _corner;          // AppSettings.NotificationCorner
        private readonly Func<int> _durationMs;      // AppSettings.NotificationDurationSeconds * 1000

        private readonly List<NotificationToastForm> _active = new List<NotificationToastForm>();
        // A list used as a FIFO, not a Queue: a repeat has to be able to find its twin
        // among the waiting cards and count itself onto it, which needs indexing.
        private readonly List<Pending> _queue = new List<Pending>();
        private const int MaxVisible = 5;

        /// <summary>
        /// How many cards may wait behind the visible five. The queue used to be
        /// unbounded: one chatty app could leave dozens waiting, each holding its icon
        /// and hero bitmap, and — since each card is on screen for seconds — they would
        /// still be arriving minutes after the thing they were about.
        /// </summary>
        private const int MaxQueued = 12;

        /// <summary>
        /// A queued card older than this is not worth showing any more. "A run finished"
        /// arriving a minute late is a lie about the present; the history keeps it.
        /// </summary>
        private const int StaleAfterMs = 60000;

        /// <summary>
        /// How many cards may stay up until dismissed at once. Windows keeps a reminder, an alarm or a call
        /// on screen until it is dismissed, and so does the card — but a page firing a dozen "reminders"
        /// must not pin a column of cards that each need a click. The rest get Windows' long time instead.
        /// </summary>
        private const int MaxKept = 3;

        /// <summary>How long Windows shows a toast that asks for the long duration (duration="long").</summary>
        private const int LongDwellMs = 25000;

        private bool _disposed;

        private struct Pending
        {
            public string App, Title, Body;
            public ToastKind Kind;
            public Image Icon;
            public Image Hero;
            public Image Logo;                   // the picture beside the text (a mirrored toast's)
            public Utils.NotificationExtras Extras;
            public Action OnActivate;
            public DateTime RaisedUtc;    // when it was RAISED, so the history stays honest
            public long RaisedTick;       // monotonic, for the staleness test
            public int Repeats;           // folded-in twins that arrived while it waited
            public Action OnShown;        // every folded-in twin's too — run if (and when) it shows
        }

        /// <summary>Total cards shown this session (for Live Debug).</summary>
        public int ShownCount { get; private set; }

        /// <summary>Cards currently on screen (for Live Debug).</summary>
        public int ActiveCount => _active.Count;

        /// <summary>Cards waiting for a free slot behind the visible cap (for Live Debug).</summary>
        public int QueuedCount => _queue.Count;

        /// <summary>Cards not shown because Windows said it wasn't a good moment.</summary>
        public int SuppressedCount { get; private set; }

        /// <summary>
        /// How many repeats were folded onto a card already on screen instead of
        /// stacking a duplicate. Surfaced in Live debug so the collapsing is visible
        /// rather than looking like notifications going missing.
        /// </summary>
        public int RepeatsCollapsed { get; private set; }

        /// <summary>Why the last suppressed card was held back.</summary>
        public string LastSuppressedReason { get; private set; }

        /// <summary>
        /// Cards that waited behind the visible stack and were then dropped rather than
        /// shown — too old by the time there was room, or the screen had meanwhile gone
        /// fullscreen. Surfaced in Live debug; every one is in the history with a reason.
        /// </summary>
        public int DroppedFromQueueCount { get; private set; }

        /// <summary>
        /// Called when someone right-clicks a MIRRORED card and chooses to mute that app.
        /// Optional: without it the card's menu offers only "Dismiss".
        /// </summary>
        private readonly Action<string> _muteApp;

        // ── Quiet spells (round 50): Windows locked, or a full-screen app in front ─────────────────────────────
        //
        // A card raised while Windows was locked went up on a desktop nobody could see, counted down and went — recorded
        // as SHOWN. The AFK player this app is for locks the PC (Win+L) and comes back to nothing: "Roblox crashed for X…"
        // came and went at 3 a.m. Now, while Windows is locked, cards on screen stand still and new ones are kept in the
        // history as missed; and a card already up when a full-screen app comes to the front goes, as one raised then
        // would never have come up (they are topmost: one waiting to be dismissed sat over the game). Either way, once the
        // screen is the user's again, ONE card says what was missed, and a click opens the history.
        private readonly Func<bool> _locked;
        private readonly Action _openHistory;
        private readonly Func<Image> _ownIcon;
        private readonly List<string> _missedTitles = new List<string>();
        private int _missedInSpell;
        private bool _spellLocked;
        private Timer _watch;
        /// <summary>How often the centre looks again while cards are up or something was missed.</summary>
        private const int WatchMs = 2000;
        /// <summary>How many missed messages the summary names.</summary>
        private const int SummaryNames = 3;

        /// <summary>Cards cleared because a full-screen app came up over them, and summaries shown (for Live debug).</summary>
        public int ClearedForFullscreen { get; private set; }
        public int SummariesShown { get; private set; }

        /// <summary>Test seam: where the cards go (a harness puts them off every screen). Tempo itself never sets it.</summary>
        internal static Func<Rectangle> WorkAreaForTest;

        public NotificationCenter(Form owner, Func<Theme> theme, Func<int> corner, Func<int> durationMs,
                                  Action<string> muteApp = null, Func<bool> locked = null, Action openHistory = null,
                                  Func<Image> ownIcon = null)
        {
            _owner = owner;
            _theme = theme ?? (() => Theme.ForKind(Models.ThemeKind.Dark));
            _corner = corner ?? (() => 0);
            _durationMs = durationMs ?? (() => 5000);
            _muteApp = muteApp;
            _locked = locked;
            _openHistory = openHistory;
            _ownIcon = ownIcon;
        }

        /// <summary>Windows is locked now (nobody can see a card).</summary>
        private bool Locked()
        {
            Func<bool> f = _locked;
            if (f == null) { return false; }
            try { return f(); } catch { return false; }
        }

        /// <summary>One message missed in the current quiet spell, for the summary after it.</summary>
        private void NoteMissed(string appName, string title, bool locked)
        {
            _missedInSpell++;
            if (locked) { _spellLocked = true; }
            string app = (appName ?? "").Trim(), what = (title ?? "").Trim();
            if (what.Length == 0) { what = app; }
            else if (app.Length > 0 && !string.Equals(app, "Tempo", StringComparison.Ordinal)) { what = app + ": " + what; }
            if (what.Length > 0 && _missedTitles.Count < 20 && !_missedTitles.Contains(what)) { _missedTitles.Add(what); }
            StartWatch();
        }

        private void StartWatch()
        {
            if (_disposed) { return; }
            if (_watch == null)
            {
                _watch = new Timer { Interval = WatchMs };
                _watch.Tick += (s, e) => OnWatch();
            }
            if (!_watch.Enabled) { _watch.Start(); }
        }

        /// <summary>
        /// Every couple of seconds while cards are up or something was missed: a full-screen app come to the front clears
        /// the cards; Windows locked sends what was waiting to the history; the screen the user's again, the summary.
        /// </summary>
        private void OnWatch()
        {
            if (_disposed) { _watch?.Stop(); return; }
            try
            {
                if (Locked())
                {
                    // Waiting cards would only arrive stale after the unlock: missed now, and in the summary.
                    if (_queue.Count > 0)
                    {
                        SuppressedCount += _queue.Count;
                        LastSuppressedReason = LockedReason;
                        foreach (Pending p in _queue) { DropPending(p, LockedReason); NoteMissed(p.App, p.Title, true); }
                        _queue.Clear();
                    }
                    return;   // the cards on screen stand still (PausedWhen)
                }
                if (Utils.GamePresence.ShouldHoldNotifications(out string holdReason))
                {
                    ClearForFullscreen(holdReason);
                    return;
                }
                if (_missedInSpell > 0) { ShowSummary(); }
                if (_active.Count == 0 && _missedInSpell == 0) { _watch.Stop(); }
            }
            catch (Exception ex) { Utils.Logger.Swallow("NotificationCenter.OnWatch", ex); }
        }

        /// <summary>The history's word for a card held back while Windows was locked.</summary>
        private const string LockedReason = "Windows was locked";

        /// <summary>
        /// A full-screen app came to the front with cards up: they go, as a card raised now would never come up. One that
        /// waited to be dismissed (a reminder, a call) is in the history as missed, and in the summary; waiting ones too.
        /// One the pointer is on stays — someone is reading it.
        /// </summary>
        private void ClearForFullscreen(string reason)
        {
            foreach (Pending p in _queue) { DropPending(p, reason); NoteMissed(p.App, p.Title, false); }
            SuppressedCount += _queue.Count;
            _queue.Clear();
            foreach (NotificationToastForm card in _active.ToArray())
            {
                if (card.IsDisposed || card.IsHovered || card.Leaving) { continue; }
                if (card.StaysUntilDismissed)
                {
                    Utils.NotificationHistory.Add(card.AppName, card.TitleText, card.BodyText, card.KindOf.ToString(),
                        Utils.NotificationHistory.Outcome.Missed, reason + " before it was read", null, card.ExtrasOf);
                    NoteMissed(card.AppName, card.TitleText, false);
                }
                ClearedForFullscreen++;
                Utils.Logger.Info("[Notify] card cleared (" + reason + "): " + (card.AppName ?? "?") + ": " + (card.TitleText ?? "").Trim());
                try { card.BeginDismiss(); } catch { }
            }
        }

        /// <summary>
        /// The screen is the user's again: one card for everything the quiet spell kept from them, named (the first few),
        /// and a click opens the history, where each one is whole.
        /// </summary>
        private void ShowSummary()
        {
            int n = _missedInSpell;
            bool locked = _spellLocked;
            var names = new List<string>(_missedTitles);
            _missedInSpell = 0;
            _spellLocked = false;
            _missedTitles.Clear();
            if (n <= 0) { return; }
            string title = locked
                ? (n == 1 ? Utils.Localization.T("While Windows was locked: 1 notification")
                          : Utils.Localization.F("While Windows was locked: {0} notifications", n))
                : (n == 1 ? Utils.Localization.T("While a full-screen app was in front: 1 notification")
                          : Utils.Localization.F("While a full-screen app was in front: {0} notifications", n));
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < names.Count && i < SummaryNames; i++)
            {
                if (sb.Length > 0) { sb.Append(" · "); }
                sb.Append(names[i]);
            }
            if (names.Count > SummaryNames) { sb.Append(" …"); }
            if (_openHistory != null)
            {
                if (sb.Length > 0) { sb.Append('\n'); }
                sb.Append(Utils.Localization.T(n == 1 ? "Click to read it in the notification history."
                                                      : "Click to read them in the notification history."));
            }
            Image icon = null;
            try { icon = _ownIcon?.Invoke(); } catch { }
            SummariesShown++;
            Utils.Logger.Info("[Notify] " + n + " notification(s) missed while " + (locked ? "Windows was locked" : "a full-screen app was in front")
                              + " — one card says so now.");
            ShowOrQueue("Tempo", title, sb.ToString(), ToastKind.Info, icon, null, _openHistory);
        }

        /// <summary>
        /// Gives the cards on screen the current theme (the main window's theme change). New cards take it
        /// when they come up; the ones already up — a reminder can stay until dismissed — kept the old one.
        /// UI thread.
        /// </summary>
        public void ApplyTheme()
        {
            Theme now;
            try { now = _theme(); } catch { return; }
            foreach (NotificationToastForm card in _active.ToArray())
            {
                try { card.ApplyTheme(now); }
                catch (Exception ex) { Utils.Logger.Swallow("NotificationCenter.ApplyTheme", ex); }
            }
        }

        /// <summary>
        /// Shows a notification card. Safe to call from any thread. Newest cards appear
        /// nearest the chosen corner and push older ones away. <paramref name="onShown"/> runs
        /// once the message is really on screen — as its own card, or counted "×N" on the card
        /// already saying it — and never when it is held back or dropped; the mirror removes
        /// Windows' own copy through it. <paramref name="extras"/> and <paramref name="logo"/> are
        /// what a mirrored toast said beyond its text (null for Tempo's own).
        /// </summary>
        public void Notify(string appName, string title, string body, ToastKind kind,
                           Image icon = null, Image hero = null, Action onActivate = null,
                           Action onShown = null, Utils.NotificationExtras extras = null, Image logo = null)
        {
            NotifyCard(appName, title, body, kind, icon, hero, onActivate, onShown, extras, logo);
        }

        /// <summary>
        /// Same as <see cref="Notify"/>, but hands back the card it created so the caller
        /// can upgrade it in place later (see NotificationToastForm.UpdateSource).
        /// Returns null when the card was queued behind a full stack, or on any failure.
        /// </summary>
        public NotificationToastForm NotifyCard(string appName, string title, string body, ToastKind kind,
                                                Image icon = null, Image hero = null, Action onActivate = null,
                                                Action onShown = null, Utils.NotificationExtras extras = null,
                                                Image logo = null)
        {
            if (_disposed) { Release(icon, hero, logo); return null; }
            try
            {
                if (_owner == null || _owner.IsDisposed) { Release(icon, hero, logo); return null; }
                if (_owner.InvokeRequired)
                {
                    _owner.BeginInvoke((Action)(() => ShowOrQueue(appName, title, body, kind, icon, hero, onActivate, onShown, extras, logo)));
                    return null;   // created on the UI thread a moment from now
                }
                return ShowOrQueue(appName, title, body, kind, icon, hero, onActivate, onShown, extras, logo);
            }
            catch { Release(icon, hero, logo); return null; }
        }

        /// <summary>Frees a card's pictures when it will never be shown (two slots may hold one image).</summary>
        private static void Release(Image icon, Image hero, Image logo)
        {
            try { icon?.Dispose(); } catch { }
            try { if (hero != null && !ReferenceEquals(hero, icon)) { hero.Dispose(); } } catch { }
            try { if (logo != null && !ReferenceEquals(logo, icon) && !ReferenceEquals(logo, hero)) { logo.Dispose(); } } catch { }
        }

        /// <summary>Runs each <c>onShown</c> handed in for a message that is now on screen; one failing stops none.</summary>
        private static void FireShown(Action onShown)
        {
            if (onShown == null) { return; }
            foreach (Delegate d in onShown.GetInvocationList())
            {
                try { ((Action)d)(); }
                catch (Exception ex) { Utils.Logger.Swallow("NotificationCenter.onShown", ex); }
            }
        }

        private NotificationToastForm ShowOrQueue(string appName, string title, string body, ToastKind kind, Image icon,
                                                  Image hero, Action onActivate, Action onShown = null,
                                                  Utils.NotificationExtras extras = null, Image logo = null)
        {
            if (_disposed) { Release(icon, hero, logo); return null; }

            // Windows locked (round 50): a card now goes up where nobody can see it, and is gone before anyone could. Kept in
            // the history as missed, and named in the one card that follows the unlock (OnWatch).
            if (Locked())
            {
                SuppressedCount++;
                LastSuppressedReason = LockedReason;
                Utils.Logger.Info("[Notify] card held back (Windows is locked) — kept for after the unlock: "
                                  + (string.IsNullOrWhiteSpace(appName) ? "?" : appName.Trim()) + ": " + (title ?? "").Trim());
                Utils.NotificationHistory.Add(appName, title, body, kind.ToString(),
                    Utils.NotificationHistory.Outcome.Missed, LockedReason, null, extras, hero);
                NoteMissed(appName, title, true);
                Release(icon, hero, logo);
                return null;
            }

            // Don't put a card on screen while Windows says not to.
            //
            // These cards are Tempo's own topmost windows, so none of Windows' own
            // suppression reached them: a card would appear over a fullscreen game —
            // and this is an auto-clicker, so that is exactly where people are — or over
            // a presentation, showing whatever a mirrored notification happened to say
            // to the whole room. Windows hides its own toasts in both situations by
            // default; Tempo now asks the same shell API before showing anything.
            //
            // DROPPED rather than queued, which is what Windows does too: a queue would
            // empty itself into a burst of stale cards the moment the game closed. A
            // mirrored notification is still sitting in the Action Center, and Tempo's
            // own messages are about a moment that has passed. The count is surfaced in
            // Live debug so this is never silent.
            if (Utils.GamePresence.ShouldHoldNotifications(out string holdReason))
            {
                SuppressedCount++;
                LastSuppressedReason = holdReason;
                // The dropped card is named as "<app>: <title>". It used to append the
                // title alone straight after the reason, which read as though the reason
                // named an app — "a fullscreen app is running: Notifications are working"
                // reported Tempo's own test message as the offending fullscreen app.
                Utils.Logger.Info("[Notify] card suppressed (" + holdReason + ") — dropped: " +
                                  (string.IsNullOrWhiteSpace(appName) ? "?" : appName.Trim()) +
                                  ": " + (title ?? "").Trim());

                // Dropping the CARD is right; dropping the message is not. This is the
                // one path where the user cannot possibly have seen it, so it is the
                // path the history exists for.
                Utils.NotificationHistory.Add(appName, title, body, kind.ToString(),
                    Utils.NotificationHistory.Outcome.Missed, holdReason, null, extras, hero);
                // …and named in the one card that follows once the full-screen app is gone (round 50, OnWatch).
                NoteMissed(appName, title, false);
                Release(icon, hero, logo);
                return null;
            }

            // Already saying exactly this? Count it on the card that is up rather than
            // stacking an identical twin.
            //
            // A warning that fires on a loop — a device that keeps dropping, an app that
            // re-notifies — used to produce a column of identical cards, each asking for
            // the same attention for the same fact, and each pushing the ones the user
            // had not read yet off the bottom of the stack. One card marked "×3" says
            // more and costs less. Only cards still on screen are considered, so a
            // message repeated minutes later is a genuinely new event and appears again.
            string sender = extras?.Sender ?? "";
            for (int i = 0; i < _active.Count; i++)
            {
                if (!_active[i].Matches(appName, title, body, sender)) { continue; }
                _active[i].Repeat(DurationFor(title, body, extras));
                RepeatsCollapsed++;
                Utils.NotificationHistory.Add(appName, title, body, kind.ToString(),
                    Utils.NotificationHistory.Outcome.Repeated, "", null, extras);
                FireShown(onShown);   // on screen: counted on the card that is up
                Release(icon, hero, logo);
                return _active[i];
            }

            // …and the same for a card still WAITING behind the visible stack. Collapsing
            // only against what was on screen meant a burst of one repeated warning filled
            // the queue with identical copies, which then arrived one at a time — the very
            // column of twins the collapsing exists to prevent, just delayed.
            for (int i = 0; i < _queue.Count; i++)
            {
                Pending q = _queue[i];
                if (!SameMessage(q.App, q.Title, q.Body, q.Extras?.Sender, appName, title, body, sender)) { continue; }
                q.Repeats++;
                q.OnShown += onShown;   // run if the waiting card is ever shown
                _queue[i] = q;
                RepeatsCollapsed++;
                Utils.NotificationHistory.Add(appName, title, body, kind.ToString(),
                    Utils.NotificationHistory.Outcome.Repeated, "", null, extras);
                Release(icon, hero, logo);
                return null;
            }

            if (_active.Count >= MaxVisible)
            {
                // A queued card is NOT written to the history yet: it is not yet known
                // whether it will be shown or dropped, and the entry carries the time it
                // was raised either way (see RaisedUtc), so nothing is lost by waiting.
                var pending = new Pending
                {
                    App = appName, Title = title, Body = body, Kind = kind,
                    Icon = icon, Hero = hero, Logo = logo, Extras = extras, OnActivate = onActivate,
                    RaisedUtc = DateTime.UtcNow, RaisedTick = Environment.TickCount64, Repeats = 1,
                    OnShown = onShown
                };

                // Full. Drop the OLDEST waiting card, not this one: in a burst the newest
                // message is the one that still describes the present.
                if (_queue.Count >= MaxQueued)
                {
                    Pending oldest = _queue[0];
                    _queue.RemoveAt(0);
                    DropPending(oldest, "a burst of notifications filled the queue");
                }
                _queue.Add(pending);
                return null;
            }

            // Recorded here rather than in SpawnCard so the entry is written at the moment
            // the card was raised — the history is about what Tempo had to say and when,
            // not about window management.
            Utils.NotificationHistory.Add(appName, title, body, kind.ToString(),
                Utils.NotificationHistory.Outcome.Shown, "", null, extras, hero);
            // Before the card is built, not after: what it does (removing Windows' copy) runs off
            // this thread, and the sooner it starts the less the two overlap on screen.
            FireShown(onShown);
            return SpawnCard(appName, title, body, kind, icon, hero, onActivate, extras, logo);
        }

        /// <summary>
        /// How long this card should stay up. The user's "Show (s)" is the FLOOR, not the
        /// whole story: a one-line "Screenshot copied" and a five-line chat message both
        /// vanishing after the same 5 s meant the long one was gone before it could be
        /// read. Extra time is granted by reading length (~200 wpm, the pace Windows
        /// paces its own toasts at), capped so nothing camps on screen.
        /// </summary>
        private int DurationFor(string title, string body, Utils.NotificationExtras extras = null)
        {
            int baseMs = _durationMs();
            try
            {
                int chars = (title ?? "").Length + (body ?? "").Length;
                // ~5.5 chars/word at 200 wpm ≈ 60 ms per character, plus a moment to
                // notice the card at all.
                int readMs = 700 + chars * 60;
                int want = Math.Max(baseMs, readMs);
                // Never more than 3× the chosen duration, and never past 20 s.
                int ms = Math.Min(want, Math.Min(baseMs * 3, 20000));
                // A toast that asked Windows for its long duration gets as long here.
                return extras != null && extras.LongDuration ? Math.Max(ms, LongDwellMs) : ms;
            }
            catch { return baseMs; }
        }

        // When several cards land together their timers are nudged apart, so they expire
        // one after another instead of the whole stack blinking out at once.
        private long _lastSpawnTick;

        private NotificationToastForm SpawnCard(string appName, string title, string body, ToastKind kind, Image icon, Image hero,
                                                Action onActivate, Utils.NotificationExtras extras = null, Image logo = null)
        {
            int ms = DurationFor(title, body, extras);

            // Stagger: if another card appeared moments ago, hold this one a little
            // longer so the stack drains from the bottom up rather than all at once.
            long now = Environment.TickCount64;
            if (_active.Count > 0 && now - _lastSpawnTick < 1500)
            {
                ms += 900 * _active.Count;
                ms = Math.Min(ms, 25000);
            }
            _lastSpawnTick = now;

            // A reminder, an alarm or a call stays until it is dismissed, as Windows keeps it — up to
            // MaxKept at once; past that it gets Windows' long time instead of pinning another card.
            bool keep = ShouldKeep(extras);
            if (!keep && extras != null && extras.StaysUntilDismissed) { ms = Math.Max(ms, LongDwellMs); }

            var card = new NotificationToastForm(_theme(), appName, title, body, kind,
                                                 _corner(), ms, icon, hero, onActivate, extras, logo);
            card.StaysUntilDismissed = keep;
            // Its time stands still while Windows is locked, and the watch looks for a full-screen app over it (round 50).
            card.PausedWhen = _locked;
            StartWatch();
            card.HeightChanged += OnCardHeightChanged;
            card.DismissAllRequested = DismissAll;
            card.CardsOnScreen = () => _active.Count + _queue.Count;

            // Only Tempo's own cards follow the animated logo. Mirrored cards carry the
            // sending app's icon and must keep it — replacing a Discord message's icon
            // with Tempo's is the exact bug the per-app icon lookup exists to prevent.
            // "Tempo" is the literal every internal caller passes; it is the product name,
            // not a translated string, so matching it here is stable.
            bool own = string.Equals(appName, "Tempo", StringComparison.Ordinal);
            card.AnimateAppIcon = own;
            // Only another app's card can be muted — a "mute Tempo" item on Tempo's own
            // card would switch off the thing the user is looking at, from the thing they
            // are looking at, with no obvious way back.
            if (!own) { card.MuteAppRequested = _muteApp; }
            card.Dismissed += OnCardDismissed;
            _active.Add(card);
            ShownCount++;

            // Place the new card at its resting X, then reflow so it slides in to the
            // slot nearest the corner (the others ease away to make room).
            var wa = TargetWorkArea();
            card.MoveTo(card.RestingX(wa), wa.Top, firstShow: true);
            card.Show();
            Reflow();
            return card;
        }

        /// <summary>
        /// The working area of the monitor the pop-ups belong on: the one showing the
        /// Tempo window, falling back to the primary screen. Using ONE screen for every
        /// card (instead of a per-card Screen.PrimaryScreen read) is what keeps the
        /// stack together on one display — the old code let cards scatter across
        /// monitors on a multi-screen setup.
        /// </summary>
        private Rectangle TargetWorkArea()
        {
            if (WorkAreaForTest != null) { return WorkAreaForTest(); }
            try
            {
                if (_owner != null && !_owner.IsDisposed && _owner.IsHandleCreated)
                {
                    // A MINIMIZED window reports bounds at (-32000,-32000), which would
                    // pick the wrong monitor — use its restore bounds instead so cards
                    // land on the screen the window actually lives on.
                    if (_owner.WindowState == FormWindowState.Minimized)
                    {
                        return Screen.FromRectangle(_owner.RestoreBounds).WorkingArea;
                    }
                    return Screen.FromControl(_owner).WorkingArea;
                }
            }
            catch { /* fall through to primary */ }
            return Screen.PrimaryScreen != null
                ? Screen.PrimaryScreen.WorkingArea
                : new Rectangle(0, 0, 1920, 1080);
        }

        private void OnCardDismissed(NotificationToastForm card)
        {
            _active.Remove(card);
            card.HeightChanged -= OnCardHeightChanged;
            try { card.Dispose(); } catch { }
            Reflow();
            DrainQueue();
        }

        /// <summary>A card opened to its whole message (or closed again): the stack makes room.</summary>
        private void OnCardHeightChanged(NotificationToastForm card)
        {
            if (!_disposed) { Reflow(); }
        }

        /// <summary>True when a card saying this should stay until dismissed, and there is room for one more such card.</summary>
        internal bool ShouldKeep(Utils.NotificationExtras extras)
        {
            if (extras == null || !extras.StaysUntilDismissed) { return false; }
            int kept = 0;
            foreach (NotificationToastForm c in _active) { if (c.StaysUntilDismissed) { kept++; } }
            return kept < MaxKept;
        }

        /// <summary>
        /// "Dismiss all", from any card's menu: every card on screen slides away, and what was still
        /// waiting is dropped rather than arriving the moment the screen clears. Every dropped one is
        /// in the history with the reason.
        /// </summary>
        public void DismissAll()
        {
            if (_disposed) { return; }
            for (int i = 0; i < _queue.Count; i++) { DropPending(_queue[i], "you dismissed all notifications"); }
            _queue.Clear();
            foreach (NotificationToastForm c in _active.ToArray())
            {
                try { c.BeginDismiss(); } catch { }
            }
        }

        /// <summary>
        /// A slot freed up — release the next waiting card, if it is still worth showing.
        ///
        /// Both tests here were missing, and both matter most in the situation Tempo is
        /// built for. The queue was filled while five cards were up; by the time a slot
        /// frees, a game may have gone fullscreen — and the queue walked straight past the
        /// guard in ShowOrQueue and painted over it. And a card that has been waiting
        /// minutes is no longer news; it arrives looking like something that just happened.
        /// Dropped cards are written to the history with their ORIGINAL time and the reason.
        /// </summary>
        private void DrainQueue()
        {
            // Nothing may go on screen at all right now: drop the lot, exactly as a card
            // raised during a game is dropped rather than queued. Holding them would only
            // spill a burst of stale cards the moment the game closed.
            if (_queue.Count > 0 && Utils.GamePresence.ShouldHoldNotifications(out string holdReason))
            {
                SuppressedCount += _queue.Count;
                LastSuppressedReason = holdReason;
                for (int i = 0; i < _queue.Count; i++) { DropPending(_queue[i], holdReason); NoteMissed(_queue[i].App, _queue[i].Title, false); }
                _queue.Clear();
                return;
            }

            while (_queue.Count > 0 && _active.Count < MaxVisible)
            {
                Pending p = _queue[0];
                _queue.RemoveAt(0);

                long waited = Environment.TickCount64 - p.RaisedTick;
                if (waited > StaleAfterMs)
                {
                    DropPending(p, "it was still waiting " + (waited / 1000) + "s later");
                    continue;
                }

                Utils.NotificationHistory.Add(p.App, p.Title, p.Body, p.Kind.ToString(),
                    Utils.NotificationHistory.Outcome.Shown, "", p.RaisedUtc, p.Extras, p.Hero);
                FireShown(p.OnShown);   // it and every twin folded into it while it waited
                NotificationToastForm spawned =
                    SpawnCard(p.App, p.Title, p.Body, p.Kind, p.Icon, p.Hero, p.OnActivate, p.Extras, p.Logo);

                // Twins that arrived while it waited become the "×3" badge, so the card
                // says what actually happened instead of arriving as a single event.
                if (spawned != null && p.Repeats > 1)
                {
                    for (int r = 1; r < p.Repeats; r++) { spawned.Repeat(DurationFor(p.Title, p.Body, p.Extras)); }
                }
                break;      // one card per freed slot; the next dismissal releases the next
            }
        }

        /// <summary>A waiting card that will never be shown: record it, free its bitmaps.</summary>
        private void DropPending(Pending p, string reason)
        {
            DroppedFromQueueCount++;
            LastSuppressedReason = reason;
            Utils.Logger.Info("[Notify] queued card dropped (" + reason + "): "
                              + (string.IsNullOrWhiteSpace(p.App) ? "?" : p.App.Trim())
                              + ": " + (p.Title ?? "").Trim());
            Utils.NotificationHistory.Add(p.App, p.Title, p.Body, p.Kind.ToString(),
                Utils.NotificationHistory.Outcome.Missed, reason, p.RaisedUtc, p.Extras, p.Hero);
            Release(p.Icon, p.Hero, p.Logo);
        }

        /// <summary>The same message from the same sender — two web sites sending "New message" through one browser are two messages.</summary>
        private static bool SameMessage(string app1, string title1, string body1, string sender1,
                                        string app2, string title2, string body2, string sender2)
        {
            return string.Equals(app1 ?? "", app2 ?? "", StringComparison.Ordinal)
                   && string.Equals(title1 ?? "", title2 ?? "", StringComparison.Ordinal)
                   && string.Equals(body1 ?? "", body2 ?? "", StringComparison.Ordinal)
                   && string.Equals(sender1 ?? "", sender2 ?? "", StringComparison.Ordinal);
        }

        /// <summary>
        /// Lays the stack out from the chosen corner. Newest card sits nearest the
        /// corner; each older one is offset away by the card heights plus a gap. Cards
        /// ease toward their assigned Y, so removing one in the middle slides the rest
        /// up (or down) smoothly.
        /// </summary>
        private void Reflow()
        {
            var wa = TargetWorkArea();
            int corner = _corner();
            bool top = corner == 0 || corner == 1;
            // A touch more breathing room between cards — 18 and 14 at 100%, grown with the screen like the
            // cards themselves (they draw in raw pixels and scale their own numbers; see NotificationToastForm).
            float k = _active.Count > 0 ? Math.Max(1f, _active[0].DeviceDpi / 96f) : 1f;
            int margin = (int)Math.Round(18 * k), gap = (int)Math.Round(14 * k);

            // Iterate newest → oldest so the newest is nearest the corner.
            int edge = top ? wa.Top + margin : wa.Bottom - margin;
            for (int i = _active.Count - 1; i >= 0; i--)
            {
                var card = _active[i];

                // Push the LIVE corner onto every card first, so switching the corner
                // setting mid-flight migrates ALL on-screen cards together (RestingX and
                // the slide direction then agree with the stacking below). Without this,
                // older cards kept their creation-time corner and stranded in the old
                // one while new cards went to the new corner.
                card.Corner = corner;

                int x = card.RestingX(wa);
                int y;
                if (top)
                {
                    y = edge;
                    edge += card.Height + gap;
                }
                else
                {
                    edge -= card.Height;
                    y = edge;
                    edge -= gap;
                }

                // The just-added card already got its start position in SpawnCard; every
                // card just eases to the (possibly new-corner) slot assigned here.
                card.MoveTo(x, y, firstShow: false);
            }
        }

        /// <summary>
        /// Re-lays-out the on-screen cards immediately — call when the corner setting
        /// changes so any live pop-ups migrate to the new corner right away instead of
        /// waiting for the next notification. Safe from any thread.
        /// </summary>
        public void Relayout()
        {
            if (_disposed) { return; }
            try
            {
                if (_owner == null || _owner.IsDisposed) { return; }
                if (_owner.InvokeRequired) { _owner.BeginInvoke((Action)Reflow); }
                else { Reflow(); }
            }
            catch { /* owner tearing down */ }
        }

        public void Dispose()
        {
            _disposed = true;
            try { _watch?.Stop(); _watch?.Dispose(); } catch { }
            _watch = null;
            foreach (var c in _active.ToArray())
            {
                try { c.Dismissed -= OnCardDismissed; c.HeightChanged -= OnCardHeightChanged; c.Close(); c.Dispose(); } catch { }
            }
            _active.Clear();
            foreach (var p in _queue) { Release(p.Icon, p.Hero, p.Logo); }
            _queue.Clear();
        }
    }
}

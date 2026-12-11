using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace AutoClicker.UI
{
    /// <summary>
    /// One width, one look and one popup for every tooltip in Tempo.
    ///
    /// Width. WinForms raises a tooltip's maximum width to the whole screen (so that text can
    /// carry its own line breaks), and a ListView row's tip and a toolbar item's tip get the same
    /// treatment — so Windows never wraps any of them: a long help text ran in one line from one
    /// side of the monitor to the other and off its edge (reported with a photo of the
    /// Camera-relative movement tip, ~400 characters on one line). Text set through here is
    /// broken into lines of a readable width first, so Windows sizes the tip to those lines and
    /// keeps it on the screen.
    ///
    /// One popup. Two ToolTip components on one control BOTH pop up, at the same spot, one over
    /// the other — the layout fitter's "full caption" tip landed on top of the help tip of every
    /// caption it shortened (in English: "Show on-screen overlay while running"), and the Set-key
    /// button's hotkey-clash warning on top of its help. Everything set through here is merged:
    /// each control shows one tip, the full caption first, then each text in the order its
    /// component first spoke.
    ///
    /// Look. Only the main window's tooltips were drawn in the theme; the Accounts, Captions and
    /// key-clash tips, Live debug's, About's, the script step's, the chart's, the status bar's
    /// and the fitter's were Windows' bright default — the flash over the dark UI the main ones
    /// had been fixed for — and even the main ones kept the start-up theme after a theme change.
    /// </summary>
    internal static class TipStyle
    {
        // Colours of the theme in use; MainForm hands over every change. Dark until then.
        private static Color _back = Color.FromArgb(45, 45, 48);
        private static Color _fore = Color.WhiteSmoke;
        private static Color _border = Color.FromArgb(70, 70, 74);
        private static Color _accent = Color.FromArgb(139, 92, 246);

        // Round 40 ("improve for tip tool"): room around the words and a thin accent strip at the left, as the cards'
        // title rows have. Windows sizes a tip to its text with a few pixels to spare; a tip whose text Tempo set is
        // made this much larger when it pops up (OnPopup), in 100% pixels.
        private const int PadX = 10, PadY = 7, StripRoom = 6;

        // The size each tooltip component was last given in OnPopup, so OnDraw knows a tip has that room (a tip Tempo did
        // not size — a tool strip's — keeps Windows' size and is drawn as before, without the strip).
        private static readonly ConditionalWeakTable<ToolTip, object> Padded = new ConditionalWeakTable<ToolTip, object>();

        // The font Windows draws tooltips in, and a line about 28 of its line-heights wide —
        // some 60–70 characters, a comfortable measure, and it scales with the display.
        private static readonly Font TipFont = SystemFonts.StatusFont;
        private static readonly Dictionary<char, double> CharWidth = new Dictionary<char, double>();

        /// <summary>Where the layout fitter's full captions show when the control has no other tip.</summary>
        private static readonly ToolTip CaptionTip = new ToolTip
        {
            AutoPopDelay = 20000,
            InitialDelay = 400,
            ReshowDelay = 150,
            ShowAlways = true
        };

        /// <summary>Everything said about one control, by whom, in the order they first said it.</summary>
        private sealed class Parts
        {
            public string Caption;
            public readonly List<ToolTip> Tips = new List<ToolTip>();
            public readonly List<string> Texts = new List<string>();
            public ToolTip Shown;
            /// <summary>What turns a greyed-out control on — shown under its tip only while it is greyed out.</summary>
            public string DisabledNote;
        }

        private static readonly ConditionalWeakTable<Control, Parts> ByControl = new ConditionalWeakTable<Control, Parts>();

        // ── Greyed-out controls (round 51) ──────────────────────────────────────────────────────────────────────────
        //
        // Windows sends no mouse messages to a disabled window: they go to the enabled window under it, its parent. So a
        // tooltip on a greyed-out control never appeared — Set key while the button is a mouse button, the accent picker
        // before "custom accent", every notification option with the pop-ups off, the Accounts buttons before an account
        // is picked: 39 of them on a normal start. That is exactly when people hover to ask why it is grey, and many of
        // those tips say why. Now the parents watch the pointer: resting on a greyed-out control that has a tip shows it,
        // with the control's note on what turns it on (SetDisabledNote), which only ever shows while it is greyed out.
        //
        // Round 53: and in any of Tempo's windows, active or not. Shown for a Control, WinForms shows such a tip only while
        // that Control's window is the active one (ToolTip.Show checks), so with the main window active a tab in a window
        // of its own showed none — nor did any window while another app had the focus — where every other tip shows
        // (ShowAlways). It is shown through the window's handle now, which WinForms takes as it comes; Tempo draws the
        // words itself (WinForms hands such a tip no text), and watches the tip while it is up (WatchHoverTip). Measured
        // on a desktop of the check's own (scratchpad tipowner): no tooltip window has an owner, so a minimised main window
        // never took a tab window's tips with it — the round-52 guess was wrong; the active window was the catch.
        private static readonly ToolTip DisabledTip = new ToolTip
        {
            AutoPopDelay = 20000,
            InitialDelay = 0,
            ReshowDelay = 0,
            ShowAlways = true,
            UseAnimation = false,
            UseFading = false
        };
        private static readonly ConditionalWeakTable<Control, object> WatchedControls = new ConditionalWeakTable<Control, object>();
        private static readonly ConditionalWeakTable<Control, object> WatchedHosts = new ConditionalWeakTable<Control, object>();
        private static Timer _hoverTimer;
        /// <summary>What the pointer rests on: a greyed-out Control, a ToolStripItem, a list row, a drawn part (Part.Key).</summary>
        private static object _hoverTarget;
        /// <summary>The window that gets the pointer's messages for it.</summary>
        private static Control _hoverHost;
        private static bool _hoverShowing;
        private static string _hoverText;
        private static long _hoverShownTick;
        /// <summary>As long as an ordinary tip waits before it shows (the main window's InitialDelay).</summary>
        private const int HoverDelayMs = 450;
        /// <summary>How often a greyed-out control's tip on screen checks the pointer is still on it, and nothing in front.</summary>
        private const int WatchMs = 250;
        /// <summary>Test seam: where the pointer is (a harness's window is off every screen). Tempo itself never sets it.</summary>
        internal static Func<Point> CursorForTest = null;
        /// <summary>Test seam: the window under a point of the screen (a harness's desktop is not the one the pointer is on).</summary>
        internal static Func<Point, IntPtr> WindowAtForTest = null;
        /// <summary>Test seams: the screen area a greyed-out control's tip is kept inside, and where it would show (text, window,
        /// position in it) instead of showing — a harness's window is off every screen, and the tip must not land on one.</summary>
        internal static Func<Point, Rectangle> WorkAreaForTest = null;
        internal static Action<string, Control, Point> ShowForTest = null;

        /// <summary>The theme in use. Every tooltip picks it up the next time it draws.</summary>
        public static void SetTheme(Theme theme)
        {
            if (theme == null) { return; }
            _back = theme.Surface2;
            _fore = theme.Text;
            _border = theme.Border;
            _accent = theme.Accent;
        }

        /// <summary>
        /// Draws <paramref name="tip"/> in the theme, and shows it whichever window is the active one. Safe to call more than once.
        ///
        /// ShowAlways (round 54, "tooltips not showing when touch not click"): without it Windows shows a tip only while the
        /// tool's window is the active one. The main window's component had it; the Accounts tab's, Captions' search box's,
        /// Live debug's, About's and every dialog's did not — so resting the pointer on them showed nothing until a click
        /// had made the window active, while the main window's own tips came up at once.
        /// </summary>
        public static void Apply(ToolTip tip)
        {
            if (tip == null) { return; }
            if (!tip.ShowAlways) { tip.ShowAlways = true; }
            tip.OwnerDraw = true;
            tip.Draw -= OnDraw;
            tip.Draw += OnDraw;
            tip.Popup -= OnPopup;
            tip.Popup += OnPopup;
        }

        /// <summary>
        /// A tip whose text Tempo set (through <see cref="Set"/>) pops up with room around its words and for the accent strip.
        /// Only then: the text is known to be the one Windows measured, so the new size fits it exactly.
        /// </summary>
        private static void OnPopup(object sender, PopupEventArgs e)
        {
            try
            {
                if (!(sender is ToolTip tip)) { return; }
                Padded.Remove(tip);
                Control c = e.AssociatedControl;
                string text;
                if (ShownThrough.TryGetValue(tip, out ThroughShow through))
                {
                    // Shown through a window's handle (ShowAt): a part's tip, a chart's bar — its words as they were handed
                    // over, and its DPI the control's when WinForms names none.
                    text = through.Text;
                    c = c ?? through.For;
                }
                else
                {
                    if (c == null || !ByControl.TryGetValue(c, out Parts parts) || !ReferenceEquals(parts.Shown, tip)) { return; }
                    text = Wrap(Compose(parts, out _));
                }
                if (string.IsNullOrEmpty(text)) { return; }
                Size size = PaddedSize(text, c != null ? c.DeviceDpi : 96);
                // Never smaller than Windows' own (its font may be larger than the one measured here).
                size = new Size(Math.Max(size.Width, e.ToolTipSize.Width), Math.Max(size.Height, e.ToolTipSize.Height));
                e.ToolTipSize = size;
                Padded.AddOrUpdate(tip, size);
            }
            catch (Exception ex) { Utils.Logger.Swallow("TipStyle.OnPopup", ex); }
        }

        /// <summary>The size a tip of (wrapped) <paramref name="text"/> pops up at: its words plus the room around them.</summary>
        private static Size PaddedSize(string text, int dpi)
        {
            float scale = Math.Max(96, dpi) / 96f;
            const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding;
            Size block = TextRenderer.MeasureText(text, TipFont, new Size(int.MaxValue, int.MaxValue), flags);
            return new Size(block.Width + (int)Math.Round((PadX * 2 + StripRoom) * scale) + 2,
                            block.Height + (int)Math.Round(PadY * 2 * scale) + 2);
        }

        /// <summary>
        /// The tooltip a ToolStrip (status bar, menu) shows its items' ToolTipText in, drawn in
        /// the theme. The strip keeps it private, hence the reflection; a runtime without it
        /// simply keeps Windows' look.
        /// </summary>
        public static void Apply(ToolStrip strip)
        {
            if (strip == null) { return; }
            try
            {
                PropertyInfo p = typeof(ToolStrip).GetProperty("ToolTip", BindingFlags.Instance | BindingFlags.NonPublic);
                Apply(p?.GetValue(strip) as ToolTip);
            }
            catch (Exception ex) { Utils.Logger.Swallow("TipStyle.Apply(ToolStrip)", ex); }
        }

        /// <summary>
        /// SetToolTip, in the theme, with the text broken into lines of a readable width — and
        /// merged with whatever any other tooltip component says about the same control, so
        /// one tip shows instead of two on top of each other. Empty text withdraws this
        /// component's part.
        /// </summary>
        public static void Set(ToolTip tip, Control control, string text)
        {
            if (tip == null || control == null) { return; }
            Apply(tip);
            Parts parts = ByControl.GetOrCreateValue(control);
            int i = parts.Tips.IndexOf(tip);
            if (i < 0)
            {
                parts.Tips.Add(tip);
                parts.Texts.Add(text ?? string.Empty);
            }
            else
            {
                // Unchanged: leave it alone. Re-setting a tip that is on screen makes it flicker.
                if (string.Equals(parts.Texts[i], text ?? string.Empty, StringComparison.Ordinal)) { return; }
                parts.Texts[i] = text ?? string.Empty;
            }
            Show(control, parts);
        }

        /// <summary>
        /// The full text of a caption the layout fitter had to shorten. Shown at the top of the
        /// control's tip — alone, or above its help when it has some.
        /// </summary>
        public static void SetCaption(Control control, string fullCaption)
        {
            if (control == null) { return; }
            Parts parts = ByControl.GetOrCreateValue(control);
            if (string.Equals(parts.Caption ?? string.Empty, fullCaption ?? string.Empty, StringComparison.Ordinal)) { return; }
            parts.Caption = fullCaption;
            Show(control, parts);
        }

        /// <summary>
        /// What turns <paramref name="control"/> on when it is greyed out ("Tick “Use a custom accent colour” first."):
        /// shown under its tip while — and only while — it is greyed out. Null or empty takes it away.
        /// </summary>
        public static void SetDisabledNote(Control control, string note)
        {
            if (control == null) { return; }
            Parts parts = ByControl.GetOrCreateValue(control);
            parts.DisabledNote = string.IsNullOrWhiteSpace(note) ? null : note;
            Watch(control);
        }

        /// <summary>
        /// Has the windows that get <paramref name="control"/>'s mouse messages when it is greyed out watch the pointer for
        /// it: every parent up the chain, since a greyed-out card hands them to the first enabled window above it. Kept up to
        /// date when the control, or a parent, moves (a tab opened in a window of its own moves its cards).
        /// </summary>
        private static void Watch(Control control)
        {
            if (control == null || WatchedControls.TryGetValue(control, out _)) { return; }
            WatchedControls.Add(control, null);
            control.ParentChanged += (s, e) => WatchChain(control.Parent);
            control.EnabledChanged += (s, e) => { if (ReferenceEquals(_hoverTarget, control) && control.Enabled) { EndHover(); } };
            control.VisibleChanged += (s, e) => { if (ReferenceEquals(_hoverTarget, control) && !control.Visible) { EndHover(); } };
            WatchChain(control.Parent);
        }

        private static void WatchChain(Control from)
        {
            for (Control p = from; p != null; p = p.Parent)
            {
                if (WatchedHosts.TryGetValue(p, out _)) { continue; }   // its parents are watched with it
                WatchedHosts.Add(p, null);
                Control host = p;
                HookHost(host);
                host.ParentChanged += (s, e) => WatchChain(host.Parent);
            }
        }

        // ── Parts of a window with a tip of their own (round 54) ───────────────────────────────────────────────────────
        //
        // Beside greyed-out controls, Tempo shows the tips of what WinForms shows only while the window is the ACTIVE one,
        // or not as a control at all: a status bar item (ToolStrip.UpdateToolTip shows it through ToolTip.Show for the
        // strip, which refuses an inactive window — round 53 measured that), a list row (the list view's own tooltip has no
        // TTS_ALWAYSTIP, measured: rows explained nothing until a click, and in Windows' bright default look over the dark
        // theme), and buttons a control draws itself. Same rest, same tip (DisabledTip), same watch as the greyed-out ones.

        /// <summary>One part of a window that has a tip: a greyed-out control, a status bar item, a list row, a drawn button.</summary>
        internal sealed class Part
        {
            /// <summary>What it is: the same part gives an equal key (Equals) on every look.</summary>
            public object Key;
            /// <summary>Its words, unwrapped. Empty: nothing to say.</summary>
            public string Text;
        }

        /// <summary>Windows that find their own parts (ItemTips, PartTips), and how.</summary>
        private static readonly ConditionalWeakTable<Control, Func<Point, Part>> PartFinders = new ConditionalWeakTable<Control, Func<Point, Part>>();
        private static readonly ConditionalWeakTable<Control, object> HookedHosts = new ConditionalWeakTable<Control, object>();
        private static readonly ConditionalWeakTable<Control, object> FinderFailed = new ConditionalWeakTable<Control, object>();

        /// <summary>The window's pointer messages, watched once however many reasons it is watched for.</summary>
        private static void HookHost(Control host)
        {
            if (host == null || HookedHosts.TryGetValue(host, out _)) { return; }
            HookedHosts.Add(host, null);
            host.MouseMove += OnHostMouseMove;
            host.MouseLeave += (s, e) =>
            {
                if (ReferenceEquals(_clickedHost, host)) { _clickedHost = null; _clickedKey = null; }
                if (ReferenceEquals(_hoverHost, host)) { EndHover(); }
            };
            host.MouseDown += (s, e) =>
            {
                // A click puts the tip away until the pointer has left what was clicked, as Windows' own tips do.
                if (ReferenceEquals(_hoverHost, host)) { Clicked(host, _hoverTarget); }
            };
            host.Disposed += (s, e) => { if (ReferenceEquals(_hoverHost, host)) { EndHover(); } };
        }

        /// <summary>
        /// Tips for <paramref name="strip"/>'s items (their ToolTipText), shown by Tempo: any time the pointer rests on one,
        /// active window or not. Not for menus — a menu opens on a click, and WinForms shows those (round 54).
        /// </summary>
        public static void ItemTips(ToolStrip strip)
        {
            if (strip == null || strip is ToolStripDropDown || PartFinders.TryGetValue(strip, out _)) { return; }
            strip.ShowItemToolTips = false;   // never WinForms' own on top of this one
            AddPartFinder(strip, pt =>
            {
                ToolStripItem it = strip.GetItemAt(pt);
                return it == null || !it.Available || string.IsNullOrEmpty(it.ToolTipText) ? null : new Part { Key = it, Text = it.ToolTipText };
            });
            // A press on an item is the item's, not the strip's: ToolStrip raises its own MouseDown only between items.
            void HookItem(ToolStripItem it)
            {
                if (it != null) { it.MouseDown += (s, e) => Clicked(strip, it); }
            }
            foreach (ToolStripItem it in strip.Items) { HookItem(it); }
            strip.ItemAdded += (s, e) => HookItem(e.Item);
        }

        /// <summary>A press on <paramref name="key"/> in <paramref name="host"/>: its tip goes, and stays away until the pointer
        /// has left it — as Windows' own tips do.</summary>
        private static void Clicked(Control host, object key)
        {
            _clickedHost = host;
            _clickedKey = key;
            if (ReferenceEquals(_hoverHost, host)) { EndHover(); }
        }

        /// <summary>
        /// Tips for <paramref name="list"/>'s rows (their ToolTipText), shown by Tempo in the theme: any time the pointer rests
        /// on one, active window or not (the list view's own row tips: only while it is, and in Windows' default look).
        /// </summary>
        public static void ItemTips(ListView list)
        {
            if (list == null || PartFinders.TryGetValue(list, out _)) { return; }
            list.ShowItemToolTips = false;
            AddPartFinder(list, pt =>
            {
                // HitTest, not GetItemAt: in a details list it finds the row from any column, not only the first.
                // Quietly nothing when the list can't say (asked on every move: no log line each time).
                ListViewItem it;
                try { it = list.Items.Count == 0 ? null : list.HitTest(pt).Item; } catch { return null; }
                if (it == null) { return null; }
                string text = it.ToolTipText;
                return string.IsNullOrEmpty(text) ? null : new Part { Key = new RowKey(list, it.Index), Text = text };
            });
        }

        /// <summary>
        /// Tips for parts <paramref name="host"/> draws itself (its own buttons, say): <paramref name="partAt"/> answers what is
        /// at a point of its client area — something with an Equals that names the same part again, and its words — or null.
        /// </summary>
        public static void PartTips(Control host, Func<Point, (object Key, string Text)?> partAt)
        {
            if (host == null || partAt == null || PartFinders.TryGetValue(host, out _)) { return; }
            AddPartFinder(host, pt =>
            {
                (object Key, string Text)? p = partAt(pt);
                return p == null || p.Value.Key == null || string.IsNullOrEmpty(p.Value.Text) ? null : new Part { Key = p.Value.Key, Text = p.Value.Text };
            });
        }

        private static void AddPartFinder(Control host, Func<Point, Part> find)
        {
            PartFinders.Add(host, find);
            HookHost(host);
        }

        /// <summary>A list's row, by its place in the list.</summary>
        private sealed class RowKey
        {
            private readonly ListView _list;
            private readonly int _index;
            public RowKey(ListView list, int index) { _list = list; _index = index; }
            public override bool Equals(object obj) => obj is RowKey o && ReferenceEquals(o._list, _list) && o._index == _index;
            public override int GetHashCode() => RuntimeHelpers.GetHashCode(_list) * 31 + _index;
        }

        /// <summary>
        /// The part of <paramref name="host"/> under <paramref name="pt"/> (its client area) that has something to say, or null:
        /// what the host finds itself, else a greyed-out control in it.
        /// </summary>
        private static Part PartAt(Control host, Point pt)
        {
            if (host == null || host.IsDisposed || !host.IsHandleCreated) { return null; }
            if (PartFinders.TryGetValue(host, out Func<Point, Part> find))
            {
                Part p = null;
                try { p = find(pt); }
                catch (Exception ex)
                {
                    // Asked on every move of the pointer: said once per window, not once per move.
                    if (!FinderFailed.TryGetValue(host, out _)) { FinderFailed.Add(host, null); Utils.Logger.Swallow("TipStyle.PartAt", ex); }
                }
                if (p != null && !string.IsNullOrEmpty(p.Text)) { return p; }
            }
            if (WatchedHosts.TryGetValue(host, out _))
            {
                Control target = GreyedTargetAt(host, pt);
                if (target != null)
                {
                    string text = GreyedText(target);
                    if (text.Length > 0) { return new Part { Key = target, Text = text }; }
                }
            }
            return null;
        }

        /// <summary>What was clicked: its tip stays away until the pointer has left it.</summary>
        private static Control _clickedHost;
        private static object _clickedKey;

        private static void OnHostMouseMove(object sender, MouseEventArgs e)
        {
            try
            {
                if (!(sender is Control host)) { return; }
                Part part = PartAt(host, e.Location);
                object key = part?.Key;
                if (ReferenceEquals(host, _clickedHost))
                {
                    if (key != null && Equals(key, _clickedKey)) { return; }
                    _clickedHost = null;
                    _clickedKey = null;
                }
                if (key != null && Equals(key, _hoverTarget) && ReferenceEquals(host, _hoverHost)) { return; }
                if (key == null && _hoverTarget == null) { return; }
                EndHover();
                if (key == null) { return; }
                _hoverTarget = key;
                _hoverHost = host;
                if (_hoverTimer == null)
                {
                    _hoverTimer = new Timer();
                    // The rest before the tip shows, then — once it is up — the watch over it.
                    _hoverTimer.Tick += (s, a) => { if (_hoverShowing) { WatchHoverTip(); } else { ShowHoverTip(); } };
                }
                _hoverTimer.Stop();
                _hoverTimer.Interval = HoverDelayMs;
                _hoverTimer.Start();
            }
            catch (Exception ex) { Utils.Logger.Swallow("TipStyle.OnHostMouseMove", ex); }
        }

        /// <summary>
        /// The greyed-out control under <paramref name="pt"/> (in <paramref name="host"/>'s client area) that has something to
        /// say, or null: the host got the mouse message, so the window in front there, if any, is greyed out. Down to the
        /// deepest control under the pointer (a greyed-out card hands its children's moves up too), then back up to the
        /// nearest one with a tip or a note. Nothing when the host has a tip of its own — that one shows already.
        /// </summary>
        private static Control GreyedTargetAt(Control host, Point pt)
        {
            if (host == null || host.IsDisposed || !host.IsHandleCreated) { return null; }
            if (ByControl.TryGetValue(host, out Parts own) && Compose(own, out _).Length > 0) { return null; }
            Control top = ChildAt(host, pt);
            if (top == null || top.Enabled) { return null; }   // the host's own area, or a window that gets its own moves
            Point screen = host.PointToScreen(pt);
            var path = new List<Control>();
            for (Control c = top; c != null && path.Count < 32;)
            {
                path.Add(c);
                if (!c.IsHandleCreated || c.Controls.Count == 0) { break; }
                c = ChildAt(c, c.PointToClient(screen));
            }
            for (int i = path.Count - 1; i >= 0; i--)
            {
                if (ByControl.TryGetValue(path[i], out Parts parts)
                    && (Compose(parts, out _).Length > 0 || parts.DisabledNote != null))
                {
                    return path[i];
                }
            }
            return null;
        }

        /// <summary>The visible child of <paramref name="parent"/> in front at <paramref name="pt"/> (its client area), or null.</summary>
        private static Control ChildAt(Control parent, Point pt)
        {
            foreach (Control k in parent.Controls)   // front to back
            {
                if (k.Visible && k.Bounds.Contains(pt)) { return k; }
            }
            return null;
        }

        /// <summary>A greyed-out control's whole tip: what it says, then what turns it on.</summary>
        private static string GreyedText(Control target)
        {
            if (target == null || !ByControl.TryGetValue(target, out Parts parts)) { return string.Empty; }
            string text = Compose(parts, out _);
            if (!string.IsNullOrEmpty(parts.DisabledNote))
            {
                text = text.Length > 0 ? text + "\n\n" + parts.DisabledNote : parts.DisabledNote;
            }
            return text;
        }

        /// <summary>
        /// The part the pointer rests on, if it is still there and still under the pointer — asked again rather than trusted:
        /// a greyed-out control turned on, a row scrolled away, the pointer moved without a move over this window.
        /// </summary>
        private static Part RestingPart(out Point cursor)
        {
            cursor = CursorForTest != null ? CursorForTest() : Cursor.Position;
            object key = _hoverTarget;
            Control host = _hoverHost;
            if (key == null || host == null || host.IsDisposed || !host.IsHandleCreated) { return null; }
            Part part = PartAt(host, host.PointToClient(cursor));
            return part != null && Equals(part.Key, key) ? part : null;
        }

        /// <summary>The pointer has rested on a part with a tip: its tip, below the pointer, kept on the screen.</summary>
        private static void ShowHoverTip()
        {
            _hoverTimer?.Stop();
            try
            {
                Control host = _hoverHost;
                Part part = RestingPart(out Point cursor);
                if (part == null) { EndHover(); return; }
                string text = Wrap(part.Text);
                Apply(DisabledTip);
                // Below the pointer, as Windows puts a tip — above it where the screen ends, and never off a side.
                int dpi = host.DeviceDpi;
                Size size = PaddedSize(text, dpi);
                Rectangle work = WorkAreaForTest != null ? WorkAreaForTest(cursor) : Screen.FromPoint(cursor).WorkingArea;
                int x = cursor.X, y = cursor.Y + (int)Math.Round(20 * Math.Max(96, dpi) / 96f);
                if (x + size.Width > work.Right) { x = work.Right - size.Width; }
                if (x < work.Left) { x = work.Left; }
                if (y + size.Height > work.Bottom) { y = cursor.Y - size.Height - 4; }
                if (y < work.Top) { y = work.Top; }
                _hoverText = text;
                if (ShowForTest != null)
                {
                    ShowForTest(text, host, host.PointToClient(new Point(x, y)));
                }
                else
                {
                    // Through the host's window by its handle: for a Control, WinForms would show nothing unless that
                    // window is the active one (see the note at DisabledTip).
                    ShowAt(DisabledTip, text, host, new Point(x, y), DisabledTip.AutoPopDelay);
                    _hoverShownTick = Environment.TickCount64;
                    if (_hoverTimer != null)
                    {
                        _hoverTimer.Interval = WatchMs;
                        _hoverTimer.Start();
                    }
                }
                _hoverShowing = true;
            }
            catch (Exception ex) { Utils.Logger.Swallow("TipStyle.ShowHoverTip", ex); }
        }

        /// <summary>
        /// While a part's tip is up: away the moment the pointer is off the part, or another window has come
        /// in front of it under the pointer. A Tempo window that isn't the active one gets no word when an app opens over it
        /// (a game starting, a switch with Alt+Tab), and the tip is a topmost window: it would have stayed over that app until
        /// its time ran out. After that time (AutoPopDelay) the watch stops; the tip shows again once the pointer comes back.
        /// </summary>
        private static void WatchHoverTip()
        {
            try
            {
                Part part = RestingPart(out Point cursor);
                if (part == null || !PointerOnWindowOf(_hoverHost, cursor))
                {
                    EndHover();
                    return;
                }
                if (Environment.TickCount64 - _hoverShownTick > DisabledTip.AutoPopDelay) { _hoverTimer?.Stop(); }
            }
            catch (Exception ex)
            {
                Utils.Logger.Swallow("TipStyle.WatchHoverTip", ex);
                EndHover();
            }
        }

        /// <summary>Whether the window under <paramref name="screen"/> is <paramref name="host"/>'s own (one of the windows in its
        /// top-level window): nothing has come in front of it there.</summary>
        private static bool PointerOnWindowOf(Control host, Point screen)
        {
            IntPtr under = WindowAtForTest != null ? WindowAtForTest(screen) : WindowFromPoint(new NativePoint { X = screen.X, Y = screen.Y });
            if (under == IntPtr.Zero) { return false; }
            IntPtr root = GetAncestor(under, GA_ROOT);
            if (root == GetAncestor(host.Handle, GA_ROOT)) { return true; }
            // A tooltip of Tempo's own under the pointer — this one, where the screen left it no room but over the pointer — is
            // nothing that came in front: hiding it would only bring it back at the next move, over and over.
            return IsOwnTooltip(root);
        }

        private static bool IsOwnTooltip(IntPtr hwnd)
        {
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != (uint)Environment.ProcessId) { return false; }
            var name = new StringBuilder(80);
            // WinForms' own copy of the class: "WindowsForms10.tooltips_class32.app.0.…".
            return GetClassName(hwnd, name, name.Capacity) > 0
                   && name.ToString().IndexOf("tooltips_class32", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void EndHover()
        {
            _hoverTimer?.Stop();
            if (_hoverShowing) { HideFrom(DisabledTip); }
            _hoverShowing = false;
            _hoverTarget = null;
            _hoverHost = null;
        }

        // ── Shown through a window's handle (rounds 53–54) ────────────────────────────────────────────────────────────
        //
        // ToolTip.Show for a Control shows nothing unless that Control's window is the active one (measured, round 53). So a
        // tip shown by hand — a chart's bar, a speaker's preview — never came up over a Tempo window that hadn't been clicked.
        // Shown through the window's handle instead, WinForms takes the window as it comes; it then hands the tip's Draw no
        // words and may name no control, so the words and the control are kept here for OnPopup and OnDraw.

        /// <summary>A window by its handle alone.</summary>
        private sealed class WindowHandle : IWin32Window
        {
            public WindowHandle(IntPtr handle) { Handle = handle; }
            public IntPtr Handle { get; }
        }

        private sealed class ThroughShow
        {
            public WindowHandle Through;
            public string Text;
            public Control For;
        }

        private static readonly ConditionalWeakTable<ToolTip, ThroughShow> ShownThrough = new ConditionalWeakTable<ToolTip, ThroughShow>();

        /// <summary>
        /// Shows <paramref name="tip"/> with <paramref name="text"/> at <paramref name="screen"/> (screen coordinates) for
        /// <paramref name="control"/>, whether or not the control's window is the active one; for <paramref name="durationMs"/>,
        /// or until <see cref="HideFrom"/> with 0. Replaces whatever the tip showed before.
        /// </summary>
        public static void ShowAt(ToolTip tip, string text, Control control, Point screen, int durationMs = 0)
        {
            if (tip == null || control == null || control.IsDisposed || !control.IsHandleCreated || string.IsNullOrEmpty(text)) { return; }
            HideFrom(tip);
            GetWindowRect(control.Handle, out NativeRect r);   // the point is from the window's corner
            var show = new ThroughShow { Through = new WindowHandle(control.Handle), Text = text, For = control };
            ShownThrough.AddOrUpdate(tip, show);
            var at = new Point(screen.X - r.Left, screen.Y - r.Top);
            if (durationMs > 0) { tip.Show(text, show.Through, at, durationMs); }
            else { tip.Show(text, show.Through, at); }
        }

        /// <summary>Takes away what <see cref="ShowAt"/> showed on <paramref name="tip"/>, if anything — also with its window gone.</summary>
        public static void HideFrom(ToolTip tip)
        {
            if (tip == null || !ShownThrough.TryGetValue(tip, out ThroughShow show)) { return; }
            ShownThrough.Remove(tip);
            try { tip.Hide(show.Through); } catch { }
        }

        [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
        private const uint GA_ROOT = 2;
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(NativePoint point);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);

        /// <summary>For tests: what a rest at <paramref name="pt"/> on <paramref name="host"/> would show, and for which control.</summary>
        internal static Control GreyedTargetForTest(Control host, Point pt) => GreyedTargetAt(host, pt);
        internal static string GreyedTextForTest(Control target) => GreyedText(target);
        /// <summary>For tests: the pointer moves to <paramref name="pt"/> on <paramref name="host"/>, then rests (no delay).</summary>
        internal static void RestForTest(Control host, Point pt)
        {
            OnHostMouseMove(host, new MouseEventArgs(MouseButtons.None, 0, pt.X, pt.Y, 0));
            if (_hoverTarget != null) { ShowHoverTip(); }
        }
        /// <summary>For tests: the greyed-out control's tip on screen now, or null.</summary>
        internal static string ShownGreyedTipForTest => _hoverShowing ? _hoverText : null;
        /// <summary>For tests: what a rest at <paramref name="pt"/> on <paramref name="host"/> would show (unwrapped), or null.</summary>
        internal static string PartTextForTest(Control host, Point pt) => PartAt(host, pt)?.Text;
        /// <summary>For tests: whether Tempo shows <paramref name="host"/>'s parts' tips itself (ItemTips / PartTips).</summary>
        internal static bool FindsPartsForTest(Control host) => host != null && PartFinders.TryGetValue(host, out _);
        /// <summary>For tests: the component that should show a control's tip (whether or not Windows has it yet), or null.</summary>
        internal static ToolTip HomeForTest(Control control)
        {
            if (control == null || !ByControl.TryGetValue(control, out Parts parts)) { return null; }
            Compose(parts, out ToolTip home);
            return home;
        }
        /// <summary>For tests: the control a component is anchored to (its first control), or null.</summary>
        internal static Control AnchorForTest(ToolTip tip) => tip != null && AnchorOfTip.TryGetValue(tip, out Control a) ? a : null;
        /// <summary>For tests: every tooltip component a control's tip comes from (ShowAlways is checked on them).</summary>
        internal static List<ToolTip> TipsForTest(Control control) =>
            control != null && ByControl.TryGetValue(control, out Parts parts) ? new List<ToolTip>(parts.Tips) : new List<ToolTip>();
        internal static void EndHoverForTest() => EndHover();

        private static readonly ConditionalWeakTable<Label, object> Following = new ConditionalWeakTable<Label, object>();

        /// <summary>
        /// For a label that ends in "…": its whole text on hover, kept up to date as the text
        /// changes (a status line), and only while it is actually cut short. Safe to call more
        /// than once.
        /// </summary>
        public static void FollowText(Label label)
        {
            if (label == null) { return; }
            if (!Following.TryGetValue(label, out _))
            {
                Following.Add(label, null);
                label.TextChanged += (s, e) => RefreshFollowed(label);
                label.SizeChanged += (s, e) => RefreshFollowed(label);
                label.FontChanged += (s, e) => RefreshFollowed(label);
            }
            RefreshFollowed(label);
        }

        /// <summary>
        /// A control's text as it SHOWS it: with mnemonics on, "&&" is drawn as one "&" and a lone
        /// "&" only underlines the next letter. A tip drawn without mnemonics has to be given the
        /// shown text, or "record && playback" appears doubled in it.
        /// </summary>
        internal static string Shown(Control c)
        {
            string t = c?.Text ?? string.Empty;
            bool mnemonic = c is Label l ? l.UseMnemonic : c is ButtonBase b && b.UseMnemonic;
            if (!mnemonic || t.IndexOf('&') < 0) { return t; }
            var sb = new StringBuilder(t.Length);
            for (int i = 0; i < t.Length; i++)
            {
                if (t[i] == '&')
                {
                    if (i + 1 < t.Length && t[i + 1] == '&') { sb.Append('&'); i++; }
                    continue;
                }
                sb.Append(t[i]);
            }
            return sb.ToString();
        }

        private static void RefreshFollowed(Label label)
        {
            string text = label.Text ?? string.Empty;
            bool cut = false;
            if (text.Length > 0 && label.Width > 0 && label.Height > 0)
            {
                try
                {
                    Size need = TextRenderer.MeasureText(text, label.Font, new Size(Math.Max(1, label.ClientSize.Width - label.Padding.Horizontal), int.MaxValue),
                        TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | (label.UseMnemonic ? 0 : TextFormatFlags.NoPrefix));
                    cut = need.Height > label.ClientSize.Height - label.Padding.Vertical + 2
                          || need.Width > label.ClientSize.Width - label.Padding.Horizontal + 2;
                }
                catch { cut = true; }
            }
            SetCaption(label, cut ? Shown(label) : null);
        }

        /// <summary>What the control's single tip says now, unwrapped (for tests).</summary>
        internal static string Combined(Control control)
        {
            return control != null && ByControl.TryGetValue(control, out Parts parts) ? Compose(parts, out _) : string.Empty;
        }

        /// <summary>
        /// What each tooltip component says about <paramref name="control"/>, as it was handed in — for the
        /// layout checks, which look for words that reached a tip without being translated.
        /// </summary>
        internal static List<string> TextsFor(Control control)
        {
            var texts = new List<string>();
            if (control != null && ByControl.TryGetValue(control, out Parts parts))
            {
                foreach (string t in parts.Texts)
                {
                    if (!string.IsNullOrWhiteSpace(t)) { texts.Add(t); }
                }
            }
            return texts;
        }

        /// <summary>The component that shows the control's tip now, or null (for tests).</summary>
        internal static ToolTip ShownBy(Control control)
        {
            return control != null && ByControl.TryGetValue(control, out Parts parts) ? parts.Shown : null;
        }

        private static string Compose(Parts parts, out ToolTip home)
        {
            home = null;
            var sb = new StringBuilder();
            var said = new List<string>();
            if (!string.IsNullOrEmpty(parts.Caption))
            {
                sb.Append(parts.Caption);
                said.Add(parts.Caption.Trim());
            }
            for (int i = 0; i < parts.Tips.Count; i++)
            {
                string t = parts.Texts[i];
                if (string.IsNullOrEmpty(t)) { continue; }
                if (home == null) { home = parts.Tips[i]; }
                // The same words twice (a help text that only repeats the caption) read once.
                if (said.Contains(t.Trim())) { continue; }
                said.Add(t.Trim());
                if (sb.Length > 0) { sb.Append("\n\n"); }
                sb.Append(t);
            }
            if (home == null && sb.Length > 0) { home = CaptionTip; }
            return sb.ToString();
        }

        private static void Show(Control control, Parts parts)
        {
            string text = Compose(parts, out ToolTip home);
            try
            {
                // Withdraw first, so there is never a moment with two.
                if (parts.Shown != null && !ReferenceEquals(parts.Shown, home))
                {
                    parts.Shown.SetToolTip(control, string.Empty);
                    parts.Shown = null;
                }
                if (home != null)
                {
                    Apply(home);
                    if (AnchorTo(home, control))
                    {
                        home.SetToolTip(control, Wrap(text));
                        parts.Shown = home;
                    }
                    else
                    {
                        // In no window yet (a card built before it is put on show): Windows gets its tip once it is in one.
                        AwaitWindow(control);
                    }
                }
                // Windows shows no tip on a greyed-out control: its parents show this one for it then.
                if (!string.IsNullOrEmpty(text)) { Watch(control); }
            }
            catch (Exception ex) { Utils.Logger.Swallow("TipStyle.Show", ex); }
        }

        // ── Which window a component's tips belong to (round 55) ──────────────────────────────────────────────────────
        //
        // WinForms decides which window a ToolTip component belongs to from the FIRST control it was given a tip for
        // (ToolTip.TopLevelControl: that control's window — or, for a control in no window, the top of its own little
        // tree), and gives Windows a control's tip only while that "window" has a handle. The Accounts component's first
        // control was on the "Set a master password" card: built at start-up and — a vault being there already — never
        // put on show. No handle, ever: measured on the user's path (tipaudit2 --unlock: a vault there, locked at start,
        // opened through the Unlock card), the component had no tooltip window and not one of the 36 Accounts tips was
        // known to Windows — nothing came up on any of them however long the pointer rested ("nothing happens when I touch").
        // Now a component is anchored before its first tip: its first control is an invisible, empty control that lives in
        // a real window for as long as that window does. And a control that is in no window yet has its tip given to Windows
        // once it is.

        /// <summary>
        /// The main window. A page in a window of its own (a tab, the Accounts window) comes and goes with its window, so its
        /// tips stay the main window's — measured: a tip from a tooltip owned by the main window shows over another window,
        /// with the main window minimised too (tipowner owner). MainForm sets it as it starts.
        /// </summary>
        internal static Form MainWindow;
        private static readonly ConditionalWeakTable<ToolTip, Control> AnchorOfTip = new ConditionalWeakTable<ToolTip, Control>();
        private static readonly ConditionalWeakTable<Form, Control> AnchorInWindow = new ConditionalWeakTable<Form, Control>();
        private static readonly ConditionalWeakTable<Control, object> AwaitingWindow = new ConditionalWeakTable<Control, object>();
        private static readonly ConditionalWeakTable<Control, object> AwaitRootHooked = new ConditionalWeakTable<Control, object>();

        /// <summary>The window <paramref name="control"/>'s tips belong to, or null while it is in none.</summary>
        private static Form WindowOf(Control control)
        {
            if (control == null || control.IsDisposed || !(control.TopLevelControl is Form f) || f.IsDisposed) { return null; }
            if (f is DetachedPageWindow && MainWindow != null && !MainWindow.IsDisposed) { return MainWindow; }
            return f;
        }

        /// <summary>
        /// Whether <paramref name="tip"/> can be given <paramref name="control"/>'s tip now: it belongs to a window — anchored
        /// to this control's window first if it belongs to none yet. False while it belongs to none and the control is in none.
        /// </summary>
        private static bool AnchorTo(ToolTip tip, Control control)
        {
            if (AnchorOfTip.TryGetValue(tip, out Control anchor) && !anchor.IsDisposed && anchor.Parent != null) { return true; }
            // The fitter's full-caption component serves every window: the main window, which lives longest.
            Form window = ReferenceEquals(tip, CaptionTip) && MainWindow != null && !MainWindow.IsDisposed ? MainWindow : WindowOf(control);
            if (window == null) { return false; }
            if (anchor != null) { try { tip.SetToolTip(anchor, string.Empty); } catch { } }   // its window is gone
            Control fresh = WindowAnchor(window);
            AnchorOfTip.AddOrUpdate(tip, fresh);
            tip.SetToolTip(fresh, " ");   // never shown: the anchor is never on screen
            return true;
        }

        /// <summary>The window's anchor: invisible, empty, never shown — a control that is in this window as long as it lives.</summary>
        private static Control WindowAnchor(Form window)
        {
            if (AnchorInWindow.TryGetValue(window, out Control a) && !a.IsDisposed) { return a; }
            a = new Control { Name = "TipStyleAnchor", Visible = false, Enabled = false, TabStop = false, Size = Size.Empty };
            window.Controls.Add(a);
            AnchorInWindow.AddOrUpdate(window, a);
            return a;
        }

        /// <summary>
        /// <paramref name="control"/> is in no window yet: its tip goes to Windows once it is — when it gets its handle (put on
        /// show), or when the top of its tree is put into a window.
        /// </summary>
        private static void AwaitWindow(Control control)
        {
            if (AwaitingWindow.TryGetValue(control, out _)) { return; }
            AwaitingWindow.Add(control, null);
            control.HandleCreated += (s, e) => RetryAwaiting(control);
            // Moved itself (round 56): a control that already has its window handle and is moved straight into a window keeps
            // that handle — no HandleCreated — and the top of its old tree never moves, so nothing above told it. Its tip would
            // have waited for good (Live debug's "Tooltips:" line counts such a control as stuck).
            control.ParentChanged += (s, e) => RetryAwaiting(control);
            HookAwaitRoot(control);
        }

        private static void HookAwaitRoot(Control from)
        {
            Control root = from;
            while (root.Parent != null) { root = root.Parent; }
            if (root is Form || AwaitRootHooked.TryGetValue(root, out _)) { return; }
            AwaitRootHooked.Add(root, null);
            root.ParentChanged += (s, e) => RetryAwaitingUnder(root);
        }

        private static void RetryAwaitingUnder(Control root)
        {
            var stack = new Stack<Control>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                Control c = stack.Pop();
                if (AwaitingWindow.TryGetValue(c, out _)) { RetryAwaiting(c); }
                foreach (Control k in c.Controls) { stack.Push(k); }
            }
        }

        private static void RetryAwaiting(Control control)
        {
            try
            {
                if (control.IsDisposed || !AwaitingWindow.TryGetValue(control, out _)) { return; }
                if (WindowOf(control) == null) { HookAwaitRoot(control); return; }   // moved, but into no window yet
                AwaitingWindow.Remove(control);
                if (ByControl.TryGetValue(control, out Parts parts)) { Show(control, parts); }
            }
            catch (Exception ex) { Utils.Logger.Swallow("TipStyle.RetryAwaiting", ex); }
        }

        /// <summary>
        /// Live debug (round 56): the state of every tip Tempo has given out — how many controls have one, in how many
        /// components, whether each component belongs to a window (round 55: one that belonged to none showed nothing at all,
        /// for 36 controls, while every check of Tempo's own list passed), whether each shows whatever window is active, how
        /// many controls still wait for a window, and when Tempo last showed a tip itself. Counts only, never a tip's words:
        /// Live debug goes into bug reports, and a tip can name an account. UI thread.
        /// </summary>
        internal static string Describe()
        {
            int withTip = 0, waiting = 0, stuck = 0, unhomed = 0;
            var components = new HashSet<ToolTip>();
            foreach (KeyValuePair<Control, Parts> kv in (IEnumerable<KeyValuePair<Control, Parts>>)ByControl)
            {
                Control c = kv.Key;
                Parts parts = kv.Value;
                if (c == null || c.IsDisposed || parts == null) { continue; }
                bool says = !string.IsNullOrEmpty(parts.Caption);
                foreach (string t in parts.Texts) { if (!string.IsNullOrEmpty(t)) { says = true; break; } }
                if (!says) { continue; }
                withTip++;
                if (AwaitingWindow.TryGetValue(c, out _))
                {
                    waiting++;
                    // On show in a window, and still waiting: the handle or the move that should have ended the wait was missed —
                    // its tip never reached Windows. Waiting while in no window is what a card not yet put on show does.
                    if (c.IsHandleCreated && c.Visible && WindowOf(c) != null) { stuck++; }
                }
                else if (parts.Shown != null) { components.Add(parts.Shown); }
                else { unhomed++; }
            }
            int inNoWindow = 0, activeOnly = 0;
            foreach (ToolTip tip in components)
            {
                bool home = AnchorOfTip.TryGetValue(tip, out Control anchor) && !anchor.IsDisposed && anchor.Parent != null
                            && anchor.FindForm() is Form f && !f.IsDisposed;
                if (!home) { inNoWindow++; }
                if (!tip.ShowAlways) { activeOnly++; }
            }
            var sb = new StringBuilder();
            sb.Append(withTip).Append(" control(s) with a tip, in ").Append(components.Count).Append(" component(s)");
            sb.Append(inNoWindow == 0 ? ", every one in a window" : " · ⚠ " + inNoWindow + " in no window (their tips never show)");
            sb.Append(activeOnly == 0 ? ", shown whatever window is active" : " · ⚠ " + activeOnly + " show only while their window is active");
            if (waiting > stuck) { sb.Append(" · ").Append(waiting - stuck).Append(" on cards not on show yet"); }
            if (stuck > 0) { sb.Append(" · ⚠ ").Append(stuck).Append(" on show but still waiting for their window (their tips never reached Windows)"); }
            if (unhomed > 0) { sb.Append(" · ⚠ ").Append(unhomed).Append(" given to no component"); }
            if (_hoverShownTick > 0)
            {
                sb.Append(" · Tempo last showed one itself ").Append((Environment.TickCount64 - _hoverShownTick) / 1000).Append(" s ago")
                  .Append(_hoverShowing ? " (on screen now)" : "");
            }
            return sb.ToString();
        }

        /// <summary>
        /// <paramref name="text"/> with line breaks at a readable width. Existing breaks stay, and
        /// so does the spacing between words (help texts separate items with "  ·  "); a word too
        /// long for a line (a path, or a language written without spaces) is broken between
        /// characters rather than left to run off the screen.
        /// </summary>
        public static string Wrap(string text)
        {
            if (string.IsNullOrEmpty(text)) { return text ?? string.Empty; }
            double max = Math.Max(200, TipFont.Height * 28);
            var sb = new StringBuilder(text.Length + 16);
            string[] paragraphs = text.Replace("\r\n", "\n").Split('\n');
            for (int p = 0; p < paragraphs.Length; p++)
            {
                if (p > 0) { sb.Append('\n'); }
                string para = paragraphs[p];
                double line = 0;
                bool lineHasText = false;
                int i = 0;
                while (i < para.Length)
                {
                    // The spaces before the next word, then the word.
                    int gapStart = i;
                    while (i < para.Length && para[i] == ' ') { i++; }
                    string gap = para.Substring(gapStart, i - gapStart);
                    int wordStart = i;
                    while (i < para.Length && para[i] != ' ') { i++; }
                    string word = para.Substring(wordStart, i - wordStart);
                    if (word.Length == 0) { break; }   // trailing spaces

                    double g = WidthOf(gap);
                    double w = WidthOf(word);
                    if (lineHasText && line + g + w > max)
                    {
                        // A new line; the gap that led here is dropped with the break.
                        sb.Append('\n');
                        line = 0;
                        lineHasText = false;
                        gap = string.Empty;
                        g = 0;
                    }
                    // Indentation at the very start of a paragraph is kept too.
                    sb.Append(gap);
                    line += g;
                    if (w > max - line)
                    {
                        // Too long for any line: break it between characters.
                        foreach (char c in word)
                        {
                            double cw = WidthOf(c);
                            if (lineHasText && line + cw > max)
                            {
                                sb.Append('\n');
                                line = 0;
                            }
                            sb.Append(c);
                            line += cw;
                            lineHasText = true;
                        }
                        continue;
                    }
                    sb.Append(word);
                    line += w;
                    lineHasText = true;
                }
            }
            return CapLines(sb.ToString());
        }

        /// <summary>
        /// At most <see cref="MaxLines"/> lines. A script's error report can run to hundreds, and
        /// a tip taller than the screen has nowhere to go but off it; the whole text is still in
        /// the box it came from.
        /// </summary>
        private static string CapLines(string text)
        {
            int lines = 1;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '\n') { continue; }
                if (++lines > MaxLines) { return text.Substring(0, i) + "\n…"; }
            }
            return text;
        }

        private const int MaxLines = 30;

        private static double WidthOf(string word)
        {
            double w = 0;
            foreach (char c in word) { w += WidthOf(c); }
            return w;
        }

        /// <summary>One character's width in the tooltip font, measured once (ten in a row, so padding washes out).</summary>
        private static double WidthOf(char c)
        {
            if (CharWidth.TryGetValue(c, out double w)) { return w; }
            try
            {
                Size s = TextRenderer.MeasureText(new string(c, 10), TipFont, Size.Empty,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                w = s.Width / 10.0;
            }
            catch
            {
                w = TipFont.Height * 0.5;
            }
            CharWidth[c] = w;
            return w;
        }

        private static void OnDraw(object sender, DrawToolTipEventArgs e)
        {
            Graphics g = e.Graphics;
            using (var b = new SolidBrush(_back))
            {
                g.FillRectangle(b, e.Bounds);
            }
            using (var p = new Pen(_border))
            {
                g.DrawRectangle(p, new Rectangle(e.Bounds.X, e.Bounds.Y, e.Bounds.Width - 1, e.Bounds.Height - 1));
            }
            // The room OnPopup gave this tip, if it did: the accent strip at the left, the words beside it.
            bool padded = sender is ToolTip tip && Padded.TryGetValue(tip, out object given)
                          && given is Size s && s.Width == e.Bounds.Width && s.Height == e.Bounds.Height;
            Rectangle area = e.Bounds;
            // A tip shown through a window's handle (ShowAt): WinForms hands it no words and may name no control — they are
            // kept with it.
            ThroughShow through = null;
            if (sender is ToolTip shownTip) { ShownThrough.TryGetValue(shownTip, out through); }
            Control scaleBy = e.AssociatedControl ?? through?.For;
            if (padded)
            {
                float scale = scaleBy != null ? scaleBy.DeviceDpi / 96f : 1f;
                int strip = Math.Max(2, (int)Math.Round(3 * scale));
                int inset = (int)Math.Round(5 * scale);
                using (var a = new SolidBrush(_accent))
                {
                    g.FillRectangle(a, e.Bounds.X + inset, e.Bounds.Y + inset, strip, Math.Max(1, e.Bounds.Height - inset * 2));
                }
                int left = (int)Math.Round(StripRoom * scale);
                area = new Rectangle(e.Bounds.X + left, e.Bounds.Y, e.Bounds.Width - left, e.Bounds.Height);
            }
            // The lines as a block, centred in the tip: each line centred on its own made a
            // paragraph ragged down both sides. GDI text, like everything else in the window.
            const TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding;
            string text = e.ToolTipText ?? string.Empty;
            if (text.Length == 0 && through != null) { text = through.Text ?? string.Empty; }
            Size block = TextRenderer.MeasureText(g, text, e.Font, new Size(area.Width, int.MaxValue), flags);
            int w = Math.Min(area.Width, block.Width + 2);
            int h = Math.Min(area.Height, block.Height + 2);
            var r = new Rectangle(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h);
            TextRenderer.DrawText(g, text, e.Font, r, _fore, flags | TextFormatFlags.Left | TextFormatFlags.Top);
        }
    }
}

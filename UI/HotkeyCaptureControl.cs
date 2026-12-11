using System;
using System.Windows.Forms;
using AutoClicker.Models;
using AutoClicker.Native;

namespace AutoClicker.UI
{
    /// <summary>
    /// A read-only text box that captures a key combination when focused.
    ///
    /// Capturing keys in a WinForms control is not simply "handle KeyDown". Several
    /// keys never reach KeyDown at all, because WinForms grabs them first for dialog
    /// navigation: <b>Tab</b> moves focus, Enter presses the accept button, Escape
    /// presses the cancel button, and the arrows move between controls. That is why
    /// Tab could not be bound — the control was never even told it had been pressed.
    /// <see cref="IsInputKey"/> below claims those keys so they arrive as ordinary
    /// key input instead.
    ///
    /// Because the field then swallows Tab, keyboard users need a way OUT of it, so
    /// <b>Escape leaves the field</b> rather than being captured. Backspace / Delete
    /// clear the binding — but only when pressed bare, so Ctrl+Delete and friends are
    /// still bindable.
    /// </summary>
    public sealed class HotkeyCaptureControl : TextBox
    {
        private const int VK_LWIN = 0x5B;
        private const int VK_RWIN = 0x5C;

        /// <summary>
        /// Sent for the media and browser keys instead of a key message. A keyboard's
        /// Play/Pause, Volume and Browser keys do NOT arrive as WM_KEYDOWN — Windows
        /// turns them into an application command — so a control that only handles
        /// KeyDown is deaf to that whole row of the keyboard.
        /// </summary>
        private const int WM_APPCOMMAND = 0x0319;

        /// <summary>WM_APPCOMMAND's device bits (GET_DEVICE_LPARAM), and the value for a mouse.</summary>
        private const int FAPPCOMMAND_MASK = 0xF000;
        private const int FAPPCOMMAND_MOUSE = 0x8000;

        private HotkeyDefinition _hotkey = new HotkeyDefinition();

        public event EventHandler HotkeyChanged;

        public HotkeyCaptureControl()
        {
            ReadOnly = true;
            Cursor = Cursors.Hand;
            ShortcutsEnabled = false;
            Text = Utils.Localization.T("(click, then press keys / mouse buttons)");
        }

        private const int WM_KEYDOWN = 0x0100;
        private const int WM_SYSKEYDOWN = 0x0104;

        /// <summary>
        /// THE capture path. Every key-down that reaches a focused capture field is
        /// taken here, before Windows Forms gets a chance to interpret it as anything
        /// else, and fed straight to <see cref="OnKeyDown"/>.
        ///
        /// This has to happen at ProcessCmdKey — not KeyDown, not IsInputKey — because
        /// two different layers were quietly eating keys before the control ever saw
        /// them:
        ///
        ///  • Dialog navigation: Tab moved focus, Enter hit the default button, the
        ///    arrows moved between controls. So Tab could not be bound at all.
        ///  • <see cref="TextBoxBase"/> with ShortcutsEnabled = false: it swallows a
        ///    FIXED list of editing shortcuts in its own ProcessCmdKey — Ctrl+Delete,
        ///    Shift+Delete, Ctrl+Backspace, Shift+Insert, and Ctrl+A/C/V/X/Z/Y/E/L/R.
        ///    Every one of those combos was silently unbindable, and no amount of
        ///    fixing OnKeyDown could help, because OnKeyDown was never called.
        ///
        /// Taking the key here fixes both classes at once. Two keys are deliberately
        /// let through: Escape (the way OUT of a field that now swallows Tab) and
        /// Alt+F4 (which must always close the window).
        /// </summary>
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (Focused && (msg.Msg == WM_KEYDOWN || msg.Msg == WM_SYSKEYDOWN))
            {
                Keys code = keyData & Keys.KeyCode;
                bool alt = (keyData & Keys.Alt) != 0;

                // Two keys are deliberately NOT captured, so they bubble up to the form:
                //  • Alt+F4 must always close the window.
                //  • Escape must leave the field (a keyboard user's only way out, now
                //    that Tab is captured as a binding). The form handles the actual
                //    focus move in its ProcessCmdKey — see MainForm — because that is
                //    the level the app reliably receives Escape at.
                if ((code == Keys.F4 && alt) || code == Keys.Escape)
                {
                    return base.ProcessCmdKey(ref msg, keyData);
                }

                OnKeyDown(new KeyEventArgs(keyData));
                return true;          // consumed: nothing else may reinterpret it
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        /// <summary>
        /// Catches the media and browser keys, which never arrive as key messages.
        ///
        /// Pressing Play/Pause or Volume Up sends WM_APPCOMMAND, not WM_KEYDOWN, so
        /// OnKeyDown never fires for them and that entire row of a modern keyboard was
        /// unbindable — even though RegisterHotKey accepts those virtual keys perfectly
        /// well and HotkeyDefinition was already happy to store them. The command is
        /// translated back to the virtual key it corresponds to and fed through the same
        /// path as any other key, so the rest of the class needs no special cases.
        /// </summary>
        protected override void WndProc(ref Message m)
        {
            // The field's own menu (round 65). A text box with ShortcutsEnabled off ignores WM_CONTEXTMENU altogether, so a
            // ContextMenuStrip set on it would never open: shown here. Not after a right click that bound a key.
            if (m.Msg == WM_CONTEXTMENU)
            {
                if (_rightPressBound) { _rightPressBound = false; m.Result = IntPtr.Zero; return; }
                if (ContextMenuStrip != null)
                {
                    long lp = m.LParam.ToInt64();
                    System.Drawing.Point at = lp == -1
                        ? new System.Drawing.Point(0, Height)
                        : PointToClient(new System.Drawing.Point(unchecked((short)(lp & 0xFFFF)), unchecked((short)((lp >> 16) & 0xFFFF))));
                    try { ContextMenuStrip.Show(this, at); } catch (Exception ex) { Utils.Logger.Swallow("HotkeyCaptureControl/menu", ex); }
                }
                m.Result = IntPtr.Zero;
                return;
            }
            if (m.Msg == WM_APPCOMMAND && Focused)
            {
                // The command sits in the high word of lParam, with the DEVICE that sent it in
                // the top nibble.
                int high = (int)((m.LParam.ToInt64() >> 16) & 0xFFFF);
                int cmd = high & 0x0FFF;

                // From the MOUSE: DefWindowProc makes Browser Back / Forward out of a side
                // button's RELEASE — the release of the press OnMouseDown has just bound. Taken
                // as a key, it replaced "Mouse X1 (Back)" with the Browser Back KEY a moment
                // later: a key the side button never sends, so the binding never fired from the
                // mouse at all. Swallowed, not passed up, so nothing else acts on it either.
                if ((high & FAPPCOMMAND_MASK) == FAPPCOMMAND_MOUSE)
                {
                    m.Result = (IntPtr)1;
                    return;
                }

                Keys mapped = KeyForAppCommand(cmd);
                if (mapped != Keys.None)
                {
                    OnKeyDown(new KeyEventArgs(mapped | ModifierKeys));
                    // Returning "handled" (1) stops Windows ALSO acting on it, so
                    // binding Volume Up does not change the volume while you bind it.
                    m.Result = (IntPtr)1;
                    return;
                }
            }
            base.WndProc(ref m);
        }

        /// <summary>
        /// The virtual key an APPCOMMAND_* corresponds to, or <see cref="Keys.None"/>
        /// for commands with no key of their own (which are left to Windows).
        /// </summary>
        private static Keys KeyForAppCommand(int cmd)
        {
            switch (cmd)
            {
                case 1:  return Keys.BrowserBack;
                case 2:  return Keys.BrowserForward;
                case 3:  return Keys.BrowserRefresh;
                case 4:  return Keys.BrowserStop;
                case 5:  return Keys.BrowserSearch;
                case 6:  return Keys.BrowserFavorites;
                case 7:  return Keys.BrowserHome;
                case 8:  return Keys.VolumeMute;
                case 9:  return Keys.VolumeDown;
                case 10: return Keys.VolumeUp;
                case 11: return Keys.MediaNextTrack;
                case 12: return Keys.MediaPreviousTrack;
                case 13: return Keys.MediaStop;
                case 14: return Keys.MediaPlayPause;
                case 15: return Keys.LaunchMail;
                case 16: return Keys.SelectMedia;
                case 17: return Keys.LaunchApplication1;
                case 18: return Keys.LaunchApplication2;
                default: return Keys.None;
            }
        }

        /// <summary>Moves focus off this field and restores its resting text.</summary>
        public void ReleaseFocusToParent()
        {
            UpdateText();
            if (Parent != null && Parent.SelectNextControl(this, true, true, true, true))
            {
                return;
            }
            Form form = FindForm();
            if (form != null)
            {
                form.ActiveControl = null;
            }
        }

        public HotkeyDefinition Hotkey
        {
            get => _hotkey;
            set
            {
                _hotkey = value ?? new HotkeyDefinition();
                UpdateText();
            }
        }

        /// <summary>
        /// Told to pause and resume global hotkey delivery while this field is capturing.
        /// Set by the Keybinds tab; null elsewhere, so the control stays standalone.
        /// </summary>
        public Action<bool> PauseHotkeys { get; set; }

        protected override void OnEnter(EventArgs e)
        {
            base.OnEnter(e);
            ShowListening();
        }

        protected override void OnLeave(EventArgs e)
        {
            base.OnLeave(e);
            UpdateText();
        }

        // Stop the bound hotkeys firing while we are listening. Otherwise pressing the combination
        // you want to CHANGE also performs its action — and for a mouse binding it was worse than
        // noise: the hook consumed the click before the field ever saw it, so an already-bound button
        // could never be rebound.
        //
        // On the window's REAL keyboard focus (GotFocus / LostFocus), not Enter / Leave. Enter and Leave
        // only report focus moving between controls INSIDE Tempo's window, so clicking a keybind field
        // and then going back to a game — or Tempo hiding to the tray — never raised Leave: the field
        // was still the window's active control, and EVERY hotkey stayed silenced until you came back
        // and clicked something else. That is a keybind that "sometimes doesn't work" with nothing to
        // show why. Windows takes the real focus away the moment the window is not the active one.
        protected override void OnGotFocus(EventArgs e)
        {
            base.OnGotFocus(e);
            SetListening(true);
        }

        protected override void OnLostFocus(EventArgs e)
        {
            base.OnLostFocus(e);
            SetListening(false);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            SetListening(false);   // a field torn down while listening must not leave the hotkeys off
            base.OnHandleDestroyed(e);
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            // Hidden — the window went to the tray, or the tab changed — is not listening. Hiding a window
            // does not always take the keyboard focus from it (measured: an inactive window hidden with the
            // field focused kept it), so this does not rely on LostFocus.
            if (!Visible) { SetListening(false); }
        }

        // Every call goes through, repeated or not: the pause is one flag on the hotkey manager, and the
        // window can clear it behind this field's back (MainForm resets it when it hides or deactivates,
        // because hiding a window tells the focused field nothing at all). Skipping a "repeated" pause
        // would then leave a field that has focus again not listening.
        private void SetListening(bool on)
        {
            try { PauseHotkeys?.Invoke(on); } catch { }
        }

        /// <summary>The idle prompt shown while the field is focused and waiting.</summary>
        private void ShowListening()
        {
            Text = _hotkey.IsValid
                ? Utils.Localization.F("{0}   ▸ press a new combo", _hotkey.ToDisplayString())
                : Utils.Localization.T("▸ listening… press keys / mouse button (Esc to leave)");
        }

        /// <summary>
        /// Live preview WHILE the combo is being formed. Hold Ctrl+Shift and the field
        /// reads "Ctrl + Shift + …" before you have chosen the final key — so you can see
        /// exactly which modifiers Tempo has detected, and catch a Ctrl that didn't
        /// register or a Shift you didn't mean to be holding, rather than committing a
        /// combo and wondering why it came out wrong.
        /// </summary>
        private void ShowPendingModifiers()
        {
            bool ctrl = (ModifierKeys & Keys.Control) != 0;
            bool alt = (ModifierKeys & Keys.Alt) != 0;
            bool shift = (ModifierKeys & Keys.Shift) != 0;
            bool win = WinKeyDown();

            if (!ctrl && !alt && !shift && !win)
            {
                ShowListening();
                return;
            }

            // Same treatment HotkeyDefinition.ToString gives a SAVED binding: the
            // modifiers read as they are printed on that language's keyboard — Strg,
            // Maiusc, Maj — and Win is left alone because it is a logo, not a word.
            //
            // These four were raw English here, so the live preview said "Ctrl + …"
            // while the field it was about to fill said "Strg + …". The same key
            // rendered two ways depending on whether you were still holding it.
            var sb = new System.Text.StringBuilder();
            if (ctrl) { sb.Append(Utils.Localization.T("Ctrl")).Append(" + "); }
            if (alt) { sb.Append(Utils.Localization.T("Alt")).Append(" + "); }
            if (shift) { sb.Append(Utils.Localization.T("Shift")).Append(" + "); }
            if (win) { sb.Append("Win + "); }
            sb.Append('…');
            Text = sb.ToString();
        }

        private static bool WinKeyDown()
        {
            return (NativeMethods.GetAsyncKeyState(VK_LWIN) & NativeMethods.KEY_PRESSED_MASK) != 0 ||
                   (NativeMethods.GetAsyncKeyState(VK_RWIN) & NativeMethods.KEY_PRESSED_MASK) != 0;
        }

        /// <summary>
        /// Releasing a modifier without ever pressing a real key must return the field to
        /// its resting state — otherwise it would sit there forever showing a phantom
        /// "Ctrl + …" for a combo the user abandoned.
        /// </summary>
        protected override void OnKeyUp(KeyEventArgs e)
        {
            base.OnKeyUp(e);
            if (!Focused) { return; }

            // Print Screen is captured HERE, not in OnKeyDown, because Windows does not
            // send a key-DOWN for it to an ordinary window — only the key-up. Handling
            // just KeyDown therefore made it the one labelled key on the keyboard that
            // could never be bound, despite HotkeyDefinition already having a display
            // name ready for it.
            if (e.KeyCode == Keys.PrintScreen)
            {
                e.SuppressKeyPress = true;
                e.Handled = true;
                CaptureKey(Keys.PrintScreen, e.Control, e.Alt, e.Shift, WinKeyDown());
                return;
            }

            ShowPendingModifiers();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            // Only for this press: a bound right click whose release never reached the field must not swallow the menu of
            // the next one.
            _rightPressBound = false;

            // Left click is reserved for focusing the box, so it is never captured
            // as a hotkey unless a modifier is held. The middle and X buttons can
            // be captured bare. Right is capturable too (with or without modifier).
            HotkeyMouseButton button = HotkeyMouseButton.None;
            switch (e.Button)
            {
                case MouseButtons.Middle: button = HotkeyMouseButton.Middle; break;
                case MouseButtons.XButton1: button = HotkeyMouseButton.XButton1; break;
                case MouseButtons.XButton2: button = HotkeyMouseButton.XButton2; break;
                case MouseButtons.Right: button = HotkeyMouseButton.Right; break;
                case MouseButtons.Left:
                    // Only capture a modified left click; a bare left click just
                    // focuses the control.
                    if (ModifierKeys != Keys.None)
                    {
                        button = HotkeyMouseButton.Left;
                    }
                    break;
            }

            if (button == HotkeyMouseButton.None)
            {
                return;
            }

            // A field that is not listening only takes the focus, the way a left click does. It
            // used to bind whatever button was pressed over it: a wheel pressed while scrolling the
            // list, or Back pressed out of habit, quietly rebound the row under the pointer — and
            // took that button from the action that had it. Nor was it really listening: the
            // hotkeys are only paused while a field has focus, so a button that was already bound
            // ran its action instead. (A left click has focused the field by now: the text box
            // takes the focus on the press, before this runs.)
            if (!Focused)
            {
                Focus();
                return;
            }

            // A bare Left/Right would consume normal clicking, so require a
            // modifier for those two.
            bool bareLeftRight =
                (button == HotkeyMouseButton.Left || button == HotkeyMouseButton.Right)
                && ModifierKeys == Keys.None;
            if (bareLeftRight)
            {
                return;
            }

            _hotkey = new HotkeyDefinition
            {
                Control = (ModifierKeys & Keys.Control) != 0,
                Alt = (ModifierKeys & Keys.Alt) != 0,
                Shift = (ModifierKeys & Keys.Shift) != 0,
                Win = WinKeyDown(),
                Key = Keys.None,
                MouseButton = button
            };
            // A right click that BOUND (Ctrl+Right…): its release must not open the field's menu on top of the new key.
            if (button == HotkeyMouseButton.Right) { _rightPressBound = true; }

            UpdateText();
            HotkeyChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// The last right press, or the menu key, was taken as a binding (OnMouseDown, CaptureKey): the WM_CONTEXTMENU its
        /// release makes is swallowed, once.
        /// </summary>
        private bool _rightPressBound;

        private const int WM_CONTEXTMENU = 0x007B;

        /// <summary>
        /// Sets the key as if the user had pressed it — the field's menu (Clear this key, Use the default) — and says so:
        /// the change event fires, so the page marks itself unsaved and re-checks for clashes, as for a key press.
        /// </summary>
        internal void SetByUser(HotkeyDefinition hotkey)
        {
            _hotkey = hotkey ?? new HotkeyDefinition();
            UpdateText();
            HotkeyChanged?.Invoke(this, EventArgs.Empty);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            Keys keyCode = e.KeyCode;

            // Alt+F4 must always close the window. Capturing it would bind a hotkey the
            // user almost certainly did not intend AND leave them unable to close Tempo
            // with it — so let this one through untouched.
            if (keyCode == Keys.F4 && e.Alt)
            {
                base.OnKeyDown(e);
                return;
            }

            e.SuppressKeyPress = true;
            e.Handled = true;

            // A standalone modifier is not a binding on its own — but it IS worth
            // showing. Echo it live ("Ctrl + Shift + …") so the modifiers Tempo has
            // actually detected are visible before the final key commits the combo.
            if (keyCode == Keys.ControlKey || keyCode == Keys.ShiftKey ||
                keyCode == Keys.Menu || keyCode == Keys.LWin || keyCode == Keys.RWin)
            {
                ShowPendingModifiers();
                return;
            }

            // Not keys at all. VK_PACKET carries a character typed by the emoji panel, an on-screen
            // keyboard or a password manager, and VK_PROCESSKEY is an IME holding the real key back.
            // Bound, either is a hotkey that no key on the keyboard presses.
            if (keyCode == Keys.Packet || keyCode == Keys.ProcessKey)
            {
                return;
            }

            bool anyModifier = e.Control || e.Alt || e.Shift;
            bool winDown = WinKeyDown();

            // Clear the binding — but only on a BARE Backspace/Delete. Previously any
            // Backspace or Delete cleared the field, which quietly made Ctrl+Delete,
            // Shift+Backspace and every other modified variant impossible to bind: the
            // clear branch ran before the capture branch could ever see them.
            if ((keyCode == Keys.Back || keyCode == Keys.Delete) && !anyModifier && !winDown)
            {
                _hotkey = new HotkeyDefinition();
                UpdateText();
                HotkeyChanged?.Invoke(this, EventArgs.Empty);
                return;
            }

            CaptureKey(keyCode, e.Control, e.Alt, e.Shift, winDown);
        }

        /// <summary>
        /// Commits a binding. Shared by every capture route — the ordinary key-down
        /// path, Print Screen (key-up only), and the media keys (WM_APPCOMMAND) — so
        /// all three produce an identical HotkeyDefinition and raise one change event.
        /// </summary>
        private void CaptureKey(Keys keyCode, bool ctrl, bool alt, bool shift, bool win)
        {
            // The menu key bound here: Windows still makes a WM_CONTEXTMENU of its release (the press was taken above, the
            // release reaches DefWindowProc) — that one belongs to the binding, not to a request for the field's menu.
            if (keyCode == Keys.Apps) { _rightPressBound = true; }
            _hotkey = new HotkeyDefinition
            {
                Control = ctrl,
                Alt = alt,
                Shift = shift,
                Win = win,
                Key = keyCode
            };

            UpdateText();
            HotkeyChanged?.Invoke(this, EventArgs.Empty);
        }

        private void UpdateText()
        {
            Text = _hotkey.IsValid ? _hotkey.ToDisplayString() : Utils.Localization.T("(none)");
        }
    }
}

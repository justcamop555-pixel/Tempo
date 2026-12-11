using System;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using AutoClicker.Models;
using AutoClicker.Utils;

namespace AutoClicker.UI
{
    /// <summary>
    /// A step-level editor for a recorded macro. Works on a private clone and only
    /// returns the edited macro (via <see cref="Result"/>) when the user clicks OK,
    /// so cancelling leaves the original untouched.
    /// </summary>
    public sealed class MacroEditorForm : Form
    {
        private readonly Theme _theme;

        /// <summary>
        /// Themes this dialog's scroll bars — the step list scrolls, and dialogs were
        /// never covered by the main form's scroll-bar theming pass.
        /// </summary>
        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            try
            {
                bool dark = (_theme ?? Theme.ForKind(Models.ThemeKind.Dark))
                    .Background.GetBrightness() < 0.5f;
                NativeChrome.ApplyAllScrollbarThemes(this, dark);
            }
            catch { }
        }
        private readonly Macro _working;
        private readonly LiveStepListView _list;
        private readonly Label _summary;

        public Macro Result { get; private set; }

        public MacroEditorForm(Theme theme, Macro macro)
        {
            // Built in 100% units; scaled with the screen at the end (UiFactory.ScaleToScreen).
            _theme = theme ?? Theme.ForKind(ThemeKind.Dark);
            _working = (macro ?? new Macro("Macro")).Clone();

            Text = Utils.Localization.F("Edit Macro – {0}", _working.Name);
            // The client area (was a 660×648 window): see UiFactory.ScaleToScreen.
            ClientSize = new Size(644, 609);
            FormBorderStyle = FormBorderStyle.Sizable;
            MinimumSize = new Size(600, 580);
            MaximizeBox = true;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = _theme.Background;
            ForeColor = _theme.Text;
            Font = UiFactory.BodyFont;

            // Same colour language as the Macros tab's Live Monitor — a step is the same
            // colour whether you are watching it play or editing it.
            _list = new LiveStepListView
            {
                Left = 12,
                Top = 12,
                Width = 420,
                Height = 470,
                MultiSelect = true,
                // The steps picked for Delete / Move / Edit are drawn picked. The list draws its own rows, and drew
                // a selection only where asked to: the editor's never showed, so "Delete selected" acted on rows
                // that looked untouched.
                HighlightSelection = true,
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
            };
            _list.Columns.Add("#", 44);
            _list.Columns.Add(Utils.Localization.T("Time"), 78);
            _list.Columns.Add(Utils.Localization.T("Action"), 130);
            _list.Columns.Add(Utils.Localization.T("Detail"), 168);
            _list.DoubleClick += (s, e) => EditDelay();

            int bx = 444;
            int bw = 168;
            int y = 12;
            int gap = 36;

            Button Add(string text, EventHandler handler)
            {
                var b = UiFactory.Button(text, bx, y, bw, 30);
                b.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                b.Click += handler;
                Controls.Add(b);
                y += gap;
                return b;
            }

            Add("Delete selected", (s, e) => DeleteSelected());
            Add("Move up", (s, e) => MoveSelected(-1));
            Add("Move down", (s, e) => MoveSelected(1));
            y += 12;
            Add("Edit delay…", (s, e) => EditDelay());
            Add("Insert delay…", (s, e) => InsertDelay());
            Add("Scale all delays…", (s, e) => ScaleDelays());
            y += 12;
            Add("Remove all moves", (s, e) => RemoveOfType(MacroActionType.MouseMove));
            Add("Remove all keys", (s, e) => RemoveKeys());
            y += 12;
            Add("Insert click…", (s, e) => InsertClick());
            Add("Insert key…", (s, e) => InsertKey());
            Add("Edit position…", (s, e) => EditPosition());
            y += 12;
            Add("Insert script…", (s, e) => InsertScript());

            _summary = UiFactory.Label("", bx, y + 8, FontStyle.Italic, 8.5f);
            _summary.ForeColor = _theme.TextMuted;
            _summary.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _summary.MaximumSize = new Size(bw, 0);
            Controls.Add(_summary);
            // Room for its two lines ("N steps" / "≈ N ms total") above Save at any scale: it ended 1 px short of the
            // button at 100%, and text grows faster than the layout (at 200% the lines ran into Save — the round-65
            // dialog scan). The list, anchored on every side, grows with the window. In 100% units.
            int summaryLines = UiFactory.Measure96("0\n0", _summary.Font, 0, TextFormatFlags.NoPrefix).Height;
            int needHeight = _summary.Top + summaryLines + 10 + 42;
            if (needHeight > ClientSize.Height) { ClientSize = new Size(ClientSize.Width, needHeight); }

            // UiFactory already translated the caption; re-assigning it here put the raw
            // English back, which is why this button stayed "Save" in every language.
            var ok = UiFactory.PrimaryButton("Save", 444 - 0, 0, 80, 30, _theme);
            ok.SetBounds(bx, ClientSize.Height - 42, 80, 30);
            ok.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            ok.Click += (s, e) => { Result = _working; DialogResult = DialogResult.OK; Close(); };

            var cancel = UiFactory.Button("Cancel", bx + 88, ClientSize.Height - 42, 80, 30);
            cancel.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            cancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };

            // Sized from their captions: at a fixed 80 px "Enregistrer" and "Speichern" were
            // cut. The pair keeps its left edge and, if it grows past the window's margin,
            // slides left as one rather than running off the edge.
            UiFactory.FitToText96(ok, 80, 22);
            UiFactory.FitToText96(cancel, 80, 22);
            cancel.Left = ok.Right + 8;
            int overRight = cancel.Right - (ClientSize.Width - 12);
            if (overRight > 0) { ok.Left -= overRight; cancel.Left -= overRight; }

            Controls.Add(_list);
            Controls.Add(ok);
            Controls.Add(cancel);

            AcceptButton = ok;
            CancelButton = cancel;

            RefreshList();
            ThemeManager.Apply(this, _theme);
            UiFactory.ScaleToScreen(this);
        }

        /// <summary>Opens on step <paramref name="index"/> (a double-click in the Live Monitor): picked, and in view.</summary>
        public void ShowStep(int index)
        {
            if (index < 0 || index >= _list.Items.Count) { return; }
            Shown += (s, e) =>
            {
                try
                {
                    _list.SelectedIndices.Clear();
                    _list.Items[index].Selected = true;
                    _list.Items[index].Focused = true;
                    _list.EnsureVisible(index);
                    _list.Focus();
                }
                catch { }
            };
        }

        private void RefreshList()
        {
            _list.BeginUpdate();
            _list.Items.Clear();

            long cumulativeMs = 0;

            for (int i = 0; i < _working.Actions.Count; i++)
            {
                MacroAction a = _working.Actions[i];
                var item = new ListViewItem((i + 1).ToString());
                item.SubItems.Add(FormatTimestamp(cumulativeMs));
                item.SubItems.Add(Models.MacroAction.FriendlyType(a.Type));
                item.SubItems.Add(DetailFor(a));
                item.Tag = i;
                _list.Items.Add(item);

                // The Time column shows when each step *starts*. A Delay step
                // therefore advances the clock for the next row, not its own.
                if (a.Type == MacroActionType.Delay)
                {
                    cumulativeMs += a.DelayMilliseconds;
                }
            }

            _list.EndUpdate();

            _summary.Text = Localization.F("{0} steps\n≈ {1} ms total",
                _working.StepCount, _working.EstimatedDurationMs);
        }

        private static string FormatTimestamp(long ms)
        {
            if (ms >= 60_000)
            {
                long min = ms / 60_000;
                long rem = ms - min * 60_000;
                return string.Create(Localization.NumberCulture, $"{min}m {rem / 1000.0:0.0}s");
            }
            if (ms >= 1_000)
            {
                return string.Create(Localization.NumberCulture, $"{ms / 1000.0:0.00}s");
            }
            return ms + "ms";
        }

        private static string DetailFor(MacroAction a)
        {
            switch (a.Type)
            {
                case MacroActionType.Delay:
                    return a.DelayMilliseconds + " ms";
                case MacroActionType.MouseMove:
                    return $"({a.X}, {a.Y})";
                case MacroActionType.MouseMoveRelative:
                    return MacroAction.RelativeText(a.X, a.Y);
                case MacroActionType.Wheel:
                    return "delta " + a.WheelDelta;
                case MacroActionType.KeyDown:
                case MacroActionType.KeyUp:
                    return MacroAction.KeyName(a.VirtualKey);
                case MacroActionType.Script:
                    return a.ScriptFileName() + "  ·  " + a.ScriptTimeoutMs + " ms";
                default:
                    return $"({a.X}, {a.Y})";
            }
        }

        private int FirstSelectedIndex()
        {
            return _list.SelectedItems.Count == 0 ? -1 : _list.SelectedItems[0].Index;
        }

        private void DeleteSelected()
        {
            if (_list.SelectedItems.Count == 0)
            {
                return;
            }

            // Collect indices descending so removals do not shift the rest.
            var indices = new System.Collections.Generic.List<int>();
            foreach (ListViewItem item in _list.SelectedItems)
            {
                indices.Add(item.Index);
            }
            indices.Sort();
            indices.Reverse();

            foreach (int idx in indices)
            {
                if (idx >= 0 && idx < _working.Actions.Count)
                {
                    _working.Actions.RemoveAt(idx);
                }
            }

            RefreshList();
        }

        private void MoveSelected(int delta)
        {
            int index = FirstSelectedIndex();
            if (index < 0)
            {
                return;
            }

            int target = index + delta;
            if (target < 0 || target >= _working.Actions.Count)
            {
                return;
            }

            MacroAction temp = _working.Actions[index];
            _working.Actions[index] = _working.Actions[target];
            _working.Actions[target] = temp;

            RefreshList();
            if (target < _list.Items.Count)
            {
                _list.Items[target].Selected = true;
                _list.Items[target].Focused = true;
            }
        }

        private void EditDelay()
        {
            int index = FirstSelectedIndex();
            if (index < 0)
            {
                return;
            }

            MacroAction a = _working.Actions[index];
            if (a.Type != MacroActionType.Delay)
            {
                MessageBox.Show(this, Utils.Localization.T("Select a delay step to edit its duration."),
                    "Tempo", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string input = TextPromptForm.Show(this, _theme, Localization.T("Edit Delay"),
                Localization.T("Delay in milliseconds:"), a.DelayMilliseconds.ToString());

            if (TryParseInt(input, out int ms) && ms >= 0)
            {
                a.DelayMilliseconds = ms;
                RefreshList();
                if (index < _list.Items.Count)
                {
                    _list.Items[index].Selected = true;
                }
            }
        }

        private void InsertDelay()
        {
            string input = TextPromptForm.Show(this, _theme, Localization.T("Insert Delay"),
                Localization.T("Delay in milliseconds:"), "100");

            if (!TryParseInt(input, out int ms) || ms < 0)
            {
                return;
            }

            int index = FirstSelectedIndex();
            var step = new MacroAction(MacroActionType.Delay) { DelayMilliseconds = ms };

            if (index < 0)
            {
                _working.Actions.Add(step);
            }
            else
            {
                _working.Actions.Insert(index + 1, step);
            }

            RefreshList();
        }

        private void ScaleDelays()
        {
            string input = TextPromptForm.Show(this, _theme, Localization.T("Scale Delays"),
                Localization.T("Scale every delay by a percentage (50 = half as long, 200 = twice as long):"), "100");

            if (!TryParseDouble(input, out double percent) || percent <= 0)
            {
                return;
            }

            double factor = percent / 100.0;
            foreach (var a in _working.Actions)
            {
                if (a.Type == MacroActionType.Delay)
                {
                    long scaled = (long)Math.Round(a.DelayMilliseconds * factor);
                    if (scaled < 0) scaled = 0;
                    if (scaled > int.MaxValue) scaled = int.MaxValue;
                    a.DelayMilliseconds = (int)scaled;
                }
            }

            RefreshList();
        }

        private void RemoveOfType(MacroActionType type)
        {
            _working.Actions.RemoveAll(a => a.Type == type);
            RefreshList();
        }

        private int InsertIndex()
        {
            int sel = FirstSelectedIndex();
            return sel < 0 ? _working.Actions.Count : sel + 1;
        }

        private void InsertClick()
        {
            using (var dlg = new InsertClickForm(_theme))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }

                int x = 0, y = 0;

                if (dlg.PickPosition)
                {
                    Hide();
                    System.Threading.Thread.Sleep(120);
                    try
                    {
                        using (var picker = new CoordinatePickerForm(_theme))
                        {
                            if (picker.ShowDialog() != DialogResult.OK)
                            {
                                return;
                            }
                            x = picker.PickedX;
                            y = picker.PickedY;
                        }
                    }
                    finally
                    {
                        Show();
                        Activate();
                    }
                }
                else
                {
                    ScreenGeometry.TryGetCursorPosition(out x, out y);
                }

                MacroActionType down, up;
                if (dlg.SelectedSideButton == 1)
                {
                    down = MacroActionType.X1Down; up = MacroActionType.X1Up;
                }
                else if (dlg.SelectedSideButton == 2)
                {
                    down = MacroActionType.X2Down; up = MacroActionType.X2Up;
                }
                else
                {
                    switch (dlg.SelectedButton)
                    {
                        case MouseButtonType.Right:
                            down = MacroActionType.RightDown; up = MacroActionType.RightUp; break;
                        case MouseButtonType.Middle:
                            down = MacroActionType.MiddleDown; up = MacroActionType.MiddleUp; break;
                        default:
                            down = MacroActionType.LeftDown; up = MacroActionType.LeftUp; break;
                    }
                }

                int at = InsertIndex();
                _working.Actions.Insert(at, new MacroAction(down) { X = x, Y = y });
                _working.Actions.Insert(at + 1, new MacroAction(MacroActionType.Delay) { DelayMilliseconds = 40 });
                _working.Actions.Insert(at + 2, new MacroAction(up) { X = x, Y = y });
                RefreshList();
            }
        }

        private void InsertKey()
        {
            using (var dlg = new KeyCaptureForm(_theme))
            {
                if (dlg.ShowDialog(this) != DialogResult.OK || dlg.VirtualKey == 0)
                {
                    return;
                }

                int at = InsertIndex();
                _working.Actions.Insert(at, new MacroAction(MacroActionType.KeyDown) { VirtualKey = dlg.VirtualKey });
                _working.Actions.Insert(at + 1, new MacroAction(MacroActionType.Delay) { DelayMilliseconds = 30 });
                _working.Actions.Insert(at + 2, new MacroAction(MacroActionType.KeyUp) { VirtualKey = dlg.VirtualKey });
                RefreshList();
            }
        }

        /// <summary>
        /// Inserts a Script step — or edits the selected one, so double work isn't needed
        /// to change a timeout. No surrounding delay is added, unlike a key: the script's
        /// own run time IS the gap.
        /// </summary>
        private void InsertScript()
        {
            try
            {
                int index = FirstSelectedIndex();
                MacroAction selected = index >= 0 && index < _working.Actions.Count
                    ? _working.Actions[index] : null;
                bool editing = selected != null && selected.Type == MacroActionType.Script;

                using (var dlg = new ScriptStepForm(_theme, editing ? selected : null))
                {
                    if (dlg.ShowDialog(this) != DialogResult.OK || dlg.Result == null) { return; }

                    if (editing)
                    {
                        _working.Actions[index] = dlg.Result;
                    }
                    else
                    {
                        _working.Actions.Insert(InsertIndex(), dlg.Result);
                    }
                    RefreshList();
                }
            }
            catch (Exception ex) { Utils.Logger.Swallow("MacroEditorForm.InsertScript", ex); }
        }

        private void EditPosition()
        {
            int index = FirstSelectedIndex();
            if (index < 0)
            {
                return;
            }

            MacroAction a = _working.Actions[index];
            bool hasPosition =
                a.Type == MacroActionType.MouseMove ||
                MacroAction.IsButtonPress(a.Type) || MacroAction.IsButtonRelease(a.Type);

            if (!hasPosition)
            {
                MessageBox.Show(this, Utils.Localization.T("Select a move or click step to edit its position."),
                    "Tempo", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            using (var dlg = new PointInputForm(_theme, a.X, a.Y))
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    a.X = dlg.X;
                    a.Y = dlg.Y;
                    RefreshList();
                    if (index < _list.Items.Count)
                    {
                        _list.Items[index].Selected = true;
                    }
                }
            }
        }

        private void RemoveKeys()
        {
            _working.Actions.RemoveAll(a =>
                a.Type == MacroActionType.KeyDown || a.Type == MacroActionType.KeyUp);
            RefreshList();
        }

        // A number typed into a prompt is read the plain way first ("1500", "37.5"), then the way Tempo's language writes it
        // (NumberCulture — Windows' own format when Windows is in that language) (round 52): "1.500" in German or "37,5" in
        // Spanish was turned away, and the prompt closed with nothing changed and nothing said. A whole number may carry
        // thousands separators; a decimal may not, so an English "37,5" is still refused rather than read as 375. Not
        // Windows' format as well when it is another language's: a German Tempo on an English Windows would read "1,5" as 15.
        internal static bool TryParseInt(string text, out int value)
        {
            string t = (text ?? string.Empty).Trim();
            return int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
                || int.TryParse(AsTyped(t), NumberStyles.Integer | NumberStyles.AllowThousands, Localization.NumberCulture, out value);
        }

        internal static bool TryParseDouble(string text, out double value)
        {
            string t = (text ?? string.Empty).Trim();
            return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                || double.TryParse(t, NumberStyles.Float, Localization.NumberCulture, out value);
        }

        /// <summary>French groups thousands with a narrow no-break space (U+202F) that no keyboard types: a space typed
        /// there, or a no-break one, counts as it.</summary>
        private static string AsTyped(string t)
        {
            string group = Localization.NumberCulture.NumberFormat.NumberGroupSeparator;
            if (group.Length != 1 || !char.IsWhiteSpace(group[0])) { return t; }
            return t.Replace(' ', group[0]).Replace(' ', group[0]).Replace(' ', group[0]);
        }
    }
}

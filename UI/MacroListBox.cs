using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using AutoClicker.Models;

namespace AutoClicker.UI
{
    /// <summary>
    /// The Saved-macros list, drawn by Tempo.
    ///
    /// This was the last stock WinForms ListBox left in the app: the pass that made the
    /// other lists readable and colour-coded (Live Monitor, Recent sessions, Multi-Point,
    /// the step editor) never reached it. So it rendered one flat line per macro straight
    /// from ToString — "Macro 16-11-12 • 341 steps • 2.7 s" — every row the same weight
    /// and colour, with Windows' own blue selection bar that ignores the theme entirely.
    ///
    /// Two problems with that beyond looks. The NAME is what you scan for and it competed
    /// for attention with two numbers you rarely need. And the macro already knows things
    /// the row never showed: how many times you have played it, and when you last did —
    /// which is exactly how you tell "grind" apart from "grind Copy" and the eight
    /// auto-named recordings around them.
    ///
    /// So: name on its own line in full-strength text, everything else demoted to a muted
    /// second line, play count and recency added, favourites starred, and a selection that
    /// matches the rest of Tempo.
    /// </summary>
    internal sealed class MacroListBox : ListBox
    {
        private Theme _theme;
        private int _hoverIndex = -1;
        private int _dropLine = -1;

        // The two lines' fonts. Points, so they grow with the screen's scale by themselves. Round 40 (the user's mockup:
        // "larger list, better spacing, clearer statistics"): 10 / 8.5, up from 9.5 / 8.25, in a taller row.
        private const float NamePt = 10f, MetaPt = 8.5f;

        // The column at the left of every row where the selected one shows its ▶ (the one Play and Enter play), so the
        // names start at one place whether a row is selected or not.
        private const int MarkerColumn = 16;

        // Every other size here is a 100% number, multiplied out by Px for the screen's scale.
        //
        // They were plain pixels: a 40 px row with the name in a 17 px band and the detail line
        // 20 px down. The fonts are points, so on a 150% laptop the text came out half as big
        // again while the row stayed 40 px — the name ran into the detail line and both lost
        // their bottoms ("Macro 10-39-20" over a cut-off "137 steps · 3.2 s"). Now the row is as
        // tall as its two lines at this DPI: 40 px at 100% as before, 60 px at 150%.
        // 8 (was 10) since round 40: the ▶ column took room the detail line needs.
        private const int PadX = 8;

        public MacroListBox()
        {
            DrawMode = DrawMode.OwnerDrawFixed;
            ItemHeight = RowHeightForDpi();
            BorderStyle = BorderStyle.FixedSingle;
            IntegralHeight = false;   // otherwise WinForms trims the control's height to whole rows
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
        }

        /// <summary>The screen's scale: 1 at 100%, 1.5 at 150%. Tempo is System-DPI-aware, so this is the system DPI.</summary>
        private float DpiScale => DeviceDpi / 96f;

        /// <summary>A 100% size in pixels at this screen's scale.</summary>
        private int Px(float size96) => (int)Math.Round(size96 * DpiScale, MidpointRounding.AwayFromZero);

        /// <summary>A text line's height in GDI+ (what DrawString lays out) at <paramref name="dpi"/>.</summary>
        private static int LineHeight(Font f, float dpi) => (int)Math.Ceiling(f.GetHeight(dpi));

        /// <summary>
        /// Insets (2 + 2), the gap above the name (6), between the lines (1) and below the detail (4), around the two lines
        /// as they measure at this DPI: 48 px at 100%, up from 40, so the rows breathe (round 40).
        /// </summary>
        private int RowHeightForDpi()
        {
            using (var nameFont = new Font(Font.FontFamily, NamePt, FontStyle.Bold))
            using (var metaFont = new Font(Font.FontFamily, MetaPt, FontStyle.Regular))
            {
                return Px(2 + 6 + 1 + 4 + 2) + LineHeight(nameFont, DeviceDpi) + LineHeight(metaFont, DeviceDpi);
            }
        }

        // The row height follows the font family (the name and detail fonts take it from Font) and is set
        // again once the window exists, after WinForms has scaled the page, so it is never scaled twice.
        protected override void OnFontChanged(EventArgs e)
        {
            DropFonts();
            base.OnFontChanged(e);
            ItemHeight = RowHeightForDpi();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int want = RowHeightForDpi();
            if (ItemHeight != want) { ItemHeight = want; }
        }

        public void ApplyTheme(Theme theme)
        {
            if (theme == null) { return; }
            _theme = theme;
            BackColor = theme.Surface;
            ForeColor = theme.Text;
            Invalidate();
        }

        private const int WM_ERASEBKGND = 0x0014;
        private const int WM_VSCROLL = 0x0115;
        private const int WM_MOUSEWHEEL = 0x020A;

        /// <summary>
        /// At its first or last row (or with every macro in view) a turn of the wheel goes on to the Macros page, instead of
        /// being kept by a list that cannot move (round 67: the wheel scan's dead spot over "Saved macros").
        /// </summary>
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (WheelBubble.HandOnAtEnd(this, e)) { return; }
            base.OnMouseWheel(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_ERASEBKGND)
            {
                // Don't let Windows blank the client area before the rows are drawn.
                //
                // OnDrawItem already fills every pixel of every row, so the erase only
                // repaints ground that is about to be painted again — and when the list
                // SCROLLS, that happens for the whole visible area on every notch. Erase,
                // then draw, erase, then draw: that is the flicker. Suppressing it costs
                // nothing because nothing depends on it, except the strip below the last
                // row, which has no item to paint it and is handled below.
                EraseBelowLastRow(m.WParam);
                m.Result = (IntPtr)1;
                return;
            }

            base.WndProc(ref m);

            // A wheel notch or a scrollbar drag moves the ROWS, not the pointer, so no
            // MouseMove arrives — the highlight stayed on the same row INDEX, which now
            // holds a different macro. It looked like the highlight jumping to a row the
            // cursor wasn't on. Re-read what is actually under the pointer instead.
            if (m.Msg == WM_VSCROLL || m.Msg == WM_MOUSEWHEEL)
            {
                UpdateHoverFromCursor();
            }
        }

        /// <summary>
        /// Paints the strip below the last row — the only part of the client area no
        /// OnDrawItem covers, and therefore the only part the suppressed erase still
        /// owed. One fill, and only when the rows don't reach the bottom.
        /// </summary>
        private void EraseBelowLastRow(IntPtr hdc)
        {
            if (hdc == IntPtr.Zero) { return; }
            try
            {
                int visibleRows = Math.Max(0, Items.Count - TopIndex);
                int filled = visibleRows * ItemHeight;
                if (filled >= ClientSize.Height) { return; }
                var strip = new Rectangle(0, filled, ClientSize.Width, ClientSize.Height - filled);
                using (var g = Graphics.FromHdc(hdc))
                using (var b = new SolidBrush(_theme != null ? _theme.Surface : BackColor))
                {
                    g.FillRectangle(b, strip);
                }
            }
            catch { }
        }

        /// <summary>Re-reads which row the pointer is over, after the rows have moved.</summary>
        private void UpdateHoverFromCursor()
        {
            if (!IsHandleCreated) { return; }
            try
            {
                Point p = PointToClient(Cursor.Position);
                SetHover(ClientRectangle.Contains(p) ? IndexFromPoint(p) : -1);
            }
            catch { }
        }

        /// <summary>
        /// Moves the hover highlight, repainting ONLY the two rows involved. The old
        /// code invalidated the whole control for a one-row change, so every mouse move
        /// across the list redrew all eleven rows.
        /// </summary>
        private void SetHover(int index)
        {
            if (index == _hoverIndex) { return; }
            int previous = _hoverIndex;
            _hoverIndex = index;
            InvalidateRow(previous);
            InvalidateRow(index);
            // And the rows above them: each row draws the separator under it, which gives way to a lifted row below.
            InvalidateRow(previous - 1);
            InvalidateRow(index - 1);
        }

        private int _lastSelected = -1;

        protected override void OnSelectedIndexChanged(EventArgs e)
        {
            base.OnSelectedIndexChanged(e);
            // Windows redraws the row that lost the selection and the one that got it; the separators above them are
            // drawn by the rows above (see SetHover).
            int now = SelectedIndex;
            if (now != _lastSelected)
            {
                InvalidateRow(_lastSelected - 1);
                InvalidateRow(now - 1);
                _lastSelected = now;
            }
        }

        private void InvalidateRow(int index)
        {
            if (index < 0 || index >= Items.Count) { return; }
            try { Invalidate(GetItemRectangle(index)); } catch { }
        }

        /// <summary>
        /// Where a drag would drop, as an INSERTION POINT: 0..Count, where Count means "after the last
        /// row". -1 hides the line. Set while dragging; the line is drawn by <see cref="OnDrawItem"/>.
        /// </summary>
        public int DropLineIndex
        {
            get { return _dropLine; }
            set
            {
                if (_dropLine == value) { return; }
                _dropLine = value;
                Invalidate();   // the line straddles two rows, so repaint rather than chase both
            }
        }

        /// <summary>
        /// The insertion point a drop at <paramref name="clientPoint"/> means. The upper half of a row
        /// inserts BEFORE it and the lower half after, which is what makes dropping between two rows
        /// feel exact; below the last row appends.
        /// </summary>
        public int DropIndexAt(Point clientPoint)
        {
            if (Items.Count == 0) { return 0; }
            int index = IndexFromPoint(clientPoint);
            if (index < 0)
            {
                // Past the last row (IndexFromPoint gives -1 there) → append; above the top → 0.
                return clientPoint.Y > 0 ? Items.Count : 0;
            }
            Rectangle row = GetItemRectangle(index);
            return clientPoint.Y > row.Y + row.Height / 2 ? index + 1 : index;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            SetHover(IndexFromPoint(e.Location));
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            SetHover(-1);
        }

        // Made once (round 69). Every row made its two fonts and three string formats and threw them away, at every paint — and
        // the list is painted whole at each step of its scroll bar (ScrollSkin scrolls a list box with its painting held, to keep
        // clear of Windows' smooth-scroll stall). Made again when the list's font changes.
        private Font _nameFont, _metaFont;
        private Font NameFont => _nameFont ??= new Font(Font.FontFamily, NamePt, FontStyle.Bold);
        private Font MetaFont => _metaFont ??= new Font(Font.FontFamily, MetaPt, FontStyle.Regular);
        private static readonly StringFormat NoWrapCut = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
        private static readonly StringFormat NoWrapCutRight = new StringFormat
        {
            Alignment = StringAlignment.Far,
            FormatFlags = StringFormatFlags.NoWrap,
            Trimming = StringTrimming.EllipsisCharacter
        };

        private void DropFonts()
        {
            _nameFont?.Dispose();
            _nameFont = null;
            _metaFont?.Dispose();
            _metaFont = null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { DropFonts(); }
            base.Dispose(disposing);
        }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if (_theme == null || e.Index < 0 || e.Index >= Items.Count) { return; }
            // Drawn into a picture and copied onto the list in one go (round 69). GDI+ anti-aliasing and ClearType drawn straight
            // onto the window read its pixels back at every edge and every glyph: a repaint of the whole list — which every step
            // of its scroll bar is — took about 14 ms (r67check barcost). See PaintBuffer.
            IntPtr hdc = IntPtr.Zero;
            try { hdc = e.Graphics.GetHdc(); } catch { hdc = IntPtr.Zero; }
            if (hdc == IntPtr.Zero)
            {
                DrawRow(e.Graphics, e);
                return;
            }
            try { PaintBuffer.PaintAt(hdc, e.Bounds, g => DrawRow(g, e)); }
            finally { e.Graphics.ReleaseHdc(hdc); }
        }

        /// <summary>One row, in the list's own coordinates (e.Bounds), on <paramref name="g"/>.</summary>
        private void DrawRow(Graphics g, DrawItemEventArgs e)
        {
            Theme th = _theme;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            var macro = Items[e.Index] as Macro;
            bool selected = (e.State & DrawItemState.Selected) != 0;
            bool hover = e.Index == _hoverIndex && !selected;

            // Background. Rounded and inset, like the sidebar's nav buttons — the stock
            // full-bleed blue bar is the single most out-of-place thing on this page.
            // The fill before smoothing is on: smoothed, its first row and column cover by half only, and since the rows are drawn in
            // the buffer the combo boxes and the spinners use too (round 69), pieces of those showed there — short coloured
            // lines along the top of every row (round 70, r67check leaks).
            g.SmoothingMode = SmoothingMode.None;
            using (var back = new SolidBrush(th.Surface))
            {
                g.FillRectangle(back, e.Bounds);
            }
            g.SmoothingMode = SmoothingMode.AntiAlias;

            var row = new Rectangle(e.Bounds.X + Px(3), e.Bounds.Y + Px(2),
                                    e.Bounds.Width - Px(6), e.Bounds.Height - Px(4));

            // The inks of this row: plain on the card; on the selection, the theme's text and muted text moved where
            // they read on the accent fill (round 40: the selection is the accent itself now, as in the user's mockup,
            // not a faint wash of it with a bar).
            Color rowFill = th.Surface;
            Color nameInk = th.Text, metaInk = th.TextMuted;
            if (selected || hover)
            {
                rowFill = selected
                    ? Blend(th.Accent, th.Surface, 0.38)
                    : Blend(th.Surface2, th.Surface, 0.45);
                using (var path = Rounded(row, Px(8)))
                using (var b = new SolidBrush(rowFill))
                {
                    g.FillPath(b, path);
                }
                if (selected)
                {
                    nameInk = Theme.Readable(th.Text, rowFill, 4.5);
                    metaInk = Theme.Readable(Blend(nameInk, rowFill, 0.22), rowFill, 4.5);
                }
            }
            else if (e.Index < Items.Count - 1 && SelectedIndex != e.Index + 1 && _hoverIndex != e.Index + 1)
            {
                // A hairline between rows, from where the words start; it gives way next to a lifted row.
                using (var line = new Pen(Blend(th.Border, th.Surface, 0.45), 1f))
                {
                    int y = e.Bounds.Bottom - 1;
                    g.DrawLine(line, row.X + Px(PadX) + Px(MarkerColumn), y, row.Right - Px(4), y);
                }
            }

            // The drop line for a drag-reorder. Drawn here because every pixel of the control is painted
            // by OnDrawItem — there is no background left to draw it on — so it rides on the row above
            // or below the insertion point, whichever this call is painting.
            if (_dropLine >= 0)
            {
                using (var pen = new Pen(th.Accent, 2f * DpiScale))
                {
                    if (e.Index == _dropLine)
                    {
                        g.DrawLine(pen, e.Bounds.X + Px(3), e.Bounds.Y + Px(1), e.Bounds.Right - Px(3), e.Bounds.Y + Px(1));
                    }
                    else if (e.Index == _dropLine - 1)
                    {
                        g.DrawLine(pen, e.Bounds.X + Px(3), e.Bounds.Bottom - Px(1), e.Bounds.Right - Px(3), e.Bounds.Bottom - Px(1));
                    }
                }
            }

            if (macro == null) { return; }

            int markerLeft = row.X + Px(PadX) - Px(2);
            int textLeft = row.X + Px(PadX) + Px(MarkerColumn);
            int textRight = row.Right - Px(PadX);
            int nameTop = row.Y + Px(6);
            int metaTop;

            // ── Line 1: the name, plus a star for favourites ──────────────────
            string name = string.IsNullOrEmpty(macro.Name) ? "(unnamed)" : macro.Name;
            Font nameFont = NameFont;
            using (var nameBrush = new SolidBrush(nameInk))
            {
                // Measured on the Graphics that draws it, so the band always holds the line it draws.
                int nameH = (int)Math.Ceiling(nameFont.GetHeight(g));
                metaTop = nameTop + nameH + Px(1);

                // ▶ on the selected row, in the marker column, centred on the two lines: the macro Play and Enter play.
                if (selected)
                {
                    float s = Px(9);
                    float mx = markerLeft + (Px(MarkerColumn) - s) / 2f;
                    float my = row.Y + (row.Height - s) / 2f;
                    using (var mark = new SolidBrush(nameInk))
                    {
                        g.FillPolygon(mark, new[]
                        {
                            new PointF(mx, my), new PointF(mx + s * 0.9f, my + s / 2f), new PointF(mx, my + s)
                        });
                    }
                }
                if (macro.IsFavorite)
                {
                    using (var star = new SolidBrush(th.Warning))
                    {
                        g.DrawString("★", nameFont, star, textLeft - Px(2), nameTop);
                    }
                    textLeft += Px(15);
                }
                g.DrawString(name, nameFont, nameBrush, new RectangleF(textLeft, nameTop, textRight - textLeft, nameH), NoWrapCut);
            }

            // ── Line 2: the detail, demoted ───────────────────────────────────
            // A macro that has never been played used to print neither a play count nor a
            // recency — two blank columns, which reads as "this row failed to load" rather
            // than "this one is new". Both halves now always say something: how many times
            // it ran (or that it hasn't), and how long ago that was (or how old it is).
            // Translated. This whole line is painted straight onto the row, so it touches
            // no helper that could have caught it — and it is the most-read text on the
            // tab. Every macro's detail line was English in all five other languages.
            bool everPlayed = macro.TimesPlayed > 0;
            // " • " between the parts, as in the mockup and the library line under the list — and two spaces narrower
            // than the old "  ·  ", which this line, short of room in the longer languages, can use.
            string meta = Utils.Localization.F("{0} steps", macro.StepCount.ToString("N0", Utils.Localization.NumberCulture))
                + " • " + ShortTime(macro.EstimatedDurationMs);
            // COUNT FIRST — "2× played", not "played 2×". This line is trimmed with an
            // ellipsis when it runs out of room, and it does run out in the longer
            // languages: Spanish "reproducido 2×" came back as "reproducid…", throwing
            // away the only part that carried information. With the number in front, a
            // trim costs the word and keeps the count.
            meta += " • " + (everPlayed
                ? Utils.Localization.F("{0}× played", macro.TimesPlayed)
                : Utils.Localization.T("never played"));
            Font metaFont = MetaFont;
            using (var metaBrush = new SolidBrush(metaInk))
            {
                int metaH = (int)Math.Ceiling(metaFont.GetHeight(g));
                // Last played when it has been, otherwise how old the recording is — so
                // the column is never empty. "old" rather than "ago" makes clear which
                // of the two dates is being shown without needing a second label.
                string ago = everPlayed
                    ? Ago(macro.LastPlayedUtc)
                    : Age(macro.CreatedUtc);
                // The recency column is as wide as its words, up to 64px (at 100%) — the longest translations,
                // "il y a 2mo", "creado 2me", "2Mo alt", sit inside that — so every pixel it does not use goes to the
                // detail line to its left, the one that runs out of room ("3× play…" in English once the rows gained
                // their ▶ column, round 40). It was a fixed 62. The draw below trims with an ellipsis rather than
                // clipping mid-glyph, so a language that still overruns degrades readably.
                int agoWidth = ago.Length > 0
                    ? Math.Min(Px(64), (int)Math.Ceiling(g.MeasureString(ago, metaFont, PointF.Empty, StringFormat.GenericDefault).Width) + Px(2))
                    : 0;
                int metaWidth = ago.Length > 0
                    ? textRight - textLeft - agoWidth - Px(8)
                    : textRight - textLeft;

                g.DrawString(meta, metaFont, metaBrush,
                    new RectangleF(textLeft, metaTop, Math.Max(Px(20), metaWidth), metaH), NoWrapCut);

                // Recency, right-aligned: the fastest way to spot the one you actually use
                // among a pile of auto-named recordings.
                if (ago.Length > 0)
                {
                    g.DrawString(ago, metaFont, metaBrush,
                        new RectangleF(textRight - agoWidth, metaTop, agoWidth, metaH), NoWrapCutRight);
                }
            }
        }

        /// <summary>"2.7 s" / "2.6 min" — the same shape the old single line used.</summary>
        private static string ShortTime(long ms)
        {
            if (ms <= 0) { return "0 s"; }
            double s = ms / 1000.0;
            if (s < 60) { return s.ToString("0.#", Utils.Localization.NumberCulture) + " s"; }
            return (s / 60.0).ToString("0.#", Utils.Localization.NumberCulture) + " min";
        }

        /// <summary>
        /// Compact "how old is this recording" for macros that have never been played,
        /// so their right-hand column carries something instead of nothing. Reads "3d
        /// old" against the played rows' "3d ago", which is enough to tell them apart.
        /// </summary>
        private static string Age(DateTime utc)
        {
            if (utc == default) { return ""; }
            try
            {
                TimeSpan d = DateTime.UtcNow - utc;
                if (d.TotalSeconds < 0) { return Utils.Localization.T("new"); }  // clock skew, or just saved
                if (d.TotalMinutes < 60) { return Utils.Localization.T("new"); }
                if (d.TotalHours < 24) { return Utils.Localization.F("{0}h old", (int)d.TotalHours); }
                if (d.TotalDays < 30) { return Utils.Localization.F("{0}d old", (int)d.TotalDays); }
                return Utils.Localization.F("{0}mo old", (int)(d.TotalDays / 30));
            }
            catch { return ""; }
        }

        /// <summary>Compact "when did I last run this" — empty when never played.</summary>
        private static string Ago(DateTime? utc)
        {
            if (utc == null) { return ""; }
            try
            {
                TimeSpan d = DateTime.UtcNow - utc.Value;
                if (d.TotalSeconds < 90) { return Utils.Localization.T("just now"); }
                if (d.TotalMinutes < 60) { return Utils.Localization.F("{0}m ago", (int)d.TotalMinutes); }
                if (d.TotalHours < 24) { return Utils.Localization.F("{0}h ago", (int)d.TotalHours); }
                if (d.TotalDays < 30) { return Utils.Localization.F("{0}d ago", (int)d.TotalDays); }
                return Utils.Localization.F("{0}mo ago", (int)(d.TotalDays / 30));
            }
            catch { return ""; }
        }

        private static Color Blend(Color a, Color b, double t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return Color.FromArgb(
                (int)(a.R * (1 - t) + b.R * t),
                (int)(a.G * (1 - t) + b.G * t),
                (int)(a.B * (1 - t) + b.B * t));
        }

        private static GraphicsPath Rounded(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            if (r.Width <= 0 || r.Height <= 0) { path.AddRectangle(r); return path; }
            int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d <= 0) { path.AddRectangle(r); return path; }
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}

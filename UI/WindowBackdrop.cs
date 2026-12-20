using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace AutoClicker.UI
{
    /// <summary>
    /// Paints ONE shared background image as a single seamless wallpaper spanning the
    /// whole window. Every surface that wants to show the backdrop (the header, the
    /// sidebar, each tab page, the footer band) calls <see cref="Paint"/> with the
    /// SAME image instance; each draws only the slice that falls behind its own bounds,
    /// computed against the form's client area. Because the cover-fit is calculated
    /// once against the whole window and every surface offsets into it by its own
    /// position, the slices line up edge-to-edge — no more separate, misaligned copies
    /// in the header vs. the page vs. the footer (the "overlap" this replaces).
    ///
    /// The image is owned and animated by ONE owner (MainForm) with a single
    /// ImageAnimator; surfaces here never dispose it and never register their own
    /// animator (multiple animators on one image make it play at multiple speeds).
    /// A shared instance also means every region shows the SAME frame, so the seam is
    /// invisible even mid-animation.
    /// </summary>
    public static class WindowBackdrop
    {
        /// <summary>Cover-fit rectangle (form-client coords) for <paramref name="img"/> over the form.</summary>
        public static Rectangle CoverRect(Size img, Size form)
        {
            if (img.Width <= 0 || img.Height <= 0 || form.Width <= 0 || form.Height <= 0)
            {
                return Rectangle.Empty;
            }
            double scale = Math.Max(form.Width / (double)img.Width, form.Height / (double)img.Height);
            int w = (int)Math.Ceiling(img.Width * scale);
            int h = (int)Math.Ceiling(img.Height * scale);
            int x = (form.Width - w) / 2;
            int y = (form.Height - h) / 2;
            return new Rectangle(x, y, w, h);
        }

        /// <summary>
        /// Fills <paramref name="surface"/> with its aligned slice of the shared image,
        /// then a readability scrim of <paramref name="baseColor"/> at
        /// <paramref name="dimPercent"/>. Returns false (drawing nothing) when there is
        /// no image or the surface isn't parented to a form yet, so callers can fall
        /// back to their normal background.
        /// </summary>
        // ── Per-surface cache of the finished slice ────────────────────────────
        //
        // Painting used to rescale the whole image at HighQualityBilinear and refill the
        // scrim on EVERY paint, for every surface. The page had been given a cached
        // composite for exactly this reason; the header, sidebar and footer band never
        // were, so they kept paying full price.
        //
        // That was the app's idle cost. A wallpaper also puts the window into
        // WS_EX_COMPOSITED, so any repaint anywhere — the 200 ms status tick is enough —
        // redraws the whole window and made all three surfaces rescale a 900x507 image
        // up to ~1850 px wide from scratch. Measured at idle, window open and nothing
        // running: ~103% of one CPU core with a wallpaper set against ~13% without it.
        // A saturated UI thread is what made dragging the window and the notification
        // animations stutter — they were queued behind this.
        //
        // The scaled slice only changes when the image, the window size, the surface's
        // position/size or the dim setting change, so it is composed once and blitted
        // afterwards. Keyed weakly off the control so nothing is kept alive.
        private sealed class Slice
        {
            public Bitmap Bmp;       // scaled slice + scrim: what is blitted
            public Bitmap Scaled;    // scaled slice alone — a Dim change re-composes from it, no rescale
            public Image Img;
            public Size FormClient;
            public Point Offset;
            public Size SurfaceSize;
            public int Dim;
            public int BaseArgb;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, Slice> Cache =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Control, Slice>();

        /// <summary>
        /// Drops every cached slice. Call when the shared image itself is swapped or its
        /// animation advances a frame, so the next paint recomposes.
        /// </summary>
        public static void InvalidateCache()
        {
            // ConditionalWeakTable has no Clear on this target, so entries are expired by
            // stamping a null image — the next paint sees the mismatch and rebuilds.
            lock (CacheLock) { CacheEpoch++; }
        }

        private static readonly object CacheLock = new object();
        private static int CacheEpoch;
        private static int _lastSeenEpoch;

        public static bool Paint(Graphics g, Control surface, Image img, int dimPercent, Color baseColor)
        {
            if (g == null) { return false; }
            Bitmap slice = Compose(surface, img, dimPercent, baseColor);
            if (slice == null) { return false; }
            // The whole point: a plain unscaled blit instead of a rescale + scrim fill.
            Blit(g, slice, new Rectangle(0, 0, slice.Width, slice.Height), new Rectangle(0, 0, slice.Width, slice.Height));
            return true;
        }

        /// <summary>
        /// The part of <paramref name="surface"/>'s slice that lies behind <paramref name="child"/>, a window of its own standing on
        /// it — a row of the sidebar (round 70). The same picture the surface itself shows there: the rows used to scale a slice of
        /// their own each, and kept the frame they had last painted while an animated wallpaper went on around them.
        /// </summary>
        public static bool PaintPart(Graphics g, Control child, Control surface, Image img, int dimPercent, Color baseColor)
        {
            if (g == null || child == null || child.Width <= 0 || child.Height <= 0) { return false; }
            Bitmap slice = Compose(surface, img, dimPercent, baseColor);
            if (slice == null) { return false; }
            Point at;
            try { at = surface.PointToClient(child.PointToScreen(Point.Empty)); }
            catch { return false; }
            BlitPart(g, slice, at, child.Size, baseColor);
            return true;
        }

        /// <summary>
        /// The <paramref name="size"/> of <paramref name="picture"/> from <paramref name="at"/>, at the top left of <paramref name="g"/>
        /// (<see cref="Blit"/>). What lies past the picture's edge is <paramref name="beyond"/>: it would keep what the buffer last held.
        /// </summary>
        internal static void BlitPart(Graphics g, Image picture, Point at, Size size, Color beyond)
        {
            var part = new Rectangle(at, size);
            Rectangle have = Rectangle.Intersect(part, new Rectangle(0, 0, picture.Width, picture.Height));
            if (have != part) { g.Clear(Color.FromArgb(255, beyond)); }
            if (have.Width <= 0 || have.Height <= 0) { return; }
            Blit(g, picture, new Rectangle(have.X - at.X, have.Y - at.Y, have.Width, have.Height), have);
        }

        /// <summary>
        /// Puts down a finished picture pixel for pixel, whatever <paramref name="g"/> is set to draw shapes with. With smoothing on
        /// — as a control that then paints rounded shapes has it — GDI+ smooths the edges of a picture as well: its first row and
        /// first column went down at half strength, over whatever the paint buffer (one for every control) last held. Thin lines
        /// along the top and the left of every row of the sidebar, and of every button on a page, over a wallpaper, different at
        /// each repaint (found round 70, r67check animstress). The picture must have no see-through parts of its own.
        /// </summary>
        internal static void Blit(Graphics g, Image picture, Rectangle to, Rectangle from)
        {
            GraphicsState was = g.Save();
            try
            {
                g.SmoothingMode = SmoothingMode.None;
                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImage(picture, to, from, GraphicsUnit.Pixel);
            }
            finally { g.Restore(was); }
        }

        /// <summary><paramref name="surface"/>'s finished slice (picture and scrim), made only when something about it changed. Null when there is none.</summary>
        private static Bitmap Compose(Control surface, Image img, int dimPercent, Color baseColor)
        {
            if (surface == null || img == null)
            {
                return null;
            }
            Form f = surface.FindForm();
            if (f == null)
            {
                return null;
            }
            Size fc = f.ClientSize;
            Rectangle cover = CoverRect(img.Size, fc);
            if (cover.IsEmpty)
            {
                return null;
            }

            // The surface's top-left in FORM-client coordinates. For a viewport-pinned
            // scrolling page this is the fixed viewport origin (PointToScreen of client
            // (0,0) doesn't move as content scrolls), so the wallpaper stays pinned.
            Point off;
            try { off = f.PointToClient(surface.PointToScreen(Point.Empty)); }
            catch { return null; }

            int w = surface.Width, h = surface.Height;
            if (w <= 0 || h <= 0)
            {
                return null;
            }

            int epoch;
            lock (CacheLock) { epoch = CacheEpoch; }
            if (epoch != _lastSeenEpoch)
            {
                _lastSeenEpoch = epoch;
                foreach (var pair in Cache) { pair.Value.Img = null; }   // force a rebuild (rescale and scrim)
            }

            Slice slice = Cache.GetValue(surface, _ => new Slice());
            // Two stages, so a Dim change (the Settings slider, many times a second while it is dragged)
            // re-composes from the already-scaled slice instead of rescaling the whole image again.
            bool scaledOk = slice.Scaled != null
                            && ReferenceEquals(slice.Img, img)
                            && slice.FormClient == fc
                            && slice.Offset == off
                            && slice.SurfaceSize.Width == w && slice.SurfaceSize.Height == h;
            bool usable = scaledOk
                          && slice.Bmp != null
                          && slice.Dim == dimPercent
                          && slice.BaseArgb == baseColor.ToArgb();

            if (!usable)
            {
                if (!scaledOk)
                {
                    if (slice.Scaled == null || slice.Scaled.Width != w || slice.Scaled.Height != h)
                    {
                        try { slice.Scaled?.Dispose(); } catch { }
                        slice.Scaled = new Bitmap(w, h);
                    }
                    using (Graphics sg = Graphics.FromImage(slice.Scaled))
                    {
                        sg.Clear(Color.Transparent);
                        sg.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        sg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        try { ImageAnimator.UpdateFrames(img); } catch { }
                        sg.DrawImage(img, new Rectangle(cover.X - off.X, cover.Y - off.Y, cover.Width, cover.Height));
                    }
                    slice.Img = img;
                    slice.FormClient = fc;
                    slice.Offset = off;
                    slice.SurfaceSize = new Size(w, h);
                }

                if (slice.Bmp == null || slice.Bmp.Width != w || slice.Bmp.Height != h)
                {
                    try { slice.Bmp?.Dispose(); } catch { }
                    slice.Bmp = new Bitmap(w, h);
                }
                using (Graphics bg = Graphics.FromImage(slice.Bmp))
                {
                    // On the theme's colour, as a page's is (BackdropTabPage): a picture with see-through parts showed whatever the
                    // buffer had held before through them, up here and in the sidebar (round 70).
                    bg.Clear(Color.FromArgb(255, baseColor));
                    bg.DrawImageUnscaled(slice.Scaled, 0, 0);
                    int alpha = Math.Max(0, Math.Min(95, dimPercent)) * 255 / 100;
                    using (var scrim = new SolidBrush(Color.FromArgb(alpha, baseColor)))
                    {
                        bg.FillRectangle(scrim, new Rectangle(0, 0, w, h));
                    }
                }
                slice.Dim = dimPercent;
                slice.BaseArgb = baseColor.ToArgb();
            }
            return slice.Bmp;
        }
    }
}

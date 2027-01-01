using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// One-shot picker for ordinary visible desktop content. Secure desktop and
// DRM-protected surfaces are outside the guarantees of desktop color sampling.
internal static class ScreenColorSampler
{
    private const uint InvalidColorRef = 0xFFFFFFFF;
    private static readonly IntPtr PerMonitorAwareV2 = new IntPtr(-4);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetPhysicalCursorPos(out NativePoint point);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetCursorPos(out NativePoint point);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    // Returns null when the user cancels (Escape or closing the overlay).
    // Exceptions are allowed to reach the caller after all owned resources have
    // been released, so a failed sample is not confused with a cancellation.
    internal static Color? PickColor(IWin32Window owner)
    {
        IntPtr previousDpiContext = IntPtr.Zero;
        bool dpiContextChanged = false;
        try
        {
            previousDpiContext = TryEnterPerMonitorDpiContext(out dpiContextChanged);
            Rectangle virtualDesktop = GetVirtualDesktopBounds();
            if (virtualDesktop.Width <= 0 || virtualDesktop.Height <= 0)
                throw new InvalidOperationException("无法读取屏幕范围，请检查显示器连接后重试。");

            // Capture before creating the overlay. The magnifier and selected
            // color read the same immutable pixels, never the overlay itself.
            using (var snapshot = CaptureSnapshot(virtualDesktop))
            {
                using (var overlay = new PickerOverlay(virtualDesktop, snapshot))
                {
                    DialogResult result = owner == null ? overlay.ShowDialog() : overlay.ShowDialog(owner);
                    return result == DialogResult.OK ? overlay.SelectedColor : null;
                }
            }
        }
        finally
        {
            if (dpiContextChanged) SetThreadDpiAwarenessContext(previousDpiContext);
        }
    }

    internal static Rectangle GetVirtualDesktopBounds()
    {
        return SystemInformation.VirtualScreen;
    }

    // Shared by the picker and its real-desktop integration check. The caller
    // establishes DPI context and owns the returned immutable snapshot.
    internal static Bitmap CaptureSnapshot(Rectangle virtualDesktop)
    {
        var snapshot = new Bitmap(virtualDesktop.Width, virtualDesktop.Height, PixelFormat.Format32bppRgb);
        try
        {
            using (Graphics graphics = Graphics.FromImage(snapshot))
                graphics.CopyFromScreen(virtualDesktop.Location, Point.Empty, virtualDesktop.Size, CopyPixelOperation.SourceCopy);
            return snapshot;
        }
        catch
        {
            snapshot.Dispose();
            throw;
        }
    }

    // Screen coordinates are virtual-desktop coordinates; local overlay origin
    // is subtracted in 64-bit arithmetic to handle negative monitor origins.
    internal static bool TryMapScreenPoint(Rectangle virtualDesktop, Point screenPoint, out Point overlayPoint)
    {
        overlayPoint = Point.Empty;
        if (virtualDesktop.Width <= 0 || virtualDesktop.Height <= 0) return false;

        long x = (long)screenPoint.X - (long)virtualDesktop.X;
        long y = (long)screenPoint.Y - (long)virtualDesktop.Y;
        if (x < 0 || y < 0 || x >= virtualDesktop.Width || y >= virtualDesktop.Height) return false;

        overlayPoint = new Point((int)x, (int)y);
        return true;
    }

    internal static Color DecodeColorRef(uint colorRef)
    {
        if (colorRef == InvalidColorRef) throw new ArgumentOutOfRangeException("colorRef");
        return Color.FromArgb((int)(colorRef & 0xFF), (int)((colorRef >> 8) & 0xFF),
            (int)((colorRef >> 16) & 0xFF));
    }

    internal static bool TrySampleSnapshot(Bitmap snapshot, Rectangle desktop, Point screenPoint, out Color color)
    {
        color = Color.Empty;
        Point local;
        if (snapshot == null || snapshot.Size != desktop.Size || !TryMapScreenPoint(desktop, screenPoint, out local)) return false;
        color = snapshot.GetPixel(local.X, local.Y);
        return true;
    }

    internal static Rectangle GetPreviewBounds(Rectangle desktop, Rectangle workArea, Point screenPoint)
    {
        Rectangle available = Rectangle.Intersect(desktop, workArea);
        int width = Math.Min(190, available.Width), height = Math.Min(218, available.Height);
        int x = screenPoint.X + 24, y = screenPoint.Y + 24;
        if (x + width > available.Right) x = screenPoint.X - width - 24;
        if (y + height > available.Bottom) y = screenPoint.Y - height - 24;
        x = Math.Max(available.Left, Math.Min(x, available.Right - width));
        y = Math.Max(available.Top, Math.Min(y, available.Bottom - height));
        return new Rectangle(x - desktop.Left, y - desktop.Top, width, height);
    }

    private static IntPtr TryEnterPerMonitorDpiContext(out bool changed)
    {
        changed = false;
        try
        {
            IntPtr previous = SetThreadDpiAwarenessContext(PerMonitorAwareV2);
            if (previous != IntPtr.Zero) changed = true;
            return previous;
        }
        catch (EntryPointNotFoundException)
        {
            // Older Windows versions use their normal process DPI behavior.
            return IntPtr.Zero;
        }
    }

    private static bool TryGetPhysicalCursorPosition(out Point point)
    {
        NativePoint native;
        try
        {
            if (GetPhysicalCursorPos(out native))
            {
                point = new Point(native.X, native.Y);
                return true;
            }
        }
        catch (EntryPointNotFoundException)
        {
            // GetCursorPos fallback supports older Windows versions.
        }

        if (GetCursorPos(out native))
        {
            point = new Point(native.X, native.Y);
            return true;
        }
        point = Point.Empty;
        return false;
    }

    internal sealed class PickerOverlay : Form
    {
        private readonly Rectangle desktop;
        private readonly Bitmap snapshot;
        private readonly Font valueFont = new Font("Segoe UI", 11F, FontStyle.Bold);
        private readonly Font hintFont = new Font("Segoe UI", 9F);
        private Point samplePoint;
        private Rectangle previewBounds;
        internal Color? SelectedColor { get; private set; }

        internal PickerOverlay(Rectangle virtualDesktop, Bitmap snapshot)
        {
            this.desktop = virtualDesktop;
            this.snapshot = snapshot;
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Bounds = virtualDesktop;
            ShowInTaskbar = false;
            TopMost = true;
            KeyPreview = true;
            DoubleBuffered = true;
            Cursor = Cursors.Cross;
            Text = "屏幕取色";
            AccessibleName = "屏幕取色：单击或回车选取，Esc 或右键取消";
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Activate();
            UpdateSamplePosition();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.DrawImageUnscaled(snapshot, Point.Empty);
            Color color;
            if (previewBounds.IsEmpty || !TrySampleSnapshot(snapshot, desktop, samplePoint, out color)) return;
            Rectangle panel = previewBounds;
            using (var background = new SolidBrush(Color.FromArgb(22, 26, 31)))
            using (var border = new Pen(Color.FromArgb(125, 135, 147)))
            {
                e.Graphics.FillRectangle(background, panel);
                e.Graphics.DrawRectangle(border, panel.X, panel.Y, panel.Width - 1, panel.Height - 1);
            }
            // 11 by 11 physical pixels. At display edges the source rectangle
            // is clipped, not shifted, so the outlined center remains exact.
            const int cell = 14, radius = 5;
            Rectangle zoom = new Rectangle(panel.X + 18, panel.Y + 12, 154, 154);
            Point local = new Point(samplePoint.X - desktop.X, samplePoint.Y - desktop.Y);
            Rectangle source = new Rectangle(local.X - radius, local.Y - radius, 11, 11);
            Rectangle clipped = Rectangle.Intersect(source, new Rectangle(Point.Empty, snapshot.Size));
            Rectangle target = new Rectangle(zoom.X + (clipped.X - source.X) * cell,
                zoom.Y + (clipped.Y - source.Y) * cell, clipped.Width * cell, clipped.Height * cell);
            GraphicsState state = e.Graphics.Save();
            e.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
            e.Graphics.DrawImage(snapshot, target, clipped, GraphicsUnit.Pixel);
            e.Graphics.Restore(state);
            Rectangle center = new Rectangle(zoom.X + radius * cell, zoom.Y + radius * cell, cell, cell);
            e.Graphics.DrawRectangle(Pens.Black, center);
            center.Inflate(1, 1);
            e.Graphics.DrawRectangle(Pens.White, center);
            using (var chip = new SolidBrush(color))
                e.Graphics.FillRectangle(chip, panel.X + 18, panel.Y + 177, 20, 20);
            TextRenderer.DrawText(e.Graphics, ColorTranslator.ToHtml(Color.FromArgb(color.R, color.G, color.B)), valueFont,
                new Point(panel.X + 45, panel.Y + 174), Color.FromArgb(237, 240, 244));
            TextRenderer.DrawText(e.Graphics, "单击取色 · Esc 取消", hintFont,
                new Point(panel.X + 15, panel.Y + 199), Color.FromArgb(157, 166, 177));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            UpdateSamplePosition();
        }

        private void UpdateSamplePosition()
        {
            Point position;
            if (!TryGetPhysicalCursorPosition(out position)) return;
            Color unused;
            if (!TrySampleSnapshot(snapshot, desktop, position, out unused)) return;
            Rectangle previous = previewBounds;
            samplePoint = position;
            previewBounds = GetPreviewBounds(desktop, Screen.FromPoint(position).WorkingArea, position);
            Invalidate(previous);
            Invalidate(previewBounds);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right)
            {
                DialogResult = DialogResult.Cancel;
                Close();
                return;
            }
            if (e.Button == MouseButtons.Left) SelectCurrentPixel();
        }

        private void SelectCurrentPixel()
        {
            Point point;
            Color color;
            if (TryGetPhysicalCursorPosition(out point) && TrySampleSnapshot(snapshot, desktop, point, out color))
            {
                SelectedColor = color;
                DialogResult = DialogResult.OK;
            }
            else DialogResult = DialogResult.Cancel;
            Close();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                DialogResult = DialogResult.Cancel;
                Close();
            }
            else if (e.KeyCode == Keys.Enter)
            {
                e.Handled = true;
                SelectCurrentPixel();
            }
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (Visible && !SelectedColor.HasValue)
            {
                DialogResult = DialogResult.Cancel;
                Close();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { valueFont.Dispose(); hintFont.Dispose(); }
            base.Dispose(disposing);
        }
    }
}

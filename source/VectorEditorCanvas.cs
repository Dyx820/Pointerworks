using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;

internal sealed class VectorEditorCanvas : Control
{
    private static readonly Color CanvasBackground = Color.FromArgb(15, 17, 20);
    private static readonly Color ArtboardBackground = Color.FromArgb(19, 22, 26);
    private static readonly Color MinorGrid = Color.FromArgb(33, 255, 255, 255);
    private static readonly Color MajorGrid = Color.FromArgb(47, 255, 255, 255);
    private static readonly Color AnchorColor = Color.FromArgb(232, 236, 241);
    private static readonly Color SelectionColor = Color.FromArgb(189, 198, 209);

    private readonly VectorCursorDocument document;
    private CursorRoleDefinition role;
    private CursorGeometrySettings geometry;
    private string selectedNodeId;
    private string draggingNodeId;
    private bool dragChanged;
    private RectangleF artboard;
    private float unit;
    private Color fill = Color.FromArgb(0, 0, 0);
    private Color edge = Color.White;

    public event EventHandler SelectionChanged;
    public event EventHandler DocumentChanged;

    public VectorEditorCanvas(VectorCursorDocument document)
    {
        if (document == null) throw new ArgumentNullException("document");
        this.document = document;
        BackColor = CanvasBackground;
        ForeColor = Color.FromArgb(237, 240, 244);
        DoubleBuffered = true;
        ResizeRedraw = true;
        TabStop = true;
        Cursor = Cursors.Default;
        AccessibleName = "矢量指针画布";
        AccessibleDescription = "PageUp/PageDown选择节点，方向键微调，Shift加大步长，Tab切换控件";
        AccessibleRole = AccessibleRole.Pane;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    public CursorRoleDefinition Role
    {
        get { return role; }
        set
        {
            if (Object.ReferenceEquals(role, value)) return;
            CancelDrag();
            role = value;
            selectedNodeId = null;
            Invalidate();
            RaiseSelectionChanged();
        }
    }

    public CursorGeometrySettings Geometry
    {
        get { return geometry; }
        set { geometry = value == null ? CursorGeometrySettings.ForRole(role == null ? null : role.Name) : value.Clone(); Invalidate(); }
    }

    public Color FillColor { get { return fill; } set { fill = value; Invalidate(); } }
    public Color EdgeColor { get { return edge; } set { edge = value; Invalidate(); } }
    public VectorCursorNode SelectedNode { get { return FindNode(selectedNodeId); } }
    public string SelectedNodeId { get { return selectedNodeId; } }
    public bool IsDraggingNode { get { return draggingNodeId != null; } }

    public void RefreshDocument()
    {
        if (selectedNodeId != null && FindNode(selectedNodeId) == null) selectedNodeId = null;
        Invalidate();
        RaiseSelectionChanged();
    }

    public void SelectNode(string id)
    {
        if (selectedNodeId == id) return;
        selectedNodeId = id;
        Invalidate();
        RaiseSelectionChanged();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.Clear(CanvasBackground);
        CalculateArtboard();
        DrawRulersAndGrid(g);
        DrawCursor(g);
        DrawNodes(g);
        DrawHotspot(g);
        if (Focused)
        {
            using (var pen = new Pen(SelectionColor, 1F))
                g.DrawRectangle(pen, 2F, 2F, Math.Max(0F, ClientSize.Width - 5F), Math.Max(0F, ClientSize.Height - 5F));
        }
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || role == null) return;
        Focus();
        VectorCursorNode nearest = FindNearestNode(e.Location, 12F);
        if (nearest == null) { SelectNode(null); return; }
        SelectNode(nearest.Id);
        if (nearest.Locked) return;
        draggingNodeId = nearest.Id;
        dragChanged = false;
        document.BeginEdit();
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (draggingNodeId == null || !Capture || role == null) return;
        VectorCursorNode node = FindNode(draggingNodeId);
        if (node == null || node.Locked) return;
        PointF point = ScreenToDocument(e.Location, node);
        if (Math.Abs(point.X - node.X) < 0.001 && Math.Abs(point.Y - node.Y) < 0.001) return;
        document.SetNode(role.Name, node.Id, point.X, point.Y);
        dragChanged = true;
        Invalidate();
        RaiseDocumentChanged();
        RaiseSelectionChanged();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || draggingNodeId == null) return;
        CommitDrag();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && draggingNodeId != null) CancelDrag();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape && draggingNodeId != null)
        {
            CancelDrag();
            e.Handled = true;
            return;
        }
        if (role == null || draggingNodeId != null || e.Control || e.Alt) return;
        IList<VectorCursorNode> nodes = VisibleNodes();
        if (e.KeyCode == Keys.PageDown || e.KeyCode == Keys.PageUp)
        {
            if (nodes.Count == 0) return;
            int index = selectedNodeId == null ? (e.KeyCode == Keys.PageDown ? -1 : 0) :
                nodes.ToList().FindIndex(node => node.Id == selectedNodeId);
            if (index < 0) index = e.KeyCode == Keys.PageDown ? -1 : 0;
            index = e.KeyCode == Keys.PageDown ? (index + 1) % nodes.Count : (index - 1 + nodes.Count) % nodes.Count;
            SelectNode(nodes[index].Id);
            e.Handled = true;
            e.SuppressKeyPress = true;
            return;
        }
        if (e.KeyCode != Keys.Left && e.KeyCode != Keys.Right && e.KeyCode != Keys.Up && e.KeyCode != Keys.Down) return;
        VectorCursorNode selected = nodes.FirstOrDefault(node => node.Id == selectedNodeId);
        if (selected == null || selected.Locked) return;
        double step = e.Shift ? 1.0 : 0.1;
        double x = selected.X, y = selected.Y;
        if (e.KeyCode == Keys.Left) x -= step;
        else if (e.KeyCode == Keys.Right) x += step;
        else if (e.KeyCode == Keys.Up) y -= step;
        else y += step;
        x = Math.Max(-64.0, Math.Min(64.0, x));
        y = Math.Max(-64.0, Math.Min(64.0, y));
        if (Math.Abs(x - selected.X) < 0.000001 && Math.Abs(y - selected.Y) < 0.000001) return;
        document.SetNode(role.Name, selected.Id, x, y);
        Invalidate();
        RaiseDocumentChanged();
        RaiseSelectionChanged();
        e.Handled = true;
        e.SuppressKeyPress = true;
    }

    protected override bool IsInputKey(Keys keyData)
    {
        Keys key = keyData & Keys.KeyCode;
        if ((keyData & (Keys.Control | Keys.Alt)) == Keys.None &&
            (key == Keys.PageUp || key == Keys.PageDown || key == Keys.Left || key == Keys.Right || key == Keys.Up || key == Keys.Down))
            return true;
        return base.IsInputKey(keyData);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) CancelDrag();
        base.Dispose(disposing);
    }

    private void CalculateArtboard()
    {
        const float leftGutter = 46F, topGutter = 28F, outerPadding = 18F;
        float availableWidth = Math.Max(96F, ClientSize.Width - leftGutter - outerPadding * 2);
        float availableHeight = Math.Max(96F, ClientSize.Height - topGutter - outerPadding * 2);
        unit = Math.Max(2F, Math.Min(availableWidth / 32F, availableHeight / 32F));
        float size = unit * 32F;
        float x = leftGutter + outerPadding + (availableWidth - size) / 2F;
        float y = topGutter + outerPadding + (availableHeight - size) / 2F;
        artboard = new RectangleF(x, y, size, size);
    }

    private void DrawRulersAndGrid(Graphics g)
    {
        using (var board = new SolidBrush(ArtboardBackground)) g.FillRectangle(board, artboard);
        using (var border = new Pen(Color.FromArgb(74, 82, 91))) g.DrawRectangle(border, artboard.X, artboard.Y, artboard.Width, artboard.Height);
        for (int index = 0; index <= 32; index++)
        {
            bool major = index % 4 == 0;
            using (var pen = new Pen(major ? MajorGrid : MinorGrid))
            {
                float x = artboard.Left + index * unit;
                float y = artboard.Top + index * unit;
                g.DrawLine(pen, x, artboard.Top, x, artboard.Bottom);
                g.DrawLine(pen, artboard.Left, y, artboard.Right, y);
            }
            if (!major || index == 32) continue;
            string label = index.ToString();
            using (var brush = new SolidBrush(Color.FromArgb(157, 166, 177)))
            using (var font = new Font("Segoe UI", 8F))
            using (var format = new StringFormat { Alignment = StringAlignment.Center })
            {
                g.DrawString(label, font, brush, artboard.Left + index * unit, artboard.Top - 20F, format);
                g.DrawString(label, font, brush, artboard.Left - 24F, artboard.Top + index * unit - 7F, format);
            }
        }
    }

    private void DrawCursor(Graphics g)
    {
        if (role == null) return;
        document.Renderer.DrawPreview(g, role.Name, fill, edge, artboard, geometry);
    }

    private void CommitDrag()
    {
        if (draggingNodeId == null) return;
        bool changed = dragChanged;
        draggingNodeId = null;
        dragChanged = false;
        Capture = false;
        document.CommitEdit();
        if (changed) RaiseDocumentChanged();
    }

    private void CancelDrag()
    {
        if (draggingNodeId == null) return;
        draggingNodeId = null;
        dragChanged = false;
        Capture = false;
        document.CancelEdit();
        Invalidate();
        RaiseDocumentChanged();
        RaiseSelectionChanged();
    }

    private void DrawNodes(Graphics g)
    {
        if (role == null) return;
        IList<VectorCursorNode> nodes = VisibleNodes();
        for (int i = 0; i < nodes.Count; i++)
        {
            VectorCursorNode node = nodes[i];
            PointF point = DocumentToScreen(node);
            bool selected = node.Id == selectedNodeId;
            float markerSize = selected ? 11F : node.IsControlHandle ? 6F : 8F;
            RectangleF marker = new RectangleF(point.X - markerSize / 2F, point.Y - markerSize / 2F, markerSize, markerSize);
            using (var fillBrush = new SolidBrush(node.Locked ? Color.FromArgb(115, AnchorColor) : selected ? SelectionColor : AnchorColor))
            using (var outline = new Pen(selected ? Color.White : Color.FromArgb(14, 16, 19), selected ? 1.4F : 1F))
            {
                if (node.IsControlHandle && !selected)
                {
                    using (var background = new SolidBrush(CanvasBackground)) g.FillEllipse(background, marker);
                    g.DrawEllipse(outline, marker);
                }
                else
                {
                    g.FillRectangle(fillBrush, marker);
                    g.DrawRectangle(outline, marker.X, marker.Y, marker.Width, marker.Height);
                }
            }
        }
    }

    private void DrawHotspot(Graphics g)
    {
        if (role == null) return;
        CursorGeometrySettings current = geometry ?? CursorGeometrySettings.ForRole(role.Name);
        double[] nativeHotspot = document.GetHotspot(role.Name);
        float x = (float)(current.HotspotOverride ? current.HotspotX : nativeHotspot[0]);
        float y = (float)(current.HotspotOverride ? current.HotspotY : nativeHotspot[1]);
        // CUR hotspots are coordinates in the output canvas; changing shape
        // scale or rotation does not transform the pixel Windows clicks at.
        PointF p = new PointF(artboard.Left + x * unit, artboard.Top + y * unit);
        using (var pen = new Pen(SelectionColor, 1.4F))
        {
            g.DrawEllipse(pen, p.X - 7F, p.Y - 7F, 14F, 14F);
            g.DrawLine(pen, p.X - 11F, p.Y, p.X + 11F, p.Y);
            g.DrawLine(pen, p.X, p.Y - 11F, p.X, p.Y + 11F);
        }
    }

    private IList<VectorCursorNode> VisibleNodes()
    {
        IList<VectorCursorLayer> layers = document.GetLayers(role.Name);
        var hidden = layers.Where(layer => !layer.Visible).Select(layer => layer.Id).ToArray();
        return document.GetNodes(role.Name).Where(node => !hidden.Any(layerId => IsAncestorLayer(layerId, node.LayerId))).ToList();
    }

    private static bool IsAncestorLayer(string ancestorId, string childId)
    {
        return String.Equals(ancestorId, childId, StringComparison.Ordinal)
            || childId.StartsWith(ancestorId + "/component-", StringComparison.Ordinal);
    }

    private VectorCursorNode FindNearestNode(Point point, float radius)
    {
        VectorCursorNode nearest = null;
        double nearestDistance = radius * radius;
        foreach (VectorCursorNode node in VisibleNodes())
        {
            PointF screen = DocumentToScreen(node);
            double dx = point.X - screen.X, dy = point.Y - screen.Y;
            double distance = dx * dx + dy * dy;
            if (distance <= nearestDistance) { nearest = node; nearestDistance = distance; }
        }
        return nearest;
    }

    private VectorCursorNode FindNode(string id)
    {
        if (String.IsNullOrEmpty(id) || role == null) return null;
        return VisibleNodes().FirstOrDefault(node => node.Id == id);
    }

    private PointF DocumentToScreen(VectorCursorNode node)
    {
        CursorGeometrySettings current = geometry ?? CursorGeometrySettings.ForRole(role.Name);
        double[] origin = document.GetScaleOrigin(role.Name);
        double angle = document.GetRoleRotation(role.Name) + node.ComponentRotation + current.RotationDegrees;
        return DocumentToScreen(node.X, node.Y, origin[0], origin[1], angle, current.Scale);
    }

    private PointF DocumentToScreen(double x, double y, double originX, double originY, double angle, double scale)
    {
        x = originX + (x - originX) * scale;
        y = originY + (y - originY) * scale;
        if (Math.Abs(angle) > 0.000001)
        {
            double radians = angle * Math.PI / 180.0, dx = x - originX, dy = y - originY;
            x = originX + dx * Math.Cos(radians) - dy * Math.Sin(radians);
            y = originY + dx * Math.Sin(radians) + dy * Math.Cos(radians);
        }
        return new PointF(artboard.Left + (float)x * unit, artboard.Top + (float)y * unit);
    }

    private PointF ScreenToDocument(Point screen, VectorCursorNode node)
    {
        CursorGeometrySettings current = geometry ?? CursorGeometrySettings.ForRole(role.Name);
        double x = (screen.X - artboard.Left) / unit, y = (screen.Y - artboard.Top) / unit;
        double[] origin = document.GetScaleOrigin(role.Name);
        double originX = origin[0], originY = origin[1];
        double angle = -(document.GetRoleRotation(role.Name) + node.ComponentRotation + current.RotationDegrees);
        if (Math.Abs(angle) > 0.000001)
        {
            double radians = angle * Math.PI / 180.0, dx = x - originX, dy = y - originY;
            x = originX + dx * Math.Cos(radians) - dy * Math.Sin(radians);
            y = originY + dx * Math.Sin(radians) + dy * Math.Cos(radians);
        }
        x = originX + (x - originX) / Math.Max(0.01, current.Scale);
        y = originY + (y - originY) / Math.Max(0.01, current.Scale);
        return new PointF((float)Math.Round(x * 4.0) / 4.0F, (float)Math.Round(y * 4.0) / 4.0F);
    }

    private void RaiseSelectionChanged()
    {
        if (SelectionChanged != null) SelectionChanged(this, EventArgs.Empty);
    }

    private void RaiseDocumentChanged()
    {
        if (DocumentChanged != null) DocumentChanged(this, EventArgs.Empty);
    }
}

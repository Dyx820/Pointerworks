using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class SettingsForm : Form
{
    internal static Point? InitialLocationOverride { get; set; }
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int valueSize);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr instance, string name, uint type, int width, int height, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyCursor(IntPtr cursor);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconFromResourceEx(byte[] bits, uint size, bool icon, uint version, int width, int height, uint flags);

    private static readonly Dictionary<Cursor, IntPtr> ownedLocalCursors = new Dictionary<Cursor, IntPtr>();

    private static readonly Color AppBackground = Color.FromArgb(12, 14, 17);
    private static readonly Color HeaderSurface = Color.FromArgb(16, 19, 23);
    private static readonly Color PanelSurface = Color.FromArgb(22, 26, 31);
    private static readonly Color RaisedSurface = Color.FromArgb(29, 34, 40);
    private static readonly Color ControlSurface = Color.FromArgb(25, 29, 35);
    private static readonly Color Hairline = Color.FromArgb(48, 55, 64);
    private static readonly Color PrimaryText = Color.FromArgb(237, 240, 244);
    private static readonly Color SecondaryText = Color.FromArgb(157, 166, 177);
    private static readonly Color MutedText = Color.FromArgb(125, 135, 147);
    private static readonly Color SelectedOutline = Color.FromArgb(189, 198, 209);

    private sealed class Preset
    {
        public readonly string Name;
        public readonly Color Fill, Edge;
        public Preset(string name, string fill, string edge)
        {
            Name = name;
            Fill = ColorTranslator.FromHtml(fill);
            Edge = ColorTranslator.FromHtml(edge);
        }
    }

    private sealed class RoleEntry
    {
        public readonly CursorRoleDefinition Role;
        public readonly Button Button;
        public readonly RoleGroup Group;
        public RoleEntry(CursorRoleDefinition role, Button button) { Role = role; Button = button; Group = GroupForRole(role.Name); }
    }

    private enum RoleGroup { Selection, Precision, Resize, System }
    private enum LocalMotion { Idle, Pressing, Holding, Dragging, Releasing }

    private static readonly RoleGroup[] RoleGroups = { RoleGroup.Selection, RoleGroup.Precision, RoleGroup.Resize, RoleGroup.System };
    private static readonly string[] RoleGroupLabels = { "选择", "文字与定位", "尺寸调整", "系统状态" };

    private static readonly Preset[] Presets = {
        new Preset("Codex 黑白", "#000000", "#FFFFFF"),
        new Preset("少女粉", "#FFE8F1", "#CD4370"),
        new Preset("雾紫", "#EDE7F7", "#72589B"),
        new Preset("薄荷", "#E2F4EC", "#3B8567"),
        new Preset("海盐蓝", "#E6F1FA", "#3D6E99"),
        new Preset("暖杏", "#FFF0DF", "#A35D37")
    };
    private static readonly CursorRoleDefinition[] PointerRoles = CursorRoleCatalog.All;

    private readonly Action<CursorPreferences> applyProfile;
    private readonly CursorPreferences staged;
    private CursorPreferences applied;
    private string appliedVectorFingerprint;
    private readonly List<RoleEntry> roleEntries = new List<RoleEntry>();
    private readonly List<Label> roleGroupHeaders = new List<Label>();
    private readonly List<Button> presetButtons = new List<Button>();
    private CursorRoleDefinition presetImageRole;
    private VectorCursorRenderer presetImageRenderer;
    private CursorGeometrySettings presetImageGeometry;
    private readonly ToolTip tips = new ToolTip();
    private readonly PreviewStage previewStage;
    private readonly VectorCursorDocument vectorDocument;
    private readonly VectorEditorCanvas editorCanvas;
    private readonly CheckedListBox layerList;
    private readonly Button layerLockButton, editorModeButton, previewModeButton, undoButton, redoButton;
    private Button removePrimitiveButton;
    private readonly Panel editorSurface, previewSurface;
    private Panel previewInspector, editorInspector;
    private readonly Label nodeTitle;
    private readonly Label stateLabel, statusLabel, roleTitle, roleDescription, contrastLabel;
    private Label roleCountLabel;
    private FlowLayoutPanel roleGallery;
    private Panel motionTrack;
    private readonly Label fillValue, edgeValue;
    private Image brandMarkImage;
    private Icon ownedWindowIcon;
    private readonly Panel fillChip, edgeChip;
    private readonly CheckBox startupCheck;
    private readonly Button applyButton, restoreButton, playButton;
    private readonly NumericUpDown scaleInput, rotationInput, strokeInput, hotspotXInput, hotspotYInput, nodeXInput, nodeYInput;
    private readonly System.Windows.Forms.Timer motionTimer, frameBuildDebounce;
    private readonly Stopwatch motionClock = new Stopwatch();
    private CursorRoleDefinition selectedRole = PointerRoles[0];
    private Color fillColor, edgeColor;
    private Bitmap specimen, nativeSpecimen;
    private Cursor normalCursor;
    private byte[] normalCursorData;
    private Cursor[] pressCursors;
    private bool changing, hoveringStage, mouseDownOnStage, playingButtonPreview;
    private bool previewModeActive;
    private Size preferredMinimumSize;
    private bool workingAreaReady;
    private bool desktopFeedbackStopped;
    private int captionColorResult = int.MinValue, captionTextColorResult = int.MinValue;
    private bool changingNode;
    private bool changingParameters;
    private bool layerParameterPageActive;
    private Button geometryInspectorButton, parameterInspectorButton;
    private TableLayoutPanel layerParameterPanel;
    private Control[] geometryInspectorControls;
    private readonly Dictionary<string, NumericUpDown> parameterInputs = new Dictionary<string, NumericUpDown>();
    private int requestedFrames, frameIndex, releaseFrame, dragStartFrame, dragTargetFrame;
    private Point mouseDownPoint;
    private LocalMotion localMotion;
    private bool disposed;

    public bool IsApplying { get; private set; }

    private readonly Action<bool> updateStartup;
    private bool changingStartup;

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyNativeTitleBarColors();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        preferredMinimumSize = MinimumSize;
        workingAreaReady = true;
        if (InitialLocationOverride.HasValue) return;
        FitToWorkingArea(Screen.FromHandle(Handle).WorkingArea);
        if (StartPosition == FormStartPosition.CenterScreen) CenterToScreen();
    }

    internal void FitToWorkingArea(Rectangle workingArea)
    {
        if (preferredMinimumSize.IsEmpty) preferredMinimumSize = MinimumSize;
        MinimumSize = new Size(Math.Min(preferredMinimumSize.Width, workingArea.Width),
            Math.Min(preferredMinimumSize.Height, workingArea.Height));
        if (WindowState == FormWindowState.Normal)
            Size = new Size(Math.Min(Width, workingArea.Width), Math.Min(Height, workingArea.Height));
    }

    protected override void WndProc(ref Message message)
    {
        int previousDpi = DeviceDpi;
        base.WndProc(ref message);
        // Fit after WinForms has applied WM_DPICHANGED's suggested bounds.
        bool dpiChanged = message.Msg == 0x02E0;
        bool workingAreaChanged = message.Msg == 0x007E
            || (message.Msg == 0x001A && message.WParam.ToInt64() == 0x002F);
        if (!workingAreaReady || (!dpiChanged && !workingAreaChanged)) return;
        if (dpiChanged && previousDpi != DeviceDpi)
            preferredMinimumSize = new Size(
                (int)Math.Round(preferredMinimumSize.Width * (double)DeviceDpi / previousDpi),
                (int)Math.Round(preferredMinimumSize.Height * (double)DeviceDpi / previousDpi));
        if (InitialLocationOverride.HasValue) return;
        Rectangle area = Screen.FromHandle(Handle).WorkingArea;
        FitToWorkingArea(area);
        if (WindowState == FormWindowState.Normal)
            Location = new Point(Math.Max(area.Left, Math.Min(Left, area.Right - Width)),
                Math.Max(area.Top, Math.Min(Top, area.Bottom - Height)));
    }

    private void ApplyNativeTitleBarColors()
    {
        // DwmSetWindowAttribute is intentionally best-effort: these attributes are
        // unavailable on older Windows versions, where the native title bar remains.
        int captionColor = ColorTranslator.ToWin32(HeaderSurface);
        int textColor = ColorTranslator.ToWin32(PrimaryText);
        captionColorResult = DwmSetWindowAttribute(Handle, DwmwaCaptionColor, ref captionColor, sizeof(int));
        captionTextColorResult = DwmSetWindowAttribute(Handle, DwmwaTextColor, ref textColor, sizeof(int));
    }

    public SettingsForm(CursorPreferences current, Action<CursorPreferences> applyProfile, Action<bool> updateStartup = null)
    {
        SuspendLayout();
        this.applyProfile = applyProfile;
        this.updateStartup = updateStartup ?? CursorPreferences.SetStartup;
        staged = current == null ? new CursorPreferences() : current.Clone();
        fillColor = staged.Fill;
        edgeColor = staged.Edge;

        Text = "Pointerworks · 系统指针工作台";
        ownedWindowIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        Icon = ownedWindowIcon;
        StartPosition = FormStartPosition.CenterScreen;
        if (InitialLocationOverride.HasValue)
        {
            StartPosition = FormStartPosition.Manual;
            Location = InitialLocationOverride.Value;
            ShowInTaskbar = false;
        }
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1440, 900);
        MinimumSize = SizeFromClientSize(new Size(1240, 800));
        BackColor = AppBackground;
        ForeColor = PrimaryText;
        Font = new Font("Segoe UI", 9.5F);
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        ShowInTaskbar = !InitialLocationOverride.HasValue;

        scaleInput = FindNumeric("形状大小", .5m, 2m, .05m, 1m, 2);
        rotationInput = FindNumeric("固定角度", -180m, 180m, 1m, 0m, 0);
        strokeInput = FindNumeric("轮廓线宽", .5m, 3m, .1m, 1m, 1);
        hotspotXInput = FindNumeric("热点 X", 0m, 31.99m, .25m, 4m, 2);
        hotspotYInput = FindNumeric("热点 Y", 0m, 31.99m, .25m, 3m, 2);
        nodeXInput = FindNumeric("节点 X", -64m, 64m, .25m, 0m, 2);
        nodeYInput = FindNumeric("节点 Y", -64m, 64m, .25m, 0m, 2);
        fillValue = FindLabel("填充值");
        edgeValue = FindLabel("边缘值");
        fillChip = FindPanel("填充色样");
        edgeChip = FindPanel("边缘色样");
        contrastLabel = FindLabel("对比度");
        startupCheck = FindCheckBox("登录时运行");
        applyButton = FindButton("应用到 Windows");
        restoreButton = FindButton("恢复原鼠标");
        playButton = FindButton("播放点击预览");
        stateLabel = FindLabel("系统状态");
        statusLabel = FindLabel("操作状态");
        roleTitle = FindLabel("指针名称");
        roleDescription = FindLabel("指针说明");
        previewStage = FindPreviewStage();
        string source = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "source");
        vectorDocument = VectorCursorDocument.OpenDraft(Path.Combine(source, "cursor-vectors.json"),
            Path.Combine(source, "cursor-render-styles.json"), VectorCursorDocument.DefaultUserPath);
        applied = staged.Clone();
        appliedVectorFingerprint = String.IsNullOrEmpty(staged.VectorFingerprint)
            ? vectorDocument.SourceFingerprint : staged.VectorFingerprint;
        editorCanvas = new VectorEditorCanvas(vectorDocument);
        layerList = new CheckedListBox { Name = "vectorLayers", CheckOnClick = true, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle, BackColor = PanelSurface, ForeColor = PrimaryText, Font = new Font("Segoe UI", 9F), HorizontalScrollbar = true, AccessibleName = "当前系统指针图层" };
        layerLockButton = FindButton("锁定所选图层");
        editorModeButton = FindButton("矢量编辑");
        previewModeButton = FindButton("交互预览");
        undoButton = FindButton("撤销");
        redoButton = FindButton("重做");
        editorSurface = new Panel { Dock = DockStyle.Fill, BackColor = AppBackground };
        previewSurface = new Panel { Dock = DockStyle.Fill, BackColor = AppBackground, Visible = false };
        nodeTitle = FindLabel("未选择节点");
        BuildInterfaceControls();

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, BackColor = AppBackground, Margin = Padding.Empty, Padding = Padding.Empty };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 96));
        root.Controls.Add(BuildHeader(), 0, 0);

        var workspace = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = AppBackground, Padding = new Padding(16, 10, 16, 10) };
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 216));
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 318));
        workspace.SizeChanged += delegate
        {
            float dpiScale = DeviceDpi / 96F;
            bool compact = ClientSize.Width < 1240 * dpiScale;
            float railWidth = (compact ? 184 : 216) * dpiScale;
            float inspectorWidth = (compact ? 306 : 318) * dpiScale;
            if (workspace.ColumnStyles[0].Width != railWidth) workspace.ColumnStyles[0].Width = railWidth;
            if (workspace.ColumnStyles[2].Width != inspectorWidth) workspace.ColumnStyles[2].Width = inspectorWidth;
        };
        workspace.Controls.Add(BuildRolePanel(), 0, 0);
        workspace.Controls.Add(BuildCenterPanel(), 1, 0);
        workspace.Controls.Add(BuildInspector(), 2, 0);
        root.Controls.Add(workspace, 0, 1);
        root.Controls.Add(BuildFooter(), 0, 2);
        Controls.Add(root);

        motionTimer = new System.Windows.Forms.Timer { Interval = 16 };
        motionTimer.Tick += AnimateLocalPreview;
        frameBuildDebounce = new System.Windows.Forms.Timer { Interval = 140 };
        frameBuildDebounce.Tick += delegate { frameBuildDebounce.Stop(); BuildLocalPreviewFrames(); };

        WireInteractions();
        SelectRole(PointerRoles[0]);
        UpdatePreview();
        SetWorkspaceMode(true);
        Shown += delegate
        {
            ScheduleLocalPreviewFrames();
            if (previewSurface.Visible) previewStage.Focus();
        };
        FormClosing += PreventCloseWhileApplying;
        AutoScaleDimensions = new SizeF(96F, 96F);
        ResumeLayout(false);
    }

    private Control BuildHeader()
    {
        var header = new Panel { Dock = DockStyle.Fill, BackColor = HeaderSurface, Padding = new Padding(20, 6, 20, 6) };
        header.Paint += delegate(object sender, PaintEventArgs args)
        {
            using (var pen = new Pen(Hairline)) args.Graphics.DrawLine(pen, 0, header.Height - 1, header.Width, header.Height - 1);
        };
        var brandMark = new PictureBox { Location = new Point(18, 12), Size = new Size(40, 40), SizeMode = PictureBoxSizeMode.Zoom, BackColor = HeaderSurface };
        using (Stream iconStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Pointerworks-mark.png"))
        {
            if (iconStream != null)
                using (Bitmap icon = new Bitmap(iconStream)) brandMarkImage = new Bitmap(icon);
        }
        if (brandMarkImage == null)
            using (Icon icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath))
                if (icon != null) brandMarkImage = icon.ToBitmap();
        brandMark.Image = brandMarkImage;
        var title = MakeLabel("Pointerworks", 18F, FontStyle.Bold, PrimaryText);
        title.Location = new Point(70, 6);
        var subtitle = MakeLabel("系统指针工作台", 9F, FontStyle.Regular, SecondaryText);
        subtitle.Location = new Point(72, 36);
        startupCheck.Text = "登录时启动";
        startupCheck.AutoSize = true;
        startupCheck.ForeColor = SecondaryText;
        startupCheck.BackColor = HeaderSurface;
        startupCheck.UseVisualStyleBackColor = false;
        startupCheck.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        header.SizeChanged += delegate
        {
            float dpiScale = DeviceDpi / 96F;
            startupCheck.Location = new Point(Math.Max((int)Math.Round(300 * dpiScale), header.Width - startupCheck.Width - (int)Math.Round(24 * dpiScale)), (int)Math.Round(23 * dpiScale));
        };
        header.Controls.Add(brandMark);
        header.Controls.Add(title);
        header.Controls.Add(subtitle);
        header.Controls.Add(startupCheck);
        return header;
    }

    private Control BuildRolePanel()
    {
        var panel = new Panel { Dock = DockStyle.Fill, BackColor = AppBackground, Margin = Padding.Empty, Padding = new Padding(0, 4, 12, 0) };
        panel.Paint += delegate(object sender, PaintEventArgs args)
        {
            using (var pen = new Pen(Hairline)) args.Graphics.DrawLine(pen, panel.Width - 1, 0, panel.Width - 1, panel.Height);
        };
        roleCountLabel = MakeLabel("系统指针", 10F, FontStyle.Bold, PrimaryText);
        roleCountLabel.AutoSize = false;
        roleCountLabel.Dock = DockStyle.Top;
        roleCountLabel.Height = 26;
        roleCountLabel.TextAlign = ContentAlignment.MiddleLeft;
        roleGallery = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = AppBackground, Margin = Padding.Empty, Padding = new Padding(0, 4, 8, 8) };
        foreach (RoleGroup group in RoleGroups)
        {
            var section = MakeLabel(RoleGroupLabels[(int)group], 8.5F, FontStyle.Regular, SecondaryText);
            section.Name = "roleGroup_" + group;
            section.Tag = group;
            section.Height = 17;
            section.TextAlign = ContentAlignment.BottomLeft;
            section.Margin = new Padding(7, 2, 0, 2);
            section.AccessibleName = RoleGroupLabels[(int)group] + "，" + GroupRoleCount(group) + "种指针角色";
            roleGroupHeaders.Add(section);
            roleGallery.Controls.Add(section);
            for (int roleIndex = 0; roleIndex < PointerRoles.Length; roleIndex++)
            {
                CursorRoleDefinition role = PointerRoles[roleIndex];
                if (GroupForRole(role.Name) != group) continue;
                var button = new Button {
                    Size = new Size(190, 32), Margin = new Padding(0, 0, 0, 1), Tag = role,
                    Text = role.Name == "UpArrow" ? "替代" : role.Label, TextAlign = ContentAlignment.MiddleLeft, TextImageRelation = TextImageRelation.ImageBeforeText,
                    ImageAlign = ContentAlignment.MiddleLeft, Padding = new Padding(7, 1, 4, 1), FlatStyle = FlatStyle.Flat,
                    BackColor = AppBackground, ForeColor = SecondaryText, Font = new Font("Segoe UI", 9F),
                    UseVisualStyleBackColor = false, Cursor = Cursors.Hand,
                    AccessibleName = role.Name + "，" + role.Description + "，" + role.Motion, AccessibleRole = AccessibleRole.PushButton
                };
                button.FlatAppearance.BorderSize = 0;
                button.FlatAppearance.BorderColor = Hairline;
                button.FlatAppearance.MouseOverBackColor = RaisedSurface;
                tips.SetToolTip(button, role.Name + " · " + role.Description + " · " + role.Motion);
                button.Click += RoleButton_Click;
                roleEntries.Add(new RoleEntry(role, button));
                roleGallery.Controls.Add(button);
            }
        }
        roleGallery.SizeChanged += delegate
        {
            LayoutRoleGallery();
        };
        panel.Controls.Add(roleGallery);
        panel.Controls.Add(roleCountLabel);
        return panel;
    }

    private static RoleGroup GroupForRole(string roleName)
    {
        if (roleName == "Arrow" || roleName == "Help" || roleName == "UpArrow" || roleName == "No") return RoleGroup.Selection;
        if (roleName == "Crosshair" || roleName == "IBeam" || roleName == "NWPen") return RoleGroup.Precision;
        if (roleName == "SizeNS" || roleName == "SizeWE" || roleName == "SizeNWSE" || roleName == "SizeNESW" || roleName == "SizeAll") return RoleGroup.Resize;
        return RoleGroup.System;
    }

    private static int GroupRoleCount(RoleGroup group)
    {
        return PointerRoles.Count(role => GroupForRole(role.Name) == group);
    }

    private void LayoutRoleGallery()
    {
        if (roleGallery == null || roleGallery.ClientSize.Width <= 0) return;
        int width = Math.Max(140, roleGallery.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 2);
        foreach (Label header in roleGroupHeaders) header.Width = width;
        foreach (RoleEntry entry in roleEntries)
        {
            entry.Button.Width = width;
            entry.Button.Height = roleGallery.ClientSize.Height < 640 ? 28 : 32;
        }
        roleGallery.AutoScrollMinSize = new Size(0, roleGallery.Padding.Vertical
            + roleGallery.Controls.Cast<Control>().Sum(control => control.Height + control.Margin.Vertical));
    }

    private Control BuildCenterPanel()
    {
        var center = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = AppBackground, Margin = new Padding(0, 0, 8, 0), Padding = Padding.Empty };
        center.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
        center.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var titleArea = new Panel { Dock = DockStyle.Fill, BackColor = AppBackground, Padding = Padding.Empty };
        roleTitle.Font = new Font("Segoe UI", 11F, FontStyle.Bold);
        roleTitle.ForeColor = PrimaryText;
        roleTitle.Location = new Point(0, 1);
        roleDescription.ForeColor = SecondaryText;
        roleDescription.Font = new Font("Segoe UI", 9F);
        roleDescription.Location = new Point(1, 23);
        var tools = new FlowLayoutPanel { Dock = DockStyle.Right, Width = 356, FlowDirection = FlowDirection.RightToLeft, WrapContents = false, BackColor = AppBackground, Margin = Padding.Empty, Padding = Padding.Empty };
        editorModeButton.Size = new Size(92, 30);
        previewModeButton.Size = new Size(92, 30);
        undoButton.Size = new Size(70, 30);
        redoButton.Size = new Size(70, 30);
        foreach (Button button in new[] { editorModeButton, previewModeButton, undoButton, redoButton }) button.Margin = new Padding(0, 2, 6, 0);
        tools.Controls.Add(redoButton);
        tools.Controls.Add(undoButton);
        tools.Controls.Add(previewModeButton);
        tools.Controls.Add(editorModeButton);
        titleArea.Controls.Add(roleTitle);
        titleArea.Controls.Add(roleDescription);
        titleArea.Controls.Add(tools);
        roleDescription.AutoSize = false;
        roleDescription.AutoEllipsis = true;
        roleDescription.Height = 22;
        titleArea.SizeChanged += delegate { roleDescription.Width = Math.Max(100, titleArea.Width - tools.Width - 12); };
        center.Controls.Add(titleArea, 0, 0);

        editorCanvas.Dock = DockStyle.Fill;
        previewStage.Dock = DockStyle.Fill;
        editorSurface.Controls.Add(editorCanvas);
        previewSurface.Controls.Add(previewStage);
        var body = new Panel { Dock = DockStyle.Fill, BackColor = AppBackground, Padding = Padding.Empty };
        body.Controls.Add(previewSurface);
        body.Controls.Add(editorSurface);
        editorSurface.BringToFront();
        center.Controls.Add(body, 0, 1);
        return center;
    }

    private Control BuildInspector()
    {
        var panel = new Panel { Dock = DockStyle.Fill, BackColor = AppBackground, Margin = Padding.Empty, Padding = Padding.Empty };
        previewInspector = MakePanel();
        previewInspector.Dock = DockStyle.Fill;
        previewInspector.Padding = new Padding(0);
        previewInspector.AutoScroll = true;
        previewInspector.AutoScrollMargin = new Size(0, 12);
        editorInspector = MakePanel();
        editorInspector.Dock = DockStyle.Fill;
        editorInspector.Padding = new Padding(0);
        editorInspector.AutoScroll = true;
        editorInspector.AutoScrollMargin = new Size(0, 12);

        var previewTitle = MakeLabel("配色", 10F, FontStyle.Bold, PrimaryText);
        previewTitle.Location = new Point(14, 12);
        var fillRow = ColorRow("填充", fillChip, fillValue, true);
        fillRow.Location = new Point(12, 36);
        fillRow.Size = new Size(268, 34);
        var edgeRow = ColorRow("边缘", edgeChip, edgeValue, false);
        edgeRow.Location = new Point(12, 72);
        edgeRow.Size = new Size(268, 34);
        contrastLabel.Location = new Point(14, 109);
        contrastLabel.Font = new Font("Segoe UI", 9F);
        contrastLabel.ForeColor = SecondaryText;
        var presetTitle = MakeLabel("预设配色", 9.2F, FontStyle.Bold, SecondaryText);
        presetTitle.Location = new Point(14, 140);
        var presetGrid = new TableLayoutPanel { Location = new Point(12, 164), Size = new Size(268, 282), ColumnCount = 2, RowCount = 3, BackColor = PanelSurface, Margin = Padding.Empty, Padding = new Padding(4) };
        presetGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        presetGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        for (int i = 0; i < 3; i++) presetGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 33.333F));
        for (int i = 0; i < Presets.Length; i++)
        {
            Button preset = MakePresetButton(Presets[i]);
            preset.Dock = DockStyle.Fill;
            preset.Margin = new Padding(4);
            presetGrid.Controls.Add(preset, i % 2, i / 2);
        }
        previewInspector.Controls.Add(previewTitle);
        previewInspector.Controls.Add(fillRow);
        previewInspector.Controls.Add(edgeRow);
        previewInspector.Controls.Add(contrastLabel);
        previewInspector.Controls.Add(presetTitle);
        previewInspector.Controls.Add(presetGrid);

        var heading = MakeLabel("图层", 10F, FontStyle.Bold, PrimaryText);
        heading.Location = new Point(14, 12);
        layerList.Location = new Point(12, 36);
        layerList.Size = new Size(268, 126);
        layerList.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        layerLockButton.Location = new Point(12, 168);
        layerLockButton.Size = new Size(268, 28);
        layerLockButton.Font = new Font("Segoe UI", 9F);
        var primitiveTools = new TableLayoutPanel { Location = new Point(12, 204), Size = new Size(268, 30), ColumnCount = 3, RowCount = 1, Margin = Padding.Empty };
        string[] primitiveNames = { "线段", "曲线", "椭圆" };
        foreach (string name in primitiveNames)
        {
            primitiveTools.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.333F));
            string primitive = name;
            Button add = MakeButton(name, false);
            add.Name = "addPrimitive" + name;
            add.Dock = DockStyle.Fill;
            add.Margin = new Padding(0, 0, 4, 0);
            add.AccessibleName = "新增" + name;
            add.Click += delegate { AddPrimitive(primitive); };
            primitiveTools.Controls.Add(add);
        }
        removePrimitiveButton = MakeButton("删除所选图元", false);
        removePrimitiveButton.Name = "removePrimitive";
        removePrimitiveButton.Location = new Point(12, 240);
        removePrimitiveButton.Size = new Size(268, 28);
        removePrimitiveButton.Click += RemovePrimitive;
        var separator = new Panel { Location = new Point(14, 278), Size = new Size(254, 1), BackColor = Hairline };
        geometryInspectorButton = MakeButton("节点与变换", false);
        geometryInspectorButton.Location = new Point(12, 286);
        geometryInspectorButton.Size = new Size(132, 26);
        geometryInspectorButton.Click += delegate { ShowLayerParameterPage(false); };
        parameterInspectorButton = MakeButton("图层参数", false);
        parameterInspectorButton.Location = new Point(148, 286);
        parameterInspectorButton.Size = new Size(132, 26);
        parameterInspectorButton.Enabled = false;
        parameterInspectorButton.Click += delegate { ShowLayerParameterPage(true); };
        nodeTitle.Location = new Point(14, 314);
        nodeTitle.AutoSize = false;
        nodeTitle.Size = new Size(254, 18);
        nodeTitle.Font = new Font("Segoe UI", 9F);
        nodeTitle.ForeColor = MutedText;
        var nodeRow = NumericPairRow("X", nodeXInput, "Y", nodeYInput);
        nodeRow.Dock = DockStyle.None;
        nodeRow.Location = new Point(12, 336);
        nodeRow.Size = new Size(268, 34);

        var rows = new TableLayoutPanel { Location = new Point(12, 376), Size = new Size(268, 170), ColumnCount = 1, RowCount = 5, BackColor = PanelSurface };
        for (int i = 0; i < 5; i++) rows.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        rows.Controls.Add(NumericRow("形状大小", "×", scaleInput), 0, 0);
        rows.Controls.Add(NumericRow("固定角度", "°", rotationInput), 0, 1);
        rows.Controls.Add(NumericRow("轮廓线宽", "×", strokeInput), 0, 2);
        rows.Controls.Add(NumericPairRow("热点 X", hotspotXInput, "Y", hotspotYInput), 0, 3);
        var reset = MakeButton("重置变换参数", false);
        reset.Dock = DockStyle.Fill;
        reset.Margin = new Padding(0, 2, 0, 0);
        reset.Click += ResetGeometry;
        rows.Controls.Add(reset, 0, 4);

        editorInspector.Controls.Add(heading);
        editorInspector.Controls.Add(layerList);
        editorInspector.Controls.Add(layerLockButton);
        geometryInspectorControls = new Control[] { nodeTitle, nodeRow, rows };
        layerParameterPanel = new TableLayoutPanel { Location = new Point(12, 326), Size = new Size(268, 204), ColumnCount = 1,
            RowCount = 6, BackColor = PanelSurface, Margin = Padding.Empty, Visible = false };
        for (int i = 0; i < 6; i++) layerParameterPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        editorInspector.Controls.Add(geometryInspectorButton);
        editorInspector.Controls.Add(parameterInspectorButton);
        editorInspector.Controls.Add(layerParameterPanel);
        editorInspector.Controls.Add(nodeTitle);
        editorInspector.Controls.Add(nodeRow);
        editorInspector.Controls.Add(rows);
        editorInspector.Controls.Add(separator);
        editorInspector.Controls.Add(primitiveTools);
        editorInspector.Controls.Add(removePrimitiveButton);
        ShowLayerParameterPage(false);
        panel.Controls.Add(editorInspector);
        panel.Controls.Add(previewInspector);
        return panel;
    }

    private Control BuildFooter()
    {
        var footer = new Panel { Dock = DockStyle.Fill, BackColor = HeaderSurface, Margin = Padding.Empty, Padding = new Padding(16, 8, 16, 8) };
        footer.Paint += delegate(object sender, PaintEventArgs args)
        {
            using (var pen = new Pen(Hairline)) args.Graphics.DrawLine(pen, 0, 0, footer.Width, 0);
        };
        var columns = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = HeaderSurface, Margin = Padding.Empty, Padding = Padding.Empty };
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 1));
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 338));
        var motionPanel = new Panel { Dock = DockStyle.Fill, BackColor = HeaderSurface, Margin = Padding.Empty, Padding = new Padding(12, 0, 12, 0) };
        var motionTitle = MakeLabel("交互预览", 9.2F, FontStyle.Bold, SecondaryText);
        motionTitle.Location = new Point(12, 0);
        playButton.Size = new Size(118, 27);
        playButton.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        playButton.Location = new Point(260, 0);
        playButton.Font = new Font("Segoe UI", 9F, FontStyle.Regular);
        var timeline = new Panel { Location = new Point(12, 29), Size = new Size(370, 43), BackColor = HeaderSurface };
        motionTrack = timeline;
        motionPanel.SizeChanged += delegate
        {
            int inset = (int)Math.Round(12 * DeviceDpi / 96F);
            playButton.Location = new Point(Math.Max(inset, motionPanel.ClientSize.Width - playButton.Width - inset), 0);
            timeline.Width = Math.Max(1, motionPanel.ClientSize.Width - 2 * inset);
        };
        timeline.Paint += PaintMotionTrack;
        motionPanel.Controls.Add(motionTitle);
        motionPanel.Controls.Add(playButton);
        motionPanel.Controls.Add(timeline);

        var actionPanel = new Panel { Dock = DockStyle.Fill, BackColor = HeaderSurface, Margin = Padding.Empty, Padding = new Padding(12, 0, 0, 0) };
        stateLabel.Location = new Point(12, 0);
        stateLabel.Font = new Font("Segoe UI", 8.8F, FontStyle.Bold);
        stateLabel.ForeColor = PrimaryText;
        statusLabel.Location = new Point(12, 20);
        statusLabel.AutoSize = false;
        statusLabel.AutoEllipsis = true;
        statusLabel.Size = new Size(300, 18);
        statusLabel.Font = new Font("Segoe UI", 9F);
        statusLabel.ForeColor = SecondaryText;
        startupCheck.AccessibleName = "登录时运行鼠标应用";
        restoreButton.Location = new Point(12, 43);
        restoreButton.Size = new Size(118, 34);
        applyButton.Location = new Point(138, 43);
        applyButton.Size = new Size(170, 34);
        actionPanel.Controls.Add(stateLabel);
        actionPanel.Controls.Add(statusLabel);
        actionPanel.Controls.Add(restoreButton);
        actionPanel.Controls.Add(applyButton);

        columns.Controls.Add(motionPanel, 0, 0);
        columns.Controls.Add(new Panel { Dock = DockStyle.Fill, BackColor = Hairline, Margin = new Padding(0, 4, 0, 4) }, 1, 0);
        columns.Controls.Add(actionPanel, 2, 0);
        footer.Controls.Add(columns);
        return footer;
    }

    private void BuildInterfaceControls()
    {
        editorModeButton.Text = "矢量编辑";
        editorModeButton.AccessibleName = "编辑当前指针的矢量节点";
        previewModeButton.Text = "交互预览";
        previewModeButton.AccessibleName = "切换到局部点击与拖动预览";
        undoButton.Text = "撤销";
        redoButton.Text = "重做";
        layerLockButton.AccessibleName = "锁定或解锁所选矢量图层";
        applyButton.Text = "应用到 Windows";
        applyButton.AccessibleName = "将当前指针方案应用到 Windows";
        restoreButton.Text = "恢复原鼠标";
        restoreButton.AccessibleName = "恢复应用前的系统鼠标方案";
        playButton.Text = "播放点击预览";
        playButton.AccessibleName = "在预览区播放本地点击动画";
        startupCheck.Text = "登录时运行";
        startupCheck.Checked = staged.Startup;
        startupCheck.FlatAppearance.BorderColor = Hairline;
        startupCheck.FlatAppearance.CheckedBackColor = SelectedOutline;
        startupCheck.FlatAppearance.MouseOverBackColor = RaisedSurface;
        restoreButton.Enabled = staged.Enabled;
        UpdateSystemState();
        statusLabel.Text = String.Empty;
        SetModeButton(editorModeButton, true);
        SetModeButton(previewModeButton, false);
        UpdateUndoButtons();
    }

    private void WireInteractions()
    {
        scaleInput.ValueChanged += GeometryChanged;
        rotationInput.ValueChanged += GeometryChanged;
        strokeInput.ValueChanged += GeometryChanged;
        hotspotXInput.ValueChanged += GeometryChanged;
        hotspotYInput.ValueChanged += GeometryChanged;
        nodeXInput.ValueChanged += NodeCoordinateChanged;
        nodeYInput.ValueChanged += NodeCoordinateChanged;
        startupCheck.CheckedChanged += StartupChanged;
        applyButton.Click += Apply;
        restoreButton.Click += Restore;
        playButton.Click += PlayPreview;
        editorModeButton.Click += delegate { SetWorkspaceMode(false); };
        previewModeButton.Click += delegate { SetWorkspaceMode(true); };
        undoButton.Click += UndoVectorEdit;
        redoButton.Click += RedoVectorEdit;
        layerLockButton.Click += ToggleSelectedLayerLock;
        layerList.ItemCheck += LayerItemCheck;
        layerList.SelectedIndexChanged += SelectedLayerChanged;
        editorCanvas.SelectionChanged += EditorSelectionChanged;
        editorCanvas.DocumentChanged += EditorDocumentChanged;
        KeyPreview = true;
        KeyDown += FormKeyDown;
        previewStage.MouseEnter += StageMouseEnter;
        previewStage.MouseLeave += StageMouseLeave;
        previewStage.MouseDown += StageMouseDown;
        previewStage.MouseMove += StageMouseMove;
        previewStage.MouseUp += StageMouseUp;
        previewStage.MouseCaptureChanged += StageMouseCaptureChanged;
        previewStage.LostFocus += StageLostFocus;
        previewStage.KeyDown += PreviewStageKeyDown;
        previewStage.Invalidated += delegate { if (motionTrack != null) motionTrack.Invalidate(); };
        Deactivate += StageMouseLeave;
    }

    private void SetWorkspaceMode(bool preview)
    {
        if (previewModeActive == preview) return;
        previewModeActive = preview;
        if (previewInspector != null) previewInspector.AutoScrollPosition = Point.Empty;
        if (editorInspector != null) editorInspector.AutoScrollPosition = Point.Empty;
        previewSurface.Visible = preview;
        editorSurface.Visible = !preview;
        if (previewInspector != null) previewInspector.Visible = preview;
        if (editorInspector != null) editorInspector.Visible = !preview;
        if (preview)
        {
            previewSurface.BringToFront();
            if (pressCursors == null) ScheduleLocalPreviewFrames();
            previewStage.Focus();
        }
        else
        {
            StageMouseLeave(previewStage, EventArgs.Empty);
            editorSurface.BringToFront();
            editorCanvas.Focus();
        }
        SetModeButton(editorModeButton, !preview);
        SetModeButton(previewModeButton, preview);
        undoButton.Visible = redoButton.Visible = !preview;
        if (undoButton.Parent != null)
        {
            float toolbarScale = editorModeButton.Height / 30F;
            undoButton.Parent.Width = (int)Math.Round((preview ? 206 : 356) * toolbarScale);
            roleDescription.Width = Math.Max(100, roleTitle.Parent.Width - undoButton.Parent.Width - 12);
        }
    }

    private static void SetModeButton(Button button, bool selected)
    {
        button.BackColor = selected ? RaisedSurface : ControlSurface;
        button.ForeColor = selected ? PrimaryText : SecondaryText;
        button.FlatAppearance.BorderColor = selected ? SelectedOutline : Hairline;
        button.FlatAppearance.BorderSize = selected ? 2 : 1;
    }

    private void UpdateLayers(string selectLayerId)
    {
        bool wasChanging = changing;
        changing = true;
        layerList.BeginUpdate();
        try
        {
            layerList.Items.Clear();
            IList<VectorCursorLayer> layers = vectorDocument.GetLayers(selectedRole.Name);
            for (int index = 0; index < layers.Count; index++)
            {
                VectorCursorLayer layer = layers[index];
                int itemIndex = layerList.Items.Add(layer, layer.Visible);
                if (String.Equals(layer.Id, selectLayerId, StringComparison.Ordinal)) layerList.SelectedIndex = itemIndex;
            }
        }
        finally
        {
            layerList.EndUpdate();
            changing = wasChanging;
        }
        SelectedLayerChanged(this, EventArgs.Empty);
    }

    private void LayerItemCheck(object sender, ItemCheckEventArgs args)
    {
        if (changing || selectedRole == null || args.Index < 0 || args.Index >= layerList.Items.Count) return;
        VectorCursorLayer layer = layerList.Items[args.Index] as VectorCursorLayer;
        if (layer == null) return;
        bool visible = args.NewValue == CheckState.Checked;
        vectorDocument.SetLayerVisible(selectedRole.Name, layer.Id, visible);
        if (!visible && editorCanvas.SelectedNode != null && editorCanvas.SelectedNode.LayerId == layer.Id)
            editorCanvas.SelectNode(null);
        UpdateLayers(layer.Id);
        editorCanvas.RefreshDocument();
        EditorDocumentChanged(this, EventArgs.Empty);
    }

    private void SelectedLayerChanged(object sender, EventArgs args)
    {
        VectorCursorLayer layer = layerList.SelectedItem as VectorCursorLayer;
        if (!changing && !changingNode && layer != null && editorCanvas.SelectedNode != null
            && editorCanvas.SelectedNode.LayerId != layer.Id) editorCanvas.SelectNode(null);
        layerLockButton.Enabled = layer != null;
        layerLockButton.Text = layer == null ? "选择图层以锁定" : layer.Locked ? "解锁图层" : "锁定图层";
        if (removePrimitiveButton != null)
            removePrimitiveButton.Enabled = layer != null && !layer.Locked
                && layer.Id.StartsWith(selectedRole.Name + "/custom-", StringComparison.Ordinal);
        RefreshLayerParameters(layer);
    }

    private void ShowLayerParameterPage(bool show)
    {
        show = show && parameterInspectorButton.Enabled;
        if (layerParameterPageActive != show) editorInspector.AutoScrollPosition = Point.Empty;
        layerParameterPageActive = show;
        layerParameterPanel.Visible = show;
        foreach (Control control in geometryInspectorControls) control.Visible = !show;
        SetModeButton(geometryInspectorButton, !show);
        SetModeButton(parameterInspectorButton, show);
    }

    private void RefreshLayerParameters(VectorCursorLayer layer)
    {
        if (layerParameterPanel == null) return;
        bool wasParameterPage = layerParameterPageActive;
        changingParameters = true;
        layerParameterPanel.SuspendLayout();
        try
        {
            foreach (Control control in layerParameterPanel.Controls.Cast<Control>().ToArray()) control.Dispose();
            parameterInputs.Clear();
            IList<VectorCursorParameter> parameters = layer == null ? new List<VectorCursorParameter>()
                : vectorDocument.GetLayerParameters(selectedRole.Name, layer.Id);
            parameterInspectorButton.Enabled = parameters.Count > 0;
            for (int i = 0; i < parameters.Count; i++)
            {
                VectorCursorParameter parameter = parameters[i];
                string label = parameter.Key == "innerRadius" ? "内半径" : parameter.Key == "outerRadius" ? "外半径"
                    : parameter.Key == "count" ? "圆环段数" : parameter.Key == "width" ? "线宽"
                    : parameter.Key == "strokeWidth" ? "轮廓宽度" : parameter.Key == "cornerRadius" ? "圆角半径"
                    : parameter.Key == "alphaStart" ? "起始不透明度" : "末端不透明度";
                NumericUpDown input = FindNumeric(label, (decimal)parameter.Minimum, (decimal)parameter.Maximum,
                    (decimal)parameter.Increment, (decimal)parameter.Value, parameter.DecimalPlaces);
                input.Name = "layerParameter_" + parameter.Key;
                input.Enabled = !parameter.Locked;
                if (parameter.Key == "alphaStart" || parameter.Key == "alphaEnd")
                    tips.SetToolTip(input, "0 为完全透明，255 为完全不透明");
                string role = selectedRole.Name, layerId = layer.Id, key = parameter.Key;
                input.ValueChanged += delegate
                {
                    if (changingParameters || changing) return;
                    try
                    {
                        vectorDocument.SetLayerParameter(role, layerId, key, (double)input.Value);
                        editorCanvas.RefreshDocument();
                        EditorDocumentChanged(this, EventArgs.Empty);
                    }
                    catch (ArgumentException)
                    {
                        statusLabel.Text = (key == "innerRadius" || key == "outerRadius")
                            ? "参数未更改：内半径须小于外半径" : "参数未更改：请检查数值范围";
                        changingParameters = true;
                        try { input.Value = (decimal)vectorDocument.GetLayerParameters(role, layerId).First(p => p.Key == key).Value; }
                        finally { changingParameters = false; }
                    }
                };
                parameterInputs.Add(key, input);
                layerParameterPanel.Controls.Add(NumericRow(label, "", input), 0, i);
            }
            ShowLayerParameterPage(wasParameterPage && parameters.Count > 0);
        }
        finally { changingParameters = false; layerParameterPanel.ResumeLayout(); }
    }

    private void AddPrimitive(string primitive)
    {
        string id;
        if (primitive == "椭圆")
            id = vectorDocument.AddCustomPrimitive(selectedRole.Name, "ellipse", new Dictionary<string, object> {
                { "bounds", new double[] { 10, 10, 22, 22 } }, { "strokeWidth", 1.0 }
            });
        else
            id = vectorDocument.AddCustomPrimitive(selectedRole.Name, "path", new Dictionary<string, object> {
                { "commands", primitive == "曲线"
                    ? new object[] { new object[] { "M", 6.0, 24.0 }, new object[] { "C", 10.0, 4.0, 22.0, 4.0, 26.0, 24.0 } }
                    : new object[] { new object[] { "M", 8.0, 8.0 }, new object[] { "L", 24.0, 24.0 } } },
                { "strokeWidth", 1.0 }, { "lineCap", "round" }
            });
        editorCanvas.RefreshDocument();
        UpdateLayers(id);
        VectorCursorNode selected = vectorDocument.GetNodes(selectedRole.Name).FirstOrDefault(node => node.LayerId == id);
        editorCanvas.SelectNode(selected == null ? null : selected.Id);
        EditorDocumentChanged(this, EventArgs.Empty);
    }

    private void RemovePrimitive(object sender, EventArgs args)
    {
        VectorCursorLayer layer = layerList.SelectedItem as VectorCursorLayer;
        string prefix = selectedRole.Name + "/custom-";
        if (layer == null || layer.Locked || !layer.Id.StartsWith(prefix, StringComparison.Ordinal)) return;
        vectorDocument.RemoveCustomPrimitive(selectedRole.Name, layer.Id.Substring(prefix.Length));
        editorCanvas.SelectNode(null);
        editorCanvas.RefreshDocument();
        UpdateLayers(null);
        EditorDocumentChanged(this, EventArgs.Empty);
    }

    private void ToggleSelectedLayerLock(object sender, EventArgs args)
    {
        VectorCursorLayer layer = layerList.SelectedItem as VectorCursorLayer;
        if (layer == null) return;
        bool locked = !layer.Locked;
        vectorDocument.SetLayerLocked(selectedRole.Name, layer.Id, locked);
        UpdateLayers(layer.Id);
        editorCanvas.RefreshDocument();
        EditorDocumentChanged(this, EventArgs.Empty);
    }

    private void EditorSelectionChanged(object sender, EventArgs args)
    {
        VectorCursorNode node = editorCanvas.SelectedNode;
        changingNode = true;
        try
        {
            if (node == null)
            {
                nodeTitle.Text = "画布上的节点可拖动编辑";
                nodeXInput.Enabled = nodeYInput.Enabled = false;
                return;
            }

            VectorCursorLayer layer = vectorDocument.GetLayers(selectedRole.Name)
                .FirstOrDefault(candidate => candidate.Id == node.LayerId);
            nodeTitle.Text = (node.IsControlHandle ? "控制柄" : "锚点") + "  ·  " + (layer == null ? node.LayerId : layer.Name);
            nodeTitle.AutoEllipsis = true;
            nodeXInput.Enabled = nodeYInput.Enabled = !node.Locked;
            nodeXInput.Value = BoundedDecimal(node.X, nodeXInput.Minimum, nodeXInput.Maximum);
            nodeYInput.Value = BoundedDecimal(node.Y, nodeYInput.Minimum, nodeYInput.Maximum);
            for (int index = 0; index < layerList.Items.Count; index++)
            {
                VectorCursorLayer listed = layerList.Items[index] as VectorCursorLayer;
                if (listed != null && listed.Id == node.LayerId) { layerList.SelectedIndex = index; break; }
            }
        }
        finally { changingNode = false; }
    }

    private void NodeCoordinateChanged(object sender, EventArgs args)
    {
        if (changing || changingNode) return;
        VectorCursorNode node = editorCanvas.SelectedNode;
        if (node == null || node.Locked) return;
        vectorDocument.SetNode(selectedRole.Name, node.Id,
            Decimal.ToDouble(nodeXInput.Value), Decimal.ToDouble(nodeYInput.Value));
        editorCanvas.RefreshDocument();
        EditorDocumentChanged(this, EventArgs.Empty);
    }

    private void EditorDocumentChanged(object sender, EventArgs args)
    {
        UpdateUndoButtons();
        EditorSelectionChanged(this, EventArgs.Empty);
        if (editorCanvas.IsDraggingNode)
        {
            if (desktopFeedbackStopped) UpdateSystemState();
            else stateLabel.Text = staged.Enabled ? "矢量编辑中 · 尚未应用" : "矢量编辑中 · 仅预览";
            statusLabel.Text = "正在编辑矢量节点…";
            return;
        }
        UpdateSystemState();
        UpdateRoleGallery();
        UpdateStageSpecimen();
        ScheduleLocalPreviewFrames();
        if (SaveVectorDocument()) statusLabel.Text = "形状草稿已保存";
    }

    private void UpdateUndoButtons()
    {
        undoButton.Enabled = vectorDocument.CanUndo;
        redoButton.Enabled = vectorDocument.CanRedo;
    }

    private void UpdateSystemState()
    {
        if (stateLabel == null || applied == null) return;
        if (!staged.Enabled)
        {
            stateLabel.Text = "预览中 · 尚未应用";
            return;
        }

        bool pending = fillColor.ToArgb() != applied.Fill.ToArgb()
            || edgeColor.ToArgb() != applied.Edge.ToArgb()
            || startupCheck.Checked != applied.Startup
            || !String.Equals(vectorDocument.Fingerprint, appliedVectorFingerprint, StringComparison.Ordinal);
        if (!pending)
        {
            foreach (CursorRoleDefinition role in PointerRoles)
            {
                if (!String.Equals(staged.GetGeometry(role.Name).ToStorageString(),
                    applied.GetGeometry(role.Name).ToStorageString(), StringComparison.Ordinal))
                {
                    pending = true;
                    break;
                }
            }
        }
        stateLabel.Text = desktopFeedbackStopped
            ? (pending ? "点击反馈已停止 · 有待应用更改" : "已应用 · 点击反馈已停止")
            : (pending ? "已应用 · 有待应用更改" : "已应用到 Windows");
    }

    internal void SetDesktopFeedbackStopped(bool stopped)
    {
        desktopFeedbackStopped = stopped;
        const string recovery = "静态配色保留，重新应用可重试";
        if (stopped && staged.Enabled) statusLabel.Text = recovery;
        else if (statusLabel.Text == recovery) statusLabel.Text = String.Empty;
        UpdateSystemState();
    }

    private void UndoVectorEdit(object sender, EventArgs args)
    {
        if (!vectorDocument.CanUndo) return;
        VectorCursorLayer layer = layerList.SelectedItem as VectorCursorLayer;
        vectorDocument.Undo();
        editorCanvas.RefreshDocument();
        UpdateLayers(editorCanvas.SelectedNode == null ? (layer == null ? null : layer.Id) : editorCanvas.SelectedNode.LayerId);
        EditorDocumentChanged(this, EventArgs.Empty);
    }

    private void RedoVectorEdit(object sender, EventArgs args)
    {
        if (!vectorDocument.CanRedo) return;
        VectorCursorLayer layer = layerList.SelectedItem as VectorCursorLayer;
        vectorDocument.Redo();
        editorCanvas.RefreshDocument();
        UpdateLayers(editorCanvas.SelectedNode == null ? (layer == null ? null : layer.Id) : editorCanvas.SelectedNode.LayerId);
        EditorDocumentChanged(this, EventArgs.Empty);
    }

    private void FormKeyDown(object sender, KeyEventArgs args)
    {
        if (!args.Control || ActiveControl is NumericUpDown) return;
        if (args.KeyCode == Keys.Z) { UndoVectorEdit(this, EventArgs.Empty); args.Handled = true; args.SuppressKeyPress = true; }
        else if (args.KeyCode == Keys.Y) { RedoVectorEdit(this, EventArgs.Empty); args.Handled = true; args.SuppressKeyPress = true; }
    }

    private void PreviewStageKeyDown(object sender, KeyEventArgs args)
    {
        if (args.KeyCode != Keys.Enter && args.KeyCode != Keys.Space) return;
        PlayPreview(sender, EventArgs.Empty);
        args.Handled = true;
        args.SuppressKeyPress = true;
    }

    private bool SaveVectorDocument()
    {
        if (!vectorDocument.IsEdited && !vectorDocument.HasUserDocument) return true;
        try
        {
            vectorDocument.Save();
            return true;
        }
        catch (Exception error)
        {
            statusLabel.Text = "矢量文档保存失败";
            MessageBox.Show(this, "无法保存当前指针形状。更改仍在本次会话中，关闭程序后可能丢失。\n\n" + error.Message,
                "保存失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }

    private Button MakePresetButton(Preset preset)
    {
        var button = MakeButton(preset.Name, false);
        if (preset.Name == "Codex 黑白") button.Text = "黑白";
        button.Size = new Size(92, 62);
        button.Margin = new Padding(0, 0, 5, 0);
        button.Padding = new Padding(3, 3, 3, 2);
        button.TextAlign = ContentAlignment.BottomCenter;
        button.ImageAlign = ContentAlignment.TopCenter;
        button.TextImageRelation = TextImageRelation.ImageAboveText;
        button.Font = new Font("Segoe UI", 8.1F);
        button.Tag = preset;
        button.AccessibleName = preset.Name + "光标配色";
        button.AccessibleRole = AccessibleRole.PushButton;
        button.Click += PresetButton_Click;
        presetButtons.Add(button);
        return button;
    }

    private Panel ColorRow(string title, Panel chip, Label value, bool fill)
    {
        var row = new TableLayoutPanel { ColumnCount = 4, RowCount = 1, BackColor = PanelSurface, Padding = Padding.Empty, Margin = Padding.Empty };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 26));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 51));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 58));
        row.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        chip.Size = new Size(15, 15);
        chip.Margin = new Padding(5, 13, 0, 0);
        value.Text = title + "  " + ToHex(fill ? fillColor : edgeColor);
        value.Dock = DockStyle.Fill;
        value.TextAlign = ContentAlignment.MiddleLeft;
        value.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
        value.ForeColor = PrimaryText;
        var colorButton = MakeButton("颜色", false);
        colorButton.Dock = DockStyle.Fill;
        colorButton.Margin = new Padding(1, 2, 2, 2);
        colorButton.Font = new Font("Segoe UI", 8.8F);
        colorButton.AccessibleName = "选择" + title + "颜色";
        colorButton.Click += delegate { ChooseColor(fill); };
        var sampleButton = MakeButton("取色", false);
        sampleButton.Dock = DockStyle.Fill;
        sampleButton.Margin = new Padding(1, 2, 0, 2);
        sampleButton.Font = new Font("Segoe UI", 8.8F);
        sampleButton.Click += delegate { SampleColor(fill); };
        sampleButton.AccessibleName = "从屏幕选择" + title + "颜色";
        row.Controls.Add(chip, 0, 0);
        row.Controls.Add(value, 1, 0);
        row.Controls.Add(colorButton, 2, 0);
        row.Controls.Add(sampleButton, 3, 0);
        return row;
    }

    private TableLayoutPanel NumericRow(string label, string unit, NumericUpDown input)
    {
        var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, BackColor = PanelSurface, Margin = Padding.Empty };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 88));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 24));
        row.Controls.Add(MakeLabel(label, 9F, FontStyle.Regular, SecondaryText), 0, 0);
        input.Dock = DockStyle.Fill;
        input.Margin = new Padding(0, 5, 2, 5);
        row.Controls.Add(input, 1, 0);
        var unitLabel = MakeLabel(unit, 8.6F, FontStyle.Regular, MutedText);
        unitLabel.Dock = DockStyle.Fill;
        unitLabel.TextAlign = ContentAlignment.MiddleCenter;
        row.Controls.Add(unitLabel, 2, 0);
        return row;
    }

    private TableLayoutPanel NumericPairRow(string firstName, NumericUpDown first, string secondName, NumericUpDown second)
    {
        var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, BackColor = PanelSurface, Margin = Padding.Empty };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 56));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 18));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        row.Controls.Add(MakeLabel(firstName, 8.8F, FontStyle.Regular, SecondaryText), 0, 0);
        first.Dock = DockStyle.Fill;
        first.Margin = new Padding(0, 5, 5, 5);
        row.Controls.Add(first, 1, 0);
        var yLabel = MakeLabel(secondName, 8.8F, FontStyle.Regular, SecondaryText);
        yLabel.Dock = DockStyle.Fill;
        yLabel.TextAlign = ContentAlignment.MiddleCenter;
        row.Controls.Add(yLabel, 2, 0);
        second.Dock = DockStyle.Fill;
        second.Margin = new Padding(2, 5, 0, 5);
        row.Controls.Add(second, 3, 0);
        return row;
    }

    private static NumericUpDown FindNumeric(string name, decimal min, decimal max, decimal increment, decimal value, int decimalPlaces)
    {
        return new NumericUpDown {
            Name = name, Minimum = min, Maximum = max, Increment = increment, Value = value,
            DecimalPlaces = decimalPlaces, BorderStyle = BorderStyle.FixedSingle,
            BackColor = ControlSurface, ForeColor = PrimaryText,
            ThousandsSeparator = false, TextAlign = HorizontalAlignment.Right,
            AccessibleName = name
        };
    }

    private static Label FindLabel(string name)
    {
        return new Label { Name = name, AutoSize = true, Text = name, BackColor = Color.Transparent, ForeColor = PrimaryText };
    }

    private static Panel FindPanel(string name)
    {
        return new Panel { Name = name, BackColor = PrimaryText, BorderStyle = BorderStyle.FixedSingle };
    }

    private static CheckBox FindCheckBox(string name)
    {
        return new CheckBox { Name = name, Text = name, AutoSize = true };
    }

    private static Button FindButton(string name)
    {
        return MakeButton(name, name == "应用到 Windows");
    }

    private static PreviewStage FindPreviewStage()
    {
        return new PreviewStage { AccessibleName = "局部鼠标预览区", AccessibleDescription = "仅限本画布：在此单击或拖动，离开后恢复普通指针；不会修改 Windows 系统鼠标。按 Enter 或空格播放点击动画", AccessibleRole = AccessibleRole.Pane, TabStop = true };
    }

    private static Panel MakePanel()
    {
        return new Panel { Dock = DockStyle.Fill, BackColor = PanelSurface, Margin = new Padding(0, 0, 7, 0), Padding = new Padding(0), BorderStyle = BorderStyle.FixedSingle };
    }

    private static Button MakeButton(string text, bool primary)
    {
        var button = new WorkbenchButton {
            Text = text, FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false,
            BackColor = primary ? PrimaryText : ControlSurface,
            ForeColor = primary ? AppBackground : PrimaryText,
            Font = new Font("Segoe UI", 9.2F, primary ? FontStyle.Bold : FontStyle.Regular), Cursor = Cursors.Hand,
            AccessibleRole = AccessibleRole.PushButton
        };
        button.FlatAppearance.BorderSize = primary ? 0 : 1;
        button.FlatAppearance.BorderColor = Hairline;
        button.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(215, 221, 228) : RaisedSurface;
        button.FlatAppearance.MouseDownBackColor = primary ? Color.FromArgb(194, 202, 211) : AppBackground;
        return button;
    }

    private static Label MakeLabel(string text, float size, FontStyle style, Color color)
    {
        return new Label { Text = text, AutoSize = true, Font = new Font("Segoe UI", size, style), ForeColor = color, BackColor = Color.Transparent };
    }

    private sealed class WorkbenchButton : Button
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            if (Enabled) { base.OnPaint(e); return; }
            e.Graphics.Clear(BackColor);
            ControlPaint.DrawBorder(e.Graphics, ClientRectangle, Hairline, ButtonBorderStyle.Solid);
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, MutedText,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }

    private void PaintMotionTrack(object sender, PaintEventArgs args)
    {
        Panel track = (Panel)sender;
        args.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        float dpiScale = DeviceDpi / 96F;
        int left = (int)Math.Round(18 * dpiScale), right = Math.Max(left + 1, track.Width - (int)Math.Round(22 * dpiScale));
        int y = (int)Math.Round(9 * dpiScale);
        int active = localMotion == LocalMotion.Pressing ? 0 : localMotion == LocalMotion.Holding ? 1
            : localMotion == LocalMotion.Dragging ? 2 : localMotion == LocalMotion.Releasing ? 3 : -1;
        using (var pen = new Pen(Hairline, 1F)) args.Graphics.DrawLine(pen, left, y, right, y);
        string[] labels = { "按下", "保持", "拖动", "松开" };
        using (var brush = new SolidBrush(SecondaryText))
        using (var font = new Font("Segoe UI", 8.8F))
        using (var dot = new SolidBrush(PrimaryText))
        using (var neutral = new SolidBrush(HeaderSurface))
        using (var ring = new Pen(SelectedOutline, 1F))
        using (var labelFormat = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near, Trimming = StringTrimming.None })
        {
            for (int i = 0; i < labels.Length; i++)
            {
                int x = left + (right - left) * i / (labels.Length - 1);
                args.Graphics.FillEllipse(i == active ? dot : neutral, x - 3.5F * dpiScale, y - 3.5F * dpiScale, 7F * dpiScale, 7F * dpiScale);
                args.Graphics.DrawEllipse(ring, x - 3.5F * dpiScale, y - 3.5F * dpiScale, 7F * dpiScale, 7F * dpiScale);
                float labelX = Math.Max(0, Math.Min(track.Width - 48 * dpiScale, x - 24 * dpiScale));
                args.Graphics.DrawString(labels[i], font, brush, new RectangleF(labelX, track.Height - 17 * dpiScale, 48 * dpiScale, 17 * dpiScale), labelFormat);
            }
        }
    }

    private void RoleButton_Click(object sender, EventArgs args)
    {
        Button button = sender as Button;
        if (button != null) SelectRole(button.Tag as CursorRoleDefinition);
    }

    private void SelectRole(CursorRoleDefinition role)
    {
        if (role == null) return;
        selectedRole = role;
        RoleEntry selectedEntry = roleEntries.FirstOrDefault(entry => Object.ReferenceEquals(entry.Role, role));
        if (selectedEntry != null && roleGallery != null) roleGallery.ScrollControlIntoView(selectedEntry.Button);
        CursorGeometrySettings geometry = staged.GetGeometry(role.Name);
        changing = true;
        scaleInput.Value = BoundedDecimal(geometry.Scale, scaleInput.Minimum, scaleInput.Maximum);
        rotationInput.Value = BoundedDecimal(geometry.RotationDegrees, rotationInput.Minimum, rotationInput.Maximum);
        strokeInput.Value = BoundedDecimal(geometry.StrokeScale, strokeInput.Minimum, strokeInput.Maximum);
        double[] nativeHotspot = vectorDocument.GetHotspot(role.Name);
        hotspotXInput.Value = BoundedDecimal(geometry.HotspotOverride ? geometry.HotspotX : nativeHotspot[0], hotspotXInput.Minimum, hotspotXInput.Maximum);
        hotspotYInput.Value = BoundedDecimal(geometry.HotspotOverride ? geometry.HotspotY : nativeHotspot[1], hotspotYInput.Minimum, hotspotYInput.Maximum);
        changing = false;
        editorCanvas.Role = role;
        editorCanvas.Geometry = geometry;
        editorCanvas.FillColor = fillColor;
        editorCanvas.EdgeColor = edgeColor;
        UpdateLayers(null);
        UpdatePreview();
    }

    private void PresetButton_Click(object sender, EventArgs args)
    {
        Button button = sender as Button;
        Preset preset = button == null ? null : button.Tag as Preset;
        if (preset == null) return;
        fillColor = preset.Fill;
        edgeColor = preset.Edge;
        UpdatePreview();
    }

    private void GeometryChanged(object sender, EventArgs args)
    {
        if (changing || selectedRole == null) return;
        CursorGeometrySettings current = staged.GetGeometry(selectedRole.Name);
        double hotspotX = Decimal.ToDouble(hotspotXInput.Value);
        double hotspotY = Decimal.ToDouble(hotspotYInput.Value);
        double[] nativeHotspot = vectorDocument.GetHotspot(selectedRole.Name);
        bool hotspotOverride = current.HotspotOverride
            || Math.Abs(hotspotX - nativeHotspot[0]) > 0.000001
            || Math.Abs(hotspotY - nativeHotspot[1]) > 0.000001;
        staged.Geometry[selectedRole.Name] = CursorGeometrySettings.Create(
            Decimal.ToDouble(scaleInput.Value), Decimal.ToDouble(rotationInput.Value), Decimal.ToDouble(strokeInput.Value),
            hotspotX, hotspotY, hotspotOverride);
        UpdatePreview();
    }

    private void ResetGeometry(object sender, EventArgs args)
    {
        staged.Geometry.Remove(selectedRole.Name);
        SelectRole(selectedRole);
        statusLabel.Text = selectedRole.Name + " 已恢复原始矢量参数";
    }

    private void ChooseColor(bool isFill)
    {
        using (var dialog = new ColorDialog { FullOpen = true, AnyColor = true, Color = isFill ? fillColor : edgeColor })
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            SetColor(isFill, dialog.Color);
        }
    }

    private void SampleColor(bool isFill)
    {
        try
        {
            Color? selected = ScreenColorSampler.PickColor(this);
            if (!selected.HasValue) { statusLabel.Text = "取色已取消，颜色未更改"; return; }
            SetColor(isFill, selected.Value);
            statusLabel.Text = "已从桌面读取 " + ToHex(selected.Value);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "读取屏幕颜色失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void SetColor(bool isFill, Color value)
    {
        if (isFill) fillColor = value; else edgeColor = value;
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        if (disposed) return;
        staged.Fill = fillColor;
        staged.Edge = edgeColor;
        fillValue.Text = "填充  " + ToHex(fillColor);
        edgeValue.Text = "边缘  " + ToHex(edgeColor);
        fillChip.BackColor = fillColor;
        edgeChip.BackColor = edgeColor;
        double contrast = ContrastRatio(fillColor, edgeColor);
        contrastLabel.Text = "边缘对比  " + contrast.ToString("0.0") + " : 1";
        contrastLabel.ForeColor = contrast < 3.0 ? Color.FromArgb(255, 190, 105) : SecondaryText;
        UpdateSystemState();
        restoreButton.Enabled = staged.Enabled && !IsApplying;
        editorCanvas.Geometry = staged.GetGeometry(selectedRole.Name);
        editorCanvas.FillColor = fillColor;
        editorCanvas.EdgeColor = edgeColor;
        UpdatePresetSelection();
        UpdateRoleGallery();
        UpdateRoleDetail();
        UpdateStageSpecimen();
        ScheduleLocalPreviewFrames();
    }

    private void UpdatePresetSelection()
    {
        for (int i = 0; i < Presets.Length; i++)
        {
            Button button = presetButtons[i];
            Preset preset = Presets[i];
            bool selected = preset.Fill.ToArgb() == fillColor.ToArgb() && preset.Edge.ToArgb() == edgeColor.ToArgb();
            button.FlatAppearance.BorderSize = selected ? 2 : 1;
            button.FlatAppearance.BorderColor = selected ? SelectedOutline : Hairline;
        }
    }

    private void UpdateRoleGallery()
    {
        string root = AppDomain.CurrentDomain.BaseDirectory;
        foreach (RoleEntry entry in roleEntries)
        {
            string path = Path.Combine(root, "cursors", entry.Role.File);
            CursorGeometrySettings geometry = staged.GetGeometry(entry.Role.Name);
            byte[] preview = CursorAssetBuilder.CreatePreviewCursorBytes(path, fillColor, edgeColor, geometry,
                vectorDocument.Renderer, CursorAssetBuilder.UsesOriginalAssets(fillColor, edgeColor, geometry,
                    vectorDocument.UsesSourceShape(entry.Role.Name)));
            using (Bitmap rendered = CursorAssetBuilder.RenderCursorBytesPreview(preview, 32))
            {
                var icon = new Bitmap(22, 22, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (Graphics graphics = Graphics.FromImage(icon))
                {
                    graphics.Clear(Color.Transparent);
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    graphics.DrawImage(rendered, new Rectangle(0, 0, icon.Width, icon.Height));
                }
                Image previous = entry.Button.Image;
                entry.Button.Image = icon;
                if (previous != null) previous.Dispose();
            }
            bool selected = Object.ReferenceEquals(entry.Role, selectedRole);
            entry.Button.BackColor = selected ? RaisedSurface : AppBackground;
            entry.Button.ForeColor = selected ? PrimaryText : SecondaryText;
            entry.Button.FlatAppearance.BorderColor = selected ? SelectedOutline : Hairline;
            entry.Button.FlatAppearance.BorderSize = selected ? 1 : 0;
        }

        CursorGeometrySettings presetGeometry = staged.GetGeometry(selectedRole.Name);
        if (Object.ReferenceEquals(presetImageRole, selectedRole)
            && Object.ReferenceEquals(presetImageRenderer, vectorDocument.Renderer)
            && presetImageGeometry != null
            && presetImageGeometry.Scale == presetGeometry.Scale
            && presetImageGeometry.RotationDegrees == presetGeometry.RotationDegrees
            && presetImageGeometry.StrokeScale == presetGeometry.StrokeScale
            && presetImageGeometry.HotspotX == presetGeometry.HotspotX
            && presetImageGeometry.HotspotY == presetGeometry.HotspotY
            && presetImageGeometry.HotspotOverride == presetGeometry.HotspotOverride) return;

        for (int i = 0; i < Presets.Length; i++)
        {
            string path = Path.Combine(root, "cursors", selectedRole.File);
            byte[] preview = CursorAssetBuilder.CreatePreviewCursorBytes(path, Presets[i].Fill, Presets[i].Edge,
                presetGeometry, vectorDocument.Renderer, CursorAssetBuilder.UsesOriginalAssets(Presets[i].Fill,
                    Presets[i].Edge, presetGeometry, vectorDocument.UsesSourceShape(selectedRole.Name)));
            using (Bitmap rendered = CursorAssetBuilder.RenderCursorBytesPreview(preview, 32))
            {
                var icon = new Bitmap(46, 46, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                using (Graphics graphics = Graphics.FromImage(icon))
                {
                    graphics.Clear(Color.Transparent);
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    graphics.DrawImage(rendered, new Rectangle(0, 0, icon.Width, icon.Height));
                }
                Image previous = presetButtons[i].Image;
                presetButtons[i].Image = icon;
                if (previous != null) previous.Dispose();
            }
        }
        presetImageRole = selectedRole;
        presetImageRenderer = vectorDocument.Renderer;
        presetImageGeometry = presetGeometry.Clone();
    }

    private void UpdateRoleDetail()
    {
        roleTitle.Text = selectedRole.Label;
        roleDescription.Text = selectedRole.Description + "  ·  " + selectedRole.Motion;
        playButton.Enabled = selectedRole.Ocr != 0 && !selectedRole.IsAnimated && pressCursors != null;
        playButton.Text = selectedRole.IsAnimated ? "系统动画自动播放"
            : selectedRole.Ocr == 0 ? "无点击动画" : "播放点击预览";
        playButton.AccessibleName = selectedRole.IsAnimated ? "系统动画角色在预览区自动播放"
            : selectedRole.Ocr == 0 ? "此角色没有点击动画" : "在预览区播放本地点击动画";
    }

    private void UpdateStageSpecimen()
    {
        requestedFrames++;
        motionTimer.Stop();
        localMotion = LocalMotion.Idle;
        playingButtonPreview = false;
        previewStage.SpecimenScale = 1.0;
        previewStage.ActivityText = "将鼠标移入此区域预览；离开后恢复系统指针";
        previewStage.Cursor = Cursors.Default;
        ReleasePressCursors();
        playButton.Enabled = selectedRole.Ocr != 0 && !selectedRole.IsAnimated && pressCursors != null;
        string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cursors", selectedRole.File);
        normalCursorData = CursorAssetBuilder.CreatePreviewCursorBytes(path, fillColor, edgeColor,
            staged.GetGeometry(selectedRole.Name), vectorDocument.Renderer,
            CursorAssetBuilder.UsesOriginalAssets(fillColor, edgeColor, staged.GetGeometry(selectedRole.Name), vectorDocument.UsesSourceShape(selectedRole.Name)));
        Bitmap nextSpecimen = CursorAssetBuilder.RenderCursorBytesPreview(normalCursorData, 160);
        Bitmap previousSpecimen = specimen;
        specimen = nextSpecimen;
        previewStage.Specimen = specimen;
        if (previousSpecimen != null) previousSpecimen.Dispose();
        int nativeSize = Math.Max(16, Math.Min(256, (int)Math.Round(32.0 * DeviceDpi / 96.0)));
        Bitmap nextNativeSpecimen = CursorAssetBuilder.RenderCursorBytesPreview(normalCursorData, nativeSize);
        Bitmap previousNativeSpecimen = nativeSpecimen;
        nativeSpecimen = nextNativeSpecimen;
        previewStage.NativeSpecimen = nativeSpecimen;
        if (previousNativeSpecimen != null) previousNativeSpecimen.Dispose();
        Cursor next = CursorFromBytes(normalCursorData);
        ReplaceNormalCursor(next);
        if (hoveringStage) previewStage.Cursor = normalCursor;
        else previewStage.Cursor = Cursors.Default;
        previewStage.Invalidate();
    }

    private void ScheduleLocalPreviewFrames()
    {
        if (frameBuildDebounce == null || IsDisposed) return;
        requestedFrames++;
        frameBuildDebounce.Stop();
        frameBuildDebounce.Start();
    }

    private async void BuildLocalPreviewFrames()
    {
        int request = requestedFrames;
        if (selectedRole == null || selectedRole.Ocr == 0) return;
        string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cursors", selectedRole.File);
        string roleName = selectedRole.Name;
        bool animatedRole = selectedRole.IsAnimated;
        Color fill = fillColor, edge = edgeColor;
        CursorGeometrySettings geometry = staged.GetGeometry(roleName).Clone();
        VectorCursorRenderer renderer = vectorDocument.Renderer;
        byte[] cursorData = normalCursorData;
        int nativeSize = Math.Max(16, Math.Min(256, (int)Math.Round(32.0 * DeviceDpi / 96.0)));
        bool originalAssets = CursorAssetBuilder.UsesOriginalAssets(fill, edge, geometry, vectorDocument.UsesSourceShape(roleName));
        try
        {
            if (animatedRole)
            {
                byte[] animation = await Task.Run(delegate { return originalAssets ? CursorAssetBuilder.OriginalNativeAssetBytes(path, fill, edge, renderer)
                    : renderer.CreateSystemAnimation(roleName, fill, edge, geometry); });
                if (disposed || IsDisposed || request != requestedFrames || roleName != selectedRole.Name) return;
                ReplaceNormalCursor(CursorFromAnimationBytes(animation));
                if (hoveringStage) previewStage.Cursor = normalCursor;
                previewStage.ActivityText = "系统动画 · 由 Windows 在此区域播放";
                previewStage.Invalidate();
                return;
            }
            byte[][] frames = await Task.Run(delegate
            {
                var result = new byte[8][];
                for (int i = 0; i < result.Length; i++)
                {
                    double progress = i / (double)(result.Length - 1);
                    double scale = 1.0 - 0.14 * Smooth(progress);
                    result[i] = VectorCursorRenderer.ScaleCursor(cursorData, nativeSize, scale);
                }
                return result;
            });
            if (disposed || IsDisposed || request != requestedFrames || roleName != selectedRole.Name) return;
            Cursor[] converted = ConvertCursorFrames(frames, CursorFromBytes);
            ReleasePressCursors();
            pressCursors = converted;
            playButton.Enabled = selectedRole.Ocr != 0 && !selectedRole.IsAnimated;
            previewStage.ActivityText = "按住左键预览 · 移动后查看拖动";
            previewStage.Invalidate();
            if (hoveringStage && !mouseDownOnStage) previewStage.Cursor = normalCursor;
        }
        catch (Exception error)
        {
            if (!disposed && request == requestedFrames) statusLabel.Text = "局部动画预览不可用：" + error.Message;
        }
    }

    private void StageMouseEnter(object sender, EventArgs args)
    {
        hoveringStage = true;
        previewStage.ShowSpecimen = true;
        previewStage.ActivityText = selectedRole.IsAnimated
            ? "系统动画 · 由 Windows 在此区域播放"
            : selectedRole.Ocr == 0 ? "此角色为静态样式 · 可切换角色查看交互"
            : "按住左键预览 · 移动后查看拖动";
        previewStage.Invalidate();
        previewStage.Cursor = normalCursor ?? Cursors.Default;
    }

    private void StageMouseLeave(object sender, EventArgs args)
    {
        hoveringStage = false;
        mouseDownOnStage = false;
        localMotion = LocalMotion.Idle;
        motionTimer.Stop();
        playingButtonPreview = false;
        previewStage.SpecimenScale = 1.0;
        previewStage.ActivityText = "将鼠标移入此区域预览；离开后恢复系统指针";
        previewStage.ShowSpecimen = true;
        previewStage.Invalidate();
        previewStage.Cursor = Cursors.Default;
        previewStage.Capture = false;
    }

    private void StageMouseCaptureChanged(object sender, EventArgs args)
    {
        if (mouseDownOnStage && !previewStage.Capture) StageMouseLeave(sender, args);
    }

    private void StageLostFocus(object sender, EventArgs args)
    {
        if (mouseDownOnStage) StageMouseLeave(sender, args);
    }

    private void StageMouseDown(object sender, MouseEventArgs args)
    {
        if (args.Button != MouseButtons.Left || selectedRole.Ocr == 0 || selectedRole.IsAnimated || pressCursors == null) return;
        previewStage.Focus();
        hoveringStage = true;
        previewStage.ShowSpecimen = true;
        previewStage.Invalidate();
        mouseDownOnStage = true;
        previewStage.ActivityText = "按下 · 柔和缓入";
        previewStage.Capture = true;
        mouseDownPoint = args.Location;
        frameIndex = 0;
        localMotion = LocalMotion.Pressing;
        previewStage.Cursor = pressCursors[0];
        motionClock.Restart();
        motionTimer.Start();
    }

    private void StageMouseMove(object sender, MouseEventArgs args)
    {
        if (!previewStage.ClientRectangle.Contains(args.Location))
        {
            StageMouseLeave(sender, EventArgs.Empty);
            return;
        }
        if (!mouseDownOnStage || pressCursors == null) return;
        long dx = args.X - (long)mouseDownPoint.X, dy = args.Y - (long)mouseDownPoint.Y;
        if (dx * dx + dy * dy < 36) return;
        if (localMotion == LocalMotion.Dragging) return;
        dragStartFrame = frameIndex;
        double closestScale = double.MaxValue;
        for (int i = 0; i < pressCursors.Length; i++)
        {
            double scale = 1.0 - 0.14 * Smooth(i / (double)(pressCursors.Length - 1));
            double distance = Math.Abs(scale - 0.92);
            if (distance < closestScale) { closestScale = distance; dragTargetFrame = i; }
        }
        localMotion = LocalMotion.Dragging;
        previewStage.ActivityText = "拖动 · 仅限此区域";
        previewStage.Invalidate();
        motionClock.Restart();
        motionTimer.Start();
    }

    private void StageMouseUp(object sender, MouseEventArgs args)
    {
        if (args.Button != MouseButtons.Left || !mouseDownOnStage || pressCursors == null) return;
        mouseDownOnStage = false;
        previewStage.Capture = false;
        releaseFrame = frameIndex;
        localMotion = LocalMotion.Releasing;
        previewStage.ActivityText = "释放 · 柔和缓出";
        previewStage.Invalidate();
        motionClock.Restart();
        motionTimer.Start();
    }

    private void AnimateLocalPreview(object sender, EventArgs args)
    {
        if ((!hoveringStage && !playingButtonPreview) || pressCursors == null)
        {
            motionTimer.Stop();
            return;
        }
        double elapsed = motionClock.Elapsed.TotalMilliseconds;
        if (localMotion == LocalMotion.Pressing)
        {
            double progress = Math.Min(1.0, elapsed / 132.0);
            frameIndex = (int)Math.Round(Smooth(progress) * (pressCursors.Length - 1));
            if (hoveringStage) previewStage.Cursor = pressCursors[frameIndex];
            if (playingButtonPreview || hoveringStage)
            {
                previewStage.SpecimenScale = 1.0 - 0.14 * Smooth(progress);
                previewStage.Invalidate();
            }
            if (progress >= 1.0)
            {
                if (playingButtonPreview)
                {
                    releaseFrame = pressCursors.Length - 1;
                    localMotion = LocalMotion.Releasing;
                    motionClock.Restart();
                }
                else
                {
                    localMotion = LocalMotion.Holding;
                    motionTimer.Stop();
                    previewStage.ActivityText = "按住 · 松开查看缓出";
                    previewStage.Invalidate();
                }
            }
        }
        else if (localMotion == LocalMotion.Dragging)
        {
            double progress = Math.Min(1.0, elapsed / 100.0);
            frameIndex = (int)Math.Round(dragStartFrame + (dragTargetFrame - dragStartFrame) * Smooth(progress));
            if (hoveringStage) previewStage.Cursor = pressCursors[frameIndex];
            previewStage.SpecimenScale = 1.0 - 0.14 * Smooth(frameIndex / (double)(pressCursors.Length - 1));
            previewStage.Invalidate();
            if (progress >= 1.0) motionTimer.Stop();
        }
        else if (localMotion == LocalMotion.Releasing)
        {
            double progress = Math.Min(1.0, elapsed / 148.0);
            frameIndex = (int)Math.Round(releaseFrame * (1.0 - Smooth(progress)));
            if (hoveringStage) previewStage.Cursor = pressCursors[Math.Max(0, Math.Min(pressCursors.Length - 1, frameIndex))];
            if (playingButtonPreview || hoveringStage)
            {
                previewStage.SpecimenScale = 1.0 - 0.14 * (1.0 - Smooth(progress));
                previewStage.Invalidate();
            }
            if (progress >= 1.0)
            {
                frameIndex = 0;
                localMotion = LocalMotion.Idle;
                motionTimer.Stop();
                if (hoveringStage) previewStage.Cursor = normalCursor ?? Cursors.Default;
                if (hoveringStage) previewStage.ActivityText = "就绪 · 可再次预览";
                if (playingButtonPreview)
                {
                    playingButtonPreview = false;
                    previewStage.SpecimenScale = 1.0;
                    previewStage.Invalidate();
                }
            }
        }
    }

    private void PlayPreview(object sender, EventArgs args)
    {
        if (pressCursors == null)
        {
            statusLabel.Text = "点击动画帧准备中";
            return;
        }
        SetWorkspaceMode(true);
        playingButtonPreview = true;
        frameIndex = 0;
        localMotion = LocalMotion.Pressing;
        previewStage.SpecimenScale = 1.0;
        motionClock.Restart();
        motionTimer.Start();
    }

    private void Apply(object sender, EventArgs args)
    {
        ApplyAsync();
    }

    private void StartupChanged(object sender, EventArgs args)
    {
        if (changingStartup || IsApplying) return;
        bool previous = applied.Startup;
        try
        {
            updateStartup(startupCheck.Checked);
            staged.Startup = applied.Startup = startupCheck.Checked;
            statusLabel.Text = startupCheck.Checked ? "已开启登录启动" : "已关闭登录启动";
        }
        catch (Exception error)
        {
            changingStartup = true;
            startupCheck.Checked = previous;
            changingStartup = false;
            statusLabel.Text = "登录启动设置失败：" + error.Message;
        }
        tips.SetToolTip(statusLabel, statusLabel.Text);
        UpdateSystemState();
    }

    private async void ApplyAsync()
    {
        if (IsApplying || applyProfile == null) return;
        if (ContrastRatio(fillColor, edgeColor) < 3.0
            && MessageBox.Show(this, "主体与边缘的对比度为 " + ContrastRatio(fillColor, edgeColor).ToString("0.0")
                + " : 1，系统鼠标可能不够清晰。仍要应用吗？", "对比度较低", MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        if (!SaveVectorDocument()) return;

        IsApplying = true;
        startupCheck.Enabled = false;
        applyButton.Enabled = false;
        restoreButton.Enabled = false;
        statusLabel.Text = "正在生成完整指针方案…";
        CursorPreferences settings = staged.Clone();
        settings.Fill = fillColor;
        settings.Edge = edgeColor;
        settings.Enabled = true;
        settings.Startup = startupCheck.Checked;
        settings.VectorFingerprint = vectorDocument.Fingerprint;
        try
        {
            string sourceRoot = AppDomain.CurrentDomain.BaseDirectory;
            VectorCursorRenderer renderer = vectorDocument.Renderer;
            string vectorFingerprint = vectorDocument.Fingerprint;
            vectorDocument.SaveVersionedSnapshot();
            await Task.Run(delegate
            {
                CursorAssetBuilder.BuildProfile(sourceRoot, settings.Fill, settings.Edge, settings.Geometry,
                    null, renderer, vectorFingerprint);
            });
            applyProfile(settings);
            staged.Enabled = true;
            staged.Startup = settings.Startup;
            staged.VectorFingerprint = settings.VectorFingerprint;
            applied = settings.Clone();
            appliedVectorFingerprint = vectorFingerprint;
            UpdateSystemState();
            statusLabel.Text = "已应用到 Windows";
            restoreButton.Enabled = true;
        }
        catch (Exception error)
        {
            statusLabel.Text = "应用失败";
            MessageBox.Show(this, error.Message, "方案没有应用", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            IsApplying = false;
            if (!IsDisposed) startupCheck.Enabled = true;
            if (!IsDisposed) applyButton.Enabled = true;
            if (!IsDisposed) restoreButton.Enabled = staged.Enabled;
        }
    }

    private void Restore(object sender, EventArgs args)
    {
        if (!staged.Enabled || applyProfile == null) return;
        if (MessageBox.Show(this, "恢复应用前的系统鼠标方案？", "恢复原鼠标", MessageBoxButtons.YesNo,
            MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        try
        {
            CursorPreferences settings = staged.Clone();
            settings.Fill = fillColor;
            settings.Edge = edgeColor;
            settings.Enabled = false;
            settings.Startup = startupCheck.Checked;
            applyProfile(settings);
            staged.Enabled = false;
            staged.Startup = settings.Startup;
            applied = settings.Clone();
            appliedVectorFingerprint = String.IsNullOrEmpty(settings.VectorFingerprint)
                ? vectorDocument.SourceFingerprint : settings.VectorFingerprint;
            UpdateSystemState();
            statusLabel.Text = "已恢复原系统方案";
            restoreButton.Enabled = false;
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "恢复没有完成", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void PreventCloseWhileApplying(object sender, FormClosingEventArgs args)
    {
        if (IsApplying) args.Cancel = true;
    }

    private Cursor CursorFromBytes(byte[] data)
    {
        return CreateLocalCursor(data, Math.Max(16, (int)Math.Round(32.0 * DeviceDpi / 96.0)));
    }

    internal static Cursor CreateLocalCursor(byte[] data, int size)
    {
        if (data == null || data.Length < 22 || BitConverter.ToUInt16(data, 2) != 2)
            throw new InvalidDataException("本地指针资源不是 CUR 文件。");
        int count = BitConverter.ToUInt16(data, 4), selected = -1, distance = Int32.MaxValue;
        if (count == 0 || 6L + 16L * count > data.Length) throw new InvalidDataException("本地指针目录不完整。");
        for (int i = 0; i < count; i++)
        {
            int entry = 6 + i * 16, width = data[entry] == 0 ? 256 : data[entry];
            int difference = width >= size ? width - size : 256 + size - width;
            if (difference < distance) { selected = entry; distance = difference; }
        }
        uint length = BitConverter.ToUInt32(data, selected + 8), offset = BitConverter.ToUInt32(data, selected + 12);
        if (length > Int32.MaxValue - 4 || (ulong)offset + length > (ulong)data.Length)
            throw new InvalidDataException("本地指针图像不完整。");
        // Native cursor resources start with two WORD hotspots, followed by the DIB.
        // Avoid the OLE picture loader used by Cursor(Stream), which loses color/alpha.
        byte[] resource = new byte[(int)length + 4];
        Buffer.BlockCopy(data, selected + 4, resource, 0, 4);
        Buffer.BlockCopy(data, (int)offset, resource, 4, (int)length);
        IntPtr handle = CreateIconFromResourceEx(resource, (uint)resource.Length, false, 0x00030000, size, size, 0);
        if (handle == IntPtr.Zero) throw new InvalidOperationException("Windows 无法载入本地指针。错误代码：" + Marshal.GetLastWin32Error());
        try
        {
            Cursor cursor = new Cursor(handle);
            ownedLocalCursors.Add(cursor, handle);
            return cursor;
        }
        catch { DestroyCursor(handle); throw; }
    }

    internal static void DisposeLocalCursor(Cursor cursor)
    {
        if (cursor == null) return;
        IntPtr handle;
        bool owned = ownedLocalCursors.TryGetValue(cursor, out handle);
        if (owned) ownedLocalCursors.Remove(cursor);
        cursor.Dispose();
        if (owned) DestroyCursor(handle);
    }

    internal static Cursor[] ConvertCursorFrames(byte[][] frames, Func<byte[], Cursor> createCursor)
    {
        var converted = new Cursor[frames.Length];
        try
        {
            for (int i = 0; i < frames.Length; i++) converted[i] = createCursor(frames[i]);
            return converted;
        }
        catch
        {
            foreach (Cursor cursor in converted)
                if (cursor != null) DisposeLocalCursor(cursor);
            throw;
        }
    }

    private static Cursor CursorFromAnimationBytes(byte[] data)
    {
        string path = Path.Combine(Path.GetTempPath(), "PointerPreview-" + Guid.NewGuid().ToString("N") + ".ani");
        IntPtr handle = IntPtr.Zero;
        try
        {
            File.WriteAllBytes(path, data);
            handle = LoadImage(IntPtr.Zero, path, 2, 0, 0, 0x40 | 0x10);
            if (handle == IntPtr.Zero)
                throw new InvalidOperationException("Windows 无法载入本地系统动画指针。错误代码：" + Marshal.GetLastWin32Error());
            var cursor = new Cursor(handle);
            ownedLocalCursors.Add(cursor, handle);
            handle = IntPtr.Zero;
            return cursor;
        }
        finally
        {
            if (handle != IntPtr.Zero) DestroyCursor(handle);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private void ReplaceNormalCursor(Cursor next)
    {
        if (hoveringStage) previewStage.Cursor = Cursors.Default;
        if (normalCursor != null) DisposeLocalCursor(normalCursor);
        normalCursor = next;
    }

    private void ReleasePressCursors()
    {
        if (pressCursors != null)
        {
            for (int i = 0; i < pressCursors.Length; i++) if (pressCursors[i] != null) DisposeLocalCursor(pressCursors[i]);
            pressCursors = null;
        }
    }

    private void ReleaseCursorSet()
    {
        previewStage.Cursor = Cursors.Default;
        ReleasePressCursors();
        if (normalCursor != null) { DisposeLocalCursor(normalCursor); normalCursor = null; }
    }

    internal static double ContrastRatio(Color first, Color second)
    {
        double firstLuminance = RelativeLuminance(first), secondLuminance = RelativeLuminance(second);
        double lighter = Math.Max(firstLuminance, secondLuminance), darker = Math.Min(firstLuminance, secondLuminance);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double RelativeLuminance(Color color)
    {
        return 0.2126 * Linear(color.R / 255.0) + 0.7152 * Linear(color.G / 255.0) + 0.0722 * Linear(color.B / 255.0);
    }

    private static double Linear(double value) { return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4); }
    private static double Smooth(double value) { double t = Math.Max(0, Math.Min(1, value)); return t * t * (3 - 2 * t); }
    private static decimal BoundedDecimal(double value, decimal min, decimal max) { decimal result = (decimal)value; return Math.Max(min, Math.Min(max, result)); }
    private static string ToHex(Color color) { return "#" + color.R.ToString("X2") + color.G.ToString("X2") + color.B.ToString("X2"); }

    private static CursorRoleDefinition FindRole(string name)
    {
        for (int i = 0; i < PointerRoles.Length; i++)
            if (String.Equals(PointerRoles[i].Name, name, StringComparison.Ordinal)) return PointerRoles[i];
        return null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            requestedFrames++;
            if (motionTimer != null) motionTimer.Dispose();
            if (frameBuildDebounce != null) frameBuildDebounce.Dispose();
            ReleaseCursorSet();
            if (specimen != null) { specimen.Dispose(); specimen = null; }
            if (nativeSpecimen != null) { nativeSpecimen.Dispose(); nativeSpecimen = null; }
            foreach (RoleEntry entry in roleEntries) if (entry.Button.Image != null) { entry.Button.Image.Dispose(); entry.Button.Image = null; }
            foreach (Button button in presetButtons) if (button.Image != null) { button.Image.Dispose(); button.Image = null; }
            if (brandMarkImage != null) { brandMarkImage.Dispose(); brandMarkImage = null; }
            tips.Dispose();
        }
        base.Dispose(disposing);
        if (disposing && ownedWindowIcon != null)
        {
            ownedWindowIcon.Dispose();
            ownedWindowIcon = null;
        }
    }

    private sealed class PreviewStage : Panel
    {
        public Image Specimen { get; set; }
        public Image NativeSpecimen { get; set; }
        public double SpecimenScale { get; set; }
        public bool ShowSpecimen { get; set; }
        public string ActivityText { get; set; }

        public PreviewStage()
        {
            SetStyle(ControlStyles.Selectable, true);
            BackColor = Color.FromArgb(15, 17, 20);
            BorderStyle = BorderStyle.FixedSingle;
            DoubleBuffered = true;
            ResizeRedraw = true;
            TabStop = true;
            Cursor = Cursors.Default;
            SpecimenScale = 1.0;
            ShowSpecimen = true;
            ActivityText = "将鼠标移入此区域预览；离开后恢复系统指针";
        }

        protected override bool IsInputKey(Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            return key == Keys.Enter || key == Keys.Space || base.IsInputKey(keyData);
        }

        protected override void OnGotFocus(EventArgs args)
        {
            base.OnGotFocus(args);
            Invalidate();
        }

        protected override void OnLostFocus(EventArgs args)
        {
            base.OnLostFocus(args);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs args)
        {
            base.OnPaint(args);
            Graphics graphics = args.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.Clear(Color.FromArgb(15, 17, 20));
            using (var border = new Pen(Color.FromArgb(48, 55, 64)))
                graphics.DrawRectangle(border, 0, 0, Math.Max(0, ClientSize.Width - 1), Math.Max(0, ClientSize.Height - 1));
            float dpiScale = DeviceDpi > 0 ? DeviceDpi / 96F : 1F;
            int inset = (int)Math.Round(18F * dpiScale);
            int strip = (int)Math.Round(44F * dpiScale);
            int half = ClientSize.Width / 2;
            using (var font = new Font("Segoe UI", 9F))
            {
                TextRenderer.DrawText(graphics, ActivityText ?? String.Empty, font,
                    new Rectangle(inset, 0, Math.Max(1, ClientSize.Width - inset - 130), strip), SecondaryText,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
                TextRenderer.DrawText(graphics, "局部预览", font,
                    new Rectangle(ClientSize.Width - 110, 0, 90, strip), SecondaryText,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
                using (var light = new SolidBrush(Color.FromArgb(232, 238, 245)))
                    graphics.FillRectangle(light, half, strip, ClientSize.Width - half - 1, Math.Max(0, ClientSize.Height - strip - 1));
                using (var line = new Pen(Hairline))
                {
                    graphics.DrawLine(line, 0, strip, ClientSize.Width, strip);
                    graphics.DrawLine(line, half, strip, half, ClientSize.Height);
                }
                using (var darkText = new SolidBrush(SecondaryText))
                using (var lightText = new SolidBrush(Color.FromArgb(62, 74, 88)))
                {
                    graphics.DrawString("深色背景", font, darkText, inset, strip + inset);
                    graphics.DrawString("浅色背景", font, lightText, half + inset, strip + inset);
                }
            }
            if (Focused && ClientSize.Width > 10 && ClientSize.Height > 10)
            {
                using (var outer = new Pen(Hairline))
                using (var inner = new Pen(SelectedOutline))
                {
                    graphics.DrawRectangle(outer, 3, 3, ClientSize.Width - 7, ClientSize.Height - 7);
                    graphics.DrawRectangle(inner, 4, 4, ClientSize.Width - 9, ClientSize.Height - 9);
                }
            }
            if (Specimen == null || !ShowSpecimen) return;
            int maximumSize = (int)Math.Round(Math.Min(160F * dpiScale, Math.Min(half - 2 * inset, ClientSize.Height - 3 * strip)));
            int centerY = strip + (ClientSize.Height - strip) / 2;
            int nativeY = ClientSize.Height - strip * 2;
            if (NativeSpecimen != null && centerY + maximumSize / 2 + strip + inset / 2 > nativeY)
            {
                int specimenTop = strip + 2 * inset;
                maximumSize = Math.Min(maximumSize, nativeY - specimenTop - strip * 3 / 2 - inset / 2);
                centerY = specimenTop + maximumSize / 2 + strip / 2;
            }
            int size = (int)Math.Round(maximumSize * SpecimenScale);
            if (size < 24) return;
            using (var font = new Font("Segoe UI", 8.5F))
            for (int i = 0; i < 2; i++)
            {
                int centerX = half / 2 + i * half;
                graphics.DrawImage(Specimen, new Rectangle(centerX - size / 2, centerY - size / 2 - strip / 2, size, size));
                Color text = i == 0 ? SecondaryText : Color.FromArgb(62, 74, 88);
                TextRenderer.DrawText(graphics, "放大预览", font,
                    new Rectangle(i * half, centerY + size / 2, half, strip), text,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                if (NativeSpecimen != null)
                {
                    graphics.DrawImageUnscaled(NativeSpecimen, centerX - NativeSpecimen.Width / 2, nativeY);
                    TextRenderer.DrawText(graphics, "原始尺寸", font,
                        new Rectangle(i * half, ClientSize.Height - strip, half, strip - 8), text,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                }
            }
        }
    }
}

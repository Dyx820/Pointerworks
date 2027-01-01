using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

// Geometry is loaded from cursor-vectors.json; color is supplied by the caller.
public sealed class VectorCursorRenderer
{
    private const int Supersample = 4;
    private readonly int canvas;
    private readonly int[] sizes;
    private readonly Dictionary<string, object> catalog;
    private readonly Dictionary<string, object> components;
    private readonly Dictionary<string, object> roleByName;
    private readonly Dictionary<string, object> roleStyles;
    private readonly Dictionary<string, object> componentStyles;
    private readonly Dictionary<string, object> treatmentHandlers;
    private string referenceImagePath;
    private string sourceShapeFingerprint;
    private HashSet<string> sourceShapeRoles;
    private Dictionary<string, Tuple<string, string>> originalAssetBindings;
    internal Tuple<string, string> OriginalReferenceBinding { get; private set; }

    public VectorCursorRenderer(string vectorJsonPath, string styleJsonPath)
        : this(File.ReadAllText(vectorJsonPath), File.ReadAllText(styleJsonPath), true)
    {
        referenceImagePath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(vectorJsonPath)), "codex-original-cursor.png");
    }

    internal static VectorCursorRenderer FromJson(string vectorJson, string styleJson)
    {
        return new VectorCursorRenderer(vectorJson, styleJson, true);
    }

    internal static VectorCursorRenderer FromJson(string vectorJson, string styleJson, string arrowReferencePath)
    {
        VectorCursorRenderer renderer = FromJson(vectorJson, styleJson);
        renderer.referenceImagePath = arrowReferencePath;
        return renderer;
    }

    internal static VectorCursorRenderer FromJson(string vectorJson, string styleJson, string arrowReferencePath,
        string sourceFingerprint, IEnumerable<string> unchangedRoles)
    {
        VectorCursorRenderer renderer = FromJson(vectorJson, styleJson, arrowReferencePath);
        renderer.sourceShapeFingerprint = sourceFingerprint;
        renderer.sourceShapeRoles = new HashSet<string>(unchangedRoles, StringComparer.OrdinalIgnoreCase);
        return renderer;
    }

    internal bool MatchesSourceShape(string role, string sourceFingerprint)
    {
        return sourceShapeRoles != null && !String.IsNullOrEmpty(sourceFingerprint)
            && String.Equals(sourceShapeFingerprint, sourceFingerprint, StringComparison.OrdinalIgnoreCase)
            && sourceShapeRoles.Contains(role);
    }

    internal void BindOriginalAssets(IDictionary<string, Tuple<string, string>> assets, Tuple<string, string> reference = null)
    {
        originalAssetBindings = new Dictionary<string, Tuple<string, string>>(assets, StringComparer.OrdinalIgnoreCase);
        OriginalReferenceBinding = reference;
    }

    internal Tuple<string, string> OriginalAssetBinding(string role)
    {
        Tuple<string, string> binding;
        return originalAssetBindings != null && sourceShapeRoles != null && sourceShapeRoles.Contains(role)
            && originalAssetBindings.TryGetValue(role, out binding) ? binding : null;
    }

    internal static string ResourceFingerprint(string sourceRoot)
    {
        return ResourceFingerprint(ReadResourceHashes(sourceRoot));
    }

    internal static Dictionary<string, string> ReadResourceHashes(string sourceRoot)
    {
        string root = Path.GetFullPath(sourceRoot);
        string prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var files = new List<string>(Directory.GetFiles(Path.Combine(root, "cursors"), "*", SearchOption.AllDirectories));
        foreach (string name in new[] { "cursor-vectors.json", "cursor-render-styles.json", "codex-original-cursor.png" })
        {
            string path = Path.Combine(root, "source", name);
            if (File.Exists(path)) files.Add(path);
        }
        files.Sort(StringComparer.Ordinal);
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        using (SHA256 hash = SHA256.Create())
        {
            foreach (string file in files)
                hashes.Add(file.Substring(prefix.Length), BitConverter.ToString(hash.ComputeHash(File.ReadAllBytes(file))).Replace("-", String.Empty).ToLowerInvariant());
        }
        return hashes;
    }

    internal static string ResourceFingerprint(IDictionary<string, string> hashes)
    {
        var canonical = new StringBuilder();
        foreach (string path in hashes.Keys.OrderBy(key => key, StringComparer.Ordinal))
            canonical.Append(path).Append('\0').Append(hashes[path]).Append('\n');
        using (SHA256 hash = SHA256.Create())
            return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(canonical.ToString()))).Replace("-", String.Empty).ToLowerInvariant();
    }

    private VectorCursorRenderer(string vectorJson, string styleJson, bool content)
    {
        var serializer = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024 };
        catalog = AsDictionary(serializer.DeserializeObject(vectorJson));
        Dictionary<string, object> styles = AsDictionary(serializer.DeserializeObject(styleJson));
        canvas = Number(catalog["canvas"]);
        sizes = Array(catalog["sizes"]).Select(Number).ToArray();
        components = AsDictionary(catalog["components"]);
        roleStyles = AsDictionary(styles["roles"]);
        componentStyles = AsDictionary(styles["components"]);
        treatmentHandlers = AsDictionary(styles["treatments"]);
        roleByName = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (object value in Array(catalog["roles"]))
        {
            Dictionary<string, object> role = AsDictionary(value);
            string name = Text(role["name"]);
            if (roleByName.ContainsKey(name)) throw new InvalidDataException("Duplicate cursor role: " + name);
            roleByName.Add(name, value);
        }
        ValidateCatalog();
    }

    public int RoleCount { get { return roleByName.Count; } }
    public int[] SupportedSizes { get { return (int[])sizes.Clone(); } }

    internal void DrawPreview(Graphics graphics, string name, Color fill, Color edge,
        RectangleF bounds, CursorGeometrySettings geometry)
    {
        Dictionary<string, object> role = GetRole(name);
        if (geometry == null) geometry = CursorGeometrySettings.ForRole(name);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        GraphicsState state = graphics.Save();
        try
        {
            graphics.TranslateTransform(bounds.Left, bounds.Top);
            graphics.SetClip(new RectangleF(0, 0, bounds.Width, bounds.Height), CombineMode.Intersect);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            double factor = Math.Min(bounds.Width, bounds.Height) / canvas;
            DrawLayers(graphics, Array(role["layers"]), Array(roleStyles[Text(role["name"])]),
                fill, edge, Numbers(role["scaleOrigin"]), geometry.Scale,
                OptionalNumber(role, "rotation", 0) + geometry.RotationDegrees,
                geometry.StrokeScale, factor, 0, 0, Text(role["name"]));
        }
        finally { graphics.Restore(state); }
    }

    public Bitmap Render(string name, Color fill, Color edge, int size, double scale, int phase)
    {
        return Render(name, fill, edge, size, scale, phase, null);
    }

    internal Bitmap Render(string name, Color fill, Color edge, int size, double scale, int phase, CursorGeometrySettings geometry)
    {
        if (System.Array.IndexOf(sizes, size) < 0) throw new ArgumentOutOfRangeException("size");
        return RenderCore(name, fill, edge, size, scale, phase, geometry);
    }

    internal Bitmap RenderPreview(string name, Color fill, Color edge, int size, double scale, int phase, CursorGeometrySettings geometry)
    {
        if (size < 1 || size > 256) throw new ArgumentOutOfRangeException("size");
        return RenderCore(name, fill, edge, size, scale, phase, geometry);
    }

    private Bitmap RenderCore(string name, Color fill, Color edge, int size, double scale, int phase, CursorGeometrySettings geometry)
    {
        if (!roleByName.ContainsKey(name)) throw new ArgumentException("Unknown cursor role: " + name, "name");
        Dictionary<string, object> role = AsDictionary(roleByName[name]);
        if (geometry == null) geometry = CursorGeometrySettings.ForRole(name);
        int highSize = checked(size * Supersample);
        double factor = highSize / (double)canvas;
        double[] origin = Numbers(role["scaleOrigin"]);
        double rotation = OptionalNumber(role, "rotation", 0) + geometry.RotationDegrees;
        double effectiveScale = scale * geometry.Scale;
        Bitmap high = new Bitmap(highSize, highSize, PixelFormat.Format32bppArgb);
        try
        {
            using (Graphics graphics = Graphics.FromImage(high))
            {
                graphics.Clear(Color.Transparent);
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.CompositingQuality = CompositingQuality.HighQuality;
                string roleName = Text(role["name"]);
                if (roleName.Equals("Arrow", StringComparison.OrdinalIgnoreCase) && IsDefaultArrowGeometry(geometry) && phase == 0
                    && (OriginalReferenceBinding != null || File.Exists(referenceImagePath)))
                    DrawArrowReference(graphics, fill, edge, origin, effectiveScale, rotation, factor);
                else
                    DrawLayers(graphics, Array(role["layers"]), Array(roleStyles[roleName]),
                        fill, edge, origin, effectiveScale, rotation, geometry.StrokeScale, factor, phase, 0, roleName);
            }
            var result = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(result))
            {
                graphics.Clear(Color.Transparent);
                graphics.CompositingMode = CompositingMode.SourceCopy;
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.DrawImage(high, new Rectangle(0, 0, size, size), 0, 0, highSize, highSize, GraphicsUnit.Pixel);
            }
            return result;
        }
        finally { high.Dispose(); }
    }

    private static bool IsDefaultArrowGeometry(CursorGeometrySettings geometry)
    {
        return geometry.Scale == 1.0 && geometry.RotationDegrees == 0.0 && geometry.StrokeScale == 1.0;
    }

    private void DrawArrowReference(Graphics graphics, Color fill, Color edge, double[] origin,
        double scale, double rotation, double factor)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(referenceImagePath); }
        catch (IOException error)
        {
            if (OriginalReferenceBinding == null) throw;
            throw new InvalidDataException("旧版鼠标参考资源缺失或损坏，未更改系统鼠标。请重新解压完整文件夹。", error);
        }
        if (OriginalReferenceBinding != null)
            using (SHA256 hash = SHA256.Create())
                if (BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", String.Empty).ToLowerInvariant() != OriginalReferenceBinding.Item2)
                    throw new InvalidDataException("旧版鼠标参考资源已变化，未更改系统鼠标。请重新解压完整文件夹。");
        using (var stream = new MemoryStream(bytes))
        using (var source = new Bitmap(stream))
        {
            RecolorReference(source, fill, edge);
            PointF[] corners = {
                Transform(new PointF(0, 0), origin, scale, rotation, factor),
                Transform(new PointF(23, 0), origin, scale, rotation, factor),
                Transform(new PointF(0, 24), origin, scale, rotation, factor)
            };
            graphics.DrawImage(source, corners, new RectangleF(0, 0, source.Width, source.Height), GraphicsUnit.Pixel);
        }
    }

    private static void RecolorReference(Bitmap bitmap, Color fill, Color edge)
    {
        for (int y = 0; y < bitmap.Height; y++) for (int x = 0; x < bitmap.Width; x++)
        {
            Color pixel = bitmap.GetPixel(x, y);
            int tone = pixel.R;
            int r = fill.R + (edge.R - fill.R) * tone / 255;
            int g = fill.G + (edge.G - fill.G) * tone / 255;
            int b = fill.B + (edge.B - fill.B) * tone / 255;
            bitmap.SetPixel(x, y, Color.FromArgb(pixel.A, r, g, b));
        }
    }

    public byte[] CreateCursor(string name, Color fill, Color edge, double scale, int phase)
    {
        return CreateCursor(name, fill, edge, scale, phase, null);
    }

    internal byte[] CreateCursor(string name, Color fill, Color edge, double scale, int phase, CursorGeometrySettings geometry)
    {
        Dictionary<string, object> role = GetRole(name);
        if (geometry == null) geometry = CursorGeometrySettings.ForRole(name);
        var images = new List<byte[]>();
        foreach (int size in sizes)
        {
            using (Bitmap bitmap = Render(name, fill, edge, size, scale, phase, geometry)) images.Add(Dib(bitmap));
        }
        double[] hotspot = Numbers(role["hotspot"]);
        if (geometry.HotspotOverride) { hotspot[0] = geometry.HotspotX; hotspot[1] = geometry.HotspotY; }
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write((ushort)0); writer.Write((ushort)2); writer.Write((ushort)images.Count);
            uint offset = checked((uint)(6 + images.Count * 16));
            for (int i = 0; i < images.Count; i++)
            {
                int size = sizes[i];
                writer.Write((byte)(size == 256 ? 0 : size)); writer.Write((byte)(size == 256 ? 0 : size));
                writer.Write((byte)0); writer.Write((byte)0);
                writer.Write(Hotspot(hotspot[0], size)); writer.Write(Hotspot(hotspot[1], size));
                writer.Write((uint)images[i].Length); writer.Write(offset);
                offset = checked(offset + (uint)images[i].Length);
            }
            foreach (byte[] image in images) writer.Write(image);
            return stream.ToArray();
        }
    }

    public void WriteSet(string outputRoot, Color fill, Color edge)
    {
        WriteSet(outputRoot, fill, edge, null);
    }

    internal void WriteSet(string outputRoot, Color fill, Color edge, IDictionary<string, CursorGeometrySettings> geometryByRole)
    {
        string cursors = Path.Combine(outputRoot, "cursors");
        Directory.CreateDirectory(cursors);
        Dictionary<string, object> systemAnimation = AsDictionary(AsDictionary(catalog["animation"])["systemAnimation"]);

        foreach (object item in Array(catalog["roles"]))
        {
            Dictionary<string, object> role = AsDictionary(item);
            string name = Text(role["name"]), file = Text(role["file"]), motion = Text(role["motion"]);
            CursorGeometrySettings geometry = GeometryFor(name, geometryByRole);
            string output = Path.Combine(cursors, file);
            if (motion == "systemAnimation")
                File.WriteAllBytes(output, CreateAnimation(name, fill, edge,
                    Number(systemAnimation["frameCount"]), Number(systemAnimation["rate"]), geometry));
            else
                File.WriteAllBytes(output, CreateCursor(name, fill, edge, 1, 0, geometry));
        }
    }

    public byte[] CreateAnimation(string name, Color fill, Color edge, int frameCount, int rate)
    {
        return CreateAnimation(name, fill, edge, frameCount, rate, null);
    }

    internal byte[] CreateSystemAnimation(string name, Color fill, Color edge, CursorGeometrySettings geometry)
    {
        Dictionary<string, object> animation = AsDictionary(AsDictionary(catalog["animation"])["systemAnimation"]);
        return CreateAnimation(name, fill, edge, Number(animation["frameCount"]), Number(animation["rate"]), geometry);
    }

    internal byte[] CreateAnimation(string name, Color fill, Color edge, int frameCount, int rate, CursorGeometrySettings geometry)
    {
        if (frameCount < 1 || rate < 1) throw new ArgumentOutOfRangeException("frameCount");
        var frameData = new List<byte[]>();
        for (int frame = 0; frame < frameCount; frame++)
            frameData.Add(CreateCursor(name, fill, edge, 1, frame, geometry));

        byte[] anih;
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(36); writer.Write(frameCount); writer.Write(frameCount);
            writer.Write(canvas); writer.Write(canvas); writer.Write(32); writer.Write(1);
            writer.Write(rate); writer.Write(1);
            anih = Chunk("anih", stream.ToArray());
        }
        byte[] rates = new byte[frameCount * 4];
        Buffer.BlockCopy(UInt32Array(Enumerable.Repeat((uint)rate, frameCount)), 0, rates, 0, rates.Length);
        byte[] rateChunk = Chunk("rate", rates);
        using (var frameList = new MemoryStream())
        using (var frameWriter = new BinaryWriter(frameList))
        {
            frameWriter.Write(EncodingAscii("fram"));
            foreach (byte[] cursor in frameData) frameWriter.Write(Chunk("icon", cursor));
            byte[] list = Chunk("LIST", frameList.ToArray());
            using (var body = new MemoryStream())
            using (var writer = new BinaryWriter(body))
            {
                writer.Write(anih); writer.Write(rateChunk); writer.Write(list);
                byte[] payload = body.ToArray();
                using (var output = new MemoryStream())
                using (var result = new BinaryWriter(output))
                {
                    result.Write(EncodingAscii("RIFF")); result.Write(payload.Length + 4);
                    result.Write(EncodingAscii("ACON")); result.Write(payload);
                    return output.ToArray();
                }
            }
        }
    }

    private void DrawLayers(Graphics graphics, object[] layers, object[] treatments, Color fill, Color edge,
        double[] origin, double scale, double rotation, double strokeScale, double factor, int phase, int depth,
        string layerPrefix)
    {
        if (depth > 8) throw new InvalidDataException("Vector component reference depth exceeded.");
        if (treatments.Length > layers.Length) throw new InvalidDataException("Vector style count mismatch.");
        for (int i = 0; i < layers.Length; i++)
        {
            Dictionary<string, object> layer = AsDictionary(layers[i]);
            string layerId = layer.ContainsKey("editorId") ? layerPrefix + "/custom-" + Text(layer["editorId"]) : layerPrefix + "/layer" + i;
            if (!IsLayerVisible(layerId)) continue;
            if (layer.ContainsKey("use"))
            {
                string name = Text(layer["use"]);
                object rotationValue;
                double childRotation = rotation + (layer.TryGetValue("rotation", out rotationValue) ? Numeric(rotationValue) : 0);
                DrawLayers(graphics, Array(components[name]), Array(componentStyles[name]), fill, edge,
                    origin, scale, childRotation, strokeScale, factor, phase, depth + 1,
                    layerId + "/component-" + name);
                continue;
            }
            string treatmentName;
            if (layer.ContainsKey("editorId")) treatmentName = "surface";
            else if (i < treatments.Length) treatmentName = Text(treatments[i]);
            else throw new InvalidDataException("An unstyled vector layer must be a custom primitive.");
            DrawPrimitive(graphics, layer, Text(treatmentHandlers[treatmentName]), fill, edge,
                origin, scale, rotation, strokeScale, factor, phase);
        }
    }

    private bool IsLayerVisible(string layerId)
    {
        object editorValue, layersValue, metadataValue, visibleValue;
        if (!catalog.TryGetValue("editor", out editorValue)) return true;
        Dictionary<string, object> editor = AsDictionary(editorValue);
        if (!editor.TryGetValue("layers", out layersValue)) return true;
        Dictionary<string, object> layerMetadata = AsDictionary(layersValue);
        if (!layerMetadata.TryGetValue(layerId, out metadataValue)) return true;
        Dictionary<string, object> metadata = AsDictionary(metadataValue);
        if (!metadata.TryGetValue("visible", out visibleValue)) return true;
        return Convert.ToBoolean(visibleValue, CultureInfo.InvariantCulture);
    }

    private void DrawPrimitive(Graphics graphics, Dictionary<string, object> layer, string treatment,
        Color fill, Color edge, double[] origin, double scale, double rotation, double strokeScale, double factor, int phase)
    {
        string kind = Text(layer["kind"]);
        double unit = scale * factor;
        float width = (float)(OptionalNumber(layer, "strokeWidth", OptionalNumber(layer, "width", 1)) * unit * strokeScale);
        Color bodyColor = treatment == "body" || treatment == "bodyWithEdgeStroke" ? fill : edge;

        if (kind == "spinner")
        {
            double[] center = Numbers(layer["center"]);
            int count = Number(layer["count"]);
            double inner = Numeric(layer["innerRadius"]) * unit;
            double outer = Numeric(layer["outerRadius"]) * unit;
            int alphaStart = Number(layer["alphaStart"]), alphaEnd = Number(layer["alphaEnd"]);
            PointF centerPoint = Transform(center, origin, scale, rotation, factor);
            for (int i = 0; i < count; i++)
            {
                double angle = 2 * Math.PI * ((i + phase) / (double)count);
                PointF first = new PointF((float)(centerPoint.X + Math.Cos(angle) * inner), (float)(centerPoint.Y + Math.Sin(angle) * inner));
                PointF second = new PointF((float)(centerPoint.X + Math.Cos(angle) * outer), (float)(centerPoint.Y + Math.Sin(angle) * outer));
                int alpha = (int)Math.Round(alphaStart + (alphaEnd - alphaStart) * ((i + 1.0) / count));
                using (var pen = MakePen(Color.FromArgb(alpha, edge), width, "round")) graphics.DrawLine(pen, first, second);
            }
            return;
        }

        if (kind == "ellipse")
        {
            double[] bounds = Numbers(layer["bounds"]);
            PointF first = Transform(new[] { bounds[0], bounds[1] }, origin, scale, rotation, factor);
            PointF second = Transform(new[] { bounds[2], bounds[3] }, origin, scale, rotation, factor);
            RectangleF rectangle = Rect(first, second);
            using (var brush = new SolidBrush(bodyColor)) graphics.FillEllipse(brush, rectangle);
            if (treatment == "bodyWithEdgeStroke")
                using (var pen = MakePen(edge, width, OptionalText(layer, "lineCap", "round"))) graphics.DrawEllipse(pen, rectangle);
            return;
        }

        if (kind == "path" && OptionalNumber(layer, "cornerRadius", 0) <= 0)
        {
            DrawCurvePath(graphics, Array(layer["commands"]), treatment, fill, edge,
                origin, scale, rotation, factor, width, unit, OptionalText(layer, "lineCap", "round"));
            return;
        }

        List<PathSegment> segments;
        if (kind == "line") segments = new List<PathSegment> { new PathSegment(Points(layer["points"]), false) };
        else if (kind == "polygon") segments = new List<PathSegment> { new PathSegment(RoundCorners(Points(layer["points"]), OptionalNumber(layer, "cornerRadius", 0)), true) };
        else if (kind == "path") segments = FlattenPath(Array(layer["commands"]));
        else throw new InvalidDataException("Unsupported vector primitive: " + kind);

        foreach (PathSegment segment in segments)
        {
            List<PointF> sourcePoints = segment.Points;
            if (segment.Closed && layer.ContainsKey("cornerRadius"))
                sourcePoints = RoundCorners(sourcePoints, Numeric(layer["cornerRadius"]));
            PointF[] points = sourcePoints.Select(point => Transform(point, origin, scale, rotation, factor)).ToArray();
            if (points.Length < 2) continue;
            bool closed = segment.Closed;
            string lineCap = OptionalText(layer, "lineCap", "round");

            if ((treatment == "body" || treatment == "edge") && closed)
            {
                using (var brush = new SolidBrush(treatment == "body" ? fill : edge)) graphics.FillPolygon(brush, points);
            }
            else if (treatment == "bodyWithEdgeStroke" && closed)
            {
                using (var brush = new SolidBrush(fill)) graphics.FillPolygon(brush, points);
                using (var pen = MakePen(edge, width, lineCap)) graphics.DrawPolygon(pen, points);
            }
            else if (treatment == "bodyWithEdgeStroke")
            {
                using (var pen = MakePen(edge, width + (float)(2 * unit), lineCap)) DrawStroke(graphics, pen, points, false);
                using (var pen = MakePen(fill, width, lineCap)) DrawStroke(graphics, pen, points, false);
            }
            else if (treatment == "edgeOutlineWithBodyCore")
            {
                using (var pen = MakePen(edge, width + (float)(2 * unit), lineCap)) DrawStroke(graphics, pen, points, closed);
                using (var pen = MakePen(fill, width, lineCap)) DrawStroke(graphics, pen, points, closed);
            }
            else if (treatment == "edgeStroke")
            {
                using (var pen = MakePen(edge, width, lineCap)) DrawStroke(graphics, pen, points, closed);
            }
            else throw new InvalidDataException("Incompatible treatment " + treatment + " for " + kind + ".");
        }
    }

    private static void DrawCurvePath(Graphics graphics, object[] commands, string treatment,
        Color fill, Color edge, double[] origin, double scale, double rotation, double factor,
        float width, double unit, string lineCap)
    {
        using (var path = new GraphicsPath())
        {
            PointF current = PointF.Empty, start = PointF.Empty;
            bool closed = false;
            foreach (object item in commands)
            {
                object[] command = Array(item);
                string op = Text(command[0]);
                if (op == "M")
                {
                    DrawCurveFigure(graphics, path, closed, treatment, fill, edge, width, unit, lineCap);
                    path.Reset();
                    current = start = Transform(new double[] { Numeric(command[1]), Numeric(command[2]) }, origin, scale, rotation, factor);
                    closed = false;
                }
                else if (op == "L")
                {
                    PointF end = Transform(new double[] { Numeric(command[1]), Numeric(command[2]) }, origin, scale, rotation, factor);
                    path.AddLine(current, end); current = end;
                }
                else if (op == "Q")
                {
                    PointF control = Transform(new double[] { Numeric(command[1]), Numeric(command[2]) }, origin, scale, rotation, factor);
                    PointF end = Transform(new double[] { Numeric(command[3]), Numeric(command[4]) }, origin, scale, rotation, factor);
                    PointF first = new PointF((float)(current.X + (control.X - current.X) * (2.0 / 3)),
                        (float)(current.Y + (control.Y - current.Y) * (2.0 / 3)));
                    PointF second = new PointF((float)(end.X + (control.X - end.X) * (2.0 / 3)),
                        (float)(end.Y + (control.Y - end.Y) * (2.0 / 3)));
                    path.AddBezier(current, first, second, end); current = end;
                }
                else if (op == "C")
                {
                    PointF first = Transform(new double[] { Numeric(command[1]), Numeric(command[2]) }, origin, scale, rotation, factor);
                    PointF second = Transform(new double[] { Numeric(command[3]), Numeric(command[4]) }, origin, scale, rotation, factor);
                    PointF end = Transform(new double[] { Numeric(command[5]), Numeric(command[6]) }, origin, scale, rotation, factor);
                    path.AddBezier(current, first, second, end); current = end;
                }
                else if (op == "Z") { path.CloseFigure(); current = start; closed = true; }
                else throw new InvalidDataException("Unsupported path command: " + op);
            }
            DrawCurveFigure(graphics, path, closed, treatment, fill, edge, width, unit, lineCap);
        }
    }

    private static void DrawCurveFigure(Graphics graphics, GraphicsPath path, bool closed,
        string treatment, Color fill, Color edge, float width, double unit, string lineCap)
    {
        if (path.PointCount < 2) return;
        if ((treatment == "body" || treatment == "edge") && closed)
        {
            using (var brush = new SolidBrush(treatment == "body" ? fill : edge)) graphics.FillPath(brush, path);
        }
        else if (treatment == "bodyWithEdgeStroke" && closed)
        {
            using (var brush = new SolidBrush(fill)) graphics.FillPath(brush, path);
            using (var pen = MakePen(edge, width, lineCap)) graphics.DrawPath(pen, path);
        }
        else if (treatment == "bodyWithEdgeStroke" || treatment == "edgeOutlineWithBodyCore")
        {
            using (var pen = MakePen(edge, width + (float)(2 * unit), lineCap)) graphics.DrawPath(pen, path);
            using (var pen = MakePen(fill, width, lineCap)) graphics.DrawPath(pen, path);
        }
        else if (treatment == "edgeStroke")
        {
            using (var pen = MakePen(edge, width, lineCap)) graphics.DrawPath(pen, path);
        }
        else throw new InvalidDataException("Incompatible treatment " + treatment + " for path.");
    }

    private static List<PathSegment> FlattenPath(object[] commands)
    {
        var segments = new List<PathSegment>();
        var points = new List<PointF>();
        PointF current = PointF.Empty, start = PointF.Empty;
        bool closed = false;
        foreach (object item in commands)
        {
            object[] command = Array(item);
            string op = Text(command[0]);
            if (op == "M")
            {
                if (points.Count > 0) segments.Add(new PathSegment(points, closed));
                current = start = new PointF((float)Numeric(command[1]), (float)Numeric(command[2]));
                points = new List<PointF> { current }; closed = false;
            }
            else if (op == "L")
            {
                current = new PointF((float)Numeric(command[1]), (float)Numeric(command[2])); points.Add(current);
            }
            else if (op == "Q")
            {
                PointF control = new PointF((float)Numeric(command[1]), (float)Numeric(command[2]));
                PointF end = new PointF((float)Numeric(command[3]), (float)Numeric(command[4]));
                PointF previous = current;
                for (int step = 1; step <= 8; step++)
                {
                    double t = step / 8.0, u = 1 - t;
                    points.Add(new PointF((float)(u * u * previous.X + 2 * u * t * control.X + t * t * end.X),
                        (float)(u * u * previous.Y + 2 * u * t * control.Y + t * t * end.Y)));
                }
                current = end;
            }
            else if (op == "C")
            {
                PointF first = new PointF((float)Numeric(command[1]), (float)Numeric(command[2]));
                PointF second = new PointF((float)Numeric(command[3]), (float)Numeric(command[4]));
                PointF end = new PointF((float)Numeric(command[5]), (float)Numeric(command[6]));
                PointF previous = current;
                for (int step = 1; step <= 8; step++)
                {
                    double t = step / 8.0, u = 1 - t;
                    points.Add(new PointF((float)(u * u * u * previous.X + 3 * u * u * t * first.X + 3 * u * t * t * second.X + t * t * t * end.X),
                        (float)(u * u * u * previous.Y + 3 * u * u * t * first.Y + 3 * u * t * t * second.Y + t * t * t * end.Y)));
                }
                current = end;
            }
            else if (op == "Z") { current = start; closed = true; }
            else throw new InvalidDataException("Unsupported path command: " + op);
        }
        if (points.Count > 0) segments.Add(new PathSegment(points, closed));
        return segments;
    }

    private static List<PointF> RoundCorners(IList<PointF> points, double radius)
    {
        if (radius <= 0 || points.Count < 3) return new List<PointF>(points);
        var rounded = new List<PointF>();
        for (int index = 0; index < points.Count; index++)
        {
            PointF point = points[index], previous = points[(index + points.Count - 1) % points.Count], next = points[(index + 1) % points.Count];
            double inX = previous.X - point.X, inY = previous.Y - point.Y;
            double outX = next.X - point.X, outY = next.Y - point.Y;
            double inLength = Math.Sqrt(inX * inX + inY * inY), outLength = Math.Sqrt(outX * outX + outY * outY);
            double inset = Math.Min(radius, Math.Min(inLength * .45, outLength * .45));
            if (inset <= 0) continue;
            PointF first = new PointF((float)(point.X + inX / inLength * inset), (float)(point.Y + inY / inLength * inset));
            PointF last = new PointF((float)(point.X + outX / outLength * inset), (float)(point.Y + outY / outLength * inset));
            rounded.Add(first);
            for (int step = 1; step <= 4; step++)
            {
                double t = step / 4.0, u = 1 - t;
                rounded.Add(new PointF((float)(u * u * first.X + 2 * u * t * point.X + t * t * last.X),
                    (float)(u * u * first.Y + 2 * u * t * point.Y + t * t * last.Y)));
            }
        }
        return rounded.Count >= 3 ? rounded : new List<PointF>(points);
    }

    private static PointF Transform(PointF point, double[] origin, double scale, double rotation, double factor)
    {
        double x = origin[0] + (point.X - origin[0]) * scale;
        double y = origin[1] + (point.Y - origin[1]) * scale;
        if (rotation != 0)
        {
            double angle = rotation * Math.PI / 180.0, dx = x - origin[0], dy = y - origin[1];
            x = origin[0] + dx * Math.Cos(angle) - dy * Math.Sin(angle);
            y = origin[1] + dx * Math.Sin(angle) + dy * Math.Cos(angle);
        }
        return new PointF((float)(x * factor), (float)(y * factor));
    }

    private static PointF Transform(double[] point, double[] origin, double scale, double rotation, double factor)
    {
        return Transform(new PointF((float)point[0], (float)point[1]), origin, scale, rotation, factor);
    }

    private static Pen MakePen(Color color, float width, string cap)
    {
        var pen = new Pen(color, Math.Max(.25f, width)) { LineJoin = LineJoin.Round };
        LineCap lineCap = cap == "square" ? LineCap.Square : cap == "butt" ? LineCap.Flat : LineCap.Round;
        pen.StartCap = lineCap; pen.EndCap = lineCap;
        return pen;
    }

    private static void DrawStroke(Graphics graphics, Pen pen, PointF[] points, bool closed)
    {
        if (closed) graphics.DrawPolygon(pen, points);
        else if (points.Length == 2) graphics.DrawLine(pen, points[0], points[1]);
        else graphics.DrawLines(pen, points);
    }

    private static RectangleF Rect(PointF first, PointF second)
    {
        return new RectangleF(Math.Min(first.X, second.X), Math.Min(first.Y, second.Y),
            Math.Abs(second.X - first.X), Math.Abs(second.Y - first.Y));
    }

    internal static byte[] ScaleCursor(byte[] original, int size, double scale)
    {
        if (original == null || original.Length < 22 || BitConverter.ToUInt16(original, 2) != 2)
            throw new InvalidDataException("点击反馈需要完整的 CUR 资源。");
        if (size < 1 || size > 256 || scale <= 0 || scale > 1) throw new ArgumentOutOfRangeException();
        if (scale == 1) return original;
        int count = BitConverter.ToUInt16(original, 4), selected = -1, distance = Int32.MaxValue;
        if (count == 0 || 6L + count * 16L > original.Length) throw new InvalidDataException("CUR 图像目录不完整。");
        for (int i = 0; i < count; i++)
        {
            int entry = 6 + i * 16, width = original[entry] == 0 ? 256 : original[entry];
            int difference = width >= size ? width - size : 256 + size - width;
            if (difference < distance) { selected = entry; distance = difference; }
        }
        uint offset = BitConverter.ToUInt32(original, selected + 12), length = BitConverter.ToUInt32(original, selected + 8);
        if (length < 40 || (ulong)offset + length > (ulong)original.Length) throw new InvalidDataException("CUR 图像不完整。");
        int dib = checked((int)offset), header = BitConverter.ToInt32(original, dib);
        int widthPixels = BitConverter.ToInt32(original, dib + 4), height = BitConverter.ToInt32(original, dib + 8) / 2;
        if (header < 40 || widthPixels < 1 || height < 1 || BitConverter.ToUInt16(original, dib + 14) != 32
            || BitConverter.ToUInt32(original, dib + 16) != 0 || (long)header + widthPixels * 4L * height > length)
            throw new InvalidDataException("点击反馈需要 32 位透明 CUR 图像。");
        int hotspotX = (int)Math.Round(BitConverter.ToUInt16(original, selected + 4) * size / (double)widthPixels);
        int hotspotY = (int)Math.Round(BitConverter.ToUInt16(original, selected + 6) * size / (double)height);
        using (var source = new Bitmap(widthPixels, height, PixelFormat.Format32bppArgb))
        using (var result = new Bitmap(size, size, PixelFormat.Format32bppArgb))
        {
            BitmapData pixels = source.LockBits(new Rectangle(0, 0, widthPixels, height), ImageLockMode.WriteOnly, source.PixelFormat);
            try
            {
                for (int y = 0; y < height; y++)
                    Marshal.Copy(original, dib + header + (height - 1 - y) * widthPixels * 4,
                        IntPtr.Add(pixels.Scan0, y * pixels.Stride), widthPixels * 4);
            }
            finally { source.UnlockBits(pixels); }
            using (Graphics graphics = Graphics.FromImage(result))
            {
                graphics.Clear(Color.Transparent);
                graphics.CompositingMode = CompositingMode.SourceCopy;
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                // Scale around the unchanged hit point; no rotation, glow or
                // displacement is introduced by the click animation.
                graphics.DrawImage(source, new RectangleF((float)(hotspotX * (1 - scale)), (float)(hotspotY * (1 - scale)),
                    (float)(size * scale), (float)(size * scale)), new RectangleF(0, 0, widthPixels, height), GraphicsUnit.Pixel);
            }
            byte[] image = Dib(result);
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write((ushort)0); writer.Write((ushort)2); writer.Write((ushort)1);
                writer.Write((byte)(size == 256 ? 0 : size)); writer.Write((byte)(size == 256 ? 0 : size));
                writer.Write((ushort)0); writer.Write((ushort)Math.Min(size - 1, hotspotX)); writer.Write((ushort)Math.Min(size - 1, hotspotY));
                writer.Write(image.Length); writer.Write(22); writer.Write(image);
                return stream.ToArray();
            }
        }
    }

    private static byte[] Dib(Bitmap bitmap)
    {
        int width = bitmap.Width, height = bitmap.Height, stride = checked(width * 4);
        var rectangle = new Rectangle(0, 0, width, height);
        BitmapData data = bitmap.LockBits(rectangle, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            int sourceStride = Math.Abs(data.Stride);
            byte[] pixels = new byte[checked(sourceStride * height)];
            Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            int maskStride = ((width + 31) / 32) * 4;
            byte[] xor = new byte[checked(stride * height)];
            byte[] andMask = new byte[checked(maskStride * height)];
            for (int y = 0; y < height; y++)
            {
                int sourceY = data.Stride >= 0 ? height - 1 - y : y;
                int sourceRow = sourceY * sourceStride;
                int outputRow = y * stride;
                int maskRow = y * maskStride;
                for (int x = 0; x < width; x++)
                {
                    int sourcePixel = sourceRow + x * 4, outputPixel = outputRow + x * 4;
                    xor[outputPixel] = pixels[sourcePixel]; xor[outputPixel + 1] = pixels[sourcePixel + 1];
                    xor[outputPixel + 2] = pixels[sourcePixel + 2]; xor[outputPixel + 3] = pixels[sourcePixel + 3];
                    if (pixels[sourcePixel + 3] < 16) andMask[maskRow + x / 8] |= (byte)(0x80 >> (x % 8));
                }
            }
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(40); writer.Write(width); writer.Write(height * 2);
                writer.Write((ushort)1); writer.Write((ushort)32); writer.Write(0);
                writer.Write(xor.Length); writer.Write(0); writer.Write(0); writer.Write(0); writer.Write(0);
                writer.Write(xor); writer.Write(andMask); return stream.ToArray();
            }
        }
        finally { bitmap.UnlockBits(data); }
    }

    private static byte[] Chunk(string tag, byte[] payload)
    {
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(EncodingAscii(tag)); writer.Write(payload.Length); writer.Write(payload);
            if ((payload.Length & 1) != 0) writer.Write((byte)0);
            return stream.ToArray();
        }
    }

    private static byte[] UInt32Array(IEnumerable<uint> values)
    {
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream)) { foreach (uint value in values) writer.Write(value); return stream.ToArray(); }
    }

    private static byte[] EncodingAscii(string value) { return System.Text.Encoding.ASCII.GetBytes(value); }
    private static ushort Hotspot(double value, int size) { return checked((ushort)Math.Min(size - 1, Math.Round(value * size / 32.0))); }

    private void ValidateCatalog()
    {
        if (canvas <= 0 || sizes.Length == 0 || roleByName.Count != 17) throw new InvalidDataException("Invalid cursor vector catalog.");
        if (!roleStyles.Keys.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(roleByName.Keys.OrderBy(x => x, StringComparer.Ordinal), StringComparer.Ordinal))
            throw new InvalidDataException("Cursor roles and render styles do not match.");
        if (!componentStyles.Keys.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(components.Keys.OrderBy(x => x, StringComparer.Ordinal), StringComparer.Ordinal))
            throw new InvalidDataException("Cursor components and render styles do not match.");
        foreach (int size in sizes) if (size < 1 || size > 256) throw new InvalidDataException("Invalid cursor size.");
        foreach (KeyValuePair<string, object> treatment in treatmentHandlers)
            if (Text(treatment.Value) != "body" && Text(treatment.Value) != "edge" && Text(treatment.Value) != "bodyWithEdgeStroke" &&
                Text(treatment.Value) != "edgeOutlineWithBodyCore" && Text(treatment.Value) != "edgeStroke" && Text(treatment.Value) != "edgeSpinner")
                throw new InvalidDataException("Unsupported render treatment: " + treatment.Key);
        foreach (KeyValuePair<string, object> role in roleByName)
        {
            Dictionary<string, object> value = AsDictionary(role.Value);
            double[] hotspot = Numbers(value["hotspot"]);
            if (hotspot.Length != 2 || hotspot[0] < 0 || hotspot[1] < 0 || hotspot[0] >= canvas || hotspot[1] >= canvas)
                throw new InvalidDataException("Invalid hotspot: " + role.Key);
            if (Array(roleStyles[role.Key]).Length > Array(value["layers"]).Length)
                throw new InvalidDataException("Render style layer count mismatch: " + role.Key);
        }
    }

    private Dictionary<string, object> GetRole(string name)
    {
        object value;
        if (!roleByName.TryGetValue(name, out value)) throw new ArgumentException("Unknown cursor role: " + name, "name");
        return AsDictionary(value);
    }

    private static CursorGeometrySettings GeometryFor(string name, IDictionary<string, CursorGeometrySettings> geometryByRole)
    {
        CursorGeometrySettings geometry;
        return geometryByRole != null && geometryByRole.TryGetValue(name, out geometry) && geometry != null
            ? geometry : CursorGeometrySettings.ForRole(name);
    }

    private sealed class PathSegment
    {
        public readonly List<PointF> Points;
        public readonly bool Closed;
        public PathSegment(IEnumerable<PointF> points, bool closed) { Points = new List<PointF>(points); Closed = closed; }
    }

    private static Dictionary<string, object> AsDictionary(object value) { return (Dictionary<string, object>)value; }
    private static object[] Array(object value) { return (object[])value; }
    private static string Text(object value) { return Convert.ToString(value, CultureInfo.InvariantCulture); }
    private static double Numeric(object value) { return Convert.ToDouble(value, CultureInfo.InvariantCulture); }
    private static int Number(object value) { return Convert.ToInt32(value, CultureInfo.InvariantCulture); }
    private static double OptionalNumber(Dictionary<string, object> dictionary, string name, double fallback)
    { object value; return dictionary.TryGetValue(name, out value) ? Numeric(value) : fallback; }
    private static string OptionalText(Dictionary<string, object> dictionary, string name, string fallback)
    { object value; return dictionary.TryGetValue(name, out value) ? Text(value) : fallback; }
    private static double[] Numbers(object value) { return Array(value).Select(Numeric).ToArray(); }
    private static List<PointF> Points(object value)
    { return Array(value).Select(item => { double[] p = Numbers(item); return new PointF((float)p[0], (float)p[1]); }).ToList(); }
}

using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;

internal static class CursorAssetBuilder
{
    private static readonly Color SourceFill = Color.FromArgb(0, 0, 0);
    private static readonly Color SourceEdge = Color.FromArgb(255, 255, 255);
    private static readonly Color PreviewSourceFill = Color.FromArgb(255, 232, 241);
    private static readonly Color PreviewSourceEdge = Color.FromArgb(205, 67, 112);
    private static readonly Dictionary<string, VectorCursorRenderer> VectorRenderers = new Dictionary<string, VectorCursorRenderer>(StringComparer.OrdinalIgnoreCase);
    private static readonly object VectorRendererLock = new object();

    public static string BuildProfile(string sourceRoot, Color fill, Color edge, string profileStoreRoot = null)
    {
        return BuildProfile(sourceRoot, fill, edge, null, profileStoreRoot, null, null);
    }

    public static string BuildProfile(string sourceRoot, Color fill, Color edge,
        IDictionary<string, CursorGeometrySettings> geometryByRole, string profileStoreRoot = null)
    {
        return BuildProfile(sourceRoot, fill, edge, geometryByRole, profileStoreRoot, null, null);
    }

    internal static string BuildProfile(string sourceRoot, Color fill, Color edge,
        IDictionary<string, CursorGeometrySettings> geometryByRole, string profileStoreRoot,
        VectorCursorRenderer vectorRenderer, string vectorFingerprint)
    {
        bool defaultGeometry = IsDefaultGeometry(geometryByRole);
        string sourceVector = Path.Combine(sourceRoot, "source", "cursor-vectors.json");
        string sourceVectorFingerprint = File.Exists(sourceVector) ? Sha256(File.ReadAllBytes(sourceVector)) : null;
        bool defaultVector = String.IsNullOrEmpty(vectorFingerprint);
        if (!defaultVector)
        {
            defaultVector = sourceVectorFingerprint != null && String.Equals(vectorFingerprint, sourceVectorFingerprint, StringComparison.OrdinalIgnoreCase);
        }
        string fingerprint = GeometryFingerprint(geometryByRole);
        string manifest = "schema=4\r\nfill=" + Hex(fill) + "\r\nedge=" + Hex(edge) + "\r\ngeometry=" + fingerprint + "\r\nvector=" + (defaultVector ? "source" : vectorFingerprint)
            + "\r\nsource=" + SourceFingerprint(sourceRoot) + "\r\nbindings=" + (defaultVector ? String.Empty : OriginalBindingsFingerprint(vectorRenderer, sourceVectorFingerprint))
            + "\r\nrenderer=" + typeof(CursorAssetBuilder).Assembly.ManifestModule.ModuleVersionId.ToString("D") + "\r\n";
        string id = Hex(fill) + "-" + Hex(edge) + (defaultGeometry ? String.Empty : "-G" + fingerprint.Substring(0, 16))
            + (defaultVector ? String.Empty : "-V" + vectorFingerprint.Substring(0, Math.Min(16, vectorFingerprint.Length)));
        string root = profileStoreRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexCursorMelodyPink", "profiles");
        string target = Path.Combine(root, id);
        if (IsComplete(target, sourceRoot, manifest)) return target;

        Directory.CreateDirectory(root);
        string staging = Path.Combine(root, id + ".new-" + Guid.NewGuid().ToString("N"));
        string previous = Path.Combine(root, id + ".old-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            VectorCursorRenderer effectiveRenderer = vectorRenderer ?? RendererForRoot(sourceRoot);
            if (defaultVector || effectiveRenderer != null)
            {
                string destination = Path.Combine(staging, "cursors");
                Directory.CreateDirectory(destination);
                foreach (CursorRoleDefinition role in CursorRoleCatalog.All)
                {
                    CursorGeometrySettings geometry = null;
                    if (geometryByRole != null) geometryByRole.TryGetValue(role.Name, out geometry);
                    byte[] bytes;
                    if (IsDefaultGeometry(geometry) && (defaultVector || effectiveRenderer.MatchesSourceShape(role.Name, sourceVectorFingerprint)))
                        bytes = defaultVector ? ColorizeNativeAssetBytes(Path.Combine(sourceRoot, "cursors", role.File), fill, edge)
                            : OriginalNativeAssetBytes(Path.Combine(sourceRoot, "cursors", role.File), fill, edge, effectiveRenderer);
                    else
                    {
                        if (effectiveRenderer == null) throw new InvalidDataException("几何模板需要矢量光标目录，当前资源不支持编辑后的形状。");
                        bytes = role.IsAnimated ? effectiveRenderer.CreateSystemAnimation(role.Name, fill, edge, geometry)
                            : effectiveRenderer.CreateCursor(role.Name, fill, edge, 1, 0, geometry);
                    }
                    File.WriteAllBytes(Path.Combine(destination, role.File), bytes);
                }
            }
            else
            {
                if (!defaultGeometry) throw new InvalidDataException("几何模板需要矢量光标目录，当前资源不支持编辑后的形状。");
                string source = Path.Combine(sourceRoot, "cursors");
                string destination = Path.Combine(staging, "cursors");
                Directory.CreateDirectory(destination);
                CopyAndRecolor(source, destination, fill, edge);
            }
            File.WriteAllText(Path.Combine(staging, "profile.manifest"), manifest, Encoding.UTF8);
            if (!IsComplete(staging, sourceRoot, manifest)) throw new InvalidDataException("生成的鼠标资源不完整。");

            bool movedPrevious = false;
            if (Directory.Exists(target)) { Directory.Move(target, previous); movedPrevious = true; }
            try { Directory.Move(staging, target); }
            catch
            {
                if (movedPrevious && !Directory.Exists(target)) Directory.Move(previous, target);
                throw;
            }
            if (movedPrevious) try { Directory.Delete(previous, true); } catch { }
            return target;
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            if (Directory.Exists(previous) && Directory.Exists(target)) try { Directory.Delete(previous, true); } catch { }
        }
    }

    public static Bitmap ColorizePreview(Image source, Color fill, Color edge)
    {
        var bitmap = new Bitmap(source.Width, source.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (Graphics graphics = Graphics.FromImage(bitmap)) graphics.DrawImageUnscaled(source, 0, 0);
        for (int y = 0; y < bitmap.Height; y++)
            for (int x = 0; x < bitmap.Width; x++)
            {
                Color pixel = bitmap.GetPixel(x, y);
                if (pixel.A == 0) continue;
                Color mapped = MapColor(pixel, fill, edge, PreviewSourceFill, PreviewSourceEdge);
                bitmap.SetPixel(x, y, Color.FromArgb(pixel.A, mapped.R, mapped.G, mapped.B));
            }
        return bitmap;
    }

    public static Bitmap ColorizeCursorPreview(string path, Color fill, Color edge)
    {
        return ColorizeCursorPreview(path, fill, edge, null);
    }

    public static Bitmap ColorizeCursorPreview(string path, Color fill, Color edge, CursorGeometrySettings geometry)
    {
        return ColorizeCursorPreview(path, fill, edge, geometry, null);
    }

    internal static Bitmap ColorizeCursorPreview(string path, Color fill, Color edge,
        CursorGeometrySettings geometry, VectorCursorRenderer vectorRenderer)
    {
        if (vectorRenderer != null) return vectorRenderer.Render(Path.GetFileNameWithoutExtension(path), fill, edge, 32, 1, 0, geometry);
        if (IsDefaultGeometry(geometry))
            return DecodeCursorPreview(ColorizeCursorBytes(path, fill, edge));
        VectorCursorRenderer renderer = RendererForCursorPath(path);
        if (renderer != null) return renderer.Render(Path.GetFileNameWithoutExtension(path), fill, edge, 32, 1, 0, geometry);
        return DecodeCursorPreview(ColorizeCursorBytes(path, fill, edge));
    }

    internal static Bitmap RenderCursorPreview(string path, Color fill, Color edge, int size,
        double scale, int phase, CursorGeometrySettings geometry)
    {
        return RenderCursorPreview(path, fill, edge, size, scale, phase, geometry, null);
    }

    internal static Bitmap RenderCursorPreview(string path, Color fill, Color edge, int size,
        double scale, int phase, CursorGeometrySettings geometry, VectorCursorRenderer vectorRenderer)
    {
        if (vectorRenderer != null) return vectorRenderer.RenderPreview(Path.GetFileNameWithoutExtension(path), fill, edge, size, scale, phase, geometry);
        VectorCursorRenderer renderer = RendererForCursorPath(path);
        if (renderer != null) return renderer.RenderPreview(Path.GetFileNameWithoutExtension(path), fill, edge, size, scale, phase, geometry);
        if (size != 32 || Math.Abs(scale - 1.0) > 0.000001 || !IsDefaultGeometry(geometry))
            throw new InvalidDataException("当前光标资源不支持此预览尺寸或几何编辑。");
        return ColorizeCursorPreview(path, fill, edge, geometry);
    }

    internal static byte[] CreateCursorBytes(string path, Color fill, Color edge, double scale, int phase,
        CursorGeometrySettings geometry)
    {
        return CreateCursorBytes(path, fill, edge, scale, phase, geometry, null);
    }

    internal static byte[] CreateCursorBytes(string path, Color fill, Color edge, double scale, int phase,
        CursorGeometrySettings geometry, VectorCursorRenderer vectorRenderer)
    {
        if (vectorRenderer != null) return vectorRenderer.CreateCursor(Path.GetFileNameWithoutExtension(path), fill, edge, scale, phase, geometry);
        VectorCursorRenderer renderer = RendererForCursorPath(path);
        if (renderer != null) return renderer.CreateCursor(Path.GetFileNameWithoutExtension(path), fill, edge, scale, phase, geometry);
        if (Math.Abs(scale - 1.0) > 0.000001 || !IsDefaultGeometry(geometry))
            throw new InvalidDataException("当前光标资源不支持此几何编辑。");
        return ColorizeCursorBytes(path, fill, edge, geometry);
    }

    public static byte[] ColorizeCursorBytes(string path, Color fill, Color edge)
    {
        return ColorizeCursorBytes(path, fill, edge, null);
    }

    public static byte[] ColorizeCursorBytes(string path, Color fill, Color edge, CursorGeometrySettings geometry)
    {
        if (IsDefaultGeometry(geometry))
        {
            byte[] original = ColorizeNativeAssetBytes(path, fill, edge);
            return Path.GetExtension(path).Equals(".ani", StringComparison.OrdinalIgnoreCase) ? FirstAnimationCursor(original) : original;
        }
        VectorCursorRenderer renderer = RendererForCursorPath(path);
        if (renderer != null) return renderer.CreateCursor(Path.GetFileNameWithoutExtension(path), fill, edge, 1, 0, geometry);
        throw new InvalidDataException("当前光标资源不支持几何模板覆盖。");
    }

    private static VectorCursorRenderer RendererForCursorPath(string path)
    {
        string cursorDirectory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.Equals(Path.GetFileName(cursorDirectory), "cursors", StringComparison.OrdinalIgnoreCase)) return null;
        DirectoryInfo root = Directory.GetParent(cursorDirectory);
        return root == null ? null : RendererForRoot(root.FullName);
    }

    private static VectorCursorRenderer RendererForRoot(string root)
    {
        string vectorPath = Path.Combine(root, "source", "cursor-vectors.json");
        string stylePath = Path.Combine(root, "source", "cursor-render-styles.json");
        if (!File.Exists(vectorPath) || !File.Exists(stylePath)) return null;
        string key = Path.GetFullPath(root);
        lock (VectorRendererLock)
        {
            VectorCursorRenderer renderer;
            if (!VectorRenderers.TryGetValue(key, out renderer))
            {
                renderer = new VectorCursorRenderer(vectorPath, stylePath);
                VectorRenderers.Add(key, renderer);
            }
            return renderer;
        }
    }

    internal static bool UsesOriginalAssets(Color fill, Color edge,
        CursorGeometrySettings geometry, bool defaultVector)
    {
        return IsDefaultGeometry(geometry) && defaultVector;
    }

    internal static byte[] ColorizeNativeAssetBytes(string path, Color fill, Color edge)
    {
        return ColorizeNativeAssetBytes(File.ReadAllBytes(path), path, fill, edge);
    }

    private static byte[] ColorizeNativeAssetBytes(byte[] data, string path, Color fill, Color edge)
    {
        if (fill.ToArgb() == SourceFill.ToArgb() && edge.ToArgb() == SourceEdge.ToArgb()) return data;
        if (Path.GetExtension(path).Equals(".ani", StringComparison.OrdinalIgnoreCase)) RecolorAnimation(data, fill, edge);
        else RecolorCursor(data, 0, data.Length, fill, edge);
        return data;
    }

    internal static byte[] CreatePreviewCursorBytes(string path, Color fill, Color edge,
        CursorGeometrySettings geometry, VectorCursorRenderer renderer, bool originalAssets)
    {
        if (!originalAssets) return CreateCursorBytes(path, fill, edge, 1, 0, geometry, renderer);
        byte[] native = OriginalNativeAssetBytes(path, fill, edge, renderer);
        return Path.GetExtension(path).Equals(".ani", StringComparison.OrdinalIgnoreCase) ? FirstAnimationCursor(native) : native;
    }

    private static byte[] ReadBoundAsset(Tuple<string, string> binding)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(binding.Item1); }
        catch (IOException error)
        {
            throw new InvalidDataException("旧版鼠标资源缺失或损坏，未更改系统鼠标。请重新解压完整文件夹。", error);
        }
        if (Sha256(bytes) != binding.Item2)
            throw new InvalidDataException("旧版鼠标资源已变化，未更改系统鼠标。请重新解压完整文件夹。");
        return bytes;
    }

    internal static byte[] OriginalNativeAssetBytes(string path, Color fill, Color edge, VectorCursorRenderer renderer)
    {
        Tuple<string, string> binding = renderer == null ? null : renderer.OriginalAssetBinding(Path.GetFileNameWithoutExtension(path));
        return binding == null ? ColorizeNativeAssetBytes(path, fill, edge)
            : ColorizeNativeAssetBytes(ReadBoundAsset(binding), binding.Item1, fill, edge);
    }

    internal static string OriginalBindingsFingerprint(VectorCursorRenderer renderer, string sourceFingerprint)
    {
        if (renderer == null) return String.Empty;
        var canonical = new StringBuilder();
        if (renderer.OriginalReferenceBinding != null)
        {
            ReadBoundAsset(renderer.OriginalReferenceBinding);
            canonical.Append("reference\0").Append(renderer.OriginalReferenceBinding.Item2).Append('\n');
        }
        foreach (CursorRoleDefinition role in CursorRoleCatalog.All)
        {
            if (!renderer.MatchesSourceShape(role.Name, sourceFingerprint)) continue;
            Tuple<string, string> binding = renderer.OriginalAssetBinding(role.Name);
            if (binding != null)
            {
                ReadBoundAsset(binding);
                canonical.Append(role.Name).Append('\0').Append(binding.Item2).Append('\n');
            }
        }
        return canonical.Length == 0 ? String.Empty : Sha256(Encoding.UTF8.GetBytes(canonical.ToString()));
    }

    internal static Bitmap RenderCursorBytesPreview(byte[] data, int size)
    {
        if (size < 1 || size > 256) throw new ArgumentOutOfRangeException("size");
        using (Bitmap decoded = DecodeCursorPreview(data, size))
        {
            var result = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                using (Graphics graphics = Graphics.FromImage(result))
                {
                    graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                    graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    if (decoded.Width == size && decoded.Height == size) graphics.DrawImageUnscaled(decoded, 0, 0);
                    else graphics.DrawImage(decoded, new Rectangle(0, 0, size, size), 0, 0,
                        decoded.Width, decoded.Height, GraphicsUnit.Pixel);
                }
                return result;
            }
            catch { result.Dispose(); throw; }
        }
    }

    private static Bitmap DecodeCursorPreview(byte[] data)
    {
        return DecodeCursorPreview(data, 0);
    }

    private static Bitmap DecodeCursorPreview(byte[] data, int size)
    {
        int count = ReadUInt16(data, 4);
        if (count < 1) throw new InvalidDataException("CUR 预览格式无效。");
        int selected = 6, distance = Int32.MaxValue;
        if (size > 0)
            for (int i = 0; i < count; i++)
            {
                int entry = 6 + i * 16, entryWidth = data[entry] == 0 ? 256 : data[entry];
                int difference = entryWidth >= size ? entryWidth - size : 256 + size - entryWidth;
                if (difference < distance) { selected = entry; distance = difference; }
            }
        int dib = checked((int)ReadUInt32(data, selected + 12));
        int headerSize = checked((int)ReadUInt32(data, dib));
        int width = ReadInt32(data, dib + 4);
        int height = ReadInt32(data, dib + 8) / 2;
        int bits = ReadUInt16(data, dib + 14);
        if (width < 1 || height < 1 || bits != 32) throw new InvalidDataException("CUR 预览格式无效。");

        int pixelStart = checked(dib + headerSize);
        var bitmap = new Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        var rect = new Rectangle(0, 0, width, height);
        System.Drawing.Imaging.BitmapData locked = bitmap.LockBits(rect, System.Drawing.Imaging.ImageLockMode.WriteOnly, bitmap.PixelFormat);
        try
        {
            int stride = Math.Abs(locked.Stride);
            byte[] pixels = new byte[stride * height];
            for (int y = 0; y < height; y++)
            {
                int sourceRow = pixelStart + (height - y - 1) * width * 4;
                int destinationRow = y * stride;
                for (int x = 0; x < width; x++)
                {
                    int sourcePixel = sourceRow + x * 4;
                    int destinationPixel = destinationRow + x * 4;
                    pixels[destinationPixel] = data[sourcePixel];
                    pixels[destinationPixel + 1] = data[sourcePixel + 1];
                    pixels[destinationPixel + 2] = data[sourcePixel + 2];
                    pixels[destinationPixel + 3] = data[sourcePixel + 3];
                }
            }
            Marshal.Copy(pixels, 0, locked.Scan0, pixels.Length);
        }
        catch
        {
            bitmap.UnlockBits(locked);
            bitmap.Dispose();
            throw;
        }
        bitmap.UnlockBits(locked);
        return bitmap;
    }

    private static byte[] FirstAnimationCursor(byte[] data)
    {
        if (data.Length < 12 || ReadTag(data, 0) != "RIFF" || ReadTag(data, 8) != "ACON") throw new InvalidDataException("ANI 文件格式不正确。");
        int end = Math.Min(data.Length, checked(8 + (int)ReadUInt32(data, 4)));
        for (int offset = 12; offset + 8 <= end;)
        {
            string tag = ReadTag(data, offset);
            int length = checked((int)ReadUInt32(data, offset + 4));
            int payload = offset + 8;
            if (length < 0 || payload + length > end) throw new InvalidDataException("ANI 数据长度无效。");
            if (tag == "LIST" && length >= 4 && ReadTag(data, payload) == "fram")
            {
                int childEnd = payload + length;
                for (int child = payload + 4; child + 8 <= childEnd;)
                {
                    int childLength = checked((int)ReadUInt32(data, child + 4));
                    int childPayload = child + 8;
                    if (childLength < 0 || childPayload + childLength > childEnd) throw new InvalidDataException("ANI 帧数据长度无效。");
                    if (ReadTag(data, child) == "icon")
                    {
                        var cursor = new byte[childLength];
                        Buffer.BlockCopy(data, childPayload, cursor, 0, childLength);
                        return cursor;
                    }
                    child = childPayload + childLength + (childLength & 1);
                }
            }
            offset = payload + length + (length & 1);
        }
        throw new InvalidDataException("ANI 文件没有可用帧。");
    }

    private static void CopyAndRecolor(string source, string destination, Color fill, Color edge)
    {
        foreach (string file in Directory.GetFiles(source))
        {
            string name = Path.GetFileName(file);
            byte[] bytes = File.ReadAllBytes(file);
            string extension = Path.GetExtension(file);
            if (extension.Equals(".cur", StringComparison.OrdinalIgnoreCase)) RecolorCursor(bytes, 0, bytes.Length, fill, edge);
            else if (extension.Equals(".ani", StringComparison.OrdinalIgnoreCase)) RecolorAnimation(bytes, fill, edge);
            File.WriteAllBytes(Path.Combine(destination, name), bytes);
        }
        foreach (string directory in Directory.GetDirectories(source))
        {
            string child = Path.Combine(destination, Path.GetFileName(directory));
            Directory.CreateDirectory(child);
            CopyAndRecolor(directory, child, fill, edge);
        }
    }

    private static void RecolorAnimation(byte[] data, Color fill, Color edge)
    {
        if (data.Length < 12 || ReadTag(data, 0) != "RIFF" || ReadTag(data, 8) != "ACON")
            throw new InvalidDataException("ANI 文件格式不正确。");
        int end = Math.Min(data.Length, checked(8 + (int)ReadUInt32(data, 4)));
        int icons = 0;
        for (int offset = 12; offset + 8 <= end;)
        {
            string tag = ReadTag(data, offset);
            int length = checked((int)ReadUInt32(data, offset + 4));
            int payload = offset + 8;
            if (length < 0 || payload + length > end) throw new InvalidDataException("ANI 数据长度无效。");
            if (tag == "LIST" && length >= 4 && ReadTag(data, payload) == "fram")
            {
                int childEnd = payload + length;
                for (int child = payload + 4; child + 8 <= childEnd;)
                {
                    int childLength = checked((int)ReadUInt32(data, child + 4));
                    int childPayload = child + 8;
                    if (childLength < 0 || childPayload + childLength > childEnd) throw new InvalidDataException("ANI 帧数据长度无效。");
                    if (ReadTag(data, child) == "icon")
                    {
                        RecolorCursor(data, childPayload, childLength, fill, edge);
                        icons++;
                    }
                    child = childPayload + childLength + (childLength & 1);
                }
            }
            offset = payload + length + (length & 1);
        }
        if (icons == 0) throw new InvalidDataException("ANI 文件没有可用帧。");
    }

    private static void RecolorCursor(byte[] data, int start, int length, Color fill, Color edge)
    {
        if (length < 6 || ReadUInt16(data, start) != 0 || ReadUInt16(data, start + 2) != 2)
            throw new InvalidDataException("CUR 文件格式不正确。");
        int count = ReadUInt16(data, start + 4);
        if (count == 0 || start + 6 + count * 16 > start + length) throw new InvalidDataException("CUR 图像目录无效。");
        for (int i = 0; i < count; i++)
        {
            int entry = start + 6 + i * 16;
            int imageLength = checked((int)ReadUInt32(data, entry + 8));
            int imageOffset = checked(start + (int)ReadUInt32(data, entry + 12));
            if (imageLength <= 0 || imageOffset < start || imageOffset + imageLength > start + length)
                throw new InvalidDataException("CUR 图像偏移无效。");
            RecolorDib(data, imageOffset, imageLength, fill, edge);
        }
    }

    private static void RecolorDib(byte[] data, int start, int length, Color fill, Color edge)
    {
        if (length < 40) throw new InvalidDataException("CUR 图像头不完整。");
        int headerSize = checked((int)ReadUInt32(data, start));
        int width = ReadInt32(data, start + 4);
        int doubledHeight = ReadInt32(data, start + 8);
        int bits = ReadUInt16(data, start + 14);
        int compression = checked((int)ReadUInt32(data, start + 16));
        if (headerSize < 40 || headerSize > length || width < 1 || doubledHeight < 2 || bits != 32 || compression != 0)
            throw new InvalidDataException("目前只支持原版 32 位 CUR/ANI 图像。");
        int height = doubledHeight / 2;
        int stride = checked(width * 4);
        int pixelStart = checked(start + headerSize);
        if (pixelStart + (long)stride * height > start + length) throw new InvalidDataException("CUR 像素数据不完整。");
        for (int row = 0; row < height; row++)
            for (int column = 0; column < width; column++)
            {
                int pixel = pixelStart + row * stride + column * 4;
                byte alpha = data[pixel + 3];
                if (alpha == 0) continue;
                Color mapped = MapColor(Color.FromArgb(255, data[pixel + 2], data[pixel + 1], data[pixel]), fill, edge, SourceFill, SourceEdge);
                data[pixel] = mapped.B; data[pixel + 1] = mapped.G; data[pixel + 2] = mapped.R;
            }
    }

    private static Color MapColor(Color source, Color fill, Color edge, Color sourceFill, Color sourceEdge)
    {
        double dr = sourceEdge.R - sourceFill.R, dg = sourceEdge.G - sourceFill.G, db = sourceEdge.B - sourceFill.B;
        double denominator = dr * dr + dg * dg + db * db;
        double t = ((source.R - sourceFill.R) * dr + (source.G - sourceFill.G) * dg + (source.B - sourceFill.B) * db) / denominator;
        t = Math.Max(0.0, Math.Min(1.0, t));
        return Color.FromArgb(Clamp(fill.R + (edge.R - fill.R) * t), Clamp(fill.G + (edge.G - fill.G) * t), Clamp(fill.B + (edge.B - fill.B) * t));
    }

    internal static string SourceFingerprint(string sourceRoot)
    {
        return VectorCursorRenderer.ResourceFingerprint(sourceRoot);
    }

    private static bool IsComplete(string root, string sourceRoot, string manifest)
    {
        if (!Directory.Exists(root)) return false;
        try
        {
            string manifestPath = Path.Combine(root, "profile.manifest");
            if (!File.Exists(manifestPath) || !String.Equals(File.ReadAllText(manifestPath, Encoding.UTF8), manifest, StringComparison.Ordinal)) return false;
            string source = Path.Combine(sourceRoot, "cursors");
            string result = Path.Combine(root, "cursors");
            foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                string suffix = file.Substring(source.Length).TrimStart(Path.DirectorySeparatorChar);
                string output = Path.Combine(result, suffix);
                if (!File.Exists(output) || new FileInfo(output).Length != new FileInfo(file).Length) return false;
            }
            return true;
        }
        catch { return false; }
    }

    private static string Hex(Color color) { return color.R.ToString("X2") + color.G.ToString("X2") + color.B.ToString("X2"); }
    private static string Sha256(byte[] data)
    {
        using (SHA256 algorithm = SHA256.Create())
        {
            byte[] hash = algorithm.ComputeHash(data);
            return BitConverter.ToString(hash).Replace("-", String.Empty).ToLowerInvariant();
        }
    }
    private static bool IsDefaultGeometry(IDictionary<string, CursorGeometrySettings> geometryByRole)
    {
        if (geometryByRole == null) return true;
        foreach (CursorRoleDefinition role in CursorRoleCatalog.All)
        {
            CursorGeometrySettings geometry;
            if (!geometryByRole.TryGetValue(role.Name, out geometry) || geometry == null) continue;
            if (Math.Abs(geometry.Scale - 1.0) > 0.000001 || Math.Abs(geometry.RotationDegrees) > 0.000001
                || Math.Abs(geometry.StrokeScale - 1.0) > 0.000001 || geometry.HotspotOverride) return false;
        }
        return true;
    }

    private static bool IsDefaultGeometry(CursorGeometrySettings geometry)
    {
        return geometry == null ||
            (Math.Abs(geometry.Scale - 1.0) <= 0.000001 && Math.Abs(geometry.RotationDegrees) <= 0.000001
             && Math.Abs(geometry.StrokeScale - 1.0) <= 0.000001 && !geometry.HotspotOverride);
    }

    private static string GeometryFingerprint(IDictionary<string, CursorGeometrySettings> geometryByRole)
    {
        var canonical = new StringBuilder();
        foreach (CursorRoleDefinition role in CursorRoleCatalog.All)
        {
            CursorGeometrySettings geometry;
            if (geometryByRole == null || !geometryByRole.TryGetValue(role.Name, out geometry) || geometry == null)
                geometry = CursorGeometrySettings.ForRole(role.Name);
            canonical.Append(role.Name).Append('=').Append(geometry.ToStorageString()).Append('\n');
        }
        using (SHA256 sha = SHA256.Create())
        {
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(canonical.ToString()));
            var result = new StringBuilder(hash.Length * 2);
            foreach (byte value in hash) result.Append(value.ToString("X2", CultureInfo.InvariantCulture));
            return result.ToString();
        }
    }

    private static int Clamp(double value) { return Math.Max(0, Math.Min(255, (int)Math.Round(value))); }
    private static string ReadTag(byte[] data, int offset) { return Encoding.ASCII.GetString(data, offset, 4); }
    private static ushort ReadUInt16(byte[] data, int offset) { return BitConverter.ToUInt16(data, offset); }
    private static uint ReadUInt32(byte[] data, int offset) { return BitConverter.ToUInt32(data, offset); }
    private static int ReadInt32(byte[] data, int offset) { return BitConverter.ToInt32(data, offset); }
}

using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

internal static class VectorCursorRendererTests
{
    private static int assertions;
    private const uint ImageCursor = 2, LoadFromFile = 0x0010;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr instance, string path, uint type, int width, int height, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadCursorFromFile(string path);
    [DllImport("user32.dll")]
    private static extern bool DestroyCursor(IntPtr cursor);

    private static int Main(string[] args)
    {
        if (args.Length < 1 || args.Length > 2) { Console.Error.WriteLine("Usage: VectorCursorRendererTests <portable-root> [output-root]"); return 2; }
        bool cleanup = args.Length == 1;
        string scratch = cleanup ? Path.Combine(Path.GetTempPath(), "ZhiSeVectorRendererTest-" + Guid.NewGuid().ToString("N")) : Path.GetFullPath(args[1]);
        try
        {
            if (Directory.Exists(scratch)) throw new IOException("Test output already exists: " + scratch);
            string source = Path.Combine(Path.GetFullPath(args[0]), "source");
            var renderer = new VectorCursorRenderer(Path.Combine(source, "cursor-vectors.json"), Path.Combine(source, "cursor-render-styles.json"));
            Check(renderer.RoleCount == 17, "all 17 cursor roles load");
            Color firstFill = Color.FromArgb(255, 232, 241), firstEdge = Color.FromArgb(205, 67, 112);
            Color secondFill = Color.FromArgb(222, 205, 245), secondEdge = Color.FromArgb(81, 55, 103);
            int[] sizes = renderer.SupportedSizes;
            Check(sizes.SequenceEqual(new[] { 32, 48, 64, 96 }), "supported sizes come from the vector catalog");

            foreach (CursorRoleDefinition role in CursorRoleCatalog.All)
            using (var preview = new Bitmap(160, 160))
            {
                using (Graphics graphics = Graphics.FromImage(preview))
                    renderer.DrawPreview(graphics, role.Name, firstFill, firstEdge,
                        new RectangleF(16, 16, 128, 128), CursorGeometrySettings.ForRole(role.Name));
                Check(HasVisiblePixel(preview), role.Name + " draws directly at a non-CUR preview size");
                Check(preview.GetPixel(0, 0).A == 0, "preview stays inside its artboard");
            }

            foreach (CursorRoleDefinition role in CursorRoleCatalog.All)
                foreach (int size in sizes)
                using (Bitmap first = renderer.Render(role.Name, firstFill, firstEdge, size, 1, 0))
                using (Bitmap second = renderer.Render(role.Name, secondFill, secondEdge, size, 1, 0))
                {
                    Check(first.Size == new Size(size, size), role.Name + " rendered at " + size);
                    Check(AlphaEqual(first, second), role.Name + " geometry is independent of palette at " + size);
                    Check(HasVisiblePixel(first), role.Name + " has visible geometry at " + size);
                }

            double arrowOverlap = ArrowReferenceOverlap(renderer, firstFill, firstEdge, Path.Combine(source, "codex-original-cursor.png"));
            Check(arrowOverlap >= .90, "runtime arrow tracks its reference silhouette (IoU=" + arrowOverlap.ToString("0.000") + ")");
            Console.WriteLine("Arrow reference silhouette IoU: " + arrowOverlap.ToString("0.000"));
            using (Bitmap faithfulArrow = renderer.Render("Arrow", Color.Black, Color.White, 32, 1, 0))
            {
                Check(faithfulArrow.GetPixel(10, 10).R <= 20, "reference Arrow interior remains black");
                Check(faithfulArrow.GetPixel(4, 4).R >= 220, "reference Arrow border remains white");
                Directory.CreateDirectory(scratch);
                faithfulArrow.Save(Path.Combine(scratch, "arrow-reference-32.png"), System.Drawing.Imaging.ImageFormat.Png);
            }

            byte[] arrow = renderer.CreateCursor("Arrow", firstFill, firstEdge, 1, 0);
            CheckCursor(arrow, sizes, 4, "Arrow.cur");
            byte[] defaultGeometryArrow = renderer.CreateCursor("Arrow", firstFill, firstEdge, 1, 0, CursorGeometrySettings.ForRole("Arrow"));
            Check(BytesEqual(arrow, defaultGeometryArrow), "role-native geometry preserves the original cursor bytes");
            byte[] changedArrow = renderer.CreateCursor("Arrow", secondFill, secondEdge, 1, 0);
            Check(!BytesEqual(arrow, changedArrow), "palette changes rendered cursor colors");
            byte[] pressedArrow = renderer.CreateCursor("Arrow", secondFill, secondEdge, .86, 0);
            byte[] releasedArrow = renderer.CreateCursor("Arrow", secondFill, secondEdge, 1.02, 0);
            Check(!BytesEqual(pressedArrow, releasedArrow), "local press and release previews can render motion frames on demand");
            var editedArrow = new CursorGeometrySettings(1.25, 18, 1.4, 4, 3);
            using (Bitmap originalShape = renderer.Render("Arrow", firstFill, firstEdge, 96, 1, 0))
            using (Bitmap changedShape = renderer.Render("Arrow", firstFill, firstEdge, 96, 1, 0, editedArrow))
                Check(!AlphaEqual(originalShape, changedShape), "geometry edits change silhouette without changing palette");
            byte[] editedHotspot = renderer.CreateCursor("Arrow", firstFill, firstEdge, 1, 0,
                new CursorGeometrySettings(1, 0, 1, 7, 9));
            Check(BitConverter.ToUInt16(editedHotspot, 10) == 7 && BitConverter.ToUInt16(editedHotspot, 12) == 9,
                "hotspot edits are serialized into CUR directory entries");

            renderer.WriteSet(scratch, secondFill, secondEdge);
            string cursorDirectory = Path.Combine(scratch, "cursors");
            SavePreview(renderer, Path.Combine(scratch, "vector-renderer-preview.png"), secondFill, secondEdge);
            Check(Directory.GetFiles(cursorDirectory).Length == 17, "generated set contains 17 role resources");
            Check(!Directory.Exists(Path.Combine(scratch, "frames")), "system profile generation does not emit unused global click frames");
            foreach (CursorRoleDefinition role in CursorRoleCatalog.All)
            {
                string file = Path.Combine(cursorDirectory, role.File);
                Check(File.Exists(file), "generated role resource exists: " + role.Name);
                if (!role.IsAnimated) CheckCursor(File.ReadAllBytes(file), sizes, 4, role.File);
                if (role.IsAnimated)
                {
                    IntPtr handle = LoadCursorFromFile(file);
                    Check(handle != IntPtr.Zero, "Windows loads animated cursor: " + role.Name);
                    if (handle != IntPtr.Zero) DestroyCursor(handle);
                }
                else
                    foreach (int size in sizes)
                    {
                        IntPtr handle = LoadImage(IntPtr.Zero, file, ImageCursor, size, size, LoadFromFile);
                        Check(handle != IntPtr.Zero, "Windows loads " + role.Name + " at " + size);
                        if (handle != IntPtr.Zero) DestroyCursor(handle);
                    }
            }
            byte[] wait = File.ReadAllBytes(Path.Combine(cursorDirectory, "Wait.ani"));
            Check(Encoding.ASCII.GetString(wait, 0, 4) == "RIFF" && Encoding.ASCII.GetString(wait, 8, 4) == "ACON", "ANI has RIFF/ACON header");
            Check(CountTag(wait, "icon") == 12, "ANI includes 12 CUR frames");
            Check(Encoding.ASCII.GetString(wait).Contains("anih") && Encoding.ASCII.GetString(wait).Contains("rate") && Encoding.ASCII.GetString(wait).Contains("fram"), "ANI has timing and frame chunks");

            Console.WriteLine("PASS: " + assertions + " assertions; all role geometry, palette separation, CUR sizes/hotspots, ANI, and profile payload boundaries checked.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { if (cleanup && Directory.Exists(scratch)) Directory.Delete(scratch, true); }
    }

    private static bool AlphaEqual(Bitmap first, Bitmap second)
    {
        for (int y = 0; y < first.Height; y++)
            for (int x = 0; x < first.Width; x++)
                if (first.GetPixel(x, y).A != second.GetPixel(x, y).A) return false;
        return true;
    }

    private static bool HasVisiblePixel(Bitmap bitmap)
    {
        for (int y = 0; y < bitmap.Height; y++)
            for (int x = 0; x < bitmap.Width; x++) if (bitmap.GetPixel(x, y).A > 0) return true;
        return false;
    }

    private static double ArrowReferenceOverlap(VectorCursorRenderer renderer, Color fill, Color edge, string referencePath)
    {
        using (Bitmap reference = new Bitmap(referencePath))
        using (Bitmap scaled = new Bitmap(23, 24))
        using (Bitmap target = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
        using (Bitmap vector = renderer.Render("Arrow", fill, edge, 32, 1, 0))
        {
            using (Graphics graphics = Graphics.FromImage(scaled))
            {
                graphics.Clear(Color.Transparent);
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                graphics.DrawImage(reference, new Rectangle(0, 0, scaled.Width, scaled.Height));
            }
            using (Graphics graphics = Graphics.FromImage(target))
            {
                graphics.Clear(Color.Transparent);
                graphics.DrawImageUnscaled(scaled, 0, 0);
            }
            int intersection = 0, union = 0;
            for (int y = 0; y < 32; y++)
                for (int x = 0; x < 32; x++)
                {
                    bool left = target.GetPixel(x, y).A >= 128, right = vector.GetPixel(x, y).A >= 128;
                    if (left && right) intersection++;
                    if (left || right) union++;
                }
            return union == 0 ? 0 : intersection / (double)union;
        }
    }

    private static void SavePreview(VectorCursorRenderer renderer, string path, Color fill, Color edge)
    {
        using (var sheet = new Bitmap(512, 192, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
        using (Graphics graphics = Graphics.FromImage(sheet))
        {
            graphics.Clear(Color.FromArgb(244, 240, 242));
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            for (int index = 0; index < CursorRoleCatalog.All.Length; index++)
            {
                using (Bitmap cursor = renderer.Render(CursorRoleCatalog.All[index].Name, fill, edge, 32, 1, 0))
                    graphics.DrawImage(cursor, new Rectangle((index % 8) * 64, (index / 8) * 64, 64, 64));
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            sheet.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
    }

    private static void CheckCursor(byte[] data, int[] sizes, int count, string name)
    {
        Check(data.Length >= 6 && BitConverter.ToUInt16(data, 0) == 0 && BitConverter.ToUInt16(data, 2) == 2, name + " CUR header");
        Check(BitConverter.ToUInt16(data, 4) == count, name + " image count");
        for (int i = 0; i < count; i++)
        {
            int entry = 6 + i * 16;
            int width = data[entry] == 0 ? 256 : data[entry];
            int height = data[entry + 1] == 0 ? 256 : data[entry + 1];
            int expected = sizes[i];
            Check(width == expected && height == expected, name + " size " + expected);
            Check(BitConverter.ToUInt16(data, entry + 4) < width && BitConverter.ToUInt16(data, entry + 6) < height, name + " hotspot in bounds " + expected);
            uint length = BitConverter.ToUInt32(data, entry + 8), offset = BitConverter.ToUInt32(data, entry + 12);
            Check(length >= 40 && offset >= 6 + count * 16 && offset + length <= data.Length, name + " DIB bounds " + expected);
            int dib = checked((int)offset);
            Check(BitConverter.ToInt32(data, dib + 4) == expected && BitConverter.ToInt32(data, dib + 8) == expected * 2, name + " DIB dimensions " + expected);
            Check(BitConverter.ToUInt16(data, dib + 14) == 32, name + " 32-bit DIB " + expected);
        }
    }

    private static int CountTag(byte[] data, string tag)
    {
        byte[] needle = Encoding.ASCII.GetBytes(tag); int count = 0;
        for (int i = 0; i <= data.Length - needle.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++) if (data[i + j] != needle[j]) { match = false; break; }
            if (match) count++;
        }
        return count;
    }

    private static bool BytesEqual(byte[] first, byte[] second)
    {
        if (first.Length != second.Length) return false;
        for (int i = 0; i < first.Length; i++) if (first[i] != second[i]) return false;
        return true;
    }

    private static void Check(bool condition, string name)
    {
        assertions++;
        if (!condition) throw new InvalidDataException("Assertion failed: " + name);
    }
}

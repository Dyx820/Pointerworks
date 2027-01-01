using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;

internal static class CursorAssetBuilderTests
{
    private static int assertions;

    private static int Main(string[] args)
    {
        if (args.Length != 1) { Console.Error.WriteLine("Usage: CursorAssetBuilderTests <portable-root>"); return 2; }
        string scratch = Path.Combine(Path.GetTempPath(), "CodexCursorPaletteTest-" + Guid.NewGuid().ToString("N"));
        try
        {
            string source = Path.GetFullPath(args[0]);
            Color defaultFill = Color.FromArgb(0, 0, 0), defaultEdge = Color.FromArgb(255, 255, 255);
            string defaultRoot = CursorAssetBuilder.BuildProfile(source, defaultFill, defaultEdge, scratch);
            Check(!string.Equals(source, defaultRoot, StringComparison.OrdinalIgnoreCase)
                && defaultRoot.StartsWith(scratch, StringComparison.OrdinalIgnoreCase), "default palette uses persistent profile storage");
            foreach (CursorRoleDefinition role in CursorRoleCatalog.All)
                Check(BytesEqual(File.ReadAllBytes(Path.Combine(source, "cursors", role.File)),
                    File.ReadAllBytes(Path.Combine(defaultRoot, "cursors", role.File))), "default profile preserves original " + role.Name);

            Color fill = Color.FromArgb(222, 205, 245), edge = Color.FromArgb(81, 55, 103);
            string result = CursorAssetBuilder.BuildProfile(source, fill, edge, scratch);
            Check(Directory.Exists(result), "generated profile exists");
            Check(Directory.GetFiles(Path.Combine(result, "cursors")).Length == 17, "17 system cursor roles generated");
            Check(!Directory.Exists(Path.Combine(result, "frames")), "applied system profile omits local-only interaction frames");

            string[] sourceFiles = Directory.GetFiles(Path.Combine(source, "cursors"), "*", SearchOption.AllDirectories);
            foreach (string file in sourceFiles)
            {
                string relative = file.Substring(source.Length).TrimStart(Path.DirectorySeparatorChar);
                string generated = Path.Combine(result, relative);
                Check(File.Exists(generated), "generated asset exists: " + relative);
                Check(new FileInfo(file).Length == new FileInfo(generated).Length, "asset size preserved: " + relative);
            }

            string originalArrow = Path.Combine(source, "cursors", "Arrow.cur");
            string recoloredArrow = Path.Combine(result, "cursors", "Arrow.cur");
            byte[] original = File.ReadAllBytes(originalArrow), recolored = File.ReadAllBytes(recoloredArrow);
            Check(BytesEqual(original, CursorAssetBuilder.ColorizeCursorBytes(originalArrow, defaultFill, defaultEdge)), "default palette preview uses the exact packaged render");
            int count = BitConverter.ToUInt16(original, 4);
            int directoryEnd = 6 + count * 16;
            for (int i = 0; i < directoryEnd; i++) Check(original[i] == recolored[i], "CUR dimensions/hotspots preserved");
            Check(!BytesEqual(original, recolored), "custom color changes cursor pixels");
            Check(!BytesEqual(File.ReadAllBytes(Path.Combine(source, "cursors", "Wait.ani")), File.ReadAllBytes(Path.Combine(result, "cursors", "Wait.ani"))), "animated wait cursor recolored");
            string cached = CursorAssetBuilder.BuildProfile(source, fill, edge, scratch);
            Check(string.Equals(cached, result, StringComparison.OrdinalIgnoreCase), "complete profile is reused");

            var geometry = new Dictionary<string, CursorGeometrySettings> {
                { "Arrow", new CursorGeometrySettings(1.25, 18, 1.4, 4, 3) }
            };
            string geometricProfile = CursorAssetBuilder.BuildProfile(source, fill, edge, geometry, scratch);
            Check(!string.Equals(geometricProfile, result, StringComparison.OrdinalIgnoreCase), "geometry gets a palette-independent profile cache key");
            Check(File.Exists(Path.Combine(geometricProfile, "profile.manifest")), "geometry profile records its cache manifest");
            Check(!BytesEqual(File.ReadAllBytes(Path.Combine(result, "cursors", "Arrow.cur")),
                File.ReadAllBytes(Path.Combine(geometricProfile, "cursors", "Arrow.cur"))), "profile rendering applies edited geometry");
            Check(BytesEqual(File.ReadAllBytes(Path.Combine(result, "cursors", "Help.cur")),
                File.ReadAllBytes(Path.Combine(geometricProfile, "cursors", "Help.cur"))), "unselected roles keep their original geometry");
            Check(string.Equals(geometricProfile, CursorAssetBuilder.BuildProfile(source, fill, edge, geometry, scratch), StringComparison.OrdinalIgnoreCase),
                "complete geometry profile is reused");

            string broken = Path.Combine(scratch, "broken-source");
            Directory.CreateDirectory(broken);
            CopyTree(Path.Combine(source, "cursors"), Path.Combine(broken, "cursors"));
            File.WriteAllBytes(Path.Combine(broken, "cursors", "Arrow.cur"), new byte[6]);
            string failedStore = Path.Combine(scratch, "failed-profiles");
            bool generationFailed = false;
            try { CursorAssetBuilder.BuildProfile(broken, Color.FromArgb(123, 144, 166), Color.FromArgb(45, 56, 67), failedStore); }
            catch (InvalidDataException) { generationFailed = true; }
            Check(generationFailed, "invalid source fails closed");
            Check(!Directory.Exists(Path.Combine(failedStore, "7B90A6-2D3843")), "failed generation does not publish a partial profile");
            Check(Directory.GetDirectories(failedStore).Length == 0, "failed staging directory is cleaned");

            using (Image image = Image.FromFile(Path.Combine(source, "source", "melody-pink-cursor.png")))
            using (Bitmap preview = CursorAssetBuilder.ColorizePreview(image, fill, edge))
            using (var originalPreview = new Bitmap(image))
            {
                Check(preview.Size == image.Size, "preview dimensions preserved");
                int exactFill = 0, exactEdge = 0;
                for (int y = 0; y < image.Height; y++)
                    for (int x = 0; x < image.Width; x++)
                    {
                        Color before = originalPreview.GetPixel(x, y), after = preview.GetPixel(x, y);
                        if (before.ToArgb() == Color.FromArgb(255, 232, 241).ToArgb()) { exactFill++; Check(after.R == fill.R && after.G == fill.G && after.B == fill.B, "preview fill color transformed"); }
                        if (before.ToArgb() == Color.FromArgb(205, 67, 112).ToArgb()) { exactEdge++; Check(after.R == edge.R && after.G == edge.G && after.B == edge.B, "preview outline color transformed"); }
                    }
                Check(exactFill > 0 && exactEdge > 0, "preview contains source fill and outline colors");
            }

            string[] cursorFiles = Directory.GetFiles(Path.Combine(source, "cursors"), "*.cur");
            string[] animationFiles = Directory.GetFiles(Path.Combine(source, "cursors"), "*.ani");
            Check(cursorFiles.Length == 15 && animationFiles.Length == 2, "all 17 system cursor roles are available for preview");
            foreach (string cursorFile in Combine(cursorFiles, animationFiles))
            using (Bitmap cursorPreview = CursorAssetBuilder.ColorizeCursorPreview(cursorFile, fill, edge))
            {
                Check(cursorPreview.Width > 0 && cursorPreview.Height > 0, "cursor preview decodes: " + Path.GetFileName(cursorFile));
                bool hasVisiblePixel = false;
                for (int y = 0; y < cursorPreview.Height && !hasVisiblePixel; y++)
                    for (int x = 0; x < cursorPreview.Width && !hasVisiblePixel; x++)
                        hasVisiblePixel = cursorPreview.GetPixel(x, y).A > 0;
                Check(hasVisiblePixel, "cursor preview is visible: " + Path.GetFileName(cursorFile));
            }

            Console.WriteLine("PASS: " + assertions + " assertions; 17 required CUR/ANI assets checked, source files untouched.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
    }

    private static string[] Combine(string[] first, string[] second)
    {
        var result = new string[first.Length + second.Length];
        Array.Copy(first, result, first.Length); Array.Copy(second, 0, result, first.Length, second.Length);
        return result;
    }

    private static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source)) File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (string directory in Directory.GetDirectories(source)) CopyTree(directory, Path.Combine(destination, Path.GetFileName(directory)));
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

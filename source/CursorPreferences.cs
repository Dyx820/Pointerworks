using System;
using System.Drawing;
using System.IO;
using System.Collections.Generic;
using Microsoft.Win32;

internal sealed class CursorPreferences
{
    public Color Fill = Color.FromArgb(0, 0, 0);
    public Color Edge = Color.FromArgb(255, 255, 255);
    // New installs stay local-preview-only until the user applies a profile.
    public bool Enabled;
    public bool Startup;
    public string VectorFingerprint;
    public readonly Dictionary<string, CursorGeometrySettings> Geometry =
        new Dictionary<string, CursorGeometrySettings>(StringComparer.OrdinalIgnoreCase);

    internal static string FilePathOverride { get; set; }
    internal static string StartupKeyPathOverride { get; set; }
    private static string StartupKeyPath
    {
        get { return StartupKeyPathOverride ?? @"Software\Microsoft\Windows\CurrentVersion\Run"; }
    }
    private static string FilePath
    {
        get { return FilePathOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CodexCursorMelodyPink", "settings.ini"); }
    }
    internal static bool HasSavedPreferences { get { return File.Exists(FilePath); } }

    public static CursorPreferences Load()
    {
        var settings = new CursorPreferences();
        string path = FilePath;
        if (File.Exists(path))
        {
            foreach (string line in File.ReadAllLines(path))
            {
                int separator = line.IndexOf('=');
                if (separator <= 0) continue;
                string key = line.Substring(0, separator).Trim();
                string value = line.Substring(separator + 1).Trim();
                bool parsed;
                if (key == "Fill") settings.Fill = ParseColor(value, settings.Fill);
                else if (key == "Edge") settings.Edge = ParseColor(value, settings.Edge);
                else if (key == "Enabled" && bool.TryParse(value, out parsed)) settings.Enabled = parsed;
                else if (key == "Startup" && bool.TryParse(value, out parsed)) settings.Startup = parsed;
                else if (key == "VectorFingerprint" && IsFingerprint(value)) settings.VectorFingerprint = value.ToLowerInvariant();
                else if (key.StartsWith("Geometry.", StringComparison.OrdinalIgnoreCase))
                {
                    string roleName = key.Substring("Geometry.".Length).Trim();
                    CursorGeometrySettings geometry;
                    if (!String.IsNullOrEmpty(roleName) && CursorGeometrySettings.TryParse(roleName, value, out geometry))
                        settings.Geometry[roleName] = geometry;
                }
            }
        }
        settings.Startup = IsStartupEnabled();
        return settings;
    }

    public void Save()
    {
        string path = FilePath;
        string directory = Path.GetDirectoryName(path);
        Directory.CreateDirectory(directory);
        string temporary = path + ".new-" + Guid.NewGuid().ToString("N");
        string contents = "Fill=#" + Fill.R.ToString("X2") + Fill.G.ToString("X2") + Fill.B.ToString("X2") + Environment.NewLine
            + "Edge=#" + Edge.R.ToString("X2") + Edge.G.ToString("X2") + Edge.B.ToString("X2") + Environment.NewLine
            + "Enabled=" + Enabled.ToString() + Environment.NewLine
            + "Startup=" + Startup.ToString() + Environment.NewLine
            + "VectorFingerprint=" + (VectorFingerprint ?? String.Empty) + Environment.NewLine;
        foreach (KeyValuePair<string, CursorGeometrySettings> entry in Geometry)
        {
            if (String.IsNullOrWhiteSpace(entry.Key)) continue;
            contents += "Geometry." + entry.Key + "=" + entry.Value.ToStorageString() + Environment.NewLine;
        }
        File.WriteAllText(temporary, contents);
        try
        {
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public CursorGeometrySettings GetGeometry(string roleName)
    {
        if (String.IsNullOrWhiteSpace(roleName)) return CursorGeometrySettings.ForRole(roleName);
        CursorGeometrySettings value;
        if (!Geometry.TryGetValue(roleName, out value) || value == null)
        {
            value = CursorGeometrySettings.ForRole(roleName);
            Geometry[roleName] = value;
        }
        return value;
    }

    public CursorPreferences Clone()
    {
        CursorPreferences copy = new CursorPreferences();
        copy.Fill = Fill;
        copy.Edge = Edge;
        copy.Enabled = Enabled;
        copy.Startup = Startup;
        copy.VectorFingerprint = VectorFingerprint;
        foreach (KeyValuePair<string, CursorGeometrySettings> entry in Geometry)
            copy.Geometry[entry.Key] = entry.Value == null ? null : entry.Value.Clone();
        return copy;
    }

    public static void SetStartup(bool enabled)
    {
        if (!enabled)
        {
            RemoveStartupIfOwned(System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName);
            return;
        }
        string executablePath = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
        string command = StartupCommandFor(executablePath);
        using (RegistryKey run = Registry.CurrentUser.CreateSubKey(StartupKeyPath))
        {
            object value = run.GetValue("CodexCursorMelodyPink", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value == null)
            {
                run.SetValue("CodexCursorMelodyPink", command, RegistryValueKind.String);
                return;
            }
            if (run.GetValueKind("CodexCursorMelodyPink") != RegistryValueKind.String || !String.Equals(Convert.ToString(value), command, StringComparison.Ordinal))
                throw new InvalidOperationException("登录启动项已被其他程序占用，未覆盖现有值。");
        }
    }

    internal static void RemoveStartupIfOwned(string executablePath)
    {
        using (RegistryKey run = Registry.CurrentUser.OpenSubKey(StartupKeyPath, true))
        {
            if (run == null) return;
            object value = run.GetValue("CodexCursorMelodyPink", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value == null) return;
            if (run.GetValueKind("CodexCursorMelodyPink") != RegistryValueKind.String) return;
            if (String.Equals(Convert.ToString(value), StartupCommandFor(executablePath), StringComparison.Ordinal))
                run.DeleteValue("CodexCursorMelodyPink", false);
        }
    }

    internal static string StartupCommandFor(string executablePath)
    {
        return "\"" + executablePath + "\" --background";
    }

    private static bool IsStartupEnabled()
    {
        string executablePath = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
        using (RegistryKey run = Registry.CurrentUser.OpenSubKey(StartupKeyPath))
        {
            if (run == null || run.GetValue("CodexCursorMelodyPink", null, RegistryValueOptions.DoNotExpandEnvironmentNames) == null) return false;
            return run.GetValueKind("CodexCursorMelodyPink") == RegistryValueKind.String
                && String.Equals(Convert.ToString(run.GetValue("CodexCursorMelodyPink", null, RegistryValueOptions.DoNotExpandEnvironmentNames)), StartupCommandFor(executablePath), StringComparison.Ordinal);
        }
    }

    private static bool IsFingerprint(string value)
    {
        if (value == null || value.Length != 64) return false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;
        }
        return true;
    }

    private static Color ParseColor(string value, Color fallback)
    {
        try { return ColorTranslator.FromHtml(value); }
        catch { return fallback; }
    }
}

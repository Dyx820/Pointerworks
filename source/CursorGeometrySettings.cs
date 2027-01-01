using System;

/// <summary>
/// The editable geometry of one cursor role.  Geometry is deliberately kept
/// independent from the fill/edge palette so a template can be recoloured
/// without changing its shape.
/// </summary>
internal sealed class CursorGeometrySettings
{
    public const double MinScale = 0.5;
    public const double MaxScale = 2.0;
    public const double MinRotationDegrees = -180.0;
    public const double MaxRotationDegrees = 180.0;
    public const double MinStrokeScale = 0.5;
    public const double MaxStrokeScale = 3.0;
    public const double MinHotspot = 0.0;
    public const double MaxHotspot = 31.99;

    public double Scale;
    public double RotationDegrees;
    public double StrokeScale;
    public double HotspotX;
    public double HotspotY;
    // False means the renderer should continue using the role's native
    // hotspot.  This preserves fractional catalog hotspots that this legacy
    // preferences layer cannot represent by itself.
    public bool HotspotOverride;

    public CursorGeometrySettings(double scale, double rotationDegrees, double strokeScale, double hotspotX, double hotspotY)
        : this(scale, rotationDegrees, strokeScale, hotspotX, hotspotY, true)
    {
    }

    private CursorGeometrySettings(double scale, double rotationDegrees, double strokeScale, double hotspotX, double hotspotY, bool hotspotOverride)
    {
        Scale = Clamp(scale, MinScale, MaxScale, 1.0);
        RotationDegrees = Clamp(rotationDegrees, MinRotationDegrees, MaxRotationDegrees, 0.0);
        StrokeScale = Clamp(strokeScale, MinStrokeScale, MaxStrokeScale, 1.0);
        HotspotX = Clamp(hotspotX, MinHotspot, MaxHotspot, 0.0);
        HotspotY = Clamp(hotspotY, MinHotspot, MaxHotspot, 0.0);
        HotspotOverride = hotspotOverride;
    }

    public static CursorGeometrySettings Create(double scale, double rotationDegrees, double strokeScale,
        double hotspotX, double hotspotY, bool hotspotOverride)
    {
        return new CursorGeometrySettings(scale, rotationDegrees, strokeScale, hotspotX, hotspotY, hotspotOverride);
    }

    public static CursorGeometrySettings ForRole(string roleName)
    {
        if (CursorRoleCatalog.All != null)
        {
            for (int i = 0; i < CursorRoleCatalog.All.Length; i++)
            {
                CursorRoleDefinition role = CursorRoleCatalog.All[i];
                if (string.Equals(role.Name, roleName, StringComparison.OrdinalIgnoreCase))
                    return new CursorGeometrySettings(1.0, 0.0, 1.0, role.HotspotX, role.HotspotY, false);
            }
        }
        return new CursorGeometrySettings(1.0, 0.0, 1.0, 0.0, 0.0, false);
    }

    public CursorGeometrySettings Clone()
    {
        return new CursorGeometrySettings(Scale, RotationDegrees, StrokeScale, HotspotX, HotspotY, HotspotOverride);
    }

    public string ToStorageString()
    {
        return Scale.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) + ","
            + RotationDegrees.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) + ","
            + StrokeScale.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) + ","
            + HotspotX.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) + ","
            + HotspotY.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) + ","
            + HotspotOverride.ToString();
    }

    public static bool TryParse(string roleName, string value, out CursorGeometrySettings settings)
    {
        settings = ForRole(roleName);
        if (String.IsNullOrWhiteSpace(value)) return false;
        string[] parts = value.Split(',');
        if (parts.Length != 5 && parts.Length != 6) return false;
        double scale, rotation, stroke, hotspotX, hotspotY;
        if (!TryNumber(parts[0], out scale) || !TryNumber(parts[1], out rotation)
            || !TryNumber(parts[2], out stroke) || !TryNumber(parts[3], out hotspotX)
            || !TryNumber(parts[4], out hotspotY)) return false;
        bool hotspotOverride = true;
        if (parts.Length == 6 && !bool.TryParse(parts[5].Trim(), out hotspotOverride)) return false;
        // A legacy five-field row is an explicit user edit.  Only omitted
        // geometry rows use the role-native hotspot (HotspotOverride=false).
        settings = new CursorGeometrySettings(scale, rotation, stroke, hotspotX, hotspotY, hotspotOverride);
        return true;
    }

    private static bool TryNumber(string value, out double number)
    {
        return double.TryParse(value.Trim(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out number)
            && !double.IsNaN(number) && !double.IsInfinity(number);
    }

    private static double Clamp(double value, double min, double max, double fallback)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) value = fallback;
        if (value < min) return min;
        if (value > max) return max;
        return value;
    }
}

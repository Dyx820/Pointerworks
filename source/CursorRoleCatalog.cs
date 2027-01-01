using System;

internal sealed class CursorRoleDefinition
{
    public readonly string Name;
    public readonly string File;
    public readonly string Label;
    public readonly string Description;
    public readonly string Motion;
    public readonly uint Ocr;
    public readonly int HotspotX;
    public readonly int HotspotY;

    public bool IsAnimated { get { return File.EndsWith(".ani", StringComparison.OrdinalIgnoreCase); } }

    public CursorRoleDefinition(string name, string file, uint ocr, string label, string description, int hotspotX, int hotspotY)
    {
        Name = name;
        File = file;
        Ocr = ocr;
        Label = label;
        Description = description;
        HotspotX = hotspotX;
        HotspotY = hotspotY;
        Motion = IsAnimated ? "系统动画"
            : ocr == 0 ? "静态配色"
            : "点击/拖动";
    }
}

internal static class CursorRoleCatalog
{
    public static readonly CursorRoleDefinition[] All = {
        new CursorRoleDefinition("Arrow", "Arrow.cur", 32512, "普通", "选择与移动", 4, 3),
        new CursorRoleDefinition("Help", "Help.cur", 32651, "帮助", "上下文帮助", 4, 3),
        new CursorRoleDefinition("AppStarting", "AppStarting.ani", 32650, "后台", "程序启动中", 4, 3),
        new CursorRoleDefinition("Wait", "Wait.ani", 32514, "忙碌", "系统处理中", 16, 16),
        new CursorRoleDefinition("Crosshair", "Crosshair.cur", 32515, "十字", "精确定位", 16, 16),
        new CursorRoleDefinition("IBeam", "IBeam.cur", 32513, "文本", "选择或输入文本", 16, 16),
        new CursorRoleDefinition("NWPen", "NWPen.cur", 0, "手写", "笔输入", 7, 24),
        new CursorRoleDefinition("No", "No.cur", 32648, "禁用", "当前操作不可用", 16, 16),
        new CursorRoleDefinition("SizeNS", "SizeNS.cur", 32645, "竖向", "垂直调整大小", 16, 16),
        new CursorRoleDefinition("SizeWE", "SizeWE.cur", 32644, "横向", "水平调整大小", 16, 16),
        new CursorRoleDefinition("SizeNWSE", "SizeNWSE.cur", 32642, "斜 ↘", "向右下调整大小", 16, 16),
        new CursorRoleDefinition("SizeNESW", "SizeNESW.cur", 32643, "斜 ↙", "向左下调整大小", 16, 16),
        new CursorRoleDefinition("SizeAll", "SizeAll.cur", 32646, "移动", "移动窗口或对象", 16, 16),
        new CursorRoleDefinition("UpArrow", "UpArrow.cur", 32516, "替代选择", "替代选择指针", 16, 16),
        new CursorRoleDefinition("Hand", "Hand.cur", 32649, "链接", "链接和可点击项", 10, 7),
        new CursorRoleDefinition("Pin", "Pin.cur", 0, "位置", "位置或地图标记", 16, 28),
        new CursorRoleDefinition("Person", "Person.cur", 0, "人物", "人员或联系人", 16, 16)
    };
}

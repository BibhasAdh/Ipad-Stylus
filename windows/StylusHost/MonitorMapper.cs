using System.Runtime.InteropServices;

namespace StylusHost;

public readonly record struct MonitorRect(int Left, int Top, int Width, int Height, bool Primary, string Name);

/// <summary>Lists monitors (in physical pixels) and maps normalized pad coordinates onto one.</summary>
public static class MonitorMapper
{
    /// <summary>Monitors with the primary one first, then left to right.</summary>
    public static List<MonitorRect> List()
    {
        var result = new List<MonitorRect>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref RECT r, IntPtr data) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(hMon, ref mi))
            {
                var m = mi.rcMonitor;
                result.Add(new MonitorRect(m.left, m.top, m.right - m.left, m.bottom - m.top,
                    (mi.dwFlags & MONITORINFOF_PRIMARY) != 0, mi.szDevice));
            }
            return true;
        }, IntPtr.Zero);

        return result.OrderByDescending(m => m.Primary).ThenBy(m => m.Left).ThenBy(m => m.Top).ToList();
    }

    /// <summary>Maps x, y in 0..1 (relative to the iPad's active area) to screen pixels.</summary>
    public static (int X, int Y) Map(MonitorRect m, float nx, float ny)
    {
        nx = Math.Clamp(nx, 0f, 1f);
        ny = Math.Clamp(ny, 0f, 1f);
        int x = m.Left + (int)MathF.Round(nx * (m.Width - 1));
        int y = m.Top + (int)MathF.Round(ny * (m.Height - 1));
        return (x, y);
    }

    const uint MONITORINFOF_PRIMARY = 1;

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll")]
    static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX info);
}

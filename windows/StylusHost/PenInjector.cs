using System.ComponentModel;
using System.Runtime.InteropServices;

namespace StylusHost;

/// <summary>
/// Injects Windows Ink pen input through a synthetic pen device
/// (CreateSyntheticPointerDevice / InjectSyntheticPointerInput, Windows 10 1809+).
/// Keeps track of the pen's in-range / in-contact state so callers can just say
/// "hover here", "touch here", "lift", "leave".
/// </summary>
public sealed class PenInjector : IDisposable
{
    readonly IntPtr _device;

    public bool InRange { get; private set; }
    public bool InContact { get; private set; }
    int _lastX, _lastY;

    public unsafe PenInjector()
    {
        // Native sizeof(POINTER_TYPE_INFO): 152 on 64-bit, 144 on 32-bit.
        int expected = IntPtr.Size == 8 ? 152 : 144;
        if (sizeof(Native.POINTER_TYPE_INFO) != expected)
            throw new InvalidOperationException($"POINTER_TYPE_INFO is {sizeof(Native.POINTER_TYPE_INFO)} bytes, expected {expected}");

        _device = Native.CreateSyntheticPointerDevice(Native.PT_PEN, 1, Native.POINTER_FEEDBACK_DEFAULT);
        if (_device == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateSyntheticPointerDevice failed (needs Windows 10 1809 or later)");
    }

    /// <summary>Pen hovering above the surface at (x, y) screen pixels.</summary>
    public void Hover(int x, int y, int tiltX, int tiltY, bool eraser)
    {
        if (InContact) Lift(eraser);
        Inject(Native.POINTER_FLAG_INRANGE | Native.POINTER_FLAG_UPDATE, x, y, 0, tiltX, tiltY, eraser, false);
        InRange = true;
    }

    /// <summary>Pen touching the surface at (x, y) with pressure 0..1024.</summary>
    public void Contact(int x, int y, uint pressure, int tiltX, int tiltY, bool eraser, bool barrel)
    {
        if (!InRange)
        {
            // Windows expects the pen to come into range before it goes down.
            Inject(Native.POINTER_FLAG_INRANGE | Native.POINTER_FLAG_UPDATE, x, y, 0, tiltX, tiltY, eraser, false);
            InRange = true;
        }

        uint flags = Native.POINTER_FLAG_INRANGE | Native.POINTER_FLAG_INCONTACT | Native.POINTER_FLAG_FIRSTBUTTON;
        flags |= InContact ? Native.POINTER_FLAG_UPDATE : Native.POINTER_FLAG_DOWN;
        Inject(flags, x, y, Math.Max(pressure, 1u), tiltX, tiltY, eraser, barrel);
        InContact = true;
    }

    /// <summary>Pen lifts off the surface but stays in range.</summary>
    public void Lift(bool eraser)
    {
        if (!InContact) return;
        Inject(Native.POINTER_FLAG_INRANGE | Native.POINTER_FLAG_UP, _lastX, _lastY, 0, 0, 0, eraser, false);
        InContact = false;
    }

    /// <summary>Pen leaves the detection range.</summary>
    public void Leave(bool eraser)
    {
        if (InContact) Lift(eraser);
        if (!InRange) return;
        Inject(Native.POINTER_FLAG_UPDATE, _lastX, _lastY, 0, 0, 0, eraser, false);
        InRange = false;
    }

    void Inject(uint pointerFlags, int x, int y, uint pressure, int tiltX, int tiltY, bool eraser, bool barrel)
    {
        _lastX = x;
        _lastY = y;

        uint penFlags = 0;
        if (eraser) penFlags |= Native.PEN_FLAG_INVERTED | ((pointerFlags & Native.POINTER_FLAG_INCONTACT) != 0 ? Native.PEN_FLAG_ERASER : 0);
        if (barrel) penFlags |= Native.PEN_FLAG_BARREL;

        var info = new Native.POINTER_TYPE_INFO
        {
            type = Native.PT_PEN,
            penInfo = new Native.POINTER_PEN_INFO
            {
                pointerInfo = new Native.POINTER_INFO
                {
                    pointerType = Native.PT_PEN,
                    pointerId = 0,
                    pointerFlags = pointerFlags,
                    ptPixelLocation = new Native.POINT { x = x, y = y },
                },
                penFlags = penFlags,
                penMask = Native.PEN_MASK_PRESSURE | Native.PEN_MASK_TILT_X | Native.PEN_MASK_TILT_Y,
                pressure = pressure,
                tiltX = Math.Clamp(tiltX, -90, 90),
                tiltY = Math.Clamp(tiltY, -90, 90),
            },
        };

        if (!Native.InjectSyntheticPointerInput(_device, ref info, 1))
        {
            int err = Marshal.GetLastWin32Error();
            // ERROR_ACCESS_DENIED: the foreground window runs as administrator and we don't.
            Console.Error.WriteLine($"InjectSyntheticPointerInput failed: {new Win32Exception(err).Message} ({err})");
        }
    }

    public void Dispose()
    {
        try { Leave(false); } catch { /* best effort */ }
        Native.DestroySyntheticPointerDevice(_device);
    }

    static class Native
    {
        public const int PT_PEN = 3;
        public const int POINTER_FEEDBACK_DEFAULT = 1;

        public const uint POINTER_FLAG_INRANGE = 0x00000002;
        public const uint POINTER_FLAG_INCONTACT = 0x00000004;
        public const uint POINTER_FLAG_FIRSTBUTTON = 0x00000010;
        public const uint POINTER_FLAG_DOWN = 0x00010000;
        public const uint POINTER_FLAG_UPDATE = 0x00020000;
        public const uint POINTER_FLAG_UP = 0x00040000;

        public const uint PEN_FLAG_BARREL = 0x1;
        public const uint PEN_FLAG_INVERTED = 0x2;
        public const uint PEN_FLAG_ERASER = 0x4;

        public const uint PEN_MASK_PRESSURE = 0x1;
        public const uint PEN_MASK_TILT_X = 0x4;
        public const uint PEN_MASK_TILT_Y = 0x8;

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int x, y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINTER_INFO
        {
            public int pointerType;
            public uint pointerId;
            public uint frameId;
            public uint pointerFlags;
            public IntPtr sourceDevice;
            public IntPtr hwndTarget;
            public POINT ptPixelLocation;
            public POINT ptHimetricLocation;
            public POINT ptPixelLocationRaw;
            public POINT ptHimetricLocationRaw;
            public uint dwTime;
            public uint historyCount;
            public int InputData;
            public uint dwKeyStates;
            public ulong PerformanceCount;
            public int ButtonChangeType;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINTER_PEN_INFO
        {
            public POINTER_INFO pointerInfo;
            public uint penFlags;
            public uint penMask;
            public uint pressure;
            public uint rotation;
            public int tiltX;
            public int tiltY;
        }

        /// <summary>
        /// The native struct is { type; union { POINTER_TOUCH_INFO; POINTER_PEN_INFO; } }.
        /// The touch member is 24 bytes larger than the pen member, so pad to the union's size.
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        public unsafe struct POINTER_TYPE_INFO
        {
            public int type;
            public POINTER_PEN_INFO penInfo;
            fixed byte _unionPadding[24];
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr CreateSyntheticPointerDevice(int pointerType, uint maxCount, int mode);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool InjectSyntheticPointerInput(IntPtr device, ref POINTER_TYPE_INFO pointerInfo, uint count);

        [DllImport("user32.dll")]
        public static extern void DestroySyntheticPointerDevice(IntPtr device);
    }
}

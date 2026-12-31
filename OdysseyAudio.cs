using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace MyMouseShare
{
internal sealed class OdysseyAudio
{
    private delegate bool MonitorCallback(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorCallback callback, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplayDevices(string device, uint index, ref DisplayDevice display, uint flags);
    [DllImport("dxva2.dll")] private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint count);
    [DllImport("dxva2.dll")] private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr monitor, uint count, [Out] PhysicalMonitor[] physical);
    [DllImport("dxva2.dll")] private static extern bool DestroyPhysicalMonitors(uint count, PhysicalMonitor[] physical);
    [DllImport("dxva2.dll")] private static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr monitor, byte code, IntPtr type, out uint value, out uint max);
    [DllImport("dxva2.dll")] private static extern bool SetVCPFeature(IntPtr monitor, byte code, uint value);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public int Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string RegistryKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PhysicalMonitor
    {
        public IntPtr Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
    }

    private static bool IsOdyssey(IntPtr monitor)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
        return GetMonitorInfo(monitor, ref info) && OdysseyId(info) != null;
    }

    private static string OdysseyId(MonitorInfo info)
    {
        var device = new DisplayDevice { Size = Marshal.SizeOf(typeof(DisplayDevice)) };
        for (uint index = 0; EnumDisplayDevices(info.Device, index, ref device, 0); index++)
        {
            string[] parts = device.Id.Split('\\');
            if ((device.Flags & 1) != 0 && parts.Length > 1 &&
                (parts[1] == "SAM74AE" || parts[1] == "SAM74B1" ||
                 device.Description.IndexOf("Odyssey G95C", StringComparison.OrdinalIgnoreCase) >= 0))
                return parts[1];
        }
        return null;
    }


    private static bool WithMonitor(Func<IntPtr, bool> operation)
    {
        bool done = false;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, delegate(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data)
        {
            if (!IsOdyssey(monitor)) return true;
            uint count;
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(monitor, out count) || count == 0) return true;
            var physical = new PhysicalMonitor[count];
            if (!GetPhysicalMonitorsFromHMONITOR(monitor, count, physical)) return true;
            try
            {
                foreach (var panel in physical)
                {
                    if (operation(panel.Handle))
                    {
                        done = true;
                        return false;
                    }
                }
            }
            finally { DestroyPhysicalMonitors(count, physical); }
            return true;
        }, IntPtr.Zero);
        return done;
    }


    private readonly object gate = new object();
    private bool running;
    private bool? requestedLeft;

    internal void Select(bool left)
    {
        lock (gate)
        {
            requestedLeft = left;
            if (running) return;
            running = true;
            ThreadPool.QueueUserWorkItem(delegate { ApplyRequests(); });
        }
    }

    private void ApplyRequests()
    {
        while (true)
        {
            bool left;
            lock (gate)
            {
                if (!requestedLeft.HasValue)
                {
                    running = false;
                    return;
                }
                left = requestedLeft.Value;
                requestedLeft = null;
            }
            TrySelectPane(left);
        }
    }

    internal static bool TrySelectPane(bool left)
    {
        return WithMonitor(panel =>
        {
            uint layout, panes, current, maximum;
            if (!GetVCPFeatureAndVCPFeatureReply(panel, 0xE2, IntPtr.Zero, out layout, out maximum) || layout != 0x3501 ||
                !GetVCPFeatureAndVCPFeatureReply(panel, 0xE3, IntPtr.Zero, out panes, out maximum) || panes != 0x0001 ||
                !GetVCPFeatureAndVCPFeatureReply(panel, 0xE8, IntPtr.Zero, out current, out maximum) || maximum != 2 ||
                current > 1) return false;

            // This firmware reports left/right as 0/1 and accepts 2/1 when written.
            return current == (left ? 0u : 1u) || SetVCPFeature(panel, 0xE8, left ? 2u : 1u);
        });
    }
}
}

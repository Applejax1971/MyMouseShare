using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;

namespace MyMouseShare
{
    internal static class MouseKeys
    {
        private const uint GetMouseKeys = 0x0036, SetMouseKeys = 0x0037;
        private const uint Enabled = 0x00000001, Persist = 0x0001, Broadcast = 0x0002;

        [StructLayout(LayoutKind.Sequential)]
        private struct Settings
        {
            internal uint Size, Flags, MaxSpeed, TimeToMaxSpeed, ControlSpeed, Reserved1, Reserved2;
        }

        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SystemParametersInfo(uint action, uint size, ref Settings settings, uint flags);

        internal static void Refresh()
        {
            var original = new Settings { Size = (uint)Marshal.SizeOf(typeof(Settings)) };
            if (!SystemParametersInfo(GetMouseKeys, original.Size, ref original, 0))
                throw new Win32Exception();

            bool wasEnabled = (original.Flags & Enabled) != 0;
            if (wasEnabled)
            {
                var off = original;
                off.Flags &= ~Enabled;
                Apply(off, Broadcast);
                // Let Windows apply the temporary Off state before turning it back on.
                Thread.Sleep(2500);
            }

            var on = original;
            on.Flags |= Enabled;
            try { Apply(on, Persist | Broadcast); }
            catch (Win32Exception)
            {
                if (wasEnabled) SystemParametersInfo(SetMouseKeys, original.Size, ref original, Broadcast);
                throw;
            }
        }

        private static void Apply(Settings settings, uint flags)
        {
            if (!SystemParametersInfo(SetMouseKeys, settings.Size, ref settings, flags))
                throw new Win32Exception();
        }
    }
}

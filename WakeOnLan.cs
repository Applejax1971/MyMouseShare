using System;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Win32;

namespace MyMouseShare
{
    internal static class WakeOnLan
    {
        private const string Settings = @"Software\MyMouseShare\WakeAddresses";

        internal static string Read(string host)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(Settings))
                return key == null ? "" : (key.GetValue(host) as string ?? "");
        }

        internal static byte[] Configure(string host, string input)
        {
            string address = input.Trim().Replace("-", "").Replace(":", "");
            byte[] mac = null;
            if (address.Length != 0)
            {
                if (address.Length != 12 || !address.All(Uri.IsHexDigit))
                    throw new ArgumentException("Enter the receiving PC's six-byte Ethernet MAC address.");
                mac = Enumerable.Range(0, 6).Select(i => Convert.ToByte(address.Substring(i * 2, 2), 16)).ToArray();
                if ((mac[0] & 1) != 0 || mac.All(value => value == 0))
                    throw new ArgumentException("Enter a unicast Ethernet MAC address.");
            }

            using (var key = Registry.CurrentUser.CreateSubKey(Settings))
            {
                if (mac == null) key.DeleteValue(host, false);
                else key.SetValue(host, BitConverter.ToString(mac));
            }
            return mac;
        }

        internal static byte[] Packet(byte[] mac)
        {
            var packet = new byte[102];
            for (int i = 0; i < 6; i++) packet[i] = 255;
            for (int i = 6; i < packet.Length; i += mac.Length)
                Buffer.BlockCopy(mac, 0, packet, i, mac.Length);
            return packet;
        }

        internal static void Send(byte[] mac)
        {
            byte[] packet = Packet(mac);
            bool sent = false;
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up) continue;
                if (adapter.NetworkInterfaceType != NetworkInterfaceType.Ethernet &&
                    adapter.NetworkInterfaceType != NetworkInterfaceType.GigabitEthernet &&
                    adapter.NetworkInterfaceType != NetworkInterfaceType.Wireless80211) continue;

                foreach (var address in adapter.GetIPProperties().UnicastAddresses)
                {
                    if (address.Address.AddressFamily != AddressFamily.InterNetwork || address.IPv4Mask == null) continue;
                    byte[] mask = address.IPv4Mask.GetAddressBytes();
                    if (mask[3] >= 254) continue;
                    byte[] broadcast = address.Address.GetAddressBytes();
                    for (int i = 0; i < broadcast.Length; i++)
                        broadcast[i] |= (byte)~mask[i];

                    try
                    {
                        using (var udp = new UdpClient(new IPEndPoint(address.Address, 0)))
                        {
                            udp.EnableBroadcast = true;
                            sent |= udp.Send(packet, packet.Length, new IPEndPoint(new IPAddress(broadcast), 9)) == packet.Length;
                        }
                    }
                    catch (SocketException) { }
                }
            }
            if (!sent) throw new InvalidOperationException("Could not send a wake request over an active IPv4 LAN connection.");
        }
    }
}

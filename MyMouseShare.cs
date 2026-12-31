using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using System.Windows.Forms;

namespace MyMouseShare
{
    internal struct Packet
    {
        internal readonly byte Kind;
        internal readonly int A, B, C;
        internal readonly string Text;
        internal readonly byte[] Payload;
        internal Packet(byte kind, int a = 0, int b = 0, int c = 0)
        { Kind = kind; A = a; B = b; C = c; Text = null; Payload = null; }
        internal Packet(string text)
        { Kind = ClipboardText; A = B = C = 0; Text = text; Payload = null; }
        internal Packet(byte kind, byte[] payload, int b = 0, int c = 0)
        { Kind = kind; Payload = payload; A = payload.Length; B = b; C = c; Text = null; }

        internal bool IsFile { get { return (Kind >= FileOffer && Kind <= FileData) || Kind == DragOffer || Kind == DragCommit; } }
        internal const byte Ping = 1, Enter = 2, Leave = 3, Key = 4, Move = 5, Button = 6, Return = 7, ClipboardText = 8, FileOffer = 9, FileRead = 10, FileData = 11, ClipboardImage = 12, DragOffer = 13, DragCommit = 14, RefreshMouseKeys = 15;
    }

    internal sealed class Pairing
    {
        internal string Host, Pin;
        internal byte[] Secret;
        internal const int Port = 49174;
        private static readonly string Root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyMouseShare");

        internal static Pairing Local(X509Certificate2 certificate)
        {
            Directory.CreateDirectory(Root);
            string path = Path.Combine(Root, "receiver.key");
            byte[] secret;
            if (File.Exists(path))
                secret = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            else
            {
                secret = new byte[32];
                using (var random = RandomNumberGenerator.Create()) random.GetBytes(secret);
                File.WriteAllBytes(path, ProtectedData.Protect(secret, null, DataProtectionScope.CurrentUser));
            }
            return new Pairing { Host = Environment.MachineName, Pin = Fingerprint(certificate), Secret = secret };
        }

        internal static string Fingerprint(X509Certificate certificate)
        {
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(certificate.GetRawCertData())).Replace("-", "");
        }

        internal string Code { get { return String.Join("|", "MMS3", Host, Pin, Convert.ToBase64String(Secret)); } }

        internal static Pairing Parse(string text)
        {
            string[] fields = text.Trim().Split('|');
            if (fields.Length != 4 || fields[0] != "MMS3" || fields[1].Length > 253 ||
                Uri.CheckHostName(fields[1]) == UriHostNameType.Unknown ||
                !System.Text.RegularExpressions.Regex.IsMatch(fields[2], @"\A[0-9A-F]{64}\z"))
                throw new ArgumentException("Paste the complete pairing code from the receiving PC.");
            byte[] secret = Convert.FromBase64String(fields[3]);
            if (secret.Length != 32) throw new ArgumentException("The pairing code has an invalid length.");
            return new Pairing { Host = fields[1], Pin = fields[2], Secret = secret };
        }
    }

    internal sealed class Connection : IDisposable
    {
        private readonly TcpClient client;
        private readonly BlockingCollection<Packet> queue = new BlockingCollection<Packet>(256);
        private int closed;
        private volatile int capabilities;
        private volatile bool peerSupportsImages, peerSupportsDrag;
        private bool allowDrag;
        internal bool DragEnabled { get { return FilesEnabled && allowDrag && peerSupportsDrag; } }
        private const int DragSupportMarker = 0x44524148;
        internal volatile bool PeerSupportsMouseKeysRefresh;
        private const int MouseKeysSupportMarker = 0x4D4B4559;
        private int imageQueued;
        private const int ImageSupportMarker = 0x4D4D5349;
        internal bool ImagesEnabled { get { return ClipboardEnabled && peerSupportsImages; } }
        internal const int ImageLimit = 8 * 1024 * 1024;
        internal bool ClipboardEnabled { get { return (capabilities & 1) != 0; } }
        internal bool FilesEnabled { get { return (capabilities & 2) != 0; } }
        internal readonly FileExchange Files;
        internal const int ClipboardLimit = 128 * 1024;
        private static readonly Encoding ClipboardEncoding = new UTF8Encoding(false, true);
        internal bool Alive { get { return Volatile.Read(ref closed) == 0; } }

        internal Connection(TcpClient socket) { client = socket; Files = new FileExchange(this); }

        internal bool Send(Packet packet)
        {
            if (!Alive || (packet.Kind == Packet.RefreshMouseKeys && !PeerSupportsMouseKeysRefresh) ||
                (packet.Kind == Packet.ClipboardText && !ClipboardEnabled) ||
                (packet.IsFile && !FilesEnabled) ||
                ((packet.Kind == Packet.DragOffer || packet.Kind == Packet.DragCommit) && !DragEnabled)) return false;
            if (packet.Kind == Packet.ClipboardImage)
            {
                if (!ImagesEnabled || packet.A <= 0 || packet.A > ImageLimit ||
                    Interlocked.CompareExchange(ref imageQueued, 1, 0) != 0) return false;
                if (queue.TryAdd(packet)) return true;
                Interlocked.Exchange(ref imageQueued, 0);
                return false;
            }
            if (queue.TryAdd(packet)) return true;
            // Motion is replaceable. A lost release or state command requires a disconnect.
            if (packet.Kind == Packet.Move) return true;
            if (packet.Kind == Packet.ClipboardText || packet.IsFile) return false;
            Dispose();
            return false;
        }

        private static byte[] ReadExact(Stream stream, int size)
        {
            byte[] bytes = new byte[size];
            for (int offset = 0; offset < size;)
            {
                int count = stream.Read(bytes, offset, size - offset);
                if (count == 0) throw new EndOfStreamException();
                offset += count;
            }
            return bytes;
        }

        private static bool SameSecret(byte[] first, byte[] second)
        {
            int difference = 0;
            for (int i = 0; i < first.Length; i++) difference |= first[i] ^ second[i];
            return difference == 0;
        }

        internal void Run(Pairing pairing, X509Certificate2 certificate,
            Action ready, Action<Packet> receive, bool shareClipboard, bool shareFiles = false, bool shareDrag = false)
        {
            allowDrag = shareDrag;
            int supported = (shareClipboard ? 1 : 0) | (shareFiles ? 2 : 0);
            client.NoDelay = true;
            client.ReceiveTimeout = 4500;
            client.SendTimeout = 1500;
            RemoteCertificateValidationCallback validate = null;
            if (certificate == null)
                validate = (sender, peer, chain, errors) => peer != null && Pairing.Fingerprint(peer) == pairing.Pin;
            using (var secure = new SslStream(client.GetStream(), false, validate))
            {
                secure.ReadTimeout = 4500;
                secure.WriteTimeout = 1500;
                if (certificate == null)
                {
                    secure.AuthenticateAsClient(pairing.Host, null, SslProtocols.Tls12, false);
                    var hello = new byte[34];
                    hello[0] = 3;
                    hello[1] = (byte)supported;
                    Buffer.BlockCopy(pairing.Secret, 0, hello, 2, pairing.Secret.Length);
                    secure.Write(hello, 0, hello.Length);
                    byte[] reply = ReadExact(secure, 2);
                    if (reply[0] != 3 || reply[1] > 3) throw new AuthenticationException("Pairing was rejected.");
                    capabilities = supported & reply[1];
                }
                else
                {
                    secure.AuthenticateAsServer(certificate, false, SslProtocols.Tls12, false);
                    byte[] hello = ReadExact(secure, 34);
                    var peerSecret = new byte[32];
                    Buffer.BlockCopy(hello, 2, peerSecret, 0, peerSecret.Length);
                    if (hello[0] != 3 || hello[1] > 3 || !SameSecret(pairing.Secret, peerSecret))
                        throw new AuthenticationException("Pairing was rejected.");
                    capabilities = supported & hello[1];
                    secure.Write(new byte[] { 3, (byte)capabilities }, 0, 2);
                }
                secure.ReadTimeout = 2000;
                var writer = new Thread(() =>
                {
                    try
                    {
                        byte[] bytes = new byte[13];
                        bytes[0] = Packet.Ping;
                        // Older versions already ignore the header fields of Ping.
                        if (ClipboardEnabled)
                            Buffer.BlockCopy(BitConverter.GetBytes(ImageSupportMarker), 0, bytes, 1, 4);
                        if (FilesEnabled && allowDrag)
                            Buffer.BlockCopy(BitConverter.GetBytes(DragSupportMarker), 0, bytes, 5, 4);
                        if (certificate != null)
                            Buffer.BlockCopy(BitConverter.GetBytes(MouseKeysSupportMarker), 0, bytes, 9, 4);
                        secure.Write(bytes, 0, bytes.Length);
                        while (Alive)
                        {
                            Packet packet;
                            if (!queue.TryTake(out packet, 350)) packet = new Packet(Packet.Ping);
                            bytes[0] = packet.Kind;
                            byte[] text = packet.Kind == Packet.ClipboardText ? Encoding.UTF8.GetBytes(packet.Text) : null;
                            int argument = text == null ? packet.A : text.Length;
                            if (text != null && (!ClipboardEnabled || argument == 0 || argument > ClipboardLimit)) continue;
                            Buffer.BlockCopy(BitConverter.GetBytes(argument), 0, bytes, 1, 4);
                            Buffer.BlockCopy(BitConverter.GetBytes(packet.B), 0, bytes, 5, 4);
                            Buffer.BlockCopy(BitConverter.GetBytes(packet.C), 0, bytes, 9, 4);
                            secure.Write(bytes, 0, bytes.Length);
                            if (text != null) secure.Write(text, 0, text.Length);
                            if (packet.Payload != null && packet.Payload.Length != 0)
                                secure.Write(packet.Payload, 0, packet.Payload.Length);
                            if (packet.Kind == Packet.ClipboardImage) Interlocked.Exchange(ref imageQueued, 0);
                        }
                    }
                    catch (Exception) { Dispose(); }
                }) { IsBackground = true, Name = "MyMouseShare sender" };
                writer.Start();
                try
                {
                    ready();
                    while (Alive)
                    {
                        byte[] bytes = ReadExact(secure, 13);
                        if (bytes[0] == Packet.ClipboardText)
                        {
                            int length = BitConverter.ToInt32(bytes, 1);
                            if (!ClipboardEnabled || length <= 0 || length > ClipboardLimit)
                                throw new InvalidDataException("Invalid clipboard message.");
                            receive(new Packet(ClipboardEncoding.GetString(ReadExact(secure, length))));
                        }
                        else if (bytes[0] >= Packet.FileOffer && bytes[0] <= Packet.FileData)
                        {
                            byte kind = bytes[0];
                            int length = BitConverter.ToInt32(bytes, 1);
                            int minimum = kind == Packet.FileOffer ? 20 : kind == Packet.FileRead ? 28 : 0;
                            int maximum = kind == Packet.FileOffer ? FileOffer.MaxMetadata : kind == Packet.FileRead ? 28 : FileExchange.Chunk;
                            if (!FilesEnabled || length < minimum || length > maximum)
                                throw new InvalidDataException("Invalid file clipboard message.");
                            var packet = new Packet(kind, ReadExact(secure, length),
                                BitConverter.ToInt32(bytes, 5), BitConverter.ToInt32(bytes, 9));
                            if (!Files.Handle(packet)) receive(packet);
                        }
                        else if (bytes[0] == Packet.DragOffer || bytes[0] == Packet.DragCommit)
                        {
                            int length = BitConverter.ToInt32(bytes, 1);
                            if (!DragEnabled || (bytes[0] == Packet.DragOffer ?
                                length < 20 || length > FileOffer.MaxMetadata : length != 16))
                                throw new InvalidDataException("Invalid drag message.");
                            byte[] payload = ReadExact(secure, length);
                            if (bytes[0] == Packet.DragOffer) receive(new Packet(Packet.DragOffer, payload));
                            else Files.ApproveDrag(new Guid(payload));
                        }
                        else if (bytes[0] == Packet.ClipboardImage)
                        {
                            int length = BitConverter.ToInt32(bytes, 1);
                            if (!ImagesEnabled || length <= 0 || length > ImageLimit)
                                throw new InvalidDataException("Invalid clipboard image message.");
                            receive(new Packet(Packet.ClipboardImage, ReadExact(secure, length)));
                        }
                        else if (bytes[0] == Packet.Ping)
                        {
                            if (ClipboardEnabled && BitConverter.ToInt32(bytes, 1) == ImageSupportMarker)
                                peerSupportsImages = true;
                            if (certificate == null && BitConverter.ToInt32(bytes, 9) == MouseKeysSupportMarker)
                                PeerSupportsMouseKeysRefresh = true;
                            if (FilesEnabled && BitConverter.ToInt32(bytes, 5) == DragSupportMarker)
                                peerSupportsDrag = true;
                        }
                        else
                            receive(new Packet(bytes[0], BitConverter.ToInt32(bytes, 1),
                                BitConverter.ToInt32(bytes, 5), BitConverter.ToInt32(bytes, 9)));
                    }
                }
                finally
                {
                    Dispose();
                    writer.Join(1800);
                }
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref closed, 1) == 0) client.Close();
        }
    }

    internal static class Native
    {
        [StructLayout(LayoutKind.Sequential)] internal struct Point { internal int X, Y; }
        [StructLayout(LayoutKind.Sequential)] internal struct HookMouse
        { internal Point Point; internal uint Data, Flags, Time; internal UIntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)] internal struct HookKey
        { internal uint Virtual, Scan, Flags, Time; internal UIntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)] private struct Mouse
        { internal int X, Y; internal uint Data, Flags, Time; internal UIntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)] private struct Key
        { internal ushort Virtual, Scan; internal uint Flags, Time; internal UIntPtr Extra; }
        [StructLayout(LayoutKind.Explicit)] private struct Payload
        { [FieldOffset(0)] internal Mouse Mouse; [FieldOffset(0)] internal Key Key; }
        [StructLayout(LayoutKind.Sequential)] private struct Input
        { internal uint Type; internal Payload Data; }
        internal delegate IntPtr Hook(int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll", SetLastError = true)] internal static extern IntPtr SetWindowsHookEx(int type, Hook hook, IntPtr module, uint thread);
        [DllImport("user32.dll")] internal static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] internal static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] internal static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] internal static extern bool RegisterHotKey(IntPtr handle, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] internal static extern bool UnregisterHotKey(IntPtr handle, int id);
        [DllImport("user32.dll")] internal static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] internal static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] internal static extern uint GetClipboardSequenceNumber();
        [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] inputs, int size);

        internal static bool Down(int key) { return (GetAsyncKeyState(key) & 0x8000) != 0; }

        internal static bool InjectKey(int virtualKey, int scan, int flags)
        {
            if (virtualKey == 0xA0 || virtualKey == 0xA1 || virtualKey == 0x10)
            {
                // Windows expects Shift scan codes without the extended-key prefix.
                scan = virtualKey == 0xA1 || (virtualKey == 0x10 && scan == 0x36) ? 0x36 : 0x2A;
                flags &= ~1;
            }
            bool useScan = scan != 0 && virtualKey != 0x13;
            var key = new Key { Virtual = (ushort)(useScan ? 0 : virtualKey), Scan = (ushort)scan,
                Flags = (uint)(flags | (useScan ? 8 : 0)) };
            return Apply(new Input { Type = 1, Data = new Payload { Key = key } });
        }

        internal static bool InjectMouse(uint flags, int x = 0, int y = 0, int data = 0)
        {
            var mouse = new Mouse { Flags = flags, X = x, Y = y, Data = unchecked((uint)data) };
            return Apply(new Input { Data = new Payload { Mouse = mouse } });
        }

        private static bool Apply(Input input)
        {
            return SendInput(1, new[] { input }, Marshal.SizeOf(typeof(Input))) == 1;
        }
    }

    internal sealed class Receiver
    {
        private readonly Dictionary<int, Packet> held = new Dictionary<int, Packet>();
        private readonly Connection connection;
        private readonly Action<bool> pointerActivity, menuPointer;
        private readonly Action<int> dragEdge;
        private bool active;
        private int edge;
        private DateTime entered;

        internal Receiver(Connection link, Action<bool> trackPointer, Action<bool> trackMenu = null, Action<int> trackEdge = null)
        { connection = link; pointerActivity = trackPointer; menuPointer = trackMenu; dragEdge = trackEdge; }

        internal void Release()
        {
            foreach (Packet packet in held.Values)
            {
                if (packet.Kind == Packet.Key) Native.InjectKey(packet.A, packet.B, packet.C | 2);
                else Native.InjectMouse((uint)(packet.A << 1), data: packet.B);
            }
            held.Clear();
            if (active && pointerActivity != null) pointerActivity(false);
            if (active && dragEdge != null) dragEdge(0);
            active = false;
        }

        internal bool HasControl { get { return active; } }

        internal void Receive(Packet packet, bool dragging = false)
        {
            if (packet.Kind == Packet.Enter)
            {
                if (packet.A != -1 && packet.A != 1) throw new InvalidDataException();
                Release();
                edge = packet.C == 1 ? packet.A : 0;
                Rectangle bounds = Screen.PrimaryScreen.Bounds;
                Native.SetCursorPos(packet.A < 0 ? bounds.Right - 18 : bounds.Left + 18,
                    bounds.Top + (int)((bounds.Height - 1) * (Math.Max(0, Math.Min(1000, packet.B)) / 1000.0)));
                entered = DateTime.UtcNow;
                active = true;
                if (pointerActivity != null) pointerActivity(true);
                if (dragEdge != null) dragEdge(-edge);
                return;
            }
            if (packet.Kind == Packet.Leave) { Release(); return; }
            if (!active) return;
            switch (packet.Kind)
            {
                case Packet.Key:
                    if (packet.A < 1 || packet.A > 254 || packet.B < 0 || packet.B > 255 ||
                        (packet.C & ~3) != 0) throw new InvalidDataException();
                    int key = packet.A * 2 + (packet.C & 1);
                    if (Native.InjectKey(packet.A, packet.B, packet.C))
                    {
                        if ((packet.C & 2) == 0)
                        {
                            held[key] = packet;
                            if (menuPointer != null && (packet.A == 0x1B || packet.A == 0x0D))
                                menuPointer(false);
                        }
                        else held.Remove(key);
                    }
                    break;
                case Packet.Button:
                    HandleButton(packet);
                    break;
                case Packet.Move:
                    if (Math.Abs((long)packet.A) > 10000 || Math.Abs((long)packet.B) > 10000)
                        throw new InvalidDataException();
                    Native.InjectMouse(1, packet.A, packet.B);
                    Rectangle bounds = Screen.PrimaryScreen.Bounds;
                    int x = Cursor.Position.X;
                    if (!dragging && edge != 0 && held.Count == 0 && (DateTime.UtcNow - entered).TotalMilliseconds > 450 &&
                        (edge < 0 ? packet.A > 0 && x >= bounds.Right - 1 : packet.A < 0 && x <= bounds.Left))
                    {
                        Release();
                        connection.Send(new Packet(Packet.Return));
                    }
                    break;
                default: throw new InvalidDataException();
            }
        }

        private void HandleButton(Packet packet)
        {
            if (packet.A == 0x800 || packet.A == 0x1000)
            {
                if (packet.B < short.MinValue || packet.B > short.MaxValue) throw new InvalidDataException();
                Native.InjectMouse((uint)packet.A, data: packet.B);
                return;
            }
            bool down = packet.A == 2 || packet.A == 8 || packet.A == 32 || packet.A == 128;
            int flag = down ? packet.A : packet.A >> 1;
            if ((flag != 2 && flag != 8 && flag != 32 && flag != 128) ||
                (flag == 128 ? packet.B != 1 && packet.B != 2 : packet.B != 0))
                throw new InvalidDataException();
            int key = -flag * 3 - packet.B;
            if (Native.InjectMouse((uint)packet.A, data: packet.B))
            {
                if (down) held[key] = packet;
                else
                {
                    held.Remove(key);
                    if (menuPointer != null && (flag == 2 || flag == 8)) menuPointer(flag == 8);
                }
            }
        }
    }

    internal sealed partial class Desk : Form
    {
        private readonly TextBox pairing = new TextBox { Width = 430 };
        private readonly Label status = new Label { AutoSize = true, MaximumSize = new Size(460, 0) };
        private readonly CheckBox edges = new CheckBox { Text = "Switch at the screen edge", Checked = true, AutoSize = true };
        private readonly CheckBox shareFiles = new CheckBox { Text = "Share copied files on paste", Checked = true, AutoSize = true };
        private readonly CheckBox shareClipboard = new CheckBox { Text = "Share clipboard text and images", Checked = true, AutoSize = true };
        private readonly CheckBox showPing = new CheckBox { Text = "Ping the pointer when it arrives", Checked = true, AutoSize = true };
        private readonly CheckBox forcePointer = new CheckBox { Text = "Add a ring around the pointer while receiving", AutoSize = true };
        private readonly ClipboardBridge clipboard = new ClipboardBridge();
        private readonly CursorPing ping = new CursorPing();
        private readonly NotifyIcon tray;
        private readonly Icon mouseIcon;
        private readonly ToolStripMenuItem trayDisconnect;
        private bool exiting;
        private readonly CheckBox left = new CheckBox { Text = "Receiving PC is to the left", Checked = true, AutoSize = true };
        private readonly Button send = new Button { Text = "Connect", AutoSize = true };
        private readonly Button listen = new Button { Text = "Receive on this PC", AutoSize = true };
        private readonly Button stop = new Button { Text = "Disconnect", AutoSize = true, Enabled = false };
        private readonly Button copy = new Button { Text = "Copy pairing code", AutoSize = true, Enabled = false };
        private readonly System.Windows.Forms.Timer health = new System.Windows.Forms.Timer { Interval = 100 };
        private Native.Hook keyboardCallback, mouseCallback;
        private IntPtr keyboard, mouse;
        private TcpListener listener;
        private volatile Connection link;
        private CancellationTokenSource session;
        private bool sending, connected, remote, swallowF12, pendingSwitch;
        private readonly CheckBox refreshMouseKeys = new CheckBox
        {
            Text = "Refresh Windows Mouse Keys at startup and after sleep", AutoSize = true
        };
        private readonly System.Windows.Forms.Timer mouseKeysRefresh =
            new System.Windows.Forms.Timer { Interval = 1200 };
        private Task mouseKeysWork;
        private bool swallowRefresh;
        private bool refreshShortcutRegistered;
        private const int RefreshHotkeyId = 0x4D53;
        private readonly Label mouseKeysResult = new Label { AutoSize = true, MaximumSize = new Size(480, 0), Visible = false };
        private readonly ToolStripMenuItem mouseKeysTrayResult = new ToolStripMenuItem { Enabled = false, Visible = false };
        private DateTime switchDeadline;
        private DateTime nextWake;
        private byte[] wakeMac;
        private readonly OdysseyAudio audio = new OdysseyAudio();
        private readonly CheckBox followAudio = new CheckBox
        {
            Text = "Follow control with Odyssey audio (HDMI 1 + HDMI 2 PBP)", AutoSize = true
        };
        private readonly TextBox wakeAddress = new TextBox { Width = 235, MaxLength = 32 };
        private Thread worker;
        private readonly HashSet<uint> modifiers = new HashSet<uint>();
        private Point anchor, returnPoint;
        private DateTime cooldown;
        private int direction;
        private bool edgeSwitch;
        private bool leftHeld;
        private int receivingDragEdge;
        private bool receiverDragSource;
        private FileOffer pendingLocalDrop;
        private FileOffer receiverDropHint;
        private DateTime receiverHintDeadline;
        private readonly DragHint dropHint = new DragHint();
        private readonly System.Windows.Forms.Timer trackDropHint =
            new System.Windows.Forms.Timer { Interval = 30 };
        private DateTime localDropDeadline;
        private readonly DragEdge dragEdgeWindow;
        private readonly CheckBox shareDrag = new CheckBox
        {
            Text = "Allow cross-PC file drag and drop", AutoSize = true
        };

        private bool startingInTray;
        protected override bool ShowWithoutActivation { get { return startingInTray; } }

        internal Desk(bool startInTray = false, bool restoreStartup = false)
        {
            Text = "MyMouseShare 4.0";
            dragEdgeWindow = new DragEdge(HandOffDrag);
            using (Stream resource = typeof(Desk).Assembly.GetManifestResourceStream("MyMouseShare.ico"))
            using (var embedded = new Icon(resource))
                mouseIcon = (Icon)embedded.Clone();
            Icon = mouseIcon;
            var open = new ToolStripMenuItem("Open MyMouseShare", null, delegate { OpenFromTray(); });
            trayDisconnect = new ToolStripMenuItem("Disconnect", null, delegate { DisconnectByChoice(); }) { Enabled = false };
            var refresh = new ToolStripMenuItem("Refresh Mouse Keys now", null, delegate { StartMouseKeysRefresh(true); })
            {
                ShortcutKeyDisplayString = "Ctrl+Alt+F11"
            };
            var exit = new ToolStripMenuItem("Exit", null, delegate { exiting = true; Close(); });
            var menu = new ContextMenuStrip();
            menu.Items.AddRange(new ToolStripItem[] { open, trayDisconnect, refresh, mouseKeysTrayResult, new ToolStripSeparator(), exit });
            tray = new NotifyIcon { Icon = mouseIcon, Text = "MyMouseShare 4.0", ContextMenuStrip = menu, Visible = true };
            tray.DoubleClick += delegate { OpenFromTray(); };
            if (startInTray)
            {
                startingInTray = true;
                ShowInTaskbar = false;
                Opacity = 0;
                Shown += delegate
                {
                    Hide();
                    startingInTray = false;
                    Opacity = 1;
                };
            }
            ClientSize = new Size(560, 680);
            MinimumSize = new Size(500, 275);
            StartPosition = FormStartPosition.CenterScreen;
            var column = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, Padding = new Padding(13), AutoScroll = true };
            column.Controls.Add(new Label { Text = "Share your keyboard and mouse between two PCs", AutoSize = true,
                Font = new Font("Segoe UI", 12, FontStyle.Bold), Margin = new Padding(3, 4, 3, 12) });
            AddProfileControls(column);
            column.Controls.Add(new Label { Text = "Pairing code for a new PC", AutoSize = true });
            column.Controls.Add(pairing);
            column.Controls.Add(new Label { Text = "Receiving PC Ethernet MAC for wake (optional)", AutoSize = true });
            column.Controls.Add(wakeAddress);
            column.Controls.Add(followAudio);
            followAudio.Checked = (int)(Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\MyMouseShare", "FollowOdysseyAudio", 0) ?? 0) == 1;
            followAudio.CheckedChanged += delegate
            {
                Microsoft.Win32.Registry.SetValue(@"HKEY_CURRENT_USER\Software\MyMouseShare",
                    "FollowOdysseyAudio", followAudio.Checked ? 1 : 0);
            };
            savedPcs.SelectedIndexChanged += delegate { RefreshWakeAddress(); };
            pairing.TextChanged += delegate { RefreshWakeAddress(); };
            column.Controls.Add(left);
            column.Controls.Add(edges);
            column.Controls.Add(shareClipboard);
            column.Controls.Add(shareFiles);
            column.Controls.Add(shareDrag);
            const string dragPreferences = @"HKEY_CURRENT_USER\Software\MyMouseShare";
            shareDrag.Checked = Object.Equals(Microsoft.Win32.Registry.GetValue(dragPreferences, "ShareExplorerDropV2", 0), 1);
            shareDrag.CheckedChanged += delegate
            {
                Microsoft.Win32.Registry.SetValue(dragPreferences, "ShareExplorerDropV2", shareDrag.Checked ? 1 : 0);
            };
            column.Controls.Add(showPing);
            column.Controls.Add(forcePointer);
            column.Controls.Add(alwaysBackup);
            column.Controls.Add(reconnect);
            column.Controls.Add(refreshMouseKeys);
            column.Controls.Add(mouseKeysResult);
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 7, 0, 7) };
            row.Controls.AddRange(new Control[] { listen, copy, send, stop });
            column.Controls.Add(row);
            column.Controls.Add(status);
            Controls.Add(column);
            MainMenuStrip = HelpCenter.Menu(this);
            Controls.Add(MainMenuStrip);
            Font = new Font("Segoe UI", 9);
            status.Text = "Choose Receive on the other PC, then paste its pairing code here.";
            forcePointer.CheckedChanged += delegate { ping.ForcePointer = forcePointer.Checked; };
            LoadSetup();
            RefreshWakeAddress();
            ping.AlwaysBackup = alwaysBackup.Checked;
            alwaysBackup.CheckedChanged += delegate
            {
                ping.AlwaysBackup = alwaysBackup.Checked;
                Remember(setup.Mode, setup.Selected);
            };
            reconnect.CheckedChanged += delegate { Remember(setup.Mode, setup.Selected); };
            if (restoreStartup) Shown += delegate { RestoreStartupRole(); };
            const string preferences = @"HKEY_CURRENT_USER\Software\MyMouseShare";
            refreshMouseKeys.Checked = Object.Equals(
                Microsoft.Win32.Registry.GetValue(preferences, "RefreshMouseKeys", 0), 1);
            refreshMouseKeys.CheckedChanged += delegate
            {
                Microsoft.Win32.Registry.SetValue(preferences, "RefreshMouseKeys", refreshMouseKeys.Checked ? 1 : 0);
                ScheduleMouseKeysRefresh();
            };
            mouseKeysRefresh.Tick += delegate
            {
                mouseKeysRefresh.Stop();
                if (!refreshMouseKeys.Checked) return;
                StartMouseKeysRefresh(false);
            };
            Shown += delegate { ScheduleMouseKeysRefresh(); };
            Microsoft.Win32.SystemEvents.PowerModeChanged += MouseKeysPowerChanged;
            Microsoft.Win32.SystemEvents.SessionSwitch += MouseKeysSessionChanged;
            send.Click += delegate { Guard(StartSender); };
            listen.Click += delegate { Guard(StartReceiver); };
            stop.Click += delegate { DisconnectByChoice(); };
            copy.Click += delegate { Guard(() => clipboard.CopyPairingCode(pairing.Text)); };
            health.Tick += delegate
            {
                if (remote && (link == null || !link.Alive)) Local();
                if (link != null) clipboard.Publish(link);
                if (pendingLocalDrop != null && DateTime.UtcNow >= localDropDeadline) pendingLocalDrop = null;
                bool draggingFile = sending ? leftHeld : Native.Down(1);
                int side = link != null && link.Alive && link.DragEnabled && draggingFile && pendingLocalDrop == null
                    ? (sending ? (!remote && edgeSwitch ? direction : 0) : !receiverDragSource ? receivingDragEdge : 0) : 0;
                dragEdgeWindow.SetSide(side);
                if (!pendingSwitch) return;
                if (DateTime.UtcNow > switchDeadline) pendingSwitch = false;
                else if (connected && !swallowF12 && modifiers.Count == 0)
                {
                    pendingSwitch = false;
                    Point cursor = Cursor.Position;
                    Remote(cursor, Screen.FromPoint(cursor).Bounds);
                }
            };
            health.Start();
            trackDropHint.Tick += delegate
            {
                if (link == null || !link.Alive || DateTime.UtcNow >= receiverHintDeadline)
                    receiverDropHint = null;
                var pending = pendingLocalDrop ?? receiverDropHint;
                dropHint.Track(pending == null ? 0 : pending.Files.Length);
            };
            trackDropHint.Start();
        }

        private void Guard(Action action)
        {
            try { action(); }
            catch (Exception error) { Stop(error.Message); }
        }

        private void Post(Action action)
        {
            if (!IsHandleCreated || IsDisposed) return;
            try { BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }

        private CancellationToken BeginSession(bool sender)
        {
            sending = sender;
            shareDrag.Enabled = false;
            wakeAddress.Enabled = followAudio.Enabled = false;
            session = new CancellationTokenSource();
            send.Enabled = listen.Enabled = left.Enabled = edges.Enabled = shareClipboard.Enabled = shareFiles.Enabled = false;
            clipboard.Reset();
            stop.Enabled = trayDisconnect.Enabled = true;
            pairing.ReadOnly = true;
            SetProfileControls(false);
            return session.Token;
        }

        private void StartReceiver()
        {
            X509Certificate2 certificate = null;
            using (var store = new X509Store(StoreName.My, StoreLocation.CurrentUser))
            {
                store.Open(OpenFlags.ReadOnly);
                foreach (X509Certificate2 candidate in store.Certificates)
                {
                    if (candidate.Subject == "CN=MyMouseShare " + Environment.MachineName &&
                        candidate.HasPrivateKey && candidate.NotAfter > DateTime.Now)
                    {
                        certificate = candidate;
                        break;
                    }
                    candidate.Dispose();
                }
            }
            if (certificate == null) throw new InvalidOperationException("Run Install-MyMouseShare.cmd before receiving.");
            var details = Pairing.Local(certificate);
            var endpoint = new TcpListener(IPAddress.Any, Pairing.Port);
            endpoint.Start(2);
            listener = endpoint;
            bool share = shareClipboard.Checked;
            bool files = shareFiles.Checked;
            bool drag = shareDrag.Checked;
            CancellationToken token = BeginSession(false);
            pairing.Text = details.Code;
            copy.Enabled = true;
            Remember("receive", setup.Selected);
            status.Text = "Ready. Copy the pairing code to the PC with the keyboard and mouse.";
            RunWorker(() =>
            {
                using (certificate)
                {
                    while (!token.IsCancellationRequested)
                    {
                        TcpClient socket;
                        try { socket = endpoint.AcceptTcpClient(); }
                        catch (SocketException) { if (token.IsCancellationRequested) break; throw; }
                        using (var connection = new Connection(socket))
                        {
                            using (token.Register(connection.Dispose))
                            {
                                var receiver = new Receiver(connection, active => Post(() =>
                                {
                                    if (token.IsCancellationRequested) return;
                                    ping.Track(active);
                                    if (active && showPing.Checked) ping.Pulse();
                                }), open => Post(() =>
                                {
                                    if (!token.IsCancellationRequested) ping.TrackMenu(open);
                                }), side => Post(() =>
                                {
                                    if (token.IsCancellationRequested) return;
                                    receivingDragEdge = side;
                                    receiverDragSource = false;
                                }));
                                FileOffer incomingDrag = null;
                                DateTime incomingDeadline = DateTime.MinValue;
                                try
                                {
                                    connection.Run(details, certificate,
                                        () => Post(() =>
                                        {
                                            if (token.IsCancellationRequested || !connection.Alive) return;
                                            clipboard.Reset();
                                            link = connection;
                                            status.Text = "Paired. Keyboard and mouse are ready." + ClipboardStatus(connection);
                                        }), packet =>
                                        {
                                            if (packet.Kind == Packet.ClipboardText || packet.Kind == Packet.ClipboardImage) Post(() =>
                                            {
                                                if (!token.IsCancellationRequested && connection.Alive && link == connection)
                                                    clipboard.Apply(packet);
                                            });
                                            else if (packet.Kind == Packet.FileOffer) ReceiveFiles(connection, packet.Payload, token);
                                            else if (packet.Kind == Packet.RefreshMouseKeys)
                                            {
                                                if (receiver.HasControl && packet.A == 0 && packet.B == 0 && packet.C == 0)
                                                    Post(() =>
                                                    {
                                                        if (!token.IsCancellationRequested && connection.Alive && link == connection)
                                                            StartMouseKeysRefresh(true);
                                                    });
                                            }
                                            else if (packet.Kind == Packet.DragOffer)
                                            {
                                                if (receiver.HasControl)
                                                {
                                                    incomingDrag = FileOffer.Decode(packet.Payload);
                                                    incomingDeadline = DateTime.UtcNow.AddSeconds(20);
                                                    FileOffer pending = incomingDrag;
                                                    DateTime deadline = incomingDeadline;
                                                    Post(() =>
                                                    {
                                                        if (token.IsCancellationRequested || !connection.Alive || link != connection) return;
                                                        receiverDropHint = pending;
                                                        receiverHintDeadline = deadline;
                                                        status.Text = "File selection received. Release on the desktop or in Explorer.";
                                                    });
                                                }
                                            }
                                            else
                                            {
                                                if (incomingDrag != null && (packet.Kind == Packet.Enter ||
                                                    packet.Kind == Packet.Leave || DateTime.UtcNow >= incomingDeadline))
                                                {
                                                    incomingDrag = null;
                                                    Post(() => ClearDropHint(connection, "File drop canceled."));
                                                }
                                                if (incomingDrag != null && packet.Kind == Packet.Key && packet.A == 0x1B)
                                                {
                                                    incomingDrag = null;
                                                    Post(() => ClearDropHint(connection, "File drop canceled."));
                                                }
                                                else if (incomingDrag != null && packet.Kind == Packet.Button && packet.A == 4)
                                                {
                                                    FileOffer drop = incomingDrag;
                                                    incomingDrag = null;
                                                    Point point = Cursor.Position;
                                                    Post(() => CompleteDrop(connection, drop, point, token));
                                                }
                                                else receiver.Receive(packet, incomingDrag != null);
                                            }
                                        }, share, files, drag);
                                }
                                catch (Exception) { }
                                finally
                                {
                                    receiver.Release();
                                    Post(() =>
                                    {
                                        clipboard.ClearRemoteFiles(connection);
                                        if (link == connection) link = null;
                                    });
                                }
                            }
                        }
                        SetStatus(token, "Waiting for the paired PC to reconnect.");
                    }
                }
            }, token);
        }

        private void RefreshWakeAddress()
        {
            if (session != null) return;
            var saved = savedPcs.SelectedItem as SavedPc;
            string code = saved != null && String.IsNullOrWhiteSpace(pairing.Text) ? saved.Code : pairing.Text;
            try { wakeAddress.Text = WakeOnLan.Read(Pairing.Parse(code).Host); }
            catch (Exception) { wakeAddress.Clear(); }
        }

        private void RequestWake()
        {
            if (wakeMac == null || DateTime.UtcNow < nextWake) return;
            nextWake = DateTime.UtcNow.AddSeconds(3);
            byte[] mac = wakeMac;
            CancellationToken token = session.Token;
            ThreadPool.QueueUserWorkItem(delegate
            {
                if (token.IsCancellationRequested) return;
                try { WakeOnLan.Send(mac); }
                catch (Exception error) { SetStatus(token, error.Message); }
            });
        }

        private void StartSender()
        {
            var saved = savedPcs.SelectedItem as SavedPc;
            bool useSaved = saved != null && String.IsNullOrWhiteSpace(pairing.Text);
            Pairing details = Pairing.Parse(useSaved ? saved.Code : pairing.Text);
            string displayName = useSaved ? saved.Alias : details.Host;
            wakeMac = WakeOnLan.Configure(details.Host, wakeAddress.Text);
            nextWake = DateTime.MinValue;
            direction = left.Checked ? -1 : 1;
            edgeSwitch = edges.Checked;
            bool share = shareClipboard.Checked;
            bool files = shareFiles.Checked;
            bool drag = shareDrag.Checked;
            CancellationToken token = BeginSession(true);
            InstallHooks();
            status.Text = "Connecting to " + displayName + "…";
            RunWorker(() =>
            {
                while (!token.IsCancellationRequested)
                {
                    using (var socket = new TcpClient())
                    using (token.Register(socket.Close))
                    {
                        try
                        {
                            IAsyncResult pending = socket.BeginConnect(details.Host, Pairing.Port, null, null);
                            using (var ready = pending.AsyncWaitHandle)
                            {
                                if (WaitHandle.WaitAny(new[] { ready, token.WaitHandle }, 2800) != 0)
                                    throw new IOException("Connection timed out.");
                                socket.EndConnect(pending);
                            }
                            using (var connection = new Connection(socket))
                            {
                                connection.Run(details, null, () => Post(() =>
                                {
                                    if (token.IsCancellationRequested) return;
                                    clipboard.Reset();
                                    link = connection;
                                    connected = true;
                                    if (followAudio.Checked) audio.Select(direction > 0);
                                    RememberConnection(details, useSaved ? saved : null);
                                    status.Text = "Connected to " + displayName +
                                        "." + ClipboardStatus(connection) + " " +
                                        "Press Ctrl+Alt+F12 to switch.";
                                }), packet =>
                                {
                                    if (packet.Kind == Packet.ClipboardText || packet.Kind == Packet.ClipboardImage) Post(() =>
                                            {
                                                if (!token.IsCancellationRequested && connection.Alive && link == connection)
                                                    clipboard.Apply(packet);
                                            });
                                            else if (packet.Kind == Packet.FileOffer) ReceiveFiles(connection, packet.Payload, token);
                                    else if (packet.Kind == Packet.DragOffer)
                                    {
                                        FileOffer incoming = FileOffer.Decode(packet.Payload);
                                        Post(() =>
                                        {
                                            if (token.IsCancellationRequested || link != connection ||
                                                !connection.Alive || !remote || !leftHeld) return;
                                            Local();
                                            pendingLocalDrop = incoming;
                                            localDropDeadline = DateTime.UtcNow.AddSeconds(20);
                                            status.Text = "Release on the desktop or in the destination Explorer folder.";
                                        });
                                    }
                                    else if (packet.Kind == Packet.Return) Post(() => { if (link == connection) Local(); });
                                    else throw new InvalidDataException();
                                }, share, files, drag);
                            }
                        }
                        catch (Exception error)
                        {
                            SetStatus(token, "Waiting for " + details.Host + ". " + error.Message);
                        }
                        finally
                        {
                            Post(() =>
                            {
                                if (token.IsCancellationRequested) return;
                                Local();
                                clipboard.ClearRemoteFiles(link);
                                link = null;
                                connected = false;
                            });
                        }
                    }
                    if (token.WaitHandle.WaitOne(1200)) break;
                }
            }, token);
        }

        private void ReceiveFiles(Connection connection, byte[] payload, CancellationToken token)
        {
            FileOffer files = FileOffer.Decode(payload);
            Post(() =>
            {
                if (!token.IsCancellationRequested && connection.Alive && link == connection)
                    clipboard.ApplyFiles(connection, files);
            });
        }

        private static string ClipboardStatus(Connection connection)
        {
            if (connection.FilesEnabled && connection.ClipboardEnabled) return " Text and file clipboard sharing is on.";
            if (connection.FilesEnabled) return " File clipboard sharing is on.";
            if (connection.ClipboardEnabled) return " Text clipboard sharing is on.";
            return "";
        }

        private void RunWorker(Action work, CancellationToken token)
        {
            worker = new Thread(() =>
            {
                try { work(); }
                catch (Exception error) { Post(() => { if (!token.IsCancellationRequested) Stop(error.Message); }); }
            }) { IsBackground = true, Name = "MyMouseShare connection" };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }

        private void SetStatus(CancellationToken token, string text)
        { Post(() => { if (!token.IsCancellationRequested) status.Text = text; }); }

        private void InstallHooks()
        {
            modifiers.Clear();
            for (uint key = 0xA2; key <= 0xA5; key++)
                if (Native.Down((int)key)) modifiers.Add(key);
            keyboardCallback = Keyboard;
            mouseCallback = Mouse;
            IntPtr module = Native.GetModuleHandle(null);
            keyboard = Native.SetWindowsHookEx(13, keyboardCallback, module, 0);
            mouse = Native.SetWindowsHookEx(14, mouseCallback, module, 0);
            if (keyboard == IntPtr.Zero || mouse == IntPtr.Zero)
                throw new InvalidOperationException("Windows could not start the keyboard and mouse hooks.");
        }

        private void Stop(string message)
        {
            bool wasReceiving = listener != null;
            Local();
            ping.Track(false);
            if (session != null) session.Cancel();
            session = null;
            if (listener != null) listener.Stop();
            listener = null;
            if (link != null) link.Dispose();
            clipboard.ClearRemoteFiles(null);
            link = null;
            sending = connected = pendingSwitch = swallowF12 = swallowRefresh = false;
            wakeMac = null;
            wakeAddress.Enabled = followAudio.Enabled = true;
            shareDrag.Enabled = true;
            leftHeld = receiverDragSource = false;
            receivingDragEdge = 0;
            pendingLocalDrop = null;
            dragEdgeWindow.Hide();
            receiverDropHint = null;
            dropHint.Hide();
            modifiers.Clear();
            if (keyboard != IntPtr.Zero) Native.UnhookWindowsHookEx(keyboard);
            if (mouse != IntPtr.Zero) Native.UnhookWindowsHookEx(mouse);
            keyboard = mouse = IntPtr.Zero;
            send.Enabled = listen.Enabled = left.Enabled = edges.Enabled = shareClipboard.Enabled = shareFiles.Enabled = true;
            pairing.ReadOnly = false;
            if (wasReceiving) pairing.Clear();
            SetProfileControls(true);
            stop.Enabled = copy.Enabled = trayDisconnect.Enabled = false;
            status.Text = message;
        }

        internal void OpenFromTray()
        {
            ScheduleMouseKeysRefresh();
            WindowState = FormWindowState.Normal;
            ShowInTaskbar = true;
            Rectangle work = Screen.FromRectangle(Bounds).WorkingArea;
            Rectangle overlap = Rectangle.Intersect(Bounds, work);
            if (overlap.Width < Math.Min(160, Width) ||
                Top < work.Top || Top > work.Bottom - 32)
            {
                work = Screen.FromPoint(Cursor.Position).WorkingArea;
                Location = new Point(work.Left + Math.Max(0, (work.Width - Width) / 2),
                    work.Top + Math.Max(0, (work.Height - Height) / 2));
            }
            Show();
            Activate();
        }

        protected override void OnHandleCreated(EventArgs args)
        {
            base.OnHandleCreated(args);
            refreshShortcutRegistered = Native.RegisterHotKey(Handle, RefreshHotkeyId, 0x4003, 0x7A);
        }

        protected override void OnHandleDestroyed(EventArgs args)
        {
            if (refreshShortcutRegistered) Native.UnregisterHotKey(Handle, RefreshHotkeyId);
            refreshShortcutRegistered = false;
            base.OnHandleDestroyed(args);
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x0312 && message.WParam.ToInt32() == RefreshHotkeyId)
            {
                RefreshControlledPointer();
                return;
            }
            const int SystemCommand = 0x0112, Minimize = 0xF020, Size = 0x0005, SizeMinimized = 1;
            if (tray != null && message.Msg == SystemCommand && (message.WParam.ToInt64() & 0xFFF0) == Minimize)
            {
                Hide();
                return;
            }
            bool minimized = message.Msg == Size && message.WParam.ToInt64() == SizeMinimized;
            base.WndProc(ref message);
            if (minimized && tray != null && Visible)
                BeginInvoke(new Action(() =>
                {
                    if (WindowState == FormWindowState.Minimized) Hide();
                }));
        }

        private void RefreshControlledPointer()
        {
            if (!remote)
            {
                StartMouseKeysRefresh(true);
                return;
            }
            if (Relay(new Packet(Packet.RefreshMouseKeys)))
                SetMouseKeysResult("Mouse Keys refresh requested on the receiving PC.");
            else
                SetMouseKeysResult("Update the receiving PC to use the Mouse Keys shortcut across PCs.");
        }

        private void StartMouseKeysRefresh(bool manual)
        {
            mouseKeysRefresh.Stop();
            if (mouseKeysWork != null && !mouseKeysWork.IsCompleted)
            {
                if (manual) tray.ShowBalloonTip(2500, "Mouse Keys", "Refresh already in progress.", ToolTipIcon.Info);
                return;
            }

            SetMouseKeysResult("Mouse Keys refresh in progress…");
            mouseKeysWork = Task.Run(() =>
            {
                try
                {
                    MouseKeys.Refresh();
                    Post(() =>
                    {
                        SetMouseKeysResult("Mouse Keys refresh completed at " + DateTime.Now.ToString("T") + ".");
                        if (manual) tray.ShowBalloonTip(2500, "Mouse Keys", "Refresh complete.", ToolTipIcon.Info);
                    });
                }
                catch (System.ComponentModel.Win32Exception error)
                {
                    Post(() =>
                    {
                        SetMouseKeysResult("Mouse Keys refresh failed. " + error.Message);
                        tray.ShowBalloonTip(4000, "Mouse Keys refresh failed", error.Message, ToolTipIcon.Warning);
                    });
                }
            });
        }

        private void SetMouseKeysResult(string result)
        {
            mouseKeysResult.Text = result;
            mouseKeysResult.Visible = true;
            mouseKeysTrayResult.Text = result;
            mouseKeysTrayResult.Visible = true;
        }

        private void ScheduleMouseKeysRefresh()
        {
            mouseKeysRefresh.Stop();
            if (refreshMouseKeys.Checked) mouseKeysRefresh.Start();
        }

        private void MouseKeysPowerChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs args)
        {
            if (args.Mode == Microsoft.Win32.PowerModes.Resume) Post(ScheduleMouseKeysRefresh);
        }

        private void MouseKeysSessionChanged(object sender, Microsoft.Win32.SessionSwitchEventArgs args)
        {
            if (args.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock) Post(ScheduleMouseKeysRefresh);
        }

        protected override void OnFormClosing(FormClosingEventArgs args)
        {
            if (args.CloseReason == CloseReason.UserClosing && !exiting)
            {
                args.Cancel = true;
                Hide();
                base.OnFormClosing(args);
                return;
            }
            Microsoft.Win32.SystemEvents.PowerModeChanged -= MouseKeysPowerChanged;
            Microsoft.Win32.SystemEvents.SessionSwitch -= MouseKeysSessionChanged;
            mouseKeysRefresh.Dispose();
            if (mouseKeysWork != null) mouseKeysWork.Wait(3000);
            Remember(setup.Mode, setup.Selected);
            Stop("Closed.");
            ping.Close();
            if (worker != null) worker.Join(2300);
            tray.Visible = false;
            tray.ContextMenuStrip.Dispose();
            tray.Dispose();
            mouseIcon.Dispose();
            health.Stop();
            dragEdgeWindow.Dispose();
            trackDropHint.Dispose();
            dropHint.Dispose();
            base.OnFormClosing(args);
        }

        private void HandOffDrag(FileOffer offer)
        {
            Connection connection = link;
            if (connection == null || !connection.DragEnabled || !dragEdgeWindow.Visible ||
                (sending ? remote || !leftHeld : receivingDragEdge == 0 || receiverDragSource || !Native.Down(1))) return;

            // Cancel the original Explorer drag. The destination never injects a button-down.
            if (!Native.InjectKey(0x1B, 1, 0)) return;
            Native.InjectKey(0x1B, 1, 2);
            dragEdgeWindow.Hide();
            if (sending)
            {
                Remote(Cursor.Position, Screen.PrimaryScreen.Bounds);
                if (!remote) return;
                if (!connection.Files.OfferDrag(offer)) Local();
                else status.Text = "File selection sent. Keep holding until you are over the destination Explorer folder.";
            }
            else
            {
                receiverDragSource = connection.Files.OfferDrag(offer);
                if (receiverDragSource)
                    status.Text = "File selection sent. Keep holding until you are over the destination Explorer folder.";
            }
        }

        private void ClearDropHint(Connection connection, string message)
        {
            if (link != connection) return;
            receiverDropHint = null;
            dropHint.Hide();
            status.Text = message;
        }

        private void CompleteDrop(Connection connection, FileOffer offer, Point position, CancellationToken token)
        {
            if (token.IsCancellationRequested || connection == null || !connection.Alive || link != connection) return;
            ClearDropHint(connection, "Checking the Explorer drop location…");
            var worker = new Thread(() =>
            {
                try
                {
                    string folder = ExplorerDrop.FolderAt(position);
                    if (token.IsCancellationRequested || !connection.Alive) return;
                    if (folder == null)
                    {
                        SetStatus(token, "Drop canceled. Release on the desktop or in a single-tab Explorer folder.");
                        return;
                    }
                    if (!connection.Send(new Packet(Packet.DragCommit, offer.Id.ToByteArray()))) return;
                    SetStatus(token, "Copying " + offer.Files.Length + " file(s) to " + folder);
                    ExplorerDrop.Copy(folder, connection.Files, offer, token);
                    SetStatus(token, "Dropped " + offer.Files.Length + " file(s) into " + folder);
                }
                catch (OperationCanceledException) { }
                catch (IOException error) { SetStatus(token, "File drop failed. " + error.Message); }
                catch (UnauthorizedAccessException error) { SetStatus(token, "File drop failed. " + error.Message); }
                catch (System.Runtime.InteropServices.ExternalException error)
                { SetStatus(token, "Explorer could not resolve the drop. " + error.Message); }
            }) { IsBackground = true, Name = "MyMouseShare Explorer drop" };
            worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
        }
        private bool Relay(Packet packet)
        {
            var current = link;
            return current != null && current.Send(packet);
        }

        private void Remote(Point position, Rectangle bounds)
        {
            if (!connected || remote || DateTime.UtcNow < cooldown) return;
            int vertical = Math.Max(0, Math.Min(1000, (position.Y - bounds.Top) * 1000 / Math.Max(1, bounds.Height - 1)));
            if (!Relay(new Packet(Packet.Enter, direction, vertical, edgeSwitch ? 1 : 0))) return;
            returnPoint = new Point(
                Math.Max(bounds.Left + 3, Math.Min(bounds.Right - 4, position.X)), position.Y);
            anchor = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
            remote = true;
            if (followAudio.Checked) audio.Select(direction < 0);
            Native.SetCursorPos(anchor.X, anchor.Y);
            status.Text = "Controlling the other PC. Ctrl+Alt+F12 returns control here.";
        }

        private void Local()
        {
            if (!remote) return;
            remote = false;
            Relay(new Packet(Packet.Leave));
            if (followAudio.Checked) audio.Select(direction > 0);
            cooldown = DateTime.UtcNow.AddMilliseconds(750);
            Native.SetCursorPos(returnPoint.X, returnPoint.Y);
            if (showPing.Checked) ping.Pulse();
            status.Text = "Local control. Use the screen edge or Ctrl+Alt+F12 to switch.";
        }

        private IntPtr Keyboard(int code, IntPtr message, IntPtr data)
        {
            if (code >= 0 && sending)
            {
                var key = (Native.HookKey)Marshal.PtrToStructure(data, typeof(Native.HookKey));
                bool up = (key.Flags & 0x80) != 0;
                if ((key.Flags & 0x10) == 0)
                {
                    if (key.Virtual >= 0xA2 && key.Virtual <= 0xA5)
                    {
                        if (up) modifiers.Remove(key.Virtual);
                        else modifiers.Add(key.Virtual);
                    }
                    bool control = modifiers.Contains(0xA2) || modifiers.Contains(0xA3);
                    bool alt = modifiers.Contains(0xA4) || modifiers.Contains(0xA5);
                    if (key.Virtual == 0x7A && (swallowRefresh || (!up && control && alt)))
                    {
                        if (up) swallowRefresh = false;
                        else if (!swallowRefresh)
                        {
                            swallowRefresh = true;
                            Post(RefreshControlledPointer);
                        }
                        return new IntPtr(1);
                    }
                    if (pendingLocalDrop != null && !up && (key.Virtual == 0x1B ||
                        (key.Virtual == 0x7B && control && alt)))
                    {
                        pendingLocalDrop = null;
                        status.Text = "File drop canceled.";
                        return new IntPtr(1);
                    }
                    if (key.Virtual == 0x7B && (swallowF12 || (!up && control && alt)))
                    {
                        if (up) swallowF12 = false;
                        else if (!swallowF12)
                        {
                            swallowF12 = true;
                            if (remote) Local();
                            else
                            {
                                pendingSwitch = true;
                                bool waking = !connected && wakeMac != null;
                                switchDeadline = DateTime.UtcNow.AddSeconds(waking ? 45 : 3);
                                if (waking) RequestWake();
                            }
                        }
                        return new IntPtr(1);
                    }
                    if (remote && Relay(new Packet(Packet.Key, (int)key.Virtual, (int)key.Scan,
                        ((int)key.Flags & 1) | (up ? 2 : 0)))) return new IntPtr(1);
                }
            }
            return Native.CallNextHookEx(keyboard, code, message, data);
        }

        private IntPtr Mouse(int code, IntPtr message, IntPtr data)
        {
            if (code >= 0 && sending && connected)
            {
                var input = (Native.HookMouse)Marshal.PtrToStructure(data, typeof(Native.HookMouse));
                if ((input.Flags & 1) == 0)
                {
                    Point point = new Point(input.Point.X, input.Point.Y);
                    int kind = message.ToInt32();
                    if (kind == 0x200)
                    {
                        if (remote && point != anchor &&
                            Relay(new Packet(Packet.Move, point.X - anchor.X, point.Y - anchor.Y)))
                        {
                            Native.SetCursorPos(anchor.X, anchor.Y);
                            return new IntPtr(1);
                        }
                        Rectangle bounds = Screen.PrimaryScreen.Bounds;
                        if (edgeSwitch && !remote && bounds.Contains(point) && !Native.Down(1) && !Native.Down(2) &&
                            !Native.Down(4) && !Native.Down(0x10) && !Native.Down(0x11) && !Native.Down(0x12) &&
                            (direction < 0 ? point.X == bounds.Left : point.X == bounds.Right - 1))
                            Remote(point, bounds);
                    }
                    else
                    {
                        if (kind == 0x201) leftHeld = true;
                        if (kind == 0x202)
                        {
                            leftHeld = false;
                            if (pendingLocalDrop != null)
                            {
                                FileOffer drop = pendingLocalDrop;
                                var connection = link;
                                var token = session.Token;
                                pendingLocalDrop = null;
                                Post(() => CompleteDrop(connection, drop, point, token));
                                return new IntPtr(1);
                            }
                        }
                        if (!remote) return Native.CallNextHookEx(mouse, code, message, data);
                        int[] flags = { 2, 4, 0, 8, 16, 0, 32, 64, 0, 0x800, 128, 256, 0, 0x1000 };
                        int index = kind - 0x201;
                        if (index >= 0 && index < flags.Length && flags[index] != 0)
                        {
                            int extra = flags[index] >= 128 ? (short)(input.Data >> 16) : 0;
                            if (Relay(new Packet(Packet.Button, flags[index], extra))) return new IntPtr(1);
                        }
                    }
                }
            }
            return Native.CallNextHookEx(mouse, code, message, data);
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            Environment.CurrentDirectory = AppDomain.CurrentDomain.BaseDirectory;
            Native.SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool first;
            bool startup = Array.IndexOf(args, "--startup") >= 0;
            bool startInTray = startup || Array.IndexOf(args, "--tray") >= 0;
            using (var openRequest = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\MyMouseShare.OpenWindow"))
            using (var instance = new Mutex(true, @"Local\MyMouseShare", out first))
            {
                if (!first)
                {
                    if (!startInTray) openRequest.Set();
                    return;
                }

                using (var desk = new Desk(startInTray, startup))
                using (var requests = new System.Windows.Forms.Timer { Interval = 150 })
                {
                    requests.Tick += delegate
                    {
                        if (openRequest.WaitOne(0)) desk.OpenFromTray();
                    };
                    desk.Shown += delegate { requests.Start(); };
                    Application.Run(desk);
                }
            }
        }
    }
}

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

        internal bool IsFile { get { return Kind >= FileOffer && Kind <= FileData; } }
        internal const byte Ping = 1, Enter = 2, Leave = 3, Key = 4, Move = 5, Button = 6, Return = 7, ClipboardText = 8, FileOffer = 9, FileRead = 10, FileData = 11;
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
        internal bool ClipboardEnabled { get { return (capabilities & 1) != 0; } }
        internal bool FilesEnabled { get { return (capabilities & 2) != 0; } }
        internal readonly FileExchange Files;
        internal const int ClipboardLimit = 128 * 1024;
        private static readonly Encoding ClipboardEncoding = new UTF8Encoding(false, true);
        internal bool Alive { get { return Volatile.Read(ref closed) == 0; } }

        internal Connection(TcpClient socket) { client = socket; Files = new FileExchange(this); }

        internal bool Send(Packet packet)
        {
            if (!Alive || (packet.Kind == Packet.ClipboardText && !ClipboardEnabled) ||
                (packet.IsFile && !FilesEnabled)) return false;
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
            Action ready, Action<Packet> receive, bool shareClipboard, bool shareFiles = false)
        {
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
                        else if (bytes[0] != Packet.Ping)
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
        private bool active;
        private int edge;
        private DateTime entered;

        internal Receiver(Connection link, Action<bool> trackPointer, Action<bool> trackMenu = null)
        { connection = link; pointerActivity = trackPointer; menuPointer = trackMenu; }

        internal void Release()
        {
            foreach (Packet packet in held.Values)
            {
                if (packet.Kind == Packet.Key) Native.InjectKey(packet.A, packet.B, packet.C | 2);
                else Native.InjectMouse((uint)(packet.A << 1), data: packet.B);
            }
            held.Clear();
            if (active && pointerActivity != null) pointerActivity(false);
            active = false;
        }

        internal void Receive(Packet packet)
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
                    if (edge != 0 && held.Count == 0 && (DateTime.UtcNow - entered).TotalMilliseconds > 450 &&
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
        private readonly CheckBox shareClipboard = new CheckBox { Text = "Share clipboard text", Checked = true, AutoSize = true };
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
        private DateTime switchDeadline;
        private Thread worker;
        private readonly HashSet<uint> modifiers = new HashSet<uint>();
        private Point anchor, returnPoint;
        private DateTime cooldown;
        private int direction;
        private bool edgeSwitch;

        internal Desk(bool startInTray = false, bool restoreStartup = false)
        {
            Text = "MyMouseShare 3.6.4";
            using (Stream resource = typeof(Desk).Assembly.GetManifestResourceStream("MyMouseShare.ico"))
            using (var embedded = new Icon(resource))
                mouseIcon = (Icon)embedded.Clone();
            Icon = mouseIcon;
            var open = new ToolStripMenuItem("Open MyMouseShare", null, delegate { OpenFromTray(); });
            trayDisconnect = new ToolStripMenuItem("Disconnect", null, delegate { DisconnectByChoice(); }) { Enabled = false };
            var exit = new ToolStripMenuItem("Exit", null, delegate { exiting = true; Close(); });
            var menu = new ContextMenuStrip();
            menu.Items.AddRange(new ToolStripItem[] { open, trayDisconnect, new ToolStripSeparator(), exit });
            tray = new NotifyIcon { Icon = mouseIcon, Text = "MyMouseShare 3.6.4", ContextMenuStrip = menu, Visible = true };
            tray.DoubleClick += delegate { OpenFromTray(); };
            if (startInTray)
            {
                ShowInTaskbar = false;
                WindowState = FormWindowState.Minimized;
                Shown += delegate { Hide(); };
            }
            ClientSize = new Size(520, 520);
            MinimumSize = new Size(500, 275);
            StartPosition = FormStartPosition.CenterScreen;
            var column = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, Padding = new Padding(13), AutoScroll = true };
            column.Controls.Add(new Label { Text = "Share your keyboard and mouse between two PCs", AutoSize = true,
                Font = new Font("Segoe UI", 12, FontStyle.Bold), Margin = new Padding(3, 4, 3, 12) });
            AddProfileControls(column);
            column.Controls.Add(new Label { Text = "Pairing code for a new PC", AutoSize = true });
            column.Controls.Add(pairing);
            column.Controls.Add(left);
            column.Controls.Add(edges);
            column.Controls.Add(shareClipboard);
            column.Controls.Add(shareFiles);
            column.Controls.Add(showPing);
            column.Controls.Add(forcePointer);
            column.Controls.Add(alwaysBackup);
            column.Controls.Add(reconnect);
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 7, 0, 7) };
            row.Controls.AddRange(new Control[] { listen, copy, send, stop });
            column.Controls.Add(row);
            column.Controls.Add(status);
            Controls.Add(column);
            Font = new Font("Segoe UI", 9);
            status.Text = "Choose Receive on the other PC, then paste its pairing code here.";
            forcePointer.CheckedChanged += delegate { ping.ForcePointer = forcePointer.Checked; };
            LoadSetup();
            ping.AlwaysBackup = alwaysBackup.Checked;
            alwaysBackup.CheckedChanged += delegate
            {
                ping.AlwaysBackup = alwaysBackup.Checked;
                Remember(setup.Mode, setup.Selected);
            };
            reconnect.CheckedChanged += delegate { Remember(setup.Mode, setup.Selected); };
            if (restoreStartup) Shown += delegate { RestoreStartupRole(); };
            send.Click += delegate { Guard(StartSender); };
            listen.Click += delegate { Guard(StartReceiver); };
            stop.Click += delegate { DisconnectByChoice(); };
            copy.Click += delegate { Guard(() => clipboard.CopyPairingCode(pairing.Text)); };
            health.Tick += delegate
            {
                if (remote && (link == null || !link.Alive)) Local();
                if (link != null) clipboard.Publish(link);
                if (!pendingSwitch) return;
                if (!connected || DateTime.UtcNow > switchDeadline) pendingSwitch = false;
                else if (!swallowF12 && modifiers.Count == 0)
                {
                    pendingSwitch = false;
                    Point cursor = Cursor.Position;
                    Remote(cursor, Screen.FromPoint(cursor).Bounds);
                }
            };
            health.Start();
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
                                }));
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
                                            if (packet.Kind == Packet.ClipboardText) Post(() =>
                                            {
                                                if (!token.IsCancellationRequested && connection.Alive && link == connection)
                                                    clipboard.Apply(packet.Text);
                                            });
                                            else if (packet.Kind == Packet.FileOffer) ReceiveFiles(connection, packet.Payload, token);
                                            else receiver.Receive(packet);
                                        }, share, files);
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

        private void StartSender()
        {
            var saved = savedPcs.SelectedItem as SavedPc;
            bool useSaved = saved != null && String.IsNullOrWhiteSpace(pairing.Text);
            Pairing details = Pairing.Parse(useSaved ? saved.Code : pairing.Text);
            string displayName = useSaved ? saved.Alias : details.Host;
            direction = left.Checked ? -1 : 1;
            edgeSwitch = edges.Checked;
            bool share = shareClipboard.Checked;
            bool files = shareFiles.Checked;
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
                                    RememberConnection(details, useSaved ? saved : null);
                                    status.Text = "Connected to " + displayName +
                                        "." + ClipboardStatus(connection) + " " +
                                        "Press Ctrl+Alt+F12 to switch.";
                                }), packet =>
                                {
                                    if (packet.Kind == Packet.ClipboardText) Post(() =>
                                            {
                                                if (!token.IsCancellationRequested && connection.Alive && link == connection)
                                                    clipboard.Apply(packet.Text);
                                            });
                                            else if (packet.Kind == Packet.FileOffer) ReceiveFiles(connection, packet.Payload, token);
                                    else if (packet.Kind == Packet.Return) Post(() => { if (link == connection) Local(); });
                                    else throw new InvalidDataException();
                                }, share, files);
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
            sending = connected = pendingSwitch = swallowF12 = false;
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

        private void OpenFromTray()
        {
            ShowInTaskbar = true;
            WindowState = FormWindowState.Normal;
            Show();
            Activate();
        }

        protected override void WndProc(ref Message message)
        {
            const int SystemCommand = 0x0112, Minimize = 0xF020, Size = 0x0005, SizeMinimized = 1;
            if (tray != null && message.Msg == SystemCommand && (message.WParam.ToInt64() & 0xFFF0) == Minimize)
            {
                Hide();
                return;
            }
            bool minimized = message.Msg == Size && message.WParam.ToInt64() == SizeMinimized;
            base.WndProc(ref message);
            if (minimized && tray != null && Visible) BeginInvoke(new Action(Hide));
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
            Remember(setup.Mode, setup.Selected);
            Stop("Closed.");
            ping.Close();
            if (worker != null) worker.Join(2300);
            tray.Visible = false;
            tray.ContextMenuStrip.Dispose();
            tray.Dispose();
            mouseIcon.Dispose();
            base.OnFormClosing(args);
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
            Native.SetCursorPos(anchor.X, anchor.Y);
            status.Text = "Controlling the other PC. Ctrl+Alt+F12 returns control here.";
        }

        private void Local()
        {
            if (!remote) return;
            remote = false;
            Relay(new Packet(Packet.Leave));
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
                                switchDeadline = DateTime.UtcNow.AddSeconds(3);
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
                    else if (remote)
                    {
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
            using (var instance = new Mutex(true, @"Local\MyMouseShare", out first))
            {
                bool startup = Array.IndexOf(args, "--startup") >= 0;
                if (first) Application.Run(new Desk(startup || Array.IndexOf(args, "--tray") >= 0, startup));
            }
        }
    }
}






















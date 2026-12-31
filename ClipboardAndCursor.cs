using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace MyMouseShare
{
    internal sealed class ClipboardBridge
    {
        private readonly object gate = new object();
        private uint sequence;
        private ExplorerFiles remoteFiles;
        private Connection remoteSource;

        [DllImport("ole32.dll")]
        private static extern int OleSetClipboard(System.Runtime.InteropServices.ComTypes.IDataObject data);
        [DllImport("ole32.dll")]
        private static extern int OleIsCurrentClipboard(System.Runtime.InteropServices.ComTypes.IDataObject data);

        internal void Reset()
        {
            lock (gate)
            {
                sequence = Native.GetClipboardSequenceNumber();
            }
        }

        internal void CopyPairingCode(string code)
        {
            lock (gate)
            {
                Clipboard.SetDataObject(code, true, 3, 20);
                sequence = Native.GetClipboardSequenceNumber();
            }
        }

        internal void Publish(Connection connection)
        {
            if (!connection.Alive || (!connection.ClipboardEnabled && !connection.FilesEnabled)) return;
            if (!System.Threading.Monitor.TryEnter(gate)) return;
            try
            {
                uint current = Native.GetClipboardSequenceNumber();
                if (current == sequence) return;
                if (remoteFiles != null && OleIsCurrentClipboard(remoteFiles) == 0)
                {
                    sequence = current;
                    return;
                }
                remoteFiles = null;
                remoteSource = null;
                if (connection.FilesEnabled && Clipboard.ContainsFileDropList())
                {
                    FileOffer offer = FileOffer.FromPaths(System.Linq.Enumerable.Cast<string>(Clipboard.GetFileDropList()));
                    if (Native.GetClipboardSequenceNumber() != current) return;
                    if (offer != null && !connection.Files.Offer(offer)) return;
                    if (offer == null) connection.Files.ClearOffer();
                    sequence = current;
                    return;
                }
                connection.Files.ClearOffer();
                if (!connection.ClipboardEnabled)
                {
                    sequence = current;
                    return;
                }
                if (connection.ImagesEnabled)
                {
                    byte[] image = CaptureImage();
                    if (Native.GetClipboardSequenceNumber() != current) return;
                    if (image != null)
                    {
                        if (connection.Send(new Packet(Packet.ClipboardImage, image))) sequence = current;
                        return;
                    }
                }
                string text = Clipboard.GetText(TextDataFormat.UnicodeText);
                if (Native.GetClipboardSequenceNumber() != current) return;
                if (String.IsNullOrEmpty(text) ||
                    IsPairingCode(text) || Encoding.UTF8.GetByteCount(text) > Connection.ClipboardLimit)
                {
                    sequence = current;
                    return;
                }
                if (connection.Send(new Packet(text)))
                {
                    sequence = current;
                }
            }
            catch (ExternalException) { }
            catch (System.IO.IOException) { sequence = Native.GetClipboardSequenceNumber(); }
            catch (UnauthorizedAccessException) { sequence = Native.GetClipboardSequenceNumber(); }
            catch (ArgumentException) { sequence = Native.GetClipboardSequenceNumber(); }
            catch (NotSupportedException) { sequence = Native.GetClipboardSequenceNumber(); }
            finally { System.Threading.Monitor.Exit(gate); }
        }

        private const long MaxPixels = 16L * 1024 * 1024;

        private static byte[] CaptureImage()
        {
            if (!Clipboard.ContainsImage() && !Clipboard.ContainsData("PNG")) return null;
            using (var image = Clipboard.GetImage())
            {
                if (image != null)
                {
                    if ((long)image.Width * image.Height > MaxPixels) return null;
                    using (var stream = new MemoryStream())
                    {
                        image.Save(stream, ImageFormat.Png);
                        return stream.Length <= Connection.ImageLimit ? stream.ToArray() : null;
                    }
                }
            }
            using (var png = Clipboard.GetData("PNG") as MemoryStream)
            {
                if (png == null || png.Length > Connection.ImageLimit) return null;
                byte[] data = png.ToArray();
                return HasSupportedPngHeader(data) ? data : null;
            }
        }

        private static bool HasSupportedPngHeader(byte[] png)
        {
            if (png.Length < 33 || png[0] != 137 || png[1] != 80 || png[2] != 78 || png[3] != 71 ||
                png[4] != 13 || png[5] != 10 || png[6] != 26 || png[7] != 10 ||
                png[12] != 'I' || png[13] != 'H' || png[14] != 'D' || png[15] != 'R')
                return false;
            uint width = ReadPngDimension(png, 16);
            uint height = ReadPngDimension(png, 20);
            return width > 0 && height > 0 && width <= MaxPixels && height <= MaxPixels &&
                (long)width * height <= MaxPixels;
        }

        private static uint ReadPngDimension(byte[] png, int offset)
        {
            return ((uint)png[offset] << 24) | ((uint)png[offset + 1] << 16) |
                ((uint)png[offset + 2] << 8) | png[offset + 3];
        }

        internal void Apply(Packet packet)
        {
            if (packet.Kind == Packet.ClipboardText) Apply(packet.Text);
            else ApplyImage(packet.Payload);
        }

        private void ApplyImage(byte[] png)
        {
            if (!HasSupportedPngHeader(png)) return;
            lock (gate)
            {
                try
                {
                    using (var stream = new MemoryStream(png, false))
                    using (var decoded = Image.FromStream(stream, false, true))
                    using (var bitmap = new Bitmap(decoded))
                    {
                        var data = new DataObject();
                        data.SetImage(bitmap);
                        stream.Position = 0;
                        data.SetData("PNG", false, stream);
                        Clipboard.SetDataObject(data, true, 3, 20);
                    }
                    remoteFiles = null;
                    remoteSource = null;
                    sequence = Native.GetClipboardSequenceNumber();
                }
                catch (ArgumentException) { }
                catch (ExternalException) { }
                catch (OutOfMemoryException) { }
            }
        }

        internal void Apply(string text)
        {
            if (IsPairingCode(text)) return;
            lock (gate)
            {
                try
                {
                    if (text == Clipboard.GetText(TextDataFormat.UnicodeText))
                    {
                        sequence = Native.GetClipboardSequenceNumber();
                        return;
                    }
                    Clipboard.SetDataObject(text, true, 3, 20);
                    remoteFiles = null;
                    remoteSource = null;
                    sequence = Native.GetClipboardSequenceNumber();
                }
                catch (ExternalException) { }
            }
        }

        internal void ApplyFiles(Connection connection, FileOffer offer)
        {
            lock (gate)
            {
                var data = new ExplorerFiles(offer, connection.Files);
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (OleSetClipboard(data) == 0)
                    {
                        remoteFiles = data;
                        remoteSource = connection;
                        sequence = Native.GetClipboardSequenceNumber();
                        return;
                    }
                    System.Threading.Thread.Sleep(20);
                }
            }
        }

        internal void ClearRemoteFiles(Connection connection)
        {
            lock (gate)
            {
                if (remoteFiles == null || (connection != null && connection != remoteSource)) return;
                if (OleIsCurrentClipboard(remoteFiles) == 0)
                {
                    if (OleSetClipboard(null) == 0) sequence = Native.GetClipboardSequenceNumber();
                }
                remoteFiles = null;
                remoteSource = null;
            }
        }

        private static bool IsPairingCode(string text)
        {
            return text.StartsWith("MMS1|", StringComparison.Ordinal) ||
                text.StartsWith("MMS2|", StringComparison.Ordinal) ||
                text.StartsWith("MMS3|", StringComparison.Ordinal);
        }
    }

    internal sealed class CursorPing : Form
    {
        private const int Diameter = 108;
        private static readonly Color Mask = Color.Fuchsia;
        private readonly Timer frames = new Timer { Interval = 16 };
        private readonly System.Diagnostics.Stopwatch clock = new System.Diagnostics.Stopwatch();
        private bool tracking, menuRequested, menuUnderPointer;
        private IntPtr nativeCursor;
        private Point cursorHotspot;
        private bool nativeCursorReady, drawBackup;
        private Point lastHoverPoint;
        private IntPtr hoverCursor;
        private long nextHoverSample, nextStackRefresh;
        private readonly System.Diagnostics.Stopwatch hoverClock = System.Diagnostics.Stopwatch.StartNew();
        internal bool ForcePointer { get; set; }
        internal bool AlwaysBackup { get; set; }

        [StructLayout(LayoutKind.Sequential)]
        private struct CursorInfo
        {
            internal int Size, Flags;
            internal IntPtr Cursor;
            internal Point Location;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IconInfo
        {
            internal int IsIcon, X, Y;
            internal IntPtr Mask, Color;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GuiThreadInfo
        {
            internal int Size, Flags;
            internal IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
            internal Rectangle CaretBounds;
        }

        [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr window, StringBuilder name, int count);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr window, uint message,
            IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
        private static extern IntPtr LoadCursor(IntPtr instance, IntPtr resource);
        [DllImport("user32.dll")] private static extern bool GetIconInfo(IntPtr icon, out IconInfo info);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
        [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr dc, int x, int y,
            IntPtr icon, int width, int height, uint step, IntPtr brush, uint flags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorInfo(ref CursorInfo info);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter,
            int x, int y, int width, int height, uint flags);

        internal CursorPing()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = Mask;
            TransparencyKey = Mask;
            DoubleBuffered = true;
            ClientSize = new Size(Diameter, Diameter);
            frames.Tick += delegate { UpdateOverlay(); };
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var options = base.CreateParams;
                options.ExStyle |= 0x08000000 | 0x00000020 | 0x00000080;
                return options;
            }
        }

        internal void Pulse()
        {
            clock.Restart();
            UpdateOverlay();
        }

        internal void Track(bool active)
        {
            tracking = active;
            if (!active)
            {
                menuRequested = menuUnderPointer = false;
                clock.Reset();
            }
            UpdateOverlay();
        }

        internal void TrackMenu(bool open)
        {
            menuRequested = tracking && open;
            UpdateOverlay();
        }

        private bool Pulsing { get { return clock.IsRunning && clock.ElapsedMilliseconds < 650; } }

        private void UpdateOverlay()
        {
            var info = new CursorInfo { Size = Marshal.SizeOf(typeof(CursorInfo)) };
            drawBackup = false;
            if (tracking)
            {
                bool haveCursor = GetCursorInfo(ref info);
                IntPtr shape = haveCursor ? info.Cursor : IntPtr.Zero;
                Point point = Cursor.Position;
                long now = hoverClock.ElapsedMilliseconds;
                if (now >= nextHoverSample)
                {
                    nextHoverSample = now + (point == lastHoverPoint ? 80 : 32);
                    lastHoverPoint = point;
                    hoverCursor = Native.Down(1) ? IntPtr.Zero : FindResizeCursor(point);
                    menuUnderPointer = IsMenuOpen(point);
                }
                bool needsResizeCue = !Native.Down(1) && hoverCursor != IntPtr.Zero && hoverCursor != shape;
                drawBackup = AlwaysBackup || menuRequested || menuUnderPointer || !haveCursor || (info.Flags & 1) == 0 || shape == IntPtr.Zero || needsResizeCue;
                if (needsResizeCue) shape = hoverCursor;
                if (shape == IntPtr.Zero) shape = LoadCursor(IntPtr.Zero, new IntPtr(32512));
                if (shape != nativeCursor)
                {
                    nativeCursor = shape;
                    nativeCursorReady = ReadHotspot(shape);
                }
            }
            if (!Pulsing && !drawBackup && !(tracking && ForcePointer))
            {
                if (Visible) Hide();
                if (!tracking) frames.Stop();
            }
            else
            {
                if (!Visible)
                {
                    FollowPointer();
                    Show();
                }
                else FollowPointer();
                Invalidate();
            }
            if ((tracking || Pulsing) && !frames.Enabled) frames.Start();
        }

        private void FollowPointer()
        {
            Point pointer = Cursor.Position;
            int left = pointer.X - Diameter / 2, top = pointer.Y - Diameter / 2;
            if (Visible && tracking)
            {
                long now = hoverClock.ElapsedMilliseconds;
                if (Left == left && Top == top && now < nextStackRefresh) return;
                nextStackRefresh = now + 100;
                const uint NoSize = 0x0001, NoActivate = 0x0010, NoOwnerZOrder = 0x0200;
                SetWindowPos(Handle, new IntPtr(-1), left, top, 0, 0, NoSize | NoActivate | NoOwnerZOrder);
            }
            else Location = new Point(left, top);
        }

        protected override void OnPaint(PaintEventArgs args)
        {
            if (Pulsing)
            {
                double progress = clock.ElapsedMilliseconds / 650.0;
                DrawRing(args.Graphics, progress);
                DrawRing(args.Graphics, progress - 0.22);
            }
            if (tracking)
            {
                if (ForcePointer) DrawRing(args.Graphics, 0.12);
                if (drawBackup && !DrawNativePointer(args.Graphics)) DrawPointer(args.Graphics);
            }
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x0084)
            {
                message.Result = new IntPtr(-1); // HTTRANSPARENT
                return;
            }
            base.WndProc(ref message);
        }

        private static bool IsMenuOpen(Point point)
        {
            var thread = new GuiThreadInfo { Size = Marshal.SizeOf(typeof(GuiThreadInfo)) };
            const int MenuFlags = 0x0004 | 0x0008 | 0x0010;
            if (GetGUIThreadInfo(0, ref thread) && (thread.Flags & MenuFlags) != 0) return true;

            IntPtr window = WindowFromPoint(point);
            if (window == IntPtr.Zero) return false;
            return IsPopupClass(window) || IsPopupClass(GetAncestor(window, 2));
        }

        private static bool IsPopupClass(IntPtr window)
        {
            var name = new StringBuilder(128);
            if (GetClassName(window, name, name.Capacity) == 0) return false;
            string value = name.ToString();
            return value == "#32768" || value == "ComboLBox" ||
                value == "Microsoft.UI.Content.PopupWindowSiteBridge";
        }

        private static IntPtr FindResizeCursor(Point point)
        {
            IntPtr window = WindowFromPoint(point);
            if (window == IntPtr.Zero) return IntPtr.Zero;

            int hit = HitTest(window, point);
            int cursor = ResizeCursorId(hit);
            if (cursor == 0)
            {
                IntPtr root = GetAncestor(window, 2); // GA_ROOT
                if (root != IntPtr.Zero && root != window) cursor = ResizeCursorId(HitTest(root, point));
            }
            return cursor == 0 ? IntPtr.Zero : LoadCursor(IntPtr.Zero, new IntPtr(cursor));
        }

        private static int HitTest(IntPtr window, Point point)
        {
            int packed = unchecked((ushort)point.X | ((ushort)point.Y << 16));
            IntPtr result;
            return SendMessageTimeout(window, 0x0084, IntPtr.Zero, new IntPtr(packed), 0x0002, 5, out result) == IntPtr.Zero
                ? 0 : result.ToInt32();
        }

        private static int ResizeCursorId(int hit)
        {
            switch (hit)
            {
                case 10:
                case 11: return 32644; // IDC_SIZEWE
                case 12:
                case 15: return 32645; // IDC_SIZENS
                case 13:
                case 17: return 32642; // IDC_SIZENWSE
                case 14:
                case 16: return 32643; // IDC_SIZENESW
                default: return 0;
            }
        }

        private bool ReadHotspot(IntPtr shape)
        {
            IconInfo icon;
            if (shape == IntPtr.Zero || !GetIconInfo(shape, out icon)) return false;
            cursorHotspot = new Point(icon.X, icon.Y);
            if (icon.Mask != IntPtr.Zero) DeleteObject(icon.Mask);
            if (icon.Color != IntPtr.Zero) DeleteObject(icon.Color);
            return true;
        }

        private bool DrawNativePointer(Graphics graphics)
        {
            if (!nativeCursorReady) return false;
            IntPtr dc = graphics.GetHdc();
            try
            {
                return DrawIconEx(dc, Diameter / 2 - cursorHotspot.X, Diameter / 2 - cursorHotspot.Y,
                    nativeCursor, 0, 0, 0, IntPtr.Zero, 3);
            }
            finally { graphics.ReleaseHdc(dc); }
        }

        private static void DrawPointer(Graphics graphics)
        {
            int center = Diameter / 2;
            var arrow = new[] { new Point(center, center), new Point(center, center + 19),
                new Point(center + 5, center + 14), new Point(center + 10, center + 23),
                new Point(center + 13, center + 21), new Point(center + 9, center + 13),
                new Point(center + 16, center + 13) };
            graphics.FillPolygon(Brushes.White, arrow);
            graphics.DrawPolygon(Pens.Black, arrow);
        }

        private static void DrawRing(Graphics graphics, double progress)
        {
            if (progress < 0 || progress >= 1) return;
            int radius = 9 + (int)(43 * progress);
            int center = Diameter / 2;
            var ring = new Rectangle(center - radius, center - radius, radius * 2, radius * 2);
            using (var border = new Pen(Color.FromArgb(18, 33, 42), 4f))
            using (var line = new Pen(Color.FromArgb(71, 225, 252), progress < 0.65 ? 2f : 1f))
            {
                graphics.DrawEllipse(border, ring);
                graphics.DrawEllipse(line, ring);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) frames.Dispose();
            base.Dispose(disposing);
        }
    }
}

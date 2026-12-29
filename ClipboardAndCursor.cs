using System;
using System.Drawing;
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
        private bool tracking;
        private bool menuTracking;
        private bool fallback;
        internal bool ForcePointer { get; set; }

        [StructLayout(LayoutKind.Sequential)]
        private struct CursorInfo
        {
            internal int Size, Flags;
            internal IntPtr Cursor;
            internal Point Location;
        }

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
                menuTracking = false;
                clock.Reset();
            }
            UpdateOverlay();
        }

        internal void TrackMenu(bool open)
        {
            menuTracking = tracking && open;
            UpdateOverlay();
        }

        private bool Pulsing { get { return clock.IsRunning && clock.ElapsedMilliseconds < 650; } }

        private void UpdateOverlay()
        {
            var info = new CursorInfo { Size = Marshal.SizeOf(typeof(CursorInfo)) };
            fallback = tracking && (ForcePointer || menuTracking || !GetCursorInfo(ref info) || (info.Flags & 1) == 0);
            if (!Pulsing && !fallback)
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
            if (Visible && menuTracking)
            {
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
            if (fallback) DrawPointer(args.Graphics);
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






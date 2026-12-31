using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Automation;
using System.Reflection;
using System.Threading;

namespace MyMouseShare
{
    // A narrow OLE drop target lets Explorer hand over the current selection
    // without reading or changing the Windows clipboard.
    internal sealed class DragEdge : Form
    {
        internal DragEdge(Action<FileOffer> transfer)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.DodgerBlue;
            Opacity = 0.27;
            AllowDrop = true;
            DragEnter += delegate(object sender, DragEventArgs args)
            {
                args.Effect = DragDropEffects.None;
                if ((args.KeyState & 1) == 0 || (args.AllowedEffect & DragDropEffects.Copy) == 0 ||
                    args.Data == null || !args.Data.GetDataPresent(DataFormats.FileDrop)) return;
                try
                {
                    var paths = args.Data.GetData(DataFormats.FileDrop) as string[];
                    FileOffer offer = paths == null ? null : FileOffer.FromPaths(paths);
                    if (offer != null) BeginInvoke(new Action(() => transfer(offer)));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (ArgumentException) { }
                catch (ExternalException) { }
            };
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        internal void SetSide(int side)
        {
            if (side == 0)
            {
                Hide();
                return;
            }
            var screen = Screen.PrimaryScreen.Bounds;
            const int width = 12;
            Bounds = new Rectangle(side < 0 ? screen.Left : screen.Right - width, screen.Top,
                width, screen.Height);
            if (!Visible) Show();
        }
    }

    internal sealed class DragHint : Form
    {
        private readonly Label note = new Label
        {
            AutoSize = true, ForeColor = Color.White, BackColor = Color.FromArgb(28, 56, 94),
            Padding = new Padding(9, 5, 9, 5)
        };

        internal DragHint()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = note.BackColor;
            Opacity = 0.96;
            Controls.Add(note);
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var styles = base.CreateParams;
                styles.ExStyle |= 0x08000020; // WS_EX_NOACTIVATE | WS_EX_TRANSPARENT
                return styles;
            }
        }

        internal void Track(int count)
        {
            if (count == 0)
            {
                if (Visible) Hide();
                return;
            }
            string text = count == 1 ? "1 file · Release on Desktop or in Explorer" : count + " files · Release on Desktop or in Explorer";
            if (note.Text != text)
            {
                note.Text = text;
                ClientSize = note.PreferredSize;
            }
            Point point = Cursor.Position;
            Rectangle work = Screen.FromPoint(point).WorkingArea;
            int x = point.X + 18 + Width <= work.Right ? point.X + 18 : point.X - Width - 12;
            int y = point.Y + 24 + Height <= work.Bottom ? point.Y + 24 : point.Y - Height - 8;
            Location = new Point(Math.Max(work.Left, x), Math.Max(work.Top, y));
            if (!Visible) Show();
        }
    }

    internal static class ExplorerDrop
    {
        private const uint ShellItemCreated = 0x00000002, ShellDirectoryUpdated = 0x00001000;
        private const uint ShellUnicodePath = 0x0005, ShellDeliverAsync = 0x2000;

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern void SHChangeNotify(uint eventId, uint flags, string item, IntPtr unused);
        [StructLayout(LayoutKind.Sequential)]
        private struct PointData { internal int X, Y; }

        [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(PointData point);
        [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr window);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flag);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr window, System.Text.StringBuilder name, int capacity);

        internal static string FolderAt(Point point)
        {
            IntPtr child = WindowFromPoint(new PointData { X = point.X, Y = point.Y });
            IntPtr root = GetAncestor(child, 2);
            if (root == IntPtr.Zero) return null;
            string rootClass = ClassName(root);
            bool desktop = rootClass == "Progman" || rootClass == "WorkerW";
            if (!desktop && rootClass != "CabinetWClass") return null;
            bool overFolder = false;
            for (IntPtr window = child; window != IntPtr.Zero && window != root; window = GetParent(window))
            {
                if (ClassName(window) == "SHELLDLL_DefView")
                {
                    overFolder = true;
                    break;
                }
            }
            if (!overFolder) return null;

            string itemName = FolderItemNameAt(point);
            if (desktop)
            {
                string personal = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                string shared = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
                return ResolveFolderIcon(personal, shared, itemName);
            }

            object shell = null, windows = null;
            try
            {
                shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                windows = shell.GetType().InvokeMember("Windows", BindingFlags.InvokeMethod, null, shell, null);
                int count = Convert.ToInt32(Property(windows, "Count"));
                string folder = null;
                for (int index = 0; index < count; index++)
                {
                    object item = null, document = null, explorerFolder = null, self = null;
                    try
                    {
                        item = windows.GetType().InvokeMember("Item", BindingFlags.InvokeMethod, null, windows, new object[] { index });
                        if (item == null || new IntPtr(Convert.ToInt64(Property(item, "HWND"))) != root) continue;
                        document = Property(item, "Document");
                        explorerFolder = Property(document, "Folder");
                        self = Property(explorerFolder, "Self");
                        string path = Property(self, "Path") as string;
                        if (String.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) || !Directory.Exists(path)) continue;
                        // If Explorer exposes different tab paths under one HWND, the destination is ambiguous.
                        if (folder != null && !String.Equals(folder, path, StringComparison.OrdinalIgnoreCase)) return null;
                        folder = path;
                    }
                    catch (COMException) { }
                    catch (TargetInvocationException) { }
                    finally { Release(self); Release(explorerFolder); Release(document); Release(item); }
                }
                return ResolveFolderIcon(folder, null, itemName);
            }
            catch (COMException) { return null; }
            catch (TargetInvocationException) { return null; }
            finally { Release(windows); Release(shell); }
        }

        private static string FolderItemNameAt(Point point)
        {
            try
            {
                AutomationElement element = AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y));
                for (int level = 0; element != null && level < 6; level++)
                {
                    ControlType type = element.Current.ControlType;
                    if (type == ControlType.ListItem || type == ControlType.DataItem)
                        return element.Current.Name;
                    if (type == ControlType.List || type == ControlType.Window) break;
                    element = TreeWalker.ControlViewWalker.GetParent(element);
                }
            }
            catch (ElementNotAvailableException) { }
            catch (COMException) { }
            catch (InvalidOperationException) { }
            return null;
        }

        internal static string ResolveFolderIcon(string current, string shared, string name)
        {
            if (String.IsNullOrWhiteSpace(current) || !Directory.Exists(current)) return null;
            if (String.IsNullOrWhiteSpace(name) || name == "." || name == ".." ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith(".") || name.EndsWith(" "))
                return current;

            string personalFolder = Path.Combine(current, name);
            string sharedFolder = String.IsNullOrWhiteSpace(shared) ? null : Path.Combine(shared, name);
            bool personalMatch = Directory.Exists(personalFolder);
            bool sharedMatch = Directory.Exists(sharedFolder);
            if (personalMatch && sharedMatch &&
                !String.Equals(personalFolder, sharedFolder, StringComparison.OrdinalIgnoreCase)) return null;
            if (personalMatch) return personalFolder;
            return sharedMatch ? sharedFolder : current;
        }

        private static object Property(object item, string name)
        {
            return item == null ? null : item.GetType().InvokeMember(name, BindingFlags.GetProperty, null, item, null);
        }

        private static void Release(object item)
        {
            if (item != null && Marshal.IsComObject(item)) Marshal.ReleaseComObject(item);
        }

        private static string ClassName(IntPtr window)
        {
            var name = new System.Text.StringBuilder(64);
            GetClassName(window, name, name.Capacity);
            return name.ToString();
        }

        internal static void Copy(string folder, FileExchange exchange, FileOffer offer, CancellationToken token)
        {
            for (int index = 0; index < offer.Files.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                OfferedFile file = offer.Files[index];
                string temporary = Path.Combine(folder, ".MyMouseShare-" + Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        for (long offset = 0; offset < file.Length;)
                        {
                            token.ThrowIfCancellationRequested();
                            int count = (int)Math.Min(FileExchange.Chunk, file.Length - offset);
                            output.Write(exchange.Read(offer, index, offset, count), 0, count);
                            offset += count;
                        }
                    }
                    File.SetLastWriteTimeUtc(temporary, DateTime.FromFileTimeUtc(file.Modified));
                    token.ThrowIfCancellationRequested();
                    string target = MoveWithoutOverwrite(temporary, folder, file.Name);
                    // The completed copy arrived by rename. Tell Shell views about its final path.
                    SHChangeNotify(ShellItemCreated, ShellUnicodePath | ShellDeliverAsync, target, IntPtr.Zero);
                }
                finally
                {
                    try { File.Delete(temporary); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            SHChangeNotify(ShellDirectoryUpdated, ShellUnicodePath | ShellDeliverAsync, folder, IntPtr.Zero);
        }

        private static string MoveWithoutOverwrite(string temporary, string folder, string name)
        {
            for (int copy = 1; copy < 1000; copy++)
            {
                string targetName = copy == 1 ? name : Path.GetFileNameWithoutExtension(name) +
                    " (" + copy + ")" + Path.GetExtension(name);
                string target = Path.Combine(folder, targetName);
                try
                {
                    File.Move(temporary, target);
                    return target;
                }
                catch (IOException)
                {
                    if (!File.Exists(target) && !Directory.Exists(target)) throw;
                }
            }
            throw new IOException("Could not find an available filename for " + name + ".");
        }
    }
}

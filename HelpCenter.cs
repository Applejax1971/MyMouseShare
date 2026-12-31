using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace MyMouseShare
{
    internal static class HelpCenter
    {
        private const string GitHub = "https://github.com/Applejax1971/MyMouseShare";

        internal static MenuStrip Menu(Form owner)
        {
            var menu = new MenuStrip();
            var help = new ToolStripMenuItem("&Help");
            help.DropDownItems.Add(new ToolStripMenuItem("&Quick reference", null, delegate { Show(owner, 0); }));
            help.DropDownItems.Add(new ToolStripMenuItem("Settings and &controls", null, delegate { Show(owner, 1); }));
            help.DropDownItems.Add(new ToolStripMenuItem("&Troubleshooting", null,
                delegate { Show(owner, 2); }) { ShortcutKeys = Keys.F1 });
            help.DropDownItems.Add(new ToolStripSeparator());
            help.DropDownItems.Add(new ToolStripMenuItem("MyMouseShare on &GitHub", null, delegate { OpenLink(owner, ""); }));
            help.DropDownItems.Add(new ToolStripMenuItem("Report an &issue", null, delegate { OpenLink(owner, "/issues"); }));
            help.DropDownItems.Add(new ToolStripSeparator());
            help.DropDownItems.Add(new ToolStripMenuItem("&About MyMouseShare", null, delegate { About(owner); }));
            menu.Items.Add(help);
            return menu;
        }

        private static void Show(IWin32Window owner, int tabIndex)
        {
            using (var dialog = new Form
            {
                Text = "MyMouseShare 4.0 Help", StartPosition = FormStartPosition.CenterParent,
                Size = new Size(720, 560), MinimumSize = new Size(440, 330), ShowInTaskbar = false
            })
            using (var body = new Font("Segoe UI", 10))
            using (var heading = new Font(body, FontStyle.Bold))
            {
                var tabs = new TabControl { Dock = DockStyle.Fill };
                AddTopic(tabs, "Quick reference", "QuickReference", body, heading);
                AddTopic(tabs, "Settings and controls", "Settings", body, heading);
                AddTopic(tabs, "Troubleshooting", "Troubleshooting", body, heading);
                tabs.SelectedIndex = tabIndex;
                var buttons = new FlowLayoutPanel
                {
                    Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft,
                    Padding = new Padding(8), AutoSize = true
                };
                var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
                buttons.Controls.Add(close);
                dialog.Controls.Add(tabs);
                dialog.Controls.Add(buttons);
                dialog.CancelButton = close;
                dialog.ShowDialog(owner);
            }
        }

        private static void AddTopic(TabControl tabs, string title, string asset, Font body, Font heading)
        {
            var page = new TabPage(title) { Padding = new Padding(9) };
            var text = new RichTextBox
            {
                Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, ReadOnly = true,
                BackColor = SystemColors.Window, ForeColor = SystemColors.WindowText,
                DetectUrls = false, ScrollBars = RichTextBoxScrollBars.Vertical, Font = body, AccessibleName = title
            };
            using (var stream = typeof(HelpCenter).Assembly.GetManifestResourceStream("Help." + asset))
            using (var reader = new StreamReader(stream))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    bool isHeading = line.StartsWith("# ", StringComparison.Ordinal);
                    text.SelectionFont = isHeading ? heading : body;
                    text.AppendText((isHeading ? line.Substring(2) : line) + Environment.NewLine);
                }
            }
            text.SelectionStart = 0;
            page.Controls.Add(text);
            tabs.TabPages.Add(page);
        }

        private static void About(IWin32Window owner)
        {
            using (var dialog = new Form
            {
                Text = "About MyMouseShare", StartPosition = FormStartPosition.CenterParent, ShowInTaskbar = false,
                FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false,
                ClientSize = new Size(425, 225)
            })
            using (var body = new Font("Segoe UI", 10))
            using (var title = new Font("Segoe UI", 16, FontStyle.Bold))
            {
                var column = new FlowLayoutPanel
                {
                    Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
                    Padding = new Padding(16), Font = body
                };
                column.Controls.Add(new Label { Text = "MyMouseShare 4.0", Font = title, AutoSize = true });
                column.Controls.Add(new Label
                {
                    Text = "Developed by Input Solutions", AutoSize = true, Margin = new Padding(3, 6, 3, 8)
                });
                column.Controls.Add(new Label
                {
                    Text = "Share a keyboard, mouse, clipboard, and files between two Windows PCs.",
                    MaximumSize = new Size(365, 0), AutoSize = true
                });
                var link = new LinkLabel
                {
                    Text = "MyMouseShare on GitHub", AutoSize = true, Margin = new Padding(3, 8, 3, 8)
                };
                link.LinkClicked += delegate { OpenLink(dialog, ""); };
                column.Controls.Add(link);
                var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
                column.Controls.Add(close);
                dialog.CancelButton = close;
                dialog.Controls.Add(column);
                dialog.ShowDialog(owner);
            }
        }

        private static void OpenLink(IWin32Window owner, string path)
        {
            try { Process.Start(new ProcessStartInfo(GitHub + path) { UseShellExecute = true }); }
            catch (Win32Exception)
            {
                MessageBox.Show(owner, GitHub + path, "MyMouseShare", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

namespace MyMouseShare
{
    internal sealed class SavedPc
    {
        internal string Alias, Code;
        public override string ToString() { return Alias; }
    }

    internal sealed class SavedSetup
    {
        internal readonly List<SavedPc> Computers = new List<SavedPc>();
        internal string Mode = "", Selected = "";
        internal bool Left = true, Edges = true, Text = true, Files = true, ForcePointer, Ping = true, Reconnect = true, AlwaysBackup;

        internal static string DefaultPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MyMouseShare", "saved-setup.dat"); }
        }

        internal static SavedSetup Read(string path)
        {
            var setup = new SavedSetup();
            if (!File.Exists(path)) return setup;
            byte[] data = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            using (var reader = new BinaryReader(new MemoryStream(data)))
            {
                int version = reader.ReadInt32();
                if (version != 1 && version != 2) throw new InvalidDataException("Saved setup format is unsupported.");
                setup.Mode = reader.ReadString();
                setup.Selected = reader.ReadString();
                setup.Left = reader.ReadBoolean();
                setup.Edges = reader.ReadBoolean();
                setup.Text = reader.ReadBoolean();
                setup.Files = reader.ReadBoolean();
                setup.ForcePointer = reader.ReadBoolean();
                setup.Ping = reader.ReadBoolean();
                if (version >= 2)
                {
                    setup.Reconnect = reader.ReadBoolean();
                    setup.AlwaysBackup = reader.ReadBoolean();
                }
                int count = reader.ReadInt32();
                if (count < 0 || count > 100) throw new InvalidDataException("Saved PC list is invalid.");
                for (int i = 0; i < count; i++)
                {
                    var pc = new SavedPc { Alias = reader.ReadString(), Code = reader.ReadString() };
                    Pairing.Parse(pc.Code);
                    setup.Computers.Add(pc);
                }
            }
            return setup;
        }

        internal void Save(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var memory = new MemoryStream())
                using (var writer = new BinaryWriter(memory, Encoding.UTF8, true))
                {
                    writer.Write(2);
                    writer.Write(Mode);
                    writer.Write(Selected);
                    writer.Write(Left);
                    writer.Write(Edges);
                    writer.Write(Text);
                    writer.Write(Files);
                    writer.Write(ForcePointer);
                    writer.Write(Ping);
                    writer.Write(Reconnect);
                    writer.Write(AlwaysBackup);
                    writer.Write(Computers.Count);
                    foreach (SavedPc pc in Computers) { writer.Write(pc.Alias); writer.Write(pc.Code); }
                    writer.Flush();
                    File.WriteAllBytes(temp, ProtectedData.Protect(memory.ToArray(), null, DataProtectionScope.CurrentUser));
                }
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { File.Delete(temp); }
        }
    }

    internal sealed partial class Desk
    {
        private SavedSetup setup = new SavedSetup();
        private bool setupReadable = true;
        private readonly ComboBox savedPcs = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 420 };
        private readonly TextBox aliasBox = new TextBox { Width = 235, MaxLength = 48 };
        private readonly Button savePc = new Button { Text = "Save PC", AutoSize = true };
        private readonly Button removePc = new Button { Text = "Remove saved PC", AutoSize = true };
        private bool refreshingProfiles;
        private readonly CheckBox reconnect = new CheckBox { Text = "Resume last session at Windows sign-in", Checked = true, AutoSize = true };
        private readonly CheckBox alwaysBackup = new CheckBox { Text = "Always draw backup pointer while receiving", AutoSize = true };

        private void AddProfileControls(FlowLayoutPanel column)
        {
            column.Controls.Add(new Label { Text = "Saved receiving PCs", AutoSize = true });
            column.Controls.Add(savedPcs);
            column.Controls.Add(new Label { Text = "Alias for a new or updated pairing", AutoSize = true });
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            row.Controls.AddRange(new Control[] { aliasBox, savePc, removePc });
            column.Controls.Add(row);
            savedPcs.SelectedIndexChanged += delegate
            {
                if (refreshingProfiles) return;
                pairing.Clear();
                var pc = savedPcs.SelectedItem as SavedPc;
                aliasBox.Text = pc == null ? "" : pc.Alias;
                send.Text = pc == null ? "Connect" : "Connect to " + pc.Alias;
                removePc.Enabled = pc != null;
            };
            pairing.TextChanged += delegate
            {
                var pc = savedPcs.SelectedItem as SavedPc;
                send.Text = pc != null && String.IsNullOrWhiteSpace(pairing.Text)
                    ? "Connect to " + pc.Alias : "Connect";
            };
            savePc.Click += delegate { EditProfiles(SavePc); };
            removePc.Click += delegate { EditProfiles(RemovePc); };
        }

        private void EditProfiles(Action action)
        {
            try { action(); }
            catch (Exception error) { status.Text = error.Message; }
        }

        private void LoadSetup()
        {
            try { setup = SavedSetup.Read(SavedSetup.DefaultPath); }
            catch (Exception error)
            {
                setupReadable = false;
                status.Text = "Saved pairings could not be read. " + error.Message;
            }
            left.Checked = setup.Left;
            edges.Checked = setup.Edges;
            shareClipboard.Checked = setup.Text;
            shareFiles.Checked = setup.Files;
            forcePointer.Checked = setup.ForcePointer;
            showPing.Checked = setup.Ping;
            reconnect.Checked = setup.Reconnect;
            alwaysBackup.Checked = setup.AlwaysBackup;
            RefreshProfiles(setup.Selected);
        }

        private void RefreshProfiles(string selection)
        {
            refreshingProfiles = true;
            try
            {
                savedPcs.Items.Clear();
                foreach (SavedPc pc in setup.Computers.OrderBy(pc => pc.Alias, StringComparer.OrdinalIgnoreCase))
                {
                    int index = savedPcs.Items.Add(pc);
                    if (String.Equals(selection, pc.Alias, StringComparison.OrdinalIgnoreCase)) savedPcs.SelectedIndex = index;
                }
            }
            finally { refreshingProfiles = false; }
            var selected = savedPcs.SelectedItem as SavedPc;
            aliasBox.Text = selected == null ? "" : selected.Alias;
            send.Text = selected == null ? "Connect" : "Connect to " + selected.Alias;
            removePc.Enabled = selected != null;
        }

        private void SavePc()
        {
            if (!setupReadable) throw new InvalidOperationException("The saved setup could not be read.");
            var selected = savedPcs.SelectedItem as SavedPc;
            string code = pairing.Text.Trim();
            if (code.Length == 0 && selected != null) code = selected.Code;
            Pairing details = Pairing.Parse(code);
            string alias = aliasBox.Text.Trim();
            if (alias.Length == 0) alias = details.Host;
            SavedPc match = setup.Computers.FirstOrDefault(pc => String.Equals(pc.Alias, alias, StringComparison.OrdinalIgnoreCase));
            if (match != null && match != selected && match.Code != code)
                throw new ArgumentException("That alias is already in use. Choose a different name.");
            bool rename = selected != null && String.IsNullOrWhiteSpace(pairing.Text);
            if (match == null && !rename && setup.Computers.Count >= 100)
                throw new InvalidOperationException("The list already has 100 PCs.");
            if (rename) setup.Computers.Remove(selected);
            if (match != null && match != selected) setup.Computers.Remove(match);
            if (!rename && match == selected && selected != null) setup.Computers.Remove(selected);
            setup.Computers.Add(new SavedPc { Alias = alias, Code = code });
            if (rename && String.Equals(setup.Selected, selected.Alias, StringComparison.OrdinalIgnoreCase))
                setup.Selected = alias;
            setup.Save(SavedSetup.DefaultPath);
            pairing.Clear();
            RefreshProfiles(alias);
            status.Text = "Saved " + alias + ".";
        }

        private void RemovePc()
        {
            var pc = savedPcs.SelectedItem as SavedPc;
            if (pc == null) return;
            setup.Computers.Remove(pc);
            if (setup.Selected == pc.Alias) { setup.Selected = ""; if (setup.Mode == "send") setup.Mode = ""; }
            setup.Save(SavedSetup.DefaultPath);
            RefreshProfiles("");
            status.Text = "Removed " + pc.Alias + " from the saved list.";
        }

        private void Remember(string mode, string alias = "")
        {
            if (!setupReadable) return;
            setup.Mode = mode;
            setup.Selected = alias;
            setup.Left = left.Checked;
            setup.Edges = edges.Checked;
            setup.Text = shareClipboard.Checked;
            setup.Files = shareFiles.Checked;
            setup.ForcePointer = forcePointer.Checked;
            setup.Ping = showPing.Checked;
            setup.Reconnect = reconnect.Checked;
            setup.AlwaysBackup = alwaysBackup.Checked;
            EditProfiles(() => setup.Save(SavedSetup.DefaultPath));
        }

        private void RememberConnection(Pairing pairing, SavedPc selected)
        {
            if (!setupReadable) return;
            var pc = selected ?? setup.Computers.FirstOrDefault(item => item.Code == pairing.Code);
            if (pc == null && setup.Computers.Count < 100)
            {
                string alias = pairing.Host;
                for (int index = 2; setup.Computers.Any(item =>
                    String.Equals(item.Alias, alias, StringComparison.OrdinalIgnoreCase)); index++)
                    alias = pairing.Host + " (" + index + ")";
                pc = new SavedPc { Alias = alias, Code = pairing.Code };
                setup.Computers.Add(pc);
                RefreshProfiles(alias);
                SetProfileControls(false);
            }
            if (pc != null) Remember("send", pc.Alias);
        }

        private void DisconnectByChoice()
        {
            Stop("Disconnected.");
            Remember(setup.Mode, setup.Selected);
        }

        private void RestoreStartupRole()
        {
            if (!setup.Reconnect) return;
            if (setup.Mode == "receive") Guard(StartReceiver);
            else if (setup.Mode == "send" && savedPcs.SelectedItem != null) Guard(StartSender);
        }

        private void SetProfileControls(bool enabled)
        {
            savedPcs.Enabled = aliasBox.Enabled = savePc.Enabled = enabled;
            removePc.Enabled = enabled && savedPcs.SelectedItem != null;
        }
    }
}



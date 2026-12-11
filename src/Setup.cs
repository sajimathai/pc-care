// PC Care Setup: installs PC Care for the current user (no administrator permission needed).
using System;
using System.Diagnostics;
using System.Drawing;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using System.Reflection;
using System.Windows.Forms;

[assembly: AssemblyTitle("PC Care Setup")]
[assembly: AssemblyDescription("Installs PC Care")]
[assembly: AssemblyCompany("PC Care")]
[assembly: AssemblyProduct("PC Care")]
[assembly: AssemblyCopyright("2026")]
[assembly: AssemblyVersion("1.2.0.0")]
[assembly: AssemblyFileVersion("1.2.0.0")]

namespace PCCare
{
    static class SetupProgram
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SetupForm());
        }
    }

    class SetupForm : Form
    {
        Label lblTitle, lblText;
        CheckBox chkDesktop, chkOpen;
        Button btnInstall, btnCancel;
        bool done;

        public SetupForm()
        {
            Text = "PC Care Setup";
            Font = new Font("Segoe UI", 10f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var t = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Padding = new Padding(20), Dock = DockStyle.Fill };
            lblTitle = new Label { Text = "Install PC Care", Font = new Font("Segoe UI", 15f, FontStyle.Bold), AutoSize = true, Margin = new Padding(0, 0, 0, 10) };
            lblText = new Label
            {
                AutoSize = true, MaximumSize = new Size(460, 0), Margin = new Padding(0, 0, 0, 12),
                Text = "PC Care shows what is slowing your computer and lets you switch startup apps on or off, close running apps and uninstall programs.\n\n" +
                       "It will be installed for your account in:\n" + InstallInfo.InstallDir + "\n\nNo administrator permission is needed."
            };
            chkDesktop = new CheckBox { Text = "Put a PC Care icon on my Desktop", Checked = true, AutoSize = true };
            chkOpen = new CheckBox { Text = "Open PC Care now", Checked = true, AutoSize = true, Visible = false };
            var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 16, 0, 0) };
            btnInstall = new Button { Text = "Install", AutoSize = true, Padding = new Padding(14, 4, 14, 4) };
            btnCancel = new Button { Text = "Cancel", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
            btnInstall.Click += OnInstall;
            btnCancel.Click += delegate { Close(); };
            buttons.Controls.Add(btnInstall); buttons.Controls.Add(btnCancel);
            t.Controls.Add(lblTitle); t.Controls.Add(lblText); t.Controls.Add(chkDesktop); t.Controls.Add(chkOpen); t.Controls.Add(buttons);
            Controls.Add(t);
            AcceptButton = btnInstall; CancelButton = btnCancel;
        }

        void OnInstall(object sender, EventArgs e)
        {
            if (done)
            {
                if (chkOpen.Checked) { try { Process.Start(InstallInfo.ExePath); } catch { } }
                Close();
                return;
            }
            try
            {
                foreach (Process p in Process.GetProcessesByName("PCCare"))
                {
                    if (MessageBox.Show("PC Care is open. Close it so it can be updated?", "PC Care Setup", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                    try { p.CloseMainWindow(); if (!p.WaitForExit(5000)) p.Kill(); p.WaitForExit(3000); } catch { }
                }
                if (!RemoveOldVersions()) return;
                Cursor = Cursors.WaitCursor;
                // The signed PCCare.exe ships next to this Setup (same zip), so it keeps its signature.
                string source = Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "PCCare.exe");
                if (!File.Exists(source)) throw new FileNotFoundException("PCCare.exe was not found next to Setup. Extract the whole zip file first (right-click > Extract All), then run Setup from the extracted folder.");
                Directory.CreateDirectory(InstallInfo.InstallDir);
                File.Copy(source, InstallInfo.ExePath, true);
                string version = FileVersionInfo.GetVersionInfo(InstallInfo.ExePath).FileVersion;
                InstallInfo.CreateShortcut(InstallInfo.StartMenuLnk, InstallInfo.ExePath, "PC Care - keep your computer fast");
                if (chkDesktop.Checked) InstallInfo.CreateShortcut(InstallInfo.DesktopLnk, InstallInfo.ExePath, "PC Care - keep your computer fast");
                else { try { if (File.Exists(InstallInfo.DesktopLnk)) File.Delete(InstallInfo.DesktopLnk); } catch { } }
                InstallInfo.Register(version);
                Cursor = Cursors.Default;

                done = true;
                lblTitle.Text = "PC Care is installed";
                lblText.Text = "You can open it from the Start menu" + (chkDesktop.Checked ? " or the PC Care icon on your Desktop." : ".") +
                               "\n\nTo remove it later: Settings > Apps > Installed apps > PC Care > Uninstall.";
                chkDesktop.Visible = false; chkOpen.Visible = true;
                btnInstall.Text = "Finish"; btnCancel.Visible = false;
            }
            catch (Exception ex)
            {
                Cursor = Cursors.Default;
                MessageBox.Show("Setup could not finish:\n\n" + ex.Message + "\n\nIf your antivirus blocked it, allow PC Care in the antivirus and run Setup again.", "PC Care Setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        // ---------- older copies of PC Care (the first PowerShell edition, or a copy registered elsewhere)
        class OldCopy { public string Name, Folder, RegKey; public List<string> Shortcuts = new List<string>(); }

        static string LnkTarget(string lnk)
        {
            try
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                dynamic l = shell.CreateShortcut(lnk);
                string t = (string)l.TargetPath + " " + (string)l.Arguments;
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(l); System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
                return t;
            }
            catch { return ""; }
        }

        static List<OldCopy> FindOldCopies()
        {
            var found = new List<OldCopy>();
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            // 1. other "PC Care" entries in Installed apps
            try
            {
                using (RegistryKey u = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall"))
                    if (u != null)
                        foreach (string k in u.GetSubKeyNames())
                        {
                            if (k.Equals("PCCare", StringComparison.OrdinalIgnoreCase)) continue;   // this edition: it is simply updated
                            using (RegistryKey e = u.OpenSubKey(k))
                            {
                                string dn = e == null ? null : e.GetValue("DisplayName") as string;
                                if (dn == null || !dn.StartsWith("PC Care", StringComparison.OrdinalIgnoreCase)) continue;
                                string loc = e.GetValue("InstallLocation") as string;
                                found.Add(new OldCopy { Name = dn + " " + (e.GetValue("DisplayVersion") as string ?? "") + " (PowerShell edition)", Folder = loc, RegKey = k });
                            }
                        }
            }
            catch { }
            // 2. PowerShell-edition folders that were never registered
            foreach (string dir in new[] { Path.Combine(local, "PCCare"), Path.Combine(profile, "PC Care") })
                if (File.Exists(Path.Combine(dir, "PCCare.ps1")) && !found.Any(x => string.Equals((x.Folder ?? "").TrimEnd('\\'), dir, StringComparison.OrdinalIgnoreCase)))
                    found.Add(new OldCopy { Name = "PC Care (PowerShell edition)", Folder = dir });
            if (found.Count == 0) return found;
            // shortcuts that start the PowerShell edition
            foreach (string d in new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.Programs), Environment.GetFolderPath(Environment.SpecialFolder.Startup) })
                try
                {
                    foreach (string lnk in Directory.GetFiles(d, "*.lnk"))
                        if (LnkTarget(lnk).IndexOf("PCCare.ps1", StringComparison.OrdinalIgnoreCase) >= 0) found[0].Shortcuts.Add(lnk);
                }
                catch { }
            return found;
        }

        static void StopPowerShellEdition()
        {
            try
            {
                using (var q = new System.Management.ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='powershell.exe'"))
                    foreach (System.Management.ManagementBaseObject o in q.Get())
                        if ((Convert.ToString(o["CommandLine"]) ?? "").IndexOf("PCCare.ps1", StringComparison.OrdinalIgnoreCase) >= 0)
                            try { Process.GetProcessById(Convert.ToInt32(o["ProcessId"])).Kill(); } catch { }
            }
            catch { }
        }

        // Asks before removing anything. Saved reports and logs are kept. Returns false if the person cancels.
        bool RemoveOldVersions()
        {
            List<OldCopy> old = FindOldCopies();
            if (old.Count == 0) return true;
            string list = string.Join("\n", old.Select(o => "  - " + o.Name + (string.IsNullOrEmpty(o.Folder) ? "" : "\n     in " + o.Folder)));
            DialogResult a = MessageBox.Show("An older PC Care is on this computer:\n\n" + list +
                "\n\nRemove it now? (Recommended - otherwise two copies start with Windows and both run.)\n\nIts saved reports and logs are kept. Nothing else is changed.\n\nYes = remove it and install\nNo = keep it and install\nCancel = stop",
                "PC Care Setup", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (a == DialogResult.Cancel) return false;
            if (a == DialogResult.No) return true;
            StopPowerShellEdition();
            System.Threading.Thread.Sleep(1000);
            foreach (OldCopy o in old)
            {
                foreach (string l in o.Shortcuts) try { File.Delete(l); } catch { }
                if (!string.IsNullOrEmpty(o.Folder) && Directory.Exists(o.Folder))
                    foreach (string p in new[] { "*.ps1", "*.ico", "*.lnk", "*.cmd", "*.vbs" })
                        try { foreach (string file in Directory.GetFiles(o.Folder, p)) try { File.Delete(file); } catch { } } catch { }
                if (o.RegKey != null) try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + o.RegKey, false); } catch { }
            }
            return true;
        }
    }
}
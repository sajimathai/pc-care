// PC Care Setup: installs PC Care for the current user (no administrator permission needed).
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

[assembly: AssemblyTitle("PC Care Setup")]
[assembly: AssemblyDescription("Installs PC Care")]
[assembly: AssemblyCompany("PC Care")]
[assembly: AssemblyProduct("PC Care")]
[assembly: AssemblyCopyright("2026")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyFileVersion("1.1.0.0")]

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
    }
}

// Shared by PC Care and its Setup: where it is installed, shortcuts, and the Windows "Installed apps" entry.
using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PCCare
{
    static class InstallInfo
    {
        public const string AppName = "PC Care";
        public const string UninstKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PCCare";

        public static string InstallDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "PC Care"); } }
        public static string ExePath { get { return Path.Combine(InstallDir, "PCCare.exe"); } }
        public static string DesktopLnk { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "PC Care.lnk"); } }
        public static string StartMenuLnk { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "PC Care.lnk"); } }

        public static void CreateShortcut(string lnkPath, string target, string description)
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            dynamic shell = Activator.CreateInstance(t);
            dynamic lnk = shell.CreateShortcut(lnkPath);
            lnk.TargetPath = target;
            lnk.WorkingDirectory = Path.GetDirectoryName(target);
            lnk.IconLocation = target + ",0";
            lnk.Description = description;
            lnk.Save();
            Marshal.FinalReleaseComObject(lnk);
            Marshal.FinalReleaseComObject(shell);
        }

        public static void RemoveShortcuts()
        {
            foreach (string p in new[] { DesktopLnk, StartMenuLnk })
            {
                try { if (File.Exists(p)) File.Delete(p); } catch { }
            }
        }

        public static void Register(string version)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(UninstKey))
            {
                long kb = 0;
                try { kb = new FileInfo(ExePath).Length / 1024; } catch { }
                k.SetValue("DisplayName", AppName);
                k.SetValue("DisplayVersion", version);
                k.SetValue("Publisher", "PC Care");
                k.SetValue("DisplayIcon", ExePath + ",0");
                k.SetValue("InstallLocation", InstallDir);
                k.SetValue("UninstallString", "\"" + ExePath + "\" /uninstall");
                k.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
                k.SetValue("EstimatedSize", (int)Math.Max(1, kb), RegistryValueKind.DWord);
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
        }
    }
}

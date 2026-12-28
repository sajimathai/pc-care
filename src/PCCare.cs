// PC Care - see what slows this PC down and control it yourself.
// Dashboard, Startup apps (on/off at boot, start/stop now), Running apps, Uninstall, Network test, Report & Tips.
// Nothing happens automatically: every change is made only when the user clicks a button.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using System.Xml;
using Microsoft.Win32;

[assembly: AssemblyTitle("PC Care")]
[assembly: AssemblyDescription("See what slows your PC; control startup apps, running apps and installed programs")]
[assembly: AssemblyCompany("PC Care")]
[assembly: AssemblyProduct("PC Care")]
[assembly: AssemblyCopyright("2026")]
[assembly: AssemblyVersion("1.2.2.0")]
[assembly: AssemblyFileVersion("1.2.2.0")]

namespace PCCare
{
    static class App
    {
        public static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        public static readonly string Version = new Version(Application.ProductVersion).ToString(3);   // from AssemblyFileVersion, such as 1.2.2
        public static string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PC Care");
        public static string ReportDir = Path.Combine(DataDir, "reports");
        public static string HistoryCsv = Path.Combine(DataDir, "history.csv");
        public static string NetCsv = Path.Combine(DataDir, "nettests.csv");
        public static bool IsAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0].Equals("/uninstall", StringComparison.OrdinalIgnoreCase)) return Uninstaller.Run(args);
            try { Directory.CreateDirectory(ReportDir); } catch { }
            try { string old = Path.Combine(Path.GetTempPath(), "PCCare-uninstall.exe"); if (File.Exists(old)) File.Delete(old); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            bool created;
            Mutex m = new Mutex(true, "Local\\PCCareApp", out created);
            if (!created)
            {
                // already running (maybe hidden near the clock): ask it to show its window
                try { EventWaitHandle.OpenExisting("Local\\PCCareAppShow").Set(); }
                catch { MessageBox.Show("PC Care is already open - look for its icon near the clock.", "PC Care"); }
                return 0;
            }
            EventWaitHandle show = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\PCCareAppShow");
            string tab = (args.Length > 1 && args[0] == "--tab") ? args[1] : "";
            bool minimized = args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
            MainForm f = new MainForm(tab, minimized, show);
            Application.Run(f);
            m.ReleaseMutex(); m.Dispose();
            if (f.RestartAsAdmin)
            {
                try { Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--tab startup") { Verb = "runas", UseShellExecute = true }); }
                catch { MessageBox.Show("Administrator mode was not started.", "PC Care"); Process.Start(Application.ExecutablePath); }
            }
            return 0;
        }
    }

    // ================================================================ measuring
    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public class MEMSTAT { public uint dwLength = 64; public uint dwMemoryLoad; public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual; }
        [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx([In, Out] MEMSTAT m);
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] public static extern int SHLoadIndirectString(string src, StringBuilder outBuf, int cch, IntPtr reserved);
        [DllImport("psapi.dll")] public static extern bool EmptyWorkingSet(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
        // Windows + Ctrl + Shift + B: Windows restarts the graphics driver (screen flashes, nothing is lost)
        public static void ResetDisplay()
        {
            byte[] keys = { 0x5B, 0x11, 0x10, 0x42 };
            foreach (byte k in keys) keybd_event(k, 0, 0, UIntPtr.Zero);
            Thread.Sleep(80);
            for (int i = keys.Length - 1; i >= 0; i--) keybd_event(keys[i], 0, 2, UIntPtr.Zero);
        }
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO l);
        public static uint IdleSeconds() { LASTINPUTINFO l = new LASTINPUTINFO(); l.cbSize = (uint)Marshal.SizeOf(l); GetLastInputInfo(ref l); return ((uint)Environment.TickCount - l.dwTime) / 1000; }
        public static string ForegroundApp()
        {
            try { uint pid; GetWindowThreadProcessId(GetForegroundWindow(), out pid); if (pid != 0) return Process.GetProcessById((int)pid).ProcessName; } catch { }
            return null;
        }
        public static string Indirect(string s)
        {
            if (string.IsNullOrEmpty(s) || !s.StartsWith("@")) return s;
            StringBuilder sb = new StringBuilder(1024);
            return SHLoadIndirectString(s, sb, sb.Capacity, IntPtr.Zero) == 0 ? sb.ToString() : null;
        }
    }

    class Mem
    {
        public int Pct, FreeMB, Commit; public double TotalGB, UsedGB;
        public static Mem Get()
        {
            Native.MEMSTAT m = new Native.MEMSTAT();
            Native.GlobalMemoryStatusEx(m);
            Mem r = new Mem();
            r.Pct = (int)m.dwMemoryLoad;
            r.TotalGB = Math.Round(m.ullTotalPhys / 1073741824.0, 1);
            r.UsedGB = Math.Round((m.ullTotalPhys - m.ullAvailPhys) / 1073741824.0, 1);
            r.FreeMB = (int)(m.ullAvailPhys / 1048576);
            r.Commit = (int)(100.0 * ((double)m.ullTotalPageFile - m.ullAvailPageFile) / Math.Max(1.0, (double)m.ullTotalPageFile));
            return r;
        }
    }

    class Live
    {
        public int Cpu, Ram, Gpu, Disk, Commit, FreeMB, DiskFreeGB, DiskTotalGB; public double UsedGB, TotalGB; public long DownKB, UpKB;
        PerformanceCounter cpu, diskIdle;
        Dictionary<string, CounterSample> gpuPrev = new Dictionary<string, CounterSample>();
        long prevRx = -1, prevTx; DateTime prevT;

        public Live()
        {
            try { cpu = new PerformanceCounter("Processor Information", "% Processor Utility", "_Total"); cpu.NextValue(); }
            catch { try { cpu = new PerformanceCounter("Processor", "% Processor Time", "_Total"); cpu.NextValue(); } catch { cpu = null; } }
            try { diskIdle = new PerformanceCounter("PhysicalDisk", "% Idle Time", "_Total"); diskIdle.NextValue(); } catch { diskIdle = null; }
        }
        public void Update()
        {
            if (cpu != null) { try { Cpu = (int)Math.Min(100, cpu.NextValue()); } catch { } }
            Mem m = Mem.Get(); Ram = m.Pct; UsedGB = m.UsedGB; TotalGB = m.TotalGB; FreeMB = m.FreeMB; Commit = m.Commit;
            if (diskIdle != null) { try { Disk = (int)Math.Min(100, Math.Max(0, 100 - diskIdle.NextValue())); } catch { } }
            long rx = 0, tx = 0;
            try
            {
                foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback || n.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    try { IPInterfaceStatistics st = n.GetIPStatistics(); rx += st.BytesReceived; tx += st.BytesSent; } catch { }
                }
            }
            catch { }
            DateTime now = DateTime.Now;
            if (prevRx >= 0) { double dt = (now - prevT).TotalSeconds; if (dt > 0) { DownKB = (long)Math.Max(0, (rx - prevRx) / 1024.0 / dt); UpKB = (long)Math.Max(0, (tx - prevTx) / 1024.0 / dt); } }
            prevRx = rx; prevTx = tx; prevT = now;
        }
        public void UpdateGpu()
        {
            try
            {
                InstanceDataCollection coll = new PerformanceCounterCategory("GPU Engine").ReadCategory()["Utilization Percentage"];
                Dictionary<string, CounterSample> nw = new Dictionary<string, CounterSample>(); double sum = 0;
                foreach (InstanceData d in coll.Values)
                {
                    if (d.InstanceName.IndexOf("engtype_3D", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    nw[d.InstanceName] = d.Sample; CounterSample p;
                    if (gpuPrev.TryGetValue(d.InstanceName, out p)) sum += CounterSample.Calculate(p, d.Sample);
                }
                gpuPrev = nw; Gpu = (int)Math.Min(100, sum);
            }
            catch { }
        }
        public void UpdateDisk()
        {
            try { DriveInfo d = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)); DiskFreeGB = (int)(d.AvailableFreeSpace / 1073741824L); DiskTotalGB = (int)(d.TotalSize / 1073741824L); } catch { }
        }
    }

    // ================================================================ running apps
    class AppInfo { public string Name = "", Title = "", Desc = ""; public int MB, Count; }

    static class Apps
    {
        static readonly string[] Protected = {
            "Idle","System","Secure System","Registry","smss","csrss","wininit","winlogon","services","lsass","svchost",
            "fontdrvhost","dwm","explorer","sihost","ctfmon","taskhostw","RuntimeBroker","SearchHost","SearchIndexer","StartMenuExperienceHost",
            "ShellExperienceHost","ShellHost","TextInputHost","ApplicationFrameHost","SystemSettings","LockApp","LogonUI","dllhost","conhost",
            "WmiPrvSE","spoolsv","audiodg","Memory Compression","SecurityHealth*","MsMpEng","NisSrv","SgrmBroker","DefenderSessionHelper",
            "powershell","pwsh","WindowsTerminal","OpenConsole","cmd","smartscreen","UserOOBEBroker","backgroundTaskHost","AggregatorHost",
            "TiWorker","TrustedInstaller","msiexec","userinit","unsecapp","dasHost","Norton*","asw*","avast*","Rtk*","igfx*","ETDCtrl",
            "WindowsPackageManagerServer","CrossDevice*","DesktopExtension","AppActions","PCCare*" };

        public static bool IsProtected(string name)
        {
            foreach (string p in Protected)
            {
                if (p.EndsWith("*")) { if (name.StartsWith(p.TrimEnd('*'), StringComparison.OrdinalIgnoreCase)) return true; }
                else if (name.Equals(p, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        public static List<AppInfo> List()
        {
            int sid = Process.GetCurrentProcess().SessionId;
            Dictionary<string, AppInfo> g = new Dictionary<string, AppInfo>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, Process> first = new Dictionary<string, Process>(StringComparer.OrdinalIgnoreCase);
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    if (p.SessionId != sid) continue;
                    string n = p.ProcessName; AppInfo a;
                    if (!g.TryGetValue(n, out a)) { a = new AppInfo(); a.Name = n; g[n] = a; first[n] = p; }
                    a.Count++; a.MB += (int)(p.PrivateMemorySize64 / 1048576);
                    if (a.Title == "" && !string.IsNullOrEmpty(p.MainWindowTitle)) a.Title = p.MainWindowTitle;
                }
                catch { }
            }
            List<AppInfo> res = g.Values.Where(a => !IsProtected(a.Name) && (a.Title != "" || a.MB >= 30)).OrderByDescending(a => a.MB).ToList();
            foreach (AppInfo a in res) { try { a.Desc = first[a.Name].MainModule.FileVersionInfo.FileDescription ?? ""; } catch { } }
            return res;
        }

        public static int Close(string name, bool force)
        {
            if (IsProtected(name)) return 0;
            int sid = Process.GetCurrentProcess().SessionId;
            List<Process> procs = Process.GetProcessesByName(name).Where(p => { try { return p.SessionId == sid; } catch { return false; } }).ToList();
            List<Process> windowed = procs.Where(p => { try { return p.MainWindowHandle != IntPtr.Zero; } catch { return false; } }).ToList();
            if (!force && windowed.Count > 0) { foreach (Process p in windowed) { try { p.CloseMainWindow(); } catch { } } }
            else { foreach (Process p in procs) { try { p.Kill(); } catch { } } }
            return procs.Count;
        }

        public static bool Running(string name) { return Process.GetProcessesByName(name).Length > 0; }
    }

    // ================================================================ store app packages (for names, startup tasks, uninstall list)
    class StorePkg { public string Family, FullName, Name, Display, Root, Exe, AppId, Publisher; public bool Framework, SystemApp; public DateTime Installed; }

    static class Store
    {
        const string Repo = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

        static string Resolve(string raw, string full, string pkgName)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            if (!raw.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)) return raw;
            string rest = raw.Substring(12), uri;
            if (rest.StartsWith("//")) uri = "ms-resource:" + rest;
            else if (rest.StartsWith("/")) uri = "ms-resource://" + pkgName + rest;
            else uri = "ms-resource://" + pkgName + "/Resources/" + rest;
            string r = Native.Indirect("@{" + full + "?" + uri + "}");
            if (string.IsNullOrEmpty(r)) r = Native.Indirect("@{" + full + "?ms-resource://" + pkgName + "/" + rest + "}");
            return string.IsNullOrEmpty(r) ? null : r;
        }

        public static Dictionary<string, StorePkg> Load()
        {
            Dictionary<string, StorePkg> res = new Dictionary<string, StorePkg>(StringComparer.OrdinalIgnoreCase);
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Repo))
            {
                if (k == null) return res;
                foreach (string full in k.GetSubKeyNames())
                {
                    string[] parts = full.Split('_');
                    if (parts.Length != 5 || parts[3] != "") continue; // skip resource packs
                    string family = parts[0] + "_" + parts[4];
                    try
                    {
                        using (RegistryKey pk = k.OpenSubKey(full))
                        {
                            string root = pk.GetValue("PackageRootFolder") as string;
                            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                            StorePkg s = new StorePkg { Family = family, FullName = full, Name = parts[0], Root = root };
                            s.SystemApp = root.IndexOf(@"\SystemApps\", StringComparison.OrdinalIgnoreCase) >= 0;
                            string manifest = Path.Combine(root, "AppxManifest.xml");
                            string disp = null;
                            if (File.Exists(manifest))
                            {
                                XmlDocument x = new XmlDocument(); x.Load(manifest);
                                XmlNodeList fw = x.GetElementsByTagName("Framework");
                                s.Framework = fw.Count > 0 && fw[0].InnerText.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
                                XmlNodeList dn = x.GetElementsByTagName("DisplayName"); if (dn.Count > 0) disp = dn[0].InnerText.Trim();
                                XmlNodeList pn = x.GetElementsByTagName("PublisherDisplayName"); if (pn.Count > 0) s.Publisher = Resolve(pn[0].InnerText.Trim(), full, parts[0]);
                                XmlNodeList ap = x.GetElementsByTagName("Application");
                                if (ap.Count > 0 && ap[0].Attributes != null)
                                {
                                    XmlAttribute ex = ap[0].Attributes["Executable"], id = ap[0].Attributes["Id"];
                                    if (ex != null) s.Exe = Path.GetFileNameWithoutExtension(ex.Value);
                                    if (id != null) s.AppId = id.Value;
                                }
                            }
                            s.Display = Resolve(disp, full, parts[0]) ?? Native.Indirect(pk.GetValue("DisplayName") as string) ?? parts[0];
                            if (s.Display.StartsWith("ms-resource", StringComparison.OrdinalIgnoreCase) || s.Display.StartsWith("@")) s.Display = parts[0];
                            try { s.Installed = Directory.GetCreationTime(root); } catch { }
                            StorePkg old;
                            if (!res.TryGetValue(family, out old) || old.Installed < s.Installed) res[family] = s;
                        }
                    }
                    catch { }
                }
            }
            return res;
        }
    }

    // ================================================================ startup apps
    class StartupItem
    {
        public string Name, Kind, Where, Command, Target, Proc, ApprKey, ApprValue, Aumid;
        public RegistryHive Hive; public bool Enabled, NeedsAdmin, Locked, Running;
    }

    static class Startup
    {
        const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";
        const string StoreTasks = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";

        static RegistryKey Base(RegistryHive h) { return RegistryKey.OpenBaseKey(h, RegistryView.Registry64); }

        public static string[] SplitCommand(string cmd)
        {
            string c = Environment.ExpandEnvironmentVariables(cmd ?? "").Trim();
            Match m = Regex.Match(c, "^\"([^\"]+)\"\\s*(.*)$");
            if (m.Success) return new[] { m.Groups[1].Value, m.Groups[2].Value };
            int i = c.ToLowerInvariant().IndexOf(".exe");
            if (i > 0) return new[] { c.Substring(0, i + 4), c.Substring(i + 4).Trim() };
            return new[] { c, "" };
        }

        static bool ApprovedOn(RegistryHive h, string key, string val)
        {
            try
            {
                using (RegistryKey k = Base(h).OpenSubKey(key))
                {
                    if (k == null) return true;
                    byte[] b = k.GetValue(val) as byte[];
                    if (b != null && b.Length > 0) return (b[0] & 1) == 0;
                }
            }
            catch { }
            return true;
        }

        public static List<StartupItem> List(Dictionary<string, StorePkg> pkgs)
        {
            List<StartupItem> items = new List<StartupItem>();
            HashSet<string> running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Process p in Process.GetProcesses()) { try { running.Add(p.ProcessName); } catch { } }

            var runs = new[] {
                new { Where = "This user", Hive = RegistryHive.CurrentUser, Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Appr = Approved + "Run", Admin = false },
                new { Where = "All users", Hive = RegistryHive.LocalMachine, Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Appr = Approved + "Run", Admin = true },
                new { Where = "All users", Hive = RegistryHive.LocalMachine, Key = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", Appr = Approved + "Run32", Admin = true } };
            foreach (var r in runs)
            {
                try
                {
                    using (RegistryKey k = Base(r.Hive).OpenSubKey(r.Key))
                    {
                        if (k == null) continue;
                        foreach (string v in k.GetValueNames())
                        {
                            string cmd = k.GetValue(v) as string; if (cmd == null || v == "") continue;
                            string exe = SplitCommand(cmd)[0]; string proc = Path.GetFileNameWithoutExtension(exe);
                            items.Add(new StartupItem { Name = v, Kind = "Run", Where = r.Where, Command = cmd, Target = exe, Proc = proc, Hive = r.Hive, ApprKey = r.Appr, ApprValue = v,
                                Enabled = ApprovedOn(r.Hive, r.Appr, v), NeedsAdmin = r.Admin, Running = running.Contains(proc) });
                        }
                    }
                }
                catch { }
            }

            var folders = new[] {
                new { Where = "This user", Dir = Environment.GetFolderPath(Environment.SpecialFolder.Startup), Hive = RegistryHive.CurrentUser, Admin = false },
                new { Where = "All users", Dir = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), Hive = RegistryHive.LocalMachine, Admin = true } };
            Type shType = Type.GetTypeFromProgID("WScript.Shell");
            dynamic sh = Activator.CreateInstance(shType);
            foreach (var f in folders)
            {
                if (string.IsNullOrEmpty(f.Dir) || !Directory.Exists(f.Dir)) continue;
                foreach (string file in Directory.GetFiles(f.Dir))
                {
                    string fn = Path.GetFileName(file); if (fn.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                    string target = file, args = "";
                    if (file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) { try { dynamic l = sh.CreateShortcut(file); target = l.TargetPath; args = l.Arguments; } catch { } }
                    string proc = Path.GetFileNameWithoutExtension(target);
                    items.Add(new StartupItem { Name = Path.GetFileNameWithoutExtension(file), Kind = "Folder", Where = f.Where, Command = (target + " " + args).Trim(), Target = file, Proc = proc,
                        Hive = f.Hive, ApprKey = Approved + "StartupFolder", ApprValue = fn, Enabled = ApprovedOn(f.Hive, Approved + "StartupFolder", fn), NeedsAdmin = f.Admin, Running = running.Contains(proc) });
                }
            }
            try { Marshal.FinalReleaseComObject(sh); } catch { }

            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(StoreTasks))
                {
                    if (k != null)
                    {
                        foreach (string pfn in k.GetSubKeyNames())
                        {
                            using (RegistryKey pk = k.OpenSubKey(pfn))
                            {
                                if (pk == null) continue;
                                List<string> tasks = pk.GetSubKeyNames().Where(t => { using (RegistryKey tk = pk.OpenSubKey(t)) { return tk != null && tk.GetValue("State") != null; } }).ToList();
                                foreach (string t in tasks)
                                {
                                    int state;
                                    using (RegistryKey tk = pk.OpenSubKey(t)) { state = Convert.ToInt32(tk.GetValue("State")); }
                                    StorePkg sp; pkgs.TryGetValue(pfn, out sp);
                                    string name = sp != null ? sp.Display : pfn.Split('_')[0];
                                    if (tasks.Count > 1) name += " - " + t;
                                    string proc = sp != null ? (sp.Exe ?? "") : "";
                                    items.Add(new StartupItem { Name = name, Kind = "Store", Where = "Store app", Command = pfn + " (" + t + ")", Target = pfn, Proc = proc,
                                        Hive = RegistryHive.CurrentUser, ApprKey = StoreTasks + "\\" + pfn + "\\" + t, ApprValue = "State",
                                        Enabled = state == 2 || state == 4, Locked = state == 3 || state == 4, Running = proc != "" && running.Contains(proc),
                                        Aumid = (sp != null && sp.AppId != null) ? pfn + "!" + sp.AppId : pfn + "!App" });
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            return items.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static void Set(StartupItem it, bool on)
        {
            if (it.Kind == "Store")
            {
                if (it.Locked) throw new InvalidOperationException("controlled by a Windows policy");
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(it.ApprKey, true)) { k.SetValue("State", on ? 2 : 1, RegistryValueKind.DWord); }
                return;
            }
            byte[] b = new byte[12];
            if (on) b[0] = 2; else { b[0] = 3; BitConverter.GetBytes(DateTime.Now.ToFileTime()).CopyTo(b, 4); }
            using (RegistryKey k = Base(it.Hive).CreateSubKey(it.ApprKey)) { k.SetValue(it.ApprValue, b, RegistryValueKind.Binary); }
        }

        public static void StartNow(StartupItem it)
        {
            if (it.Kind == "Store") { Process.Start("explorer.exe", "shell:AppsFolder\\" + it.Aumid); return; }
            if (it.Kind == "Folder") { Process.Start(it.Target); return; }
            string[] x = SplitCommand(it.Command);
            Process.Start(new ProcessStartInfo(x[0], x[1]) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(x[0]) ?? "" });
        }
    }

    // ================================================================ installed programs
    class ProgramInfo { public string Name = "", Publisher = "", Installed = "", Version = "", Type = "", Uninstall = "", Id = "", Note = ""; public int SizeMB; }

    static class Programs
    {
        static readonly Regex Keep = new Regex(@"Visual C\+\+|\.NET|Runtime|Redistributable|Driver|Realtek|Intel\(R\)|Intel |WebView2|Windows |Microsoft Update Health|Norton|HP Support|HP System|Synaptics|Elan|Hosting Bundle|Shared Framework|PC Care", RegexOptions.IgnoreCase);
        static readonly Regex KeepStore = new Regex(@"Store|Windows|Xbox Identity|Calculator|Photos|Notepad|Terminal|Paint|Snipping|Camera|Security|App Installer|Extension|Codec|HEIF|HEVC|VP9|WebP|AV1|Raw Image|Intel|Realtek|Dolby|HP ", RegexOptions.IgnoreCase);

        public static List<ProgramInfo> List(Dictionary<string, StorePkg> pkgs)
        {
            Dictionary<string, ProgramInfo> res = new Dictionary<string, ProgramInfo>(StringComparer.OrdinalIgnoreCase);
            var sources = new[] {
                new { Hive = RegistryHive.LocalMachine, Key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall" },
                new { Hive = RegistryHive.LocalMachine, Key = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" },
                new { Hive = RegistryHive.CurrentUser, Key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall" } };
            foreach (var s in sources)
            {
                try
                {
                    using (RegistryKey root = RegistryKey.OpenBaseKey(s.Hive, RegistryView.Registry64).OpenSubKey(s.Key))
                    {
                        if (root == null) continue;
                        foreach (string id in root.GetSubKeyNames())
                        {
                            using (RegistryKey k = root.OpenSubKey(id))
                            {
                                if (k == null) continue;
                                string name = k.GetValue("DisplayName") as string, un = k.GetValue("UninstallString") as string;
                                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(un)) continue;
                                if (Convert.ToInt32(k.GetValue("SystemComponent", 0)) == 1 || k.GetValue("ParentKeyName") != null) continue;
                                string rt = k.GetValue("ReleaseType") as string ?? "";
                                if (rt == "Update" || rt == "Hotfix" || rt == "Security Update") continue;
                                string d = k.GetValue("InstallDate") as string ?? "";
                                if (Regex.IsMatch(d, @"^\d{8}$")) d = d.Substring(0, 4) + "-" + d.Substring(4, 2) + "-" + d.Substring(6, 2); else d = "";
                                int size = 0; try { size = (int)(Convert.ToDouble(k.GetValue("EstimatedSize", 0)) / 1024); } catch { }
                                ProgramInfo p = new ProgramInfo { Name = name, Publisher = k.GetValue("Publisher") as string ?? "", Installed = d, SizeMB = size,
                                    Version = k.GetValue("DisplayVersion") as string ?? "", Type = "Program", Uninstall = un, Id = id,
                                    Note = Keep.IsMatch(name) ? "Keep - needed by Windows or other programs" : "" };
                                if (!res.ContainsKey(name + "|P")) res[name + "|P"] = p;
                            }
                        }
                    }
                }
                catch { }
            }
            foreach (StorePkg s in pkgs.Values)
            {
                if (s.Framework || s.SystemApp) continue;
                ProgramInfo p = new ProgramInfo { Name = s.Display, Publisher = s.Publisher ?? "", Installed = s.Installed == DateTime.MinValue ? "" : s.Installed.ToString("yyyy-MM-dd"),
                    Type = "Store app", Id = s.FullName, Note = KeepStore.IsMatch(s.Display) ? "Part of Windows - better to keep" : "" };
                if (!res.ContainsKey(p.Name + "|S")) res[p.Name + "|S"] = p;
            }
            return res.Values.ToList();
        }

        public static void Uninstall(ProgramInfo p)
        {
            if (p.Type == "Store app") { Process.Start("ms-settings:appsfeatures"); return; }
            Match m = Regex.Match(p.Uninstall, @"(\{[0-9A-Fa-f\-]+\})");
            if (p.Uninstall.IndexOf("msiexec", StringComparison.OrdinalIgnoreCase) >= 0 && m.Success) { Process.Start("msiexec.exe", "/X" + m.Groups[1].Value); return; }
            string[] x = Startup.SplitCommand(p.Uninstall);
            Process.Start(new ProcessStartInfo(x[0], x[1]) { UseShellExecute = true });
        }
    }

    // ================================================================ network test
    // ---------- Internet monitor: a quiet test every 30 minutes. Only reads and tests - never changes network settings.
    class MonResult { public DateTime Time; public string Connection = "None", Network = "", Result = ""; public double? Down; public int? RouterMs, GoogleMs, DnsMs; }
    static class Monitor
    {
        public static string MonCsv { get { return Path.Combine(App.DataDir, "internet-monitor.csv"); } }
        public static string AlertCsv { get { return Path.Combine(App.DataDir, "alerts.csv"); } }
        [DllImport("dnsapi.dll", EntryPoint = "DnsQuery_W", CharSet = CharSet.Unicode)] static extern int DnsQuery(string name, ushort type, uint options, IntPtr extra, out IntPtr results, IntPtr reserved);
        [DllImport("dnsapi.dll")] static extern void DnsRecordListFree(IntPtr list, int freeType);
        static int? AvgPing(string host)
        {
            List<long> l = new List<long>();
            try { using (Ping p = new Ping()) for (int i = 0; i < 3; i++) { PingReply r = p.Send(host, 2000); if (r.Status == IPStatus.Success) l.Add(r.RoundtripTime); } } catch { }
            return l.Count > 0 ? (int?)(int)l.Average() : null;
        }
        public static MonResult Run()
        {
            MonResult r = new MonResult { Time = DateTime.Now };
            foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var gw = n.GetIPProperties().GatewayAddresses.FirstOrDefault(g => g.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                if (gw == null) continue;
                r.Connection = n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 || Regex.IsMatch(n.Description + " " + n.Name, "Wi-?Fi|Wireless|WLAN|802\\.11", RegexOptions.IgnoreCase) ? "Wi-Fi" : "Ethernet";
                try
                {
                    using (var q = new System.Management.ManagementObjectSearcher(@"root\StandardCimv2", "SELECT Name, InterfaceAlias FROM MSFT_NetConnectionProfile"))
                        foreach (System.Management.ManagementBaseObject o in q.Get()) if (Convert.ToString(o["InterfaceAlias"]) == n.Name) r.Network = Convert.ToString(o["Name"]);
                }
                catch { }
                r.RouterMs = AvgPing(gw.Address.ToString());
                break;
            }
            r.GoogleMs = AvgPing("8.8.8.8");
            List<double> d = new List<double>();
            foreach (string h in new[] { "www.wikipedia.org", "www.bbc.com", "www.amazon.com" })
            {
                IntPtr res; Stopwatch sw = Stopwatch.StartNew();
                try { if (DnsQuery(h, 1, 0x8 /* bypass cache */, IntPtr.Zero, out res, IntPtr.Zero) == 0) { d.Add(sw.Elapsed.TotalMilliseconds); DnsRecordListFree(res, 1); } } catch { }
            }
            if (d.Count > 0) r.DnsMs = (int)d.Average();
            try { double? m = NetTest.Mbps(NetTest.Run("-s -o NUL --max-time 60 -w \"%{size_download} %{time_total}\" \"https://speed.cloudflare.com/__down?bytes=25000000\"", 70000)); if (m.HasValue && m.Value > 0.05) r.Down = m; } catch { }
            return r;
        }
        static string N(object v) { return v == null ? "" : Convert.ToString(v, App.Inv); }
        static string Q(string v) { return "\"" + (v ?? "").Replace("\"", "'") + "\""; }
        public static void Save(MonResult r)
        {
            Directory.CreateDirectory(App.DataDir);
            bool head = !File.Exists(MonCsv);
            using (StreamWriter w = new StreamWriter(MonCsv, true, Encoding.UTF8))
            {
                if (head) w.WriteLine("Time,Connection,Network,DownMbps,RouterMs,GoogleMs,DnsMs,Result");
                w.WriteLine(string.Join(",", r.Time.ToString("s"), Q(r.Connection), Q(r.Network), N(r.Down), N(r.RouterMs), N(r.GoogleMs), N(r.DnsMs), Q(r.Result)));
            }
        }
        static List<string> SplitCsv(string line)
        {
            List<string> c = new List<string>(); StringBuilder b = new StringBuilder(); bool q = false;
            foreach (char ch in line) { if (ch == '"') q = !q; else if (ch == ',' && !q) { c.Add(b.ToString()); b.Clear(); } else b.Append(ch); }
            c.Add(b.ToString()); return c;
        }
        public static List<MonResult> Load(int days)
        {
            List<MonResult> l = new List<MonResult>(); DateTime since = DateTime.Now.AddDays(-days);
            if (!File.Exists(MonCsv)) return l;
            foreach (string line in File.ReadAllLines(MonCsv).Skip(1))
            {
                List<string> c = SplitCsv(line); if (c.Count < 8) continue;
                DateTime t; if (!DateTime.TryParse(c[0], App.Inv, DateTimeStyles.None, out t) || t < since) continue;
                double dd; int i;
                MonResult r = new MonResult { Time = t, Connection = c[1], Network = c[2], Result = c[7] };
                if (double.TryParse(c[3], NumberStyles.Float, App.Inv, out dd)) r.Down = dd;
                if (int.TryParse(c[4], out i)) r.RouterMs = i; if (int.TryParse(c[5], out i)) r.GoogleMs = i; if (int.TryParse(c[6], out i)) r.DnsMs = i;
                l.Add(r);
            }
            return l;
        }
        public static void Alert(string area, string message)
        {
            try
            {
                Directory.CreateDirectory(App.DataDir);
                bool head = !File.Exists(AlertCsv);
                using (StreamWriter w = new StreamWriter(AlertCsv, true, Encoding.UTF8)) { if (head) w.WriteLine("Time,Area,Message"); w.WriteLine(DateTime.Now.ToString("s") + "," + Q(area) + "," + Q(message)); }
            }
            catch { }
        }
        public static List<string[]> Alerts(int max)
        {
            if (!File.Exists(AlertCsv)) return new List<string[]>();
            return File.ReadAllLines(AlertCsv).Skip(1).Select(x => SplitCsv(x).ToArray()).Where(x => x.Length >= 3).Reverse().Take(max).ToList();
        }
    }

    class NetResult { public DateTime Time; public double? Down, Up; public int? Ping, Dns, Site; public string Servers = "", Link = ""; }

    static class NetTest
    {
        static string Curl { get { return Path.Combine(Environment.SystemDirectory, "curl.exe"); } }

        public static string Run(string args, int timeoutMs)
        {
            ProcessStartInfo psi = new ProcessStartInfo(Curl, args) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
            using (Process p = Process.Start(psi))
            {
                string o = p.StandardOutput.ReadToEnd();
                p.WaitForExit(timeoutMs);
                return o.Trim();
            }
        }
        public static double? Mbps(string output)
        {
            string[] x = output.Split(' ');
            double size, t;
            if (x.Length >= 2 && double.TryParse(x[0], NumberStyles.Float, App.Inv, out size) && double.TryParse(x[1], NumberStyles.Float, App.Inv, out t) && t > 0)
                return Math.Round(size * 8 / 1e6 / t, 1);
            return null;
        }

        public static NetResult RunAll()
        {
            NetResult r = new NetResult { Time = DateTime.Now };
            try
            {
                NetworkInterface a = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.OperationalStatus == OperationalStatus.Up &&
                    (n.NetworkInterfaceType == NetworkInterfaceType.Ethernet || n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) && n.Speed > 0);
                if (a != null) r.Link = a.Name + " (" + (a.Speed >= 1000000000 ? (a.Speed / 1000000000) + " Gbps" : (a.Speed / 1000000) + " Mbps") + ")";
            }
            catch { }
            try
            {
                List<long> pings = new List<long>();
                using (Ping ping = new Ping()) { for (int i = 0; i < 4; i++) { PingReply pr = ping.Send("1.1.1.1", 2000); if (pr.Status == IPStatus.Success) pings.Add(pr.RoundtripTime); } }
                if (pings.Count > 0) r.Ping = (int)pings.Average();
            }
            catch { }
            List<double> dns = new List<double>();
            foreach (string h in new[] { "www.wikipedia.org", "www.youtube.com", "www.amazon.com" })
            {
                Stopwatch sw = Stopwatch.StartNew(); try { Dns.GetHostAddresses(h); dns.Add(sw.Elapsed.TotalMilliseconds); } catch { }
            }
            if (dns.Count > 0) r.Dns = (int)dns.Average();
            List<string> servers = new List<string>(); double best = -1;
            foreach (string[] srv in new[] { new[] { "Cloudflare", "https://speed.cloudflare.com/__down?bytes=50000000" }, new[] { "Hetzner", "https://ash-speed.hetzner.com/100MB.bin" } })
            {
                try { double? s = Mbps(Run("-s -o NUL --max-time 15 -w \"%{size_download} %{time_total}\" \"" + srv[1] + "\"", 30000)); if (s.HasValue) { servers.Add(srv[0] + " " + s.Value.ToString(App.Inv)); best = Math.Max(best, s.Value); } } catch { }
            }
            if (best >= 0) r.Down = best;
            r.Servers = string.Join("; ", servers);
            string tmp = Path.GetTempFileName();
            try
            {
                File.WriteAllBytes(tmp, new byte[4000000]);
                r.Up = Mbps(Run("-s -o NUL --max-time 15 -X POST --data-binary \"@" + tmp + "\" -w \"%{size_upload} %{time_total}\" https://speed.cloudflare.com/__up", 30000));
            }
            catch { }
            finally { try { File.Delete(tmp); } catch { } }
            List<double> sites = new List<double>();
            foreach (string u in new[] { "https://www.google.com", "https://www.youtube.com", "https://www.wikipedia.org" })
            {
                try { double t; if (double.TryParse(Run("-s -o NUL --max-time 15 -w \"%{time_starttransfer}\" " + u, 20000), NumberStyles.Float, App.Inv, out t) && t > 0) sites.Add(t * 1000); } catch { }
            }
            if (sites.Count > 0) r.Site = (int)sites.Average();
            return r;
        }

        static string N(double? v) { return v.HasValue ? v.Value.ToString(App.Inv) : ""; }
        static string N(int? v) { return v.HasValue ? v.Value.ToString(App.Inv) : ""; }

        public static void Save(NetResult r)
        {
            bool head = !File.Exists(App.NetCsv);
            using (StreamWriter w = new StreamWriter(App.NetCsv, true, Encoding.UTF8))
            {
                if (head) w.WriteLine("Time,DownMbps,UpMbps,PingMs,DnsMs,SiteMs,Servers,Link");
                w.WriteLine(string.Join(",", r.Time.ToString("s"), N(r.Down), N(r.Up), N(r.Ping), N(r.Dns), N(r.Site), r.Servers.Replace(",", " "), r.Link.Replace(",", " ")));
            }
        }

        public static List<NetResult> Load()
        {
            List<NetResult> res = new List<NetResult>();
            if (!File.Exists(App.NetCsv)) return res;
            foreach (string line in File.ReadAllLines(App.NetCsv).Skip(1))
            {
                string[] c = line.Split(',');
                if (c.Length < 8) continue;
                NetResult r = new NetResult(); DateTime t; double d; int i;
                if (!DateTime.TryParse(c[0], App.Inv, DateTimeStyles.None, out t)) continue;
                r.Time = t;
                if (double.TryParse(c[1], NumberStyles.Float, App.Inv, out d)) r.Down = d;
                if (double.TryParse(c[2], NumberStyles.Float, App.Inv, out d)) r.Up = d;
                if (int.TryParse(c[3], out i)) r.Ping = i;
                if (int.TryParse(c[4], out i)) r.Dns = i;
                if (int.TryParse(c[5], out i)) r.Site = i;
                r.Servers = c[6]; r.Link = c[7];
                res.Add(r);
            }
            return res;
        }
    }

    // ================================================================ suggestions + report
    class Tip { public string Level, Title, Detail; public Tip(string l, string t, string d) { Level = l; Title = t; Detail = d; } }

    static class Advice
    {
        static int MbOf(Process[] procs, string name)
        {
            long s = 0;
            foreach (Process p in procs) { try { if (p.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase)) s += p.PrivateMemorySize64; } catch { } }
            return (int)(s / 1048576);
        }

        public static List<Tip> Get(Live live)
        {
            List<Tip> t = new List<Tip>();
            Mem m = Mem.Get();
            Process[] procs = Process.GetProcesses();
            if (m.Pct >= 80)
            {
                string extra = m.TotalGB <= 8.5 ? " This PC has only " + m.TotalGB.ToString(App.Inv) + " GB of memory. On thin laptops like this one it is usually soldered and cannot be upgraded, so running fewer programs at once is the fix; choose 16 GB or more for your next computer." : "";
                t.Add(new Tip("High", "Memory is " + m.Pct + "% full - the main reason programs open slowly", "Close programs you are not using (Running apps tab) and switch off startup apps you do not need (Startup apps tab)." + extra));
            }
            int claude = MbOf(procs, "claude") + MbOf(procs, "node");
            if (claude >= 1500) t.Add(new Tip("High", "Claude and its add-ons are using about " + Math.Round(claude / 1024.0, 1).ToString(App.Inv) + " GB", "Quit Claude (right-click its icon near the clock > Quit) when you are not using it, and switch off add-ons (plugins) you do not use in Claude > Settings."));
            int chrome = MbOf(procs, "chrome"), edge = MbOf(procs, "msedge");
            if (chrome > 0 && edge > 0) t.Add(new Tip("Medium", "Two browsers are open (Chrome " + chrome + " MB, Edge " + edge + " MB)", "Use one browser. In Edge turn off Settings > System and performance > 'Startup boost' so it does not load by itself."));
            if (chrome > 0) t.Add(new Tip("Tip", "Chrome: turn on Memory Saver", "Chrome menu > Settings > Performance > Memory Saver. Shopping and news sites with many ads use far more memory than plain pages, even with only a few tabs."));
            ChromeVideoCheck(t);
            int cop = MbOf(procs, "copilotapp");
            if (cop >= 150) t.Add(new Tip("Medium", "Copilot is running in the background (" + cop + " MB)", "If you do not use it, close it on the Running apps tab, switch it off on the Startup apps tab, or uninstall it."));
            try
            {
                double up = TimeSpan.FromMilliseconds(Environment.TickCount & int.MaxValue).TotalDays;
                using (PerformanceCounter pc = new PerformanceCounter("System", "System Up Time")) { pc.NextValue(); up = pc.NextValue() / 86400.0; }
                if (up >= 3) t.Add(new Tip("Medium", "Not restarted for " + Math.Floor(up) + " days", "Restart (Start > Power > Restart) every 2-3 days. Closing the lid is not a restart."));
            }
            catch { }
            NetResult net = NetTest.Load().LastOrDefault();
            if (net != null)
            {
                if (net.Down.HasValue && net.Down.Value < 25) t.Add(new Tip("High", "Internet download is slow: " + net.Down.Value.ToString(App.Inv) + " Mbps", "Restart the modem/router (off for 30 seconds). Plug the cable straight into the modem. Test again; if it stays slow, call your internet provider."));
                if (net.Dns.HasValue && net.Dns.Value > 120) t.Add(new Tip("Medium", "Looking up website names is slow (" + net.Dns.Value + " ms)", "Cloudflare DNS (1.1.1.1 and 1.0.0.1) can make websites start opening sooner: Settings > Network & internet > Ethernet (or Wi-Fi) > DNS server assignment > Edit > Manual."));
            }
            else t.Add(new Tip("Tip", "Test your internet", "Use the Network tab to check download speed and how quickly websites answer."));
            live.UpdateDisk();
            if (live.DiskTotalGB > 0 && live.DiskFreeGB < live.DiskTotalGB * 0.15) t.Add(new Tip("High", "Disk almost full (" + live.DiskFreeGB + " GB free)", "Uninstall programs you do not use, then Settings > System > Storage > Cleanup recommendations."));
            StartupCheck(t);
            t.Add(new Tip("Tip", "Use \"Best performance\" when plugged in", "Settings > System > Power & battery > Power mode."));
            t.Add(new Tip("Tip", "One antivirus only", "Keep just one antivirus (Norton on this PC). Do not add a second antivirus or a \"PC cleaner\" - they slow each other down."));
            return t;
        }

        // Chrome install path, or null when Chrome is not installed. The per-machine install is checked first;
        // the per-user key is only a fallback for per-user installs.
        public static string ChromePath()
        {
            foreach (RegistryKey root in new[] { Registry.LocalMachine, Registry.CurrentUser })
            {
                try
                {
                    using (RegistryKey k = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe"))
                    {
                        string path = k == null ? null : k.GetValue("") as string;
                        if (!string.IsNullOrEmpty(path) && File.Exists(path)) return path;
                    }
                }
                catch { }
            }
            return null;
        }

        // Videos slow in Chrome but fine in Edge: flags Chrome's graphics acceleration being off, then lists the fixes in order
        static void ChromeVideoCheck(List<Tip> t)
        {
            if (ChromePath() == null) return;
            bool accelOff = false;
            try
            {
                string state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\User Data\Local State");
                if (File.Exists(state))
                    accelOff = Regex.IsMatch(File.ReadAllText(state), "\"hardware_acceleration_mode\"\\s*:\\s*\\{\\s*\"enabled\"\\s*:\\s*false");
            }
            catch { }
            if (accelOff)
                t.Add(new Tip("High", "Chrome is not using the graphics card for videos",
                    "Graphics acceleration is switched off in Chrome, so videos are played by the processor and can stutter. Press 'Chrome graphics setting' on this tab, turn on 'Use graphics acceleration when available', then press Relaunch."));
            t.Add(new Tip("Tip", "Videos slow in Chrome but fine in Edge? Try these in order",
                "Test a video after each step.\n" +
                "1. Graphics acceleration: press 'Chrome graphics setting' on this tab and turn on 'Use graphics acceleration when available', then Relaunch. To check, type chrome://gpu in Chrome's address bar: 'Video Decode' should say 'Hardware accelerated'.\n" +
                "2. Extensions: press Ctrl + Shift + N to open an Incognito window and play the same video. If it is smooth there, an extension is the cause: type chrome://extensions, turn them all off, then back on one at a time, and remove any you did not add yourself.\n" +
                "3. Energy saver: type chrome://settings/performance and turn off Energy saver (keep Memory saver on).\n" +
                "4. Graphics chip: press 'Windows graphics settings' on this tab, find Google Chrome > Options > High performance > Save, then restart Chrome.\n" +
                "5. Old settings and cache: type chrome://flags and press 'Reset all', then chrome://settings/clearBrowserData > 'Cached images and files' > All time > Clear data. You stay signed in.\n" +
                "6. Last resort: chrome://settings/reset > 'Restore settings to their original defaults'. Bookmarks and passwords are kept; extensions are turned off."));
        }

        // Start-up / display check: forced power-offs (frozen or black screen on start or wake), Fast Startup, old graphics driver
        static void StartupCheck(List<Tip> t)
        {
            try
            {
                bool fast = false;
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Power"))
                    if (k != null) fast = Convert.ToInt32(k.GetValue("HiberbootEnabled", 0)) == 1;
                int forced = 0;
                string q = "*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and (EventID=41) and TimeCreated[timediff(@SystemTime) <= 2592000000]]]";
                using (var reader = new System.Diagnostics.Eventing.Reader.EventLogReader(new System.Diagnostics.Eventing.Reader.EventLogQuery("System", System.Diagnostics.Eventing.Reader.PathType.LogName, q)))
                    while (reader.ReadEvent() != null) forced++;
                if (forced >= 2)
                    t.Add(new Tip("High", "The computer was switched off by force " + forced + " times in the last 30 days",
                        "This usually means the screen stayed black, or it froze, when starting or waking up." +
                        (fast ? " Fast Startup is on, which is a common cause on laptops: press 'Power button settings' on this tab > 'Change settings that are currently unavailable' > untick 'Turn on fast startup' > Save changes." : "") +
                        " Also update the graphics driver (your computer maker's update app, or Windows Update > Advanced options > Optional updates). Next time the screen is black, first press Windows + Ctrl + Shift + B together: it restarts the display without losing your work."));
                else if (fast)
                    t.Add(new Tip("Tip", "If the screen is ever black after switching on", "Press Windows + Ctrl + Shift + B together to restart the display. If it keeps happening, turn off Fast Startup ('Power button settings' on this tab)."));
            }
            catch { }
            try
            {
                // display adapters: driver date is stored as M-d-yyyy
                using (RegistryKey cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                {
                    if (cls == null) return;
                    foreach (string sub in cls.GetSubKeyNames().Where(n => Regex.IsMatch(n, @"^\d{4}$")))
                    {
                        using (RegistryKey a = cls.OpenSubKey(sub))
                        {
                            string ds = a == null ? null : a.GetValue("DriverDate") as string; DateTime d;
                            if (ds != null && DateTime.TryParseExact(ds, new[] { "M-d-yyyy", "MM-dd-yyyy" }, App.Inv, DateTimeStyles.None, out d) && d < DateTime.Now.AddMonths(-9))
                            {
                                t.Add(new Tip("Medium", "The graphics driver is " + (int)((DateTime.Now - d).TotalDays / 30) + " months old (" + (a.GetValue("DriverDesc") ?? "display adapter") + ")",
                                    "Newer drivers fix display, sleep and wake problems. Use your computer maker's update app (for example HP Support Assistant), or Windows Update > Advanced options > Optional updates."));
                                break;
                            }
                        }
                    }
                }
            }
            catch { }
        }

        static string E(string s) { return WebUtility.HtmlEncode(s ?? ""); }

        static string Chart(List<string[]> rows, int col, string color, string title)
        {
            if (rows.Count < 2) return "";
            List<double> v = new List<double>();
            foreach (string[] r in rows) { double d; v.Add(double.TryParse(r[col], NumberStyles.Float, App.Inv, out d) ? d : 0); }
            int w = 760, h = 170, l = 40, b = 22, tp = 10, n = v.Count;
            StringBuilder pts = new StringBuilder();
            for (int i = 0; i < n; i++) pts.AppendFormat(App.Inv, "{0:F1},{1:F1} ", l + (w - l - 6) * (double)i / (n - 1), tp + (h - tp - b) * (1 - Math.Min(v[i], 100) / 100));
            StringBuilder g = new StringBuilder();
            foreach (double f in new[] { 0.0, 0.5, 1.0 })
            {
                string y = (tp + (h - tp - b) * (1 - f)).ToString("F1", App.Inv);
                g.AppendFormat("<line x1='{0}' x2='{1}' y1='{2}' y2='{2}' class='grid'/><text x='{3}' y='{2}' dy='4' text-anchor='end' class='ax'>{4}%</text>", l, w - 6, y, l - 6, (int)(100 * f));
            }
            return "<div class='chart'><div class='ct'>" + title + " <span class='muted'>- average " + Math.Round(v.Average(), 1).ToString(App.Inv) + "% (while PC Care was open)</span></div><svg viewBox='0 0 " + w + " " + h + "'>" + g +
                "<polyline fill='none' stroke='" + color + "' stroke-width='2' points='" + pts.ToString().Trim() + "'/><text x='" + l + "' y='" + (h - 4) + "' class='ax'>" + E(rows[0][0].Replace("T", " ")) + "</text><text x='" + (w - 6) + "' y='" + (h - 4) + "' text-anchor='end' class='ax'>" + E(rows[rows.Count - 1][0].Replace("T", " ")) + "</text></svg></div>";
        }

        static string Card(string label, string val, string sub, string cls) { return "<div class='card " + cls + "'><div class='cl'>" + label + "</div><div class='cv'>" + E(val) + "</div><div class='cs'>" + E(sub) + "</div></div>"; }

        public static string Report(Live live)
        {
            DateTime now = DateTime.Now;
            Mem m = Mem.Get(); live.UpdateDisk();
            List<Tip> tips = Get(live);
            Dictionary<string, StorePkg> pkgs = Store.Load();
            List<StartupItem> st = Startup.List(pkgs);
            List<AppInfo> apps = Apps.List().Take(12).ToList();
            List<NetResult> nets = NetTest.Load();
            NetResult last = nets.LastOrDefault();
            List<string[]> hist = new List<string[]>();
            if (File.Exists(App.HistoryCsv))
                foreach (string line in File.ReadAllLines(App.HistoryCsv).Skip(1)) { string[] c = line.Split(','); DateTime t; if (c.Length >= 5 && DateTime.TryParse(c[0], App.Inv, DateTimeStyles.None, out t) && t >= now.AddDays(-7)) hist.Add(c); }
            if (hist.Count > 500) { int step = (int)Math.Ceiling(hist.Count / 500.0); hist = hist.Where((x, i) => i % step == 0).ToList(); }

            string model = "", cpu = "", os = "";
            try { using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS")) { model = (k.GetValue("SystemManufacturer") + " " + k.GetValue("SystemProductName")).Trim(); } } catch { }
            try { using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0")) { cpu = ((string)k.GetValue("ProcessorNameString")).Trim(); } } catch { }
            try { using (RegistryKey k = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion")) { os = (string)k.GetValue("ProductName"); if (Environment.OSVersion.Version.Build >= 22000) os = os.Replace("Windows 10", "Windows 11"); } } catch { }
            double uptime = 0; try { using (PerformanceCounter pc = new PerformanceCounter("System", "System Up Time")) { pc.NextValue(); uptime = pc.NextValue() / 86400.0; } } catch { }

            int score = 100;
            if (m.Pct >= 85) score -= 30; else if (m.Pct >= 75) score -= 15;
            if (last != null && last.Down.HasValue) { if (last.Down.Value < 10) score -= 25; else if (last.Down.Value < 25) score -= 10; }
            if (uptime >= 7) score -= 10; else if (uptime >= 3) score -= 5;
            int on = st.Count(s => s.Enabled);
            if (on >= 10) score -= 10;
            score = Math.Max(5, score);
            string sc = score >= 75 ? "good" : score >= 50 ? "warn" : "bad", sw = score >= 75 ? "Good" : score >= 50 ? "Needs attention" : "Struggling";

            StringBuilder h = new StringBuilder();
            h.Append("<!DOCTYPE html><html lang='en'><head><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><title>PC Care report - " + now.ToString("d MMM yyyy HH:mm", App.Inv) + "</title><style>");
            h.Append(":root{--bg:#f6f7f9;--fg:#1d2330;--mut:#6b7385;--card:#fff;--line:#e3e6ec;--good:#1f8a4c;--warn:#b7791f;--bad:#c53030;--acc:#2563eb}");
            h.Append("@media (prefers-color-scheme:dark){:root{--bg:#14171d;--fg:#e8ebf1;--mut:#9aa3b5;--card:#1d2129;--line:#2d3340;--good:#4ade80;--warn:#f6c453;--bad:#f87171;--acc:#60a5fa}}");
            h.Append("*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--fg);font:15px/1.5 'Segoe UI',system-ui,sans-serif}main{max-width:880px;margin:0 auto;padding:28px 20px 60px}");
            h.Append("h1{font-size:26px;margin:0}h2{font-size:18px;margin:32px 0 10px}.muted{color:var(--mut)}.sub{color:var(--mut);margin:4px 0 20px}");
            h.Append(".score{display:flex;gap:18px;align-items:center;background:var(--card);border:1px solid var(--line);border-radius:12px;padding:18px 20px}.big{font-size:44px;font-weight:700}");
            h.Append(".good{color:var(--good)}.warn{color:var(--warn)}.bad{color:var(--bad)}.cards{display:grid;grid-template-columns:repeat(auto-fit,minmax(150px,1fr));gap:10px;margin-top:12px}");
            h.Append(".card{background:var(--card);border:1px solid var(--line);border-radius:10px;padding:12px 14px}.cl{color:var(--mut);font-size:13px}.cv{font-size:22px;font-weight:650}.card.good .cv{color:var(--good)}.card.warn .cv{color:var(--warn)}.card.bad .cv{color:var(--bad)}.cs{font-size:12px;color:var(--mut)}");
            h.Append("table{width:100%;border-collapse:collapse;background:var(--card);border:1px solid var(--line);font-size:14px}th,td{text-align:left;padding:7px 10px;border-bottom:1px solid var(--line)}th{color:var(--mut)}");
            h.Append(".tip{background:var(--card);border:1px solid var(--line);border-left:4px solid var(--acc);border-radius:8px;padding:10px 14px;margin:8px 0}.tip.high{border-left-color:var(--bad)}.tip.medium{border-left-color:var(--warn)}");
            h.Append(".tip p{margin:4px 0 0;color:var(--mut);white-space:pre-line}.lvl{font-size:11px;text-transform:uppercase;color:var(--mut);margin-right:8px}.chart{background:var(--card);border:1px solid var(--line);border-radius:10px;padding:10px 12px;margin:10px 0}");
            h.Append(".ct{font-weight:600}svg{width:100%;height:auto}.grid{stroke:var(--line)}.ax{fill:var(--mut);font-size:11px}</style></head><body><main>");
            h.Append("<h1>PC Care report</h1><div class='sub'>" + E(model) + " &middot; " + E(cpu) + " &middot; " + m.TotalGB.ToString(App.Inv) + " GB memory &middot; " + E(os) + "<br>Snapshot " + now.ToString("dddd d MMMM yyyy, HH:mm", App.Inv) + " &middot; PC Care " + App.Version + "</div>");
            h.Append("<div class='score'><div class='big " + sc + "'>" + score + "</div><div><b class='" + sc + "'>" + sw + "</b><br><span class='muted'>Health score out of 100 (memory, internet, restarts, startup apps).</span></div></div><div class='cards'>");
            h.Append(Card("Memory in use", m.Pct + "%", m.UsedGB.ToString(App.Inv) + " of " + m.TotalGB.ToString(App.Inv) + " GB", m.Pct >= 85 ? "bad" : m.Pct >= 70 ? "warn" : "good"));
            h.Append(Card("Processor", live.Cpu + "%", "now", "")); h.Append(Card("Graphics", live.Gpu + "%", "now", ""));
            h.Append(Card("Disk free", live.DiskFreeGB + " GB", "of " + live.DiskTotalGB + " GB", ""));
            h.Append(last != null && last.Down.HasValue ? Card("Internet", last.Down.Value.ToString(App.Inv) + " Mbps", "down, ping " + (last.Ping.HasValue ? last.Ping.Value + " ms" : "-"), last.Down.Value < 25 ? "bad" : "good") : Card("Internet", "-", "not tested", ""));
            h.Append(Card("Since restart", uptime.ToString("F1", App.Inv) + " days", "restart every 2-3 days", uptime >= 3 ? "warn" : "good"));
            h.Append(Card("Startup apps on", on + " of " + st.Count, "start with Windows", ""));
            h.Append("</div><h2>Suggestions</h2>");
            foreach (Tip t in tips) h.Append("<div class='tip " + t.Level.ToLower() + "'><span class='lvl'>" + t.Level + "</span><b>" + E(t.Title) + "</b><p>" + E(t.Detail) + "</p></div>");
            string charts = Chart(hist, 2, "#e07b28", "Memory in use") + Chart(hist, 1, "#2563eb", "Processor (CPU)") + Chart(hist, 3, "#7c3aed", "Graphics (GPU)");
            h.Append("<h2>Usage</h2>" + (charts == "" ? "<p class='muted'>Charts appear after PC Care has been open for a while.</p>" : charts));
            h.Append("<h2>Biggest programs in memory now</h2><table><tr><th>Program</th><th>Description</th><th>Memory</th></tr>");
            foreach (AppInfo a in apps) h.Append("<tr><td>" + E(a.Name) + "</td><td>" + E(a.Desc) + "</td><td>" + a.MB + " MB</td></tr>");
            h.Append("</table><h2>Startup apps</h2><table><tr><th>App</th><th>Starts with Windows</th><th>Running now</th></tr>");
            foreach (StartupItem s in st) h.Append("<tr><td>" + E(s.Name) + "</td><td>" + (s.Enabled ? "On" : "<span class='muted'>Off</span>") + "</td><td>" + (s.Running ? "Yes" : "") + "</td></tr>");
            // internet monitor (7 days) and warnings, from the logs
            var mon = Monitor.Load(7);
            if (mon.Count > 0)
            {
                var okm = mon.Where(x => x.Down.HasValue).ToList();
                h.Append("</table><h2>Internet monitor (last 7 days)</h2><p class='muted'>" + mon.Count + " tests, " + mon.Count(x => x.Result != "OK") + " with a problem" +
                    (okm.Count > 0 ? "; average " + Math.Round(okm.Average(x => x.Down.Value), 1).ToString(App.Inv) + " Mbps, slowest " + okm.Min(x => x.Down.Value).ToString(App.Inv) + " Mbps" : "") + ".</p><table><tr><th>When</th><th>Connection</th><th>Down Mbps</th><th>Router ms</th><th>Google ms</th><th>Look-up ms</th><th>Result</th></tr>");
                foreach (MonResult mr in Enumerable.Reverse(mon).Take(20))
                    h.Append("<tr><td>" + mr.Time.ToString("ddd d MMM HH:mm", App.Inv) + "</td><td>" + E(mr.Connection) + "</td><td>" + (mr.Down.HasValue ? mr.Down.Value.ToString(App.Inv) : "-") + "</td><td>" + mr.RouterMs + "</td><td>" + mr.GoogleMs + "</td><td>" + mr.DnsMs + "</td><td>" + E(mr.Result) + "</td></tr>");
            }
            h.Append("</table><h2>Warnings (latest)</h2><table><tr><th>When</th><th>Area</th><th>What happened</th></tr>");
            var al = Monitor.Alerts(30);
            if (al.Count == 0) h.Append("<tr><td colspan='3' class='muted'>No warnings yet.</td></tr>");
            foreach (string[] a in al) h.Append("<tr><td>" + E(a[0].Replace("T", " ")) + "</td><td>" + E(a[1]) + "</td><td>" + E(a[2]) + "</td></tr>");
            h.Append("</table><h2>Internet tests</h2><table><tr><th>When</th><th>Down Mbps</th><th>Up Mbps</th><th>Ping ms</th><th>Lookup ms</th><th>Website reply ms</th></tr>");
            if (nets.Count == 0) h.Append("<tr><td colspan='6' class='muted'>No tests yet - use the Network tab.</td></tr>");
            foreach (NetResult n in Enumerable.Reverse(nets).Take(10))
                h.Append("<tr><td>" + n.Time.ToString("ddd d MMM HH:mm", App.Inv) + "</td><td>" + (n.Down.HasValue ? n.Down.Value.ToString(App.Inv) : "") + "</td><td>" + (n.Up.HasValue ? n.Up.Value.ToString(App.Inv) : "") + "</td><td>" + n.Ping + "</td><td>" + n.Dns + "</td><td>" + n.Site + "</td></tr>");
            h.Append("</table></main></body></html>");
            string file = Path.Combine(App.ReportDir, "PCCare-Report-" + now.ToString("yyyy-MM-dd_HHmm", App.Inv) + ".html");
            File.WriteAllText(file, h.ToString(), Encoding.UTF8);
            return file;
        }
    }

    // ================================================================ uninstall (Windows "Installed apps" calls PCCare.exe /uninstall)
    static class Uninstaller
    {
        public static int Run(string[] args)
        {
            if (!(args.Length > 2 && args[1] == "/stage2"))
            {
                if (MessageBox.Show("Remove PC Care from this computer?\n\nYour saved reports in " + App.DataDir + " are kept.", "Uninstall PC Care", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return 1;
                string tmp = Path.Combine(Path.GetTempPath(), "PCCare-uninstall.exe");
                File.Copy(Application.ExecutablePath, tmp, true);
                Process.Start(tmp, "/uninstall /stage2 \"" + Path.GetDirectoryName(Application.ExecutablePath) + "\"");
                return 0;
            }
            string dir = args[2];
            Thread.Sleep(1500);
            foreach (Process p in Process.GetProcessesByName("PCCare")) { try { p.CloseMainWindow(); if (!p.WaitForExit(5000)) p.Kill(); } catch { } }
            InstallInfo.RemoveShortcuts();
            try { Registry.CurrentUser.DeleteSubKeyTree(InstallInfo.UninstKey, false); } catch { }
            try { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Settings.RunKey, true)) { if (k != null) k.DeleteValue("PC Care", false); } } catch { }
            if (dir.TrimEnd('\\').EndsWith("PC Care", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < 10; i++) { try { if (Directory.Exists(dir)) Directory.Delete(dir, true); break; } catch { Thread.Sleep(500); } }
            }
            MessageBox.Show("PC Care has been removed.", "PC Care");
            return 0;
        }
    }

    // ================================================================ My PC: handy facts about this computer
    static class SystemInfo
    {
        static IEnumerable<System.Management.ManagementBaseObject> Wmi(string query, string scope = null)
        {
            List<System.Management.ManagementBaseObject> list = new List<System.Management.ManagementBaseObject>();
            try
            {
                using (var s = scope == null ? new System.Management.ManagementObjectSearcher(query) : new System.Management.ManagementObjectSearcher(scope, query))
                    foreach (System.Management.ManagementBaseObject o in s.Get()) list.Add(o);
            }
            catch { }
            return list;
        }
        static string S(System.Management.ManagementBaseObject o, string p) { try { return o == null || o[p] == null ? "" : Convert.ToString(o[p], App.Inv).Trim(); } catch { return ""; } }
        static DateTime? D(System.Management.ManagementBaseObject o, string p) { try { string v = S(o, p); if (v == "") return null; return System.Management.ManagementDateTimeConverter.ToDateTime(v); } catch { return null; } }

        public static List<string[]> Get(Live live)
        {
            List<string[]> rows = new List<string[]>();
            Action<string, string> add = (k, v) => { if (!string.IsNullOrWhiteSpace(v)) rows.Add(new[] { k, v.Trim() }); };
            var cs = Wmi("SELECT Manufacturer, Model, SystemSKUNumber FROM Win32_ComputerSystem").FirstOrDefault();
            var bios = Wmi("SELECT SerialNumber, SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS").FirstOrDefault();
            var cpu = Wmi("SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed FROM Win32_Processor").FirstOrDefault();
            var os = Wmi("SELECT Caption, BuildNumber, InstallDate, LastBootUpTime FROM Win32_OperatingSystem").FirstOrDefault();
            add("Brand", S(cs, "Manufacturer"));
            add("Model", S(cs, "Model"));
            add("Product number", S(cs, "SystemSKUNumber"));
            add("Serial number", S(bios, "SerialNumber"));
            add("PC name", Environment.MachineName);
            add("Signed-in user", Environment.UserName);
            string disp = "", ubr = "";
            try { using (RegistryKey k = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64).OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion")) { disp = Convert.ToString(k.GetValue("DisplayVersion")); ubr = Convert.ToString(k.GetValue("UBR")); } } catch { }
            DateTime? inst = D(os, "InstallDate");
            add("Windows", Regex.Replace(S(os, "Caption"), "^Microsoft ", "") + ", version " + disp + " (build " + S(os, "BuildNumber") + "." + ubr + ")" + (inst.HasValue ? ", installed " + inst.Value.ToString("d MMM yyyy", App.Inv) : ""));
            if (cpu != null)
            {
                double ghz = Convert.ToDouble(cpu["MaxClockSpeed"]) / 1000.0; string now = "";
                try { using (var pc = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total")) { pc.NextValue(); Thread.Sleep(300); now = ", running at " + (ghz * pc.NextValue() / 100).ToString("F1", App.Inv) + " GHz now"; } } catch { }
                add("Processor", Regex.Replace(Regex.Replace(S(cpu, "Name"), @"\(R\)|\(TM\)", ""), @"\s+", " ") + " - " + S(cpu, "NumberOfCores") + " cores, " + S(cpu, "NumberOfLogicalProcessors") + " threads, " + ghz.ToString("F1", App.Inv) + " GHz base" + now);
            }
            var mods = Wmi("SELECT Capacity, ConfiguredClockSpeed, DeviceLocator FROM Win32_PhysicalMemory").ToList();
            Mem m = Mem.Get();
            if (mods.Count > 0)
            {
                long total = mods.Sum(o => Convert.ToInt64(o["Capacity"]));
                string spd = mods.Select(o => S(o, "ConfiguredClockSpeed")).FirstOrDefault(x => x != "" && x != "0");
                bool onb = mods.All(o => Regex.IsMatch(S(o, "DeviceLocator"), "on ?board|solder", RegexOptions.IgnoreCase));
                add("Memory (RAM)", Math.Round(total / 1073741824.0) + " GB installed (" + mods.Count + " x " + Math.Round(Convert.ToInt64(mods[0]["Capacity"]) / 1073741824.0) + " GB" + (spd != null ? ", " + spd + " MT/s" : "") + ", " + (onb ? "soldered, not upgradeable" : "in slots") + ") - " + m.TotalGB.ToString(App.Inv) + " GB usable");
            }
            else add("Memory (RAM)", m.TotalGB.ToString(App.Inv) + " GB usable");
            foreach (var g in Wmi("SELECT Name, DriverVersion, DriverDate, CurrentHorizontalResolution, CurrentVerticalResolution, CurrentRefreshRate FROM Win32_VideoController"))
            {
                DateTime? dd = D(g, "DriverDate");
                add("Graphics", S(g, "Name") + (dd.HasValue ? " (driver " + S(g, "DriverVersion") + ", " + dd.Value.ToString("d MMM yyyy", App.Inv) + ")" : ""));
                if (S(g, "CurrentHorizontalResolution") != "") add("Screen", S(g, "CurrentHorizontalResolution") + " x " + S(g, "CurrentVerticalResolution") + ", " + S(g, "CurrentRefreshRate") + " Hz");
            }
            foreach (var d in Wmi("SELECT FriendlyName, Size, MediaType, HealthStatus FROM MSFT_PhysicalDisk", @"root\Microsoft\Windows\Storage"))
            {
                string media = S(d, "MediaType") == "4" ? "SSD" : S(d, "MediaType") == "3" ? "hard disk" : "drive";
                string health = S(d, "HealthStatus") == "0" ? "Healthy" : S(d, "HealthStatus") == "1" ? "Warning" : S(d, "HealthStatus") == "2" ? "Unhealthy" : "unknown";
                add("Storage", S(d, "FriendlyName") + " - " + (Convert.ToInt64(d["Size"]) / 1073741824L) + " GB " + media + ", health: " + health);
            }
            live.UpdateDisk();
            add("Disk space", live.DiskFreeGB + " GB free of " + live.DiskTotalGB + " GB on " + Path.GetPathRoot(Environment.SystemDirectory).TrimEnd('\\'));
            var full = Wmi("SELECT FullChargedCapacity FROM BatteryFullChargedCapacity", @"root\wmi").FirstOrDefault();
            if (full != null)
            {
                var design = Wmi("SELECT DesignedCapacity FROM BatteryStaticData", @"root\wmi").FirstOrDefault();
                var bat = Wmi("SELECT EstimatedChargeRemaining FROM Win32_Battery").FirstOrDefault();
                double fc = Convert.ToDouble(full["FullChargedCapacity"]);
                add("Battery", "holds " + (fc / 1000).ToString("F1", App.Inv) + " Wh when full" + (design != null && S(design, "DesignedCapacity") != "" ? " (" + (int)(100 * fc / Convert.ToDouble(design["DesignedCapacity"])) + "% of new)" : "") + (bat != null ? ", now " + S(bat, "EstimatedChargeRemaining") + "%" : ""));
            }
            foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
                if (n.OperationalStatus == OperationalStatus.Up && (n.NetworkInterfaceType == NetworkInterfaceType.Ethernet || n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) && n.Speed > 0 && !n.Description.ToLower().Contains("virtual"))
                    add("Network", n.Description + " (" + (n.Speed >= 1000000000 ? (n.Speed / 1000000000.0).ToString("F1", App.Inv) + " Gbps" : (n.Speed / 1000000) + " Mbps") + ")");
            DateTime? br = D(bios, "ReleaseDate");
            add("BIOS", S(bios, "SMBIOSBIOSVersion") + (br.HasValue ? ", " + br.Value.ToString("d MMM yyyy", App.Inv) : ""));
            DateTime? boot = D(os, "LastBootUpTime");
            if (boot.HasValue) { TimeSpan ago = DateTime.Now - boot.Value; add("Last restart", boot.Value.ToString("ddd d MMM, HH:mm", App.Inv) + " (" + (ago.TotalDays >= 1 ? ago.TotalDays.ToString("F1", App.Inv) + " days ago" : (int)ago.TotalHours + " hours ago") + ")"); }
            return rows;
        }
    }

    // ================================================================ graphics
    // Details of the graphics card and its memory, health checks (driver age, display driver resets,
    // graphics error snapshots, black screens after starting) and care tips.
    class GfxReport { public string Status = "Good"; public List<string[]> Rows = new List<string[]>(); public List<MemFinding> Findings = new List<MemFinding>(); }

    static class Graphics2
    {
        static int CountEvents(string log, string xpath)
        {
            int n = 0;
            try { using (var r = new System.Diagnostics.Eventing.Reader.EventLogReader(new System.Diagnostics.Eventing.Reader.EventLogQuery(log, System.Diagnostics.Eventing.Reader.PathType.LogName, xpath))) while (r.ReadEvent() != null) n++; }
            catch { }
            return n;
        }

        public static GfxReport Check(Live live)
        {
            GfxReport rep = new GfxReport();
            Action<string, string> row = (k, v) => { if (!string.IsNullOrWhiteSpace(v)) rep.Rows.Add(new[] { k, v.Trim() }); };
            List<MemFinding> f = rep.Findings;
            Mem mem = Mem.Get();
            const string thirty = "TimeCreated[timediff(@SystemTime) <= 2592000000]";

            // VRAM per adapter from the driver's registry entry
            Dictionary<string, double> vramByName = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (RegistryKey cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                    if (cls != null)
                        foreach (string sub in cls.GetSubKeyNames().Where(n => Regex.IsMatch(n, @"^\d{4}$")))
                            using (RegistryKey a = cls.OpenSubKey(sub))
                            {
                                if (a == null) continue;
                                string desc = a.GetValue("DriverDesc") as string; object q = a.GetValue("HardwareInformation.qwMemorySize");
                                if (desc != null) vramByName[desc] = q == null ? 0 : Convert.ToDouble(q);
                            }
            }
            catch { }
            // graphics memory in use now
            double ded = 0, sha = 0;
            try
            {
                var cat = new PerformanceCounterCategory("GPU Adapter Memory");
                foreach (string inst in cat.GetInstanceNames())
                {
                    using (var d = new PerformanceCounter("GPU Adapter Memory", "Dedicated Usage", inst)) ded += d.NextValue();
                    using (var s = new PerformanceCounter("GPU Adapter Memory", "Shared Usage", inst)) sha += s.NextValue();
                }
            }
            catch { }

            try
            {
                using (var s = new System.Management.ManagementObjectSearcher("SELECT Name, AdapterCompatibility, DriverVersion, DriverDate, CurrentHorizontalResolution, CurrentVerticalResolution, CurrentRefreshRate, ConfigManagerErrorCode FROM Win32_VideoController"))
                    foreach (System.Management.ManagementBaseObject c in s.Get())
                    {
                        string name = Convert.ToString(c["Name"]); double vram; vramByName.TryGetValue(name ?? "", out vram);
                        bool integrated = vram < 512.0 * 1048576 && (Regex.IsMatch(name ?? "", @"Intel|UHD|Iris|Radeon\(TM\) Graphics|Vega|Adreno") || vram == 0);
                        row("Graphics card", name);
                        row("Type", integrated ? "Built into the processor (integrated) - it shares the main memory" : "Separate graphics card (dedicated) with its own memory");
                        row("Graphics memory", integrated ? "No separate memory: it borrows up to " + (mem.TotalGB / 2).ToString("F1", App.Inv) + " GB of the " + mem.TotalGB.ToString(App.Inv) + " GB main memory when needed" : Math.Round(vram / 1073741824.0) + " GB of its own (VRAM)");
                        row("Maker", Convert.ToString(c["AdapterCompatibility"]));
                        string dd = Convert.ToString(c["DriverDate"]);
                        if (!string.IsNullOrEmpty(dd))
                        {
                            DateTime d = System.Management.ManagementDateTimeConverter.ToDateTime(dd);
                            int age = (int)((DateTime.Now - d).TotalDays / 30);
                            row("Driver", "version " + c["DriverVersion"] + ", dated " + d.ToString("d MMM yyyy", App.Inv) + " (" + age + " months old)");
                            if (age >= 9) f.Add(new MemFinding("Attention", "The graphics driver is " + age + " months old", "Newer drivers fix display, sleep/wake and black-screen problems and improve speed. Press \"Update graphics driver\"."));
                        }
                        if (c["CurrentHorizontalResolution"] != null) row("Screen", c["CurrentHorizontalResolution"] + " x " + c["CurrentVerticalResolution"] + " at " + c["CurrentRefreshRate"] + " Hz");
                        int code = c["ConfigManagerErrorCode"] == null ? 0 : Convert.ToInt32(c["ConfigManagerErrorCode"]);
                        row("Status", code == 0 ? "Working normally" : "Problem (Windows device code " + code + ")");
                        if (code != 0) f.Add(new MemFinding("Problem", "Windows reports a problem with " + name + " (code " + code + ")", "Open \"Device Manager\", right-click the display adapter and choose \"Update driver\", or reinstall the driver from the computer maker."));
                    }
            }
            catch { }
            row("Using now", live.Gpu + "% busy; " + Math.Round((ded + sha) / 1048576) + " MB of memory in use by graphics" + (ded > 0 ? " (" + Math.Round(ded / 1048576) + " MB on the card)" : ""));
            int hws = -1;
            try { using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers")) if (k != null && k.GetValue("HwSchMode") != null) hws = Convert.ToInt32(k.GetValue("HwSchMode")); } catch { }
            row("GPU scheduling", hws == 2 ? "Hardware-accelerated (on)" : hws == 1 ? "Off" : "Windows default");
            if (sha > 1.5 * 1073741824) f.Add(new MemFinding("Attention", "Graphics is borrowing " + (sha / 1073741824).ToString("F1", App.Inv) + " GB of main memory", "Many browser tabs with video, games or photo/video editing use graphics memory. Closing them frees main memory too."));

            // problems recorded by Windows
            int resets = CountEvents("System", "*[System[Provider[@Name='Display'] and (EventID=4101) and " + thirty + "]]");
            if (resets > 0) f.Add(new MemFinding(resets >= 5 ? "Problem" : "Attention", "The display driver stopped responding " + resets + " time(s) in the last 30 days", "Windows restarted it each time (the screen may have gone black or flickered). Update the graphics driver; if it continues, run the \"DirectX test\" and contact the computer maker."));
            int lke = 0;
            try
            {
                var q = new System.Diagnostics.Eventing.Reader.EventLogQuery("Application", System.Diagnostics.Eventing.Reader.PathType.LogName, "*[System[Provider[@Name='Windows Error Reporting'] and " + thirty + "]]");
                using (var r = new System.Diagnostics.Eventing.Reader.EventLogReader(q))
                {
                    System.Diagnostics.Eventing.Reader.EventRecord e;
                    while ((e = r.ReadEvent()) != null)
                    {
                        string t = ""; try { t = e.FormatDescription() ?? ""; } catch { }
                        if (t.Contains("LiveKernelEvent") && Regex.IsMatch(t, @"P1:\s*(141|117|193|1b0|1a1)\b")) lke++;
                    }
                }
            }
            catch { }
            if (lke > 0) f.Add(new MemFinding(lke >= 20 ? "Attention" : "Tip", "Windows recorded " + lke + " graphics error snapshot(s) in the last 30 days (about " + Math.Max(1, lke / 30) + " a day)", "These are reports the graphics system makes when something goes wrong behind the scenes, often while the screen sleeps or wakes. A newer graphics driver usually fixes them."));
            int forced = CountEvents("System", "*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and (EventID=41) and " + thirty + "]]");
            if (forced >= 2) f.Add(new MemFinding("Attention", "Switched off by force " + forced + " times in 30 days (black screen or freeze)", "First try \"Reset display\" (or Windows + Ctrl + Shift + B) when the screen is black. Turning off Fast Startup also helps: Report & Tips > Power button settings."));
            if (!f.Any(x => x.Level == "Problem" || x.Level == "Attention")) f.Add(new MemFinding("Good", "No graphics problems found", "The graphics card and its driver look healthy."));
            f.Add(new MemFinding("Tip", "Caring for your graphics", "Keep the graphics driver up to date (every few months). Keep the air vents clear and use the laptop on a hard surface so it does not overheat - heat makes graphics slow down or crash. Use the computer maker's driver rather than a generic one. Close video-heavy browser tabs you are not watching."));
            rep.Status = f.Any(x => x.Level == "Problem") ? "Problem" : f.Any(x => x.Level == "Attention") ? "Attention" : "Good";
            return rep;
        }
    }

    // ================================================================ BIOS / firmware
    // BIOS details and age, Secure Boot, TPM, firmware security updates that failed, and safe-update advice.
    static class Bios
    {
        static int CountEvents(string xpath)
        {
            int n = 0;
            try { using (var r = new System.Diagnostics.Eventing.Reader.EventLogReader(new System.Diagnostics.Eventing.Reader.EventLogQuery("System", System.Diagnostics.Eventing.Reader.PathType.LogName, xpath))) while (r.ReadEvent() != null) n++; }
            catch { }
            return n;
        }
        static System.Management.ManagementBaseObject One(string q)
        {
            try { using (var s = new System.Management.ManagementObjectSearcher(q)) foreach (System.Management.ManagementBaseObject o in s.Get()) return o; } catch { }
            return null;
        }

        public static GfxReport Check()
        {
            GfxReport rep = new GfxReport();
            Action<string, string> row = (k, v) => { if (!string.IsNullOrWhiteSpace(v)) rep.Rows.Add(new[] { k, v.Trim() }); };
            List<MemFinding> f = rep.Findings;
            const string thirty = "TimeCreated[timediff(@SystemTime) <= 2592000000]";
            var b = One("SELECT Manufacturer, SMBIOSBIOSVersion, ReleaseDate, EmbeddedControllerMajorVersion, EmbeddedControllerMinorVersion FROM Win32_BIOS");
            var cs = One("SELECT Manufacturer, Model FROM Win32_ComputerSystem");
            var bb = One("SELECT Manufacturer, Product FROM Win32_BaseBoard");
            string maker = cs == null ? "" : Convert.ToString(cs["Manufacturer"]), model = cs == null ? "" : Convert.ToString(cs["Model"]);
            row("Computer", model.StartsWith(maker, StringComparison.OrdinalIgnoreCase) ? model : maker + " " + model);
            int ageM = -1;
            if (b != null)
            {
                row("BIOS version", Convert.ToString(b["SMBIOSBIOSVersion"]));
                if (b["ReleaseDate"] != null)
                {
                    DateTime d = System.Management.ManagementDateTimeConverter.ToDateTime(Convert.ToString(b["ReleaseDate"]));
                    ageM = (int)((DateTime.Now - d).TotalDays / 30);
                    row("BIOS date", d.ToString("d MMM yyyy", App.Inv) + " (" + ageM + " months old)");
                }
                row("BIOS maker", Convert.ToString(b["Manufacturer"]));
                if (b["EmbeddedControllerMajorVersion"] != null && Convert.ToInt32(b["EmbeddedControllerMajorVersion"]) != 255)
                    row("Embedded controller", b["EmbeddedControllerMajorVersion"] + "." + b["EmbeddedControllerMinorVersion"] + " (handles keyboard, battery and fans)");
            }
            if (bb != null) row("Motherboard", bb["Manufacturer"] + " " + bb["Product"]);
            string fw = Environment.GetEnvironmentVariable("firmware_type") ?? "";
            row("Start-up mode", fw == "UEFI" ? "UEFI (modern)" : fw != "" ? fw + " (older Legacy BIOS mode)" : "unknown");
            int sb = -1;
            try { using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State")) if (k != null && k.GetValue("UEFISecureBootEnabled") != null) sb = Convert.ToInt32(k.GetValue("UEFISecureBootEnabled")); } catch { }
            row("Secure Boot", sb == 1 ? "On - only trusted software can start the computer" : sb == 0 ? "Off" : "Not supported");
            var tpm = One("SELECT Name, Status FROM Win32_PnPEntity WHERE PNPClass = 'SecurityDevices' AND Name LIKE '%Trusted Platform%'");
            string tpmStatus = tpm == null ? null : Convert.ToString(tpm["Status"]);
            row("Security chip (TPM)", tpm == null ? "Not found" : tpm["Name"] + " - " + (tpmStatus == "OK" ? "working" : tpmStatus));

            if (ageM >= 12) f.Add(new MemFinding("Attention", "The BIOS is " + ageM + " months old", "Computer makers release BIOS updates that fix sleep/wake, battery, black-screen and security problems. Press \"Check for BIOS update\"."));
            else if (ageM >= 6) f.Add(new MemFinding("Tip", "The BIOS is " + ageM + " months old", "Worth checking for an update now and then: press \"Check for BIOS update\"."));
            else if (ageM >= 0) f.Add(new MemFinding("Good", "The BIOS is recent (" + ageM + " months old)", "No update is needed for age alone."));
            int sbFail = CountEvents("*[System[Provider[@Name='Microsoft-Windows-TPM-WMI'] and (EventID=1795 or EventID=1796 or EventID=1797 or EventID=1798 or EventID=1799 or EventID=1801 or EventID=1802 or EventID=1803 or EventID=1032 or EventID=1033) and " + thirty + "]]");
            if (sbFail > 0) f.Add(new MemFinding("Attention", "Windows could not install a Secure Boot security update (" + sbFail + " tries in the last 30 days)", "The computer's firmware refused the update. Microsoft is replacing the Secure Boot certificates that protect start-up, and computers need a BIOS update from their maker to accept them. Press \"Check for BIOS update\" and install any BIOS (firmware) update offered."));
            if (sb == 0) f.Add(new MemFinding("Attention", "Secure Boot is off", "Secure Boot protects the computer from harmful software that loads before Windows. It can be switched on in the BIOS settings (\"Open BIOS settings\"); ask for help if you are not sure."));
            if (fw != "" && fw != "UEFI") f.Add(new MemFinding("Tip", "The computer starts in older Legacy BIOS mode", "Modern Windows works best in UEFI mode. Changing it needs care - ask a technician."));
            if (tpm == null) f.Add(new MemFinding("Attention", "No security chip (TPM) found", "Windows 11 needs a TPM. It may be switched off in the BIOS settings."));
            else if (tpmStatus != "OK") f.Add(new MemFinding("Attention", "The security chip (TPM) reports: " + tpmStatus, "Open \"Device security\" in Windows Security for details."));
            int forced = CountEvents("*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and (EventID=41) and " + thirty + "]]");
            if (forced >= 2) f.Add(new MemFinding("Tip", "Black screen or freezes on start / wake", "The computer was switched off by force " + forced + " times in 30 days. Besides the graphics driver, BIOS updates often fix sleep and wake problems on laptops."));
            if (!f.Any(x => x.Level == "Problem" || x.Level == "Attention")) f.Add(new MemFinding("Good", "No BIOS problems found", "Secure Boot and the security chip are working."));
            f.Add(new MemFinding("Tip", "Updating the BIOS safely", "Only use the computer maker's app or website for your exact model. Plug in the charger first, close your programs, and do NOT switch off or close the lid while it updates - the screen may go black and the computer may restart several times. It takes about 5-15 minutes."));
            rep.Status = f.Any(x => x.Level == "Problem") ? "Problem" : f.Any(x => x.Level == "Attention") ? "Attention" : "Good";
            return rep;
        }
    }

    // ================================================================ Audio / Battery / System checks
    static class Checks
    {
        static List<System.Management.ManagementBaseObject> Wmi(string q, string scope = null)
        {
            var l = new List<System.Management.ManagementBaseObject>();
            try { using (var s = scope == null ? new System.Management.ManagementObjectSearcher(q) : new System.Management.ManagementObjectSearcher(scope, q)) foreach (System.Management.ManagementBaseObject o in s.Get()) l.Add(o); } catch { }
            return l;
        }
        static string S(System.Management.ManagementBaseObject o, string p) { try { return o == null || o[p] == null ? "" : Convert.ToString(o[p], App.Inv).Trim(); } catch { return ""; } }
        static List<System.Diagnostics.Eventing.Reader.EventRecord> Ev(string log, string xpath, int max = 2000)
        {
            var l = new List<System.Diagnostics.Eventing.Reader.EventRecord>();
            try { using (var r = new System.Diagnostics.Eventing.Reader.EventLogReader(new System.Diagnostics.Eventing.Reader.EventLogQuery(log, System.Diagnostics.Eventing.Reader.PathType.LogName, xpath))) { System.Diagnostics.Eventing.Reader.EventRecord e; while (l.Count < max && (e = r.ReadEvent()) != null) l.Add(e); } } catch { }
            return l;
        }
        static string Days(int d) { return "TimeCreated[timediff(@SystemTime) <= " + ((long)d * 86400000L) + "]"; }
        static void Row(GfxReport r, string k, string v) { if (!string.IsNullOrWhiteSpace(v)) r.Rows.Add(new[] { k, v.Trim() }); }
        static void Find(GfxReport r, string l, string t, string d) { r.Findings.Add(new MemFinding(l, t, d)); }
        static GfxReport Complete(GfxReport r, string goodTitle, string goodText)
        {
            if (!r.Findings.Any(x => x.Level == "Problem" || x.Level == "Attention" || x.Level == "Good")) Find(r, "Good", goodTitle, goodText);
            r.Status = r.Findings.Any(x => x.Level == "Problem") ? "Problem" : r.Findings.Any(x => x.Level == "Attention") ? "Attention" : "Good";
            return r;
        }
        static string RegValue(RegistryKey root, string path, string name) { try { using (RegistryKey k = root.OpenSubKey(path)) return k == null ? null : Convert.ToString(k.GetValue(name)); } catch { return null; } }

        // ---------- Wi-Fi & printer
        public static bool Tcp(string host, int port, int ms)
        {
            try { using (var c = new System.Net.Sockets.TcpClient()) { var t = c.ConnectAsync(host, port); return t.Wait(ms) && c.Connected; } } catch { return false; }
        }
        static bool PingOk(string host) { try { using (var p = new Ping()) return p.Send(host, 1200).Status == IPStatus.Success; } catch { return false; } }
        public static bool IsRealPrinter(string port, string driver)
        {
            return !Regex.IsMatch(port ?? "", "^(PORTPROMPT|nul|FILE|SHRFAX|XPS|ORPORT|Microsoft)", RegexOptions.IgnoreCase) && !Regex.IsMatch(driver ?? "", "OneNote|PDF|XPS|Fax", RegexOptions.IgnoreCase);
        }
        public static GfxReport NetFix()
        {
            GfxReport r = new GfxReport();
            NetworkInterface nic = null; UnicastIPAddressInformation ip = null; GatewayIPAddressInformation gw = null;
            foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var props = n.GetIPProperties();
                var g = props.GatewayAddresses.FirstOrDefault(x => x.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !x.Address.Equals(IPAddress.Any));
                if (g == null) continue;
                nic = n; gw = g; ip = props.UnicastAddresses.FirstOrDefault(x => x.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork); break;
            }
            if (nic == null)
            {
                Row(r, "Connection", "Not connected");
                Find(r, "Problem", "Not connected to any network", "Click the Wi-Fi icon near the clock and choose your network. If it is not listed, make sure Airplane mode is off and the router is on, then press \"Fix Wi-Fi connection\".");
            }
            else
            {
                string ipText = ip == null ? "" : ip.Address.ToString(), gwText = gw.Address.ToString();
                var prof = Wmi("SELECT Name, NetworkCategory, InterfaceAlias FROM MSFT_NetConnectionProfile", @"root\StandardCimv2").FirstOrDefault(x => S(x, "InterfaceAlias") == nic.Name) ?? Wmi("SELECT Name, NetworkCategory, InterfaceAlias FROM MSFT_NetConnectionProfile", @"root\StandardCimv2").FirstOrDefault();
                Row(r, "Connected to", (prof == null ? nic.Name : S(prof, "Name")) + " (" + nic.Name + ")");
                Row(r, "This computer", ipText);
                bool gwOk = PingOk(gwText);
                Row(r, "Router", gwText + " - " + (gwOk ? "answering" : "NOT answering"));
                bool dnsOk = false; try { dnsOk = Dns.GetHostAddresses("www.microsoft.com").Length > 0; } catch { }
                bool netOk = Tcp("www.microsoft.com", 443, 2500) || Tcp("1.1.1.1", 443, 2500);
                Row(r, "Internet", netOk ? "working" : dnsOk ? "names work but sites do not answer" : "NOT working");
                if (ipText.StartsWith("169.254.")) Find(r, "Problem", "No address from the router", "The computer did not get an address from the router. Press \"Fix Wi-Fi connection\"; if that does not help, switch the router off for 30 seconds and on again.");
                else if (!gwOk && !netOk) Find(r, "Problem", "The router is not answering", "Move closer to the router or restart it (off 30 seconds, then on). Then press \"Fix Wi-Fi connection\".");
                else if (!netOk) Find(r, "Attention", "Connected, but no internet", "Your Wi-Fi works but the internet does not. Restart the router; if it still fails, your internet provider may have an outage. \"Fix Wi-Fi connection\" clears old address records too.");
                if (prof != null && S(prof, "NetworkCategory") == "0") Find(r, "Attention", "Home network is set to Public", "On a Public network Windows hides printers and other devices. If this is your home or office Wi-Fi: Wi-Fi settings > your network > Network profile type > Private.");
            }
            bool spOk = false; try { using (var sc = new System.ServiceProcess.ServiceController("Spooler")) spOk = sc.Status == System.ServiceProcess.ServiceControllerStatus.Running; } catch { }
            Row(r, "Printing service", spOk ? "Running" : "NOT running");
            if (!spOk) Find(r, "Problem", "The printing service is stopped", "Press \"Fix printing (restart)\".");
            var ports = Wmi("SELECT Name, HostAddress FROM Win32_TCPIPPrinterPort").ToDictionary(x => S(x, "Name"), x => S(x, "HostAddress"), StringComparer.OrdinalIgnoreCase);
            var jobs = Wmi("SELECT Name FROM Win32_PrintJob").Select(x => S(x, "Name")).ToList();
            var printers = Wmi("SELECT Name, PortName, DriverName, WorkOffline, ExtendedPrinterStatus, DetectedErrorState FROM Win32_Printer").Where(x => IsRealPrinter(S(x, "PortName"), S(x, "DriverName"))).ToList();
            if (printers.Count == 0) { Row(r, "Printers", "None installed"); Find(r, "Tip", "No printer installed", "Press \"Printers\" > Add device, with the printer switched on and on the same Wi-Fi."); }
            foreach (var p in printers)
            {
                string name = S(p, "Name"), port = S(p, "PortName");
                int waiting = jobs.Count(j => j.StartsWith(name + ",", StringComparison.OrdinalIgnoreCase));
                bool wsd = port.StartsWith("WSD", StringComparison.OrdinalIgnoreCase), usb = port.StartsWith("USB", StringComparison.OrdinalIgnoreCase);
                string host = null; if (ports.ContainsKey(port)) host = ports[port]; else if (port.StartsWith("IP_")) host = port.Substring(3);
                bool? reach = null; if (!string.IsNullOrEmpty(host)) reach = Tcp(host, 9100, 800) || Tcp(host, 631, 800) || Tcp(host, 80, 800);
                bool offline = S(p, "WorkOffline") == "True" || reach == false || S(p, "ExtendedPrinterStatus") == "7" || S(p, "DetectedErrorState") == "9";
                string how = usb ? "USB cable" : wsd ? "Wi-Fi (automatic \"WSD\" link)" : !string.IsNullOrEmpty(host) ? "Wi-Fi at " + host : port;
                Row(r, name, how + " - " + (offline ? "OFFLINE" : "ready") + (waiting > 0 ? " - " + waiting + " waiting to print" : ""));
                if (offline && !usb)
                    Find(r, "Problem", name + " cannot be reached", "The computer cannot find the printer on your Wi-Fi. Check on the printer:\n 1. It is switched on and not showing an error.\n 2. It is on the SAME Wi-Fi as this computer (printer menu > Network > WLAN > Status). Most printers only use 2.4 GHz Wi-Fi; mesh routers (eero, Google, Deco) sometimes push them off. If it is not connected, run the printer's Wi-Fi 'Setup Wizard' and choose your network.\n 3. Then press 'Find my printer' - PC Care finds it and fixes the connection so it keeps working every day.");
                else if (wsd)
                    Find(r, "Attention", name + " uses an unreliable automatic link", "Printers added automatically (\"WSD\") often show Offline the next day. Press \"Find my printer\": PC Care links it by its network address instead, which is much more reliable.");
                if (offline && waiting > 0) Find(r, "Tip", waiting + " document(s) waiting", "They print by themselves once the printer is reachable again.");
            }
            Find(r, "Tip", "Keep the printer reachable every day", "In your router app (for example eero: Devices > the printer > Advanced > Reserve IP address) give the printer a fixed address. Then it never changes and Windows always finds it.");
            return Complete(r, "Wi-Fi and printing are working", "The internet answers and your printers can be reached.");
        }
        // returns "ip|hostname" for every device on this network that accepts print jobs (port 9100)
        public static List<string> ScanPrinters()
        {
            var found = new List<string>();
            string pre = null;
            foreach (NetworkInterface n in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (n.OperationalStatus != OperationalStatus.Up) continue;
                var props = n.GetIPProperties();
                if (!props.GatewayAddresses.Any(x => x.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)) continue;
                var a = props.UnicastAddresses.FirstOrDefault(x => x.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
                if (a != null) { var b = a.Address.GetAddressBytes(); pre = b[0] + "." + b[1] + "." + b[2] + "."; break; }
            }
            if (pre == null) return found;
            var pings = new List<Tuple<string, System.Threading.Tasks.Task<PingReply>>>();
            for (int i = 1; i < 255; i++) { string a = pre + i; pings.Add(Tuple.Create(a, new Ping().SendPingAsync(a, 1500))); }
            try { System.Threading.Tasks.Task.WaitAll(pings.Select(x => (System.Threading.Tasks.Task)x.Item2).ToArray(), 8000); } catch { }
            var cands = pings.Where(x => x.Item2.Status == System.Threading.Tasks.TaskStatus.RanToCompletion && x.Item2.Result.Status == IPStatus.Success).Select(x => x.Item1).ToList();
            // sleeping printers answer slowly: also try addresses Windows already knows about
            foreach (var o in Wmi("SELECT HostAddress FROM Win32_TCPIPPrinterPort")) { try { foreach (var a in Dns.GetHostAddresses(S(o, "HostAddress"))) if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) cands.Add(a.ToString()); } catch { } }
            foreach (var o in Wmi("SELECT IPAddress, State FROM MSFT_NetNeighbor WHERE AddressFamily=2", @"root\StandardCimv2")) { string st = S(o, "State"); if (st != "0" && st != "6") cands.Add(S(o, "IPAddress")); }
            foreach (string a in cands.Where(x => x.StartsWith(pre)).Distinct())
            {
                if (!Tcp(a, 9100, 1500)) continue;
                string hn = ""; try { hn = Dns.GetHostEntry(a).HostName; } catch { }
                found.Add(a + "|" + hn);
            }
            return found;
        }

        public static GfxReport Audio()
        {
            GfxReport r = new GfxReport();
            var devs = Wmi("SELECT Name, Status FROM Win32_SoundDevice");
            foreach (var d in devs) Row(r, "Sound hardware", S(d, "Name") + " - " + (S(d, "Status") == "OK" ? "working" : S(d, "Status")));
            var ends = Wmi("SELECT Name, Status FROM Win32_PnPEntity WHERE PNPClass = 'AudioEndpoint'");
            var spk = ends.Where(e => Regex.IsMatch(S(e, "Name"), "Speaker|Headphone|Headset|Output|Realtek|HDMI|Display") && !S(e, "Name").Contains("Microphone")).ToList();
            var mic = ends.Where(e => Regex.IsMatch(S(e, "Name"), "Microphone|Mic|Headset")).ToList();
            foreach (var e in spk) Row(r, "Speakers / output", S(e, "Name") + " - " + (S(e, "Status") == "OK" ? "ready" : S(e, "Status")));
            foreach (var e in mic) Row(r, "Microphone", S(e, "Name") + " - " + (S(e, "Status") == "OK" ? "ready" : S(e, "Status")));
            bool svcOk = true;
            foreach (string n in new[] { "Audiosrv", "AudioEndpointBuilder" }) { try { using (var sc = new System.ServiceProcess.ServiceController(n)) if (sc.Status != System.ServiceProcess.ServiceControllerStatus.Running) svcOk = false; } catch { } }
            Row(r, "Audio service", svcOk ? "Running" : "NOT running");
            string cs = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone";
            bool micBlocked = RegValue(Registry.CurrentUser, cs, "Value") == "Deny" || RegValue(Registry.LocalMachine, cs.Replace("Software", "SOFTWARE"), "Value") == "Deny";
            Row(r, "Microphone access", micBlocked ? "Blocked in Windows privacy settings" : "Allowed for apps");
            foreach (var d in devs.Where(d => S(d, "Status") != "OK")) Find(r, "Problem", S(d, "Name") + " is not working (" + S(d, "Status") + ")", "Press \"Fix sound\". If it is still not working, update the sound driver with your computer maker's app or Device Manager.");
            if (!svcOk) Find(r, "Problem", "The Windows audio service is not running", "There will be no sound. Press \"Fix sound (restart audio)\".");
            if (spk.Count == 0) Find(r, "Attention", "No speaker or headphone output found", "Check that speakers or headphones are connected and switched on, then press \"Sound settings\".");
            if (micBlocked) Find(r, "Attention", "Apps are not allowed to use the microphone", "Video calls and voice apps will not hear you. Press \"Microphone settings\" and switch microphone access on.");
            Complete(r, "No sound problems found", "Speakers, microphone and the audio service are working. Press \"Play test sound\" to check by ear.");
            Find(r, "Tip", "If there is no sound", "Check the volume and the speaker chosen (click the speaker icon near the clock), unplug and re-plug headphones or Bluetooth, then press \"Fix sound\". Keep the speaker grilles free of dust.");
            return r;
        }

        public static GfxReport Battery()
        {
            GfxReport r = new GfxReport();
            var bat = Wmi("SELECT Name, EstimatedChargeRemaining, EstimatedRunTime FROM Win32_Battery").FirstOrDefault();
            if (bat == null) { Row(r, "Battery", "None (desktop computer or battery not detected)"); return Complete(r, "No battery to check", "This computer runs on mains power."); }
            var design = Wmi("SELECT DesignedCapacity FROM BatteryStaticData", @"root\wmi").FirstOrDefault();
            var full = Wmi("SELECT FullChargedCapacity FROM BatteryFullChargedCapacity", @"root\wmi").FirstOrDefault();
            var cyc = Wmi("SELECT CycleCount FROM BatteryCycleCount", @"root\wmi").FirstOrDefault();
            var st = Wmi("SELECT PowerOnline, Charging FROM BatteryStatus", @"root\wmi").FirstOrDefault();
            bool online = S(st, "PowerOnline") == "True", charging = S(st, "Charging") == "True";
            int charge = 0; int.TryParse(S(bat, "EstimatedChargeRemaining"), out charge);
            Row(r, "Battery", S(bat, "Name"));
            Row(r, "Charge now", charge + "% (" + (charging ? "charging" : online ? "plugged in" : "on battery") + ")");
            int run; if (!online && int.TryParse(S(bat, "EstimatedRunTime"), out run) && run < 10000) Row(r, "Time left", "about " + (run / 60) + " h " + (run % 60) + " min");
            double fc = 0, dc = 0; double.TryParse(S(full, "FullChargedCapacity"), NumberStyles.Float, App.Inv, out fc); double.TryParse(S(design, "DesignedCapacity"), NumberStyles.Float, App.Inv, out dc);
            if (fc > 0) Row(r, "Holds when full", (fc / 1000).ToString("F1", App.Inv) + " Wh");
            if (dc > 0) Row(r, "Holds when new", (dc / 1000).ToString("F1", App.Inv) + " Wh");
            int health = -1; if (fc > 0 && dc > 0) { health = Math.Min(100, (int)(100 * fc / dc)); Row(r, "Battery health", health + "%"); }
            int cycles = 0; int.TryParse(S(cyc, "CycleCount"), out cycles); if (cycles > 0) Row(r, "Charge cycles", cycles.ToString());
            if (health >= 0)
            {
                if (health < 60) Find(r, "Problem", "The battery has worn down to " + health + "% of its original size", "It will run out much sooner than when new. A replacement battery from the computer maker will fix this.");
                else if (health < 80) Find(r, "Attention", "The battery holds " + health + "% of its original charge", "Normal wear for an older battery. Follow the care tips below to slow it down.");
                else Find(r, "Good", "The battery is healthy (" + health + "% of its original size)", "No action needed.");
            }
            if (cycles >= 500) Find(r, "Tip", "The battery has been through " + cycles + " charge cycles", "Most laptop batteries are designed for 300-1000 cycles.");
            if (!online && charge <= 15) Find(r, "Attention", "The battery is low (" + charge + "%)", "Plug in the charger soon to avoid losing work.");
            Complete(r, "No battery problems found", "The battery is charging and holding charge normally.");
            Find(r, "Tip", "Caring for your battery", "Batteries last longest between about 20% and 80%. If the laptop is plugged in most of the time, turn on battery care in your computer maker's app (on HP: myHP, or \"Adaptive Battery Optimizer\" in the BIOS) so it does not sit at 100%. Avoid heat. \"Battery report\" shows its full history.");
            return r;
        }

        // Security & AI safety: protection that is switched on, remote-control apps scammers use,
        // who used the camera/microphone, suspicious start-up items, and how to spot AI-powered scams.
        static readonly string[] RemoteTools = { "AnyDesk", "TeamViewer", "UltraViewer", "RustDesk", "Supremo", "ScreenConnect", "ConnectWise Control", "LogMeIn", "GoTo Resolve", "GoToAssist", "Splashtop", "RemotePC", "Zoho Assist", "AeroAdmin", "Ammyy", "DWAgent", "Remote Utilities", "SimpleHelp", "HopToDesk", "Iperius Remote" };
        public static GfxReport Security()
        {
            GfxReport r = new GfxReport();
            var av = Wmi("SELECT displayName, productState FROM AntiVirusProduct", @"root\SecurityCenter2");
            Func<System.Management.ManagementBaseObject, int> state = o => { int s; return int.TryParse(S(o, "productState"), out s) ? s : 0; };
            var avOn = av.Where(a => (state(a) & 0x1000) != 0).ToList();
            var avOld = avOn.Where(a => (state(a) & 0x10) != 0).ToList();
            Row(r, "Antivirus", avOn.Count > 0 ? string.Join(", ", avOn.Select(a => S(a, "displayName"))) + (avOld.Count > 0 ? " - NOT up to date" : " - on and up to date") : "None active");
            var fw3 = Wmi("SELECT displayName, productState FROM FirewallProduct", @"root\SecurityCenter2").Where(a => (state(a) & 0x1000) != 0).ToList();
            bool fwWin = false;
            foreach (string p in new[] { "DomainProfile", "StandardProfile", "PublicProfile" })
                if (RegValue(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\" + p, "EnableFirewall") == "1") fwWin = true;
            Row(r, "Firewall", fw3.Count > 0 ? string.Join(", ", fw3.Select(a => S(a, "displayName"))) + " - on" : fwWin ? "Windows Firewall - on" : "OFF");
            int enc = -1;
            try
            {
                Type t = Type.GetTypeFromProgID("Shell.Application"); dynamic sh = Activator.CreateInstance(t);
                object v = sh.NameSpace(Path.GetPathRoot(Environment.SystemDirectory)).Self.ExtendedProperty("System.Volume.BitLockerProtection");
                if (v != null) enc = Convert.ToInt32(v);
                Marshal.FinalReleaseComObject(sh);
            }
            catch { }
            Row(r, "Disk encryption", enc == 1 || enc == 6 ? "On - your files are safe if the laptop is lost or stolen" : enc == 2 ? "Off" : enc == 3 ? "Turning on..." : "Not available on this computer");
            string hvci = RegValue(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled");
            Row(r, "Memory integrity", hvci == "1" ? "On - blocks attacks on Windows itself" : "Off");
            string sac = RegValue(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\CI\Policy", "VerifiedAndReputablePolicyState");
            Row(r, "Smart App Control", sac == "1" ? "On - blocks untrusted programs" : sac == "2" ? "Learning (evaluation mode)" : sac == "0" ? "Off" : "Not available");
            string uac = RegValue(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA");
            Row(r, "Permission prompts (UAC)", uac == "0" ? "OFF" : "On - Windows asks before changes");
            string rdp = RegValue(Registry.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Terminal Server", "fDenyTSConnections");
            Row(r, "Remote Desktop", rdp == "0" ? "ON - others can connect to this PC" : "Off");
            HashSet<string> found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var hive in new[] { new { H = RegistryHive.LocalMachine, K = @"Software\Microsoft\Windows\CurrentVersion\Uninstall" }, new { H = RegistryHive.LocalMachine, K = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" }, new { H = RegistryHive.CurrentUser, K = @"Software\Microsoft\Windows\CurrentVersion\Uninstall" } })
            {
                try
                {
                    using (RegistryKey root = RegistryKey.OpenBaseKey(hive.H, RegistryView.Registry64).OpenSubKey(hive.K))
                        if (root != null) foreach (string id in root.GetSubKeyNames()) using (RegistryKey k = root.OpenSubKey(id)) { string n = k == null ? null : k.GetValue("DisplayName") as string; if (n != null && RemoteTools.Any(t => n.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0)) found.Add(n); }
                }
                catch { }
            }
            foreach (Process p in Process.GetProcesses()) { try { string n = p.ProcessName; if (RemoteTools.Any(t => n.IndexOf(t.Replace(" ", ""), StringComparison.OrdinalIgnoreCase) >= 0)) found.Add(n + " (running now)"); } catch { } }
            Row(r, "Remote-control apps", found.Count > 0 ? string.Join(", ", found) : "None found");
            foreach (string[] cap in new[] { new[] { "microphone", "Microphone used by" }, new[] { "webcam", "Camera used by" } })
            {
                List<Tuple<string, DateTime>> uses = new List<Tuple<string, DateTime>>();
                Action<RegistryKey> walk = null;
                walk = k =>
                {
                    foreach (string sub in k.GetSubKeyNames())
                        using (RegistryKey s = k.OpenSubKey(sub))
                        {
                            if (s == null) continue;
                            object v = s.GetValue("LastUsedTimeStart");
                            if (v != null && Convert.ToInt64(v) > 0) { string app = Regex.Replace(Regex.Replace(sub.Replace('#', '\\').Split('\\').Last(), "_[a-z0-9]{13}$", ""), @"\.exe$", "", RegexOptions.IgnoreCase); uses.Add(Tuple.Create(app, DateTime.FromFileTime(Convert.ToInt64(v)))); }
                            walk(s);
                        }
                };
                try { using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\" + cap[0])) if (k != null) walk(k); } catch { }
                Row(r, cap[1], uses.Count > 0 ? string.Join(", ", uses.OrderByDescending(u => u.Item2).Take(4).Select(u => u.Item1 + " (" + u.Item2.ToString("d MMM", App.Inv) + ")")) : "No apps recorded");
            }
            var sus = Wmi("SELECT Name, Command FROM Win32_StartupCommand").Where(s => Regex.IsMatch(S(s, "Command"), @"\\Temp\\|\\Users\\Public\\", RegexOptions.IgnoreCase)).Select(s => S(s, "Name")).ToList();
            Row(r, "Unusual start-up items", sus.Count > 0 ? string.Join(", ", sus) : "None found");

            if (avOn.Count == 0) Find(r, "Problem", "No antivirus is protecting this computer", "Open \"Windows Security\" and switch on Virus & threat protection right away.");
            else if (avOld.Count > 0) Find(r, "Attention", "The antivirus is not up to date", "Open " + S(avOld[0], "displayName") + " and run its update, so it knows the newest threats.");
            if (fw3.Count == 0 && !fwWin) Find(r, "Problem", "The firewall is off", "Press \"Firewall\" and switch it on for all networks.");
            if (enc == 2) Find(r, "Attention", "Disk encryption is off", "If the laptop is lost or stolen, someone could read your files. Turn on Settings > Privacy & security > Device encryption (sign in with a Microsoft account first).");
            if (hvci != "1") Find(r, "Attention", "Memory integrity is off", "It blocks attacks that try to take over Windows. Press \"Windows Security\" > Device security > Core isolation and switch Memory integrity on.");
            if (uac == "0") Find(r, "Problem", "Windows permission prompts (UAC) are switched off", "Programs can change your computer without asking. Search Start for \"Change User Account Control settings\" and move the slider back to the default.");
            if (rdp == "0") Find(r, "Attention", "Remote Desktop is on", "Unless you use it on purpose, switch it off: Settings > System > Remote Desktop.");
            if (found.Count > 0) Find(r, "Attention", "Remote-control app found: " + string.Join(", ", found.Take(3)), "Scammers - often posing as Microsoft, your bank or a \"refund\" desk, now with AI-cloned voices - ask people to install these so they can take over the computer. If you did not install it on purpose for someone you trust, uninstall it (Uninstall tab) and call your bank on the number on your card.");
            if (sus.Count > 0) Find(r, "Attention", "Programs start from unusual folders: " + string.Join(", ", sus), "Real software rarely starts from Temp or Public folders. Check them on the Startup apps tab; if you do not recognise them, switch them off and run a full antivirus scan.");
            Complete(r, "Your protection is switched on", "Antivirus, firewall and Windows security features are working.");
            Find(r, "Tip", "AI voice and video scams", "Criminals can copy a family member's voice or face from a few seconds of video. If a call asks for money urgently, hang up and call the person back on the number you already have. Agree a family \"code word\" for emergencies.");
            Find(r, "Tip", "Fake tech support", "Microsoft, HP and antivirus companies never call you or show pop-ups with a phone number. Never let a caller install AnyDesk, TeamViewer or similar, and never give them a code from your phone. Close the browser (Ctrl+Shift+Esc > End task) if a scary pop-up will not go away.");
            Find(r, "Tip", "AI-written phishing", "Scam emails and texts are now well written and personal. Be wary of urgency, payment or password requests, and of links. Hover over a link to see the real address, or press \"Check a website\".");
            Find(r, "Tip", "Using AI chat safely", "Do not paste passwords, bank details or private client or counselling information into AI chatbots. Check important AI answers with a trusted source.");
            Find(r, "Tip", "Protect your accounts", "Turn on 2-step verification (or passkeys) for email, bank and social media, use a password manager, and press \"Was my email leaked?\" now and then.");
            return r;
        }

        public static GfxReport SystemCheck(Live live)
        {
            GfxReport r = new GfxReport();
            var os = Wmi("SELECT Caption, LastBootUpTime FROM Win32_OperatingSystem").FirstOrDefault();
            string disp = RegValue(RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64), @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DisplayVersion");
            Row(r, "Windows", Regex.Replace(S(os, "Caption"), "^Microsoft ", "") + ", version " + disp);
            TimeSpan up = TimeSpan.Zero;
            if (S(os, "LastBootUpTime") != "") { DateTime boot = System.Management.ManagementDateTimeConverter.ToDateTime(S(os, "LastBootUpTime")); up = DateTime.Now - boot; Row(r, "Running since", boot.ToString("ddd d MMM, HH:mm", App.Inv) + " (" + (up.TotalDays >= 1 ? up.TotalDays.ToString("F1", App.Inv) + " days" : (int)up.TotalHours + ((int)up.TotalHours == 1 ? " hour" : " hours")) + ")"); }
            DateTime lastUpd = DateTime.MinValue; string kb = "";
            foreach (var h in Wmi("SELECT HotFixID, InstalledOn FROM Win32_QuickFixEngineering"))
            { DateTime d; if (DateTime.TryParse(S(h, "InstalledOn"), CultureInfo.GetCultureInfo("en-US"), DateTimeStyles.None, out d) && d > lastUpd) { lastUpd = d; kb = S(h, "HotFixID"); } }
            if (lastUpd > DateTime.MinValue) Row(r, "Last Windows update", lastUpd.ToString("d MMM yyyy", App.Inv) + " (" + kb + ")");
            bool pending = false;
            try { using (var b = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)) pending = b.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired") != null || b.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending") != null; } catch { }
            Row(r, "Restart needed", pending ? "Yes - to finish installing updates" : "No");
            var av = Wmi("SELECT displayName, productState FROM AntiVirusProduct", @"root\SecurityCenter2");
            var avOn = av.Where(a => { int ps; return int.TryParse(S(a, "productState"), out ps) && (ps & 0x1000) != 0; }).Select(a => S(a, "displayName")).ToList();
            Row(r, "Antivirus", avOn.Count > 0 ? string.Join(", ", avOn) + " (active)" : "None active");
            bool diskBad = false;
            foreach (var d in Wmi("SELECT FriendlyName, HealthStatus FROM MSFT_PhysicalDisk", @"root\Microsoft\Windows\Storage"))
            { string hs = S(d, "HealthStatus"); Row(r, "Disk health", S(d, "FriendlyName") + ": " + (hs == "0" ? "Healthy" : hs == "1" ? "Warning" : hs == "2" ? "Unhealthy" : "unknown")); if (hs == "1" || hs == "2") diskBad = true; }
            live.UpdateDisk(); Row(r, "Disk space", live.DiskFreeGB + " GB free of " + live.DiskTotalGB + " GB");
            var crash = Ev("Application", "*[System[Provider[@Name='Application Error'] and (EventID=1000) and " + Days(7) + "]]");
            int hang = Ev("Application", "*[System[Provider[@Name='Application Hang'] and " + Days(7) + "]]").Count;
            string top = string.Join(", ", crash.Select(e => { try { return Convert.ToString(e.Properties[0].Value); } catch { return "?"; } }).GroupBy(n => n).OrderByDescending(g => g.Count()).Take(3).Select(g => g.Key + " x" + g.Count()));
            Row(r, "Programs crashed (7 days)", crash.Count > 0 ? crash.Count + ": " + top : "None");
            Row(r, "Programs froze (7 days)", hang > 0 ? hang.ToString() : "None");
            int bsod = Ev("System", "*[System[Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and " + Days(30) + "]]").Count;
            int forced = Ev("System", "*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and (EventID=41) and " + Days(30) + "]]").Count;
            Row(r, "Blue screens (30 days)", bsod > 0 ? bsod.ToString() : "None");
            Row(r, "Unexpected shut-downs (30 days)", forced > 0 ? forced.ToString() : "None");
            if (diskBad) Find(r, "Problem", "A disk reports a health problem", "Back up your files now (OneDrive or an external drive), then press \"Check disk\" and contact the computer maker.");
            if (bsod > 0) Find(r, "Problem", bsod + " blue screen(s) in the last 30 days", "Install Windows and driver updates, then press \"Repair Windows files\". The Memory health tab can test the memory chips.");
            if (forced >= 2) Find(r, "Attention", "Switched off by force " + forced + " times in 30 days", "Usually a black screen or freeze on start/wake - see the Graphics and BIOS tabs.");
            if (crash.Count >= 5) Find(r, "Attention", "Programs crashed " + crash.Count + " times this week", "Update the programs that crash (listed above). If Windows programs crash, press \"Repair Windows files\".");
            if (pending) Find(r, "Attention", "Windows is waiting for a restart", "Updates are only finished after a restart: Start > Power > Restart.");
            if (lastUpd > DateTime.MinValue && lastUpd < DateTime.Now.AddDays(-45)) Find(r, "Attention", "No Windows update installed since " + lastUpd.ToString("d MMM yyyy", App.Inv), "Press \"Windows Update\" and install the updates. They fix security holes and many problems.");
            if (avOn.Count == 0) Find(r, "Problem", "No antivirus is active", "Open Windows Security and switch on virus protection.");
            if (live.DiskTotalGB > 0 && live.DiskFreeGB < live.DiskTotalGB * 0.15) Find(r, "Attention", "Disk almost full (" + live.DiskFreeGB + " GB free)", "Uninstall programs you do not use, then Settings > System > Storage > Cleanup recommendations.");
            if (up.TotalDays >= 7) Find(r, "Tip", "Not restarted for " + (int)up.TotalDays + " days", "Restart every few days to clear memory and finish updates.");
            Complete(r, "Windows is healthy", "No crashes, disk problems or missing updates found.");
            Find(r, "Tip", "Keeping Windows healthy", "Restart every few days, install Windows updates, keep one antivirus, and keep at least 15% of the disk free. If Windows itself misbehaves, \"Repair Windows files\" fixes damaged system files; \"Reliability history\" shows what went wrong and when.");
            return r;
        }
    }

    // ================================================================ memory health
    // Looks for memory that needs attention: hardware errors, crashes, Windows "low memory" warnings,
    // memory full for a long time, programs that keep growing (memory leaks) and page-file settings.
    class MemFinding { public string Level, Title, Detail; public MemFinding(string l, string t, string d) { Level = l; Title = t; Detail = d; } }
    class MemReport { public string Status = "Good", Summary = ""; public List<MemFinding> Findings = new List<MemFinding>(); }
    class MemSample { public DateTime T; public int MB; }

    static class MemoryHealth
    {
        static List<System.Diagnostics.Eventing.Reader.EventRecord> Events(string provider, int days, int max)
        {
            List<System.Diagnostics.Eventing.Reader.EventRecord> list = new List<System.Diagnostics.Eventing.Reader.EventRecord>();
            try
            {
                string time = days > 0 ? " and TimeCreated[timediff(@SystemTime) <= " + ((long)days * 86400000L) + "]" : "";
                var q = new System.Diagnostics.Eventing.Reader.EventLogQuery("System", System.Diagnostics.Eventing.Reader.PathType.LogName, "*[System[Provider[@Name='" + provider + "']" + time + "]]") { ReverseDirection = true };
                using (var r = new System.Diagnostics.Eventing.Reader.EventLogReader(q))
                {
                    System.Diagnostics.Eventing.Reader.EventRecord e;
                    while (list.Count < max && (e = r.ReadEvent()) != null) list.Add(e);
                }
            }
            catch { }
            return list;
        }
        static string Text(System.Diagnostics.Eventing.Reader.EventRecord e) { try { return e.FormatDescription() ?? ""; } catch { return ""; } }

        public static MemReport Check(Live live, Dictionary<string, List<MemSample>> track)
        {
            MemReport rep = new MemReport();
            List<MemFinding> f = rep.Findings;
            Mem m = Mem.Get();

            // hardware summary
            try
            {
                int count = 0; long size = 0; int speed = 0; bool onBoard = true; long maxKB = 0;
                using (var s = new System.Management.ManagementObjectSearcher("SELECT Capacity, ConfiguredClockSpeed, DeviceLocator FROM Win32_PhysicalMemory"))
                    foreach (System.Management.ManagementBaseObject o in s.Get())
                    {
                        count++; size = Convert.ToInt64(o["Capacity"]);
                        if (o["ConfiguredClockSpeed"] != null) speed = Convert.ToInt32(o["ConfiguredClockSpeed"]);
                        if (!Regex.IsMatch(Convert.ToString(o["DeviceLocator"]) ?? "", "on ?board|solder", RegexOptions.IgnoreCase)) onBoard = false;
                    }
                using (var s = new System.Management.ManagementObjectSearcher("SELECT MaxCapacityEx FROM Win32_PhysicalMemoryArray"))
                    foreach (System.Management.ManagementBaseObject o in s.Get()) { if (o["MaxCapacityEx"] != null) maxKB = Convert.ToInt64(o["MaxCapacityEx"]); }
                int maxGB = (int)Math.Round(maxKB / 1048576.0);
                rep.Summary = m.TotalGB.ToString(App.Inv) + " GB of memory" + (count > 0 ? " (" + count + " x " + Math.Round(size / 1073741824.0) + " GB" + (speed > 0 ? ", " + speed + " MT/s" : "") + ")" : "") +
                    (count > 0 && onBoard ? " - soldered to the board, so it cannot be upgraded" : maxGB > m.TotalGB ? " - this computer can take up to " + maxGB + " GB" : "");
            }
            catch { rep.Summary = m.TotalGB.ToString(App.Inv) + " GB of memory"; }

            // 1. hardware error reports
            int whea = Events("Microsoft-Windows-WHEA-Logger", 30, 500).Count;
            if (whea > 0) f.Add(new MemFinding("Problem", whea + " hardware error report(s) in the last 30 days", "Windows recorded hardware errors. Press \"Test memory chips\" to check the memory. If errors are found, the computer needs service."));
            // 2. last Windows Memory Diagnostic result
            var diag = Events("Microsoft-Windows-MemoryDiagnostics-Results", 0, 1);
            if (diag.Count > 0 && diag[0].TimeCreated.HasValue)
            {
                string when = diag[0].TimeCreated.Value.ToString("d MMM yyyy", App.Inv);
                if (Text(diag[0]).IndexOf("no errors", StringComparison.OrdinalIgnoreCase) >= 0) f.Add(new MemFinding("Good", "Memory chip test on " + when + ": no errors found", "The memory chips themselves are healthy."));
                else f.Add(new MemFinding("Problem", "Memory chip test on " + when + " found errors", "The memory hardware has a fault. Back up your files and contact the computer maker for repair."));
            }
            else f.Add(new MemFinding("Tip", "The memory chips have never been tested", "If the computer freezes, restarts by itself or shows blue screens, press \"Test memory chips\". Windows restarts and checks the memory (about 15-20 minutes)."));
            // 3. blue screens with memory-related stop codes
            List<System.Diagnostics.Eventing.Reader.EventRecord> bsod = Events("Microsoft-Windows-WER-SystemErrorReporting", 30, 100);
            int memBsod = bsod.Count(e => Regex.IsMatch(Text(e), "0x0000001a|0x00000050|0x0000004e|0x00000019|0x0000007e|0x000000c2|0x00000139", RegexOptions.IgnoreCase));
            if (memBsod > 0) f.Add(new MemFinding("Problem", memBsod + " blue screen(s) with memory-related errors in the last 30 days", "Press \"Test memory chips\". Also update Windows and drivers; a faulty driver can cause the same errors."));
            else if (bsod.Count > 0) f.Add(new MemFinding("Attention", bsod.Count + " blue screen(s) in the last 30 days", "Not memory-specific, but worth running \"Test memory chips\" and updating drivers."));
            // 4. Windows ran low on memory
            var low = Events("Microsoft-Windows-Resource-Exhaustion-Detector", 30, 200);
            if (low.Count > 0)
            {
                Dictionary<string, double> users = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in low)
                    foreach (Match x in Regex.Matches(Text(e), @"([^\s(]+\.exe)\s*\(\d+\)\s*consumed\s*(\d+)\s*bytes"))
                    {
                        double b = double.Parse(x.Groups[2].Value, App.Inv); double old;
                        if (!users.TryGetValue(x.Groups[1].Value, out old) || old < b) users[x.Groups[1].Value] = b;
                    }
                string top = string.Join(", ", users.OrderByDescending(u => u.Value).Take(3).Select(u => u.Key + " (" + (u.Value / 1073741824.0).ToString("F1", App.Inv) + " GB)"));
                f.Add(new MemFinding("Attention", "Windows ran low on memory " + low.Count + " time(s) in the last 30 days",
                    "At those moments programs can freeze or close by themselves." + (top != "" ? " Biggest users then: " + top + "." : "") + " Keep fewer programs and browser tabs open, or let PC Care free memory automatically (Settings tab)."));
            }
            // 5. memory use now and over the last day
            int avg = -1;
            try
            {
                if (File.Exists(App.HistoryCsv))
                {
                    List<double> v = new List<double>();
                    foreach (string line in File.ReadAllLines(App.HistoryCsv).Skip(1))
                    {
                        string[] c = line.Split(','); DateTime t; double d;
                        if (c.Length >= 3 && DateTime.TryParse(c[0], App.Inv, DateTimeStyles.None, out t) && t >= DateTime.Now.AddDays(-1) && double.TryParse(c[2], NumberStyles.Float, App.Inv, out d)) v.Add(d);
                    }
                    if (v.Count >= 3) avg = (int)v.Average();
                }
            }
            catch { }
            if (m.Pct >= 90 || avg >= 85) f.Add(new MemFinding("Attention", "Memory is " + (avg >= 0 ? "on average " + avg + "% full today" : m.Pct + "% full now"), "This is the main reason programs open slowly. Press \"Free memory now\", close programs you are not using, and switch on automatic clean-up on the Settings tab."));
            else f.Add(new MemFinding("Good", "Memory use is fine right now (" + m.Pct + "%)", "Nothing to do."));
            if (m.Commit >= 85) f.Add(new MemFinding("Attention", "Windows is close to its memory limit (" + m.Commit + "% of memory + page file)", "If it reaches 100%, programs can crash. Close programs, and make sure the page file is managed automatically (\"Virtual memory settings\")."));
            // 6. page file
            try
            {
                using (var s = new System.Management.ManagementObjectSearcher("SELECT AutomaticManagedPagefile FROM Win32_ComputerSystem"))
                    foreach (System.Management.ManagementBaseObject o in s.Get())
                        if (o["AutomaticManagedPagefile"] != null && !(bool)o["AutomaticManagedPagefile"])
                            f.Add(new MemFinding("Attention", "The page file is set by hand", "Windows usually does better when it manages the page file itself: \"Virtual memory settings\" > Advanced > Change > tick \"Automatically manage paging file size\" (needs administrator)."));
            }
            catch { }
            // 7. programs whose memory keeps growing (watched while PC Care runs)
            foreach (var kv in track)
            {
                List<MemSample> l = kv.Value; if (l.Count < 6) continue;
                int ups = 0; for (int i = 1; i < l.Count; i++) if (l[i].MB >= l[i - 1].MB) ups++;
                MemSample a = l[0], z = l[l.Count - 1];
                if (z.MB - a.MB >= 400 && ups >= 0.8 * (l.Count - 1) && Apps.Running(kv.Key))
                    f.Add(new MemFinding("Attention", kv.Key + " keeps growing: " + a.MB + " MB to " + z.MB + " MB in " + (int)(z.T - a.T).TotalMinutes + " minutes", "This looks like a memory leak. Save your work, then close and reopen this program to get the memory back."));
            }
            rep.Status = f.Any(x => x.Level == "Problem") ? "Problem" : f.Any(x => x.Level == "Attention") ? "Attention" : "Good";
            return rep;
        }
    }

    // ================================================================ settings + automatic clean-up
    class Settings
    {
        public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        public bool AutoFree = true, AutoClose = false, StartWithWindows = true, KeepRunning = true, NetMonitor = false, PerfAlerts = true, FirstRun = true;
        public int NetMinMbps = 30;
        public string EthernetTip = "Cable connection is slow. Unplug your router for 30 seconds, then plug it back in.";
        public int RamThreshold = 85, IdleMinutes = 30;
        public List<string> AutoCloseApps = new List<string>();
        static string FilePath { get { return Path.Combine(App.DataDir, "settings.ini"); } }

        public static Settings Load()
        {
            Settings s = new Settings();
            try
            {
                if (!File.Exists(FilePath)) return s;
                s.FirstRun = false;
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    int i = line.IndexOf('='); if (i <= 0) continue;
                    string k = line.Substring(0, i).Trim(), v = line.Substring(i + 1).Trim(); int n;
                    switch (k)
                    {
                        case "AutoFree": s.AutoFree = v == "1"; break;
                        case "AutoClose": s.AutoClose = v == "1"; break;
                        case "StartWithWindows": s.StartWithWindows = v == "1"; break;
                        case "KeepRunning": s.KeepRunning = v == "1"; break;
                        case "NetMonitor": s.NetMonitor = v == "1"; break;
                        case "PerfAlerts": s.PerfAlerts = v == "1"; break;
                        case "NetMinMbps": if (int.TryParse(v, out n)) s.NetMinMbps = Math.Max(1, Math.Min(1000, n)); break;
                        case "EthernetTip": if (v != "") s.EthernetTip = v; break;
                        case "RamThreshold": if (int.TryParse(v, out n)) s.RamThreshold = Math.Max(50, Math.Min(98, n)); break;
                        case "IdleMinutes": if (int.TryParse(v, out n)) s.IdleMinutes = Math.Max(5, Math.Min(480, n)); break;
                        case "AutoCloseApps": s.AutoCloseApps = v.Split(',').Select(x => x.Trim()).Where(x => x != "").Distinct(StringComparer.OrdinalIgnoreCase).ToList(); break;
                    }
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            Directory.CreateDirectory(App.DataDir);
            File.WriteAllLines(FilePath, new[] {
                "AutoFree=" + (AutoFree ? 1 : 0), "RamThreshold=" + RamThreshold, "AutoClose=" + (AutoClose ? 1 : 0), "IdleMinutes=" + IdleMinutes,
                "AutoCloseApps=" + string.Join(",", AutoCloseApps), "StartWithWindows=" + (StartWithWindows ? 1 : 0), "KeepRunning=" + (KeepRunning ? 1 : 0),
                "NetMonitor=" + (NetMonitor ? 1 : 0), "NetMinMbps=" + NetMinMbps, "PerfAlerts=" + (PerfAlerts ? 1 : 0), "EthernetTip=" + EthernetTip.Replace("\n", " ") });
        }

        // Start with Windows = a normal "Run" entry for this user, starting quietly near the clock
        public void ApplyStartup()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (StartWithWindows) k.SetValue("PC Care", "\"" + Application.ExecutablePath + "\" --minimized");
                    else k.DeleteValue("PC Care", false);
                }
            }
            catch { }
        }
    }

    class FreeResult { public int FreedMB; public string Closed = ""; }

    static class Cleaner
    {
        static string LogPath { get { return Path.Combine(App.DataDir, "autofree.csv"); } }

        // Closes the given apps politely, then asks every program of this user to hand back memory it is not using.
        public static FreeResult FreeMemory(string reason, IEnumerable<string> closeApps)
        {
            int before = Mem.Get().FreeMB;
            List<string> closed = new List<string>();
            foreach (string a in closeApps ?? new string[0]) { if (Apps.Running(a) && Apps.Close(a, false) > 0) closed.Add(a); }
            if (closed.Count > 0) Thread.Sleep(2500);
            int sid = Process.GetCurrentProcess().SessionId;
            foreach (Process p in Process.GetProcesses()) { try { if (p.SessionId == sid) Native.EmptyWorkingSet(p.Handle); } catch { } }
            Thread.Sleep(1200);
            FreeResult r = new FreeResult { FreedMB = Mem.Get().FreeMB - before, Closed = string.Join(" ", closed) };
            try
            {
                bool head = !File.Exists(LogPath);
                using (StreamWriter w = new StreamWriter(LogPath, true, Encoding.UTF8))
                {
                    if (head) w.WriteLine("Time,Reason,FreedMB,Closed");
                    w.WriteLine(DateTime.Now.ToString("s") + "," + reason.Replace(",", " ") + "," + r.FreedMB + "," + r.Closed);
                }
            }
            catch { }
            return r;
        }
    }

    // ================================================================ window
    class MainForm : Form
    {
        public bool RestartAsAdmin;
        readonly Settings set = Settings.Load();
        readonly EventWaitHandle showEvent;
        bool startHidden, reallyExit, hideTipShown;
        NotifyIcon tray;
        Label lblAuto;
        CheckBox chkAutoFree, chkAutoClose, chkStartWin, chkKeep, chkMonSet, chkPerf, chkMon;
        NumericUpDown numMbps;
        NumericUpDown numRam, numIdle;
        ListBox lbAuto;
        TabPage tSet;
        readonly Dictionary<string, int> unused = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        DateTime lastAutoFree = DateTime.MinValue;
        readonly Live live = new Live();
        readonly float S;
        readonly string startTab;
        TabControl tabs;
        TabPage tDash, tStart, tRun, tUn, tNet, tRep, tMon;
        Label lblStatus, lblNet, lblDisk, lblTop, lblNetRes;
        readonly Dictionary<string, ProgressBar> bars = new Dictionary<string, ProgressBar>();
        readonly Dictionary<string, Label> vals = new Dictionary<string, Label>();
        readonly Dictionary<string, int> barState = new Dictionary<string, int>();
        ListView lvStart, lvRun, lvUn, lvNet;
        TextBox txtSearch; RichTextBox txtTips; Button btnNet;
        List<ProgramInfo> programs = new List<ProgramInfo>();
        string unSort = "Name"; bool unDesc;
        bool loadedStart, loadedUn;
        BackgroundWorker netWorker;
        int tick; double accN, accCpu, accRam, accGpu, accDisk;
        System.Windows.Forms.Timer timer;
        // same red / yellow / green as the Windows progress bars
        static readonly Color Red = Color.FromArgb(196, 43, 28), Amber = Color.FromArgb(157, 93, 0), Green = Color.FromArgb(15, 123, 15), Grey = Color.FromArgb(120, 124, 134);
        readonly Font bold, big;

        public MainForm(string tab, bool minimized, EventWaitHandle show)
        {
            startTab = tab; startHidden = minimized; showEvent = show;
            using (Graphics g = CreateGraphics()) S = g.DpiX / 96f;
            Text = "PC Care" + (App.IsAdmin ? "  (administrator)" : "");
            Font = new Font("Segoe UI", 10f);
            bold = new Font("Segoe UI", 10f, FontStyle.Bold); big = new Font("Segoe UI", 13f, FontStyle.Bold);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Size = new Size(Math.Min((int)(1140 * S), wa.Width - 10), Math.Min((int)(720 * S), wa.Height - 10));
            MinimumSize = new Size((int)(900 * S), (int)(560 * S));
            StartPosition = FormStartPosition.CenterScreen;

            // pages live in a TabControl with hidden headers; the grouped side menu chooses them
            tabs = new TabControl { Dock = DockStyle.Fill, Appearance = TabAppearance.FlatButtons, ItemSize = new Size(0, 1), SizeMode = TabSizeMode.Fixed };
            BuildDashboard(); BuildPc(); BuildStartup(); BuildRunning(); BuildMemory(); BuildGraphics(); BuildBios(); BuildExtraChecks(); BuildUninstall(); BuildNetwork(); BuildMonitor(); BuildReport(); BuildSettings();
            BuildMenu();
            tabs.SelectedIndexChanged += OnTabChanged;
            tabs.SelectedIndexChanged += delegate { UpdateMenu(); };
            BuildTray();
            if (set.FirstRun) { try { set.Save(); } catch { } }
            set.ApplyStartup();

            live.Update(); live.UpdateGpu(); live.UpdateDisk();
            timer = new System.Windows.Forms.Timer { Interval = 2000 };
            timer.Tick += OnTick; timer.Start();
            Shown += delegate { tabs.SelectedTab = startTab == "startup" ? tStart : tDash; UpdateMenu(); OnTick(null, EventArgs.Empty); };
            FormClosing += OnFormClosing;
        }

        // ---------- grouped side menu with a page heading
        class MenuItem2 { public TabPage Page; public string Name, Group; public Button Button; }
        readonly List<MenuItem2> menu = new List<MenuItem2>();
        Label lblGroup, lblPage;
        static readonly Color NavBack = Color.FromArgb(243, 245, 248), NavSel = Color.FromArgb(222, 240, 236), Teal = Color.FromArgb(13, 148, 136), NavText = Color.FromArgb(40, 44, 52);
        void BuildMenu()
        {
            var groups = new List<Tuple<string, Tuple<TabPage, string>[]>> {
                Tuple.Create("Overview", new[] { Tuple.Create(tDash, "Dashboard"), Tuple.Create(tPc, "My PC") }),
                Tuple.Create("Speed up", new[] { Tuple.Create(tStart, "Startup apps"), Tuple.Create(tRun, "Running apps"), Tuple.Create(tUn, "Uninstall programs"), Tuple.Create(tNet, "Internet speed"), Tuple.Create(tMon, "Internet monitor") }),
                Tuple.Create("Fix problems", new[] { Tuple.Create(Check("Wi-Fi & printer"), "Wi-Fi & printer") }),
                Tuple.Create("Health checks", new[] { Tuple.Create(tMem, "Memory"), Tuple.Create(tGfx, "Graphics"), Tuple.Create(tBios, "BIOS"), Tuple.Create(Check("Audio"), "Audio"), Tuple.Create(Check("Battery"), "Battery"), Tuple.Create(Check("System"), "Windows system") }),
                Tuple.Create("Safety", new[] { Tuple.Create(Check("Security & AI safety"), "Security & AI safety") }),
                Tuple.Create("Reports", new[] { Tuple.Create(tRep, "Report & tips"), Tuple.Create(tSet, "Settings") }) };
            FlowLayoutPanel nav = new FlowLayoutPanel { Dock = DockStyle.Left, Width = (int)(210 * S), FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = NavBack, Padding = new Padding((int)(8 * S), (int)(10 * S), (int)(8 * S), (int)(10 * S)) };
            Font groupFont = new Font("Segoe UI", 8.5f, FontStyle.Bold), headFont = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            navPanel = nav;
            // accordion: each group heading opens its pages (and closes the others); all closed at start
            foreach (var g in groups)
            {
                string gname = g.Item1;
                Button h = new Button { Text = "▸  " + gname, FlatStyle = FlatStyle.Flat, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false, Font = headFont, Width = (int)(186 * S), Height = (int)(36 * S), Margin = new Padding(0, (int)(3 * S), 0, 1), BackColor = NavBack, ForeColor = NavText, Cursor = Cursors.Hand };
                h.FlatAppearance.BorderSize = 0; h.FlatAppearance.MouseOverBackColor = Color.FromArgb(230, 235, 241);
                h.Click += delegate { openGroup = openGroup == gname ? null : gname; ApplyAccordion(); };
                nav.Controls.Add(h); groupHeads[gname] = h;
                foreach (var it in g.Item2)
                {
                    if (it.Item1 == null) continue;
                    MenuItem2 m = new MenuItem2 { Page = it.Item1, Name = it.Item2, Group = gname };
                    Button b = new Button { Text = "      " + it.Item2, FlatStyle = FlatStyle.Flat, TextAlign = ContentAlignment.MiddleLeft, UseMnemonic = false, Width = (int)(186 * S), Height = (int)(31 * S), Margin = new Padding(0, 1, 0, 1), BackColor = NavBack, Cursor = Cursors.Hand, Visible = false };
                    b.FlatAppearance.BorderSize = 0; b.FlatAppearance.MouseOverBackColor = Color.FromArgb(230, 235, 241);
                    b.Click += delegate { tabs.SelectedTab = m.Page; };
                    m.Button = b; menu.Add(m); nav.Controls.Add(b);
                }
            }
            nav.Controls.Add(new Label { Text = "Version " + App.Version, AutoSize = true, ForeColor = Grey, Margin = new Padding((int)(6 * S), (int)(14 * S), 0, (int)(6 * S)) });
            Panel head = new Panel { Dock = DockStyle.Top, Height = (int)(58 * S), BackColor = Color.White };
            lblGroup = new Label { AutoSize = true, Location = new Point((int)(16 * S), (int)(6 * S)), ForeColor = Grey, Font = groupFont };
            lblPage = new Label { AutoSize = true, UseMnemonic = false, Location = new Point((int)(14 * S), (int)(24 * S)), Font = new Font("Segoe UI", 15f, FontStyle.Bold) };
            head.Controls.Add(lblGroup); head.Controls.Add(lblPage);
            Panel right = new Panel { Dock = DockStyle.Fill };
            right.Controls.Add(tabs);
            right.Controls.Add(new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Color.FromArgb(222, 226, 232) });
            right.Controls.Add(head);
            Controls.Add(right);
            Controls.Add(new Panel { Dock = DockStyle.Left, Width = 1, BackColor = Color.FromArgb(222, 226, 232) });
            Controls.Add(nav);
            System.Windows.Forms.Timer t = new System.Windows.Forms.Timer { Interval = 1500 }; t.Tick += delegate { UpdateMenu(); }; t.Start();
        }
        TabPage Check(string title) { CheckTab c = checkTabs.FirstOrDefault(x => x.Title == title); return c == null ? null : c.Tab; }
        FlowLayoutPanel navPanel;
        string openGroup;
        readonly Dictionary<string, Button> groupHeads = new Dictionary<string, Button>();
        void ApplyAccordion()
        {
            navPanel.SuspendLayout();
            foreach (MenuItem2 m in menu) m.Button.Visible = m.Group == openGroup;
            navPanel.ResumeLayout();
            UpdateMenu();
        }
        void UpdateMenu()
        {
            HashSet<string> groupWarn = new HashSet<string>(); string selGroup = null;
            foreach (MenuItem2 m in menu)
            {
                bool warn = m.Page.Text.EndsWith("(!)");
                if (warn) groupWarn.Add(m.Group);
                m.Button.Text = "      " + m.Name + (warn ? "  (!)" : "");
                if (m.Page == tabs.SelectedTab) { selGroup = m.Group; m.Button.BackColor = NavSel; m.Button.ForeColor = Teal; m.Button.Font = bold; lblGroup.Text = m.Group.ToUpperInvariant(); lblPage.Text = m.Name; }
                else { m.Button.BackColor = NavBack; m.Button.ForeColor = warn ? Amber : NavText; m.Button.Font = Font; }
            }
            // headings: green for the group you are in, amber (!) when a closed group has a page needing attention
            foreach (var kv in groupHeads)
            {
                bool open = kv.Key == openGroup, warn = groupWarn.Contains(kv.Key) && !open;
                kv.Value.Text = (open ? "▾  " : "▸  ") + kv.Key + (warn ? "  (!)" : "");
                kv.Value.ForeColor = kv.Key == selGroup ? Teal : warn ? Amber : NavText;
            }
        }

        // start hidden near the clock when Windows starts PC Care
        protected override void SetVisibleCore(bool value)
        {
            if (startHidden) { startHidden = false; if (!IsHandleCreated) CreateHandle(); value = false; }
            base.SetVisibleCore(value);
        }

        void BuildTray()
        {
            tray = new NotifyIcon { Icon = Icon, Text = "PC Care", Visible = true };
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("Open PC Care", null, delegate { ShowWindow(); });
            menu.Items.Add("Free memory now", null, delegate { FreeNow(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit PC Care", null, delegate { ExitApp(); });
            tray.ContextMenuStrip = menu;
            tray.MouseDoubleClick += delegate { ShowWindow(); };
        }
        void ShowWindow() { Show(); WindowState = FormWindowState.Normal; TopMost = true; Activate(); TopMost = false; }
        void ExitApp() { reallyExit = true; Close(); }
        void OnFormClosing(object sender, FormClosingEventArgs e)
        {
            if (!reallyExit && set.KeepRunning && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true; Hide();
                if (!hideTipShown) { tray.ShowBalloonTip(5000, "PC Care is still working", "It keeps your memory tidy in the background. Double-click the icon near the clock to open it, or right-click it > Exit.", ToolTipIcon.Info); hideTipShown = true; }
                return;
            }
            timer.Stop(); tray.Visible = false; tray.Dispose();
        }

        void FreeNow()
        {
            Cursor = Cursors.WaitCursor;
            FreeResult r = Cleaner.FreeMemory("Free memory now button", null);
            Cursor = Cursors.Default;
            ReportFree(r, "Free memory now");
            tray.ShowBalloonTip(3000, "PC Care", lblAuto.Text, ToolTipIcon.Info);
        }
        void ReportFree(FreeResult r, string prefix)
        {
            lblAuto.Text = prefix + " " + DateTime.Now.ToString("HH:mm") + ": freed " + Math.Max(0, r.FreedMB) + " MB" + (r.Closed != "" ? ", closed " + r.Closed : "");
        }

        void AutoGuard()
        {
            List<string> running = set.AutoCloseApps.Where(Apps.Running).ToList();
            foreach (string a in running) if (!unused.ContainsKey(a)) unused[a] = 0;
            foreach (string k in unused.Keys.ToList()) if (!running.Contains(k, StringComparer.OrdinalIgnoreCase)) unused.Remove(k);
            List<string> toClose = new List<string>();
            if (set.AutoClose) { string fg = Native.ForegroundApp(); toClose = running.Where(a => !a.Equals(fg, StringComparison.OrdinalIgnoreCase) && unused[a] >= set.IdleMinutes * 60).ToList(); }
            bool needFree = set.AutoFree && live.Ram >= set.RamThreshold && (DateTime.Now - lastAutoFree).TotalMinutes >= 10;
            if (!needFree && toClose.Count == 0) return;
            FreeResult r = Cleaner.FreeMemory(needFree ? "Automatic: memory was " + live.Ram + "%" : "Automatic: unused apps", toClose);
            if (needFree) lastAutoFree = DateTime.Now;
            foreach (string a in toClose) unused.Remove(a);
            ReportFree(r, "Last automatic clean-up");
            Monitor.Alert("Memory", lblAuto.Text);
            if (r.FreedMB >= 200 || r.Closed != "") tray.ShowBalloonTip(4000, "PC Care", lblAuto.Text, ToolTipIcon.Info);
        }

        // ---------- Settings
        void BuildSettings()
        {
            tSet = NewTab("Settings");
            TableLayoutPanel t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, AutoScroll = true, Padding = new Padding((int)(10 * S)) };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Func<string, Label> lab = s => new Label { Text = s, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, (int)(8 * S), 0, 0) };
            Label h = new Label { Text = "Automatic clean-up (works whenever PC Care is running - it can keep running quietly near the clock)", Font = bold, AutoSize = true, Margin = new Padding(0, 0, 0, (int)(10 * S)) };
            t.Controls.Add(h, 0, 0); t.SetColumnSpan(h, 3);
            chkAutoFree = new CheckBox { Text = "Free memory automatically when memory use goes above", Checked = set.AutoFree, AutoSize = true, Anchor = AnchorStyles.Left };
            numRam = new NumericUpDown { Minimum = 50, Maximum = 98, Value = set.RamThreshold, Width = (int)(70 * S) };
            t.Controls.Add(chkAutoFree, 0, 1); t.Controls.Add(numRam, 1, 1); t.Controls.Add(lab("%  (checked every minute)"), 2, 1);
            chkAutoClose = new CheckBox { Text = "Close the apps in my list below after I have not used them for", Checked = set.AutoClose, AutoSize = true, Anchor = AnchorStyles.Left };
            numIdle = new NumericUpDown { Minimum = 5, Maximum = 480, Value = set.IdleMinutes, Width = (int)(70 * S) };
            t.Controls.Add(chkAutoClose, 0, 2); t.Controls.Add(numIdle, 1, 2); t.Controls.Add(lab("minutes"), 2, 2);
            chkStartWin = new CheckBox { Text = "Start PC Care when Windows starts (quietly, near the clock)", Checked = set.StartWithWindows, AutoSize = true };
            chkKeep = new CheckBox { Text = "When I close the window, keep PC Care running near the clock", Checked = set.KeepRunning, AutoSize = true };
            t.Controls.Add(chkStartWin, 0, 3); t.SetColumnSpan(chkStartWin, 3);
            t.Controls.Add(chkKeep, 0, 4); t.SetColumnSpan(chkKeep, 3);
            chkMonSet = new CheckBox { Text = "Monitor my internet every 30 minutes and warn me when it is slow (below", Checked = set.NetMonitor, AutoSize = true, Anchor = AnchorStyles.Left };
            numMbps = new NumericUpDown { Minimum = 1, Maximum = 1000, Value = set.NetMinMbps, Width = (int)(70 * S) };
            t.Controls.Add(chkMonSet, 0, 5); t.Controls.Add(numMbps, 1, 5); t.Controls.Add(lab("Mbps)"), 2, 5);
            chkPerf = new CheckBox { Text = "Warn me when the processor, memory or disk space stay in trouble", Checked = set.PerfAlerts, AutoSize = true };
            t.Controls.Add(chkPerf, 0, 6); t.SetColumnSpan(chkPerf, 3);
            Label h2 = new Label { Text = "My auto-close list (add apps from the Running apps tab):", Font = bold, AutoSize = true, Margin = new Padding(0, (int)(16 * S), 0, (int)(4 * S)) };
            t.Controls.Add(h2, 0, 7); t.SetColumnSpan(h2, 3);
            lbAuto = new ListBox { Width = (int)(340 * S), Height = (int)(150 * S) };
            t.Controls.Add(lbAuto, 0, 8);
            Label note = new Label { AutoSize = true, MaximumSize = new Size((int)(480 * S), 0), Margin = new Padding((int)(14 * S), 0, 0, 0),
                Text = "Only apps you put in this list are ever closed automatically. Windows and security programs are never closed. An app with unsaved work asks you before it closes.\n\nTime counts only while you are using the computer, so nothing is closed while you are away." };
            t.Controls.Add(note, 1, 8); t.SetColumnSpan(note, 2);
            FlowLayoutPanel b = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, (int)(8 * S), 0, 0) };
            b.Controls.Add(Btn("Remove selected", delegate { if (lbAuto.SelectedItem != null) { set.AutoCloseApps.Remove((string)lbAuto.SelectedItem); set.Save(); LoadAutoList(); } }));
            Button save = Btn("Save settings", OnSaveSettings); save.Font = bold; b.Controls.Add(save);
            t.Controls.Add(b, 0, 9); t.SetColumnSpan(b, 3);
            tSet.Controls.Add(t);
            LoadAutoList();
        }
        void LoadAutoList() { lbAuto.Items.Clear(); foreach (string a in set.AutoCloseApps) lbAuto.Items.Add(a); }
        void OnSaveSettings(object sender, EventArgs e)
        {
            set.AutoFree = chkAutoFree.Checked; set.RamThreshold = (int)numRam.Value;
            set.AutoClose = chkAutoClose.Checked; set.IdleMinutes = (int)numIdle.Value;
            set.StartWithWindows = chkStartWin.Checked; set.KeepRunning = chkKeep.Checked;
            set.NetMonitor = chkMonSet.Checked; set.NetMinMbps = (int)numMbps.Value; set.PerfAlerts = chkPerf.Checked; chkMon.Checked = set.NetMonitor;
            try { set.Save(); set.ApplyStartup(); MessageBox.Show("Settings saved.", "PC Care"); }
            catch (Exception ex) { MessageBox.Show("Could not save settings: " + ex.Message, "PC Care"); }
        }
        void AddSelectedToAutoClose()
        {
            List<string> names = lvRun.SelectedItems.Cast<ListViewItem>().Select(i => i.Text).ToList(); if (names.Count == 0) return;
            foreach (string n in names) if (!set.AutoCloseApps.Contains(n, StringComparer.OrdinalIgnoreCase)) set.AutoCloseApps.Add(n);
            set.Save(); LoadAutoList();
            MessageBox.Show("Added to your auto-close list: " + string.Join(", ", names) + "\n\nMake sure 'Close the apps in my list' is ticked on the Settings tab.", "PC Care");
        }

        // ---------- small helpers
        TabPage NewTab(string t) { TabPage p = new TabPage(t) { Padding = new Padding((int)(6 * S)) }; tabs.TabPages.Add(p); return p; }
        Button Btn(string text, EventHandler h) { Button b = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding((int)(8 * S), (int)(3 * S), (int)(8 * S), (int)(3 * S)), Margin = new Padding((int)(4 * S)) }; b.Click += h; return b; }
        FlowLayoutPanel BottomBar(params Control[] cs) { FlowLayoutPanel f = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding((int)(2 * S)) }; f.Controls.AddRange(cs); return f; }
        Label Info(string t) { return new Label { Text = t, Dock = DockStyle.Top, Height = (int)(50 * S), Padding = new Padding((int)(4 * S), (int)(6 * S), (int)(4 * S), 0) }; }
        ListView NewList(params object[] cols)
        {
            ListView lv = new ListView { View = View.Details, FullRowSelect = true, MultiSelect = true, HideSelection = false, Dock = DockStyle.Fill };
            for (int i = 0; i < cols.Length; i += 2) lv.Columns.Add((string)cols[i], (int)((int)cols[i + 1] * S));
            return lv;
        }
        void Layout3(TabPage page, Control fill, params Control[] others) { page.Controls.Add(fill); foreach (Control c in others) page.Controls.Add(c); fill.BringToFront(); }
        void Busy(Action a)
        {
            Cursor = Cursors.WaitCursor;
            try { a(); } catch (Exception ex) { MessageBox.Show(ex.Message, "PC Care"); } finally { Cursor = Cursors.Default; }
        }
        static bool Ask(string msg, MessageBoxIcon icon) { return MessageBox.Show(msg, "PC Care", MessageBoxButtons.YesNo, icon) == DialogResult.Yes; }

        // ---------- Dashboard
        void BuildDashboard()
        {
            tDash = NewTab("Dashboard");
            TableLayoutPanel t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, AutoScroll = true, Padding = new Padding((int)(8 * S)) };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 180 * S));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 290 * S));
            lblStatus = new Label { Text = "Checking your computer...", Font = big, AutoSize = true, Margin = new Padding(0, 0, 0, (int)(12 * S)) };
            t.Controls.Add(lblStatus, 0, 0); t.SetColumnSpan(lblStatus, 3);
            int row = 1;
            foreach (string[] r in new[] { new[] { "Cpu", "Processor (CPU)" }, new[] { "Ram", "Memory (RAM)" }, new[] { "Gpu", "Graphics (GPU)" }, new[] { "Disk", "Disk activity" }, new[] { "Commit", "Memory + page file" } })
            {
                t.Controls.Add(new Label { Text = r[1], AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, (int)(8 * S), 0, (int)(8 * S)) }, 0, row);
                ProgressBar pb = new ProgressBar { Dock = DockStyle.Fill, Height = (int)(22 * S), Margin = new Padding(0, (int)(6 * S), (int)(10 * S), (int)(6 * S)) };
                Label v = new Label { AutoSize = true, Font = bold, Anchor = AnchorStyles.Left };
                t.Controls.Add(pb, 1, row); t.Controls.Add(v, 2, row);
                bars[r[0]] = pb; vals[r[0]] = v; row++;
            }
            lblNet = new Label { AutoSize = true, Font = bold, Anchor = AnchorStyles.Left };
            lblDisk = new Label { AutoSize = true, Font = bold, Anchor = AnchorStyles.Left };
            t.Controls.Add(new Label { Text = "Network now", AutoSize = true, Margin = new Padding(0, (int)(8 * S), 0, (int)(8 * S)) }, 0, row); t.Controls.Add(lblNet, 1, row++);
            t.Controls.Add(new Label { Text = "Disk space", AutoSize = true, Margin = new Padding(0, (int)(8 * S), 0, (int)(8 * S)) }, 0, row); t.Controls.Add(lblDisk, 1, row++);
            Label hdr = new Label { Text = "Biggest programs in memory right now:", Font = bold, AutoSize = true, Margin = new Padding(0, (int)(14 * S), 0, (int)(4 * S)) };
            t.Controls.Add(hdr, 0, row); t.SetColumnSpan(hdr, 3); row++;
            lblTop = new Label { AutoSize = true };
            t.Controls.Add(lblTop, 0, row); t.SetColumnSpan(lblTop, 3); row++;
            FlowLayoutPanel dashButtons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, (int)(10 * S), 0, 0) };
            Button free = Btn("Free memory now", delegate { FreeNow(); }); free.Font = bold;
            dashButtons.Controls.Add(free); dashButtons.Controls.Add(Btn("Snapshot report", OnReport));
            t.Controls.Add(dashButtons, 0, row); t.SetColumnSpan(dashButtons, 3); row++;
            lblAuto = new Label { AutoSize = true, ForeColor = Grey };
            t.Controls.Add(lblAuto, 0, row); t.SetColumnSpan(lblAuto, 3);
            tDash.Controls.Add(t);
        }

        void UpdateDashboard(bool full)
        {
            SetBar("Cpu", live.Cpu, live.Cpu + "%");
            SetBar("Ram", live.Ram, live.Ram + "%  (" + live.UsedGB.ToString(App.Inv) + " of " + live.TotalGB.ToString(App.Inv) + " GB)");
            SetBar("Gpu", live.Gpu, live.Gpu + "%"); SetBar("Disk", live.Disk, live.Disk + "%"); SetBar("Commit", live.Commit, live.Commit + "%");
            lblNet.Text = "Down " + live.DownKB + " KB/s     Up " + live.UpKB + " KB/s";
            lblDisk.Text = live.DiskFreeGB + " GB free of " + live.DiskTotalGB + " GB";
            if (live.Ram >= 90) { lblStatus.Text = "Memory is almost full (" + live.Ram + "%) - this makes programs slow. Close programs on the Running apps tab."; lblStatus.ForeColor = Red; }
            else if (live.Ram >= 80) { lblStatus.Text = "Memory is high (" + live.Ram + "%). Close programs you are not using."; lblStatus.ForeColor = Amber; }
            else if (live.Cpu >= 85) { lblStatus.Text = "The processor is very busy right now."; lblStatus.ForeColor = Amber; }
            else { lblStatus.Text = "Your computer is running smoothly."; lblStatus.ForeColor = Green; }
            lblStatus.MaximumSize = new Size(tDash.ClientSize.Width - (int)(30 * S), 0);
            if (full)
            {
                live.UpdateDisk();
                lblTop.Text = string.Join("\n", Apps.List().Take(6).Select(a => a.Name + (a.Desc != "" && a.Desc != a.Name ? "  (" + a.Desc + ")" : "") + "  -  " + a.MB + " MB"));
            }
        }
        void SetBar(string key, int val, string text)
        {
            bars[key].Value = Math.Max(0, Math.Min(100, val)); vals[key].Text = text;
            vals[key].ForeColor = val >= 85 ? Red : val >= 70 ? Amber : Green;
            // bar colour: Windows progress-bar states 1 = green, 3 = yellow, 2 = red (only set when it changes)
            int state = val >= 85 ? 2 : val >= 70 ? 3 : 1, old;
            if (!barState.TryGetValue(key, out old) || old != state) { Native.SendMessage(bars[key].Handle, 0x410, (IntPtr)state, IntPtr.Zero); barState[key] = state; }
        }

        void OnTick(object sender, EventArgs e)
        {
            try
            {
                tick++;
                live.Update(); if (tick % 2 == 0) live.UpdateGpu();
                accN++; accCpu += live.Cpu; accRam += live.Ram; accGpu += live.Gpu; accDisk += live.Disk;
                if (tick % 150 == 0 && accN > 0)
                {
                    bool head = !File.Exists(App.HistoryCsv);
                    using (StreamWriter w = new StreamWriter(App.HistoryCsv, true, Encoding.UTF8))
                    {
                        if (head) w.WriteLine("Time,Cpu,Ram,Gpu,Disk");
                        w.WriteLine(string.Format(App.Inv, "{0},{1:F1},{2:F1},{3:F1},{4:F1}", DateTime.Now.ToString("s"), accCpu / accN, accRam / accN, accGpu / accN, accDisk / accN));
                    }
                    accN = accCpu = accRam = accGpu = accDisk = 0;
                }
                if (showEvent != null && showEvent.WaitOne(0)) ShowWindow();
                // unused time for auto-close apps counts only while you are using the computer
                if (unused.Count > 0)
                {
                    string fg = Native.ForegroundApp(); bool active = Native.IdleSeconds() < 120;
                    foreach (string k in unused.Keys.ToList()) { if (k.Equals(fg, StringComparison.OrdinalIgnoreCase)) unused[k] = 0; else if (active) unused[k] += 2; }
                }
                if (tick % 30 == 5) AutoGuard();
                if (tick % 30 == 10) PerfWatch();
                if (set.NetMonitor && !monWorker.IsBusy && (DateTime.Now - lastMon).TotalMinutes >= 30) StartMon();
                if (tick % 150 == 20) AddMemSample();
                if (tick % 900 == 45) MemWatch();
                tray.Text = "PC Care - memory " + live.Ram + "%";
                if (Visible && tabs.SelectedTab == tDash) UpdateDashboard(tick % 15 == 1);
            }
            catch { }
        }

        // ---------- Startup apps
        void BuildStartup()
        {
            tStart = NewTab("Startup apps");
            lvStart = NewList("Program", 240, "Starts with Windows", 140, "Running now", 100, "For", 140, "Command", 330);
            string note = App.IsAdmin ? "" : " Rows marked \"needs admin\" can be changed after pressing \"Run as administrator\".";
            List<Control> b = new List<Control> {
                Btn("Turn ON at startup", delegate { SetStartupSelected(true); }), Btn("Turn OFF at startup", delegate { SetStartupSelected(false); }),
                Btn("Start now", OnStartNow), Btn("Stop now", OnStopNow), Btn("Refresh", delegate { Busy(LoadStartup); }) };
            if (!App.IsAdmin) b.Add(Btn("Run as administrator", delegate { RestartAsAdmin = true; ExitApp(); }));
            Layout3(tStart, lvStart, Info("Choose which programs start by themselves when Windows starts. \"Start now\" and \"Stop now\" work right away, without restarting." + note), BottomBar(b.ToArray()));
        }

        void LoadStartup()
        {
            List<StartupItem> items = Startup.List(Store.Load());
            lvStart.BeginUpdate(); lvStart.Items.Clear();
            foreach (StartupItem s in items)
            {
                string forWho = s.Where;
                if (s.Kind != "Store" && s.NeedsAdmin && !App.IsAdmin) forWho += " (needs admin)";
                if (s.Locked) forWho += " (locked)";
                ListViewItem it = new ListViewItem(new[] { s.Name, s.Enabled ? "ON" : "off", s.Running ? "Yes" : "", forWho, s.Command }) { Tag = s, ForeColor = s.Enabled ? SystemColors.WindowText : Grey };
                lvStart.Items.Add(it);
            }
            lvStart.EndUpdate();
            loadedStart = true;
        }
        List<StartupItem> SelectedStartup() { return lvStart.SelectedItems.Cast<ListViewItem>().Select(i => (StartupItem)i.Tag).ToList(); }

        void SetStartupSelected(bool on)
        {
            List<StartupItem> sel = SelectedStartup(); if (sel.Count == 0) { MessageBox.Show("Select one or more programs in the list first.", "PC Care"); return; }
            List<string> failed = new List<string>();
            foreach (StartupItem s in sel)
            {
                try { Startup.Set(s, on); }
                catch (Exception ex)
                {
                    bool denied = ex is UnauthorizedAccessException || ex is System.Security.SecurityException;
                    failed.Add(s.Name + ": " + (denied ? "needs administrator - press \"Run as administrator\"" : ex.Message));
                }
            }
            Busy(LoadStartup);
            if (failed.Count > 0) MessageBox.Show("Could not change:\n\n" + string.Join("\n", failed), "PC Care");
        }

        void OnStartNow(object sender, EventArgs e)
        {
            foreach (StartupItem s in SelectedStartup()) { try { Startup.StartNow(s); } catch (Exception ex) { MessageBox.Show("Could not start " + s.Name + ": " + ex.Message, "PC Care"); } }
            Thread.Sleep(2000); Busy(LoadStartup);
        }

        void OnStopNow(object sender, EventArgs e)
        {
            List<StartupItem> sel = SelectedStartup().Where(s => s.Running && !string.IsNullOrEmpty(s.Proc)).ToList();
            if (sel.Count == 0) { MessageBox.Show("Select a program that is running now.", "PC Care"); return; }
            List<StartupItem> prot = sel.Where(s => Apps.IsProtected(s.Proc)).ToList();
            if (prot.Count > 0) MessageBox.Show("PC Care does not stop security or Windows programs: " + string.Join(", ", prot.Select(s => s.Name)), "PC Care");
            sel = sel.Except(prot).ToList(); if (sel.Count == 0) return;
            if (!Ask("Stop these now?\n\n" + string.Join("\n", sel.Select(s => s.Name)) + "\n\nThey start again at the next restart if they are ON.", MessageBoxIcon.Question)) return;
            foreach (StartupItem s in sel) Apps.Close(s.Proc, false);
            Thread.Sleep(3000);
            List<StartupItem> still = sel.Where(s => Apps.Running(s.Proc)).ToList();
            if (still.Count > 0 && Ask("Still running (they work in the background): " + string.Join(", ", still.Select(s => s.Name)) + "\n\nForce them to stop?", MessageBoxIcon.Question))
            { foreach (StartupItem s in still) Apps.Close(s.Proc, true); Thread.Sleep(1000); }
            Busy(LoadStartup);
        }

        // ---------- Running apps
        void BuildRunning()
        {
            tRun = NewTab("Running apps");
            lvRun = NewList("Program", 170, "Description", 250, "Window", 300, "Memory MB", 100, "Parts", 60);
            Layout3(tRun, lvRun, Info("Programs open now, biggest first. \"Close\" asks the program to close normally, so it can ask you to save. Use \"Force close\" only if a program is stuck."),
                BottomBar(Btn("Close", delegate { CloseSelected(false); }), Btn("Force close", delegate { CloseSelected(true); }), Btn("Refresh", delegate { Busy(LoadRunning); }),
                    Btn("Add to auto-close list", delegate { AddSelectedToAutoClose(); })));
        }

        void LoadRunning()
        {
            lvRun.BeginUpdate(); lvRun.Items.Clear();
            foreach (AppInfo a in Apps.List())
            {
                ListViewItem it = new ListViewItem(new[] { a.Name, a.Desc, a.Title, a.MB.ToString(), a.Count.ToString() });
                if (a.MB >= 500) it.ForeColor = Red; else if (a.MB >= 200) it.ForeColor = Amber;
                lvRun.Items.Add(it);
            }
            lvRun.EndUpdate();
        }

        void CloseSelected(bool force)
        {
            List<string> names = lvRun.SelectedItems.Cast<ListViewItem>().Select(i => i.Text).ToList(); if (names.Count == 0) return;
            string msg = force ? "Force these to close?\n\n" + string.Join("\n", names) + "\n\nUnsaved work in them will be lost." : "Close these?\n\n" + string.Join("\n", names) + "\n\nIf something is unsaved, the program will ask you.";
            if (!Ask(msg, force ? MessageBoxIcon.Warning : MessageBoxIcon.Question)) return;
            int before = Mem.Get().FreeMB;
            foreach (string n in names) Apps.Close(n, force);
            Thread.Sleep(3000);
            List<string> still = names.Where(Apps.Running).ToList();
            string t = "Memory freed: about " + Math.Max(0, Mem.Get().FreeMB - before) + " MB.";
            if (still.Count > 0 && !force) t += "\n\nStill open: " + string.Join(", ", still) + ". They may be asking you to save, or they run in the background - use \"Force close\" if needed.";
            MessageBox.Show(t, "PC Care");
            Busy(LoadRunning);
        }

        // ---------- My PC
        TabPage tPc; ListView lvPc;
        void BuildPc()
        {
            tPc = NewTab("My PC");
            lvPc = NewList("Item", 200, "Details", 680); lvPc.MultiSelect = false;
            Layout3(tPc, lvPc, Info("Handy facts about this computer - useful when you call for support or buy parts. This information stays on your computer."),
                BottomBar(Btn("Copy all", OnPcCopy), Btn("Refresh", delegate { Busy(LoadPc); })));
        }
        void LoadPc()
        {
            lvPc.BeginUpdate(); lvPc.Items.Clear();
            foreach (string[] r in SystemInfo.Get(live)) lvPc.Items.Add(new ListViewItem(r));
            lvPc.EndUpdate();
        }
        void OnPcCopy(object sender, EventArgs e)
        {
            if (lvPc.Items.Count == 0) Busy(LoadPc);
            string text = "This computer (from PC Care, " + DateTime.Now.ToString("d MMM yyyy", App.Inv) + ")\r\n" +
                string.Join("\r\n", lvPc.Items.Cast<ListViewItem>().Select(i => i.Text + ": " + i.SubItems[1].Text));
            Clipboard.SetText(text);
            MessageBox.Show("Copied. You can paste it into an email or message.", "PC Care");
        }

        // ---------- Memory health
        TabPage tMem; Label lblMemStatus, lblMemSummary; RichTextBox txtMem;
        readonly Dictionary<string, List<MemSample>> memTrack = new Dictionary<string, List<MemSample>>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> memWarned = new HashSet<string>();
        void BuildMemory()
        {
            tMem = NewTab("Memory health");
            lblMemStatus = new Label { Text = "Checking your memory...", Font = big, Dock = DockStyle.Top, Height = (int)(40 * S), Padding = new Padding((int)(6 * S), (int)(8 * S), 0, 0) };
            lblMemSummary = new Label { Dock = DockStyle.Top, Height = (int)(32 * S), Padding = new Padding((int)(8 * S), (int)(4 * S), 0, 0) };
            txtMem = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = SystemColors.Window };
            FlowLayoutPanel bar = BottomBar(
                Btn("Check now", delegate { Busy(LoadMemory); }),
                Btn("Test memory chips (restart)", OnMemDiag),
                Btn("Free memory now", delegate { FreeNow(); Busy(LoadMemory); }),
                Btn("Virtual memory settings", delegate { try { Process.Start("SystemPropertiesPerformance.exe"); } catch { } }));
            tMem.Controls.Add(txtMem); tMem.Controls.Add(lblMemSummary); tMem.Controls.Add(lblMemStatus); tMem.Controls.Add(bar);
            txtMem.BringToFront();
        }
        void LoadMemory()
        {
            MemReport r = MemoryHealth.Check(live, memTrack);
            lblMemStatus.Text = r.Status == "Problem" ? "Memory has a problem - see below" : r.Status == "Attention" ? "Memory needs attention" : "Memory is healthy";
            lblMemStatus.ForeColor = r.Status == "Problem" ? Red : r.Status == "Attention" ? Amber : Green;
            lblMemSummary.Text = r.Summary;
            txtMem.Clear();
            string[] order = { "Problem", "Attention", "Tip", "Good" };
            foreach (MemFinding x in r.Findings.OrderBy(x => Array.IndexOf(order, x.Level)))
            {
                txtMem.SelectionFont = bold;
                txtMem.SelectionColor = x.Level == "Problem" ? Red : x.Level == "Attention" ? Amber : x.Level == "Good" ? Green : Color.FromArgb(37, 99, 235);
                txtMem.AppendText("[" + x.Level + "]  " + x.Title + "\n");
                txtMem.SelectionFont = Font; txtMem.SelectionColor = SystemColors.WindowText;
                txtMem.AppendText(x.Detail + "\n\n");
            }
            tMem.Text = r.Status == "Good" ? "Memory health" : "Memory health (!)";
        }
        void AddMemSample()
        {
            DateTime now = DateTime.Now;
            foreach (AppInfo a in Apps.List().Take(15))
            {
                List<MemSample> l;
                if (!memTrack.TryGetValue(a.Name, out l)) { l = new List<MemSample>(); memTrack[a.Name] = l; }
                l.Add(new MemSample { T = now, MB = a.MB });
                while (l.Count > 25) l.RemoveAt(0);
            }
        }
        // quiet check every 30 minutes; a balloon near the clock only for new problems
        void MemWatch()
        {
            MemReport r = MemoryHealth.Check(live, memTrack);
            tMem.Text = r.Status == "Good" ? "Memory health" : "Memory health (!)";
            List<MemFinding> fresh = r.Findings.Where(x => (x.Level == "Problem" || x.Level == "Attention") && memWarned.Add(Regex.Replace(x.Title, @"\d", ""))).ToList();
            if (fresh.Count > 0)
                tray.ShowBalloonTip(6000, "PC Care: memory needs attention", fresh[0].Title + (fresh.Count > 1 ? " (+" + (fresh.Count - 1) + " more)" : "") + ". Open PC Care > Memory health.", ToolTipIcon.Warning);
        }
        void OnMemDiag(object sender, EventArgs e)
        {
            if (MessageBox.Show("Windows Memory Diagnostic checks the memory chips for faults.\n\nIt will ask to restart the computer, then test for about 15-20 minutes before Windows starts again. The result appears here afterwards.\n\nSave your work first. Windows will ask for permission.", "PC Care", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
            try { Process.Start(new ProcessStartInfo("mdsched.exe") { UseShellExecute = true }); } catch { MessageBox.Show("Windows Memory Diagnostic was not started.", "PC Care"); }
        }

        // ---------- Graphics
        TabPage tGfx; Label lblGfxStatus; ListView lvGfx; RichTextBox txtGfx;
        void BuildGraphics()
        {
            tGfx = NewTab("Graphics");
            lblGfxStatus = new Label { Text = "Checking your graphics...", Font = big, Dock = DockStyle.Top, Height = (int)(40 * S), Padding = new Padding((int)(6 * S), (int)(8 * S), 0, 0) };
            lvGfx = new ListView { View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.None, Dock = DockStyle.Top, Height = (int)(230 * S) };
            lvGfx.Columns.Add("Item", (int)(200 * S)); lvGfx.Columns.Add("Details", (int)(680 * S));
            txtGfx = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = SystemColors.Window };
            FlowLayoutPanel bar = BottomBar(
                Btn("Reset display", OnGfxReset),
                Btn("Update graphics driver", delegate { try { Process.Start("ms-settings:windowsupdate-optionalupdates"); } catch { } MessageBox.Show("Look under Optional updates > Driver updates for a display driver. Your computer maker's support app (for example HP Support Assistant) or website is the other good source.", "PC Care"); }),
                Btn("DirectX test", delegate { MessageBox.Show("The DirectX Diagnostic Tool opens. Wait for the green bar at the bottom to finish, then look at the 'Display' tab: the 'Notes' box should say 'No problems found'.", "PC Care"); try { Process.Start("dxdiag.exe"); } catch { } }),
                Btn("Device Manager", delegate { try { Process.Start("devmgmt.msc"); } catch { } }),
                Btn("Graphics settings", delegate { try { Process.Start("ms-settings:display-advancedgraphics"); } catch { } }));
            tGfx.Controls.Add(txtGfx); tGfx.Controls.Add(lvGfx); tGfx.Controls.Add(lblGfxStatus); tGfx.Controls.Add(bar);
            txtGfx.BringToFront();
        }
        void LoadGraphics()
        {
            GfxReport r = Graphics2.Check(live);
            lblGfxStatus.Text = r.Status == "Problem" ? "Graphics has a problem - see below" : r.Status == "Attention" ? "Graphics needs attention" : "Graphics is healthy";
            lblGfxStatus.ForeColor = r.Status == "Problem" ? Red : r.Status == "Attention" ? Amber : Green;
            lvGfx.BeginUpdate(); lvGfx.Items.Clear(); foreach (string[] x in r.Rows) lvGfx.Items.Add(new ListViewItem(x)); lvGfx.EndUpdate();
            txtGfx.Clear();
            string[] order = { "Problem", "Attention", "Good", "Tip" };
            foreach (MemFinding x in r.Findings.OrderBy(x => Array.IndexOf(order, x.Level)))
            {
                txtGfx.SelectionFont = bold;
                txtGfx.SelectionColor = x.Level == "Problem" ? Red : x.Level == "Attention" ? Amber : x.Level == "Good" ? Green : Color.FromArgb(37, 99, 235);
                txtGfx.AppendText("[" + x.Level + "]  " + x.Title + "\n");
                txtGfx.SelectionFont = Font; txtGfx.SelectionColor = SystemColors.WindowText;
                txtGfx.AppendText(x.Detail + "\n\n");
            }
            tGfx.Text = r.Status == "Good" ? "Graphics" : "Graphics (!)";
        }
        void OnGfxReset(object sender, EventArgs e)
        {
            if (MessageBox.Show("This restarts the graphics driver, the same as pressing Windows + Ctrl + Shift + B.\n\nThe screen goes black for a second and you may hear a beep. Nothing is closed or lost.\n\nUse it when the screen is frozen, flickering or shows the wrong picture.", "PC Care", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) == DialogResult.OK) Native.ResetDisplay();
        }

        // ---------- BIOS
        TabPage tBios; Label lblBiosStatus; ListView lvBios; RichTextBox txtBios;
        void BuildBios()
        {
            tBios = NewTab("BIOS");
            lblBiosStatus = new Label { Text = "Checking the BIOS...", Font = big, Dock = DockStyle.Top, Height = (int)(40 * S), Padding = new Padding((int)(6 * S), (int)(8 * S), 0, 0) };
            lvBios = new ListView { View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.None, Dock = DockStyle.Top, Height = (int)(236 * S) };
            lvBios.Columns.Add("Item", (int)(200 * S)); lvBios.Columns.Add("Details", (int)(680 * S));
            txtBios = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = SystemColors.Window };
            FlowLayoutPanel bar = BottomBar(
                Btn("Check for BIOS update", delegate { try { Process.Start("ms-settings:windowsupdate-optionalupdates"); } catch { } MessageBox.Show("Look under Optional updates for a firmware (BIOS) update. Your computer maker's support app (for example HP Support Assistant) or website for your exact model is the other safe source. Never download a BIOS from other websites.", "PC Care"); }),
                Btn("System Information", delegate { try { Process.Start("msinfo32.exe"); } catch { } }),
                Btn("Device security", delegate { try { Process.Start("windowsdefender://devicesecurity"); } catch { } }),
                Btn("Open BIOS settings", delegate { MessageBox.Show("To open the BIOS settings: in the window that opens, next to 'Advanced startup' press 'Restart now', then choose Troubleshoot > Advanced options > UEFI Firmware Settings > Restart.\n\nSave your work first. Only change BIOS settings if you know what they do.", "PC Care"); try { Process.Start("ms-settings:recovery"); } catch { } }));
            tBios.Controls.Add(txtBios); tBios.Controls.Add(lvBios); tBios.Controls.Add(lblBiosStatus); tBios.Controls.Add(bar);
            txtBios.BringToFront();
        }
        void LoadBios()
        {
            GfxReport r = Bios.Check();
            lblBiosStatus.Text = r.Status == "Problem" ? "BIOS has a problem - see below" : r.Status == "Attention" ? "BIOS needs attention" : "BIOS is fine";
            lblBiosStatus.ForeColor = r.Status == "Problem" ? Red : r.Status == "Attention" ? Amber : Green;
            lvBios.BeginUpdate(); lvBios.Items.Clear(); foreach (string[] x in r.Rows) lvBios.Items.Add(new ListViewItem(x)); lvBios.EndUpdate();
            txtBios.Clear();
            string[] order = { "Problem", "Attention", "Good", "Tip" };
            foreach (MemFinding x in r.Findings.OrderBy(x => Array.IndexOf(order, x.Level)))
            {
                txtBios.SelectionFont = bold;
                txtBios.SelectionColor = x.Level == "Problem" ? Red : x.Level == "Attention" ? Amber : x.Level == "Good" ? Green : Color.FromArgb(37, 99, 235);
                txtBios.AppendText("[" + x.Level + "]  " + x.Title + "\n");
                txtBios.SelectionFont = Font; txtBios.SelectionColor = SystemColors.WindowText;
                txtBios.AppendText(x.Detail + "\n\n");
            }
            tBios.Text = r.Status == "Good" ? "BIOS" : "BIOS (!)";
        }

        // ---------- generic check tabs (Audio, Battery, System)
        class CheckTab { public TabPage Tab; public string Title, Noun; public Label Status; public ListView Lv; public RichTextBox Txt; public Func<GfxReport> Run; }
        readonly List<CheckTab> checkTabs = new List<CheckTab>();
        void BuildCheckTab(string title, string noun, Func<GfxReport> run, params Button[] buttons)
        {
            CheckTab c = new CheckTab { Title = title, Noun = noun, Run = run, Tab = NewTab(title) };
            c.Status = new Label { Text = "Checking...", Font = big, Dock = DockStyle.Top, Height = (int)(40 * S), Padding = new Padding((int)(6 * S), (int)(8 * S), 0, 0) };
            c.Lv = new ListView { View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.None, Dock = DockStyle.Top, Height = (int)(236 * S) };
            c.Lv.Columns.Add("Item", (int)(220 * S)); c.Lv.Columns.Add("Details", (int)(660 * S));
            c.Txt = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = SystemColors.Window };
            c.Tab.Controls.Add(c.Txt); c.Tab.Controls.Add(c.Lv); c.Tab.Controls.Add(c.Status); c.Tab.Controls.Add(BottomBar(buttons));
            c.Txt.BringToFront();
            checkTabs.Add(c);
        }
        void LoadCheck(CheckTab c)
        {
            GfxReport r = c.Run();
            c.Status.Text = r.Status == "Problem" ? c.Noun + " has a problem - see below" : r.Status == "Attention" ? c.Noun + " needs attention" : c.Noun + " is fine";
            c.Status.ForeColor = r.Status == "Problem" ? Red : r.Status == "Attention" ? Amber : Green;
            c.Lv.BeginUpdate(); c.Lv.Items.Clear(); foreach (string[] x in r.Rows) c.Lv.Items.Add(new ListViewItem(x)); c.Lv.EndUpdate();
            c.Txt.Clear();
            string[] order = { "Problem", "Attention", "Good", "Tip" };
            foreach (MemFinding x in r.Findings.OrderBy(x => Array.IndexOf(order, x.Level)))
            {
                c.Txt.SelectionFont = bold;
                c.Txt.SelectionColor = x.Level == "Problem" ? Red : x.Level == "Attention" ? Amber : x.Level == "Good" ? Green : Color.FromArgb(37, 99, 235);
                c.Txt.AppendText("[" + x.Level + "]  " + x.Title + "\n");
                c.Txt.SelectionFont = Font; c.Txt.SelectionColor = SystemColors.WindowText;
                c.Txt.AppendText(x.Detail + "\n\n");
            }
            c.Tab.Text = r.Status == "Good" ? c.Title : c.Title + " (!)";
        }
        static void Open(string target, string args = null) { try { if (args == null) Process.Start(target); else Process.Start(target, args); } catch { } }
        static void RunAdmin(string what, string command)
        {
            if (MessageBox.Show(what + "\n\nWindows will ask for administrator permission, then a window shows the progress. Leave it open until it says it has finished.", "PC Care", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
            try { Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -NoExit -Command " + command) { Verb = "runas", UseShellExecute = true }); }
            catch { MessageBox.Show("It was not started (administrator permission was not given).", "PC Care"); }
        }
        void FindPrinter()
        {
            List<string> found = null;
            Busy(delegate { found = Checks.ScanPrinters(); });
            if (found == null || found.Count == 0)
            {
                MessageBox.Show("No printer answered on your Wi-Fi.\n\nOn the printer, check it is switched on and connected to the same Wi-Fi as this computer (printer menu > Network > WLAN). Most printers use 2.4 GHz only. Run the printer's Wi-Fi Setup Wizard if needed, then press 'Find my printer' again.", "PC Care", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string ip = found[0].Split('|')[0];
            string list = string.Join("\n", found.Select(x => "  " + x.Replace("|", "  ")));
            string target = null; bool targetOffline = false;
            try
            {
                using (var s = new System.Management.ManagementObjectSearcher("SELECT Name, PortName, DriverName, WorkOffline, ExtendedPrinterStatus, DetectedErrorState FROM Win32_Printer"))
                    foreach (System.Management.ManagementBaseObject o in s.Get())
                    {
                        string port = Convert.ToString(o["PortName"]), drv = Convert.ToString(o["DriverName"]);
                        if (!Checks.IsRealPrinter(port, drv) || port.StartsWith("USB", StringComparison.OrdinalIgnoreCase)) continue;
                        bool off = Convert.ToString(o["ExtendedPrinterStatus"]) == "7" || Convert.ToString(o["DetectedErrorState"]) == "9" || Convert.ToString(o["WorkOffline"]) == "True";
                        if (target == null || (off && !targetOffline)) { target = Convert.ToString(o["Name"]); targetOffline = off; }
                    }
            }
            catch { }
            if (target == null) { MessageBox.Show("Printer found:\n" + list + "\n\nAdd it with Printers > Add device.", "PC Care"); Open("ms-settings:printers"); return; }
            if (MessageBox.Show("Printer found on your Wi-Fi:\n" + list + "\n\nLink '" + target + "' to " + ip + " ?\n\nThis replaces its automatic link with a fixed network address, so it stops showing Offline. Windows asks for administrator permission. Nothing else changes.", "PC Care", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            string pn = target.Replace("'", "''");
            string cmd = "$n='IP_" + ip + "'; if (-not (Get-PrinterPort -Name $n -EA SilentlyContinue)) { Add-PrinterPort -Name $n -PrinterHostAddress '" + ip + "' }; Set-Printer -Name '" + pn + "' -PortName $n; 'Done - the printer is now linked to " + ip + ". You can close this window and print.'";
            try { Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -NoExit -Command \"" + cmd.Replace("\"", "\\\"") + "\"") { Verb = "runas", UseShellExecute = true }); }
            catch { MessageBox.Show("Not changed (administrator permission was not given).", "PC Care"); }
        }
        void BuildExtraChecks()
        {
            BuildCheckTab("Audio", "Sound", Checks.Audio,
                Btn("Play test sound", delegate
                {
                    try { new System.Media.SoundPlayer(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Media\Windows Notify System Generic.wav")).PlaySync(); new System.Media.SoundPlayer(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Media\Windows Background.wav")).Play();
                          MessageBox.Show("Did you hear two sounds?\n\nIf not: check the volume (speaker icon near the clock) and that the right speaker or headphones are chosen in 'Sound settings'.", "PC Care"); }
                    catch { MessageBox.Show("The test sound could not play - press \"Fix sound\".", "PC Care"); }
                }),
                Btn("Sound settings", delegate { Open("ms-settings:sound"); }),
                Btn("Microphone settings", delegate { Open("ms-settings:privacy-microphone"); }),
                Btn("Fix sound (restart audio)", delegate { RunAdmin("This restarts the Windows audio service, which fixes most cases of no sound or a stuck microphone.", "Restart-Service AudioEndpointBuilder -Force; Start-Service Audiosrv; 'Done - the audio service was restarted. You can close this window.'"); }),
                Btn("Troubleshooters", delegate { Open("ms-settings:troubleshoot"); }));
            BuildCheckTab("Battery", "Battery", Checks.Battery,
                Btn("Battery report", delegate
                {
                    Busy(delegate
                    {
                        string outFile = Path.Combine(App.ReportDir, "Battery-report-" + DateTime.Now.ToString("yyyy-MM-dd_HHmm", App.Inv) + ".html");
                        using (Process p = Process.Start(new ProcessStartInfo("powercfg.exe", "/batteryreport /output \"" + outFile + "\"") { UseShellExecute = false, CreateNoWindow = true })) p.WaitForExit(30000);
                        if (File.Exists(outFile)) Process.Start(outFile);
                    });
                }),
                Btn("Power && battery settings", delegate { Open("ms-settings:batterysaver"); }),
                Btn("Power button settings", delegate { Open("control.exe", "/name Microsoft.PowerOptions /page pageGlobalSettings"); }));
            BuildCheckTab("Security & AI safety", "Security", Checks.Security,
                Btn("Windows Security", delegate { Open("windowsdefender:"); }),
                Btn("Firewall", delegate { Open("windowsdefender://network"); }),
                Btn("App && browser protection", delegate { Open("windowsdefender://appbrowser"); }),
                Btn("Camera && mic privacy", delegate { Open("ms-settings:privacy-webcam"); }),
                Btn("Check a website", delegate { MessageBox.Show("Google's Safe Browsing check opens in your browser. Paste the web address you are unsure about to see if it is known to be dangerous.", "PC Care"); Open("https://transparencyreport.google.com/safe-browsing/search"); }),
                Btn("Was my email leaked?", delegate { MessageBox.Show("'Have I Been Pwned' opens in your browser. Type your email address to see if it appeared in a known data breach. If it did, change that password and turn on 2-step verification.", "PC Care"); Open("https://haveibeenpwned.com/"); }));
            BuildCheckTab("Wi-Fi & printer", "Wi-Fi and printing", Checks.NetFix,
                Btn("Find my printer", delegate { FindPrinter(); }),
                Btn("Fix Wi-Fi connection", delegate { RunAdmin("This refreshes your Wi-Fi connection: it clears old internet address records and asks the router for a fresh address. Wi-Fi drops for a few seconds. Nothing is deleted.", "ipconfig /flushdns; ipconfig /release; ipconfig /renew; 'Done - the Wi-Fi connection was refreshed. You can close this window.'"); }),
                Btn("Fix printing (restart)", delegate { RunAdmin("This restarts the Windows printing service, which clears most \"stuck\" print jobs and offline errors. Documents waiting to print are kept.", "Restart-Service Spooler -Force; 'Done - the printing service was restarted. You can close this window.'"); }),
                Btn("Printers", delegate { Open("ms-settings:printers"); }),
                Btn("Wi-Fi settings", delegate { Open("ms-settings:network-wifi"); }),
                Btn("Network reset", delegate { MessageBox.Show("Last resort only. Network reset removes and reinstalls the network adapters and forgets saved Wi-Fi passwords; the computer then restarts. Use it only if 'Fix Wi-Fi connection' did not help.", "PC Care"); Open("ms-settings:network-advancedsettings"); }),
                Btn("Troubleshooters", delegate { Open("ms-settings:troubleshoot"); }));
            BuildCheckTab("System", "Windows", delegate { return Checks.SystemCheck(live); },
                Btn("Repair Windows files", delegate { RunAdmin("This checks Windows' own files and repairs damaged ones (SFC, then DISM). It takes 15-30 minutes; you can keep working.", "sfc /scannow; DISM /Online /Cleanup-Image /RestoreHealth; 'Finished. Restart the computer if anything was repaired. You can close this window.'"); }),
                Btn("Check disk", delegate { RunAdmin("This checks the C: drive for file-system errors while Windows runs (read-only scan, a few minutes).", "chkdsk C: /scan; 'Finished. You can close this window.'"); }),
                Btn("Reliability history", delegate { Open("perfmon.exe", "/rel"); }),
                Btn("Windows Update", delegate { Open("ms-settings:windowsupdate"); }),
                Btn("Troubleshooters", delegate { Open("ms-settings:troubleshoot"); }));
        }

        // ---------- Uninstall
        void BuildUninstall()
        {
            tUn = NewTab("Uninstall");
            lvUn = NewList("Program", 290, "Publisher", 170, "Size MB", 75, "Installed", 95, "Type", 85, "Note", 230);
            lvUn.MultiSelect = false;
            lvUn.ColumnClick += (s, e) =>
            {
                string prop = new[] { "Name", "Publisher", "SizeMB", "Installed", "Type", "Note" }[e.Column];
                if (unSort == prop) unDesc = !unDesc; else { unSort = prop; unDesc = prop == "SizeMB" || prop == "Installed"; }
                ShowPrograms();
            };
            FlowLayoutPanel top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding((int)(2 * S)) };
            txtSearch = new TextBox { Width = (int)(260 * S), Margin = new Padding((int)(4 * S), (int)(6 * S), (int)(4 * S), (int)(4 * S)) };
            txtSearch.TextChanged += delegate { ShowPrograms(); };
            top.Controls.Add(new Label { Text = "Search:", AutoSize = true, Margin = new Padding((int)(4 * S), (int)(9 * S), 0, 0) });
            top.Controls.Add(txtSearch);
            top.Controls.Add(new Label { Text = "Only remove programs you recognise. Click a column title to sort (e.g. by size or date).", AutoSize = true, Margin = new Padding((int)(10 * S), (int)(9 * S), 0, 0) });
            Layout3(tUn, lvUn, top, BottomBar(Btn("Uninstall selected", OnUninstall), Btn("Refresh", delegate { Busy(LoadPrograms); }),
                Btn("Open Windows Installed apps", delegate { Process.Start("ms-settings:appsfeatures"); })));
        }

        void LoadPrograms() { programs = Programs.List(Store.Load()); ShowPrograms(); loadedUn = true; }

        void ShowPrograms()
        {
            string q = txtSearch.Text.Trim();
            IEnumerable<ProgramInfo> list = programs.Where(p => q == "" || p.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 || p.Publisher.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
            Func<ProgramInfo, object> key;
            switch (unSort) { case "Publisher": key = p => p.Publisher; break; case "SizeMB": key = p => p.SizeMB; break; case "Installed": key = p => p.Installed; break; case "Type": key = p => p.Type; break; case "Note": key = p => p.Note; break; default: key = p => p.Name; break; }
            list = unDesc ? list.OrderByDescending(key) : list.OrderBy(key);
            lvUn.BeginUpdate(); lvUn.Items.Clear();
            foreach (ProgramInfo p in list)
                lvUn.Items.Add(new ListViewItem(new[] { p.Name, p.Publisher, p.SizeMB > 0 ? p.SizeMB.ToString() : "", p.Installed, p.Type, p.Note }) { Tag = p, ForeColor = p.Note != "" ? Grey : SystemColors.WindowText });
            lvUn.EndUpdate();
        }

        void OnUninstall(object sender, EventArgs e)
        {
            if (lvUn.SelectedItems.Count == 0) { MessageBox.Show("Select a program in the list first.", "PC Care"); return; }
            ProgramInfo p = (ProgramInfo)lvUn.SelectedItems[0].Tag;
            if (p.Type == "Store app")
            {
                MessageBox.Show("'" + p.Name + "' is a Microsoft Store app. Windows Settings will open: type its name in the search box, click the three dots next to it and choose Uninstall.", "PC Care");
                Programs.Uninstall(p); return;
            }
            string warn = p.Note != "" ? "\n\nNOTE: " + p.Note + ". Are you sure?" : "";
            if (!Ask("Uninstall '" + p.Name + "'?" + warn + "\n\nThe program's own uninstaller will open - follow its steps. Windows may ask for permission.", MessageBoxIcon.Warning)) return;
            try { Programs.Uninstall(p); MessageBox.Show("When the uninstaller has finished, press Refresh.", "PC Care"); }
            catch (Exception ex) { MessageBox.Show("Could not start the uninstaller: " + ex.Message + "\n\nTry \"Open Windows Installed apps\" instead.", "PC Care"); }
        }

        // ---------- Network
        void BuildNetwork()
        {
            tNet = NewTab("Network");
            lvNet = NewList("When", 160, "Down Mbps", 95, "Up Mbps", 85, "Ping ms", 75, "Lookup ms", 85, "Website ms", 95, "Servers", 230);
            TableLayoutPanel top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new Padding((int)(4 * S)) };
            top.Controls.Add(new Label { Text = "Tests download (two servers), upload, delay (ping), website name lookup and how fast real websites answer. Takes about a minute.", AutoSize = true });
            btnNet = Btn("Run speed test", OnNetTest); btnNet.Font = big;
            top.Controls.Add(btnNet);
            lblNetRes = new Label { AutoSize = true, Font = big, Margin = new Padding(0, (int)(6 * S), 0, (int)(10 * S)) };
            top.Controls.Add(lblNetRes);
            Layout3(tNet, lvNet, top);
            netWorker = new BackgroundWorker();
            netWorker.DoWork += (s, e) => { e.Result = NetTest.RunAll(); };
            netWorker.RunWorkerCompleted += OnNetDone;
        }
        void LoadNet()
        {
            lvNet.BeginUpdate(); lvNet.Items.Clear();
            foreach (NetResult n in Enumerable.Reverse(NetTest.Load()).Take(30))
                lvNet.Items.Add(new ListViewItem(new[] { n.Time.ToString("ddd d MMM HH:mm", App.Inv), n.Down.HasValue ? n.Down.Value.ToString(App.Inv) : "", n.Up.HasValue ? n.Up.Value.ToString(App.Inv) : "", n.Ping.ToString(), n.Dns.ToString(), n.Site.ToString(), n.Servers }));
            lvNet.EndUpdate();
        }
        void OnNetTest(object sender, EventArgs e)
        {
            if (netWorker.IsBusy) return;
            btnNet.Enabled = false; lblNetRes.Text = "Testing... about a minute. You can keep using the computer.";
            netWorker.RunWorkerAsync();
        }
        void OnNetDone(object sender, RunWorkerCompletedEventArgs e)
        {
            btnNet.Enabled = true;
            if (e.Error != null || e.Result == null) { lblNetRes.Text = "Test failed: " + (e.Error != null ? e.Error.Message : "no result"); return; }
            NetResult r = (NetResult)e.Result;
            try { NetTest.Save(r); } catch { }
            string v = !r.Down.HasValue ? "Could not measure - is the internet connected?" : r.Down.Value < 10 ? "VERY SLOW - see Report & Tips." : r.Down.Value < 25 ? "Slow" : r.Down.Value < 100 ? "OK" : "Fast";
            lblNetRes.Text = "Download " + (r.Down.HasValue ? r.Down.Value.ToString(App.Inv) : "-") + " Mbps    Upload " + (r.Up.HasValue ? r.Up.Value.ToString(App.Inv) : "-") + " Mbps\nPing " + r.Ping + " ms    Name lookup " + r.Dns + " ms    Websites answer in " + r.Site + " ms\n" + v;
            LoadNet();
        }

        // ---------- Internet monitor page
        ListView lvMon; Label lblMonLast; Button btnMonNow; BackgroundWorker monWorker;
        DateTime lastMon = DateTime.Now.AddMinutes(-28), monAlertAt = DateTime.MinValue;
        void BuildMonitor()
        {
            tMon = NewTab("Internet monitor");
            lvMon = NewList("When", 150, "Connection", 170, "Down Mbps", 90, "Router ms", 80, "Google ms", 85, "Look-up ms", 85, "Result", 330);
            TableLayoutPanel top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new Padding((int)(4 * S)) };
            top.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size((int)(900 * S), 0), Text = "Every 30 minutes PC Care quietly tests your internet: download speed (25 MB), the router, Google (8.8.8.8) and website name look-up, and notes whether you are on a cable (Ethernet) or Wi-Fi. It warns you near the clock when the internet is slow. It only reads and tests - it never changes your network settings." });
            chkMon = new CheckBox { Text = "Monitor my internet every 30 minutes and warn me when it is slow (uses about 1.2 GB of data a day)", Checked = set.NetMonitor, AutoSize = true, Margin = new Padding(0, (int)(8 * S), 0, 0) };
            chkMon.CheckedChanged += delegate { if (set.NetMonitor != chkMon.Checked) { set.NetMonitor = chkMon.Checked; if (chkMonSet != null) chkMonSet.Checked = chkMon.Checked; try { set.Save(); } catch { } LoadMon(); } };
            top.Controls.Add(chkMon);
            lblMonLast = new Label { AutoSize = true, Font = big, Margin = new Padding(0, (int)(8 * S), 0, (int)(10 * S)) };
            top.Controls.Add(lblMonLast);
            btnMonNow = Btn("Test now", delegate { StartMon(); });
            FlowLayoutPanel bar = BottomBar(btnMonNow,
                Btn("Open log files", delegate { Process.Start("explorer.exe", "\"" + App.DataDir + "\""); }),
                Btn("Warnings history", delegate
                {
                    var a = Monitor.Alerts(40);
                    MessageBox.Show(a.Count == 0 ? "No warnings yet." : string.Join("\n", a.Select(x => { DateTime t; return (DateTime.TryParse(x[0], App.Inv, DateTimeStyles.None, out t) ? t.ToString("ddd d MMM HH:mm", App.Inv) : x[0]) + "  [" + x[1] + "]  " + x[2]; })), "PC Care - recent warnings");
                }));
            Layout3(tMon, lvMon, top, bar);
            monWorker = new BackgroundWorker();
            monWorker.DoWork += (s, e) => { e.Result = Monitor.Run(); };
            monWorker.RunWorkerCompleted += OnMonDone;
            var last = Monitor.Load(1).LastOrDefault(); if (last != null) lastMon = last.Time;
        }
        void StartMon()
        {
            if (monWorker.IsBusy) return;
            lastMon = DateTime.Now; btnMonNow.Enabled = false;
            lblMonLast.Text = "Testing your internet... (about 30 seconds)"; lblMonLast.ForeColor = Grey;
            monWorker.RunWorkerAsync();
        }
        void LoadMon()
        {
            List<MonResult> rows = Monitor.Load(7);
            lvMon.BeginUpdate(); lvMon.Items.Clear();
            foreach (MonResult n in Enumerable.Reverse(rows).Take(200))
            {
                ListViewItem it = new ListViewItem(new[] { n.Time.ToString("ddd d MMM HH:mm", App.Inv), n.Connection + (n.Network != "" ? " (" + n.Network + ")" : ""), n.Down.HasValue ? n.Down.Value.ToString(App.Inv) : "", n.RouterMs.HasValue ? n.RouterMs.ToString() : "", n.GoogleMs.HasValue ? n.GoogleMs.ToString() : "", n.DnsMs.HasValue ? n.DnsMs.ToString() : "", n.Result });
                if (n.Result != "OK") it.ForeColor = Red;
                lvMon.Items.Add(it);
            }
            lvMon.EndUpdate();
            if (monWorker.IsBusy) return;
            if (rows.Count == 0) { lblMonLast.Text = set.NetMonitor ? "No tests yet - the first one runs in a few minutes, or press Test now." : "Monitoring is off. Tick the box above, or press Test now."; lblMonLast.ForeColor = Grey; return; }
            MonResult lastRow = rows[rows.Count - 1];
            var ok = rows.Where(x => x.Down.HasValue).ToList();
            string avg = ok.Count > 0 ? Math.Round(ok.Average(x => x.Down.Value), 1).ToString(App.Inv) : "-";
            lblMonLast.Text = "Last test " + lastRow.Time.ToString("HH:mm", App.Inv) + ": " + (lastRow.Down.HasValue ? lastRow.Down.Value.ToString(App.Inv) + " Mbps" : "no internet") + " on " + lastRow.Connection + " - " + lastRow.Result +
                "\n7-day average " + avg + " Mbps   |   " + rows.Count + " tests, " + rows.Count(x => x.Result != "OK") + " with a problem";
            lblMonLast.ForeColor = lastRow.Result == "OK" ? Green : Red;
        }
        void OnMonDone(object sender, RunWorkerCompletedEventArgs e)
        {
            btnMonNow.Enabled = true;
            if (e.Error != null || e.Result == null) { lblMonLast.Text = "Test failed: " + (e.Error != null ? e.Error.Message : "no result"); return; }
            MonResult r = (MonResult)e.Result;
            var hist = Monitor.Load(7).Where(x => x.Down.HasValue).ToList();
            double? avg = hist.Count >= 3 ? (double?)hist.Average(x => x.Down.Value) : null;
            List<string> issues = new List<string>(); bool speedIssue = false;
            if (!r.Down.HasValue) { issues.Add(r.Connection == "None" ? "No network connection" : "Internet not working (download failed)"); speedIssue = true; }
            else if (r.Down.Value < set.NetMinMbps) { issues.Add("Slow: " + r.Down.Value.ToString(App.Inv) + " Mbps (below " + set.NetMinMbps + ")"); speedIssue = true; }
            else if (avg.HasValue && r.Down.Value < avg.Value / 2) { issues.Add("Slow: " + r.Down.Value.ToString(App.Inv) + " Mbps (under half the 7-day average of " + Math.Round(avg.Value) + ")"); speedIssue = true; }
            if (r.DnsMs.HasValue && r.DnsMs.Value > 500) issues.Add("Website look-up slow: " + r.DnsMs + " ms");
            r.Result = issues.Count > 0 ? string.Join("; ", issues) : "OK";
            try { Monitor.Save(r); } catch { }
            if (issues.Count > 0)
            {
                Monitor.Alert("Internet", r.Connection + ": " + r.Result);
                if ((DateTime.Now - monAlertAt).TotalHours >= 2)
                {
                    monAlertAt = DateTime.Now;
                    string msg = speedIssue && r.Connection == "Ethernet" ? set.EthernetTip
                               : speedIssue && r.Connection == "Wi-Fi" ? "Wi-Fi is slow. Move closer to the router, or restart the router (off for 30 seconds, then on)."
                               : speedIssue ? "Check that you are connected to Wi-Fi or a cable."
                               : "Websites are slow to look up. Restart the router (off for 30 seconds, then on).";
                    string text = r.Result + ". " + msg; if (text.Length > 250) text = text.Substring(0, 250);
                    tray.ShowBalloonTip(10000, "PC Care: internet problem", text, ToolTipIcon.Warning);
                }
            }
            else monAlertAt = DateTime.MinValue;   // warn again as soon as it goes wrong next time
            LoadMon();
        }

        // ---------- performance alerts: processor, memory and disk space that stay in trouble
        int perfCpu, perfRam; DateTime cpuAt = DateTime.MinValue, ramAt = DateTime.MinValue, diskAt = DateTime.MinValue;
        void PerfWatch()
        {
            if (!set.PerfAlerts) return;
            DateTime now = DateTime.Now;
            perfCpu = live.Cpu >= 90 ? perfCpu + 1 : 0;
            perfRam = live.Ram >= 92 ? perfRam + 1 : 0;
            if (perfCpu >= 5 && (now - cpuAt).TotalHours >= 2)
            {
                cpuAt = now; string top = "";
                try
                {
                    using (var q = new System.Management.ManagementObjectSearcher("SELECT Name, PercentProcessorTime FROM Win32_PerfFormattedData_PerfProc_Process"))
                        top = q.Get().Cast<System.Management.ManagementBaseObject>().Where(o => (string)o["Name"] != "_Total" && (string)o["Name"] != "Idle")
                               .OrderByDescending(o => Convert.ToUInt64(o["PercentProcessorTime"])).Select(o => Regex.Replace((string)o["Name"], "#\\d+$", "")).FirstOrDefault() ?? "";
                }
                catch { }
                string m = "The processor has been over 90% busy for 5 minutes" + (top != "" ? " (busiest: " + top + ")" : "") + ". Close programs you are not using.";
                Monitor.Alert("Processor", m); tray.ShowBalloonTip(8000, "PC Care: computer is very busy", m, ToolTipIcon.Warning);
            }
            if (perfRam >= 10 && (now - ramAt).TotalHours >= 2)
            {
                ramAt = now; var top = Apps.List().FirstOrDefault();
                string m = "Memory has been over 92% full for 10 minutes" + (top != null ? " (biggest: " + top.Name + ", " + top.MB + " MB)" : "") + ". Close programs or browser tabs you are not using.";
                Monitor.Alert("Memory", m); tray.ShowBalloonTip(8000, "PC Care: memory is full", m, ToolTipIcon.Warning);
            }
            if (tick % 900 < 30 && live.DiskTotalGB > 0 && (double)live.DiskFreeGB / live.DiskTotalGB < 0.1 && (now - diskAt).TotalHours >= 24)
            {
                diskAt = now;
                string m = "Only " + live.DiskFreeGB + " GB of disk space is left. Windows slows down when the disk is nearly full - empty the Recycle Bin and remove large files you do not need.";
                Monitor.Alert("Disk", m); tray.ShowBalloonTip(8000, "PC Care: disk is nearly full", m, ToolTipIcon.Warning);
            }
        }

        // ---------- Report & Tips
        void BuildReport()
        {
            tRep = NewTab("Report & Tips");
            txtTips = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = SystemColors.Window };
            FlowLayoutPanel top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
            top.Controls.Add(Btn("Create snapshot report", OnReport));
            top.Controls.Add(Btn("Open reports folder", delegate { Process.Start("explorer.exe", "\"" + App.ReportDir + "\""); }));
            top.Controls.Add(Btn("Refresh tips", delegate { Busy(LoadTips); }));
            top.Controls.Add(Btn("Power button settings", delegate { Process.Start("control.exe", "/name Microsoft.PowerOptions /page pageGlobalSettings"); }));
            top.Controls.Add(Btn("Chrome graphics setting", delegate
            {
                string chromeExe = Advice.ChromePath();
                if (chromeExe == null) MessageBox.Show("Google Chrome is not installed on this computer.", "PC Care");
                // Never start Chrome from an elevated PC Care: the browser would run as administrator, and a per-user
                // (HKCU) Chrome path can be changed by any program running without admin rights
                else if (App.IsAdmin) MessageBox.Show("PC Care is running as administrator, so it will not open Chrome for you.\n\nOpen Chrome yourself, type chrome://settings/system in the address bar and press Enter.", "PC Care");
                else Open(chromeExe, "chrome://settings/system");
            }));
            top.Controls.Add(Btn("Windows graphics settings", delegate { Open("ms-settings:display-advancedgraphics"); }));
            Layout3(tRep, txtTips, top);
        }
        void LoadTips()
        {
            txtTips.Clear();
            foreach (Tip t in Advice.Get(live))
            {
                txtTips.SelectionFont = bold;
                txtTips.SelectionColor = t.Level == "High" ? Red : t.Level == "Medium" ? Amber : Color.FromArgb(37, 99, 235);
                txtTips.AppendText("[" + t.Level + "]  " + t.Title + "\n");
                txtTips.SelectionFont = Font; txtTips.SelectionColor = SystemColors.WindowText;
                txtTips.AppendText(t.Detail + "\n\n");
            }
        }
        void OnReport(object sender, EventArgs e) { Busy(delegate { Process.Start(Advice.Report(live)); }); }

        void OnTabChanged(object sender, EventArgs e)
        {
            TabPage t = tabs.SelectedTab;
            if (t == tStart && !loadedStart) Busy(LoadStartup);
            else if (t == tRun) Busy(LoadRunning);
            else if (t == tMem) Busy(LoadMemory);
            else if (t == tPc && lvPc.Items.Count == 0) Busy(LoadPc);
            else if (t == tGfx) Busy(LoadGraphics);
            else if (t == tBios) Busy(LoadBios);
            else if (checkTabs.Any(x => x.Tab == t)) { CheckTab c = checkTabs.First(x => x.Tab == t); Busy(delegate { LoadCheck(c); }); }
            else if (t == tUn && !loadedUn) { lvUn.Items.Clear(); lvUn.Items.Add("Loading the list of installed programs..."); lvUn.Refresh(); Busy(LoadPrograms); }
            else if (t == tNet) LoadNet();
            else if (t == tMon) LoadMon();
            else if (t == tRep && txtTips.TextLength == 0) Busy(LoadTips);
        }
    }
}

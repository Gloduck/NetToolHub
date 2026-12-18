using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.IO;
using Microsoft.VisualBasic.ApplicationServices;

class Probe
{
    [DllImport("iphlpapi.dll")]
    static extern uint GetExtendedTcpTable(
        IntPtr data, ref int length, bool sort, int family, int table, uint reserved);

    public static List<IPAddress> Targets()
    {
        var ids = new HashSet<int>();
        int session = Process.GetCurrentProcess().SessionId;

        foreach (string name in new[] { "chrome", "msedge", "firefox", "brave" })
            foreach (var p in Process.GetProcessesByName(name))
                using (p)
                {
                    try
                    {
                        if (p.SessionId == session)
                            ids.Add(p.Id);
                    }
                    catch (InvalidOperationException) { }
                }

        var result = new List<IPAddress>();
        if (ids.Count == 0)
            return result;

        int size = 0;
        uint rc = GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 5, 0);
        for (int attempt = 0; rc == 122 && attempt < 4; attempt++)
        {
            IntPtr buf = Marshal.AllocHGlobal(size);
            try
            {
                rc = GetExtendedTcpTable(buf, ref size, false, 2, 5, 0);
                if (rc != 0)
                    continue;

                int count = Marshal.ReadInt32(buf);
                var found = new List<KeyValuePair<int, IPAddress>>();
                // IPv4 OWNER_PID 表中每行六个 DWORD；端口以网络字节序保存。
                for (int i = 0; i < count; i++)
                {
                    var r = IntPtr.Add(buf, 4 + 24 * i);
                    int state = Marshal.ReadInt32(r);
                    if ((state != 3 && state != 5)
                        || !ids.Contains(Marshal.ReadInt32(r, 20))
                        || Marshal.ReadByte(r, 16) != 1
                        || Marshal.ReadByte(r, 17) != 187)
                        continue;

                    var ip = new IPAddress(BitConverter.GetBytes(Marshal.ReadInt32(r, 12)));
                    if (!IPAddress.IsLoopback(ip))
                        found.Add(new KeyValuePair<int, IPAddress>(state, ip));
                }

                return found.OrderBy(x => x.Key)
                    .Select(x => x.Value)
                    .Distinct()
                    .ToList();
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }

        throw new System.ComponentModel.Win32Exception((int)rc);
    }

    // Windows MIB_IPPATH_ROW：SOCKADDR_INET 占 28 字节，接口 LUID 按 8 字节对齐。
    [StructLayout(LayoutKind.Explicit, Size = 28)]
    struct Address { [FieldOffset(4)] public uint Ip; }

    [StructLayout(LayoutKind.Sequential)]
    struct PathRow
    {
        public Address Source, Destination;
        public ulong Luid;
        public uint Index;
        public Address Hop;
        public uint Mtu, Mean, Deviation, Last;
        public byte Reachable;
        public ulong Transmit, Receive;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PathTable { public uint Count; public PathRow First; }

    [DllImport("iphlpapi.dll")]
    static extern uint GetIpPathTable(ushort family, out IntPtr table);
    [DllImport("iphlpapi.dll")]
    static extern void FreeMibTable(IntPtr table);
    [DllImport("iphlpapi.dll")]
    static extern uint GetBestInterface(uint address, out uint index);

    static ulong Key(uint index, uint ip) { return ((ulong)index << 32) | ip; }

    public static Dictionary<ulong, uint> Snapshot()
    {
        IntPtr table;
        uint rc = GetIpPathTable(2, out table);
        if (rc != 0) throw new System.ComponentModel.Win32Exception((int)rc);
        try
        {
            var result = new Dictionary<ulong, uint>();
            int count = Marshal.ReadInt32(table);
            int start = Marshal.OffsetOf(typeof(PathTable), "First").ToInt32();
            int stride = Marshal.SizeOf(typeof(PathRow));
            for (int i = 0; i < count; i++)
            {
                var ptr = IntPtr.Add(table, start + stride * i);
                var row = (PathRow)Marshal.PtrToStructure(ptr, typeof(PathRow));
                ulong key = Key(row.Index, row.Destination.Ip);
                uint old;
                result[key] = result.TryGetValue(key, out old) && old != row.Mtu ? 0 : row.Mtu;
            }
            return result;
        }
        finally { FreeMibTable(table); }
    }

    class PathState
    {
        public IPAddress Ip;
        public ulong Key;
        public long Seen;
        public uint Mtu;
    }

    static readonly Stopwatch clock = Stopwatch.StartNew();
    static readonly Dictionary<ulong, PathState> known = new Dictionary<ulong, PathState>();
    static readonly Dictionary<ulong, long> lastProbe = new Dictionary<ulong, long>();
    static HashSet<ulong> previous = new HashSet<ulong>();
    static int generation, lastGeneration;

    static Probe()
    {
        NetworkChange.NetworkAddressChanged += (s, e) => System.Threading.Interlocked.Increment(ref generation);
    }

    static string Show(uint mtu) { return mtu == 0 ? "无明确记录" : mtu.ToString(); }

    public static readonly string ConfigPath = Path.Combine(Application.StartupPath, "BrowserPathMtu.json");
    static readonly System.Web.Script.Serialization.JavaScriptSerializer json = new System.Web.Script.Serialization.JavaScriptSerializer();
    public static string[] ReadTargets()
    {
        return File.Exists(ConfigPath) ? json.Deserialize<string[]>(File.ReadAllText(ConfigPath)) : new string[0];
    }

    public static void SaveTargets(string[] entries)
    {
        foreach (string entry in entries)
        {
            var kind = Uri.CheckHostName(entry);
            if (kind != UriHostNameType.IPv4 && kind != UriHostNameType.Dns)
                throw new ArgumentException("请输入 IPv4 或域名：" + entry);
        }
        File.WriteAllText(ConfigPath, json.Serialize(entries));
    }

    static string[] cachedNames;
    static long resolveAfter;
    static readonly Dictionary<IPAddress, string> pinned = new Dictionary<IPAddress, string>();
    static readonly List<string> notices = new List<string>();

    static void ResolveTargets(string[] names, long now, bool manual)
    {
        if (!manual && now < resolveAfter && cachedNames != null && names.SequenceEqual(cachedNames)) return;
        cachedNames = names;
        resolveAfter = now + 60000;
        pinned.Clear();
        notices.Clear();
        foreach (string name in names)
        {
            IPAddress literal;
            try
            {
                bool found = false;
                foreach (var ip in IPAddress.TryParse(name, out literal) ? new[] { literal } : Dns.GetHostAddresses(name))
                {
                    var bytes = ip.GetAddressBytes();
                    if (bytes.Length != 4 || IPAddress.IsLoopback(ip) || bytes[0] == 0 || bytes[0] >= 224
                        || (bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19))) continue;
                    pinned[ip] = name;
                    found = true;
                }
                if (!found) notices.Add(name + "：没有可探测的 IPv4（已跳过回环或保留地址）");
            }
            catch (System.Net.Sockets.SocketException ex) { notices.Add(name + "：" + ex.Message); }
        }
    }

    public static string Run(bool manual, string[] names)
    {
        int version = System.Threading.Volatile.Read(ref generation);
        if (version != lastGeneration)
        {
            known.Clear();
            previous.Clear();
            lastProbe.Clear();
            lastGeneration = version;
        }
        long now = clock.ElapsedMilliseconds;
        foreach (var key in known.Where(x => now - x.Value.Seen >= 1800000).Select(x => x.Key).ToArray())
            known.Remove(key);

        var active = new HashSet<IPAddress>(Targets());
        ResolveTargets(names, now, manual);
        active.UnionWith(pinned.Keys);
        var before = Snapshot();
        var current = new HashSet<ulong>();
        var candidates = new List<PathState>();
        var reason = new Dictionary<ulong, string>();
        foreach (var ip in active.Concat(known.Values.Select(p => p.Ip)).Distinct())
        {
            uint addr = BitConverter.ToUInt32(ip.GetAddressBytes(), 0), index;
            if (GetBestInterface(addr, out index) != 0) continue;
            ulong key = Key(index, addr);
            PathState p;
            bool learned = known.TryGetValue(key, out p);
            bool live = active.Contains(ip);
            if (!live && (!learned || manual)) continue;
            if (!learned) p = new PathState { Ip = ip, Key = key };
            if (live)
            {
                current.Add(key);
                p.Seen = now;
            }
            uint mtu;
            before.TryGetValue(key, out mtu);
            long last;
            bool attempted = lastProbe.TryGetValue(key, out last);
            if (!manual)
            {
                if (attempted && now - last < 60000) continue;
                if (learned && mtu > 0 && mtu <= p.Mtu) continue;
                if (pinned.ContainsKey(ip))
                {
                    if (mtu > 0 && mtu < 1500) continue;
                }
                else if (!learned && attempted && previous.Contains(key)) continue;
            }
            reason[key] = manual ? "手动" : learned ? "缓存缺失或升高" : "新连接";
            if (pinned.ContainsKey(ip)) reason[key] = (manual ? "手动" : "自动") + " 固定目标";
            candidates.Add(p);
        }
        var batch = candidates.Where(p => pinned.ContainsKey(p.Ip)).Concat(candidates.Where(p => !pinned.ContainsKey(p.Ip)).OrderBy(p => previous.Contains(p.Key) ? 1 : 0)
            .Take(manual ? int.MaxValue : 8)).ToList();
        previous = current;
        foreach (var key in lastProbe.Where(x => !current.Contains(x.Key) && now - x.Value >= 60000).Select(x => x.Key).ToArray())
            lastProbe.Remove(key);
        if (batch.Count == 0) return manual ? (notices.Count == 0 ? "没有可探测的目标。" : string.Join(Environment.NewLine, notices)) : null;

        var large = new string[batch.Count];
        var small = new string[batch.Count];
        Parallel.For(0, batch.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            using (var ping = new Ping())
            {
                large[i] = Send(ping, batch[i].Ip, 1472);
                small[i] = Send(ping, batch[i].Ip, 1464);
            }
        });
        var after = Snapshot();
        var lines = new List<string>(notices);
        for (int i = 0; i < batch.Count; i++)
        {
            var p = batch[i];
            uint a, b;
            before.TryGetValue(p.Key, out a);
            after.TryGetValue(p.Key, out b);
            lastProbe[p.Key] = clock.ElapsedMilliseconds;
            if (large[i] == "需要分片" && b > 0 && b < 1500)
            {
                p.Mtu = b;
                if (!known.ContainsKey(p.Key) && known.Count >= 128)
                    known.Remove(known.OrderBy(x => x.Value.Seen).First().Key);
                known[p.Key] = p;
            }
            lines.Add(string.Format("{0} {1}  {2} → {3}；1500: {4}，1492: {5}",
                reason[p.Key], p.Ip, Show(a), Show(b), large[i], small[i]));
        }
        return string.Join(Environment.NewLine, lines);
    }

    static string Send(Ping ping, IPAddress ip, int payload)
    {
        try
        {
            var status = ping.Send(ip, 700, new byte[payload], new PingOptions(128, true)).Status;
            switch (status)
            {
                case IPStatus.PacketTooBig: return "需要分片";
                case IPStatus.Success: return "收到回复";
                case IPStatus.TimedOut: return "超时";
                default: return status.ToString();
            }
        }
        catch (PingException ex)
        {
            return ex.GetBaseException().Message;
        }
    }
}

class MainWindow : Form
{
    readonly NotifyIcon tray = new NotifyIcon();
    readonly TextBox status = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };
    readonly CheckBox startup = new CheckBox();
    readonly Button run = new Button();
    readonly Timer timer = new Timer();
    bool busy, quit, loading;
    static readonly string StartupLink = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Startup), "BrowserPathMtuTray.lnk");

    string[] targets = new string[0];

    void EditTargets()
    {
        using (var dialog = new Form { Text = "固定关注目标（每行一个 IPv4 或域名）", ClientSize = new Size(380, 250), StartPosition = FormStartPosition.CenterParent })
        using (var input = new TextBox { Multiline = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Lines = targets })
        using (var save = new Button { Text = "保存", Dock = DockStyle.Bottom })
        {
            dialog.Controls.Add(input);
            dialog.Controls.Add(save);
            save.Click += (s, e) =>
            {
                try
                {
                    var names = input.Lines.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    Probe.SaveTargets(names);
                    targets = names;
                    dialog.Close();
                }
                catch (Exception ex) { MessageBox.Show(dialog, ex.Message); }
            };
            dialog.ShowDialog(this);
        }
    }

    public MainWindow(bool background)
    {
        Text = "浏览器 MTU 助手";
        ClientSize = new Size(480, 322);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        Icon = SystemIcons.Application;

        status.SetBounds(16, 14, 448, 218);
        run.Text = "立即刷新";
        run.FlatStyle = FlatStyle.System;
        run.SetBounds(16, 242, 100, 30);
        run.Click += (s, e) => RefreshPaths(true);
        startup.Text = "开机自启";
        startup.SetBounds(136, 242, 100, 30);
        var edit = new Button { Text = "固定关注目标…" };
        edit.SetBounds(260, 242, 148, 30);
        edit.Click += (s, e) => EditTargets();
        Controls.Add(edit);
        try { targets = Probe.ReadTargets() ?? new string[0]; }
        catch (Exception ex) { status.Text = "固定目标配置读取失败：" + ex.Message; }
        Controls.AddRange(new Control[] { status, run, startup });
        var note = new Label
        {
            Text = "每 5 秒检查连接，按需探测；关闭窗口收起到托盘。",
            AutoSize = true,
            Left = 16,
            Top = 289
        };
        Controls.Add(note);

        startup.Checked = File.Exists(StartupLink);

        startup.CheckedChanged += (s, e) =>
        {
            if (loading)
                return;

            try
            {
                if (startup.Checked)
                {
                    dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
                    dynamic link = shell.CreateShortcut(StartupLink);
                    link.TargetPath = Application.ExecutablePath;
                    link.Arguments = "--tray";
                    link.WorkingDirectory = Application.StartupPath;
                    link.Save();
                }
                else
                {
                    File.Delete(StartupLink);
                }
            }
            catch (Exception ex)
            {
                loading = true;
                startup.Checked = !startup.Checked;
                loading = false;
                MessageBox.Show(ex.Message, Text);
            }
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add("打开面板", null, (s, e) => Restore());
        menu.Items.Add("退出", null, (s, e) =>
        {
            quit = true;
            Close();
        });
        tray.ContextMenuStrip = menu;
        tray.Icon = Icon;
        tray.Text = Text;
        tray.Visible = true;
        tray.DoubleClick += (s, e) => Restore();

        Resize += (s, e) =>
        {
            if (WindowState == FormWindowState.Minimized)
                Hide();
        };
        FormClosing += (s, e) =>
        {
            if (!quit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
            }
        };
        FormClosed += (s, e) =>
        {
            timer.Dispose();
            tray.Dispose();
            menu.Dispose();
        };

        timer.Interval = 5000;
        timer.Tick += (s, e) => RefreshPaths();
        Shown += (s, e) =>
        {
            if (background)
                Hide();
            timer.Start();
            RefreshPaths();
        };
    }

    public void Restore()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    public async void RefreshPaths(bool manual = false)
    {
        if (busy)
            return;

        busy = true;
        run.Enabled = false;
        if (manual) status.Text = "正在探测浏览器连接…";
        try
        {
            string report =
                await Task.Run(() => Probe.Run(manual, targets));
            if (report != null) status.Text = DateTime.Now.ToString("HH:mm:ss") + Environment.NewLine + report;
        }
        catch (Exception ex)
        {
            status.Text = "探测失败：" + ex.Message;
        }
        finally
        {
            busy = false;
            run.Enabled = true;
        }
    }
}

class App : WindowsFormsApplicationBase
{
    App()
    {
        IsSingleInstance = true;
        EnableVisualStyles = true;
    }

    protected override void OnCreateMainForm()
    {
        MainForm = new MainWindow(CommandLineArgs.Contains("--tray"));
    }

    protected override void OnStartupNextInstance(StartupNextInstanceEventArgs e)
    {
        var w = (MainWindow)MainForm;
        w.Restore();
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Contains("--self-test"))
        {
            using (var w = new MainWindow(false))
            {
                Probe.Targets();
                Probe.Snapshot();
                w.Dispose();
            }
            return 0;
        }

        new App().Run(args);
        return 0;
    }
}

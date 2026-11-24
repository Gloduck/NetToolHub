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

    static int next;

    public static string Run(bool manual)
    {
        var ips = Targets();
        if (ips.Count == 0)
            return "未发现浏览器 IPv4 HTTPS 连接，本轮未发包。";

        int total = ips.Count;
        if (!manual && total > 8)
        {
            int start = next % total;
            ips = ips.Skip(start).Concat(ips.Take(start)).Take(8).ToList();
            next = (start + 8) % total;
        }

        var lines = new string[ips.Count];
        Parallel.For(0, ips.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            using (var ping = new Ping())
            {
                lines[i] = ips[i] + "    1500: " + Send(ping, ips[i], 1472)
                    + "    1492: " + Send(ping, ips[i], 1464);
            }
        });
        return string.Format("已探测 {0}/{1} 个目标（IPv4 包长含头部）", ips.Count, total)
            + Environment.NewLine + string.Join(Environment.NewLine, lines);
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
        startup.SetBounds(136, 242, 280, 30);
        Controls.AddRange(new Control[] { status, run, startup });
        var note = new Label
        {
            Text = "运行期间每 5 分钟刷新一次；关闭窗口收起到托盘。",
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

        timer.Interval = 300000;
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
        status.Text = "正在探测浏览器连接…";
        try
        {
            status.Text = DateTime.Now.ToString("HH:mm:ss") + "  "
                + await Task.Run(() => Probe.Run(manual));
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
                w.Dispose();
            }
            return 0;
        }

        new App().Run(args);
        return 0;
    }
}

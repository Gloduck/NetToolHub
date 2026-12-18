using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.VisualBasic.ApplicationServices;

public class Rule
{
    public bool Enabled { get; set; }
    public int LocalPort { get; set; }
    public string Host { get; set; }
    public int TargetPort { get; set; }
}

sealed class Forwarder : IDisposable
{
    readonly Rule rule;
    readonly HashSet<int> ports;
    readonly TcpListener listener;
    readonly HashSet<TcpClient> clients = new HashSet<TcpClient>();
    bool stopped;
    volatile string error;

    public Forwarder(Rule rule, HashSet<int> ports)
    {
        this.rule = rule;
        this.ports = ports;
        listener = new TcpListener(IPAddress.Loopback, rule.LocalPort);
    }

    public string Status
    {
        get { lock (clients) return error ?? ("监听中 · " + clients.Count / 2 + " 个连接"); }
    }

    public void Start()
    {
        try
        {
            listener.ExclusiveAddressUse = true;
            listener.Start();
            Task.Run((Func<Task>)Accept);
        }
        catch (SocketException ex) { error = "监听失败：" + ex.Message; Dispose(); }
    }

    async Task Accept()
    {
        try
        {
            while (true)
            {
                var local = await listener.AcceptTcpClientAsync();
                lock (clients)
                {
                    if (stopped || clients.Count >= 256) { local.Close(); continue; }
                    clients.Add(local);
                }
                Forward(local);
            }
        }
        catch (Exception ex)
        {
            lock (clients) if (!stopped) error = "监听中断：" + ex.Message;
            Dispose();
        }
    }

    async void Forward(TcpClient local)
    {
        TcpClient remote = null;
        try
        {
            var timeout = Task.Delay(10000);
            var lookup = Dns.GetHostAddressesAsync(rule.Host);
            if (await Task.WhenAny(lookup, timeout) == timeout) throw new TimeoutException("解析超时");
            var addresses = await lookup;
            // 只连接已检查过的地址，避免规则经域名回到本程序形成循环。
            if (ports.Contains(rule.TargetPort) && addresses.Any(a => a.Equals(IPAddress.Loopback) || a.Equals(IPAddress.Any) || (a.IsIPv4MappedToIPv6 && a.MapToIPv4().Equals(IPAddress.Loopback))))
                throw new InvalidOperationException("目标指向本程序的监听端口");
            foreach (var address in addresses)
            {
                remote = new TcpClient(address.AddressFamily);
                lock (clients)
                {
                    if (stopped) return;
                    clients.Add(remote);
                }
                try
                {
                    var connect = remote.ConnectAsync(address, rule.TargetPort);
                    if (await Task.WhenAny(connect, timeout) == timeout) throw new TimeoutException("连接超时");
                    await connect;
                    break;
                }
                catch (SocketException)
                {
                    if (address == addresses.Last()) throw;
                    lock (clients) clients.Remove(remote);
                    remote.Close();
                    remote = null;
                }
            }
            if (remote == null) throw new IOException("没有可用地址");
            error = null;
            var input = local.GetStream();
            var output = remote.GetStream();
            var up = Pump(local, remote, input, output);
            var down = Pump(remote, local, output, input);
            await Task.WhenAll(up, down);
        }
        catch (Exception ex) { error = "最近错误：" + ex.GetBaseException().Message; }
        finally
        {
            lock (clients) { clients.Remove(local); clients.Remove(remote); }
            local.Close();
            if (remote != null) remote.Close();
        }
    }

    static async Task Pump(TcpClient from, TcpClient to, NetworkStream source, NetworkStream destination)
    {
        try
        {
            await source.CopyToAsync(destination, 32768);
            // 单向 EOF 后保留反向通道，让对端能发完响应。
            to.Client.Shutdown(SocketShutdown.Send);
        }
        catch { from.Close(); to.Close(); throw; }
    }

    public void Dispose()
    {
        TcpClient[] active;
        lock (clients)
        {
            if (stopped) return;
            stopped = true;
            active = clients.ToArray();
        }
        listener.Stop();
        foreach (var client in active) client.Close();
    }
}

class MainWindow : Form
{
    readonly string config = Path.Combine(Application.StartupPath, "TcpForwardTray.json");
    readonly string shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "TcpForwardTray.lnk");
    const string AppName = "TCP 端口转发";
    readonly DataGridView grid = new DataGridView();
    readonly NotifyIcon tray = new NotifyIcon();
    readonly Timer timer = new Timer();
    readonly List<Forwarder> running = new List<Forwarder>();
    readonly Label note = new Label { Dock = DockStyle.Bottom, Height = 32, TextAlign = ContentAlignment.MiddleLeft };
    bool quitting;

    public MainWindow(bool background)
    {
        Text = AppName;
        Icon = SystemIcons.Application;
        Font = new Font("Microsoft YaHei UI", 9);
        MinimumSize = new Size(720, 320);
        ClientSize = new Size(850, 380);
        StartPosition = FormStartPosition.CenterScreen;
        Padding = new Padding(12);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 42 };
        var add = new Button { Text = "添加规则", AutoSize = true };
        var remove = new Button { Text = "删除选中", AutoSize = true };
        var apply = new Button { Text = "保存并应用", AutoSize = true };
        var startup = new CheckBox { Text = "开机自启", AutoSize = true, Checked = File.Exists(shortcut), Margin = new Padding(15, 8, 0, 0) };
        bar.Controls.AddRange(new Control[] { add, remove, apply, startup });
        startup.Click += (s, e) =>
        {
            try
            {
                if (!startup.Checked) File.Delete(shortcut);
                else
                {
                    dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                    dynamic link = shell.CreateShortcut(shortcut);
                    link.TargetPath = Application.ExecutablePath;
                    link.Arguments = "--tray";
                    link.WorkingDirectory = Application.StartupPath;
                    link.Save();
                }
            }
            catch (Exception ex) { startup.Checked = File.Exists(shortcut); MessageBox.Show(this, ex.Message, Text); }
        };
        grid.Dock = DockStyle.Fill;
        grid.BackgroundColor = SystemColors.Window;
        grid.AllowUserToAddRows = grid.AllowUserToDeleteRows = grid.MultiSelect = grid.RowHeadersVisible = false;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "启用", FillWeight = 48 });
        grid.Columns.Add("local", "本地端口");
        grid.Columns.Add("host", "目标域名或 IP");
        grid.Columns[2].FillWeight = 185;
        grid.Columns.Add("port", "目标端口");
        grid.Columns.Add("state", "状态");
        grid.Columns[4].ReadOnly = true;
        grid.Columns[4].FillWeight = 180;
        foreach (DataGridViewColumn c in grid.Columns) c.SortMode = DataGridViewColumnSortMode.NotSortable;
        Controls.Add(grid);
        Controls.Add(bar);
        Controls.Add(note);
        add.Click += (s, e) => grid.CurrentCell = grid.Rows[grid.Rows.Add(true, "", "", "")].Cells[1];
        remove.Click += (s, e) => { if (grid.CurrentRow != null) grid.Rows.Remove(grid.CurrentRow); };
        apply.Click += (s, e) => Apply(true);
        grid.CurrentCellDirtyStateChanged += (s, e) => { if (grid.IsCurrentCellDirty && grid.CurrentCell is DataGridViewCheckBoxCell) grid.CommitEdit(DataGridViewDataErrorContexts.Commit); };
        grid.CellValueChanged += (s, e) => { if (e.ColumnIndex != 4 && e.RowIndex >= 0) Pending(); };
        grid.RowsAdded += (s, e) => Pending();
        grid.RowsRemoved += (s, e) => Pending();
        var menu = new ContextMenuStrip();
        menu.Items.Add("打开面板", null, (s, e) => Restore());
        menu.Items.Add("退出", null, (s, e) => { quitting = true; Close(); });
        tray.Text = AppName;
        tray.Icon = Icon;
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (s, e) => Restore();
        tray.Visible = true;
        FormClosing += (s, e) => { if (!quitting && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); } };
        FormClosed += (s, e) => { timer.Dispose(); tray.Dispose(); menu.Dispose(); Stop(); };
        timer.Interval = 1000;
        timer.Tick += (s, e) => UpdateStatus();
        Shown += (s, e) =>
        {
            try
            {
                if (File.Exists(config))
                    foreach (Rule r in new JavaScriptSerializer().Deserialize<Rule[]>(File.ReadAllText(config)))
                        grid.Rows.Add(r.Enabled, r.LocalPort, r.Host, r.TargetPort);
                Apply(false);
                if (background) Hide();
            }
            catch (Exception ex) { note.Text = "配置加载失败：" + ex.Message; }
        };
    }

    public void Restore() { Show(); WindowState = FormWindowState.Normal; Activate(); }
    void Pending() { note.Text = "有未保存的更改，原规则仍生效。保存并应用会重启所有转发。"; }
    void Stop() { foreach (var f in running) f.Dispose(); running.Clear(); }
    void UpdateStatus()
    {
        foreach (DataGridViewRow row in grid.Rows)
        {
            var f = row.Tag as Forwarder;
            row.Cells[4].Value = f == null ? "未启用" : f.Status;
        }
    }

    void Apply(bool save)
    {
        var rules = new List<Rule>();
        var ports = new HashSet<int>();
        try
        {
            grid.EndEdit();
            foreach (DataGridViewRow row in grid.Rows)
            {
                var c = row.Cells;
                int local, target;
                string host = Convert.ToString(c[2].Value).Trim();
                string prefix = "第 " + (row.Index + 1) + " 行：";
                if (!int.TryParse(Convert.ToString(c[1].Value), out local) || !int.TryParse(Convert.ToString(c[3].Value), out target) || local < 1 || local > 65535 || target < 1 || target > 65535)
                    throw new ArgumentException(prefix + "端口应为 1–65535");
                if (Uri.CheckHostName(host) == UriHostNameType.Unknown) throw new ArgumentException(prefix + "请填写 IP 或域名，不含协议、端口和路径");
                bool enabled = Convert.ToBoolean(c[0].Value);
                if (enabled && !ports.Add(local)) throw new ArgumentException(prefix + "本地端口重复");
                rules.Add(new Rule { Enabled = enabled, LocalPort = local, Host = host, TargetPort = target });
            }
            if (save) File.WriteAllText(config, new JavaScriptSerializer().Serialize(rules));
        }
        catch (Exception ex) { note.Text = "未应用：" + ex.Message; return; }
        Stop();
        for (int i = 0; i < rules.Count; i++)
        {
            var f = rules[i].Enabled ? new Forwarder(rules[i], ports) : null;
            grid.Rows[i].Tag = f;
            if (f != null) { running.Add(f); f.Start(); }
        }
        note.Text = "仅监听 127.0.0.1  ·  关闭窗口后在托盘继续运行  ·  保存并应用会重启所有转发";
        UpdateStatus();
        timer.Start();
    }
}

class App : WindowsFormsApplicationBase
{
    App() { IsSingleInstance = true; EnableVisualStyles = true; }
    protected override void OnCreateMainForm() { MainForm = new MainWindow(CommandLineArgs.Contains("--tray")); }
    protected override void OnStartupNextInstance(StartupNextInstanceEventArgs e) { ((MainWindow)MainForm).Restore(); }
    [STAThread]
    static void Main(string[] args) { new App().Run(args); }
}

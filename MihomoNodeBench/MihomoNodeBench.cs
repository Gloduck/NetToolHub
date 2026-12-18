using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

class NodeBench : Form
{
    TextBox api = new TextBox { Text = "http://127.0.0.1:9090", Width = 188 },
            key = new TextBox { UseSystemPasswordChar = true, Width = 135 };
    Button quick = new Button { Text = "快速体检" }, full = new Button { Text = "完整测速" },
           stop = new Button { Text = "停止", Enabled = false };
    Label status = new Label { AutoSize = true, Text = "就绪 · 不会切换当前代理" };
    DataGridView grid = new DataGridView { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
                                           AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.DisplayedCells };
    NumericUpDown sampleMiB = new NumericUpDown { Minimum = 1, Maximum = 64, Value = 1, Width = 52 };
    NumericUpDown parallel = new NumericUpDown { Minimum = 1, Maximum = 16, Value = 3, Width = 48 };
    TextBox subscription = new TextBox { Width = 380 };
    CheckedListBox nodes =
        new CheckedListBox { Dock = DockStyle.Fill, CheckOnClick = true, HorizontalScrollbar = true };
    TextBox kernel = new TextBox { Width = 285 }, yaml = new TextBox { Width = 285 };
    ComboBox sourceMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 100 };
    FlowLayoutPanel settings = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 110 };
    Button fetch = new Button { Text = "获取节点" }, all = new Button { Text = "全选" },
           none = new Button { Text = "清空选择" };
    byte[] snapshot;
    CancellationTokenSource run;
    static readonly string[] Targets = { "https://www.gstatic.com/generate_204",
                                         "http://www.msftconnecttest.com/connecttest.txt",
                                         "https://www.cloudflare.com/cdn-cgi/trace" };
    [STAThread]
    static void Main()
    {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        ServicePointManager.DefaultConnectionLimit = 16;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new NodeBench());
    }
    public NodeBench()
    {
        Text = "Mihomo NodeBench · 节点评估";
        ClientSize = new Size(1120, 620);
        MinimumSize = new Size(1040, 480);
        var save = new Button { Text = "保存配置" };
        var kpick = new Button { Text = "浏览内核" };
        var ypick = new Button { Text = "浏览 YAML" };
        sourceMode.Items.AddRange(new object[] { "订阅网址", "本地 YAML", "控制 API" });
        sourceMode.SelectedIndex = 2;
        settings.Controls.AddRange(new Control[] { new Label { Text = "本地控制 API", AutoSize = true }, api,
                                                   new Label { Text = "密钥", AutoSize = true }, key,
                                                   new Label { Text = "并发数", AutoSize = true }, parallel,
                                                   new Label { Text = "单次下载 (MiB)", AutoSize = true }, sampleMiB,
                                                   save });
        settings.SetFlowBreak(save, true);
        settings.Controls.AddRange(new Control[] { new Label { Text = "Mihomo 路径", AutoSize = true }, kernel, kpick,
                                                   new Label { Text = "YAML 路径", AutoSize = true }, yaml, ypick });
        settings.SetFlowBreak(ypick, true);
        settings.Controls.AddRange(new Control[] { sourceMode, subscription, fetch });
        RestoreSettings();
        if (kernel.Text.Length == 0)
        {
            var path = Suggest();
            if (File.Exists(path))
                kernel.Text = path;
        }
        kpick.Click += (s, e) =>
        {
            var path = Pick("选择 Mihomo 内核", "程序|*.exe", kernel.Text);
            if (path != null)
                kernel.Text = path;
        };
        ypick.Click += (s, e) =>
        {
            var path = Pick("选择节点配置", "节点文件|*.yaml;*.yml", yaml.Text);
            if (path != null)
                yaml.Text = path;
        };
        save.Click += (s, e) => SaveSettings();
        var actions = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 34 };
        actions.Controls.AddRange(new Control[] { all, none, quick, full, stop });
        var split = new SplitContainer { Dock = DockStyle.Fill, Width = 1100, SplitterDistance = 290 };
        split.Panel1.Controls.Add(nodes);
        split.Panel2.Controls.Add(grid);
        var footer = new Panel { Dock = DockStyle.Bottom, Height = 28 };
        footer.Controls.Add(status);
        Controls.Add(split);
        Controls.Add(actions);
        Controls.Add(settings);
        Controls.Add(footer);
        all.Click += (s, e) => CheckAll(true);
        none.Click += (s, e) => CheckAll(false);
        nodes.ItemCheck += (s, e) => BeginInvoke(new Action(UpdateButtons));
        fetch.Click += async (s, e) => await Start(false, true);
        foreach (var box in new[] { subscription, kernel, yaml, api, key })
            box.TextChanged += (s, e) => InvalidateNodes();
        sourceMode.SelectedIndexChanged += (s, e) => InvalidateNodes();
        InvalidateNodes();
        foreach (var s in new[] { "节点", "连通性", "通过站点", "请求失败率", "超时次数", "中位延迟 ms", "最慢 ms", "同站抖动 ms", "下载 Mbps", "评分", "探测诊断" })
            grid.Columns.Add(s, s);
        grid.Columns["探测诊断"].MinimumWidth = 120;
        grid.Columns["探测诊断"].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        quick.Click += async (s, e) => await Start(false);
        full.Click += async (s, e) => await Start(true);
        stop.Click += (s, e) => run.Cancel();
        FormClosing += (s, e) =>
        {
            if (run != null)
            {
                e.Cancel = true;
                run.Cancel();
            }
        };
    }
    static readonly string SettingsPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "MihomoNodeBench.json");

    void SaveSettings()
    {
        try
        {
            var scope = System.Security.Cryptography.DataProtectionScope.CurrentUser;
            string secret = key.Text.Length == 0
                                ? ""
                                : Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(
                                      Encoding.UTF8.GetBytes(key.Text), null, scope));
            var json = new JavaScriptSerializer().Serialize(
                new { api = api.Text, subscription = subscription.Text, parallel = (int)parallel.Value,
                      sampleMiB = (int)sampleMiB.Value, kernel = kernel.Text, yaml = yaml.Text,
                      mode = sourceMode.SelectedIndex, secret = secret });
            File.WriteAllText(SettingsPath, json);
            status.Text = "配置已保存到程序所在目录";
        }
        catch (Exception)
        {
            status.Text = "无法保存配置，请检查程序所在目录权限。";
        }
    }
    void RestoreSettings()
    {
        if (!File.Exists(SettingsPath))
            return;
        try
        {
            var d = Parse(File.ReadAllText(SettingsPath));
            api.Text = (string)d["api"];
            subscription.Text = (string)d["subscription"];
            parallel.Value = Math.Max(parallel.Minimum, Math.Min(parallel.Maximum, Convert.ToInt32(d["parallel"])));
            if (d.ContainsKey("sampleMiB"))
                sampleMiB.Value =
                    Math.Max(sampleMiB.Minimum, Math.Min(sampleMiB.Maximum, Convert.ToInt32(d["sampleMiB"])));
            kernel.Text = (string)d["kernel"];
            yaml.Text = (string)d["yaml"];
            sourceMode.SelectedIndex = d.ContainsKey("mode") ? Math.Max(0, Math.Min(2, Convert.ToInt32(d["mode"])))
                                                             : (subscription.Text.Length > 0 ? 0 : 2);
            string secret = (string)d["secret"];
            if (!string.IsNullOrEmpty(secret))
                key.Text = Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(
                    Convert.FromBase64String(secret), null,
                    System.Security.Cryptography.DataProtectionScope.CurrentUser));
        }
        catch (Exception)
        {
            status.Text = "部分配置未能读取，请检查设置后重新保存。";
        }
    }
    string Pick(string title, string filter, string suggestion)
    {
        using (var d = new OpenFileDialog { Title = title, Filter = filter,
                                            FileName = suggestion }) return d.ShowDialog(this) == DialogResult.OK
            ? d.FileName
            : null;
    }
    static string Suggest()
    {
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (p.ProcessName.IndexOf("mihomo", StringComparison.OrdinalIgnoreCase) >= 0)
                        return p.MainModule.FileName;
                }
                catch (System.ComponentModel.Win32Exception)
                {
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
        return "mihomo.exe";
    }
    static Dictionary<string, object> Parse(string s)
    {
        return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(s);
    }
    static HttpClient Client(string url, string secret)
    {
        var h = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
        h.BaseAddress = new Uri(url);
        h.Timeout = TimeSpan.FromSeconds(9);
        if (secret.Length > 0)
            h.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", secret);
        return h;
    }
    static async Task<string> Get(HttpClient h, string path, CancellationToken t)
    {
        using (var r = await h.GetAsync(path, t))
        {
            r.EnsureSuccessStatusCode();
            return await r.Content.ReadAsStringAsync();
        }
    }
    class Result
    {
        public string Name;
        public List<int> Times = new List<int>();
        public int Attempts, Timeouts;
        public int[] Hits = new int[Targets.Length];
        int[] previous = new int[Targets.Length];
        List<int> changes = new List<int>();
        public double? Speed;
        public void Record(int site, int ms)
        {
            // 仅比较同一站点相邻两轮的成功请求，失败会截断这一对样本。
            if (ms > 0)
            {
                Times.Add(ms);
                Hits[site]++;
                if (previous[site] > 0)
                    changes.Add(Math.Abs(ms - previous[site]));
            }
            previous[site] = ms;
        }
        public double? Jitter { get { return changes.Count == 0 ? (double?)null : changes.Average(); } }
        public int Median
        {
            get {
                return Times.Count == 0 ? 0 : (int)(((long)Times[(Times.Count - 1) / 2] + Times[Times.Count / 2]) / 2);
            }
        }
        public double Score(bool bandwidth)
        {
            if (Times.Count == 0 || Times.Count != Attempts)
                return 0;
            return Math.Round((35 + 30 * 200.0 / (200 + Median) + 10 * 100.0 / (100 + Jitter.GetValueOrDefault()) +
                               (bandwidth ? 25 * Math.Min(1, Speed.GetValueOrDefault() / 100) : 0)) *
                                  (bandwidth ? 1 : 100.0 / 75),
                              1);
        }
    }
    static async Task<byte[]> FetchSubscription(Uri uri, CancellationToken t)
    {
        using (var h = new HttpClient())
        {
            h.Timeout = TimeSpan.FromSeconds(30);
            h.MaxResponseContentBufferSize = 16 * 1024 * 1024;
            h.DefaultRequestHeaders.UserAgent.ParseAdd("mihomo/1.19");
            try
            {
                using (var response = await h.GetAsync(uri, t))
                {
                    response.EnsureSuccessStatusCode();
                    return await response.Content.ReadAsByteArrayAsync();
                }
            }
            catch (HttpRequestException)
            {
                throw new Exception("订阅下载失败，请检查网址、网络或响应大小（上限 16 MiB）。");
            }
        }
    }
    void CheckAll(bool value)
    {
        for (int i = 0; i < nodes.Items.Count; i++)
            if (nodes.GetItemChecked(i) != value)
                nodes.SetItemChecked(i, value);
    }
    void UpdateButtons()
    {
        bool idle = run == null;
        settings.Enabled = nodes.Enabled = idle;
        stop.Enabled = !idle;
        all.Enabled = none.Enabled = idle && nodes.Items.Count > 0;
        quick.Enabled = idle && nodes.CheckedItems.Count > 0;
        full.Enabled = quick.Enabled && sourceMode.SelectedIndex != 2;
    }
    void InvalidateNodes()
    {
        snapshot = null;
        nodes.Items.Clear();
        grid.Rows.Clear();
        subscription.Enabled = sourceMode.SelectedIndex == 0;
        status.Text = "先获取节点，再勾选要测试的节点。控制 API 来源仅支持快速体检。";
        UpdateButtons();
    }
    async Task Start(bool bandwidth, bool loading = false)
    {
        int mode = sourceMode.SelectedIndex, count = (int)parallel.Value, mib = (int)sampleMiB.Value;
        bool isolated = mode != 2;
        string exe = kernel.Text.Trim(), file = yaml.Text.Trim();
        Uri uri = null;
        if (isolated && !File.Exists(exe))
        {
            status.Text = "请选择有效的 Mihomo 路径。";
            return;
        }
        if (mode == 0 && (!Uri.TryCreate(subscription.Text.Trim(), UriKind.Absolute, out uri) ||
                          (uri.Scheme != "https" && uri.Scheme != "http")))
        {
            status.Text = "请输入 HTTP(S) 订阅网址。";
            return;
        }
        var selected = nodes.CheckedItems.Cast<string>().ToArray();
        if (!loading && selected.Length == 0)
            return;
        if (loading)
            InvalidateNodes();
        grid.Rows.Clear();
        run = new CancellationTokenSource();
        UpdateButtons();
        var t = run.Token;
        status.Text = loading ? "正在获取节点…" : "正在测速…";
        try
        {
            byte[] data = !loading    ? snapshot
                          : mode == 0 ? await FetchSubscription(uri, t)
                          : mode == 1 ? File.ReadAllBytes(file)
                                      : null;
            using (var iso = isolated ? new Instance(exe, file, data, bandwidth ? count : 1) : null)
            {
                string url = isolated ? iso.Url : api.Text.Trim();
                Uri u;
                if (!Uri.TryCreate(url, UriKind.Absolute, out u) || u.Scheme != "http" ||
                    !(u.Host == "127.0.0.1" || u.Host == "[::1]" || u.Host == "localhost") || u.AbsolutePath != "/" ||
                    u.UserInfo != "")
                    throw new Exception("请输入本机回环 HTTP 控制地址。");
                using (var h = Client(url, isolated ? iso.Secret : key.Text))
                {
                    if (isolated)
                        await iso.Ready(h, t);
                    if (loading)
                    {
                        var map = (Dictionary<string, object>)Parse(await Get(h, "proxies", t))["proxies"];
                        var names = isolated
                                        ? ((System.Collections.IEnumerable)(
                                               (Dictionary<string, object>)map[Instance.Group + 0])["all"])
                                              .Cast<string>()
                                        : map.Where(x =>
                                                    {
                                                        var d = (Dictionary<string, object>)x.Value;
                                                        return !d.ContainsKey("all") &&
                                                               !new[] { "Direct", "Reject", "RejectDrop", "Compatible",
                                                                        "Pass",   "Dns",    "Relay" }
                                                                    .Contains(Convert.ToString(d["type"]),
                                                                              StringComparer.OrdinalIgnoreCase);
                                                    })
                                              .Select(x => x.Key);
                        var queue = new Queue<string>(names
                                                          .Where(n => !System.Text.RegularExpressions.Regex.IsMatch(
                                                                     n, @"^\s*(剩余流量|套餐到期)\s*[:：]"))
                                                          .Distinct());
                        if (queue.Count == 0)
                            throw new Exception("未找到可测节点。");
                        snapshot = data;
                        nodes.Items.AddRange(queue.Cast<object>().ToArray());
                        status.Text = "已获取 " + queue.Count + " 个节点，请勾选后开始测速。";
                        return;
                    }
                    var pending = new Queue<string>(selected);
                    int total = pending.Count, done = 0;
                    // 每个工作槽独占一个监听端口和选择组，并在 UI 上下文中领取节点、更新结果。
                    await Task.WhenAll(
                        Enumerable.Range(0, Math.Min(count, total))
                            .Select(async slot =>
                                    {
                                        while (pending.Count > 0)
                                        {
                                            t.ThrowIfCancellationRequested();
                                            var r = new Result { Name = pending.Dequeue() };
                                            var errors = new HashSet<string>();
                                            bool apiError = false;
                                            string path = (isolated ? "providers/proxies/local/" : "proxies/") +
                                                          Uri.EscapeDataString(r.Name) +
                                                          (isolated ? "/healthcheck" : "/delay");
                                            int rounds = bandwidth ? 5 : 2;
                                            for (int i = 0; i < rounds * Targets.Length; i++)
                                            {
                                                int site = i % Targets.Length;
                                                var target = new Uri(Targets[site]);
                                                r.Attempts++;
                                                try
                                                {
                                                    using (var response = await h.GetAsync(
                                                               path + "?timeout=5000&url=" +
                                                                   Uri.EscapeDataString(target.AbsoluteUri),
                                                               t))
                                                    {
                                                        int code = (int)response.StatusCode;
                                                        if (!response.IsSuccessStatusCode)
                                                        {
                                                            r.Record(site, 0);
                                                            if (code == 504)
                                                                r.Timeouts++;
                                                            errors.Add(target.Host + " HTTP " + code);
                                                            if (code == 400 || code == 401 || code == 403 ||
                                                                code == 404 || code == 405)
                                                            {
                                                                apiError = true;
                                                                break;
                                                            }
                                                            continue;
                                                        }
                                                        object value;
                                                        int ms;
                                                        var json = Parse(await response.Content.ReadAsStringAsync());
                                                        if (json == null || !json.TryGetValue("delay", out value) ||
                                                            !int.TryParse(Convert.ToString(value), out ms))
                                                        {
                                                            errors.Add("接口未返回有效 delay");
                                                            apiError = true;
                                                            break;
                                                        }
                                                        r.Record(site, ms);
                                                        if (ms <= 0)
                                                            errors.Add(target.Host + " 无有效延迟");
                                                    }
                                                }
                                                catch (HttpRequestException)
                                                {
                                                    errors.Add("控制接口连接失败");
                                                    apiError = true;
                                                    break;
                                                }
                                                catch (OperationCanceledException)
                                                {
                                                    t.ThrowIfCancellationRequested();
                                                    r.Record(site, 0);
                                                    r.Timeouts++;
                                                    errors.Add(target.Host + " 请求超时");
                                                }
                                                catch (ArgumentException)
                                                {
                                                    errors.Add("接口响应格式错误");
                                                    apiError = true;
                                                    break;
                                                }
                                                catch (InvalidOperationException)
                                                {
                                                    errors.Add("接口响应无效");
                                                    apiError = true;
                                                    break;
                                                }
                                            }
                                            r.Times.Sort();
                                            int idx = grid.Rows.Add(
                                                r.Name, apiError ? "接口异常" : r.Times.Count == r.Attempts ? "通过" : "失败",
                                                apiError ? "—" : r.Hits.Count(n => n == rounds) + "/" + Targets.Length,
                                                apiError ? "—" : (1.0 - (double)r.Times.Count / r.Attempts).ToString("P0") +
                                                    " (" + (r.Attempts - r.Times.Count) + "/" + r.Attempts + ")",
                                                apiError ? "—" : r.Timeouts.ToString(),
                                                r.Times.Count == 0 ? "—" : r.Median.ToString(),
                                                r.Times.Count == 0 ? "—" : r.Times.Last().ToString(),
                                                r.Jitter.HasValue ? r.Jitter.Value.ToString("F1") : "—",
                                                bandwidth ? "测速中" : "未测", null, string.Join("；", errors));
                                            var row = grid.Rows[idx];
                                            if (bandwidth)
                                            {
                                                try
                                                {
                                                    string body =
                                                        new JavaScriptSerializer().Serialize(new { name = r.Name });
                                                    using (var c = new StringContent(
                                                               body, Encoding.UTF8,
                                                               "application/json")) using (var response =
                                                                                               await h.PutAsync(
                                                                                                   "proxies/" +
                                                                                                       Instance.Group +
                                                                                                       slot,
                                                                                                   c, t))
                                                        response.EnsureSuccessStatusCode();
                                                    r.Speed = await Download(iso.Ports[slot], mib * 1048576, t);
                                                }
                                                catch (HttpRequestException)
                                                {
                                                }
                                                catch (OperationCanceledException)
                                                {
                                                    t.ThrowIfCancellationRequested();
                                                }
                                                row.Cells["下载 Mbps"].Value =
                                                    r.Speed.HasValue ? r.Speed.Value.ToString("F2") : "失败";
                                            }
                                            row.Cells["评分"].Value = apiError
                                                ? (double ?) null: r.Score(bandwidth);
                                            status.Text = "已完成 " + (++done) + " / " + total;
                                        }
                                    }));
                    grid.Sort(grid.Columns["评分"], System.ComponentModel.ListSortDirection.Descending);
                    status.Text = "测速完成 · 已按评分排序";
                }
            }
        }
        catch (OperationCanceledException)
        {
            status.Text = "已停止或请求超时";
        }
        catch (Exception ex)
        {
            status.Text = "失败：" + ex.Message;
        }
        finally
        {
            foreach (DataGridViewRow row in grid.Rows)
                if (object.Equals(row.Cells[4].Value, "测速中"))
                    row.Cells[4].Value = "未完成";
            run.Dispose();
            run = null;
            UpdateButtons();
        }
    }
    static async Task<double?> Download(int port, int size, CancellationToken t)
    {
        var speeds = new List<double>();
        for (int i = 0; i < 2; i++)
        {
            using (var h = new HttpClient(new HttpClientHandler {
                       Proxy = new WebProxy("http://127.0.0.1:" + port), UseProxy = true, AllowAutoRedirect = false
                   })) using (var limit = CancellationTokenSource.CreateLinkedTokenSource(t))
            {
                limit.CancelAfter(Math.Min(120000, 15000 * (size / 1048576)));
                try
                {
                    var sw = Stopwatch.StartNew();
                    using (var r = await h.GetAsync("https://speed.cloudflare.com/__down?bytes=" + size,
                                                    HttpCompletionOption.ResponseHeadersRead, limit.Token))
                    {
                        if (!r.IsSuccessStatusCode)
                            continue;
                        int received = 0;
                        using (var stream = await r.Content.ReadAsStreamAsync()) using (limit.Token.Register(r.Dispose))
                        {
                            var buf = new byte[32768];
                            while (received < size)
                            {
                                int n =
                                    await stream.ReadAsync(buf, 0, Math.Min(buf.Length, size - received), limit.Token);
                                if (n == 0)
                                    break;
                                received += n;
                            }
                        }
                        if (received == size)
                            speeds.Add(size * 8.0 / Math.Max(1, sw.ElapsedMilliseconds) / 1000);
                    }
                }
                catch (IOException)
                {
                    t.ThrowIfCancellationRequested();
                }
                catch (ObjectDisposedException)
                {
                    t.ThrowIfCancellationRequested();
                }
                catch (HttpRequestException)
                {
                }
                catch (OperationCanceledException)
                {
                    t.ThrowIfCancellationRequested();
                }
            }
        }
        return speeds.Count == 2 ? (double ?) speeds.Average(): null;
    }
    class Instance : IDisposable
    {
        public const string Group = "NodeBench-Selector";
        public string Secret = Guid.NewGuid().ToString("N"), Url;
        public int[] Ports;
        Process child;
        string dir;
        static int Port()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            try
            {
                return ((IPEndPoint)l.LocalEndpoint).Port;
            }
            finally
            {
                l.Stop();
            }
        }
        public Instance(string exe, string file, byte[] data, int count)
        {
            try
            {
                int apiPort = Port();
                var used = new HashSet<int> { apiPort };
                Ports = new int[count];
                Url = "http://127.0.0.1:" + apiPort;
                dir = Path.Combine(Path.GetTempPath(), "NodeBench-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                string nodes = Path.Combine(dir, "nodes.yaml");
                if (data != null)
                    File.WriteAllBytes(nodes, data);
                else
                    File.Copy(file, nodes);
                var cfg = new StringBuilder("allow-lan: false\nmode: rule\nexternal-controller: 127.0.0.1:" + apiPort +
                                            "\nsecret: '" + Secret +
                                            ("'\ntun:\n  enable: false\nproxy-providers:\n  local:\n    type: file\n " +
                                             "   path: ./nodes.yaml\nproxy-groups:\n"));
                for (int i = 0; i < count; i++)
                    cfg.AppendLine("  - {name: " + Group + i + ", type: select, use: [local]}");
                cfg.AppendLine("listeners:");
                for (int i = 0; i < count; i++)
                {
                    do
                    {
                        Ports[i] = Port();
                    } while (!used.Add(Ports[i]));
                    cfg.AppendLine("  - {name: bench-" + i + ", type: http, listen: 127.0.0.1, port: " + Ports[i] +
                                   ", proxy: " + Group + i + "}");
                }
                cfg.AppendLine("rules: ['MATCH,REJECT']");
                File.WriteAllText(Path.Combine(dir, "config.yaml"), cfg.ToString());
                child = Process.Start(new ProcessStartInfo(exe, "-d \"" + dir + "\"") { WorkingDirectory = dir,
                                                                                        UseShellExecute = false,
                                                                                        CreateNoWindow = true });
            }
            catch
            {
                Dispose();
                throw;
            }
        }
        public async Task Ready(HttpClient h, CancellationToken t)
        {
            for (int i = 0; i < 40; i++)
            {
                if (child.HasExited)
                    throw new Exception("独立内核已退出，请检查版本和节点文件。");
                try
                {
                    await Get(h, "version", t);
                    return;
                }
                catch (HttpRequestException)
                {
                }
                await Task.Delay(200, t);
            }
            throw new Exception("独立内核未就绪。");
        }
        public void Dispose()
        {
            try
            {
                if (child != null)
                {
                    if (!child.HasExited)
                    {
                        child.Kill();
                        child.WaitForExit();
                    }
                    child.Dispose();
                }
            }
            finally
            {
                if (dir != null && Directory.Exists(dir))
                    Directory.Delete(dir, true);
            }
        }
    }
}

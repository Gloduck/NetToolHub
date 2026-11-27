using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.ApplicationServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Web.Script.Serialization;

class ScrcpyTray : Form
{
    static readonly string Dir = AppDomain.CurrentDomain.BaseDirectory;
    readonly ComboBox mode = new ComboBox();
    readonly TextBox target = new TextBox(), pairing = new TextBox(), pin = new TextBox();
    readonly Button pair = new Button { FlatStyle = FlatStyle.System }, toggle = new Button { FlatStyle = FlatStyle.System };
    readonly TextBox pathDisplay = new TextBox();
    readonly Button browse = new Button { FlatStyle = FlatStyle.System }, resetPath = new Button { FlatStyle = FlatStyle.System };
    static readonly string LocalScrcpy = Path.Combine(Dir, "scrcpy.exe");
    Settings config = new Settings();
    readonly MoveCallback moveCallback;
    IntPtr moveHook;
    string customPath;
    string ScrcpyPath { get { return customPath ?? LocalScrcpy; } }
    readonly CheckBox uhid = new CheckBox();
    readonly CheckBox screenOff = new CheckBox();
    readonly CheckBox startup = new CheckBox();
    readonly Label status = new Label();
    readonly NotifyIcon tray = new NotifyIcon();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    bool monitoring, busy, exiting, toTray;
    string selected = "";
    static bool Endpoint(string s)
    {
        Match m = Regex.Match(s, @"^(?:[a-zA-Z0-9][a-zA-Z0-9.\-]*|\[[0-9a-fA-F:]+\]):([0-9]{1,5})$");
        return m.Success && int.Parse(m.Groups[1].Value)>0 && int.Parse(m.Groups[1].Value)<=65535;
    }
    void Row(string caption, Control c, int y)
    {
        Controls.Add(new Label
        {
            Text=caption, Left=16, Top=y+4, Width=108
        });
        c.SetBounds(128,y,298,26);
        Controls.Add(c);
    }
    ScrcpyTray(bool hidden, string address)
    {
        Text="scrcpy 重连助手";
        Icon=SystemIcons.Application;
        ClientSize=new Size(450,430);
        FormBorderStyle=FormBorderStyle.FixedDialog;
        MaximizeBox=false;
        StartPosition=FormStartPosition.CenterScreen;
        mode.DropDownStyle=ComboBoxStyle.DropDownList;
        mode.Items.AddRange(new object[]
        {
            "USB / 任意已连接设备", "远程 ADB / 无线调试"
        });
        Row("连接模式",mode,16);
        Row("连接地址 : 端口",target,52);
        Row("配对地址 : 端口",pairing,88);
        Row("六位配对码",pin,124);
        pin.UseSystemPasswordChar=true;
        pin.MaxLength=6;
        pair.Text="无线配对（仅首次需要）";
        Row("",pair,160);
        toggle.Text="开始监控";
        Row("",toggle,196);
        startup.Text="开机自启";
        Row("",startup,232);
        Row("scrcpy 路径", pathDisplay, 268);
        pathDisplay.Width = 158;
        pathDisplay.ReadOnly = true;
        browse.Text = "浏览…";
        browse.SetBounds(292, 267, 64, 26);
        Controls.Add(browse);
        resetPath.Text = "自动";
        resetPath.SetBounds(362, 267, 64, 26);
        Controls.Add(resetPath);
        browse.Click += delegate
        {
            using (var dialog = new OpenFileDialog())
            {
                dialog.Title = "选择 scrcpy.exe";
                dialog.Filter = "scrcpy 程序 (scrcpy.exe)|scrcpy.exe";
                dialog.RestoreDirectory = true;
                if (dialog.ShowDialog(this) == DialogResult.OK)
                    SetToolPath(dialog.FileName);
            }
        };
        resetPath.Click += delegate { SetToolPath(null); };
        screenOff.Text = "投屏时关闭手机屏幕";
        Row("", screenOff, 304);
        uhid.Text = "使用手机输入法（UHID 键盘）";
        Row("", uhid, 340);
        status.SetBounds(16,380,412,44);
        Controls.Add(status);
        moveCallback = Moved;
        string configError = null;
        try
        {
            if (File.Exists(ConfigPath))
                config = new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(ConfigPath)) ?? new Settings();

        }
        catch (Exception e)
        {
            configError = "无法读取或创建配置：" + e.Message;
        }
        screenOff.Checked = config.screenoff;
        uhid.Checked = config.uhid;
        SetToolPath(config.scrcpypath);
        target.Text = address ?? config.target;
        mode.SelectedIndex = address != null || config.mode == "Remote" ? 1 : 0;
        startup.Checked = File.Exists(StartupLink);
        startup.Click+=delegate
        {
            try
            {
                if (startup.Checked)
                {
                    dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
                    dynamic link = shell.CreateShortcut(StartupLink);
                    link.TargetPath = Application.ExecutablePath;
                    link.Arguments = "--tray";
                    link.WorkingDirectory = Dir;
                    link.Save();
                }
                else
                {
                    File.Delete(StartupLink);
                }
            }
            catch(Exception e)
            {
                startup.Checked=!startup.Checked;
                status.Text=e.Message;
            }
        };
        toggle.Click+=delegate
        {
            if(monitoring)
            {
                monitoring=false;
                timer.Stop();
                status.Text="监控已停止；已有投屏不受影响。";
                Sync();
            }
            else StartMonitor();
        };
        mode.SelectedIndexChanged+=delegate
        {
            Sync();
        };
        pair.Click+=async delegate
        {
            if (!ToolsReady()) return;
            string a=pairing.Text.Trim(), c=pin.Text.Trim();
            if(!Endpoint(a)||!Regex.IsMatch(c,@"^[0-9]{6}$"))
            {
                status.Text="请填写手机配对弹窗里的地址、端口和六位配对码。";
                return;
            }
            busy=true;
            Sync();
            pin.Clear();
            status.Text="正在配对…";
            try
            {
                string result=await Task.Run(()=>Adb("pair "+a,c));
                status.Text=result.IndexOf("Successfully paired",StringComparison.OrdinalIgnoreCase)>=0 ? "配对成功。填写无线调试主页的连接地址，再开始监控。" : "配对未成功，请重新检查配对端口和配对码。";
            }
            catch(Exception e)
            {
                status.Text=e.Message;
            }
            finally
            {
                busy=false;
                Sync();
            }
        };
        tray.Icon=Icon;
        tray.Text=Text;
        var menu=new ContextMenuStrip();
        menu.Items.Add("打开面板",null,delegate
        {
            Restore();
        });
        menu.Items.Add("退出",null,delegate
        {
            exiting=true;
            Close();
        });
        tray.ContextMenuStrip=menu;
        tray.DoubleClick+=delegate
        {
            Restore();
        };
        tray.Visible=true;
        Resize+=delegate
        {
            if(WindowState==FormWindowState.Minimized) Hide();
        };
        FormClosing+=delegate(object sender,FormClosingEventArgs e)
        {
            if(!exiting && e.CloseReason==CloseReason.UserClosing)
            {
                e.Cancel=true;
                Hide();
            }
        };
        FormClosed+=delegate
        {
            StopWindowHook();
            timer.Dispose();
            tray.Dispose();
        };
        timer.Interval=5000;
        timer.Tick+=delegate
        {
            Poll();
        };
        toTray=hidden && configError == null;
        Shown+=delegate
        {
            if(toTray)Hide();
            if(configError == null && (hidden || address!=null))StartMonitor();
        };
        status.Text=configError ?? "选择连接模式后点击开始监控。最小化或关闭窗口会收起到托盘。";
        Sync();
    }
    public class WindowGeometry
    {
        public int x { get; set; }
        public int y { get; set; }
        public int width { get; set; }
        public int height { get; set; }
    }

    const uint MoveSizeEnd = 0x000B;
    delegate void MoveCallback(IntPtr hook, uint evt, IntPtr hwnd, int obj, int child, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential)]
    struct Rect
    {
        public int left, top, right, bottom;
    }

    [DllImport("user32.dll")]
    static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, MoveCallback callback, uint pid, uint thread, uint flags);
    [DllImport("user32.dll")]
    static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")]
    static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")]
    static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")]
    static extern bool GetClientRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")]
    static extern bool ClientToScreen(IntPtr hwnd, ref Point point);
    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromPoint(Point point, uint flags);
    [DllImport("user32.dll")]
    static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    static string WindowArguments(WindowGeometry w)
    {
        if (w == null || w.width <= 0 || w.height <= 0 || w.width > 65535 || w.height > 65535)
            return "";
        string size = " --window-width=" + w.width + " --window-height=" + w.height;
        // 屏幕已拔掉或坐标超出 scrcpy 参数范围时，让 scrcpy 自行定位。
        if (w.x <= short.MinValue || w.x > short.MaxValue || w.y <= short.MinValue || w.y > short.MaxValue ||
            MonitorFromPoint(new Point(w.x + Math.Min(w.width / 2, 32), w.y + 1), 0) == IntPtr.Zero)
            return size;
        return size + " --window-x=" + w.x + " --window-y=" + w.y;
    }

    void Moved(IntPtr hook, uint evt, IntPtr hwnd, int obj, int child, uint thread, uint time)
    {
        if (hook != moveHook || hwnd == IntPtr.Zero || IsIconic(hwnd) || IsZoomed(hwnd))
            return;
        Rect rect;
        Point origin = Point.Empty;
        // 按投屏客户区的实际像素保存，避免标题栏和 DPI 缩放导致反复恢复时偏移。
        IntPtr oldContext = SetThreadDpiAwarenessContext(new IntPtr(-3));
        try
        {
            if (!GetClientRect(hwnd, out rect) || !ClientToScreen(hwnd, ref origin) || rect.right <= 0 || rect.bottom <= 0)
                return;
        }
        finally
        {
            if (oldContext != IntPtr.Zero)
                SetThreadDpiAwarenessContext(oldContext);
        }
        var old = config.window;
        if (old != null && old.x == origin.X && old.y == origin.Y && old.width == rect.right && old.height == rect.bottom)
            return;
        config.window = new WindowGeometry { x = origin.X, y = origin.Y, width = rect.right, height = rect.bottom };
        try
        {
            SaveConfig(config);
        }
        catch (Exception e)
        {
            config.window = old;
            status.Text = "无法保存投屏窗口：" + e.Message;
        }
    }

    void StopWindowHook()
    {
        if (moveHook == IntPtr.Zero)
            return;
        UnhookWinEvent(moveHook);
        moveHook = IntPtr.Zero;
    }

    public class Settings
    {
        public WindowGeometry window { get; set; }
        public bool uhid { get; set; }
        public bool screenoff { get; set; }
        public string scrcpypath { get; set; }
        public string mode { get; set; }
        public string target { get; set; }

        public Settings()
        {
            mode = "USB";
            target = "";
        }
    }

    static readonly string ConfigPath = Path.Combine(Dir, "ScrcpyTray.json");
    static readonly string StartupLink = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Startup), "ScrcpyReconnectTray.lnk");

    static void SaveConfig(Settings config)
    {
        if (!File.Exists(ConfigPath) && config.mode == "USB" && config.target == "" && config.scrcpypath == null && config.window == null && !config.screenoff && !config.uhid)
            return;
        var values = new System.Collections.Generic.Dictionary<string, object>();
        values["mode"] = config.mode;
        values["target"] = config.target;
        if (config.screenoff)
            values["screenoff"] = true;
        if (config.uhid)
            values["uhid"] = true;
        if (config.scrcpypath != null)
            values["scrcpypath"] = config.scrcpypath;
        if (config.window != null)
            values["window"] = config.window;
        string json = new JavaScriptSerializer().Serialize(values);
        if (!File.Exists(ConfigPath) || File.ReadAllText(ConfigPath) != json)
            File.WriteAllText(ConfigPath, json);
    }

    void SetToolPath(string path)
    {
        customPath = string.IsNullOrWhiteSpace(path) || string.Equals(path, LocalScrcpy, StringComparison.OrdinalIgnoreCase) ? null : path;
        pathDisplay.Text = customPath ?? "自动（程序同目录）";
    }

    bool ToolsReady()
    {
        if (!File.Exists(ScrcpyPath) || !string.Equals(Path.GetFileName(ScrcpyPath), "scrcpy.exe", StringComparison.OrdinalIgnoreCase))
            status.Text = "未找到 scrcpy.exe，请点击「浏览」选择程序。";
        else if (!File.Exists(Path.Combine(Path.GetDirectoryName(ScrcpyPath), "adb.exe")))
            status.Text = "所选 scrcpy 目录缺少 adb.exe，请选择完整的 scrcpy 安装目录。";
        else
            return true;
        Restore();
        return false;
    }

    void Restore()
    {
        Show();
        WindowState=FormWindowState.Normal;
        Activate();
    }
    void Sync()
    {
        bool edit=!busy && !monitoring;
        browse.Enabled = resetPath.Enabled = edit;
        uhid.Enabled = screenOff.Enabled = edit;
        mode.Enabled=edit;
        target.Enabled=pairing.Enabled=pin.Enabled=pair.Enabled=edit && mode.SelectedIndex==1;
        toggle.Enabled=monitoring || !busy;
        toggle.Text=monitoring?"停止监控":"开始监控";
    }
    void StartMonitor()
    {
        if (!ToolsReady()) return;
        selected=mode.SelectedIndex==1?target.Text.Trim():"";
        if(mode.SelectedIndex==1 && !Endpoint(selected))
        {
            Restore();
            status.Text="连接地址格式示例：192.168.1.100:5555";
            return;
        }
        try
        {
            var next = new Settings
            {
                window = config.window,
                scrcpypath = customPath,
                screenoff = screenOff.Checked,
                uhid = uhid.Checked,
                mode = mode.SelectedIndex == 1 ? "Remote" : "USB",
                target = target.Text.Trim()
            };
            SaveConfig(next);
            config = next;
        }
        catch (Exception e)
        {
            Restore();
            status.Text = "无法保存配置：" + e.Message;
            return;
        }
        monitoring=true;
        Sync();
        timer.Start();
        Poll();
    }
    ProcessStartInfo Tool(string exe,string args)
    {
        string toolDir = Path.GetDirectoryName(ScrcpyPath);
        return new ProcessStartInfo(Path.Combine(toolDir, exe), args)
        {
            WorkingDirectory = toolDir,
            CreateNoWindow = true,
            UseShellExecute = false
        };
    }
    string Adb(string args,string code)
    {
        var s=Tool("adb.exe",args);
        s.RedirectStandardOutput=s.RedirectStandardError=s.RedirectStandardInput=true;
        using(var p=Process.Start(s))
        {
            var output=p.StandardOutput.ReadToEndAsync();
            var error=p.StandardError.ReadToEndAsync();
            if(code!=null)p.StandardInput.WriteLine(code);
            p.StandardInput.Close();
            if(!p.WaitForExit(12000))
            {
                try
                {
                    p.Kill();
                }
                catch(InvalidOperationException)
                {
                }
                throw new TimeoutException("ADB 响应超时。");
            }
            if(!Task.WaitAll(new Task[]
            {
                output,error
            },2000))throw new TimeoutException("ADB 输出超时。");
            if(p.ExitCode!=0)throw new IOException("ADB 请求失败，请检查设备地址、端口或授权。");
            return output.Result.Trim();
        }
    }
    async void Poll()
    {
        if(!monitoring || busy)return;
        busy=true;
        try
        {
            var instances=Process.GetProcessesByName("scrcpy");
            foreach(var p in instances)p.Dispose();
            if(instances.Length>0)
            {
                status.Text="scrcpy 正在运行；退出后将重新检测设备。";
                return;
            }
            string list=await Task.Run(()=>Adb("devices",null));
            if(!monitoring || IsDisposed)return;
            string serial=list.Split('\n').Select(l=>Regex.Match(l,@"^([^\s""\x00-\x1f]+)\s+device\s*$")).Where(m=>m.Success).Select(m=>m.Groups[1].Value).FirstOrDefault(v=>selected==""||v.Equals(selected,StringComparison.OrdinalIgnoreCase));
            if(serial!=null)
            {
                string args = "-s \"" + serial + "\"" + WindowArguments(config.window);
                if (config.screenoff)
                    args += " --turn-screen-off";
                if (config.uhid)
                    args += " --keyboard=uhid";
                StopWindowHook();
                using (var process = Process.Start(Tool("scrcpy.exe", args)))
                {
                    moveHook = SetWinEventHook(MoveSizeEnd, MoveSizeEnd, IntPtr.Zero, moveCallback, (uint)process.Id, 0, 0);
                }
                status.Text = moveHook == IntPtr.Zero ? "已启动投屏，但未能监听窗口调整。" : "已启动投屏：" + serial;
            }
            else if(selected!="")
            {
                status.Text="正在连接 "+selected;
                string result=await Task.Run(()=>Adb("connect "+selected,null));
                if(monitoring)status.Text=result;
            }
            else status.Text="等待设备：请连接 USB，并在手机上允许调试。";
        }
        catch(Exception e)
        {
            if(monitoring)status.Text=e.Message+" 将再次检测。";
        }
        finally
        {
            busy=false;
            if(!IsDisposed)Sync();
        }
    }
    sealed class TrayApp : WindowsFormsApplicationBase
    {
        public TrayApp()
        {
            IsSingleInstance = true;
            EnableVisualStyles = true;
        }

        protected override void OnCreateMainForm()
        {
            bool hidden = CommandLineArgs.Contains("--tray");
            MainForm = new ScrcpyTray(hidden, !hidden && CommandLineArgs.Count == 1 ? CommandLineArgs[0] : null);
        }

        protected override void OnStartupNextInstance(StartupNextInstanceEventArgs e)
        {
            ((ScrcpyTray)MainForm).Restore();
        }
    }

    [STAThread]
    static void Main(string[] args)
    {
        new TrayApp().Run(args);
    }
}

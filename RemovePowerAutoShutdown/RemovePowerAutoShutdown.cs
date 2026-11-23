using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.VisualBasic.ApplicationServices;
using Timer = System.Windows.Forms.Timer;

namespace RemovePowerAutoShutdown
{
    public sealed class Settings
    {
        public int checkseconds { get; set; }
        public int countdownseconds { get; set; }

        public bool Valid()
        {
            return checkseconds >= 1 && checkseconds <= 86400 && countdownseconds >= 1 && countdownseconds <= 86400;
        }
    }

    internal sealed class PanelForm : Form
    {
        const string AppName = "断电自动关机";
        readonly string config = Path.Combine(Application.StartupPath, "RemovePowerAutoShutdown.json");
        readonly string shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "RemovePowerAutoShutdown.lnk");
        readonly NumericUpDown interval = Seconds(5);
        readonly NumericUpDown delay = Seconds(60);
        readonly CheckBox startup = new CheckBox { Text = "开机自启", AutoSize = true };
        readonly Label status = new Label { AutoSize = true, Text = "尚未监控" };
        readonly Timer poll = new Timer();
        readonly Timer tick = new Timer { Interval = 250 };
        readonly NotifyIcon tray = new NotifyIcon();
        readonly Stopwatch elapsed = new Stopwatch();
        Form warning;
        Label remaining;
        Settings active;
        bool skipUntilOnline;
        bool quitting;

        static NumericUpDown Seconds(int value)
        {
            return new NumericUpDown { Minimum = 1, Maximum = 86400, Value = value, Width = 110 };
        }

        public PanelForm(bool minimized)
        {
            Text = AppName;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            Icon = SystemIcons.Application;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Padding = new Padding(16) };
            var note = new Label { Text = "使用电池供电时开始倒计时，恢复供电即取消。", AutoSize = true, Margin = new Padding(3, 3, 3, 14) };
            layout.Controls.Add(note, 0, 0);
            layout.SetColumnSpan(note, 2);
            layout.Controls.Add(new Label { Text = "检查间隔（秒）", AutoSize = true }, 0, 1);
            layout.Controls.Add(interval, 1, 1);
            layout.Controls.Add(new Label { Text = "关机倒计时（秒）", AutoSize = true }, 0, 2);
            layout.Controls.Add(delay, 1, 2);
            layout.Controls.Add(startup, 0, 3);
            var save = new Button { FlatStyle = FlatStyle.System, Text = "保存并监控", AutoSize = true };
            save.Click += delegate { Save(); };
            layout.Controls.Add(status, 0, 4);
            layout.Controls.Add(save, 1, 4);
            Controls.Add(layout);
            var menu = new ContextMenuStrip();
            menu.Items.Add("打开面板", null, delegate { OpenPanel(); });
            menu.Items.Add("退出", null, delegate { quitting = true; Close(); });
            tray.Icon = Icon;
            tray.Text = AppName;
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { OpenPanel(); };
            tray.Visible = true;
            startup.Checked = File.Exists(shortcut);
            poll.Tick += delegate { CheckPower(); };
            tick.Tick += delegate { UpdateCountdown(); };
            Shown += delegate
            {
                if (!File.Exists(config)) return;
                try
                {
                    var saved = new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(config));
                    if (saved == null || !saved.Valid()) throw new InvalidDataException("秒数必须在 1 至 86400 之间。");
                    interval.Value = saved.checkseconds;
                    delay.Value = saved.countdownseconds;
                    MonitorPower(saved);
                    if (minimized) Hide();
                }
                catch (Exception ex) { MessageBox.Show(this, "读取设置失败，未启动监控：" + ex.Message); }
            };
            Resize += delegate { if (WindowState == FormWindowState.Minimized) Hide(); };
            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (!quitting && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    Hide();
                }
            };
            FormClosed += delegate
            {
                poll.Stop();
                CancelCountdown();
                poll.Dispose();
                tick.Dispose();
                tray.Dispose();
                menu.Dispose();
            };
        }

        void OpenPanel()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        void Save()
        {
            var settings = new Settings { checkseconds = (int)interval.Value, countdownseconds = (int)delay.Value };
            try
            {
                File.WriteAllText(config, new JavaScriptSerializer().Serialize(settings));
                if (startup.Checked)
                {
                    dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                    dynamic link = shell.CreateShortcut(shortcut);
                    link.TargetPath = Application.ExecutablePath;
                    link.WorkingDirectory = Application.StartupPath;
                    link.Arguments = "--tray";
                    link.Save();
                }
                else if (File.Exists(shortcut)) File.Delete(shortcut);
                MonitorPower(settings);
            }
            catch (Exception ex) { MessageBox.Show(this, "未能应用全部设置：" + ex.Message); }
        }

        void MonitorPower(Settings settings)
        {
            CancelCountdown();
            active = settings;
            skipUntilOnline = false;
            poll.Interval = active.checkseconds * 1000;
            poll.Start();
            status.Text = "正在监控";
        }

        bool OnBattery()
        {
            var power = SystemInformation.PowerStatus;
            return power.PowerLineStatus == PowerLineStatus.Offline && power.BatteryChargeStatus != BatteryChargeStatus.Unknown && (power.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) == 0;
        }

        void CheckPower()
        {
            if (SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Online) skipUntilOnline = false;
            if (warning != null || skipUntilOnline || !OnBattery()) return;
            warning = new Form { Icon = this.Icon, Text = AppName, TopMost = true, StartPosition = FormStartPosition.CenterScreen, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false };
            var layout = new FlowLayoutPanel { AutoSize = true, Padding = new Padding(14), FlowDirection = FlowDirection.TopDown, WrapContents = false };
            remaining = new Label { AutoSize = true };
            var buttons = new FlowLayoutPanel { AutoSize = true };
            var cancel = new Button { FlatStyle = FlatStyle.System, Text = "暂不关机", AutoSize = true };
            var now = new Button { FlatStyle = FlatStyle.System, Text = "立即关机", AutoSize = true };
            cancel.Click += delegate { CancelCountdown(); };
            now.Click += delegate { Shutdown(); };
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(now);
            layout.Controls.Add(remaining);
            layout.Controls.Add(buttons);
            warning.Controls.Add(layout);
            warning.FormClosed += delegate
            {
                tick.Stop();
                warning = null;
                skipUntilOnline = SystemInformation.PowerStatus.PowerLineStatus != PowerLineStatus.Online;
            };
            remaining.Text = "正在使用电池，将在 " + active.countdownseconds + " 秒后关机。";
            warning.Show();
            elapsed.Restart();
            tick.Start();
        }

        void UpdateCountdown()
        {
            if (warning == null) return;
            if (!OnBattery())
            {
                CancelCountdown();
                return;
            }
            int left = active.countdownseconds - (int)elapsed.Elapsed.TotalSeconds;
            if (left <= 0) Shutdown();
            else remaining.Text = "正在使用电池，将在 " + left + " 秒后关机。";
        }

        void CancelCountdown()
        {
            tick.Stop();
            if (warning != null) warning.Close();
        }

        void Shutdown()
        {
            CancelCountdown();
            if (!OnBattery()) return;
            try { Process.Start(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "/s /t 0"); }
            catch (Exception ex) { MessageBox.Show("关机失败：" + ex.Message); }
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
                MainForm = new PanelForm(CommandLineArgs.Contains("--tray"));
            }

            protected override void OnStartupNextInstance(StartupNextInstanceEventArgs e)
            {
                ((PanelForm)MainForm).OpenPanel();
            }
        }

        [STAThread]
        static void Main(string[] args)
        {
            new TrayApp().Run(args);
        }
    }
}

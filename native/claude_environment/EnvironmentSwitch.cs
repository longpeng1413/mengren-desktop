using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class EnvironmentSwitch
{
    private const string ToolName = "Claude 环境切换";
    internal static readonly string StateDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeEnvironmentSwitch");
    private static readonly string ZoneSnapshot = Path.Combine(StateDirectory, "DailyTimeZone.txt");
    private const string PacificZone = "Pacific Standard Time";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--self-test") return SelfTest();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (args.Length == 0)
        {
            ShowSwitchPanel();
            return 0;
        }
        if (args.Length != 1 || (args[0] != "--apply" && args[0] != "--restore")) return 2;
        try
        {
            // Older desktop shortcuts use the same lock and snapshots.
            using (var mutex = new Mutex(false, @"Local\ClaudeEnvironmentSwitch"))
            {
                bool acquired;
                try { acquired = mutex.WaitOne(0); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired)
                    throw new InvalidOperationException("切换窗口已经打开，请先完成当前操作。");
                try { Switch(args[0] == "--apply"); }
                finally { mutex.ReleaseMutex(); }
            }
            return 0;
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, ToolName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
    }

    private static void Switch(bool apply)
    {
        bool protectionAlreadyActive = ClaudeGuardActivation.ReadActive() != null;
        bool configured = ClaudeGuardActivation.IsConfigured;
        if (apply)
        {
            if (configured) ClaudeGuardActivation.Enable();
            else CheckProxyListener();
        }
        else if (protectionAlreadyActive) ClaudeGuardActivation.Disable();
        try
        {
            bool changed = ChangeEnvironment(apply, ZoneSnapshot, EdgeLanguageSwitch.HasSnapshot, CurrentZone, SetZone, EdgeLanguageSwitch.Apply);
            if (apply && configured)
            {
                Process.Start(new ProcessStartInfo {
                    FileName = ClaudeGuardActivation.LocalGuard, Arguments = "--browser",
                    UseShellExecute = false, CreateNoWindow = true
                }).Dispose();
                Notify("已应用 Claude 环境和专用代理。\n在 T3 Code 中选择原来的 Claude 提供方，即可使用受保护的会话。");
            }
            else if (apply)
                Notify("已应用原有时区和语言设置。此电脑尚未配置专用断线保护。");
            else if (changed || protectionAlreadyActive)
                Notify(protectionAlreadyActive ? "已停用 Claude 保护，并恢复切换前的设置。" :
                    "已恢复此电脑切换前的时区和 Edge 语言。");
            else Notify("这台电脑当前没有待恢复的 Claude 环境。");
        }
        catch
        {
            if (apply && configured && !protectionAlreadyActive) ClaudeGuardActivation.Disable();
            throw;
        }
    }

    private static bool ChangeEnvironment(bool apply, string stateFile, Func<bool> hasEdgeSnapshot,
        Func<string> readZone, Action<string> setZone, Action<bool> changeEdge)
    {
        var originalZone = readZone();
        var hasZoneSnapshot = File.Exists(stateFile);
        var legacySnapshot = hasEdgeSnapshot();
        if (!apply && !hasZoneSnapshot && !legacySnapshot) return false;
        var pairedZone = hasZoneSnapshot ? File.ReadAllText(stateFile).Trim()
            : legacySnapshot ? "China Standard Time" : originalZone;
        TimeZoneInfo.FindSystemTimeZoneById(pairedZone);
        if (apply && !hasZoneSnapshot)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(stateFile));
            var pending = stateFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(pending, pairedZone, new UTF8Encoding(false));
                File.Move(pending, stateFile);
            }
            finally { if (File.Exists(pending)) File.Delete(pending); }
        }
        try
        {
            setZone(apply ? PacificZone : pairedZone);
            changeEdge(apply);
        }
        catch (Exception changeError)
        {
            try { setZone(originalZone); }
            catch (Exception restoreError)
            {
                throw new InvalidOperationException("环境切换失败，且时区回退未完成，请再次尝试恢复。",
                    new AggregateException(changeError, restoreError));
            }
            if (apply && !hasZoneSnapshot && !hasEdgeSnapshot()) File.Delete(stateFile);
            throw;
        }
        if (!apply && hasZoneSnapshot) File.Delete(stateFile);
        return true;
    }

    private static void ShowSwitchPanel()
    {
        using (var window = new Form())
        using (var layout = new TableLayoutPanel())
        {
            window.Text = ToolName;
            window.StartPosition = FormStartPosition.CenterScreen;
            window.FormBorderStyle = FormBorderStyle.FixedDialog;
            window.MinimizeBox = false;
            window.MaximizeBox = false;
            window.ClientSize = new System.Drawing.Size(426, 155);
            layout.Dock = DockStyle.Fill;
            layout.Padding = new Padding(14);
            layout.ColumnCount = 1;
            layout.RowCount = 2;
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            window.Controls.Add(layout);
            AddAction(layout, "应用 Claude 环境 · 洛杉矶时间", "--apply");
            AddAction(layout, "恢复日常环境 · 恢复切换前的设置", "--restore");
            Application.Run(window);
        }
    }

    private static void AddAction(TableLayoutPanel layout, string label, string operation)
    {
        var button = new Button { Text = label, Dock = DockStyle.Fill, Margin = new Padding(0, 5, 0, 5) };
        button.Click += (sender, args) =>
        {
            Process.Start(new ProcessStartInfo {
                FileName = Application.ExecutablePath, Arguments = operation,
                UseShellExecute = false, CreateNoWindow = true
            }).Dispose();
        };
        layout.Controls.Add(button);
    }

    private static void CheckProxyListener()
    {
        var port = 7897;
        var destination = new Uri("https://claude.ai/");
        var local = WebRequest.GetSystemWebProxy().GetProxy(destination);
        if (local != null && local.IsLoopback) port = local.Port;
        else
        {
            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
            {
                if (key != null && Equals(key.GetValue("ProxyEnable"), 1))
                {
                    var server = key.GetValue("ProxyServer") as string ?? "";
                    foreach (var item in server.Split(';'))
                    {
                        var parts = item.Split(new[] { '=' }, 2);
                        if (parts.Length == 2 && parts[0] != "https" && parts[0] != "http") continue;
                        var endpoint = parts[parts.Length - 1];
                        Uri address;
                        if (Uri.TryCreate("http://" + endpoint, UriKind.Absolute, out address) && address.IsLoopback)
                        {
                            port = address.Port;
                            if (parts.Length == 1 || parts[0] == "https") break;
                        }
                    }
                }
            }
        }
        using (var client = new TcpClient())
        {
            try
            {
                if (client.ConnectAsync("127.0.0.1", port).Wait(1000) && client.Connected) return;
            }
            catch (AggregateException) { }
        }
        throw new InvalidOperationException("没有找到正在监听的 Clash 本机代理。请先启动 Clash 并选中 Claude 分流配置。");
    }

    private static string CurrentZone()
    {
        TimeZoneInfo.ClearCachedData();
        return TimeZoneInfo.Local.Id;
    }

    private static void SetZone(string zone)
    {
        if (CurrentZone() == zone) return;
        var tool = Path.Combine(Environment.SystemDirectory, "tzutil.exe");
        using (var process = Process.Start(new ProcessStartInfo(tool, "/s \"" + zone + "\"") {
            UseShellExecute = false, CreateNoWindow = true
        }))
        {
            if (process == null || !process.WaitForExit(5000) || process.ExitCode != 0 || CurrentZone() != zone)
                throw new InvalidOperationException("Windows 未能确认时区切换。");
        }
    }

    private static void Notify(string message)
    {
        MessageBox.Show(message, ToolName, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static int SelfTest()
    {
        var temp = Path.Combine(Path.GetTempPath(), "claude-switch-test-" + Guid.NewGuid().ToString("N"));
        var activeZone = "Tokyo Standard Time";
        bool edgeSnapshot = false;
        Func<string> read = () => activeZone;
        Action<string> write = value => activeZone = value;
        Action<bool> edge = value => edgeSnapshot = value;
        Func<bool> hasEdge = () => edgeSnapshot;
        try
        {
            if (ChangeEnvironment(false, temp, hasEdge, read, write, edge)) return 2;
            ChangeEnvironment(true, temp, hasEdge, read, write, edge);
            ChangeEnvironment(true, temp, hasEdge, read, write, edge);
            if (!edgeSnapshot || activeZone != PacificZone || File.ReadAllText(temp) != "Tokyo Standard Time") return 3;
            ChangeEnvironment(false, temp, hasEdge, read, write, edge);
            if (edgeSnapshot || activeZone != "Tokyo Standard Time" || File.Exists(temp)) return 4;
            try
            {
                ChangeEnvironment(true, temp, hasEdge, read, write, _ => { throw new IOException(); });
                return 5;
            }
            catch (IOException)
            {
                if (activeZone != "Tokyo Standard Time" || File.Exists(temp)) return 6;
            }
            return 0;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

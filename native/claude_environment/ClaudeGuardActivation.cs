using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

internal static class ClaudeGuardActivation
{
    internal sealed class Install
    {
        public string CoreExecutable { get; set; }
        public string CoreConfig { get; set; }
        public string ClaudeExecutable { get; set; }
        public int Port { get; set; }
    }

    internal sealed class Active
    {
        public int CorePid { get; set; }
        public long CoreStartUtcTicks { get; set; }
        public int Port { get; set; }
        public string PreviousClaudePath { get; set; }
        public bool ReceivedPreviousClaudePath { get; set; }
    }

    internal sealed class ProjectGrant
    {
        public string Path { get; set; }
        public string ContainerSid { get; set; }
    }

    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
    private static readonly string Root =
#if CLAUDE_QA
        Environment.GetEnvironmentVariable("CLAUDE_GUARD_QA_ROOT");
#else
        Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeEnvironmentSwitch", "Protected");
#endif
    internal static readonly string ActivePath = Path.Combine(Root, "active.json");
    internal static readonly string InstallPath = Path.Combine(Root, "installation.json");
    internal static readonly string SettingsProfile = Path.Combine(Root, "ClaudeProfile");
    private static readonly string T3Path =
#if CLAUDE_QA
        Environment.GetEnvironmentVariable("CLAUDE_GUARD_QA_T3");
#else
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".t3", "userdata", "settings.json");
#endif
    internal static readonly string LocalGuard = Path.Combine(Root, "Runtime", "GuardedClaude.exe");
    private static readonly string ProjectGrantPath = Path.Combine(Root, "project-grants.json");
    internal const string ProjectGrantLock = @"Local\MengrenClaudeDirectoryPermissions";
    internal static bool IsConfigured { get { return Directory.Exists(Root); } }

    internal static Install ReadInstallation()
    {
        var config = Json.Deserialize<Install>(File.ReadAllText(InstallPath));
        if (config == null || config.Port < 1024 || config.Port > 65535 ||
            !File.Exists(config.CoreExecutable) || !File.Exists(config.CoreConfig) ||
            !File.Exists(config.ClaudeExecutable) || !File.Exists(LocalGuard))
            throw new InvalidOperationException("Claude 保护所需的本地组件未准备好。");
        return config;
    }

    internal static Active ReadActive()
    {
        if (!File.Exists(ActivePath)) return null;
        return Json.Deserialize<Active>(File.ReadAllText(ActivePath));
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int length, bool order, int family,
        int tableClass, uint reserved);

    internal static bool OwnsListener(int port, int pid)
    {
        int length = 0;
        if (GetExtendedTcpTable(IntPtr.Zero, ref length, false, 2, 3, 0) != 122 || length <= 4) return false;
        IntPtr table = Marshal.AllocHGlobal(length);
        try
        {
            if (GetExtendedTcpTable(table, ref length, false, 2, 3, 0) != 0) return false;
            int rows = Marshal.ReadInt32(table);
            if (rows < 0 || rows > (length - 4) / 24) return false;
            int address = BitConverter.ToInt32(IPAddress.Loopback.GetAddressBytes(), 0);
            for (int i = 0; i < rows; i++)
            {
                int offset = 4 + i * 24;
                if (Marshal.ReadInt32(table, offset + 4) == address &&
                    unchecked((ushort)IPAddress.NetworkToHostOrder((short)Marshal.ReadInt32(table, offset + 8))) == port &&
                    Marshal.ReadInt32(table, offset + 20) == pid) return true;
            }
            return false;
        }
        finally { Marshal.FreeHGlobal(table); }
    }

    internal static Process GetOwnedCore(Active active, Install install)
    {
        if (active == null || active.Port != install.Port) return null;
        Process process = null;
        try
        {
            process = Process.GetProcessById(active.CorePid);
            if (!process.HasExited && process.StartTime.ToUniversalTime().Ticks == active.CoreStartUtcTicks &&
                String.Equals(Path.GetFullPath(process.MainModule.FileName), Path.GetFullPath(install.CoreExecutable),
                    StringComparison.OrdinalIgnoreCase))
                return process;
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        if (process != null) process.Dispose();
        return null;
    }

    private static string Quote(string path)
    {
        if (path.IndexOf('"') >= 0) throw new ArgumentException("Invalid Windows file name.");
        return "\"" + path + "\"";
    }

    private static bool Ready(int port)
    {
        var url = "http://127.0.0.1:" + port;
        var executable = Path.Combine(Environment.SystemDirectory, "curl.exe");
        using (var curl = Process.Start(new ProcessStartInfo {
            FileName = executable, CreateNoWindow = true, UseShellExecute = false,
            Arguments = "--disable --noproxy \"\" --silent --connect-timeout 3 --max-time 6 --proxy " +
                url + " --output NUL --write-out \"%{http_connect}:%{http_code}\" https://api.anthropic.com/",
            RedirectStandardOutput = true, RedirectStandardError = true
        }))
        {
            var stdout = curl.StandardOutput.ReadToEndAsync();
            var stderr = curl.StandardError.ReadToEndAsync();
            if (!curl.WaitForExit(7200))
            {
                curl.Kill();
                curl.WaitForExit(1000);
                return false;
            }
            if (curl.ExitCode != 0 || !stdout.Wait(800)) return false;
            return stdout.Result.StartsWith("200:", StringComparison.Ordinal) &&
                stdout.Result.Length == 7 && stdout.Result[4] != '0';
        }
    }

    private static Dictionary<string, object> GetDictionary(Dictionary<string, object> value, string key)
    {
        object child;
        if (value == null || !value.TryGetValue(key, out child)) return null;
        return child as Dictionary<string, object>;
    }

    private static Dictionary<string, object> LookupClaude(Dictionary<string, object> settings)
    {
        var provider = GetDictionary(GetDictionary(settings, "providerInstances"), "claudeAgent");
        var config = GetDictionary(provider, "config");
        if (config == null) throw new InvalidOperationException("找不到 T3 Code 的 Claude 提供方配置。");
        return config;
    }

    private static void AtomicWrite(string path, string text)
    {
        string pending = path + "." + Guid.NewGuid().ToString("N") + ".pending";
        try
        {
            File.WriteAllText(pending, text, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(pending, path, null, false);
            else File.Move(pending, path);
        }
        finally { if (File.Exists(pending)) File.Delete(pending); }
    }

    private static void RestoreProvider(Active active)
    {
        var settings = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(T3Path));
        var provider = LookupClaude(settings);
        object value;
        if (!provider.TryGetValue("binaryPath", out value) ||
            !String.Equals(value as string, LocalGuard, StringComparison.OrdinalIgnoreCase))
            return;
        if (active.ReceivedPreviousClaudePath) provider["binaryPath"] = active.PreviousClaudePath;
        else provider.Remove("binaryPath");
        AtomicWrite(T3Path, Json.Serialize(settings));
    }

    internal static void RememberProjectGrant(string directory, SecurityIdentifier account)
    {
        string path = Path.GetFullPath(directory);
        var grants = ReadProjectGrants();
        foreach (var entry in grants)
            if (String.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase) &&
                String.Equals(entry.ContainerSid, account.Value, StringComparison.Ordinal)) return;
        grants.Add(new ProjectGrant { Path = path, ContainerSid = account.Value });
        AtomicWrite(ProjectGrantPath, Json.Serialize(grants));
    }

    private static List<ProjectGrant> ReadProjectGrants()
    {
        return File.Exists(ProjectGrantPath) ? Json.Deserialize<List<ProjectGrant>>(File.ReadAllText(ProjectGrantPath)) :
            new List<ProjectGrant>();
    }

    private static void RestoreProjectGrants()
    {
        if (!File.Exists(ProjectGrantPath)) return;
        using (var gate = new Mutex(false, ProjectGrantLock))
        {
            try { gate.WaitOne(); } catch (AbandonedMutexException) { }
            try
            {
                foreach (var entry in ReadProjectGrants())
                {
                    if (!Directory.Exists(entry.Path)) continue;
                    var account = new SecurityIdentifier(entry.ContainerSid);
                    var path = new DirectoryInfo(entry.Path);
                    var permissions = path.GetAccessControl(AccessControlSections.Access);
                    foreach (FileSystemAccessRule rule in permissions.GetAccessRules(true, false, typeof(SecurityIdentifier)))
                        if (rule.IdentityReference.Equals(account)) permissions.RemoveAccessRuleSpecific(rule);
                    path.SetAccessControl(permissions);
                }
                File.Delete(ProjectGrantPath);
            }
            finally { gate.ReleaseMutex(); }
        }
    }

    internal static void Enable()
    {
        var installation = ReadInstallation();
        var previous = ReadActive();
        if (previous != null)
        {
            using (var existing = GetOwnedCore(previous, installation))
            {
                if (existing != null && OwnsListener(previous.Port, existing.Id) && Ready(previous.Port))
                {
                    object current;
                    var providerConfig = LookupClaude(Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(T3Path)));
                    if (providerConfig.TryGetValue("binaryPath", out current) &&
                        String.Equals(current as string, LocalGuard, StringComparison.OrdinalIgnoreCase)) return;
                    throw new InvalidOperationException("T3 Code 的 Claude 路径已被其他操作修改，请先恢复日常环境。");
                }
            }
            Disable();
        }
#if !CLAUDE_QA
        if (Process.GetProcessesByName("T3 Code (Beta)").Length != 0)
            throw new InvalidOperationException("请先结束 T3 Code 中的会话并退出 T3 Code，再应用保护。");
#endif

        var settings = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(T3Path));
        var provider = LookupClaude(settings);
        object original;
        bool received = provider.TryGetValue("binaryPath", out original);
        if (received && !(original is string))
            throw new InvalidOperationException("Claude 提供方的可执行文件设置无法安全备份。");
        Directory.CreateDirectory(SettingsProfile);
        using (var core = Process.Start(new ProcessStartInfo {
            FileName = installation.CoreExecutable, UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(installation.CoreConfig),
            Arguments = "-d " + Quote(Path.GetDirectoryName(installation.CoreConfig)) + " -f " + Quote(installation.CoreConfig)
        }))
        {
            bool success = false;
            var active = new Active {
                CorePid = core.Id, CoreStartUtcTicks = core.StartTime.ToUniversalTime().Ticks,
                Port = installation.Port, PreviousClaudePath = original as string, ReceivedPreviousClaudePath = received
            };
            try
            {
                for (int attempt = 0; attempt < 20 && !core.HasExited && !OwnsListener(installation.Port, core.Id); attempt++)
                    Thread.Sleep(200);
                if (core.HasExited || !OwnsListener(installation.Port, core.Id) ||
                    !Ready(installation.Port) || !OwnsListener(installation.Port, core.Id))
                    throw new InvalidOperationException("独立代理没有通过 Claude 连通性检测。");
                AtomicWrite(ActivePath, Json.Serialize(active));
                provider["binaryPath"] = LocalGuard;
                AtomicWrite(T3Path, Json.Serialize(settings));
                success = true;
            }
            finally
            {
                if (!success)
                {
                    if (!core.HasExited) { core.Kill(); core.WaitForExit(1800); }
                    if (File.Exists(ActivePath))
                    {
                        RestoreProvider(active);
                        File.Delete(ActivePath);
                    }
                }
            }
        }
    }

    internal static void Disable()
    {
        var active = ReadActive();
        if (active == null) return;
        var installation = ReadInstallation();
        using (var core = GetOwnedCore(active, installation))
        {
            if (core != null && !core.HasExited) { core.Kill(); core.WaitForExit(1800); }
        }
#if !CLAUDE_QA
        if (Process.GetProcessesByName("T3 Code (Beta)").Length != 0)
            throw new InvalidOperationException("专用代理已停止。请结束并退出 T3 Code 后再次恢复日常环境。");
#endif
        RestoreProvider(active);
        RestoreProjectGrants();
        File.Delete(ActivePath);
    }
}

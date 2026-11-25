using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

internal static class GuardedClaude
{
    private static readonly string Container = "MengrenDesktop.ClaudeEnvironment"
#if CLAUDE_QA
        + ".QA." + Environment.GetEnvironmentVariable("CLAUDE_GUARD_QA_ID")
#endif
        ;
    [StructLayout(LayoutKind.Sequential)]
    private struct Capabilities
    {
        public IntPtr Sid, Array;
        public int Count, Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short Show, ReservedSize;
        public IntPtr Reserved2, Input, Output, Error, AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Proc
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public UIntPtr WorkingSetMin, WorkingSetMax;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint Priority, SchedulingClass;
        public ulong ReadOperations, WriteOperations, OtherOperations, BytesRead, BytesWritten, OtherBytes;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int informationClass, ref JobLimits limits, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr thread);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int CreateAppContainerProfile(string name, string description, string details,
        IntPtr capabilities, int count, out IntPtr sid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int DeleteAppContainerProfile(string name);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertSidToStringSid(IntPtr sid, out IntPtr text);

    [DllImport("advapi32.dll")]
    private static extern IntPtr FreeSid(IntPtr sid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr pointer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, int flags, IntPtr key, IntPtr value,
        IntPtr size, IntPtr previous, IntPtr returned);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processSecurity,
        IntPtr threadSecurity, bool inheritHandles, uint flags, IntPtr environment, string directory,
        ref StartupInfo startup, out Proc process);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int id);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(IntPtr handle, out uint code);

    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(IntPtr handle, uint code);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private static string Quote(string value)
    {
        var result = new StringBuilder("\"");
        int backslashes = 0;
        foreach (char character in value)
        {
            if (character == '\\') { backslashes++; continue; }
            result.Append('\\', character == '"' ? backslashes * 2 + 1 : backslashes);
            result.Append(character);
            backslashes = 0;
        }
        return result.Append('\\', backslashes * 2).Append('"').ToString();
    }

    private static string Arguments(string[] values)
    {
        return string.Join(" ", Array.ConvertAll(values, Quote));
    }

    private static int RunInContainer(string exe, string state, string[] args, IntPtr sid, bool console, Func<bool> active)
    {
        var size = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, console ? 2 : 1, 0, ref size);
        var list = Marshal.AllocHGlobal(size);
        var caps = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(Capabilities)));
        var handles = new[] { GetStdHandle(-10), GetStdHandle(-11), GetStdHandle(-12) };
        var nativeHandles = Marshal.AllocHGlobal(IntPtr.Size * handles.Length);
        try
        {
            if (!InitializeProcThreadAttributeList(list, console ? 2 : 1, 0, ref size)) throw new Win32Exception();
            try
            {
                Marshal.StructureToPtr(new Capabilities { Sid = sid }, caps, false);
                if (!UpdateProcThreadAttribute(list, 0, new IntPtr(0x00020009), caps,
                    new IntPtr(Marshal.SizeOf(typeof(Capabilities))), IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception();
                if (console) foreach (var handle in handles)
                {
                    if (handle == IntPtr.Zero || handle.ToInt64() == -1 ||
                        !SetHandleInformation(handle, 1, 1)) throw new Win32Exception();
                }
                if (console)
                {
                    Marshal.Copy(handles, 0, nativeHandles, handles.Length);
                    if (!UpdateProcThreadAttribute(list, 0, new IntPtr(0x00020002), nativeHandles,
                        new IntPtr(IntPtr.Size * handles.Length), IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception();
                }
                var startup = new StartupInfo {
                    Size = Marshal.SizeOf(typeof(StartupInfo)), Flags = console ? 0x100 : 0, AttributeList = list,
                    Input = handles[0], Output = handles[1], Error = handles[2]
                };
                Proc child;
                if (!CreateProcess(exe, new StringBuilder(Quote(exe) + " " + Arguments(args)),
                    IntPtr.Zero, IntPtr.Zero, console, 0x08080004, IntPtr.Zero, state, ref startup, out child))
                    throw new Win32Exception();
                IntPtr job = IntPtr.Zero;
                try
                {
                    job = CreateJobObject(IntPtr.Zero, null);
                    var limits = new JobLimits { Flags = 0x2000 };
                    if (job == IntPtr.Zero || !SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf(typeof(JobLimits))) ||
                        !AssignProcessToJobObject(job, child.Process) || ResumeThread(child.Thread) == uint.MaxValue)
                    {
                        var launchError = new Win32Exception();
                        TerminateProcess(child.Process, 125);
                        throw launchError;
                    }
                    while (WaitForSingleObject(child.Process, 1000) == 258)
                    {
                        if (active()) continue;
                        TerminateProcess(child.Process, 120);
                        WaitForSingleObject(child.Process, 1000);
                        return 120;
                    }
                    uint result;
                    if (!GetExitCodeProcess(child.Process, out result)) throw new Win32Exception();
                    return unchecked((int)result);
                }
                finally
                {
                    if (job != IntPtr.Zero) CloseHandle(job);
                    CloseHandle(child.Thread);
                    CloseHandle(child.Process);
                }
            }
            finally { DeleteProcThreadAttributeList(list); }
        }
        finally
        {
            Marshal.FreeHGlobal(nativeHandles);
            Marshal.FreeHGlobal(caps);
            Marshal.FreeHGlobal(list);
        }
    }


    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int type, out int value, int size, out int returned);

    [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
    private static extern bool GetTokenBuffer(IntPtr token, int type, IntPtr buffer, int size, out int returned);

    [DllImport("advapi32.dll")]
    private static extern bool EqualSid(IntPtr left, IntPtr right);

    private static bool InContainer()
    {
        IntPtr token;
        if (!OpenProcessToken(GetCurrentProcess(), 8, out token)) return false;
        try
        {
            int value, returned;
            if (!GetTokenInformation(token, 29, out value, sizeof(int), out returned) || value == 0) return false;
            GetTokenBuffer(token, 31, IntPtr.Zero, 0, out returned);
            if (returned < IntPtr.Size) return false;
            var buffer = Marshal.AllocHGlobal(returned);
            var expected = IntPtr.Zero;
            try
            {
                if (!GetTokenBuffer(token, 31, buffer, returned, out returned) ||
                    DeriveAppContainerSidFromAppContainerName(Container, out expected) != 0) return false;
                var installed = Marshal.ReadIntPtr(buffer);
                return installed != IntPtr.Zero && EqualSid(installed, expected);
            }
            finally
            {
                if (expected != IntPtr.Zero) FreeSid(expected);
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally { CloseHandle(token); }
    }

    private static bool UseAuthority(string value)
    {
        if (value.Length > 259 || !value.EndsWith(":443", StringComparison.Ordinal))
            return false;
        var host = value.Substring(0, value.Length - 4);
        return Uri.CheckHostName(host) == UriHostNameType.Dns &&
            host.IndexOf('.') > 0 && !host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) &&
            !host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) &&
            !host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase);
    }

    private static void GrantDirectory(string path, SecurityIdentifier sid, FileSystemRights rights, bool inherit)
    {
        var directory = new DirectoryInfo(path);
        var existing = directory.GetAccessControl(AccessControlSections.Access);
        var flags = inherit ? InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit : InheritanceFlags.None;
        existing.AddAccessRule(new FileSystemAccessRule(sid, rights, flags, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(existing);
    }

    private static bool SamePath(string left, string right)
    {
        return String.Equals(Path.GetFullPath(left).TrimEnd('\\'), Path.GetFullPath(right).TrimEnd('\\'),
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool EligibleProject(string path)
    {
#if CLAUDE_QA
        string fixture = Environment.GetEnvironmentVariable("CLAUDE_GUARD_QA_PROJECT");
        if (!String.IsNullOrEmpty(fixture) && SamePath(path, fixture)) return Directory.Exists(path);
#endif
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var profileData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Directory.Exists(path) && !SamePath(path, Path.GetPathRoot(path)) &&
            !SamePath(path, home) && !SamePath(path, Path.GetDirectoryName(home)) &&
            !path.StartsWith(windows + "\\", StringComparison.OrdinalIgnoreCase) &&
            !SamePath(path, windows) &&
            !path.StartsWith(profileData + "\\", StringComparison.OrdinalIgnoreCase) &&
            !SamePath(path, profileData);
    }

    private static Socket ConnectCore(ClaudeGuardActivation.Active active, ClaudeGuardActivation.Install install)
    {
        using (var core = ClaudeGuardActivation.GetOwnedCore(active, install))
        {
            if (core == null || !ClaudeGuardActivation.OwnsListener(active.Port, core.Id))
                throw new IOException("Protected proxy is inactive.");
        }
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            var connect = socket.BeginConnect(IPAddress.Loopback, active.Port, null, null);
            using (var completed = connect.AsyncWaitHandle)
            {
                if (!completed.WaitOne(3500)) throw new IOException("Protected proxy connection timed out.");
                socket.EndConnect(connect);
            }
            if (!ClaudeGuardActivation.OwnsListener(active.Port, active.CorePid))
                throw new IOException("The protected proxy no longer owns its endpoint.");
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    private static void Pump(Stream source, Stream target)
    {
        try
        {
            var buffer = new byte[4096];
            int length;
            while ((length = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                target.Write(buffer, 0, length);
                target.Flush();
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) { process.Kill(); process.WaitForExit(1500); } }
        catch (InvalidOperationException) { }
    }

    private static int RunClaude(string executable, string project, string state, int port,
        WaitHandle unavailable, string[] args)
    {
        var run = new ProcessStartInfo {
            FileName = executable, WorkingDirectory = project, Arguments = Arguments(args),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        var env = run.EnvironmentVariables;
        foreach (var name in new[] { "ALL_PROXY", "NO_PROXY", "HTTP_PROXY", "HTTPS_PROXY", "ANTHROPIC_BASE_URL",
            "CLAUDE_CODE_OAUTH_TOKEN", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_API_KEY" })
            env.Remove(name);
        env["ANTHROPIC_BASE_URL"] = "https://api.anthropic.com";
        env["CLAUDE_CONFIG_DIR"] = ClaudeGuardActivation.SettingsProfile;
        env["HTTP_PROXY"] = "http://127.0.0.1:" + port;
        env["HTTPS_PROXY"] = env["HTTP_PROXY"];
        env["NO_PROXY"] = "127.0.0.1,localhost";
        env["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";
        env["TEMP"] = state;
        env["TMP"] = state;
#if CLAUDE_QA
        env["ANTHROPIC_API_KEY"] = "deliberately-invalid-guard-candidate-test";
        env["CLAUDE_CODE_SIMPLE"] = "1";
        env["API_TIMEOUT_MS"] = "4500";
#endif
        using (var child = Process.Start(run))
        {
            var input = new Thread(() => {
                Pump(Console.OpenStandardInput(), child.StandardInput.BaseStream);
                try { child.StandardInput.Close(); } catch (InvalidOperationException) { } catch (IOException) { }
            }) { IsBackground = true };
            var output = new Thread(() => Pump(child.StandardOutput.BaseStream, Console.OpenStandardOutput())) { IsBackground = true };
            var error = new Thread(() => Pump(child.StandardError.BaseStream, Console.OpenStandardError())) { IsBackground = true };
            input.Start(); output.Start(); error.Start();
            while (!child.WaitForExit(150))
            {
                if (!unavailable.WaitOne(0)) continue;
                Kill(child);
                output.Join(1000); error.Join(1000);
                Console.Error.WriteLine("Claude 专用代理不可用，本次会话已关闭。");
                return 120;
            }
            output.Join(1000); error.Join(1000);
            return child.ExitCode;
        }
    }

    private static int Browser(int port)
    {
        using (var window = new Form())
        using (var web = new WebView2())
        {
            window.Text = "Claude 受保护浏览器";
            window.Width = 1150;
            window.Height = 790;
            window.StartPosition = FormStartPosition.CenterScreen;
            web.Dock = DockStyle.Fill;
            window.Controls.Add(web);
#if CLAUDE_QA
            window.ShowInTaskbar = false;
            window.Opacity = 0;
#endif
            window.Shown += async (sender, args) =>
            {
                try
                {
                    var options = new CoreWebView2EnvironmentOptions();
                    options.Language = "en-US";
                    options.AdditionalBrowserArguments = "--proxy-server=http://127.0.0.1:" + port + " --disable-quic";
                    var profile = Path.Combine(ClaudeGuardActivation.SettingsProfile, "Browser");
                    var environment = await CoreWebView2Environment.CreateAsync(null, profile, options);
                    await web.EnsureCoreWebView2Async(environment);
                    web.CoreWebView2.NewWindowRequested += (eventSender, request) =>
                    {
                        request.Handled = true;
                        Uri location;
                        if (Uri.TryCreate(request.Uri, UriKind.Absolute, out location) &&
                            (location.Scheme == "https" || location.IsLoopback))
                            web.CoreWebView2.Navigate(location.AbsoluteUri);
                    };
#if CLAUDE_QA
                    web.CoreWebView2.NavigationCompleted += async (eventSender, result) =>
                    {
                        var dom = await web.CoreWebView2.ExecuteScriptAsync("Boolean(document.body && document.title && /claude|anthropic/i.test(document.title) && document.body.innerText.trim().length > 50)");
                        File.WriteAllText(Environment.GetEnvironmentVariable("CLAUDE_GUARD_QA_BROWSER"),
                            result.HttpStatusCode + ":" + result.IsSuccess + ":" + dom);
                        window.Close();
                    };
                    web.CoreWebView2.Navigate("https://claude.ai/login");
#else
                    web.CoreWebView2.Navigate("https://claude.ai/");
#endif
                }
                catch (Exception error)
                {
#if CLAUDE_QA
                    File.WriteAllText(Environment.GetEnvironmentVariable("CLAUDE_GUARD_QA_BROWSER"), "startup:" + error.GetBaseException().Message);
#else
                    MessageBox.Show(window, error.GetBaseException().Message, "无法启动受保护浏览器");
#endif
                    window.Close();
                }
            };
            Application.Run(window);
            return 0;
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
#if CLAUDE_QA
            if (args.Length == 1 && args[0] == "--qa-remove-profile")
                return DeleteAppContainerProfile(Container);
#endif
            if (args.Length >= 4 && args[0] == "--guard-child")
            {
                if (!InContainer()) throw new InvalidOperationException("拒绝在 Windows 隔离容器之外启动 Claude。");
                string state = args[1];
                bool useBrowser = args[2] == "browser";
                string executable = args[3];
                var remaining = new string[args.Length - 4];
                Array.Copy(args, 4, remaining, 0, remaining.Length);
                using (var failure = new ManualResetEvent(false))
                using (var relay = ProtectedProxyRelay.StartRestricted(Path.Combine(state, "relay.sock"),
                    UseAuthority, () => failure.Set()))
                    return useBrowser ? Browser(relay.Port) :
                        RunClaude(executable, Environment.CurrentDirectory, state, relay.Port, failure, remaining);
            }

            bool browser = args.Length == 1 && args[0] == "--browser";
            var installation = ClaudeGuardActivation.ReadInstallation();
            var active = ClaudeGuardActivation.ReadActive();
            Func<bool> running = () =>
            {
                using (var core = ClaudeGuardActivation.GetOwnedCore(active, installation))
                    return core != null && ClaudeGuardActivation.OwnsListener(active.Port, core.Id);
            };
            if (!running()) throw new InvalidOperationException("Claude 保护未运行或专用代理已关闭。");

            string executablePath = typeof(GuardedClaude).Assembly.Location;
            string runtime = Path.GetDirectoryName(executablePath);
            string cliDirectory = Path.GetDirectoryName(installation.ClaudeExecutable);
            string project = Environment.CurrentDirectory;
            if (!browser && !EligibleProject(project) &&
                !(args.Length == 1 && (args[0] == "--version" || args[0] == "--help")))
                throw new IOException("无法把当前目录授予 Claude。请从 T3 中打开一个具体项目后重试。");
            if (browser || !EligibleProject(project)) project = ClaudeGuardActivation.SettingsProfile;
            var id = IntPtr.Zero;
            int status = CreateAppContainerProfile(Container, Container, "Mengren desktop protected Claude",
                IntPtr.Zero, 0, out id);
            if (status == unchecked((int)0x800700B7))
                status = DeriveAppContainerSidFromAppContainerName(Container, out id);
            if (status != 0) Marshal.ThrowExceptionForHR(status);
            string temp = Path.Combine(Path.GetTempPath(), "mrc-" + Guid.NewGuid().ToString("N").Substring(0, 10));
            Directory.CreateDirectory(temp);
            try
            {
                IntPtr text;
                if (!ConvertSidToStringSid(id, out text)) throw new Win32Exception();
                SecurityIdentifier sid;
                try { sid = new SecurityIdentifier(Marshal.PtrToStringUni(text)); } finally { LocalFree(text); }
                using (var aclMutex = new Mutex(false, ClaudeGuardActivation.ProjectGrantLock))
                {
                    try { aclMutex.WaitOne(); } catch (AbandonedMutexException) { }
                    try
                    {
                        if (!running()) throw new IOException("专用代理已关闭。");
                        GrantDirectory(runtime, sid, FileSystemRights.ReadAndExecute, true);
                        GrantDirectory(cliDirectory, sid, FileSystemRights.ReadAndExecute, true);
                        GrantDirectory(ClaudeGuardActivation.SettingsProfile, sid, FileSystemRights.Modify, true);
                        GrantDirectory(temp, sid, FileSystemRights.Modify, true);
                        if (!SamePath(project, ClaudeGuardActivation.SettingsProfile))
                        {
                            ClaudeGuardActivation.RememberProjectGrant(project, sid);
                            GrantDirectory(project, sid, FileSystemRights.Modify, true);
                        }
                    }
                    finally { aclMutex.ReleaseMutex(); }
                }
                var child = new string[args.Length + 4];
                child[0] = "--guard-child"; child[1] = temp;
                child[2] = browser ? "browser" : "cli"; child[3] = installation.ClaudeExecutable;
                Array.Copy(args, 0, child, 4, args.Length);
                using (var relay = ProtectedProxyRelay.StartHost(Path.Combine(temp, "relay.sock"),
                    () => ConnectCore(active, installation), UseAuthority, () => { }, authority => { }))
                    return RunInContainer(executablePath, project, child, id, !browser, running);
            }
            finally
            {
                FreeSid(id);
                try { Directory.Delete(temp, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        catch (Exception error)
        {
            if (args.Length == 1 && args[0] == "--browser")
                MessageBox.Show(error.GetBaseException().Message, "Claude 环境切换", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else Console.Error.WriteLine(error.GetBaseException().Message);
            return 125;
        }
    }
}

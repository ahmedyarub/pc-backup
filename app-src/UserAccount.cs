using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace BackupApp;

/// <summary>
/// Windows' Administrator protection (on here since 2026-12-19) runs every elevated program under a separate,
/// system-managed admin account (ADMIN_Ahmed) with its own profile, Credential Manager and WSL. An elevated backup
/// therefore cannot see the user's Kopia config, Kopia and rclone (in the user's scoop folder), the passwords Kopia and
/// the e-mail alerts keep in the user's Credential Manager, winget, scoop or the user's WSL distro. The 2026-12-20 02:00
/// backup failed with "Google Drive is not set up yet" because of it.
///
/// So: paths come from the user's own profile (recorded by the app whenever it runs unelevated), the passwords are
/// saved once into the admin account's own Credential Manager (Settings → "Set up elevated backups", one UAC prompt),
/// and wsl.exe, winget and scoop are started as the user, with the user's token taken from Explorer in this session.
/// </summary>
public static class Account
{
    static string OwnProfile => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>True when this process runs as another account than the user's, i.e. the Administrator-protection admin.</summary>
    public static bool IsOtherThanUser => !string.Equals(OwnProfile.TrimEnd('\\'), Paths.UserHome.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Windows' "Administrator protection" (registry TypeOfAdminApprovalMode = 2).</summary>
    public static bool AdminProtectionOn =>
        Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "TypeOfAdminApprovalMode", 0) is int v && v == 2;

    /// <summary>Called by every unelevated start: remembers whose profile holds Kopia, rclone and their configs.</summary>
    public static void RecordUserHome()
    {
        if (Proc.IsAdmin) return;
        var s = AppSettings.Load();
        if (string.Equals(s.UserHome, OwnProfile, StringComparison.OrdinalIgnoreCase)) return;
        s.UserHome = OwnProfile;
        s.Save();
    }

    // ---------- passwords for the admin account ----------

    public const string DriveTarget = "BackupApp/kopia-drive", SsdTarget = "BackupApp/kopia-ssd";

    /// <summary>The Credential Manager entry holding the password of the repository behind this Kopia config.</summary>
    public static string? PasswordTarget(string cfg) =>
        Same(cfg, Paths.DriveConfig) ? DriveTarget : Same(cfg, Paths.SsdConfig) ? SsdTarget : null;

    static bool Same(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    /// <summary>Written by the setup window (as the admin account), read by the unelevated app to show the state.</summary>
    public sealed record SetupState(DateTime Made, bool Drive, bool Ssd, bool Email);
    public static string SetupFile => Path.Combine(Paths.Root, "elevated-setup.json");

    public static SetupState? LoadSetup()
    {
        try { return JsonSerializer.Deserialize<SetupState>(File.ReadAllText(SetupFile)); } catch { return null; }
    }

    /// <summary>Why an elevated run cannot reach this repository, or null when it can try.</summary>
    public static string? ElevatedProblem(string cfg)
    {
        if (!IsOtherThanUser) return null;
        if (PasswordTarget(cfg) is { } t && Secrets.Load(t) is not { Length: > 0 })
            return "Windows' Administrator protection is on, and the elevated backup does not have this repository's password yet " +
                   "(open Backup > Settings > Set up elevated backups)";
        return null;
    }
}

/// <summary>Starts a console program as the signed-in user (from an elevated admin-account process), with its output piped.</summary>
public sealed class UserProcess : IDisposable
{
    readonly SafeProcessHandle process;
    readonly AnonymousPipeServerStream outPipe, errPipe;
    public Stream StandardOutput => outPipe;
    public Stream StandardError => errPipe;
    public int Id { get; }

    UserProcess(SafeProcessHandle p, int id, AnonymousPipeServerStream o, AnonymousPipeServerStream e) { process = p; Id = id; outPipe = o; errPipe = e; }

    public static UserProcess Start(string file, IEnumerable<string> args, IDictionary<string, string>? extraEnv, string cwd)
    {
        using var userToken = UserToken();
        var env = UserEnvironment(userToken);
        if (extraEnv != null) foreach (var kv in extraEnv) env[kv.Key] = kv.Value;
        var exe = Resolve(file, env);
        var cmd = new StringBuilder(Quote(exe));
        foreach (var a in args) cmd.Append(' ').Append(Quote(a));

        var o = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var e = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var si = new STARTUPINFO
        {
            cb = Marshal.SizeOf<STARTUPINFO>(), dwFlags = STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW, wShowWindow = 0,
            hStdOutput = o.ClientSafePipeHandle.DangerousGetHandle(), hStdError = e.ClientSafePipeHandle.DangerousGetHandle(),
        };
        var block = new StringBuilder();
        foreach (var kv in env.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)) block.Append(kv.Key).Append('=').Append(kv.Value).Append('\0');
        block.Append('\0');
        var envPtr = Marshal.StringToHGlobalUni(block.ToString());
        try
        {
            if (!CreateProcessWithTokenW(userToken, 0, null, cmd, CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT, envPtr, cwd, ref si, out var pi))
            {
                o.Dispose(); e.Dispose();
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not start {Path.GetFileName(exe)} as the signed-in user");
            }
            CloseHandle(pi.hThread);
            o.DisposeLocalCopyOfClientHandle(); e.DisposeLocalCopyOfClientHandle();
            return new UserProcess(new SafeProcessHandle(pi.hProcess, true), pi.dwProcessId, o, e);
        }
        finally { Marshal.FreeHGlobal(envPtr); }
    }

    public Task<int> WaitAsync() => Task.Run(() =>
    {
        WaitForSingleObject(process.DangerousGetHandle(), -1);
        return GetExitCodeProcess(process.DangerousGetHandle(), out var code) ? (int)code : -1;
    });

    public void Kill() { try { TerminateProcess(process.DangerousGetHandle(), 1); } catch { } }

    public void Dispose() { process.Dispose(); outPipe.Dispose(); errPipe.Dispose(); }

    /// <summary>A primary token of the signed-in user, duplicated from Explorer in this session.</summary>
    static SafeAccessTokenHandle UserToken()
    {
        int session = Process.GetCurrentProcess().SessionId;
        var explorer = Process.GetProcessesByName("explorer").FirstOrDefault(p => p.SessionId == session)
            ?? throw new Exception("The signed-in user's Explorer is not running in this session, so WSL, winget and scoop cannot be run as them");
        EnablePrivilege("SeDebugPrivilege"); // lets an admin open another user's process token
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, explorer.Id);
        if (h == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open Explorer");
        try
        {
            if (!OpenProcessToken(h, TOKEN_DUPLICATE | TOKEN_QUERY, out var tok)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read the user's token");
            try
            {
                if (!DuplicateTokenEx(tok, MAXIMUM_ALLOWED, IntPtr.Zero, 2 /* impersonation */, 1 /* primary */, out var primary))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not copy the user's token");
                return new SafeAccessTokenHandle(primary);
            }
            finally { CloseHandle(tok); }
        }
        finally { CloseHandle(h); }
    }

    static Dictionary<string, string> UserEnvironment(SafeAccessTokenHandle token)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!CreateEnvironmentBlock(out var block, token.DangerousGetHandle(), false)) return env;
        try
        {
            var p = block;
            while (true)
            {
                var s = Marshal.PtrToStringUni(p);
                if (string.IsNullOrEmpty(s)) break;
                int eq = s.IndexOf('=', 1);
                if (eq > 0) env[s[..eq]] = s[(eq + 1)..];
                p += (s.Length + 1) * 2;
            }
        }
        finally { DestroyEnvironmentBlock(block); }
        return env;
    }

    /// <summary>A bare program name is looked up on the user's PATH (winget and scoop live in the user's profile).</summary>
    static string Resolve(string file, Dictionary<string, string> env)
    {
        if (Path.IsPathRooted(file)) return file;
        var names = Path.HasExtension(file) ? new[] { file } : new[] { file + ".exe", file + ".cmd", file };
        var dirs = new[] { Environment.SystemDirectory }.Concat((env.TryGetValue("PATH", out var path) ? path : "").Split(';', StringSplitOptions.RemoveEmptyEntries));
        foreach (var d in dirs)
            foreach (var n in names)
            {
                var full = Path.Combine(Environment.ExpandEnvironmentVariables(d.Trim()), n);
                if (File.Exists(full)) return full;
            }
        return file;
    }

    /// <summary>Windows command-line quoting (the rules CommandLineToArgvW and the C runtime use).</summary>
    static string Quote(string a)
    {
        if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return a;
        var sb = new StringBuilder("\"");
        int slashes = 0;
        foreach (var c in a)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '"') sb.Append('\\', slashes * 2 + 1);
            else sb.Append('\\', slashes);
            slashes = 0;
            sb.Append(c);
        }
        sb.Append('\\', slashes * 2).Append('"');
        return sb.ToString();
    }

    static void EnablePrivilege(string name)
    {
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var t)) return;
        try
        {
            if (!LookupPrivilegeValue(null, name, out var luid)) return;
            var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
            AdjustTokenPrivileges(t, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }
        finally { CloseHandle(t); }
    }

    // ---------- Win32 ----------
    const int STARTF_USESTDHANDLES = 0x100, STARTF_USESHOWWINDOW = 0x1;
    const uint CREATE_NO_WINDOW = 0x08000000, CREATE_UNICODE_ENVIRONMENT = 0x400;
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, TOKEN_DUPLICATE = 0x2, TOKEN_QUERY = 0x8, TOKEN_ADJUST_PRIVILEGES = 0x20, MAXIMUM_ALLOWED = 0x02000000;
    const uint SE_PRIVILEGE_ENABLED = 0x2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb; public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)] struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
    [StructLayout(LayoutKind.Sequential)] struct LUID { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential)] struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public LUID Luid; public uint Attributes; }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessWithTokenW(SafeAccessTokenHandle token, int logonFlags, string? app, StringBuilder cmd, uint flags,
        IntPtr env, string cwd, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attrs, int level, int type, out IntPtr newToken);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool LookupPrivilegeValue(string? system, string name, out LUID luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES state, int len, IntPtr prev, IntPtr retLen);
    [DllImport("userenv.dll", SetLastError = true)] static extern bool CreateEnvironmentBlock(out IntPtr env, IntPtr token, bool inherit);
    [DllImport("userenv.dll", SetLastError = true)] static extern bool DestroyEnvironmentBlock(IntPtr env);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, int ms);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(IntPtr h, out uint code);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(IntPtr h, uint code);
}

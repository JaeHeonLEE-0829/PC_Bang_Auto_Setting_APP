using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Text;
using Microsoft.Win32.SafeHandles;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

public static class ProcessTools
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder name, ref int length);

    public static string ExecutablePath(Process process)
    {
        // MainModule may be null or report a loader DLL before a newly launched
        // process initializes. Ask Windows for the executable image directly.
        using var handle = OpenProcess(0x1000, false, process.Id); // PROCESS_QUERY_LIMITED_INFORMATION
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var path = new StringBuilder(32768);
        int length = path.Capacity;
        if (!QueryFullProcessImageName(handle, 0, path, ref length)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return path.ToString();
    }

    public static List<TrackedProcess> FindSessionProcesses(string profile, string portableAnyDesk)
    {
        var result = new List<TrackedProcess>();
        // Reconnects and AnyDesk background processes can outlive the original
        // launcher. Query their real image paths, independent of WMI/argv layout.
        foreach (var process in Process.GetProcessesByName("AnyDesk"))
            using (process)
                try
                {
                    var tracked = Track(process);
                    if (tracked.Executable.Equals(Path.GetFullPath(portableAnyDesk), StringComparison.OrdinalIgnoreCase)) result.Add(tracked);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException) { }
        object? locator = null, service = null, items = null;
        try
        {
            locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator")!);
            service = ((dynamic)locator!).ConnectServer(".", "root\\cimv2");
            items = ((dynamic)service).ExecQuery("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='brave.exe'");
            foreach (dynamic item in (dynamic)items)
            {
                try
                {
                    string? command = item.CommandLine;
                    if (command == null) continue;
                    var pointer = CommandLineToArgvW(command, out int count);
                    if (pointer == IntPtr.Zero) continue;
                    bool matches = false;
                    try
                    {
                        for (int i = 0; i < count; i++)
                        {
                            string argument = Marshal.PtrToStringUni(Marshal.ReadIntPtr(pointer, i * IntPtr.Size)) ?? "";
                            if (argument.Equals("--user-data-dir=" + profile, StringComparison.OrdinalIgnoreCase)) matches = true;
                        }
                    }
                    finally { LocalFree(pointer); }
                    if (matches)
                    {
                        using var process = Process.GetProcessById((int)(uint)item.ProcessId);
                        var tracked = Track(process);
                        if (!result.Any(p => p.Id == tracked.Id && p.StartedUtcTicks == tracked.StartedUtcTicks)) result.Add(tracked);
                    }
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException) { }
                finally { Marshal.FinalReleaseComObject(item); }
            }
        }
        catch (Exception ex) when (ex is COMException or System.Runtime.InteropServices.ExternalException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or NullReferenceException or ArgumentException)
        { /* Recorded PID + start time remains the primary recovery method on PCs without WMI. */ }
        finally
        {
            foreach (var obj in new[] { items, service, locator }) if (obj != null && Marshal.IsComObject(obj)) Marshal.FinalReleaseComObject(obj);
        }
        return result;
    }
    public static string BraveUserRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BraveSoftware", "Brave-Browser");
    public static string? FindBrave() => new[]
    {
        Path.Combine(BraveUserRoot, "Application", "brave.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "BraveSoftware", "Brave-Browser", "Application", "brave.exe")
    }.FirstOrDefault(File.Exists);

    public static string? FindAnyDesk() => new[]
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "AnyDesk", "AnyDesk.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "AnyDesk", "AnyDesk.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "AnyDesk", "AnyDesk.exe")
    }.FirstOrDefault(File.Exists);

    public static string? FindRunningAnyDesk()
    {
        var processes = Process.GetProcessesByName("AnyDesk");
        try
        {
            foreach (var process in processes)
                try { if (process.MainWindowHandle != IntPtr.Zero) return ExecutablePath(process); }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            return null;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    public static Process Start(string exe, params string[] args)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new SetupException("프로그램을 시작하지 못했습니다. 매장 실행 정책을 확인해 주세요.");
    }

    public static async Task StartWithInputAsync(string exe, string[] args, string? input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)!,
            RedirectStandardInput = input != null, CreateNoWindow = true
        };
        if (input != null) info.StandardInputEncoding = new UTF8Encoding(false);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new SetupException("AnyDesk 연결 요청을 실행하지 못했습니다.");
        if (input == null) return;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await process.StandardInput.WriteLineAsync(input.AsMemory(), budget.Token);
            await process.StandardInput.FlushAsync(budget.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new UserActionRequiredException("AnyDesk 비밀번호 전달 시간을 초과했습니다. 기존 연결은 유지했습니다. AnyDesk 화면을 확인한 뒤 다시 시도해 주세요."); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        { throw new UserActionRequiredException("AnyDesk에 접속 비밀번호를 전달하지 못했습니다. 기존 연결은 유지했습니다. AnyDesk 화면에서 직접 입력하거나 다시 시도해 주세요."); }
        finally { process.StandardInput.BaseStream.Dispose(); }
    }

    public static TrackedProcess Track(Process process) => new(process.Id, process.StartTime.ToUniversalTime().Ticks, ExecutablePath(process));

    public static Process? Match(TrackedProcess tracked)
    {
        try
        {
            var process = Process.GetProcessById(tracked.Id);
            if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != tracked.StartedUtcTicks ||
                !string.Equals(ExecutablePath(process), tracked.Executable, StringComparison.OrdinalIgnoreCase)) { process.Dispose(); return null; }
            return process;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry { public uint Size, Usage, Id; public IntPtr Heap; public uint Module, Threads, Parent; public int Priority; public uint Flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name; }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint process);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);

    /// <summary>
    /// Ends a program together with those of its children that <paramref name="own"/> knows by their image. Everything else it
    /// opened, such as a game started from a web page, belongs to the user or the PC room and goes on.
    /// </summary>
    public static void KillWithOwn(Process process, Func<string, bool> own)
    {
        var children = new List<(int Id, int Parent)>();
        using (var snapshot = CreateToolhelp32Snapshot(2, 0)) // TH32CS_SNAPPROCESS
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            if (!snapshot.IsInvalid)
                for (bool more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry)) children.Add(((int)entry.Id, (int)entry.Parent));
        }
        var found = new List<Process>();
        void Collect(Process parent, int depth)
        {
            var started = parent.StartTime;
            foreach (int id in children.Where(c => c.Parent == parent.Id && c.Id != parent.Id).Select(c => c.Id))
                try
                {
                    var child = Process.GetProcessById(id);
                    // An older process only carries the number of a parent that is long gone.
                    if (child.StartTime < started || !own(ExecutablePath(child)) || depth > 8) { child.Dispose(); continue; }
                    found.Add(child); Collect(child, depth + 1);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { }
        }
        try
        {
            Collect(process, 0); process.Kill();
            foreach (var child in found)
                try { child.Kill(); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { /* It ended with its parent. */ }
        }
        finally { foreach (var child in found) child.Dispose(); }
    }

    public static async Task StopOwnedAsync(TrackedProcess tracked)
    {
        using var process = Match(tracked);
        if (process == null) return;
        try
        {
            if (process.CloseMainWindow())
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await process.WaitForExitAsync(timeout.Token); }
                catch (OperationCanceledException) { /* A tray window may hide instead of exiting. */ }
            }
            if (!process.HasExited)
            {
                // Do not kill another installed app it opened.
                KillWithOwn(process, image => image.Equals(tracked.Executable, StringComparison.OrdinalIgnoreCase));
                await process.WaitForExitAsync();
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception && process.HasExited)
        { /* Another owned process may have already terminated this child. */ }
    }
}

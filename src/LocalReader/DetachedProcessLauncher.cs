using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace EMPTY1.LocalReader;

// Prefer a direct Windows breakaway. Some browsers and managed runners deny
// CREATE_BREAKAWAY_FROM_JOB; in that case Task Scheduler launches the worker
// outside the one-shot native-host process job under the current user.
internal static class DetachedProcessLauncher
{
    private const uint CreateBreakawayFromJob = 0x01000000;
    private const uint CreateNoWindow = 0x08000000;
    private const int ErrorAccessDenied = 5;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public ushort wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess, hThread;
        public uint dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(
        string lpApplicationName, StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes,
        bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment,
        string? lpCurrentDirectory, ref StartupInfo lpStartupInfo,
        out ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    public static int Start(string executable, IReadOnlyList<string> arguments, Request request, string requestPath)
    {
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            throw new FileNotFoundException("The background worker executable was not found.", executable);

        string commandLine = Quote(executable) + (arguments.Count == 0
            ? ""
            : " " + string.Join(" ", arguments.Select(Quote)));
        var mutableCommandLine = new StringBuilder(commandLine);
        var startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };

        if (CreateProcessW(executable, mutableCommandLine, IntPtr.Zero, IntPtr.Zero, false,
            CreateBreakawayFromJob | CreateNoWindow, IntPtr.Zero, Environment.CurrentDirectory,
            ref startup, out var process))
        {
            try { return checked((int)process.dwProcessId); }
            finally
            {
                if (process.hThread != IntPtr.Zero) CloseHandle(process.hThread);
                if (process.hProcess != IntPtr.Zero) CloseHandle(process.hProcess);
            }
        }

        int error = Marshal.GetLastWin32Error();
        if (error != ErrorAccessDenied)
            throw new Win32Exception(error,
                "Windows could not start a detached background worker (Win32 error " + error + ").");

        return StartThroughTaskScheduler(executable, arguments, request, requestPath);
    }

    private static int StartThroughTaskScheduler(string executable, IReadOnlyList<string> arguments, Request request, string requestPath)
    {
        string taskName = "EMPTY1-" + Guid.NewGuid().ToString("N");
        using var identity = WindowsIdentity.GetCurrent();
        string user = identity.Name;
        if (string.IsNullOrWhiteSpace(user))
            throw new InvalidOperationException("Windows did not return the current account name for Task Scheduler.");

        request.ScheduledTaskName = taskName;
        File.WriteAllText(requestPath, System.Text.Json.JsonSerializer.Serialize(request), new UTF8Encoding(false));

        string action = Quote(executable) + " " + string.Join(" ", arguments.Select(Quote));
        DateTime scheduleDate = DateTime.Now.AddDays(1);
        // schtasks requires an explicit US-style date regardless of the user's locale.
        string date = scheduleDate.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture);
        string time = "23:59";
        string runLevel = request.RunAsAdmin || ElevatedRunner.IsElevated() ? "HIGHEST" : "LIMITED";

        try
        {
            RunSchtasks(new[]
            {
                "/Create", "/TN", taskName,
                "/TR", action,
                "/SC", "ONCE",
                "/ST", time,
                "/SD", date,
                "/RU", user,
                "/IT",
                "/RL", runLevel,
                "/F"
            }, "create");

            RunSchtasks(new[] { "/Run", "/TN", taskName }, "start");

            // Do not leave a delayed one-time task behind if Windows accepted
            // registration but never launched the worker.
            string statePath = Path.Combine(Path.GetDirectoryName(requestPath)!, "state.json");
            DateTime deadline = DateTime.UtcNow.AddSeconds(12);
            while (DateTime.UtcNow < deadline && !File.Exists(statePath))
                Thread.Sleep(100);

            if (!File.Exists(statePath))
                throw new InvalidOperationException("Windows accepted the scheduled task but the EMPTY1 supervisor did not start within 12 seconds.");

            string state = File.ReadAllText(statePath);
            if (state.Contains("\"Status\":\"failed\"", StringComparison.OrdinalIgnoreCase))
            {
                using var document = System.Text.Json.JsonDocument.Parse(state);
                string? workerError = document.RootElement.TryGetProperty("Error", out var errorValue)
                    ? errorValue.GetString()
                    : null;
                throw new InvalidOperationException("The scheduled EMPTY1 supervisor failed: " + (workerError ?? "Unknown worker error."));
            }
            return 0;
        }
        catch
        {
            DeleteScheduledTask(taskName);
            throw;
        }
    }

    private static void RunSchtasks(IEnumerable<string> arguments, string operation)
    {
        string executable = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
        var start = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (string argument in arguments) start.ArgumentList.Add(argument);

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Windows Task Scheduler utility did not start.");
        process.StandardInput.Close();
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(20000))
        {
            try { process.Kill(true); } catch { }
            throw new TimeoutException("Windows Task Scheduler did not " + operation + " the EMPTY1 background task within 20 seconds.");
        }

        string output = stdout.GetAwaiter().GetResult().Trim();
        string error = stderr.GetAwaiter().GetResult().Trim();
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Windows Task Scheduler could not " + operation + " the EMPTY1 background task (exit code " +
                process.ExitCode + "). " + (error.Length > 0 ? error : output));
    }

    public static void DeleteScheduledTask(string? taskName)
    {
        if (string.IsNullOrWhiteSpace(taskName) || !taskName.StartsWith("EMPTY1-", StringComparison.Ordinal))
            return;
        try { RunSchtasks(new[] { "/Delete", "/TN", taskName, "/F" }, "remove"); }
        catch { }
    }

    private static string Quote(string value)
    {
        var result = new StringBuilder(value.Length + 2);
        result.Append('"');
        int backslashes = 0;
        foreach (char character in value)
        {
            if (character == '\\') { backslashes++; continue; }
            if (character == '"')
            {
                result.Append('\\', backslashes * 2 + 1);
                result.Append('"');
                backslashes = 0;
                continue;
            }
            result.Append('\\', backslashes);
            result.Append(character);
            backslashes = 0;
        }
        result.Append('\\', backslashes * 2);
        result.Append('"');
        return result.ToString();
    }
}
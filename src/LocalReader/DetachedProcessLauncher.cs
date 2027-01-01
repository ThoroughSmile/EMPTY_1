using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace EMPTY1.LocalReader;

// Firefox places native hosts in a Job object and tears down child processes
// when the host exits. Workers must break away and must not inherit native pipes.
internal static class DetachedProcessLauncher
{
    private const uint CreateBreakawayFromJob = 0x01000000;
    private const uint CreateNoWindow = 0x08000000;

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

    public static int Start(string executable, IReadOnlyList<string> arguments)
    {
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            throw new FileNotFoundException("The background worker executable was not found.", executable);

        string commandLine = Quote(executable) + (arguments.Count == 0
            ? ""
            : " " + string.Join(" ", arguments.Select(Quote)));
        var mutableCommandLine = new StringBuilder(commandLine);
        var startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };

        if (!CreateProcessW(executable, mutableCommandLine, IntPtr.Zero, IntPtr.Zero, false,
            CreateBreakawayFromJob | CreateNoWindow, IntPtr.Zero, Environment.CurrentDirectory,
            ref startup, out var process))
        {
            int error = Marshal.GetLastWin32Error();
            throw new Win32Exception(error,
                "Windows could not start a detached background worker (Win32 error " + error + "). The browser may not permit child processes to break away from its process job.");
        }

        try { return checked((int)process.dwProcessId); }
        finally
        {
            if (process.hThread != IntPtr.Zero) CloseHandle(process.hThread);
            if (process.hProcess != IntPtr.Zero) CloseHandle(process.hProcess);
        }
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
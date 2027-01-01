using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace EMPTY1.LocalReader;

// Prefer direct Windows breakaway. When the browser's Job Object forbids it,
// Task Scheduler launches the worker from its service process using the current
// interactive logon token. No account password is stored or requested.
internal static class DetachedProcessLauncher
{
    private const uint CreateBreakawayFromJob = 0x01000000;
    private const uint CreateNoWindow = 0x08000000;
    private const int TaskActionExec = 0;
    private const int TaskCreateOrUpdate = 6;
    private const int TaskLogonS4U = 2;
    private const int TaskLogonInteractiveToken = 3;
    private const int TaskRunLevelLimited = 0;
    private const int TaskRunLevelHighest = 1;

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
        if (error is not (5 or 50 or 87))
            throw new Win32Exception(error,
                "Windows could not start a detached background worker (Win32 error " + error + ").");

        return StartThroughTaskScheduler(executable, arguments, request, requestPath);
    }

    private static int StartThroughTaskScheduler(
        string executable,
        IReadOnlyList<string> arguments,
        Request request,
        string requestPath)
    {
        string taskName = "EMPTY1-" + Guid.NewGuid().ToString("N");
        using var identity = WindowsIdentity.GetCurrent();
        string user = identity.Name;
        if (string.IsNullOrWhiteSpace(user))
            throw new InvalidOperationException("Windows did not return the current account name for Task Scheduler.");

        request.ScheduledTaskName = taskName;
        File.WriteAllText(requestPath, JsonSerializer.Serialize(request), new UTF8Encoding(false));

        object? serviceObject = null;
        object? rootFolderObject = null;
        object? definitionObject = null;
        object? actionObject = null;
        object? registeredTaskObject = null;
        object? runningTaskObject = null;
        bool taskRegistered = false;

        try
        {
            Type serviceType = Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)
                ?? throw new InvalidOperationException("Windows Task Scheduler COM service is unavailable.");
            serviceObject = Activator.CreateInstance(serviceType)
                ?? throw new InvalidOperationException("Could not create the Windows Task Scheduler connection.");

            dynamic service = serviceObject;
            service.Connect();
            rootFolderObject = service.GetFolder("\\");
            dynamic rootFolder = rootFolderObject;

            definitionObject = service.NewTask(0);
            dynamic definition = definitionObject;
            dynamic registration = definition.RegistrationInfo;
            registration.Description = "EMPTY1 detached local development job";
            registration.Author = "EMPTY1";

            dynamic principal = definition.Principal;
            principal.UserId = user;
            principal.LogonType = TaskLogonInteractiveToken;
            principal.RunLevel = request.RunAsAdmin || ElevatedRunner.IsElevated()
                ? TaskRunLevelHighest
                : TaskRunLevelLimited;

            dynamic settings = definition.Settings;
            settings.Enabled = true;
            settings.Hidden = true;
            settings.StartWhenAvailable = true;
            settings.AllowDemandStart = true;
            settings.ExecutionTimeLimit = "PT0S";
            settings.DisallowStartIfOnBatteries = false;
            settings.StopIfGoingOnBatteries = false;
            settings.MultipleInstances = 2;

            actionObject = definition.Actions.Create(TaskActionExec);
            dynamic action = actionObject;
            action.Path = executable;
            action.Arguments = string.Join(" ", arguments.Select(Quote));
            action.WorkingDirectory = Environment.CurrentDirectory;

            int preferredLogonType = Environment.UserInteractive
                ? TaskLogonInteractiveToken
                : TaskLogonS4U;
            int fallbackLogonType = preferredLogonType == TaskLogonInteractiveToken
                ? TaskLogonS4U
                : TaskLogonInteractiveToken;
            string preferredLogonName = preferredLogonType == TaskLogonInteractiveToken
                ? "interactive-token"
                : "S4U";

            try
            {
                principal.LogonType = preferredLogonType;
                registeredTaskObject = rootFolder.RegisterTaskDefinition(
                    taskName,
                    definition,
                    TaskCreateOrUpdate,
                    user,
                    null,
                    preferredLogonType,
                    null);
                taskRegistered = true;

                dynamic registeredTask = registeredTaskObject;
                runningTaskObject = registeredTask.Run(null);
            }
            catch (Exception preferredError)
            {
                Release(runningTaskObject);
                runningTaskObject = null;
                Release(registeredTaskObject);
                registeredTaskObject = null;
                if (taskRegistered)
                {
                    DeleteScheduledTask(taskName);
                    taskRegistered = false;
                }

                // Prefer the logon style appropriate to the current desktop:
                // interactive token for a normal browser session, S4U for a
                // non-interactive runner/service. The alternate mode is tried
                // only when Windows rejects the preferred one.
                try
                {
                    principal.LogonType = fallbackLogonType;
                    registeredTaskObject = rootFolder.RegisterTaskDefinition(
                        taskName,
                        definition,
                        TaskCreateOrUpdate,
                        user,
                        null,
                        fallbackLogonType,
                        null);
                    taskRegistered = true;

                    dynamic scheduledTask = registeredTaskObject;
                    runningTaskObject = scheduledTask.Run(null);
                }
                catch (Exception fallbackError)
                {
                    throw new InvalidOperationException(
                        "Task Scheduler rejected both password-free logon modes. " + preferredLogonName +
                        " error: " + preferredError.Message + ". Alternate mode error: " + fallbackError.Message,
                        fallbackError);
                }
            }

            // Do not report success merely because Task Scheduler accepted the
            // registration. The supervisor must start and publish its first state.
            string statePath = Path.Combine(Path.GetDirectoryName(requestPath)!, "state.json");
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && !File.Exists(statePath))
                Thread.Sleep(100);

            if (!File.Exists(statePath))
                throw new InvalidOperationException("Task Scheduler accepted the worker but it did not publish a startup status within 10 seconds.");

            using var state = JsonDocument.Parse(File.ReadAllText(statePath));
            string? status = state.RootElement.TryGetProperty("Status", out var statusValue)
                ? statusValue.GetString()
                : null;
            if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
            {
                string? workerError = state.RootElement.TryGetProperty("Error", out var errorValue)
                    ? errorValue.GetString()
                    : null;
                throw new InvalidOperationException("The scheduled EMPTY1 supervisor failed: " +
                    (workerError ?? "Unknown worker error."));
            }

            return state.RootElement.TryGetProperty("ProcessId", out var processIdValue) &&
                processIdValue.TryGetInt32(out int processId) ? processId : 0;
        }
        catch (Exception ex)
        {
            if (taskRegistered) DeleteScheduledTask(taskName);
            throw new InvalidOperationException(
                "Windows denied direct background-process detachment and the password-free Task Scheduler fallback failed: " +
                ex.Message, ex);
        }
        finally
        {
            Release(runningTaskObject);
            Release(registeredTaskObject);
            Release(actionObject);
            Release(definitionObject);
            Release(rootFolderObject);
            Release(serviceObject);
        }
    }

    public static bool IsScheduledTaskRegistered(string? taskName)
    {
        if (string.IsNullOrWhiteSpace(taskName) ||
            !taskName.StartsWith("EMPTY1-", StringComparison.Ordinal))
            return false;

        object? serviceObject = null;
        object? rootFolderObject = null;
        object? taskObject = null;
        try
        {
            Type? serviceType = Type.GetTypeFromProgID("Schedule.Service");
            if (serviceType is null) return false;
            serviceObject = Activator.CreateInstance(serviceType);
            if (serviceObject is null) return false;
            dynamic service = serviceObject;
            service.Connect();
            rootFolderObject = service.GetFolder("\\");
            dynamic rootFolder = rootFolderObject;
            taskObject = rootFolder.GetTask(taskName);
            return taskObject is not null;
        }
        catch (COMException) { return false; }
        finally
        {
            Release(taskObject);
            Release(rootFolderObject);
            Release(serviceObject);
        }
    }

    public static void DeleteScheduledTask(string? taskName)
    {
        if (string.IsNullOrWhiteSpace(taskName) ||
            !taskName.StartsWith("EMPTY1-", StringComparison.Ordinal))
            return;

        object? serviceObject = null;
        object? rootFolderObject = null;
        try
        {
            Type? serviceType = Type.GetTypeFromProgID("Schedule.Service");
            if (serviceType is null) return;
            serviceObject = Activator.CreateInstance(serviceType);
            if (serviceObject is null) return;
            dynamic service = serviceObject;
            service.Connect();
            rootFolderObject = service.GetFolder("\\");
            dynamic rootFolder = rootFolderObject;
            rootFolder.DeleteTask(taskName, 0);
        }
        catch { }
        finally
        {
            Release(rootFolderObject);
            Release(serviceObject);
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

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
        {
            try { Marshal.FinalReleaseComObject(value); }
            catch { }
        }
    }
}
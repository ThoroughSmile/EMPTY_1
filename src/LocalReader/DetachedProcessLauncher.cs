using System.ComponentModel;
using System.Diagnostics;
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
            try
            {
                int supervisorPid = checked((int)process.dwProcessId);
                string statePath = Path.Combine(
                    Path.GetDirectoryName(requestPath)
                        ?? throw new InvalidOperationException("The detached supervisor request has no parent directory."),
                    "state.json");
                var startupState = WaitForSupervisorStartup(statePath, TimeSpan.FromSeconds(10));

                if (startupState.Status is null)
                {
                    StopSupervisor(supervisorPid);
                    throw new InvalidOperationException(
                        "Windows created the detached supervisor (PID " + supervisorPid +
                        "), but it did not publish a child-process startup state within 10 seconds.");
                }

                if (string.Equals(startupState.Status, "failed", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        "The detached supervisor started but could not launch the requested child process: " +
                        (startupState.Error ?? "No error details were returned."));

                // A successful CreateProcess call alone is not proof the
                // supervisor started the requested child. Wait for the same
                // terminal/startup states required by the Task Scheduler path.
                return supervisorPid;
            }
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

    private static void StopSupervisor(int processId)
    {
        try
        {
            using var supervisor = Process.GetProcessById(processId);
            if (!supervisor.HasExited)
                supervisor.Kill(true);
            supervisor.WaitForExit(1000);
        }
        catch { }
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
            // Keep the scheduler command line to one fixed switch. Task Scheduler
            // may report a successful action while dropping a separately quoted
            // second argument; placing request.json in the action's working
            // directory removes that fragile dependency.
            action.Arguments = "--process-supervisor";
            action.WorkingDirectory = Path.GetDirectoryName(requestPath)
                ?? throw new InvalidOperationException("The scheduled supervisor request has no parent directory.");

            int preferredLogonType = Environment.UserInteractive
                ? TaskLogonInteractiveToken
                : TaskLogonS4U;
            int fallbackLogonType = preferredLogonType == TaskLogonInteractiveToken
                ? TaskLogonS4U
                : TaskLogonInteractiveToken;
            string preferredLogonName = preferredLogonType == TaskLogonInteractiveToken
                ? "interactive-token"
                : "S4U";
            int selectedLogonType = preferredLogonType;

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
                    selectedLogonType = fallbackLogonType;
                }
                catch (Exception fallbackError)
                {
                    throw new InvalidOperationException(
                        "Task Scheduler rejected both password-free logon modes. " + preferredLogonName +
                        " error: " + preferredError.Message + ". Alternate mode error: " + fallbackError.Message,
                        fallbackError);
                }
            }

            // Task Scheduler accepting a task is not proof that it launched.
            // The supervisor publishes "starting" before the child and "running"
            // only after the requested child has actually started.
            string statePath = Path.Combine(Path.GetDirectoryName(requestPath)!, "state.json");
            var startup = WaitForSupervisorStartup(statePath, TimeSpan.FromSeconds(10));

            if (startup.Status is null && selectedLogonType != fallbackLogonType)
            {
                // Stop an accepted-but-idle scheduled action before retrying with
                // the alternate logon mode. Its worker has not reached child
                // launch because the "running" state was never published.
                try
                {
                    if (runningTaskObject is not null)
                    {
                        dynamic idleTask = runningTaskObject;
                        idleTask.Stop(0);
                    }
                }
                catch { }

                Release(runningTaskObject);
                runningTaskObject = null;
                Release(registeredTaskObject);
                registeredTaskObject = null;
                if (taskRegistered)
                {
                    DeleteScheduledTask(taskName);
                    taskRegistered = false;
                }
                try { if (File.Exists(statePath)) File.Delete(statePath); } catch { }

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
                dynamic alternateTask = registeredTaskObject;
                runningTaskObject = alternateTask.Run(null);
                selectedLogonType = fallbackLogonType;
                startup = WaitForSupervisorStartup(statePath, TimeSpan.FromSeconds(10));
            }

            if (startup.Status is null)
                throw new InvalidOperationException(
                    "Task Scheduler did not launch the EMPTY1 supervisor in either password-free logon mode. " +
                    DescribeTaskState(registeredTaskObject, runningTaskObject) +
                    " Executable: " + executable +
                    ". Arguments: " + string.Join(" ", arguments.Select(Quote)) +
                    ". Working directory: " + Environment.CurrentDirectory + ".");

            if (string.Equals(startup.Status, "failed", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The scheduled EMPTY1 supervisor failed: " +
                    (startup.Error ?? "Unknown worker error."));

            if (!IsStartedStatus(startup.Status) || startup.ProcessId <= 0)
                throw new InvalidOperationException("The scheduled EMPTY1 supervisor did not publish a valid child process ID.");

            return startup.ProcessId;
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

    private static string DescribeTaskState(object? registeredTaskObject, object? runningTaskObject)
    {
        var values = new List<string>();
        try
        {
            if (registeredTaskObject is not null)
            {
                dynamic task = registeredTaskObject;
                values.Add("RegisteredTask.State=" + Convert.ToString(task.State));
                values.Add("RegisteredTask.LastTaskResult=0x" +
                    unchecked((uint)Convert.ToInt32(task.LastTaskResult)).ToString("X8"));
                values.Add("RegisteredTask.Enabled=" + Convert.ToString(task.Enabled));
                values.Add("RegisteredTask.LastRunTime=" + Convert.ToString(task.LastRunTime));
                dynamic definition = task.Definition;
                dynamic principal = definition.Principal;
                values.Add("Task.Principal.UserId=" + Convert.ToString(principal.UserId));
                values.Add("Task.Principal.LogonType=" + Convert.ToString(principal.LogonType));
                dynamic actions = definition.Actions;
                dynamic action = actions.Item(1);
                values.Add("Task.Action.Path=" + Convert.ToString(action.Path));
                values.Add("Task.Action.Arguments=" + Convert.ToString(action.Arguments));
                values.Add("Task.Action.WorkingDirectory=" + Convert.ToString(action.WorkingDirectory));
            }
        }
        catch (Exception ex) { values.Add("RegisteredTask diagnostics: " + ex.Message); }

        try
        {
            if (runningTaskObject is not null)
            {
                dynamic running = runningTaskObject;
                values.Add("RunningTask.State=" + Convert.ToString(running.State));
                values.Add("RunningTask.EnginePID=" + Convert.ToString(running.EnginePID));
                values.Add("RunningTask.Name=" + Convert.ToString(running.Name));
                values.Add("RunningTask.Path=" + Convert.ToString(running.Path));
            }
        }
        catch (Exception ex) { values.Add("RunningTask diagnostics: " + ex.Message); }

        return string.Join("; ", values);
    }

    private static (string? Status, string? Error, int ProcessId) WaitForSupervisorStartup(
        string statePath,
        TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(statePath))
            {
                try
                {
                    using var state = JsonDocument.Parse(ProcessSupervisor.ReadSharedText(statePath));
                    string? status = state.RootElement.TryGetProperty("Status", out var statusValue) &&
                        statusValue.ValueKind == JsonValueKind.String
                        ? statusValue.GetString()
                        : null;
                    string? error = state.RootElement.TryGetProperty("Error", out var errorValue) &&
                        errorValue.ValueKind == JsonValueKind.String
                        ? errorValue.GetString()
                        : null;
                    int processId = GetProcessId(state.RootElement);

                    if (IsStartedStatus(status) ||
                        string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
                        return (status, error, processId);
                }
                catch (IOException) { }
                catch (JsonException) { }
            }

            Thread.Sleep(100);
        }

        return (null, null, 0);
    }

    internal static bool IsStartedStatus(string? status)
    {
        return string.Equals(status, "running", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(status, "timedOut", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(status, "stopped", StringComparison.OrdinalIgnoreCase);
    }

    internal static int GetProcessId(JsonElement state)
    {
        return state.TryGetProperty("ProcessId", out var value) &&
            value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out int processId)
            ? processId
            : 0;
    }

    public static bool IsScheduledTaskRegistered(string? taskName)
    {
        if (!IsOwnedTaskName(taskName)) return false;

        object? serviceObject = null;
        object? rootFolderObject = null;
        object? taskObject = null;
        try
        {
            Type? serviceType = Type.GetTypeFromProgID("Schedule.Service");
            if (serviceType is null) return true;
            serviceObject = Activator.CreateInstance(serviceType);
            if (serviceObject is null) return true;
            dynamic service = serviceObject;
            service.Connect();
            rootFolderObject = service.GetFolder("\\");
            dynamic rootFolder = rootFolderObject;
            try
            {
                taskObject = rootFolder.GetTask(taskName);
                return taskObject is not null;
            }
            catch (Exception ex) when (IsTaskNotFound(ex))
            {
                return false;
            }
        }
        catch
        {
            // A service or connection failure is not proof that the task was removed.
            return true;
        }
        finally
        {
            Release(taskObject);
            Release(rootFolderObject);
            Release(serviceObject);
        }
    }

    public static bool DeleteScheduledTask(string? taskName) =>
        DeleteScheduledTask(taskName, out _);

    public static bool DeleteScheduledTask(string? taskName, out string diagnostic)
    {
        diagnostic = "";
        if (string.IsNullOrWhiteSpace(taskName)) return true;
        if (!IsOwnedTaskName(taskName))
        {
            diagnostic = "Refused to remove a task whose name is not a valid EMPTY1-owned task ID.";
            return false;
        }

        if (DeleteScheduledTaskComOnce(taskName, out string comDiagnostic))
            return true;

        if (TryDeleteWithSchtasks(taskName, out string schtasksDiagnostic))
            return true;

        diagnostic = comDiagnostic;
        if (!string.IsNullOrWhiteSpace(schtasksDiagnostic))
            diagnostic = string.IsNullOrWhiteSpace(diagnostic)
                ? schtasksDiagnostic
                : diagnostic + " " + schtasksDiagnostic;
        diagnostic = (diagnostic.Length == 0 ? "" : diagnostic + " ") +
            "Task Scheduler could not remove the EMPTY1-owned task " + taskName + ".";
        return false;
    }

    private static bool DeleteScheduledTaskComOnce(string taskName, out string diagnostic)
    {
        diagnostic = "";
        string stage = "COM service discovery";
        object? serviceObject = null;
        object? rootFolderObject = null;
        object? taskObject = null;
        try
        {
            Type? serviceType = Type.GetTypeFromProgID("Schedule.Service");
            if (serviceType is null)
            {
                diagnostic = "Task Scheduler COM service is unavailable.";
                return false;
            }

            stage = "COM service activation";
            serviceObject = Activator.CreateInstance(serviceType);
            if (serviceObject is null)
            {
                diagnostic = "Could not create a Task Scheduler COM connection.";
                return false;
            }

            dynamic service = serviceObject;
            stage = "service connection";
            service.Connect();
            stage = "opening root task folder";
            rootFolderObject = service.GetFolder("\\");
            dynamic rootFolder = rootFolderObject;

            stage = "looking up task " + taskName;
            try
            {
                taskObject = rootFolder.GetTask(taskName);
            }
            catch (Exception ex) when (IsTaskNotFound(ex))
            {
                return true;
            }

            if (taskObject is null) return true;
            dynamic task = taskObject;
            int state = Convert.ToInt32(task.State);
            if (state == 4)
            {
                stage = "stopping running task " + taskName;
                task.Stop(0);
                Thread.Sleep(150);
            }

            Release(taskObject);
            taskObject = null;
            stage = "deleting task " + taskName;
            rootFolder.DeleteTask(taskName, 0);
            return true;
        }
        catch (Exception ex)
        {
            string code = ex is COMException com
                ? " (HRESULT 0x" + unchecked((uint)com.HResult).ToString("X8") + ")"
                : "";
            diagnostic = "Task Scheduler " + stage + " failed" + code + ": " + ex.Message;
            return false;
        }
        finally
        {
            Release(taskObject);
            Release(rootFolderObject);
            Release(serviceObject);
        }
    }

    private static bool TryDeleteWithSchtasks(string taskName, out string diagnostic)
    {
        diagnostic = "";
        string executable = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
        if (!File.Exists(executable))
        {
            diagnostic = "Windows schtasks.exe is unavailable.";
            return false;
        }

        try
        {
            var start = new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add("/Delete");
            start.ArgumentList.Add("/TN");
            start.ArgumentList.Add(taskName);
            start.ArgumentList.Add("/F");

            using var process = Process.Start(start);
            if (process is null)
            {
                diagnostic = "Windows did not start schtasks.exe.";
                return false;
            }

            process.StandardInput.Close();
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(5_000))
            {
                try { process.Kill(true); } catch { }
                try { process.WaitForExit(1_000); } catch { }
                diagnostic = "schtasks.exe timed out while deleting task " + taskName + ".";
                return false;
            }

            string output = stdout.GetAwaiter().GetResult().Trim();
            string error = stderr.GetAwaiter().GetResult().Trim();
            if (process.ExitCode == 0) return true;

            diagnostic = "schtasks.exe could not delete task " + taskName +
                " (exit code " + process.ExitCode + "). " + output + " " + error;
            return false;
        }
        catch (Exception ex)
        {
            diagnostic = "Could not invoke schtasks.exe: " + ex.Message;
            return false;
        }
    }

    internal static bool IsOwnedTaskName(string? taskName)
    {
        return !string.IsNullOrWhiteSpace(taskName) &&
            taskName.StartsWith("EMPTY1-", StringComparison.Ordinal) &&
            Guid.TryParseExact(taskName["EMPTY1-".Length..], "N", out _);
    }

    internal static bool IsTaskNotFound(Exception exception)
    {
        return unchecked((uint)exception.HResult) is 0x8004130F or 0x80070002;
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
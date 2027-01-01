using System.Buffers.Binary;
using System.Diagnostics;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Win32;
using System.Security.Principal;
using System.Security.Cryptography;

namespace EMPTY1.LocalReader;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--self-test")
            return SelfTest.Run();

        if (args.Length > 1 && args[0] == "--elevated-execute")
            return ElevatedRunner.Run(args[1]);

        string? supervisorRequestPath = ResolveSupervisorRequestPath(args, Environment.CurrentDirectory);
        if (supervisorRequestPath is not null)
            return ProcessSupervisor.Run(supervisorRequestPath);

        if (args.Length > 1 && args[0] == "--self-test-child-write")
        {
            File.WriteAllText(args[1], "EMPTY1_NATIVE_BACKGROUND_OK", new UTF8Encoding(false));
            return 0;
        }

        // Keep the native host's default working directory stable across browsers.
        // Chrome normally sets it to the host binary folder; explicitly match that
        // behavior for Firefox and for workspace checks.
        if (args.Length > 0)
        {
            Environment.CurrentDirectory = AppContext.BaseDirectory;
            return NativeHost.Process(Console.OpenStandardInput(), Console.OpenStandardOutput());
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new SetupForm());
        return 0;
    }

    internal static string? ResolveSupervisorRequestPath(IReadOnlyList<string> args, string workingDirectory)
    {
        if (args.Count == 2 && string.Equals(args[0], "--process-supervisor", StringComparison.Ordinal))
            return args[1];
        if (args.Count == 1 && string.Equals(args[0], "--process-supervisor", StringComparison.Ordinal))
            return Path.Combine(workingDirectory, "request.json");
        return null;
    }
}

internal sealed class SetupForm : Form
{
    private const string SettingsKey = @"Software\EMPTY1\LocalAccess";
    private string Home { get; set; } = LoadStoredHome();
    private string ExtensionPath => Path.Combine(Home, "Extension");
    private readonly Label status = new() { Location = new(25, 398), Width = 640, Height = 42 };
    private readonly CheckBox restrictWorkspace = new() { Text = "Restrict operations to this project folder (Advanced)", Location = new(26, 263), AutoSize = true };
    private readonly TextBox workspacePath = new() { Location = new(26, 294), Width = 500 };


    public SetupForm()
    {
        Text = "EMPTY1 Local Development Tools";
        Width = 700; Height = 480; MinimumSize = new(660, 440);
        StartPosition = FormStartPosition.CenterScreen;
        Controls.Add(new Label { Text = "Let ChatGPT work with files and programs on this PC", AutoSize = true,
            Font = new("Segoe UI", 15, System.Drawing.FontStyle.Bold), Location = new(24, 20) });
        Controls.Add(new Label { Text = "Install / Update opens a Windows folder picker. Choose where EMPTY1 should be placed; no drive or folder is preselected for a first install.",
            AutoSize = false, Width = 645, Height = 48, Location = new(26, 64) });
        AddButton("Install / Update", 26, 132, 145, Install);
        AddButton("Open Firefox add-on setup", 184, 132, 190, () => Open("about:debugging#/runtime/this-firefox"));
        AddButton("Open add-on folder", 386, 132, 180, OpenExtensionFolder);
        AddButton("Open Chrome extensions", 26, 178, 180, () => Open("chrome://extensions"));
        AddButton("Open Edge extensions", 216, 178, 180, () => Open("edge://extensions"));
        AddButton("Uninstall", 416, 178, 105, Uninstall);
        AddButton("Verify installation", 532, 178, 125, VerifyInstallation);
        Controls.Add(new Label { Text = "Advanced workspace permissions", AutoSize = true,
            Font = new("Segoe UI", 10, System.Drawing.FontStyle.Bold), Location = new(26, 232) });
        Controls.Add(restrictWorkspace);
        Controls.Add(workspacePath);
        AddButton("Browse…", 540, 291, 100, BrowseWorkspace);
        AddButton("Save workspace settings", 26, 336, 190, SaveWorkspaceSettings);
        var workspace = WorkspacePolicy.Load();
        restrictWorkspace.Checked = workspace.Restricted;
        workspacePath.Text = workspace.Folder;
        Controls.Add(status);
        status.Text = string.IsNullOrWhiteSpace(Home)
            ? "Choose an install location when you click Install / Update."
            : "Saved install location: " + Home;
    }

    private void AddButton(string label, int x, int y, int width, Action action)
    {
        var button = new Button { Text = label, Location = new(x, y), Width = width, Height = 34 };
        button.Click += (_, _) => action();
        Controls.Add(button);
    }

    private void Install()
    {
        string? newHome = null;
        string? stagingHome = null;
        string? backupHome = null;
        string? previousHome = null;
        Dictionary<string, string?>? previousRegistrations = null;
        bool backupCreated = false;
        bool stagingPromoted = false;
        bool homeSettingWriteAttempted = false;
        bool installationCommitted = false;

        try
        {
            var sourceExe = Environment.ProcessPath;
            var sourceRuntimeDirectory = Path.GetDirectoryName(sourceExe ?? "");
            var sourceExtension = Path.Combine(AppContext.BaseDirectory, "Extension");
            if (string.IsNullOrWhiteSpace(sourceExe) || !File.Exists(sourceExe) ||
                string.IsNullOrWhiteSpace(sourceRuntimeDirectory) || !Directory.Exists(sourceExtension))
                throw new InvalidOperationException("Extract the complete ZIP and run EMPTY1.Reader.exe from its folder.");

            using var picker = new FolderBrowserDialog
            {
                Description = "Choose the folder where EMPTY1 should be installed. EMPTY1-LocalAccess will be created inside the folder you select.",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true
            };

            previousHome = LoadStoredHome();
            var previousParent = string.IsNullOrWhiteSpace(previousHome) ? null : Directory.GetParent(previousHome)?.FullName;
            if (!string.IsNullOrWhiteSpace(previousParent) && Directory.Exists(previousParent))
                picker.SelectedPath = previousParent;

            if (picker.ShowDialog(this) != DialogResult.OK)
                return;

            newHome = Path.GetFullPath(Path.Combine(picker.SelectedPath, "EMPTY1-LocalAccess"));
            bool sameAsPrevious = PathsEqual(newHome, previousHome);
            if (!sameAsPrevious && !string.IsNullOrWhiteSpace(previousHome) &&
                InstallPathsOverlap(newHome, previousHome))
                throw new InvalidOperationException("Choose an install location separate from the existing EMPTY1 installation. The new install cannot be nested inside the old installation or one of its folders.");

            if (Directory.Exists(newHome) && !sameAsPrevious && Directory.EnumerateFileSystemEntries(newHome).Any())
                throw new InvalidOperationException("The EMPTY1-LocalAccess folder already exists and is not the installation location saved by this program. Choose another parent folder so existing files are not overwritten.");

            var runtimeDirectory = Path.Combine(newHome, "Runtime");
            if (Directory.Exists(runtimeDirectory) && !sameAsPrevious && Directory.EnumerateFileSystemEntries(runtimeDirectory).Any())
                throw new InvalidOperationException("The Runtime folder already exists and is not part of the saved EMPTY1 installation. Choose another parent folder so existing files are not overwritten.");

            string parentDirectory = Path.GetDirectoryName(newHome)
                ?? throw new InvalidOperationException("The selected install folder has no parent directory.");
            string installSuffix = Guid.NewGuid().ToString("N");
            stagingHome = Path.Combine(parentDirectory, ".EMPTY1-LocalAccess.installing-" + installSuffix);
            backupHome = Path.Combine(parentDirectory, ".EMPTY1-LocalAccess.backup-" + installSuffix);

            EnsureNativeHostRegistrationsAvailable(previousHome);
            previousRegistrations = CaptureNativeHostRegistrations();
            var stagedRegistrations = new List<(string Key, string Manifest)>();
            string finalHostExecutable = Path.Combine(newHome, "Runtime", Path.GetFileName(sourceExe));

            // Build a complete replacement beside the target. The native-host
            // manifests already contain the final executable path, but no
            // browser registry entries are changed while files are being staged.
            PrepareInstallFiles(
                sourceExe,
                sourceRuntimeDirectory,
                sourceExtension,
                stagingHome,
                (key, manifest) => stagedRegistrations.Add((key, manifest)),
                finalHostExecutable);

            if (Directory.Exists(newHome))
            {
                Directory.Move(newHome, backupHome);
                backupCreated = true;
            }

            Directory.Move(stagingHome, newHome);
            stagingPromoted = true;

            foreach (var registration in stagedRegistrations)
            {
                string relativeManifest = Path.GetRelativePath(stagingHome, registration.Manifest);
                string finalManifest = Path.Combine(newHome, relativeManifest);
                Register(registration.Key, finalManifest);
            }

            homeSettingWriteAttempted = true;
            SaveStoredHome(newHome);
            installationCommitted = true;
            Home = newHome;

            var cleanupWarnings = new List<string>();
            if (backupCreated && backupHome is not null)
            {
                string? backupWarning = CleanupInstallationBackup(backupHome);
                if (!string.IsNullOrWhiteSpace(backupWarning))
                    cleanupWarnings.Add(backupWarning);
            }

            if (!string.IsNullOrWhiteSpace(previousHome) && !PathsEqual(previousHome, newHome))
            {
                try { RemoveOwnedFiles(previousHome); }
                catch (Exception ex) { cleanupWarnings.Add("The previous EMPTY1 installation could not be fully removed: " + ex.Message); }
            }

            status.Text = "Installed at: " + Home;
            OpenExtensionFolder();
            string message = "EMPTY1 is installed at:\n\n" + Home +
                "\n\nFile Explorer has opened the Extension folder. In Firefox, open about:debugging, choose This Firefox, then Load Temporary Add-on and select manifest.json from that folder. Firefox temporary add-ons must be reloaded after Firefox restarts.";
            if (cleanupWarnings.Count > 0)
                message += "\n\nInstallation succeeded, but cleanup needs attention:\n• " + string.Join("\n• ", cleanupWarnings);
            MessageBox.Show(this, message, "EMPTY1 installed", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            var rollbackErrors = new List<string>();
            if (!installationCommitted)
            {
                if (previousRegistrations is not null)
                {
                    try { RestoreNativeHostRegistrations(previousRegistrations); }
                    catch (Exception rollbackEx) { rollbackErrors.Add("Could not fully restore the browser registrations: " + rollbackEx.Message); }
                }

                if (homeSettingWriteAttempted)
                {
                    try { RestoreStoredHome(previousHome); }
                    catch (Exception rollbackEx) { rollbackErrors.Add("Could not restore the saved installation location: " + rollbackEx.Message); }
                }

                if (stagingPromoted && newHome is not null && Directory.Exists(newHome))
                {
                    try { Directory.Delete(newHome, true); }
                    catch (Exception rollbackEx) { rollbackErrors.Add("Could not remove the incomplete replacement: " + rollbackEx.Message); }
                }

                if (backupCreated && backupHome is not null && Directory.Exists(backupHome) &&
                    newHome is not null && !Directory.Exists(newHome))
                {
                    try { Directory.Move(backupHome, newHome); }
                    catch (Exception rollbackEx) { rollbackErrors.Add("Could not restore the previous installation folder: " + rollbackEx.Message); }
                }

                if (stagingHome is not null && Directory.Exists(stagingHome))
                {
                    try { Directory.Delete(stagingHome, true); }
                    catch (Exception rollbackEx) { rollbackErrors.Add("Could not remove the temporary staging folder: " + rollbackEx.Message); }
                }
            }

            string details = ex.Message;
            if (rollbackErrors.Count > 0)
                details += "\n\nRollback warnings:\n• " + string.Join("\n• ", rollbackErrors);
            MessageBox.Show(this, details, "EMPTY1 setup error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void BrowseWorkspace()
    {
        using var picker = new FolderBrowserDialog
        {
            Description = "Choose the project folder to restrict EMPTY1 to. This restriction is optional.",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false
        };
        if (Directory.Exists(workspacePath.Text))
            picker.SelectedPath = workspacePath.Text;
        if (picker.ShowDialog(this) == DialogResult.OK)
            workspacePath.Text = picker.SelectedPath;
    }

    private void SaveWorkspaceSettings()
    {
        try
        {
            string folder = workspacePath.Text.Trim();
            if (restrictWorkspace.Checked)
            {
                if (folder.Length == 0 || !Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
                    throw new InvalidOperationException("Choose an existing project folder, or turn off the restriction.");
            }
            WorkspacePolicy.Save(restrictWorkspace.Checked, folder);
            status.Text = restrictWorkspace.Checked
                ? "Workspace restriction enabled: " + folder + ". Operations outside it request permission."
                : "Workspace restriction disabled. Operations can access any location your Windows account can access.";
            MessageBox.Show(this, status.Text, "EMPTY1 workspace settings", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "EMPTY1 workspace settings", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static string LoadStoredHome()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SettingsKey, false);
            return key?.GetValue("InstallDirectory") as string ?? "";
        }
        catch { return ""; }
    }

    private static void SaveStoredHome(string path)
    {
        using var key = Registry.CurrentUser.CreateSubKey(SettingsKey, true)
            ?? throw new InvalidOperationException("Could not save the selected install location.");
        key.SetValue("InstallDirectory", path, RegistryValueKind.String);
    }

    private static bool PathsEqual(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second))
            return false;
        return string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)),
            StringComparison.OrdinalIgnoreCase);
    }

    internal static bool InstallPathsOverlap(string first, string second) =>
        WorkspacePolicy.IsWithin(first, second) || WorkspacePolicy.IsWithin(second, first);

    private static void Register(string keyPath, string manifestPath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(keyPath, true)
            ?? throw new InvalidOperationException("Could not register browser bridge.");
        key.SetValue("", manifestPath, RegistryValueKind.String);
    }

    internal static bool IsRegistrationReplaceable(bool keyExists, string? registeredManifest, string? previousManifest) =>
        !keyExists || IsOwnedRegistrationPath(registeredManifest, previousManifest ?? "");

    private static void EnsureNativeHostRegistrationsAvailable(string? previousHome)
    {
        foreach (string keyPath in NativeHostRegistrationKeys)
        {
            using var key = Registry.CurrentUser.OpenSubKey(keyPath, false);
            if (key is null) continue;

            string? previousManifest = null;
            if (!string.IsNullOrWhiteSpace(previousHome))
            {
                previousManifest = keyPath.Contains(@"Mozilla\NativeMessagingHosts", StringComparison.OrdinalIgnoreCase)
                    ? Path.Combine(previousHome, "native-host-firefox.json")
                    : Path.Combine(previousHome, "native-host-chromium.json");
            }

            string? registeredManifest = key.GetValue("") as string;
            if (!IsRegistrationReplaceable(true, registeredManifest, previousManifest))
            {
                throw new InvalidOperationException(
                    "EMPTY1 did not change the existing browser native-host registration because it is not owned by the previously saved EMPTY1 installation:" +
                    Environment.NewLine + keyPath + Environment.NewLine +
                    (string.IsNullOrWhiteSpace(registeredManifest) ? "(missing manifest path)" : registeredManifest) +
                    Environment.NewLine + Environment.NewLine +
                    "Remove or repair that existing registration outside EMPTY1 before installing this host name.");
            }
        }
    }

    private static readonly string[] NativeHostRegistrationKeys =
    {
        @"Software\Google\Chrome\NativeMessagingHosts\com.empty1.localreader",
        @"Software\Microsoft\Edge\NativeMessagingHosts\com.empty1.localreader",
        @"Software\Mozilla\NativeMessagingHosts\com.empty1.localreader"
    };

    private static Dictionary<string, string?> CaptureNativeHostRegistrations()
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (string keyPath in NativeHostRegistrationKeys)
        {
            using var key = Registry.CurrentUser.OpenSubKey(keyPath, false);
            result[keyPath] = key?.GetValue("") as string;
        }
        return result;
    }

    private static void RestoreNativeHostRegistrations(Dictionary<string, string?> snapshot)
    {
        foreach (var pair in snapshot)
        {
            if (string.IsNullOrWhiteSpace(pair.Value))
                Registry.CurrentUser.DeleteSubKeyTree(pair.Key, false);
            else
                Register(pair.Key, pair.Value);
        }
    }

    private static void RestoreStoredHome(string? previousHome)
    {
        using var key = Registry.CurrentUser.CreateSubKey(SettingsKey, true)
            ?? throw new InvalidOperationException("Could not restore the previous install location.");
        if (string.IsNullOrWhiteSpace(previousHome))
            key.DeleteValue("InstallDirectory", false);
        else
            key.SetValue("InstallDirectory", previousHome, RegistryValueKind.String);
    }

    internal static bool IsOwnedRegistrationPath(string? registeredManifest, string expectedManifest)
    {
        if (string.IsNullOrWhiteSpace(registeredManifest) || string.IsNullOrWhiteSpace(expectedManifest))
            return false;
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(registeredManifest)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(expectedManifest)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static bool UnregisterOwned(string keyPath, string expectedManifest)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(keyPath, false);
            if (key is null) return true;
            object? registeredValue = key.GetValue("");
            if (registeredValue is not string manifest ||
                !IsOwnedRegistrationPath(manifest, expectedManifest))
                return false;

            Registry.CurrentUser.DeleteSubKeyTree(keyPath, false);
            return true;
        }
        catch (ArgumentException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (SecurityException) { return false; }
        catch (IOException) { return false; }
    }

    private static bool RegistrationStillReferencesFiles(string keyPath, string expectedManifest)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(keyPath, false);
            if (key is null) return false;
            return IsOwnedRegistrationPath(key.GetValue("") as string, expectedManifest);
        }
        catch
        {
            // When the registry cannot be inspected, preserve the host files
            // rather than risk leaving a registered executable path dangling.
            return true;
        }
    }

    internal static void PrepareInstallFiles(
        string sourceExe,
        string sourceRuntimeDirectory,
        string sourceExtension,
        string newHome,
        Action<string, string> registerHost,
        string? hostExecutablePath = null)
    {
        if (string.IsNullOrWhiteSpace(sourceExe) || !File.Exists(sourceExe))
            throw new FileNotFoundException("The EMPTY1 source executable is missing.", sourceExe);
        if (string.IsNullOrWhiteSpace(sourceRuntimeDirectory) || !Directory.Exists(sourceRuntimeDirectory))
            throw new DirectoryNotFoundException("The EMPTY1 runtime source folder is missing: " + sourceRuntimeDirectory);
        if (string.IsNullOrWhiteSpace(sourceExtension) || !Directory.Exists(sourceExtension))
            throw new DirectoryNotFoundException("The EMPTY1 browser extension source folder is missing: " + sourceExtension);
        if (string.IsNullOrWhiteSpace(newHome) || !Path.IsPathFullyQualified(newHome))
            throw new ArgumentException("Choose a fully qualified EMPTY1 installation folder.", nameof(newHome));
        ArgumentNullException.ThrowIfNull(registerHost);

        Directory.CreateDirectory(newHome);
        var runtimeDirectory = Path.Combine(newHome, "Runtime");
        RuntimeDeployment.CopyFiles(sourceRuntimeDirectory, runtimeDirectory);
        var installedExe = Path.Combine(runtimeDirectory, Path.GetFileName(sourceExe));
        if (!File.Exists(installedExe))
            throw new FileNotFoundException("The runtime copy does not contain EMPTY1.Reader.exe.", installedExe);
        string nativeHostExecutable = string.IsNullOrWhiteSpace(hostExecutablePath)
            ? installedExe
            : Path.GetFullPath(hostExecutablePath);

        var newExtensionPath = Path.Combine(newHome, "Extension");
        if (!PathsEqual(sourceExtension, newExtensionPath))
            CopyDirectory(sourceExtension, newExtensionPath);

        string chromiumExtensionManifestPath = Path.Combine(newExtensionPath, "chromium", "manifest.json");
        string chromiumExtensionId = GetChromiumExtensionId(chromiumExtensionManifestPath);
        var chromiumManifest = new
        {
            name = "com.empty1.localreader",
            description = "EMPTY1 local development tools",
            path = nativeHostExecutable,
            type = "stdio",
            allowed_origins = new[] { "chrome-extension://" + chromiumExtensionId + "/" }
        };
        var chromiumManifestPath = Path.Combine(newHome, "native-host-chromium.json");
        File.WriteAllText(chromiumManifestPath,
            JsonSerializer.Serialize(chromiumManifest, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        registerHost(@"Software\Google\Chrome\NativeMessagingHosts\com.empty1.localreader", chromiumManifestPath);
        registerHost(@"Software\Microsoft\Edge\NativeMessagingHosts\com.empty1.localreader", chromiumManifestPath);

        var firefoxManifest = new
        {
            name = "com.empty1.localreader",
            description = "EMPTY1 local development tools",
            path = nativeHostExecutable,
            type = "stdio",
            allowed_extensions = new[] { "empty1-local-access@mozilla.org" }
        };
        var firefoxManifestPath = Path.Combine(newHome, "native-host-firefox.json");
        File.WriteAllText(firefoxManifestPath,
            JsonSerializer.Serialize(firefoxManifest, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        registerHost(@"Software\Mozilla\NativeMessagingHosts\com.empty1.localreader", firefoxManifestPath);
    }

    internal static string GetChromiumExtensionId(string manifestPath)
    {
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException("The separate Chromium extension package is missing.", manifestPath);
        using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        if (!document.RootElement.TryGetProperty("key", out var keyValue) || keyValue.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("The Chromium extension manifest must contain its fixed public key.");
        byte[] publicKey = Convert.FromBase64String(keyValue.GetString()!);
        byte[] digest = SHA256.HashData(publicKey);
        return string.Concat(digest.Take(16).SelectMany(value => new[]
        {
            (char)('a' + (value >> 4)),
            (char)('a' + (value & 0x0F))
        }));
    }

    private void VerifyInstallation()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(Home) || !Directory.Exists(Home))
                throw new InvalidOperationException("No saved installation was found. Install EMPTY1 first.");

            string runtimeExe = Path.Combine(Home, "Runtime", "EMPTY1.Reader.exe");
            string firefoxManifest = Path.Combine(Home, "native-host-firefox.json");
            string chromiumManifest = Path.Combine(Home, "native-host-chromium.json");
            string firefoxExtension = Path.Combine(Home, "Extension", "manifest.json");
            string chromiumExtension = Path.Combine(Home, "Extension", "chromium", "manifest.json");
            var failures = new List<string>();

            if (!File.Exists(runtimeExe)) failures.Add("Windows native-host executable is missing.");
            if (!File.Exists(firefoxManifest)) failures.Add("Firefox native-host manifest is missing.");
            if (!File.Exists(chromiumManifest)) failures.Add("Chromium native-host manifest is missing.");
            if (!File.Exists(firefoxExtension)) failures.Add("Firefox extension manifest is missing.");
            if (!File.Exists(chromiumExtension)) failures.Add("Chromium extension manifest is missing.");

            string firefoxId = "empty1-local-access@mozilla.org";
            string chromiumId = "";
            if (File.Exists(firefoxExtension))
            {
                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(firefoxExtension));
                    var root = document.RootElement;
                    if (!root.TryGetProperty("browser_specific_settings", out var browserSettings) ||
                        !browserSettings.TryGetProperty("gecko", out var gecko) ||
                        !gecko.TryGetProperty("id", out var idValue) ||
                        idValue.GetString() != firefoxId)
                        failures.Add("Firefox extension ID is missing or does not match the native-host allowlist.");
                    if (!root.TryGetProperty("background", out var background) ||
                        !background.TryGetProperty("scripts", out var scripts) ||
                        !scripts.EnumerateArray().Any(x => x.GetString() == "background.js"))
                        failures.Add("Firefox extension background script is missing or invalid.");
                }
                catch (Exception ex) { failures.Add("Firefox extension manifest could not be validated: " + ex.Message); }
            }

            if (File.Exists(chromiumExtension))
            {
                try
                {
                    chromiumId = GetChromiumExtensionId(chromiumExtension);
                    using var document = JsonDocument.Parse(File.ReadAllText(chromiumExtension));
                    var root = document.RootElement;
                    if (!root.TryGetProperty("background", out var background) ||
                        !background.TryGetProperty("service_worker", out var worker) ||
                        worker.GetString() != "background.js")
                        failures.Add("Chromium extension background service worker is missing or invalid.");
                    if (!root.TryGetProperty("host_permissions", out var hostPermissions) ||
                        !hostPermissions.EnumerateArray().Any(x => x.GetString() == "https://chatgpt.com/*"))
                        failures.Add("Chromium extension ChatGPT host permission is missing.");
                }
                catch (Exception ex) { failures.Add("Chromium extension manifest could not be validated: " + ex.Message); }
            }

            if (File.Exists(runtimeExe) && File.Exists(firefoxManifest))
            {
                CheckNativeHostManifest(firefoxManifest, runtimeExe, "allowed_extensions", firefoxId, "Firefox", failures);
                var probe = NativeHostDiagnostics.Probe(runtimeExe, firefoxManifest, firefoxId);
                if (!probe.Ok)
                    failures.Add("Installed Firefox native-host handshake failed: " + (probe.Error ?? "No response."));
                else if (!SetupForm.IsOwnedRegistrationPath(probe.Path, runtimeExe))
                    failures.Add("Installed Firefox native host responded, but reported an unexpected executable path: " + (probe.Path ?? "(missing path)"));
            }
            if (File.Exists(runtimeExe) && File.Exists(chromiumManifest) && !string.IsNullOrEmpty(chromiumId))
                CheckNativeHostManifest(chromiumManifest, runtimeExe, "allowed_origins",
                    "chrome-extension://" + chromiumId + "/", "Chromium", failures);

            CheckRegistry(@"Software\Mozilla\NativeMessagingHosts\com.empty1.localreader", firefoxManifest, "Firefox", failures);
            CheckRegistry(@"Software\Google\Chrome\NativeMessagingHosts\com.empty1.localreader", chromiumManifest, "Chrome", failures);
            CheckRegistry(@"Software\Microsoft\Edge\NativeMessagingHosts\com.empty1.localreader", chromiumManifest, "Edge", failures);

            string report = failures.Count == 0
                ? "EMPTY1 installation files, browser extension settings, host manifests, executable paths, and Firefox, Chrome, and Edge registrations are valid."
                : "EMPTY1 installation needs repair:" + Environment.NewLine + Environment.NewLine +
                  "• " + string.Join(Environment.NewLine + "• ", failures);
            status.Text = report;
            MessageBox.Show(this, report, "EMPTY1 installation check",
                MessageBoxButtons.OK, failures.Count == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "EMPTY1 installation check", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static void CheckNativeHostManifest(
        string manifestPath,
        string expectedExecutable,
        string allowlistProperty,
        string expectedAllowlistValue,
        string browser,
        List<string> failures)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var root = document.RootElement;
            if (!root.TryGetProperty("name", out var name) || name.GetString() != "com.empty1.localreader")
                failures.Add(browser + " native-host manifest has the wrong host name.");
            if (!root.TryGetProperty("type", out var type) || type.GetString() != "stdio")
                failures.Add(browser + " native-host manifest is not configured for stdio messaging.");
            string? executable = root.TryGetProperty("path", out var pathValue) ? pathValue.GetString() : null;
            if (!IsOwnedRegistrationPath(executable, expectedExecutable))
                failures.Add(browser + " native-host manifest points to a missing or incorrect executable.");
            if (!root.TryGetProperty(allowlistProperty, out var allowlist) ||
                allowlist.ValueKind != JsonValueKind.Array ||
                !allowlist.EnumerateArray().Any(x => x.GetString() == expectedAllowlistValue))
                failures.Add(browser + " native-host manifest allowlist does not match the installed extension.");
        }
        catch (Exception ex)
        {
            failures.Add(browser + " native-host manifest could not be validated: " + ex.Message);
        }
    }

    private static void CheckRegistry(string keyPath, string expectedManifest, string browser, List<string> failures)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(keyPath, false);
            string? actual = key?.GetValue("") as string;
            if (string.IsNullOrWhiteSpace(actual) ||
                !string.Equals(Path.GetFullPath(actual), Path.GetFullPath(expectedManifest), StringComparison.OrdinalIgnoreCase))
                failures.Add(browser + " native-host registry entry is missing or points to the wrong manifest.");
        }
        catch (Exception ex) { failures.Add(browser + " registry check failed: " + ex.Message); }
    }

    private void OpenExtensionFolder()
    {
        if (string.IsNullOrWhiteSpace(Home) || !Directory.Exists(ExtensionPath))
        {
            status.Text = "Install EMPTY1 first.";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + ExtensionPath + "\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not open File Explorer: " + ex.Message, "EMPTY1", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void Uninstall()
    {
        if (string.IsNullOrWhiteSpace(Home) || !Directory.Exists(Home))
        {
            status.Text = "No saved EMPTY1 installation was found.";
            return;
        }
        if (MessageBox.Show(this, "Remove EMPTY1 from this PC? Its saved install folder is:\n\n" + Home,
            "Uninstall", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        try
        {
            var preservedRegistrations = new List<string>();
            if (!UnregisterOwned(@"Software\Mozilla\NativeMessagingHosts\com.empty1.localreader",
                Path.Combine(Home, "native-host-firefox.json")))
                preservedRegistrations.Add("Firefox");
            if (!UnregisterOwned(@"Software\Google\Chrome\NativeMessagingHosts\com.empty1.localreader",
                Path.Combine(Home, "native-host-chromium.json")))
                preservedRegistrations.Add("Chrome");
            if (!UnregisterOwned(@"Software\Microsoft\Edge\NativeMessagingHosts\com.empty1.localreader",
                Path.Combine(Home, "native-host-chromium.json")))
                preservedRegistrations.Add("Edge");

            if (RegistrationStillReferencesFiles(
                    @"Software\Mozilla\NativeMessagingHosts\com.empty1.localreader",
                    Path.Combine(Home, "native-host-firefox.json")) ||
                RegistrationStillReferencesFiles(
                    @"Software\Google\Chrome\NativeMessagingHosts\com.empty1.localreader",
                    Path.Combine(Home, "native-host-chromium.json")) ||
                RegistrationStillReferencesFiles(
                    @"Software\Microsoft\Edge\NativeMessagingHosts\com.empty1.localreader",
                    Path.Combine(Home, "native-host-chromium.json")))
            {
                throw new InvalidOperationException(
                    "Uninstall stopped because Windows would not remove an EMPTY1-owned browser registration. The installation files were kept so the registered native host remains usable. Check registry permissions and retry.");
            }

            Registry.CurrentUser.DeleteSubKeyTree(SettingsKey, false);
            RemoveOwnedFiles(Home);
            Home = "";
            status.Text = preservedRegistrations.Count == 0
                ? "Removed EMPTY1. Other files in the selected folder were left untouched."
                : "Removed EMPTY1. Preserved browser native-host registrations that were not owned by this installation: " +
                  string.Join(", ", preservedRegistrations) + ". Other files in the selected folder were left untouched.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "EMPTY1 uninstall error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    internal static string? CleanupInstallationBackup(string backupHome)
    {
        if (!Directory.Exists(backupHome))
            return null;

        try
        {
            RemoveOwnedFiles(backupHome);
            if (!Directory.Exists(backupHome))
                return null;

            if (Directory.EnumerateFileSystemEntries(backupHome).Any())
                return "Unrecognized or user-created files were preserved in the previous installation backup: " + backupHome;

            Directory.Delete(backupHome);
            return null;
        }
        catch (Exception ex)
        {
            return "The previous installation backup was preserved at " + backupHome +
                " because EMPTY1 could not safely remove its owned files: " + ex.Message;
        }
    }

    internal static void RemoveOwnedFiles(string home)
    {
        if (!Directory.Exists(home))
            return;
        if ((File.GetAttributes(home) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("EMPTY1 will not remove an installation directory that is a symbolic link or junction.");
        string extensionRoot = Path.Combine(home, "Extension");
        string runtimeRoot = Path.Combine(home, "Runtime");
        if (Directory.Exists(extensionRoot) && DevelopmentTools.ContainsReparsePoint(extensionRoot))
            throw new IOException("EMPTY1 cleanup stopped before deleting anything because the Extension folder contains a symbolic link or junction.");
        if (Directory.Exists(runtimeRoot) && DevelopmentTools.ContainsReparsePoint(runtimeRoot))
            throw new IOException("EMPTY1 cleanup stopped before deleting anything because the Runtime folder contains a symbolic link or junction.");
        string[] files =
        {
            "EMPTY1.Reader.exe",
            "native-host-chromium.json",
            "native-host-firefox.json",
            Path.Combine("Extension", "manifest.json"),
            Path.Combine("Extension", "background.js"),
            Path.Combine("Extension", "content.js"),
            Path.Combine("Extension", "test-content.js"),
            Path.Combine("Extension", "test-background.js"),
            Path.Combine("Extension", "test-result.js"),
            Path.Combine("Extension", "chromium", "manifest.json"),
            Path.Combine("Extension", "chromium", "background.js"),
            Path.Combine("Extension", "chromium", "content.js"),
            "README.txt"
        };
        foreach (var relative in files)
        {
            var file = Path.Combine(home, relative);
            if (File.Exists(file))
                File.Delete(file);
        }
        var chromium = Path.Combine(home, "Extension", "chromium");
        if (Directory.Exists(chromium) && !Directory.EnumerateFileSystemEntries(chromium).Any())
            Directory.Delete(chromium);
        var extension = Path.Combine(home, "Extension");
        if (Directory.Exists(extension) && !Directory.EnumerateFileSystemEntries(extension).Any())
            Directory.Delete(extension);
        var runtime = Path.Combine(home, "Runtime");
        if (Directory.Exists(runtime))
            Directory.Delete(runtime, true);
        if (!Directory.EnumerateFileSystemEntries(home).Any())
            Directory.Delete(home);
    }

    internal static void CopyDirectory(string source, string target)
    {
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("EMPTY1 does not follow symbolic links or junctions while copying directories.");
        if (WorkspacePolicy.IsWithin(source, target))
            throw new IOException("The copy destination cannot be inside the source directory.");

        Directory.CreateDirectory(target);
        var enumeration = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
            ReturnSpecialDirectories = false
        };
        foreach (var file in Directory.EnumerateFiles(source, "*", enumeration))
        {
            if (WorkspacePolicy.IsWithin(file, target))
                continue;
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
        }
        foreach (var directory in Directory.EnumerateDirectories(source, "*", enumeration))
        {
            string directoryName = Path.GetFileName(directory);
            if (string.Equals(directoryName, "EMPTY1-LocalAccess", StringComparison.OrdinalIgnoreCase) ||
                directoryName.StartsWith(".EMPTY1-LocalAccess.installing-", StringComparison.OrdinalIgnoreCase) ||
                directoryName.StartsWith(".EMPTY1-LocalAccess.backup-", StringComparison.OrdinalIgnoreCase))
                continue;

            // Recurse through source ancestors of the destination. Skip only
            // the destination itself and paths already inside its subtree.
            if (WorkspacePolicy.IsWithin(directory, target))
                continue;
            CopyDirectory(directory, Path.Combine(target, directoryName));
        }
    }

    private static void Open(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }
}

internal static class RuntimeDeployment
{
    public static void CopyFiles(string sourceDirectory, string destinationDirectory)
    {
        if (!Directory.Exists(sourceDirectory))
            throw new DirectoryNotFoundException("The application runtime folder is missing: " + sourceDirectory);
        if ((File.GetAttributes(sourceDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("EMPTY1 does not follow symbolic links or junctions while deploying its runtime.");
        if (WorkspacePolicy.IsWithin(sourceDirectory, destinationDirectory))
            throw new IOException("The runtime deployment destination cannot be inside its source folder.");
        Directory.CreateDirectory(destinationDirectory);
        var enumeration = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
            ReturnSpecialDirectories = false
        };
        foreach (var sourceFile in Directory.EnumerateFiles(sourceDirectory, "*", enumeration))
        {
            var targetFile = Path.Combine(destinationDirectory, Path.GetFileName(sourceFile));
            if (!string.Equals(Path.GetFullPath(sourceFile), Path.GetFullPath(targetFile), StringComparison.OrdinalIgnoreCase))
                File.Copy(sourceFile, targetFile, true);
        }

        foreach (var sourceSubdirectory in Directory.EnumerateDirectories(sourceDirectory, "*", enumeration))
        {
            // The browser extension and any previous/staged EMPTY1 install are
            // siblings of Runtime, not runtime payload. Exclude these folders even
            // when the user selected the extracted package directory as the parent.
            string sourceName = Path.GetFileName(sourceSubdirectory);
            if (string.Equals(sourceName, "Extension", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(sourceName, "EMPTY1-LocalAccess", StringComparison.OrdinalIgnoreCase) ||
                sourceName.StartsWith(".EMPTY1-LocalAccess.installing-", StringComparison.OrdinalIgnoreCase) ||
                sourceName.StartsWith(".EMPTY1-LocalAccess.backup-", StringComparison.OrdinalIgnoreCase))
                continue;
            var targetSubdirectory = Path.Combine(destinationDirectory, sourceName);
            // The user may choose the extracted package directory itself as
            // the install parent. The destination then sits under a source
            // directory; do not recursively copy that destination into itself.
            if (WorkspacePolicy.IsWithin(sourceSubdirectory, destinationDirectory))
                continue;
            CopyFiles(sourceSubdirectory, targetSubdirectory);
        }
    }
}

internal sealed class Request
{
    public string? Action { get; set; }
    public string? Path { get; set; }
    public int? StartLine { get; set; }
    public int? EndLine { get; set; }
    public string? DestinationPath { get; set; }
    public string? Query { get; set; }
    public string? SearchText { get; set; }
    public string? Pattern { get; set; }
    public bool Recursive { get; set; }
    public string? Content { get; set; }
    public bool Overwrite { get; set; }
    public string? FindText { get; set; }
    public string? ReplaceText { get; set; }
    public bool ReplaceAll { get; set; }
    public string? FileName { get; set; }
    public string[]? Arguments { get; set; }
    public string? WorkingDirectory { get; set; }
    public int? TimeoutMs { get; set; }
    public bool Background { get; set; }
    public bool RunAsAdmin { get; set; }
    public string? JobId { get; set; }
    public string? ScheduledTaskName { get; set; }
}
internal sealed class Response
{
    public bool Ok { get; init; }
    public string? Path { get; init; }
    public string? Content { get; init; }
    public long? SizeBytes { get; init; }
    public string? ModifiedUtc { get; init; }
    public bool Truncated { get; init; }
    public string? Error { get; init; }
    public string[]? Items { get; init; }
    public string[]? Matches { get; init; }
    public string? Stdout { get; init; }
    public string? Stderr { get; init; }
    public int? ProcessId { get; init; }
    public int? ExitCode { get; init; }
    public string? ProcessState { get; init; }
    public string? JobId { get; init; }
    public string? StartedUtc { get; init; }
    public string? FinishedUtc { get; init; }
    public static Response Fail(string message) => new() { Ok = false, Error = message };
}

internal static class NativeHost
{
    private const int MaxRequest = 1024 * 1024 - 4, MaxResponse = 1024 * 1024 - 4;
    public static int Process(Stream input, Stream output)
    {
        try
        {
            Span<byte> header = stackalloc byte[4]; ReadExactly(input, header);
            int size = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (size < 2 || size > MaxRequest) return Write(output, Response.Fail("Invalid request size."));
            var json = new byte[size]; ReadExactly(input, json);
            var request = JsonSerializer.Deserialize<Request>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (request is null) return Write(output, Response.Fail("Invalid request."));
            return Write(output, DevelopmentTools.Execute(request));
        }
        catch (Exception ex)
        {
            try { return Write(output, Response.Fail("Native host protocol failure: " + ex.Message)); }
            catch { return 1; }
        }
    }
    private static int Write(Stream output, Response response)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(response, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        if (bytes.Length > MaxResponse) bytes = JsonSerializer.SerializeToUtf8Bytes(Response.Fail("Response too large. Request a smaller line range."));
        Span<byte> header = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        output.Write(header); output.Write(bytes); output.Flush(); return 0;
    }
    private static void ReadExactly(Stream stream, Span<byte> data)
    {
        int offset = 0; while (offset < data.Length) { int n = stream.Read(data[offset..]); if (n == 0) throw new EndOfStreamException(); offset += n; }
    }
}

internal static class NativeHostDiagnostics
{
    private const int MaxResponse = 1024 * 1024 - 4;

    public static Response Probe(string executable, string manifestPath, string extensionId, int timeoutMs = 8000)
    {
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            return Response.Fail("The installed native-host executable is missing or its path is invalid.");
        if (string.IsNullOrWhiteSpace(manifestPath) || !Path.IsPathFullyQualified(manifestPath) || !File.Exists(manifestPath))
            return Response.Fail("The installed Firefox native-host manifest is missing or its path is invalid.");
        if (string.IsNullOrWhiteSpace(extensionId))
            return Response.Fail("The Firefox extension ID is missing.");

        try
        {
            byte[] request = JsonSerializer.SerializeToUtf8Bytes(new Request { Action = "ping" });
            byte[] frame = new byte[4 + request.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), request.Length);
            request.CopyTo(frame.AsSpan(4));

            var start = new ProcessStartInfo
            {
                FileName = Path.GetFullPath(executable),
                WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(executable))!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            // Firefox supplies the registered manifest path and extension ID.
            start.ArgumentList.Add(Path.GetFullPath(manifestPath));
            start.ArgumentList.Add(extensionId);

            using var process = Process.Start(start);
            if (process is null)
                return Response.Fail("Windows did not start the installed Firefox native host.");

            Task<string> standardError = process.StandardError.ReadToEndAsync();
            process.StandardInput.BaseStream.Write(frame);
            process.StandardInput.BaseStream.Flush();
            process.StandardInput.Close();

            if (!process.WaitForExit(Math.Clamp(timeoutMs, 1000, 30000)))
            {
                try { process.Kill(true); } catch { }
                try { process.WaitForExit(1000); } catch { }
                return Response.Fail("The installed Firefox native host did not answer its ping within the diagnostic timeout.");
            }

            Span<byte> header = stackalloc byte[4];
            ReadExactly(process.StandardOutput.BaseStream, header);
            int size = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (size < 2 || size > MaxResponse)
                return Response.Fail("The installed Firefox native host returned an invalid response length.");

            byte[] responseBytes = new byte[size];
            ReadExactly(process.StandardOutput.BaseStream, responseBytes);
            string stderr = standardError.GetAwaiter().GetResult().Trim();
            if (process.ExitCode != 0)
                return Response.Fail("The installed Firefox native host exited with code " + process.ExitCode + "." +
                    (stderr.Length == 0 ? "" : " " + stderr));

            return JsonSerializer.Deserialize<Response>(
                responseBytes,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? Response.Fail("The installed Firefox native host returned invalid JSON.");
        }
        catch (Exception ex)
        {
            return Response.Fail("The installed Firefox native-host probe failed: " + ex.Message);
        }
    }

    private static void ReadExactly(Stream stream, Span<byte> data)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            int count = stream.Read(data[offset..]);
            if (count == 0) throw new EndOfStreamException("The native host closed its response stream early.");
            offset += count;
        }
    }
}

internal static class Reader
{
    private const int MaxInput = 8 * 1024 * 1024, MaxChars = 100_000;
    public static Response Read(Request request)
    {
        try
        {
            string path = request.Path?.Trim() ?? "";
            if (path.Length == 0 || path.Length > 4096 || path.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0) return Response.Fail("Provide one valid full file path.");
            if (!Path.IsPathFullyQualified(path)) return Response.Fail("Use an absolute path, such as C:\\Users\\You\\Documents\\notes.txt or D:\\AI\\project\\README.md.");
            path = Path.GetFullPath(path);
            if (!File.Exists(path)) return Response.Fail("File not found or not a regular file.");
            var info = new FileInfo(path);
            string content; bool truncated = false;
            if (info.Length > MaxInput)
            {
                if (request.StartLine is null || request.EndLine is null) return Response.Fail($"File is {info.Length:N0} bytes. Request a line range: [[EMPTY1_READ {path} :: start-end]].");
                var range = ReadRange(path, request.StartLine.Value, request.EndLine.Value);
                if (!range.Ok) return Response.Fail(range.Error!);
                content = range.Text!; truncated = range.Truncated;
            }
            else
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var memory = new MemoryStream(); stream.CopyTo(memory);
                if (!Decode(memory.ToArray(), out var text)) return Response.Fail("This file is binary or uses an unsupported text encoding. The initial reader returns text content.");
                var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                int first = request.StartLine ?? 1, last = request.EndLine ?? lines.Length;
                if (first < 1 || last < first) return Response.Fail("Invalid line range; use positive start and end numbers.");
                if (first > lines.Length) return Response.Fail($"File contains {lines.Length:N0} lines; requested line is beyond the end.");
                content = string.Join("\n", lines.Skip(first - 1).Take(Math.Min(last, lines.Length) - first + 1));
                if (content.Length > MaxChars) { content = content[..MaxChars]; truncated = true; }
            }
            return new Response { Ok = true, Path = path, Content = content, SizeBytes = info.Length, ModifiedUtc = info.LastWriteTimeUtc.ToString("O"), Truncated = truncated };
        }
        catch (UnauthorizedAccessException) { return Response.Fail("Windows denied access to this file for the current account."); }
        catch (SecurityException) { return Response.Fail("Windows security permissions blocked access to this file."); }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { return Response.Fail("File read failed: " + ex.Message); }
        catch { return Response.Fail("File read failed. Check the path and Windows permissions."); }
    }

    private static (bool Ok, string? Text, bool Truncated, string? Error) ReadRange(string path, int first, int last)
    {
        if (first < 1 || last < first || last - first > 20000) return (false, null, false, "Invalid or excessively wide line range (maximum 20,001 lines).");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, true);
        int line = 0; while (line < first - 1) { if (reader.ReadLine() is null) return (false, null, false, "Requested start line is beyond the end of the file."); line++; }
        var result = new StringBuilder(); bool truncated = false;
        while (line < last)
        {
            var next = reader.ReadLine(); if (next is null) break;
            if (result.Length > 0) result.Append('\n');
            int remaining = MaxChars - result.Length;
            if (next.Length > remaining) { result.Append(next.AsSpan(0, Math.Max(0, remaining))); truncated = true; break; }
            result.Append(next); line++;
        }
        return (true, result.ToString(), truncated, null);
    }

    private static bool Decode(byte[] bytes, out string text)
    {
        text = "";
        try
        {
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) text = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) text = Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            else if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) text = new UTF8Encoding(false, true).GetString(bytes, 3, bytes.Length - 3);
            else text = new UTF8Encoding(false, true).GetString(bytes);
            if (text.Contains('\0')) return false;
            int controls = text.Count(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t' or '\f'));
            return text.Length == 0 || controls <= Math.Max(8, text.Length / 100);
        }
        catch (DecoderFallbackException) { return false; }
    }
}

internal static class SelfTest
{
    public static int Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "EMPTY1-Access-Test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string firefoxManifestPath = Path.Combine(AppContext.BaseDirectory, "Extension", "manifest.json");
            string chromiumManifestPath = Path.Combine(AppContext.BaseDirectory, "Extension", "chromium", "manifest.json");
            if (!File.Exists(firefoxManifestPath) || !File.Exists(chromiumManifestPath)) return 16;
            using (var firefoxManifest = JsonDocument.Parse(File.ReadAllText(firefoxManifestPath)))
            {
                var rootElement = firefoxManifest.RootElement;
                if (rootElement.GetProperty("browser_specific_settings").GetProperty("gecko").GetProperty("id").GetString() != "empty1-local-access@mozilla.org") return 17;
                if (!rootElement.GetProperty("background").TryGetProperty("scripts", out _)) return 18;
                if (rootElement.GetProperty("background").TryGetProperty("service_worker", out _)) return 19;
            }
            using (var chromiumManifest = JsonDocument.Parse(File.ReadAllText(chromiumManifestPath)))
            {
                var rootElement = chromiumManifest.RootElement;
                if (rootElement.GetProperty("background").GetProperty("service_worker").GetString() != "background.js") return 20;
                if (rootElement.GetProperty("background").TryGetProperty("scripts", out _)) return 21;
            }
            if (SetupForm.GetChromiumExtensionId(chromiumManifestPath) != "hhoeffbcgaeichemalnloimkgonbjndl") return 22;
            string supervisorRequest = Path.Combine(root, "request.json");
            if (Program.ResolveSupervisorRequestPath(new[] { "--process-supervisor", supervisorRequest }, root) != supervisorRequest) return 200;
            if (Program.ResolveSupervisorRequestPath(new[] { "--process-supervisor" }, root) != supervisorRequest) return 201;
            if (Program.ResolveSupervisorRequestPath(new[] { "--other" }, root) is not null) return 202;
            using (var startingState = JsonDocument.Parse("{\"Status\":\"starting\",\"ProcessId\":null}"))
                if (DetachedProcessLauncher.GetProcessId(startingState.RootElement) != 0) return 203;
            using (var runningState = JsonDocument.Parse("{\"Status\":\"running\",\"ProcessId\":1234}"))
                if (DetachedProcessLauncher.GetProcessId(runningState.RootElement) != 1234) return 204;
            if (!DetachedProcessLauncher.IsTaskNotFound(new FileNotFoundException("Task not found.")) ||
                DetachedProcessLauncher.IsTaskNotFound(new InvalidOperationException("Unrelated failure."))) return 206;
            if (!DetachedProcessLauncher.IsStartedStatus("running") ||
                !DetachedProcessLauncher.IsStartedStatus("completed") ||
                !DetachedProcessLauncher.IsStartedStatus("timedOut") ||
                !DetachedProcessLauncher.IsStartedStatus("stopped") ||
                DetachedProcessLauncher.IsStartedStatus("starting") ||
                DetachedProcessLauncher.IsStartedStatus("failed")) return 205;
            if (!SetupForm.IsOwnedRegistrationPath(@"C:\EMPTY1\native-host.json", @"c:\empty1\native-host.json")) return 65;
            if (SetupForm.IsOwnedRegistrationPath(@"C:\OtherHost\native-host.json", @"C:\EMPTY1\native-host.json")) return 66;
            if (SetupForm.IsOwnedRegistrationPath(null, @"C:\EMPTY1\native-host.json")) return 67;
            if (!SetupForm.IsRegistrationReplaceable(false, null, null)) return 86;
            if (!SetupForm.IsRegistrationReplaceable(true, @"C:\EMPTY1\native-host.json", @"C:\EMPTY1\native-host.json")) return 87;
            if (SetupForm.IsRegistrationReplaceable(true, null, @"C:\EMPTY1\native-host.json")) return 88;
            if (SetupForm.IsRegistrationReplaceable(true, @"C:\OtherHost\native-host.json", @"C:\EMPTY1\native-host.json")) return 90;

            string installSource = Path.Combine(root, "install-source");
            Directory.CreateDirectory(Path.Combine(installSource, "fr"));
            string sourceExecutable = Path.Combine(installSource, "EMPTY1.Reader.exe");
            File.WriteAllText(sourceExecutable, "test-executable");
            File.WriteAllText(Path.Combine(installSource, "EMPTY1.Reader.dll"), "test-assembly");
            File.WriteAllText(Path.Combine(installSource, "fr", "resources.dll"), "test-resources");
            string installTarget = Path.Combine(root, "install-target", "EMPTY1-LocalAccess");
            var registrations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string finalHostExecutable = Path.Combine(root, "install-final", "EMPTY1-LocalAccess", "Runtime", "EMPTY1.Reader.exe");
            SetupForm.PrepareInstallFiles(
                sourceExecutable,
                installSource,
                Path.Combine(AppContext.BaseDirectory, "Extension"),
                installTarget,
                (key, manifestPath) => registrations[key] = manifestPath,
                finalHostExecutable);
            string installedExecutable = Path.Combine(installTarget, "Runtime", "EMPTY1.Reader.exe");
            string installedFirefoxManifest = Path.Combine(installTarget, "native-host-firefox.json");
            string installedChromiumManifest = Path.Combine(installTarget, "native-host-chromium.json");
            if (!File.Exists(installedExecutable) || File.ReadAllText(installedExecutable) != "test-executable") return 51;
            if (!File.Exists(Path.Combine(installTarget, "Runtime", "fr", "resources.dll"))) return 52;
            if (!File.Exists(Path.Combine(installTarget, "Extension", "manifest.json"))) return 53;
            if (!File.Exists(Path.Combine(installTarget, "Extension", "chromium", "content.js"))) return 54;
            if (File.Exists(Path.Combine(installTarget, "Runtime", "Extension", "manifest.json"))) return 55;
            if (registrations.Count != 3) return 56;
            if (!registrations.ContainsKey(@"Software\Google\Chrome\NativeMessagingHosts\com.empty1.localreader") ||
                !registrations.ContainsKey(@"Software\Microsoft\Edge\NativeMessagingHosts\com.empty1.localreader") ||
                !registrations.ContainsKey(@"Software\Mozilla\NativeMessagingHosts\com.empty1.localreader")) return 57;
            var installedChromeNative = JsonDocument.Parse(File.ReadAllText(installedChromiumManifest)).RootElement;
            if (installedChromeNative.GetProperty("path").GetString() != finalHostExecutable) return 58;
            if (installedChromeNative.GetProperty("allowed_origins")[0].GetString() != "chrome-extension://hhoeffbcgaeichemalnloimkgonbjndl/") return 59;
            var installedFirefoxNative = JsonDocument.Parse(File.ReadAllText(installedFirefoxManifest)).RootElement;
            if (installedFirefoxNative.GetProperty("allowed_extensions")[0].GetString() != "empty1-local-access@mozilla.org") return 60;
            if (installedFirefoxNative.GetProperty("path").GetString() != finalHostExecutable) return 89;

            string file = Path.Combine(root, "folder with spaces", "sample.anyext"); Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "one\ntwo\nthree", new UTF8Encoding(false));
            var full = Reader.Read(new Request { Action = "read", Path = file }); if (!full.Ok || full.Content != "one\ntwo\nthree") return 1;
            var range = Reader.Read(new Request { Action = "read", Path = file, StartLine = 2, EndLine = 3 }); if (!range.Ok || range.Content != "two\nthree") return 2;
            string unicodeFile = Path.Combine(root, "long-unicode.txt");
            File.WriteAllText(unicodeFile, new string('é', 130_000), new UTF8Encoding(false));
            var boundedRead = Reader.Read(new Request { Action = "read", Path = unicodeFile });
            if (!boundedRead.Ok || !boundedRead.Truncated || boundedRead.Content?.Length != 100_000) return 42;
            if (JsonSerializer.SerializeToUtf8Bytes(boundedRead).Length >= 1024 * 1024) return 43;
            if (Reader.Read(new Request { Action = "read", Path = "relative.txt" }).Ok) return 3;
            string binary = Path.Combine(root, "x.bin"); File.WriteAllBytes(binary, new byte[] { 0, 1, 0, 255 }); if (Reader.Read(new Request { Action = "read", Path = binary }).Ok) return 4;
            string runtimeSource = Path.Combine(root, "runtime-source"); Directory.CreateDirectory(runtimeSource);
            File.WriteAllText(Path.Combine(runtimeSource, "EMPTY1.Reader.exe"), "native-host");
            File.WriteAllText(Path.Combine(runtimeSource, "EMPTY1.Reader.dll"), "managed-assembly");
            Directory.CreateDirectory(Path.Combine(runtimeSource, "fr"));
            File.WriteAllText(Path.Combine(runtimeSource, "fr", "resources.dll"), "satellite-assembly");
            Directory.CreateDirectory(Path.Combine(runtimeSource, "Extension"));
            File.WriteAllText(Path.Combine(runtimeSource, "Extension", "manifest.json"), "{}");
            string runtimeTarget = Path.Combine(root, "Runtime");
            RuntimeDeployment.CopyFiles(runtimeSource, runtimeTarget);
            if (File.ReadAllText(Path.Combine(runtimeTarget, "EMPTY1.Reader.exe")) != "native-host") return 5;

            // Reproduce the actual installer when the user selects the extracted
            // package folder itself as the install parent (destination is nested
            // inside the source folder and must be excluded from recursive copy).
            string nestedSource = Path.Combine(root, "package-folder-selected");
            Directory.CreateDirectory(Path.Combine(nestedSource, "Extension"));
            File.WriteAllText(Path.Combine(nestedSource, "EMPTY1.Reader.exe"), "source-exe");
            File.WriteAllText(Path.Combine(nestedSource, "EMPTY1.Reader.dll"), "source-dll");
            Directory.CreateDirectory(Path.Combine(nestedSource, "EMPTY1-LocalAccess", "Runtime"));
            string nestedRuntime = Path.Combine(nestedSource, "EMPTY1-LocalAccess", "Runtime");
            RuntimeDeployment.CopyFiles(nestedSource, nestedRuntime);
            if (File.ReadAllText(Path.Combine(nestedRuntime, "EMPTY1.Reader.exe")) != "source-exe") return 63;
            if (Directory.Exists(Path.Combine(nestedRuntime, "EMPTY1-LocalAccess"))) return 64;

            string installedSource = Path.Combine(root, "previous-install-source");
            Directory.CreateDirectory(Path.Combine(installedSource, "EMPTY1-LocalAccess", "Runtime"));
            File.WriteAllText(Path.Combine(installedSource, "EMPTY1.Reader.exe"), "package-exe");
            File.WriteAllText(Path.Combine(installedSource, "EMPTY1-LocalAccess", "Runtime", "EMPTY1.Reader.exe"), "old-installed-exe");
            string newStageRuntime = Path.Combine(installedSource, ".EMPTY1-LocalAccess.installing-test", "Runtime");
            Directory.CreateDirectory(newStageRuntime);
            RuntimeDeployment.CopyFiles(installedSource, newStageRuntime);
            if (File.ReadAllText(Path.Combine(newStageRuntime, "EMPTY1.Reader.exe")) != "package-exe") return 76;
            if (Directory.Exists(Path.Combine(newStageRuntime, "EMPTY1-LocalAccess"))) return 77;
            if (Directory.Exists(Path.Combine(newStageRuntime, ".EMPTY1-LocalAccess.installing-test"))) return 78;

            string runtimeNestedSource = Path.Combine(root, "runtime-nested-source");
            Directory.CreateDirectory(Path.Combine(runtimeNestedSource, "payload"));
            File.WriteAllText(Path.Combine(runtimeNestedSource, "root.dll"), "root");
            File.WriteAllText(Path.Combine(runtimeNestedSource, "payload", "asset.dll"), "asset");
            // The real installer creates a uniquely named staging sibling under
            // the selected parent; that staging subtree must never be copied.
            string runtimeNestedTarget = Path.Combine(runtimeNestedSource, ".EMPTY1-LocalAccess.installing-test", "Runtime");
            RuntimeDeployment.CopyFiles(runtimeNestedSource, runtimeNestedTarget);
            if (File.ReadAllText(Path.Combine(runtimeNestedTarget, "root.dll")) != "root") return 79;
            if (File.ReadAllText(Path.Combine(runtimeNestedTarget, "payload", "asset.dll")) != "asset") return 80;
            if (Directory.Exists(Path.Combine(runtimeNestedTarget, ".EMPTY1-LocalAccess.installing-test"))) return 81;

            string extensionSource = Path.Combine(root, "extension-source");
            Directory.CreateDirectory(Path.Combine(extensionSource, "chromium"));
            File.WriteAllText(Path.Combine(extensionSource, "manifest.json"), "{}");
            File.WriteAllText(Path.Combine(extensionSource, "background.js"), "firefox-background");
            File.WriteAllText(Path.Combine(extensionSource, "chromium", "manifest.json"), "{}");
            File.WriteAllText(Path.Combine(extensionSource, "chromium", "content.js"), "chromium-content");
            string nestedExtensionTarget = Path.Combine(extensionSource, "chromium", "EMPTY1-LocalAccess", "Extension");
            SetupForm.CopyDirectory(extensionSource, nestedExtensionTarget);
            if (!File.Exists(Path.Combine(nestedExtensionTarget, "manifest.json"))) return 71;
            if (!File.Exists(Path.Combine(nestedExtensionTarget, "background.js"))) return 72;
            if (!File.Exists(Path.Combine(nestedExtensionTarget, "chromium", "manifest.json"))) return 73;
            if (!File.Exists(Path.Combine(nestedExtensionTarget, "chromium", "content.js"))) return 74;
            if (Directory.Exists(Path.Combine(nestedExtensionTarget, "chromium", "EMPTY1-LocalAccess"))) return 75;
            if (Directory.Exists(Path.Combine(nestedExtensionTarget, "chromium", "EMPTY1-LocalAccess", "Runtime"))) return 84;
            if (File.ReadAllText(Path.Combine(runtimeTarget, "EMPTY1.Reader.dll")) != "managed-assembly") return 6;
            if (File.ReadAllText(Path.Combine(runtimeTarget, "fr", "resources.dll")) != "satellite-assembly") return 7;
            if (Directory.Exists(Path.Combine(runtimeTarget, "Extension"))) return 8;

            string cleanupRoot = Path.Combine(root, "cleanup-test");
            Directory.CreateDirectory(Path.Combine(cleanupRoot, "Runtime", "nested"));
            File.WriteAllText(Path.Combine(cleanupRoot, "Runtime", "nested", "owned.dll"), "owned");
            foreach (string relative in new[]
            {
                "EMPTY1.Reader.exe", "native-host-chromium.json", "native-host-firefox.json",
                Path.Combine("Extension", "manifest.json"),
                Path.Combine("Extension", "background.js"),
                Path.Combine("Extension", "content.js"),
                Path.Combine("Extension", "test-content.js"),
                Path.Combine("Extension", "test-background.js"),
                Path.Combine("Extension", "chromium", "manifest.json"),
                Path.Combine("Extension", "chromium", "background.js"),
                Path.Combine("Extension", "chromium", "content.js"),
                "README.txt"
            })
            {
                string ownedPath = Path.Combine(cleanupRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(ownedPath)!);
                File.WriteAllText(ownedPath, "owned");
            }
            string userFile = Path.Combine(cleanupRoot, "user-notes.txt");
            File.WriteAllText(userFile, "keep");
            SetupForm.RemoveOwnedFiles(cleanupRoot);
            if (Directory.Exists(Path.Combine(cleanupRoot, "Runtime"))) return 45;
            if (Directory.Exists(Path.Combine(cleanupRoot, "Extension"))) return 46;
            if (!File.Exists(userFile) || File.ReadAllText(userFile) != "keep") return 47;
            Directory.Delete(cleanupRoot, true);

            string upgradeBackup = Path.Combine(root, "upgrade-backup-preserve-test");
            Directory.CreateDirectory(Path.Combine(upgradeBackup, "Runtime"));
            string oldOwnedExe = Path.Combine(upgradeBackup, "EMPTY1.Reader.exe");
            string savedUserFile = Path.Combine(upgradeBackup, "user-created-notes.txt");
            File.WriteAllText(oldOwnedExe, "owned executable");
            File.WriteAllText(savedUserFile, "preserve these notes");
            string? backupWarning = SetupForm.CleanupInstallationBackup(upgradeBackup);
            if (string.IsNullOrWhiteSpace(backupWarning) ||
                File.Exists(oldOwnedExe) ||
                !File.Exists(savedUserFile) ||
                File.ReadAllText(savedUserFile) != "preserve these notes" ||
                !Directory.Exists(upgradeBackup) ||
                !backupWarning.Contains(upgradeBackup, StringComparison.Ordinal))
                return 110;
            Directory.Delete(upgradeBackup, true);

            string preserveRoot = Path.Combine(root, "cleanup-preserve-test");
            Directory.CreateDirectory(Path.Combine(preserveRoot, "Extension", "chromium"));
            File.WriteAllText(Path.Combine(preserveRoot, "Extension", "chromium", "custom.js"), "user content");
            SetupForm.RemoveOwnedFiles(preserveRoot);
            if (!File.Exists(Path.Combine(preserveRoot, "Extension", "chromium", "custom.js"))) return 49;
            if (!Directory.Exists(Path.Combine(preserveRoot, "Extension"))) return 50;
            Directory.Delete(preserveRoot, true);

            var request = JsonSerializer.SerializeToUtf8Bytes(new { action = "read", path = file });
            var frame = new byte[4 + request.Length]; BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), request.Length); request.CopyTo(frame.AsSpan(4));
            using var input = new MemoryStream(frame); using var output = new MemoryStream();
            if (NativeHost.Process(input, output) != 0) return 9;
            var bytes = output.ToArray(); int size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0, 4));
            var response = JsonSerializer.Deserialize<Response>(bytes.AsSpan(4, size), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (response is null || !response.Ok || response.Content != "one\ntwo\nthree") return 10;

            // Probe the actual published executable with Firefox-style native-host
            // arguments and a ping frame, then verify a normal file request too.
            string probeManifest = Path.Combine(root, "native-host-probe.json");
            File.WriteAllText(probeManifest, "{}");
            var pingProbe = NativeHostDiagnostics.Probe(
                Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the current executable."),
                probeManifest,
                "empty1-local-access@mozilla.org");
            if (!pingProbe.Ok ||
                pingProbe.Content != "EMPTY1 native messaging host is ready." ||
                !SetupForm.IsOwnedRegistrationPath(pingProbe.Path, Environment.ProcessPath))
            {
                WriteDiagnostic("Actual executable native-host ping probe failed: " + (pingProbe.Error ?? pingProbe.Content ?? "(no response)"));
                return 14;
            }
            if (!NativeHostProcessTest(root, file)) return 12;
            int backgroundTest = NativeHostBackgroundProcessTest(root);
            if (backgroundTest != 0)
            {
                WriteDiagnostic("Native host background-process integration test returned code " + backgroundTest + ".");
                return backgroundTest;
            }
            if (ElevatedRunner.StartupWaitTimeoutMs(new Request { Action = "start", TimeoutMs = 0 }) != 60_000) return 96;
            if (ElevatedRunner.StartupWaitTimeoutMs(new Request { Action = "run", Background = true, TimeoutMs = 0 }) != 60_000) return 97;
            if (ElevatedRunner.StartupWaitTimeoutMs(new Request { Action = "write", TimeoutMs = 0 }) != 60_000) return 98;
            if (ElevatedRunner.StartupWaitTimeoutMs(new Request { Action = "run", TimeoutMs = 0 }) != 1000) return 99;
            DateTimeOffset processIdentitySample = DateTimeOffset.UtcNow;
            if (!ProcessSupervisor.IsSameProcessInstance(processIdentitySample.UtcDateTime.AddMilliseconds(500), processIdentitySample)) return 100;
            if (ProcessSupervisor.IsSameProcessInstance(processIdentitySample.UtcDateTime.AddSeconds(2), processIdentitySample)) return 101;

            string elevationRequestPath = Path.Combine(root, "elevation.request.json");
            if (ElevatedRunner.ResponsePathFor(elevationRequestPath) != Path.Combine(root, "elevation.request.response.json"))
            {
                WriteDiagnostic("Elevated response file path assertion failed.");
                return 15;
            }
            int developmentTest = DevelopmentToolsSelfTest.Run();
            if (developmentTest != 0)
                WriteDiagnostic("Development-tool self-test returned code " + developmentTest + ".");
            return developmentTest;
        }
        catch { return 13; }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static void WriteDiagnostic(string message)
    {
        try
        {
            string path = Path.Combine(Path.GetTempPath(), "EMPTY1-selftest-" + Environment.ProcessId + ".txt");
            File.AppendAllText(path, (File.Exists(path) ? Environment.NewLine : "") + message, new UTF8Encoding(false));
        }
        catch { }
    }

    private static bool NativeHostProcessTest(string root, string file)
    {
        return NativeHostInvocationTest(root, new { action = "read", path = file }, firefox: true) &&
            NativeHostInvocationTest(root, new { action = "read", path = file }, firefox: false);
    }

    private static bool NativeHostInvocationTest(string root, object command, bool firefox)
    {
        try
        {
            string hostManifest = Path.Combine(root, "native-host-test.json");
            File.WriteAllText(hostManifest, "{}");
            var request = JsonSerializer.SerializeToUtf8Bytes(command);
            var frame = new byte[4 + request.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), request.Length);
            request.CopyTo(frame.AsSpan(4));

            var start = new ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the current executable."),
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            if (firefox)
            {
                start.ArgumentList.Add(hostManifest);
                start.ArgumentList.Add("empty1-local-access@mozilla.org");
            }
            else
            {
                start.ArgumentList.Add("chrome-extension://hhoeffbcgaeichemalnloimkgonbjndl/");
                start.ArgumentList.Add("--parent-window=0");
            }

            using var process = Process.Start(start);
            if (process is null) return false;
            process.StandardInput.BaseStream.Write(frame);
            process.StandardInput.BaseStream.Flush();
            process.StandardInput.Close();

            Span<byte> responseHeader = stackalloc byte[4];
            ReadExactly(process.StandardOutput.BaseStream, responseHeader);
            int responseSize = BinaryPrimitives.ReadInt32LittleEndian(responseHeader);
            if (responseSize < 2 || responseSize > 900 * 1024) return false;
            var responseBytes = new byte[responseSize];
            ReadExactly(process.StandardOutput.BaseStream, responseBytes);
            if (!process.WaitForExit(5000) || process.ExitCode != 0) return false;

            var actual = JsonSerializer.Deserialize<Response>(responseBytes,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return actual is not null && actual.Ok && actual.Content == "one\ntwo\nthree";
        }
        catch { return false; }
    }

    private static int NativeHostBackgroundProcessTest(string root)
    {
        try
        {
            string completedFile = Path.Combine(root, "native-host-background-complete.txt");
            var requestObject = new Request
            {
                Action = "start",
                FileName = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the self-test executable."),
                Arguments = new[] { "--self-test-child-write", completedFile },
                WorkingDirectory = root,
                TimeoutMs = 15000
            };
            var request = JsonSerializer.SerializeToUtf8Bytes(requestObject);
            var frame = new byte[4 + request.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), request.Length);
            request.CopyTo(frame.AsSpan(4));

            string hostManifest = Path.Combine(root, "native-host-background-test.json");
            File.WriteAllText(hostManifest, "{}");
            var start = new ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the self-test executable."),
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            start.ArgumentList.Add(hostManifest);
            start.ArgumentList.Add("empty1-local-access@mozilla.org");

            using var host = Process.Start(start);
            if (host is null) return 141;
            host.StandardInput.BaseStream.Write(frame);
            host.StandardInput.BaseStream.Flush();
            host.StandardInput.Close();

            Span<byte> header = stackalloc byte[4];
            ReadExactly(host.StandardOutput.BaseStream, header);
            int responseSize = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (responseSize < 2 || responseSize > 900 * 1024) return 142;
            var responseBytes = new byte[responseSize];
            ReadExactly(host.StandardOutput.BaseStream, responseBytes);
            if (!host.WaitForExit(5000) || host.ExitCode != 0) return 143;

            var started = JsonSerializer.Deserialize<Response>(responseBytes,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (started is null) return 144;
            if (started.ProcessId is not null) return 156;
            if (!started.Ok)
            {
                string error = started.Error ?? "The native host returned an empty error.";
                WriteDiagnostic("Background start response failed: " + error);
                if (error.Contains("(Win32 error 5)", StringComparison.OrdinalIgnoreCase)) return 155;
                if (error.Contains("(Win32 error 87)", StringComparison.OrdinalIgnoreCase)) return 156;
                return 146;
            }
            if (string.IsNullOrWhiteSpace(started.JobId)) return 147;

            string scheduledJobsRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EMPTY1", "Jobs");
            string scheduledRequestPath = Path.Combine(scheduledJobsRoot, started.JobId, "request.json");
            var scheduledRequest = JsonSerializer.Deserialize<Request>(File.ReadAllText(scheduledRequestPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (!string.IsNullOrWhiteSpace(scheduledRequest?.ScheduledTaskName) &&
                !DetachedProcessLauncher.IsScheduledTaskRegistered(scheduledRequest.ScheduledTaskName))
            {
                WriteDiagnostic("The Task Scheduler task disappeared before the background process reached terminal status.");
                return 155;
            }

            for (int attempt = 0; attempt < 100; attempt++)
            {
                var state = ProcessSupervisor.Status(new Request { Action = "status", JobId = started.JobId });
                if (state.ProcessState == "completed")
                {
                    if (!File.Exists(completedFile) ||
                        !File.ReadAllText(completedFile).Contains("EMPTY1_NATIVE_BACKGROUND_OK", StringComparison.Ordinal))
                        return 148;

                    if (!string.IsNullOrWhiteSpace(scheduledRequest?.ScheduledTaskName))
                    {
                        bool taskStillRegistered = true;
                        for (int cleanupAttempt = 0; cleanupAttempt < 50; cleanupAttempt++)
                        {
                            // Status performs cleanup outside the task action; repeat
                            // while Windows finishes releasing the supervisor process.
                            var cleanupStatus = ProcessSupervisor.Status(new Request { Action = "status", JobId = started.JobId });
                            if (!string.IsNullOrWhiteSpace(cleanupStatus.Content))
                                WriteDiagnostic(cleanupStatus.Content);
                            taskStillRegistered = DetachedProcessLauncher.IsScheduledTaskRegistered(scheduledRequest.ScheduledTaskName);
                            if (!taskStillRegistered) break;
                            Thread.Sleep(100);
                        }
                        if (taskStillRegistered)
                        {
                            WriteDiagnostic("The Task Scheduler fallback task was still registered after terminal-state cleanup.");
                            return 154;
                        }
                    }
                    return 0;
                }
                if (state.ProcessState == "failed")
                {
                    WriteDiagnostic("Background supervisor state failure: " + (state.Content ?? "(no error details)"));
                    return 149;
                }
                if (state.ProcessState == "timedOut") return 150;
                if (state.ProcessState == "stopped") return 151;
                Thread.Sleep(100);
            }
            return 152;
        }
        catch (Exception ex)
        {
            WriteDiagnostic("Native background-process self-test threw: " + ex);
            return 153;
        }
    }
    private static void ReadExactly(Stream stream, Span<byte> data)
    {
        int offset = 0;
        while (offset < data.Length)
        {
            int count = stream.Read(data[offset..]);
            if (count == 0) throw new EndOfStreamException();
            offset += count;
        }
    }
}


internal static class DevelopmentTools
{
    private const int MaxTextChars = 35_000;
    private const int MaxSearchFiles = 5000;
    private const int MaxSearchMatches = 100;
    private const int MaxListEntries = 150;
    private const int MaxListedPathChars = 350;
    private const int MaxSearchPathChars = 400;
    private const int MaxSearchExcerptChars = 300;

    public static Response Execute(Request request)
    {
        try
        {
            string action = (request.Action ?? "").Trim().ToLowerInvariant();
            if (action is "run" or "build" or "test" or "debug" or "start")
            {
                if (string.IsNullOrWhiteSpace(request.WorkingDirectory))
                    request.WorkingDirectory = Environment.CurrentDirectory;
                else if (!Path.IsPathFullyQualified(request.WorkingDirectory))
                    return Response.Fail("Use an absolute workingDirectory path for program execution.");
                if (!Directory.Exists(request.WorkingDirectory))
                    return Response.Fail("Working directory does not exist: " + request.WorkingDirectory);

                string executable = request.FileName ?? request.Path ?? "";
                if (Path.IsPathRooted(executable) && !Path.IsPathFullyQualified(executable))
                    return Response.Fail("Use a fully qualified executable path, not a drive-relative path such as C:tool.exe.");
            }

            // Authorize the original path before Path.GetFullPath can collapse
            // junction\.. components that resolve outside the selected workspace.
            if (!WorkspacePolicy.Authorize(request, out var reason))
                return Response.Fail(reason);

            if (action is "run" or "build" or "test" or "debug" or "start")
                request.WorkingDirectory = Path.GetFullPath(request.WorkingDirectory!);

            if (request.RunAsAdmin && !ElevatedRunner.IsElevated())
                return ElevatedRunner.Execute(request);

            return ExecuteCore(request);
        }
        catch (UnauthorizedAccessException)
        {
            return Response.Fail("Windows denied access. Check the account permissions or request an administrative run.");
        }
        catch (Exception ex)
        {
            return Response.Fail("Development operation failed: " + ex.Message);
        }
    }

    internal static Response ExecuteCore(Request request)
    {
        return (request.Action ?? "").Trim().ToLowerInvariant() switch
        {
            "ping" => new Response { Ok = true, Content = "EMPTY1 native messaging host is ready.", Path = Environment.ProcessPath, ProcessId = Environment.ProcessId },
            "read" => Reader.Read(request),
            "list" => List(request),
            "search" => Search(request),
            "write" or "create" or "update" => Write(request),
            "replace" or "edit" or "patch" => Replace(request),
            "copy" => CopyOrMove(request, move: false),
            "move" => CopyOrMove(request, move: true),
            "delete" => Delete(request),
            "mkdir" => MakeDirectory(request),
            "run" or "build" or "test" or "debug" => Run(request),
            "start" => ProcessSupervisor.Start(request),
            "status" => ProcessSupervisor.Status(request),
            "output" => ProcessSupervisor.Output(request),
            "stop" => ProcessSupervisor.Stop(request),
            _ => Response.Fail("Unknown action. Supported actions: ping, read, list, search, write, update, replace, copy, move, delete, mkdir, run, build, test, debug, start, status, output, stop.")
        };
    }

    private static Response List(Request request)
    {
        string path = RequiredFullPath(request.Path, "directory");
        if (!Directory.Exists(path)) return Response.Fail("Directory not found: " + path);

        var entries = new List<string>();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = request.Recursive,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false
        };
        bool truncated = false;
        foreach (string directory in Directory.EnumerateDirectories(path, "*", options))
        {
            string relative = Path.GetRelativePath(path, directory);
            if (relative.Length > MaxListedPathChars) { relative = relative[..MaxListedPathChars]; truncated = true; }
            entries.Add("[DIR] " + relative);
            if (entries.Count >= MaxListEntries) { truncated = true; break; }
        }
        if (entries.Count < MaxListEntries)
        {
            foreach (string file in Directory.EnumerateFiles(path, "*", options))
            {
                var info = new FileInfo(file);
                string relative = Path.GetRelativePath(path, file);
                if (relative.Length > MaxListedPathChars) { relative = relative[..MaxListedPathChars]; truncated = true; }
                entries.Add("[FILE] " + relative + " (" + info.Length.ToString("N0") + " bytes)");
                if (entries.Count >= MaxListEntries) { truncated = true; break; }
            }
        }
        return new Response { Ok = true, Path = path, Items = entries.ToArray(), Truncated = truncated };
    }

    private static Response Search(Request request)
    {
        string root = RequiredFullPath(request.Path, "search directory");
        string query = request.Query ?? request.SearchText ?? "";
        if (query.Length == 0) return Response.Fail("Provide a non-empty search query.");
        if (!Directory.Exists(root)) return Response.Fail("Directory not found: " + root);

        var matches = new List<string>();
        int filesScanned = 0;
        bool truncated = false;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = request.Recursive,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false
        };
        foreach (string file in Directory.EnumerateFiles(root, request.Pattern ?? "*", options))
        {
            if (++filesScanned > MaxSearchFiles) { truncated = true; break; }
            try
            {
                var info = new FileInfo(file);
                if (info.Length > 2 * 1024 * 1024) continue;
                string text = File.ReadAllText(file);
                if (text.Contains('\0')) continue;
                string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                for (int i = 0; i < lines.Length; i++)
                {
                    int index = lines[i].IndexOf(query, StringComparison.OrdinalIgnoreCase);
                    if (index < 0) continue;
                    string excerpt = lines[i].Trim();
                    if (excerpt.Length > MaxSearchExcerptChars) excerpt = excerpt[..MaxSearchExcerptChars];
                    string relative = Path.GetRelativePath(root, file);
                    if (relative.Length > MaxSearchPathChars) { relative = relative[..MaxSearchPathChars]; truncated = true; }
                    matches.Add(relative + ":" + (i + 1) + ": " + excerpt);
                    if (matches.Count >= MaxSearchMatches) { truncated = true; break; }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (matches.Count >= MaxSearchMatches) break;
        }

        return new Response
        {
            Ok = true,
            Path = root,
            Matches = matches.ToArray(),
            Content = "Scanned " + Math.Min(filesScanned, MaxSearchFiles).ToString("N0") + " files; found " + matches.Count.ToString("N0") + " matching lines.",
            Truncated = truncated
        };
    }

    private static Response Write(Request request)
    {
        string path = RequiredFullPath(request.Path, "file");
        string? parent = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
            return Response.Fail("The parent directory does not exist: " + parent);
        if (File.Exists(path) && !request.Overwrite)
            return Response.Fail("The file already exists. Set overwrite=true to replace it.");

        WriteAtomically(path, request.Content ?? "");
        return new Response
        {
            Ok = true,
            Path = path,
            SizeBytes = new FileInfo(path).Length,
            Content = "File written successfully."
        };
    }

    private static Response Replace(Request request)
    {
        string path = RequiredFullPath(request.Path, "file");
        if (!File.Exists(path)) return Response.Fail("File not found: " + path);
        if (new FileInfo(path).Length > 16 * 1024 * 1024)
            return Response.Fail("Text replacement is limited to files of 16 MiB or less. Use a targeted update for larger files.");
        string find = request.FindText ?? request.SearchText ?? "";
        if (find.Length == 0) return Response.Fail("Provide findText containing the exact text to replace.");
        string replacement = request.ReplaceText ?? "";
        string original = File.ReadAllText(path, Encoding.UTF8);
        int first = original.IndexOf(find, StringComparison.Ordinal);
        if (first < 0) return Response.Fail("The requested text was not found. No file changes were made.");

        string updated;
        int replacements;
        if (request.ReplaceAll)
        {
            replacements = CountOccurrences(original, find);
            updated = original.Replace(find, replacement, StringComparison.Ordinal);
        }
        else
        {
            replacements = 1;
            updated = original[..first] + replacement + original[(first + find.Length)..];
        }

        WriteAtomically(path, updated);
        return new Response { Ok = true, Path = path, Content = "Replaced " + replacements + " occurrence(s).", SizeBytes = new FileInfo(path).Length };
    }

    private static string CreateSiblingPath(string destination, string purpose)
    {
        string parent = Path.GetDirectoryName(destination)
            ?? throw new ArgumentException("Destination must have a parent directory.", nameof(destination));
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(destination));
        return Path.Combine(parent, "." + name + ".empty1-" + purpose + "-" + Guid.NewGuid().ToString("N"));
    }

    private static Response CopyOrMove(Request request, bool move)
    {
        string source = RequiredFullPath(request.Path, "source");
        string destination = RequiredFullPath(request.DestinationPath, "destination");
        if (!File.Exists(source) && !Directory.Exists(source))
            return Response.Fail("Source does not exist: " + source);

        string? parent = Path.GetDirectoryName(destination);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
            return Response.Fail("Destination parent directory does not exist: " + parent);

        string? volumeRoot = Path.GetPathRoot(destination);
        if (!string.IsNullOrWhiteSpace(volumeRoot) &&
            string.Equals(
                Path.TrimEndingDirectorySeparator(destination),
                Path.TrimEndingDirectorySeparator(volumeRoot),
                StringComparison.OrdinalIgnoreCase))
            return Response.Fail("A drive or filesystem root cannot be used as a file-operation destination.");

        if ((File.Exists(destination) || Directory.Exists(destination)) && !request.Overwrite)
            return Response.Fail("Destination already exists. Set overwrite=true to replace it.");

        if (File.Exists(source))
        {
            if (Directory.Exists(destination))
                return Response.Fail("Destination is a directory.");

            if (!move && (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
                return Response.Fail("Copying file symbolic links or junction targets is not supported; copy the resolved target file instead.");

            if (move && !SameVolume(source, destination))
                return MoveFileAcrossVolumes(source, destination);

            string stagedFile = CreateSiblingPath(destination, "stage");
            try
            {
                if (move)
                {
                    File.Move(source, destination, request.Overwrite);
                }
                else
                {
                    File.Copy(source, stagedFile, false);
                    File.Move(stagedFile, destination, request.Overwrite);
                }
                return new Response
                {
                    Ok = true,
                    Path = destination,
                    Content = move ? "Moved successfully." : "Copied successfully.",
                    SizeBytes = new FileInfo(destination).Length
                };
            }
            finally
            {
                try { if (File.Exists(stagedFile)) File.Delete(stagedFile); } catch { }
            }
        }

        if (File.Exists(destination))
            return Response.Fail("Destination is a file.");

        if (WorkspacePolicy.IsWithin(destination, source) || WorkspacePolicy.IsWithin(source, destination))
            return Response.Fail("A directory cannot be copied or moved into itself, one of its subdirectories, or an ancestor directory.");

        if (!move && ContainsReparsePoint(source))
            return Response.Fail("Directory copy is refused when the source contains symbolic links or junctions. No partial copy was created.");

        if (move && !SameVolume(source, destination))
            return MoveDirectoryAcrossVolumes(source, destination);

        string? stagedDirectory = null;
        string? backupDirectory = null;
        bool backupCreated = false;
        try
        {
            // Prepare a complete directory copy beside the target before moving
            // the current destination. A failed copy therefore cannot destroy it.
            if (!move)
            {
                stagedDirectory = CreateSiblingPath(destination, "stage");
                CopyDirectory(source, stagedDirectory);
            }

            if (Directory.Exists(destination))
            {
                backupDirectory = CreateSiblingPath(destination, "backup");
                Directory.Move(destination, backupDirectory);
                backupCreated = true;
            }

            if (move)
                Directory.Move(source, destination);
            else
                Directory.Move(stagedDirectory!, destination);

            string cleanupWarning = "";
            if (backupCreated && backupDirectory is not null && Directory.Exists(backupDirectory))
            {
                try { Directory.Delete(backupDirectory, true); }
                catch (Exception ex)
                {
                    cleanupWarning = " The new destination is ready, but the previous directory backup remains at " +
                        backupDirectory + ": " + ex.Message;
                }
            }

            return new Response
            {
                Ok = true,
                Path = destination,
                Content = (move ? "Moved successfully." : "Copied successfully.") + cleanupWarning
            };
        }
        catch
        {
            if (stagedDirectory is not null && Directory.Exists(stagedDirectory))
            {
                try { Directory.Delete(stagedDirectory, true); } catch { }
            }

            if (backupCreated && backupDirectory is not null &&
                Directory.Exists(backupDirectory) &&
                !Directory.Exists(destination) && !File.Exists(destination))
            {
                try { Directory.Move(backupDirectory, destination); } catch { }
            }

            throw;
        }
    }

    private static bool SameVolume(string source, string destination)
    {
        string? sourceRoot = Path.GetPathRoot(source);
        string? destinationRoot = Path.GetPathRoot(destination);
        return !string.IsNullOrWhiteSpace(sourceRoot) &&
            !string.IsNullOrWhiteSpace(destinationRoot) &&
            string.Equals(sourceRoot, destinationRoot, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool ContainsReparsePoint(string root)
    {
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            return true;

        if ((File.GetAttributes(root) & FileAttributes.Directory) == 0)
            return false;

        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            string directory = pending.Pop();
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                FileAttributes attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    return true;
                if ((attributes & FileAttributes.Directory) != 0)
                    pending.Push(entry);
            }
        }
        return false;
    }

    internal static Response MoveFileAcrossVolumes(string source, string destination)
    {
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            return Response.Fail("Cross-volume moves of file links are not supported. The source link was left untouched.");

        string stagedFile = CreateSiblingPath(destination, "move-stage");
        string? backupFile = null;
        bool backupCreated = false;

        try
        {
            File.Copy(source, stagedFile, false);
            if (File.Exists(destination))
            {
                backupFile = CreateSiblingPath(destination, "move-backup");
                File.Move(destination, backupFile, false);
                backupCreated = true;
            }

            File.Move(stagedFile, destination, false);

            try
            {
                File.Delete(source);
            }
            catch (Exception sourceDeleteError)
            {
                try
                {
                    File.Delete(destination);
                    if (backupCreated && backupFile is not null && File.Exists(backupFile))
                    {
                        File.Move(backupFile, destination, false);
                        backupCreated = false;
                    }
                    return Response.Fail(
                        "The file was copied to the destination, but Windows would not remove the source. " +
                        "The destination was rolled back; the source remains. " + sourceDeleteError.Message);
                }
                catch (Exception rollbackError)
                {
                    return Response.Fail(
                        "The destination copy exists, but source removal and rollback were incomplete. " +
                        "The source and destination were preserved; prior destination backup: " +
                        (backupFile ?? "(none)") + ". Source-removal error: " +
                        sourceDeleteError.Message + ". Rollback error: " + rollbackError.Message);
                }
            }

            string warning = "";
            if (backupCreated && backupFile is not null && File.Exists(backupFile))
            {
                try { File.Delete(backupFile); }
                catch (Exception ex)
                {
                    warning = " Previous destination backup remains at " + backupFile + ": " + ex.Message;
                }
            }

            return new Response
            {
                Ok = true,
                Path = destination,
                SizeBytes = new FileInfo(destination).Length,
                Content = "Moved successfully using a cross-volume copy." + warning
            };
        }
        catch (Exception ex)
        {
            if (backupCreated && backupFile is not null &&
                File.Exists(backupFile) && !File.Exists(destination))
            {
                try { File.Move(backupFile, destination, false); }
                catch (Exception restoreError)
                {
                    return Response.Fail("Cross-volume move failed and the previous destination could not be restored. " +
                        "Its backup remains at " + backupFile + ". Move error: " + ex.Message +
                        ". Restore error: " + restoreError.Message);
                }
            }
            return Response.Fail("Cross-volume file move failed: " + ex.Message);
        }
        finally
        {
            try { if (File.Exists(stagedFile)) File.Delete(stagedFile); } catch { }
        }
    }

    internal static Response MoveDirectoryAcrossVolumes(string source, string destination)
    {
        if (ContainsReparsePoint(source))
            return Response.Fail(
                "Cross-volume directory moves are refused when the source contains symbolic links or junctions. " +
                "The source was left untouched.");

        string stagedDirectory = CreateSiblingPath(destination, "move-stage");
        string? backupDirectory = null;
        bool backupCreated = false;

        try
        {
            CopyDirectory(source, stagedDirectory);
            if (Directory.Exists(destination))
            {
                backupDirectory = CreateSiblingPath(destination, "move-backup");
                Directory.Move(destination, backupDirectory);
                backupCreated = true;
            }

            Directory.Move(stagedDirectory, destination);

            try
            {
                Directory.Delete(source, true);
            }
            catch (Exception sourceDeleteError)
            {
                return Response.Fail(
                    "The directory was copied completely to the destination, but Windows could not completely remove the source; " +
                    "the source may be partially present. The previous destination backup remains at " +
                    (backupDirectory ?? "(none)") + ". Source-removal error: " + sourceDeleteError.Message);
            }

            string warning = "";
            if (backupCreated && backupDirectory is not null && Directory.Exists(backupDirectory))
            {
                try { Directory.Delete(backupDirectory, true); }
                catch (Exception ex)
                {
                    warning = " Previous destination backup remains at " + backupDirectory + ": " + ex.Message;
                }
            }

            return new Response
            {
                Ok = true,
                Path = destination,
                Content = "Moved successfully using a cross-volume staged copy." + warning
            };
        }
        catch (Exception ex)
        {
            if (stagedDirectory.Length > 0 && Directory.Exists(stagedDirectory))
            {
                try { Directory.Delete(stagedDirectory, true); } catch { }
            }

            if (backupCreated && backupDirectory is not null &&
                Directory.Exists(backupDirectory) && !Directory.Exists(destination) && !File.Exists(destination))
            {
                try { Directory.Move(backupDirectory, destination); }
                catch (Exception restoreError)
                {
                    return Response.Fail(
                        "Cross-volume directory move failed and the previous destination could not be restored. " +
                        "Its backup remains at " + backupDirectory + ". Move error: " + ex.Message +
                        ". Restore error: " + restoreError.Message);
                }
            }

            return Response.Fail("Cross-volume directory move failed: " + ex.Message);
        }
    }

    private static Response Delete(Request request)
    {
        string path = RequiredFullPath(request.Path, "path");
        string? volumeRoot = Path.GetPathRoot(path);
        if (!string.IsNullOrWhiteSpace(volumeRoot) &&
            string.Equals(
                Path.TrimEndingDirectorySeparator(path),
                Path.TrimEndingDirectorySeparator(volumeRoot),
                StringComparison.OrdinalIgnoreCase))
            return Response.Fail("A drive or filesystem root cannot be deleted.");

        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return Response.Fail("Path does not exist: " + path); }
        catch (DirectoryNotFoundException) { return Response.Fail("Path does not exist: " + path); }

        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            if ((attributes & FileAttributes.Directory) != 0)
                Directory.Delete(path, false);
            else
                File.Delete(path);
            return new Response { Ok = true, Path = path, Content = "Filesystem link removed; its target was left untouched." };
        }

        if ((attributes & FileAttributes.Directory) == 0)
        {
            File.Delete(path);
            return new Response { Ok = true, Path = path, Content = "File deleted." };
        }

        if (request.Recursive) Directory.Delete(path, true);
        else Directory.Delete(path, false);
        return new Response { Ok = true, Path = path, Content = "Directory deleted." };
    }

    private static Response MakeDirectory(Request request)
    {
        string path = RequiredFullPath(request.Path, "directory");
        Directory.CreateDirectory(path);
        return new Response { Ok = true, Path = path, Content = "Directory is ready." };
    }

    private static Response Run(Request request)
    {
        string executable = request.FileName ?? request.Path ?? "";
        if (string.IsNullOrWhiteSpace(executable)) return Response.Fail("Provide fileName (the executable or command to run).");
        if (request.Background) return ProcessSupervisor.Start(request);
        return RunAndCapture(request);
    }

    internal const int OutputDrainGraceMs = 3000;

    internal static bool WaitForOutputDrain(
        Task standardOutputTask,
        Task standardErrorTask,
        Action closeStandardOutput,
        Action closeStandardError,
        int timeoutMs = OutputDrainGraceMs)
    {
        ArgumentNullException.ThrowIfNull(standardOutputTask);
        ArgumentNullException.ThrowIfNull(standardErrorTask);
        ArgumentNullException.ThrowIfNull(closeStandardOutput);
        ArgumentNullException.ThrowIfNull(closeStandardError);

        Task combined = Task.WhenAll(standardOutputTask, standardErrorTask);
        Task completed = Task.WhenAny(combined, Task.Delay(Math.Clamp(timeoutMs, 1, 30_000)))
            .GetAwaiter().GetResult();
        if (ReferenceEquals(completed, combined))
        {
            combined.GetAwaiter().GetResult();
            return false;
        }

        // A descendant can inherit the redirected handles and keep the pipes
        // open after the requested child exits. Close both read ends and stop
        // waiting; a native-host request must not hang beyond its process limit.
        try { closeStandardOutput(); } catch { }
        try { closeStandardError(); } catch { }
        TaskDiagnostics.ObserveFailure(standardOutputTask);
        TaskDiagnostics.ObserveFailure(standardErrorTask);
        _ = Task.WhenAny(combined, Task.Delay(1000)).GetAwaiter().GetResult();
        return true;
    }

    internal static Response RunAndCapture(Request request)
    {
        string executable = request.FileName ?? request.Path ?? "";
        int timeout = Math.Clamp(request.TimeoutMs ?? 60_000, 1000, 600_000);
        string workingDirectory = string.IsNullOrWhiteSpace(request.WorkingDirectory)
            ? Environment.CurrentDirectory
            : RequiredFullPath(request.WorkingDirectory, "working directory");
        if (!Directory.Exists(workingDirectory)) return Response.Fail("Working directory does not exist: " + workingDirectory);

        var start = CreateStartInfo(executable, request.Arguments, workingDirectory);
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) return Response.Fail("Windows did not start the requested process.");
            process.StandardInput.Close();
            Task<(string Text, bool Truncated)> stdoutTask = ReadLimitedAsync(process.StandardOutput);
            Task<(string Text, bool Truncated)> stderrTask = ReadLimitedAsync(process.StandardError);
            Task exitTask = process.WaitForExitAsync();
            bool timedOut = Task.WhenAny(exitTask, Task.Delay(timeout)).GetAwaiter().GetResult() != exitTask;
            if (timedOut)
            {
                string? killError = null;
                try
                {
                    if (!process.HasExited)
                        process.Kill(true);
                }
                catch (Exception ex) { killError = ex.Message; }

                // Never block the one-shot native host indefinitely if Windows
                // refuses to terminate the child process tree.
                if (!process.WaitForExit(5000))
                {
                    TaskDiagnostics.ObserveFailure(stdoutTask);
                    TaskDiagnostics.ObserveFailure(stderrTask);
                    try { process.StandardOutput.Close(); } catch { }
                    try { process.StandardError.Close(); } catch { }
                    return new Response
                    {
                        Ok = false,
                        ProcessId = process.Id,
                        ProcessState = "terminationUnconfirmed",
                        Error = "The process exceeded its " + timeout.ToString("N0") +
                            " ms timeout, but Windows did not confirm termination within 5 seconds. " +
                            "The process may still be running. " +
                            (string.IsNullOrWhiteSpace(killError) ? "" : "Termination error: " + killError)
                    };
                }
            }
            else
            {
                process.WaitForExit();
            }

            bool outputCaptureTruncated = WaitForOutputDrain(
                stdoutTask,
                stderrTask,
                () => process.StandardOutput.Close(),
                () => process.StandardError.Close());
            (string Text, bool Truncated) stdoutResult = stdoutTask.IsCompletedSuccessfully
                ? stdoutTask.GetAwaiter().GetResult()
                : ("", true);
            (string Text, bool Truncated) stderrResult = stderrTask.IsCompletedSuccessfully
                ? stderrTask.GetAwaiter().GetResult()
                : ("", true);
            string completionMessage = timedOut
                ? "Process exceeded the " + timeout.ToString("N0") + " ms timeout and was stopped."
                : "Process finished.";
            if (outputCaptureTruncated)
                completionMessage += " Output capture was closed after " + OutputDrainGraceMs.ToString("N0") +
                    " ms because the output pipes remained open after the requested process exited. A descendant process may still be running.";

            return new Response
            {
                Ok = true,
                ProcessId = process.Id,
                ExitCode = process.ExitCode,
                ProcessState = timedOut ? "timedOut" : "completed",
                Stdout = stdoutResult.Text,
                Stderr = stderrResult.Text,
                Truncated = outputCaptureTruncated || stdoutResult.Truncated || stderrResult.Truncated,
                Content = completionMessage
            };
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return Response.Fail("Windows could not start '" + executable + "': " + ex.Message);
        }
    }

    internal static ProcessStartInfo CreateStartInfo(string executable, string[]? arguments, string workingDirectory)
    {
        var start = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (arguments is not null)
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }

    internal static string RequiredFullPath(string? value, string description)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("Provide an absolute " + description + " path.");
        if (!Path.IsPathFullyQualified(value)) throw new ArgumentException("Use an absolute " + description + " path: " + value);
        return Path.GetFullPath(value);
    }

    private static void WriteAtomically(string path, string content)
    {
        string temp = path + ".empty1-" + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, content, new UTF8Encoding(false));
            File.Move(temp, path, true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("EMPTY1 does not follow symbolic links or junctions when copying a directory root.");
        Directory.CreateDirectory(destination);
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
            ReturnSpecialDirectories = false
        };
        foreach (string file in Directory.EnumerateFiles(source, "*", options))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true);
        foreach (string directory in Directory.EnumerateDirectories(source, "*", options))
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }

    private static int CountOccurrences(string source, string value)
    {
        int count = 0, index = 0;
        while ((index = source.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }
        return count;
    }

    private static async Task<(string Text, bool Truncated)> ReadLimitedAsync(StreamReader reader)
    {
        var result = new StringBuilder();
        char[] buffer = new char[8192];
        bool truncated = false;
        while (true)
        {
            int count = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
            if (count == 0) break;
            int remaining = Math.Max(0, MaxTextChars - result.Length);
            int take = Math.Min(count, remaining);
            if (take > 0) result.Append(buffer, 0, take);
            if (take < count) truncated = true;
        }

        if (truncated) result.Append("\n[EMPTY1 output truncated]");
        return (result.ToString(), truncated);
    }
}

internal static class TaskDiagnostics
{
    public static void ObserveFailure(Task task)
    {
        _ = task.ContinueWith(
            completed => { _ = completed.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}

internal static class WorkspacePolicy
{
    private const string SettingsKey = @"Software\EMPTY1\LocalAccess";

    public static (bool Restricted, string Folder) Load()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(SettingsKey, false);
            if (key is null) return (false, "");

            object? storedRestriction = key.GetValue("RestrictToWorkspace", 0);
            bool enabled = storedRestriction switch
            {
                int flag => flag != 0,
                null => false,
                _ => true
            };
            string folder = key.GetValue("WorkspacePath") as string ?? "";
            return (enabled, folder);
        }
        catch
        {
            // A missing key is the normal unrestricted default. An unreadable
            // existing setting must not silently disable a saved restriction.
            return (true, "");
        }
    }

    public static void Save(bool restricted, string folder)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(SettingsKey, true)
            ?? throw new InvalidOperationException("Could not save the workspace safety settings.");
        key.SetValue("RestrictToWorkspace", restricted ? 1 : 0, Microsoft.Win32.RegistryValueKind.DWord);
        key.SetValue("WorkspacePath", folder ?? "", Microsoft.Win32.RegistryValueKind.String);
    }

    private static string ResolveLinks(string path)
    {
        // Do not normalize ".." before examining each component. A path such as
        // root\junction-to-outside\..\file can otherwise be lexically collapsed
        // back under root before the junction is resolved.
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("Path must be fully qualified.", nameof(path));

        string volumeRoot = Path.GetPathRoot(path)
            ?? throw new ArgumentException("Path has no filesystem root.", nameof(path));
        string current = volumeRoot;
        string remainder = path[volumeRoot.Length..];
        foreach (string segment in remainder.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment == "..")
            {
                current = Directory.GetParent(current)?.FullName ?? current;
                continue;
            }

            current = Path.Combine(current, segment);
            FileSystemInfo? info = Directory.Exists(current)
                ? new DirectoryInfo(current)
                : File.Exists(current) ? new FileInfo(current) : null;
            if (info is null) continue;
            FileSystemInfo? target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target is not null)
                current = Path.GetFullPath(target.FullName);
        }
        return Path.GetFullPath(current);
    }

    public static bool IsWithin(string candidate, string root)
    {
        try
        {
            string fullCandidate = ResolveLinks(candidate);
            string fullRoot = Path.TrimEndingDirectorySeparator(ResolveLinks(root));
            string relative = Path.GetRelativePath(fullRoot, fullCandidate);
            return relative == "." ||
                (!Path.IsPathRooted(relative) &&
                 relative != ".." &&
                 !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                 !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal));
        }
        catch { return false; }
    }

    internal static List<string> TouchedPaths(Request request)
    {
        var result = new List<string>();
        void Add(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path))
                result.Add(path);
        }

        string action = (request.Action ?? "").ToLowerInvariant();
        if (action is "read" or "list" or "search" or "write" or "create" or "update" or "replace" or "edit" or "patch" or "delete" or "mkdir")
            Add(request.Path);
        if (action is "copy" or "move")
        {
            Add(request.Path);
            Add(request.DestinationPath);
        }
        if (action is "run" or "start" or "build" or "test" or "debug")
        {
            Add(request.WorkingDirectory);
            string executable = request.FileName ?? request.Path ?? "";
            if (Path.IsPathFullyQualified(executable))
                Add(executable);
            else if (!string.IsNullOrWhiteSpace(executable) && !Path.IsPathRooted(executable) &&
                     (executable.Contains(Path.DirectorySeparatorChar) || executable.Contains(Path.AltDirectorySeparatorChar)))
            {
                string? requestedWorkingDirectory = request.WorkingDirectory;
                string workingDirectory = !string.IsNullOrWhiteSpace(requestedWorkingDirectory) &&
                    Path.IsPathFullyQualified(requestedWorkingDirectory)
                    ? requestedWorkingDirectory
                    : Environment.CurrentDirectory;
                Add(Path.Combine(workingDirectory, executable));
            }
        }
        if (action is "status" or "output" or "stop")
            Add(ProcessSupervisor.GetWorkingDirectory(request.JobId));
        return result;
    }

    public static bool Authorize(Request request, out string error)
    {
        error = "";
        if (string.Equals(request.Action, "ping", StringComparison.OrdinalIgnoreCase))
            return true;

        var settings = Load();
        var paths = TouchedPaths(request);
        bool inside = settings.Restricted &&
            !string.IsNullOrWhiteSpace(settings.Folder) &&
            paths.Count > 0 &&
            paths.All(path => IsWithin(path, settings.Folder));

        if (settings.Restricted && !inside)
        {
            string target = paths.Count == 0 ? "this operation" : string.Join(Environment.NewLine, paths);
            string message = "EMPTY1 is configured to restrict work to:\n\n" +
                (settings.Folder.Length == 0 ? "(No project folder selected)" : settings.Folder) +
                "\n\nThe requested operation touches a location outside that folder:\n\n" + target +
                "\n\nAllow this operation once?";
            if (MessageBox.Show(message, "EMPTY1 workspace permission", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            {
                error = "Permission was not granted for this operation outside the selected project folder.";
                return false;
            }
        }

        if (request.RunAsAdmin && !inside)
        {
            string details = request.FileName ?? request.Path ?? request.Action ?? "administrative operation";
            if (MessageBox.Show("Allow this administrative operation once?\n\n" + details,
                "EMPTY1 administrative permission", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            {
                error = "Administrative permission was not granted.";
                return false;
            }
        }
        return true;
    }
}

internal static class ElevatedRunner
{
    public static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public static Response Execute(Request request)
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EMPTY1", "Elevated");
        Directory.CreateDirectory(root);
        string id = Guid.NewGuid().ToString("N");
        string requestPath = Path.Combine(root, id + ".request.json");
        string responsePath = ResponsePathFor(requestPath);
        File.WriteAllText(requestPath, JsonSerializer.Serialize(request), new UTF8Encoding(false));
        try
        {
            string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate EMPTY1.Reader.exe.");
            var start = new ProcessStartInfo
            {
                FileName = executable,
                Arguments = "--elevated-execute \"" + requestPath.Replace("\"", "\\\"") + "\"",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var process = Process.Start(start);
            if (process is null) return Response.Fail("Windows did not start the elevated EMPTY1 worker.");
            int timeout = StartupWaitTimeoutMs(request);
            if (!process.WaitForExit(timeout + 15_000))
            {
                try { process.Kill(true); } catch { }
                return Response.Fail("The elevated operation exceeded its timeout.");
            }
            if (!File.Exists(responsePath))
                return Response.Fail("The elevated worker exited without returning a result (exit code " + process.ExitCode + ").");
            return JsonSerializer.Deserialize<Response>(File.ReadAllText(responsePath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? Response.Fail("The elevated worker returned an invalid response.");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return Response.Fail("The Windows elevation request was cancelled.");
        }
        catch (Exception ex)
        {
            return Response.Fail("Could not start the elevated operation: " + ex.Message);
        }
        finally
        {
            try { if (File.Exists(requestPath)) File.Delete(requestPath); } catch { }
            try { if (File.Exists(responsePath)) File.Delete(responsePath); } catch { }
        }
    }

    internal static int StartupWaitTimeoutMs(Request request)
    {
        string action = (request.Action ?? "").Trim().ToLowerInvariant();
        if (request.Background || action == "start" ||
            action is not ("run" or "build" or "test" or "debug"))
            return 60_000;

        // The foreground child timeout is enforced by RunAndCapture. The UAC
        // wrapper needs only a small exit grace beyond that value.
        return Math.Clamp(request.TimeoutMs ?? 60_000, 1000, 600_000);
    }

    internal static string ResponsePathFor(string requestPath) =>
        Path.ChangeExtension(requestPath, ".response.json");

    public static int Run(string requestPath)
    {
        try
        {
            var request = JsonSerializer.Deserialize<Request>(File.ReadAllText(requestPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (request is null) return 2;
            request.RunAsAdmin = false;
            var response = DevelopmentTools.ExecuteCore(request);
            string responsePath = ResponsePathFor(requestPath);
            File.WriteAllText(responsePath, JsonSerializer.Serialize(response), new UTF8Encoding(false));
            return response.Ok ? 0 : 1;
        }
        catch { return 3; }
    }
}

internal static class ProcessSupervisor
{
    private static string JobsRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EMPTY1", "Jobs");
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static Response Start(Request request)
    {
        if (string.IsNullOrWhiteSpace(request.WorkingDirectory))
            request.WorkingDirectory = Environment.CurrentDirectory;

        Directory.CreateDirectory(JobsRoot);
        PruneOldJobs(JobsRoot, DateTimeOffset.UtcNow);

        string id = Guid.NewGuid().ToString("N");
        string directory = Path.Combine(JobsRoot, id);
        Directory.CreateDirectory(directory);
        string requestPath = Path.Combine(directory, "request.json");

        try
        {
            File.WriteAllText(requestPath, JsonSerializer.Serialize(request), new UTF8Encoding(false));
            string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate EMPTY1.Reader.exe.");
            DetachedProcessLauncher.Start(executable, new[] { "--process-supervisor", requestPath }, request, requestPath);
            return new Response
            {
                Ok = true,
                JobId = id,
                ProcessId = null,
                ProcessState = "starting",
                Content = string.IsNullOrWhiteSpace(request.ScheduledTaskName)
                    ? "Background supervisor started detached from the browser native-host job. Use status, output, and stop with this jobId."
                    : "Background supervisor started through Windows Task Scheduler. Use status, output, and stop with this jobId."
            };
        }
        catch (Exception ex)
        {
            return Response.Fail("Could not start the background process: " + ex.Message);
        }
    }

    internal static void PruneOldJobs(string jobsRoot, DateTimeOffset now)
    {
        if (!Directory.Exists(jobsRoot)) return;
        DateTimeOffset cutoff = now.AddDays(-14);

        foreach (string directory in Directory.EnumerateDirectories(jobsRoot))
        {
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    continue;

                string id = Path.GetFileName(directory);
                if (!Guid.TryParseExact(id, "N", out _)) continue;

                string statePath = Path.Combine(directory, "state.json");
                if (!File.Exists(statePath))
                {
                    // A failed/abandoned start can leave a one-shot scheduled
                    // task even if its worker never wrote the first state file.
                    if (Directory.GetLastWriteTimeUtc(directory) < cutoff.UtcDateTime)
                    {
                        if (CleanupScheduledTaskRegistration(directory))
                            Directory.Delete(directory, true);
                    }
                    continue;
                }

                var state = JsonSerializer.Deserialize<JobState>(ReadSharedText(statePath), JsonOptions);
                if (state?.Status is not ("completed" or "failed" or "timedOut" or "stopped") ||
                    state.FinishedUtc is not DateTimeOffset finished ||
                    finished >= cutoff)
                    continue;

                if (!CleanupScheduledTaskIfTerminal(directory, state))
                    continue;
                Directory.Delete(directory, true);
            }
            catch
            {
                // Cleanup is best-effort and must never prevent a new job from starting.
            }
        }
    }

    public static int Run(string requestPath)
    {
        string directory = Path.GetDirectoryName(requestPath) ?? "";
        string statePath = Path.Combine(directory, "state.json");
        DateTimeOffset startedUtc = DateTimeOffset.UtcNow;
        DateTimeOffset supervisorStartedUtc = new(Process.GetCurrentProcess().StartTime.ToUniversalTime());
        int? childProcessId = null;
        try
        {
            var request = JsonSerializer.Deserialize<Request>(File.ReadAllText(requestPath), JsonOptions)
                ?? throw new InvalidDataException("Invalid background process request.");
            WriteState(statePath, new JobState
            {
                JobId = Path.GetFileName(directory),
                Status = "starting",
                SupervisorProcessId = Environment.ProcessId,
                SupervisorStartedUtc = supervisorStartedUtc,
                StartedUtc = startedUtc
            });

            // The scheduled worker never deletes its own task registration.
            // The native host cleans it after observing a terminal state.
            string executable = request.FileName ?? request.Path ?? throw new InvalidDataException("Missing executable.");
            string workingDirectory = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? Environment.CurrentDirectory
                : Path.GetFullPath(request.WorkingDirectory);
            var start = DevelopmentTools.CreateStartInfo(executable, request.Arguments, workingDirectory);
            using var process = new Process { StartInfo = start };
            if (!process.Start()) throw new InvalidOperationException("Windows did not start the process.");
            process.StandardInput.Close();

            DateTimeOffset processStartedUtc = process.StartTime.ToUniversalTime();
            childProcessId = process.Id;
            WriteState(statePath, new JobState
            {
                JobId = Path.GetFileName(directory),
                Status = "running",
                ProcessId = childProcessId,
                SupervisorProcessId = Environment.ProcessId,
                SupervisorStartedUtc = supervisorStartedUtc,
                StartedUtc = processStartedUtc
            });

            if (File.Exists(Path.Combine(directory, "stop.requested")))
            {
                try { process.Kill(true); } catch { }
            }

            using var stdout = new FileStream(Path.Combine(directory, "stdout.log"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            using var stderr = new FileStream(Path.Combine(directory, "stderr.log"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            Task<bool> outTask = CopyBoundedAsync(process.StandardOutput.BaseStream, stdout, MaxLogBytes);
            Task<bool> errTask = CopyBoundedAsync(process.StandardError.BaseStream, stderr, MaxLogBytes);
            int timeout = Math.Clamp(request.TimeoutMs ?? 0, 0, 600_000);
            DateTimeOffset? deadline = timeout > 0
                ? DateTimeOffset.UtcNow.AddMilliseconds(timeout)
                : null;
            bool timedOut = false;
            bool stopRequested = false;

            // Do not block in one long WaitForExit call. A stop request arrives
            // through a marker file from the native host, so poll that marker
            // while the child is running, alongside its timeout.
            while (!process.WaitForExit(100))
            {
                if (File.Exists(Path.Combine(directory, "stop.requested")))
                {
                    stopRequested = true;
                    try { process.Kill(true); } catch { }
                    break;
                }

                if (deadline is DateTimeOffset expires && DateTimeOffset.UtcNow >= expires)
                {
                    timedOut = true;
                    try { process.Kill(true); } catch { }
                    break;
                }
            }
            bool terminationRequested = stopRequested || timedOut ||
                File.Exists(Path.Combine(directory, "stop.requested"));
            bool childExited = process.HasExited;
            if (terminationRequested && !childExited)
                childExited = process.WaitForExit(5000);

            if (!childExited)
            {
                // Surface failed termination as a terminal state. Do not leave
                // the detached supervisor blocked forever on WaitForExit.
                TaskDiagnostics.ObserveFailure(outTask);
                TaskDiagnostics.ObserveFailure(errTask);
                try { process.StandardOutput.Close(); } catch { }
                try { process.StandardError.Close(); } catch { }
                throw new TimeoutException(
                    "Windows did not confirm child-process termination within 5 seconds after a stop or timeout request. " +
                    "The process may still be running with PID " + process.Id + ".");
            }

            process.WaitForExit();
            bool outputCaptureTruncated = DevelopmentTools.WaitForOutputDrain(
                outTask,
                errTask,
                () => process.StandardOutput.Close(),
                () => process.StandardError.Close());
            bool stdoutTruncated = outputCaptureTruncated ||
                (outTask.IsCompletedSuccessfully && outTask.GetAwaiter().GetResult());
            bool stderrTruncated = outputCaptureTruncated ||
                (errTask.IsCompletedSuccessfully && errTask.GetAwaiter().GetResult());
            if (stdoutTruncated) File.WriteAllText(Path.Combine(directory, "stdout.truncated"), "1");
            if (stderrTruncated) File.WriteAllText(Path.Combine(directory, "stderr.truncated"), "1");

            bool stopped = stopRequested || File.Exists(Path.Combine(directory, "stop.requested"));
            WriteState(statePath, new JobState
            {
                JobId = Path.GetFileName(directory),
                Status = stopped ? "stopped" : timedOut ? "timedOut" : "completed",
                Error = outputCaptureTruncated
                    ? "Output capture was closed after " + DevelopmentTools.OutputDrainGraceMs.ToString("N0") +
                        " ms because the output pipes remained open after the requested process exited. A descendant process may still be running."
                    : null,
                ProcessId = process.Id,
                SupervisorProcessId = Environment.ProcessId,
                SupervisorStartedUtc = supervisorStartedUtc,
                ExitCode = process.ExitCode,
                StartedUtc = processStartedUtc,
                FinishedUtc = DateTimeOffset.UtcNow
            });
            return 0;
        }
        catch (Exception ex)
        {
            try
            {
                WriteState(statePath, new JobState
                {
                    JobId = Path.GetFileName(directory),
                    Status = "failed",
                    Error = ex.Message,
                    ProcessId = childProcessId,
                    SupervisorProcessId = Environment.ProcessId,
                    SupervisorStartedUtc = supervisorStartedUtc,
                    FinishedUtc = DateTimeOffset.UtcNow
                });
            }
            catch { }
            return 1;
        }
    }

    private static bool CleanupScheduledTaskRegistration(string directory)
    {
        try
        {
            string requestPath = Path.Combine(directory, "request.json");
            if (!File.Exists(requestPath)) return true;
            var request = JsonSerializer.Deserialize<Request>(File.ReadAllText(requestPath), JsonOptions);
            if (string.IsNullOrWhiteSpace(request?.ScheduledTaskName)) return true;

            string statePath = Path.Combine(directory, "state.json");
            JobState? state = null;
            if (File.Exists(statePath))
            {
                state = JsonSerializer.Deserialize<JobState>(ReadSharedText(statePath), JsonOptions);
                if (state?.TaskCleanupAttemptedUtc is DateTimeOffset previousAttempt &&
                    DateTimeOffset.UtcNow - previousAttempt < TimeSpan.FromSeconds(3))
                    return false;

                if (state is not null)
                {
                    state.TaskCleanupAttemptedUtc = DateTimeOffset.UtcNow;
                    WriteState(statePath, state);
                }
            }

            bool removed = DetachedProcessLauncher.DeleteScheduledTask(request.ScheduledTaskName, out string diagnostic);
            if (state is not null)
            {
                state.Error = removed
                    ? null
                    : "Task Scheduler cleanup is pending: " + diagnostic;
                WriteState(statePath, state);
            }
            return removed;
        }
        catch { return false; }
    }

    private static bool CleanupScheduledTaskIfTerminal(string directory, JobState? state)
    {
        if (state?.Status is not ("completed" or "failed" or "timedOut" or "stopped"))
            return false;

        try
        {
            // The native host only removes the scheduler entry after the action
            // process has exited. This avoids a Task Scheduler COM call from a
            // task while that same task is still executing.
            if (state.SupervisorProcessId is int supervisorPid &&
                state.SupervisorStartedUtc is DateTimeOffset supervisorStarted)
            {
                try
                {
                    using var supervisor = Process.GetProcessById(supervisorPid);
                    // A reused PID must never make cleanup wait on an unrelated process.
                    if (IsSameProcessInstance(supervisor.StartTime.ToUniversalTime(), supervisorStarted) &&
                        !supervisor.HasExited && !supervisor.WaitForExit(5000))
                        return false;
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { return false; }
            }

            return CleanupScheduledTaskRegistration(directory);
        }
        catch { return false; }
    }

    internal static bool IsSameProcessInstance(DateTime actualStartTimeUtc, DateTimeOffset expectedStartTimeUtc) =>
        Math.Abs((actualStartTimeUtc.ToUniversalTime() - expectedStartTimeUtc.UtcDateTime).TotalSeconds) < 1;

    internal static string? GetWorkingDirectory(string? jobId)
    {
        try
        {
            string requestPath = Path.Combine(GetJobDirectory(jobId), "request.json");
            if (!File.Exists(requestPath)) return null;
            var request = JsonSerializer.Deserialize<Request>(File.ReadAllText(requestPath), JsonOptions);
            return string.IsNullOrWhiteSpace(request?.WorkingDirectory)
                ? Environment.CurrentDirectory
                : Path.GetFullPath(request.WorkingDirectory);
        }
        catch { return null; }
    }

    public static Response Status(Request request)
    {
        string directory = GetJobDirectory(request.JobId);
        string path = Path.Combine(directory, "state.json");
        if (!File.Exists(path))
            return new Response { Ok = true, JobId = request.JobId, ProcessState = "starting", Content = "The background process has not published its first status yet." };
        var state = JsonSerializer.Deserialize<JobState>(File.ReadAllText(path), JsonOptions);
        if (state is null) return Response.Fail("The process status file is invalid.");
        CleanupScheduledTaskIfTerminal(directory, state);
        return new Response
        {
            Ok = true, JobId = state.JobId, ProcessId = state.ProcessId, ProcessState = state.Status,
            ExitCode = state.ExitCode, Content = state.Error,
            StartedUtc = state.StartedUtc?.ToString("O"), FinishedUtc = state.FinishedUtc?.ToString("O")
        };
    }

    public static Response Output(Request request)
    {
        string directory = GetJobDirectory(request.JobId);
        string statePath = Path.Combine(directory, "state.json");
        if (File.Exists(statePath))
        {
            try
            {
                CleanupScheduledTaskIfTerminal(
                    directory,
                    JsonSerializer.Deserialize<JobState>(ReadSharedText(statePath), JsonOptions));
            }
            catch { }
        }
        string stdout = ReadLog(Path.Combine(directory, "stdout.log"));
        string stderr = ReadLog(Path.Combine(directory, "stderr.log"));
        bool truncated = stdout.Length >= MaxLogChars || stderr.Length >= MaxLogChars ||
            File.Exists(Path.Combine(directory, "stdout.truncated")) ||
            File.Exists(Path.Combine(directory, "stderr.truncated"));
        return new Response { Ok = true, JobId = request.JobId, Stdout = stdout, Stderr = stderr, Truncated = truncated };
    }

    public static Response Stop(Request request)
    {
        string directory = GetJobDirectory(request.JobId);
        string statePath = Path.Combine(directory, "state.json");
        if (File.Exists(statePath))
        {
            var current = JsonSerializer.Deserialize<JobState>(ReadSharedText(statePath), JsonOptions);
            if (current?.Status is "completed" or "failed" or "timedOut" or "stopped")
            {
                CleanupScheduledTaskIfTerminal(directory, current);
                return new Response
                {
                    Ok = true,
                    JobId = request.JobId,
                    ProcessState = current.Status,
                    ExitCode = current.ExitCode,
                    Content = "The background process is already finished."
                };
            }
        }

        File.WriteAllText(Path.Combine(directory, "stop.requested"), DateTimeOffset.UtcNow.ToString("O"));
        if (File.Exists(statePath))
        {
            var state = JsonSerializer.Deserialize<JobState>(ReadSharedText(statePath), JsonOptions);
            if (state?.ProcessId is int pid && state.StartedUtc is DateTimeOffset expectedStart)
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    if (!process.HasExited &&
                        IsSameProcessInstance(process.StartTime.ToUniversalTime(), expectedStart))
                        process.Kill(true);
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
        }
        return new Response { Ok = true, JobId = request.JobId, ProcessState = "stopRequested", Content = "A stop request was sent." };
    }

    private const int MaxLogChars = 30_000;
    private const int MaxLogBytes = 2 * 1024 * 1024;

    private static async Task<bool> CopyBoundedAsync(Stream input, Stream output, int maxBytes)
    {
        byte[] buffer = new byte[8192];
        int written = 0;
        bool truncated = false;
        while (true)
        {
            int count = await input.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
            if (count == 0) break;
            int take = Math.Min(count, Math.Max(0, maxBytes - written));
            if (take > 0)
            {
                await output.WriteAsync(buffer, 0, take).ConfigureAwait(false);
                written += take;
            }
            if (take < count) truncated = true;
        }
        await output.FlushAsync().ConfigureAwait(false);
        return truncated;
    }

    internal static FileStream OpenSharedRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    internal static string ReadSharedText(string path)
    {
        using var stream = OpenSharedRead(path);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string ReadLog(string path)
    {
        if (!File.Exists(path)) return "";
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        string value = reader.ReadToEnd();
        return value.Length > MaxLogChars ? value[^MaxLogChars..] : value;
    }

    private static string GetJobDirectory(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length != 32 || !id.All(Uri.IsHexDigit))
            throw new ArgumentException("Provide the 32-character jobId returned by start.");
        string path = Path.GetFullPath(Path.Combine(JobsRoot, id));
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException("Background job not found: " + id);
        return path;
    }

    private static void WriteState(string path, JobState state)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(state), new UTF8Encoding(false));
            File.Move(temp, path, true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    private sealed class JobState
    {
        public string? JobId { get; set; }
        public string? Status { get; set; }
        public int? ProcessId { get; set; }
        public int? SupervisorProcessId { get; set; }
        public int? ExitCode { get; set; }
        public string? Error { get; set; }
        public DateTimeOffset? SupervisorStartedUtc { get; set; }
        public DateTimeOffset? StartedUtc { get; set; }
        public DateTimeOffset? FinishedUtc { get; set; }
        public DateTimeOffset? TaskCleanupAttemptedUtc { get; set; }
    }
}

internal static class DevelopmentToolsSelfTest
{
    private static void WriteDiagnostic(string message)
    {
        try
        {
            string path = Path.Combine(Path.GetTempPath(), "EMPTY1-selftest-" + Environment.ProcessId + ".txt");
            File.AppendAllText(path, (File.Exists(path) ? Environment.NewLine : "") + message, new UTF8Encoding(false));
        }
        catch { }
    }

    public static int Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "EMPTY1-DevTools-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var pendingPipe = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool stdoutClosed = false;
            bool stderrClosed = false;
            var drainWatch = Stopwatch.StartNew();
            bool pipeDrainWasBounded = DevelopmentTools.WaitForOutputDrain(
                pendingPipe.Task,
                Task.CompletedTask,
                () => { stdoutClosed = true; pendingPipe.TrySetResult(false); },
                () => { stderrClosed = true; },
                30);
            if (!pipeDrainWasBounded || !stdoutClosed || !stderrClosed ||
                !pendingPipe.Task.IsCompleted || drainWatch.ElapsedMilliseconds > 1500)
                return 106;
            if (DevelopmentTools.WaitForOutputDrain(
                    Task.CompletedTask, Task.CompletedTask, () => { }, () => { }, 30))
                return 107;

            string sharedStatePath = Path.Combine(root, "shared-state-read-test.json");
            File.WriteAllText(sharedStatePath, "old-state");
            using (ProcessSupervisor.OpenSharedRead(sharedStatePath))
            {
                string replacementPath = sharedStatePath + ".replacement";
                File.WriteAllText(replacementPath, "new-state");
                File.Move(replacementPath, sharedStatePath, true);
            }
            if (ProcessSupervisor.ReadSharedText(sharedStatePath) != "new-state") return 111;

            string source = Path.Combine(root, "sample.txt");
            var write = DevelopmentTools.Execute(new Request { Action = "write", Path = source, Content = "alpha\nbeta\nalpha" });
            if (!write.Ok) return 21;
            var read = DevelopmentTools.Execute(new Request { Action = "read", Path = source });
            if (!read.Ok || read.Content != "alpha\nbeta\nalpha") return 22;
            var replace = DevelopmentTools.Execute(new Request { Action = "replace", Path = source, FindText = "alpha", ReplaceText = "gamma", ReplaceAll = true });
            if (!replace.Ok || !File.ReadAllText(source).Equals("gamma\nbeta\ngamma", StringComparison.Ordinal)) return 23;
            var list = DevelopmentTools.Execute(new Request { Action = "list", Path = root });
            if (!list.Ok || list.Items is null || !list.Items.Any(item => item.Contains("sample.txt", StringComparison.Ordinal))) return 24;
            var search = DevelopmentTools.Execute(new Request { Action = "search", Path = root, Query = "beta" });
            if (!search.Ok || search.Matches is null || search.Matches.Length != 1) return 25;
                var missingBackground = DevelopmentTools.Execute(new Request
                {
                    Action = "start",
                    FileName = Path.Combine(root, "missing-EMPTY1-child.exe"),
                    WorkingDirectory = root,
                    TimeoutMs = 5000
                });
                if (missingBackground.Ok ||
                    !(missingBackground.Error ?? "").Contains("Could not start the background process", StringComparison.OrdinalIgnoreCase))
                {
                    WriteDiagnostic("A missing background child executable was not reported as a startup failure: " + missingBackground.Error);
                    return 95;
                }

                var background = DevelopmentTools.Execute(new Request
                {
                    Action = "start",
                    FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                    Arguments = new[] { "/d", "/c", "echo EMPTY1_BACKGROUND_TEST_OK" },
                    WorkingDirectory = root,
                    TimeoutMs = 15_000
                });
                if (!background.Ok || string.IsNullOrWhiteSpace(background.JobId))
            {
                WriteDiagnostic("Background start self-test failed: " + background.Error);
                return 34;
            }
                Response? backgroundStatus = null;
                for (int attempt = 0; attempt < 50; attempt++)
                {
                    backgroundStatus = ProcessSupervisor.Status(new Request { Action = "status", JobId = background.JobId });
                    if (backgroundStatus.ProcessState is "completed" or "failed" or "timedOut" or "stopped") break;
                    Thread.Sleep(100);
                }
                if (backgroundStatus?.ProcessState != "completed") return 35;
                var backgroundOutput = ProcessSupervisor.Output(new Request { Action = "output", JobId = background.JobId });
                if (!(backgroundOutput.Stdout ?? "").Contains("EMPTY1_BACKGROUND_TEST_OK", StringComparison.Ordinal)) return 36;
    
                var stoppable = DevelopmentTools.Execute(new Request
                {
                    Action = "start",
                    FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                    Arguments = new[] { "/d", "/c", "ping -n 30 127.0.0.1 > nul" },
                    WorkingDirectory = root,
                    TimeoutMs = 60_000
                });
                if (!stoppable.Ok || string.IsNullOrWhiteSpace(stoppable.JobId))
            {
                WriteDiagnostic("Stoppable background job self-test failed: " + stoppable.Error);
                return 37;
            }
                Response? runningStatus = null;
                for (int attempt = 0; attempt < 50; attempt++)
                {
                    runningStatus = ProcessSupervisor.Status(new Request { Action = "status", JobId = stoppable.JobId });
                    if (runningStatus.ProcessState == "running") break;
                    Thread.Sleep(100);
                }
                if (runningStatus?.ProcessState != "running") return 38;
                if (!ProcessSupervisor.Stop(new Request { Action = "stop", JobId = stoppable.JobId }).Ok) return 39;
                Response? stoppedStatus = null;
                for (int attempt = 0; attempt < 150; attempt++)
                {
                    stoppedStatus = ProcessSupervisor.Status(new Request { Action = "status", JobId = stoppable.JobId });
                    if (stoppedStatus.ProcessState == "stopped") break;
                    Thread.Sleep(100);
                }
                if (stoppedStatus?.ProcessState != "stopped")
                {
                    WriteDiagnostic("Background stop did not settle. State=" + stoppedStatus?.ProcessState +
                        "; detail=" + stoppedStatus?.Content);
                    return 40;
                }

            string copy = Path.Combine(root, "copy.txt");
            if (!DevelopmentTools.Execute(new Request { Action = "copy", Path = source, DestinationPath = copy }).Ok || !File.Exists(copy)) return 26;

            string directorySource = Path.Combine(root, "copy-directory-source");
            string directoryDestination = Path.Combine(root, "copy-directory-destination");
            Directory.CreateDirectory(directorySource);
            Directory.CreateDirectory(directoryDestination);
            File.WriteAllText(Path.Combine(directorySource, "new.txt"), "new");
            File.WriteAllText(Path.Combine(directoryDestination, "old.txt"), "old");
            var overwriteDirectory = DevelopmentTools.Execute(new Request
            {
                Action = "copy", Path = directorySource, DestinationPath = directoryDestination, Overwrite = true
            });
            if (!overwriteDirectory.Ok ||
                !File.Exists(Path.Combine(directoryDestination, "new.txt")) ||
                File.Exists(Path.Combine(directoryDestination, "old.txt"))) return 85;

            string failedSource = Path.Combine(root, "locked-copy-source");
            string failedDestination = Path.Combine(root, "locked-copy-destination");
            Directory.CreateDirectory(failedSource);
            Directory.CreateDirectory(failedDestination);
            string lockedFile = Path.Combine(failedSource, "locked.txt");
            File.WriteAllText(lockedFile, "locked");
            File.WriteAllText(Path.Combine(failedDestination, "keep.txt"), "preserve");
            Response failedCopy;
            using (var sourceLock = new FileStream(lockedFile, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                failedCopy = DevelopmentTools.Execute(new Request
                {
                    Action = "copy", Path = failedSource, DestinationPath = failedDestination, Overwrite = true
                });
            }
            if (failedCopy.Ok || !File.Exists(Path.Combine(failedDestination, "keep.txt"))) return 86;
            string moved = Path.Combine(root, "moved.txt");
            if (!DevelopmentTools.Execute(new Request { Action = "move", Path = copy, DestinationPath = moved }).Ok || File.Exists(copy) || !File.Exists(moved)) return 27;
            string directory = Path.Combine(root, "created");
            if (!DevelopmentTools.Execute(new Request { Action = "mkdir", Path = directory }).Ok || !Directory.Exists(directory)) return 28;

            string moveFileSource = Path.Combine(root, "cross-volume-file-source.txt");
            string moveFileDestination = Path.Combine(root, "cross-volume-file-destination.txt");
            File.WriteAllText(moveFileSource, "new file content");
            File.WriteAllText(moveFileDestination, "old destination content");
            var movedFile = DevelopmentTools.MoveFileAcrossVolumes(moveFileSource, moveFileDestination);
            if (!movedFile.Ok || File.Exists(moveFileSource) ||
                File.ReadAllText(moveFileDestination) != "new file content") return 41;

            string moveDirectorySource = Path.Combine(root, "cross-volume-directory-source");
            string moveDirectoryDestination = Path.Combine(root, "cross-volume-directory-destination");
            Directory.CreateDirectory(Path.Combine(moveDirectorySource, "nested"));
            Directory.CreateDirectory(moveDirectoryDestination);
            File.WriteAllText(Path.Combine(moveDirectorySource, "nested", "item.txt"), "directory content");
            File.WriteAllText(Path.Combine(moveDirectoryDestination, "old.txt"), "old directory content");
            var movedDirectory = DevelopmentTools.MoveDirectoryAcrossVolumes(moveDirectorySource, moveDirectoryDestination);
            if (!movedDirectory.Ok || Directory.Exists(moveDirectorySource) ||
                !File.Exists(Path.Combine(moveDirectoryDestination, "nested", "item.txt")) ||
                File.Exists(Path.Combine(moveDirectoryDestination, "old.txt"))) return 42;

            string shell = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            var run = DevelopmentTools.Execute(new Request
            {
                Action = "run",
                FileName = shell,
                Arguments = new[] { "/d", "/c", "echo EMPTY1_RUN_TEST_OK" },
                WorkingDirectory = root,
                TimeoutMs = 15_000
            });
            if (!run.Ok || run.ExitCode != 0 || !(run.Stdout ?? "").Contains("EMPTY1_RUN_TEST_OK", StringComparison.Ordinal)) return 29;

            var timedRun = DevelopmentTools.Execute(new Request
            {
                Action = "run",
                FileName = shell,
                Arguments = new[] { "/d", "/c", "ping -n 20 127.0.0.1 > nul" },
                WorkingDirectory = root,
                TimeoutMs = 1000
            });
            if (!timedRun.Ok || timedRun.ProcessState != "timedOut") return 92;

            var timedBackground = DevelopmentTools.Execute(new Request
            {
                Action = "start",
                FileName = shell,
                Arguments = new[] { "/d", "/c", "ping -n 20 127.0.0.1 > nul" },
                WorkingDirectory = root,
                TimeoutMs = 1000
            });
            if (!timedBackground.Ok || string.IsNullOrWhiteSpace(timedBackground.JobId)) return 93;
            Response? timedBackgroundStatus = null;
            for (int attempt = 0; attempt < 120; attempt++)
            {
                timedBackgroundStatus = ProcessSupervisor.Status(new Request
                {
                    Action = "status",
                    JobId = timedBackground.JobId
                });
                if (timedBackgroundStatus.ProcessState is "timedOut" or "failed") break;
                Thread.Sleep(100);
            }
            if (timedBackgroundStatus?.ProcessState != "timedOut")
            {
                WriteDiagnostic("Background timeout self-test did not reach timedOut. State=" +
                    timedBackgroundStatus?.ProcessState + "; detail=" + timedBackgroundStatus?.Content);
                return 94;
            }

            if (!DevelopmentTools.Execute(new Request { Action = "delete", Path = source }).Ok || File.Exists(source)) return 30;
            if (!WorkspacePolicy.IsWithin(Path.Combine(root, "child", "file.txt"), root)) return 31;
            if (WorkspacePolicy.IsWithin(root + "-outside", root)) return 32;
            string filesystemRoot = Path.GetPathRoot(root)!;
            if (DevelopmentTools.Execute(new Request { Action = "delete", Path = filesystemRoot, Recursive = true }).Ok) return 87;
            if (!SetupForm.InstallPathsOverlap(Path.Combine(root, "old-install", "Runtime", "nested"), Path.Combine(root, "old-install"))) return 82;
            if (SetupForm.InstallPathsOverlap(Path.Combine(root, "old-install"), Path.Combine(root, "new-install"))) return 83;

            string pruneRoot = Path.Combine(root, "job-prune-test");
            string oldCompletedId = Guid.NewGuid().ToString("N");
            string liveId = Guid.NewGuid().ToString("N");
            string orphanId = Guid.NewGuid().ToString("N");
            string oldCompletedDir = Path.Combine(pruneRoot, oldCompletedId);
            string liveDir = Path.Combine(pruneRoot, liveId);
            string orphanDir = Path.Combine(pruneRoot, orphanId);
            Directory.CreateDirectory(oldCompletedDir);
            Directory.CreateDirectory(liveDir);
            Directory.CreateDirectory(orphanDir);
            DateTimeOffset pruneNow = DateTimeOffset.UtcNow;
            File.WriteAllText(Path.Combine(oldCompletedDir, "state.json"),
                JsonSerializer.Serialize(new { JobId = oldCompletedId, Status = "completed", FinishedUtc = pruneNow.AddDays(-15) }));
            File.WriteAllText(Path.Combine(liveDir, "state.json"),
                JsonSerializer.Serialize(new { JobId = liveId, Status = "running", StartedUtc = pruneNow.AddDays(-30) }));
            File.WriteAllText(Path.Combine(orphanDir, "request.json"), "{}");
            Directory.SetLastWriteTimeUtc(orphanDir, pruneNow.AddDays(-15).UtcDateTime);
            ProcessSupervisor.PruneOldJobs(pruneRoot, pruneNow);
            if (Directory.Exists(oldCompletedDir)) return 68;
            if (!Directory.Exists(liveDir)) return 69;
            if (Directory.Exists(orphanDir)) return 70;
            Directory.Delete(pruneRoot, true);

            string outsideRoot = root + "-outside-link-target";
            string linkPath = Path.Combine(root, "outside-link");
            Directory.CreateDirectory(outsideRoot);
            try
            {
                Directory.CreateSymbolicLink(linkPath, outsideRoot);
                if (WorkspacePolicy.IsWithin(Path.Combine(linkPath, "escaped.txt"), root)) return 41;
                string copySource = Path.Combine(root, "copy-reparse-source");
                string copyTarget = Path.Combine(root, "copy-reparse-target");
                Directory.CreateDirectory(copySource);
                Directory.CreateSymbolicLink(Path.Combine(copySource, "outside"), outsideRoot);
                var nestedLinkCopy = DevelopmentTools.Execute(new Request
                {
                    Action = "copy",
                    Path = copySource,
                    DestinationPath = copyTarget
                });
                if (nestedLinkCopy.Ok || Directory.Exists(copyTarget)) return 84;

                string topLevelLink = Path.Combine(root, "copy-root-link");
                string topLevelLinkTarget = Path.Combine(root, "copy-root-link-target");
                Directory.CreateDirectory(topLevelLinkTarget);
                File.WriteAllText(Path.Combine(topLevelLinkTarget, "outside.txt"), "outside");
                Directory.CreateSymbolicLink(topLevelLink, topLevelLinkTarget);
                string rejectedCopy = Path.Combine(root, "copy-root-link-result");
                var rejected = DevelopmentTools.Execute(new Request
                {
                    Action = "copy",
                    Path = topLevelLink,
                    DestinationPath = rejectedCopy
                });
                if (rejected.Ok || Directory.Exists(rejectedCopy)) return 91;
                if (WorkspacePolicy.IsWithin(Path.Combine(linkPath, "..", "escaped.txt"), root)) return 44;
                string traversalPath = Path.Combine(linkPath, "..", "escaped.txt");
                var rawTouched = WorkspacePolicy.TouchedPaths(new Request { Action = "read", Path = traversalPath });
                if (rawTouched.Count != 1 || rawTouched[0] != traversalPath) return 61;
                if (WorkspacePolicy.IsWithin(rawTouched[0], root)) return 62;
                var removeLink = DevelopmentTools.Execute(new Request { Action = "delete", Path = linkPath, Recursive = true });
                if (!removeLink.Ok || Directory.Exists(linkPath) || !Directory.Exists(outsideRoot)) return 88;

                string cleanupRoot = Path.Combine(root, "cleanup-reparse-test");
                string cleanupOutside = Path.Combine(root, "cleanup-outside-target");
                string cleanupExtension = Path.Combine(cleanupRoot, "Extension");
                Directory.CreateDirectory(cleanupExtension);
                Directory.CreateDirectory(cleanupOutside);
                File.WriteAllText(Path.Combine(cleanupExtension, "manifest.json"), "owned");
                string outsideManifest = Path.Combine(cleanupOutside, "manifest.json");
                File.WriteAllText(outsideManifest, "user data");
                string chromiumLink = Path.Combine(cleanupExtension, "chromium");
                Directory.CreateSymbolicLink(chromiumLink, cleanupOutside);
                bool cleanupRefused = false;
                try { SetupForm.RemoveOwnedFiles(cleanupRoot); }
                catch (IOException) { cleanupRefused = true; }
                if (!cleanupRefused || !File.Exists(outsideManifest) ||
                    File.ReadAllText(outsideManifest) != "user data" ||
                    !File.Exists(Path.Combine(cleanupExtension, "manifest.json")))
                    return 108;
                Directory.Delete(chromiumLink);
                Directory.Delete(cleanupRoot, true);
                Directory.Delete(cleanupOutside, true);

                string runtimeCleanupRoot = Path.Combine(root, "cleanup-runtime-reparse-test");
                string runtimeCleanup = Path.Combine(runtimeCleanupRoot, "Runtime");
                string runtimeOutside = Path.Combine(root, "cleanup-runtime-outside-target");
                Directory.CreateDirectory(runtimeCleanup);
                Directory.CreateDirectory(runtimeOutside);
                string runtimeSentinel = Path.Combine(runtimeOutside, "keep.txt");
                File.WriteAllText(runtimeSentinel, "keep");
                Directory.CreateSymbolicLink(Path.Combine(runtimeCleanup, "linked"), runtimeOutside);
                cleanupRefused = false;
                try { SetupForm.RemoveOwnedFiles(runtimeCleanupRoot); }
                catch (IOException) { cleanupRefused = true; }
                if (!cleanupRefused || !File.Exists(runtimeSentinel) ||
                    File.ReadAllText(runtimeSentinel) != "keep")
                    return 109;
                Directory.Delete(Path.Combine(runtimeCleanup, "linked"));
                Directory.Delete(runtimeCleanupRoot, true);
                Directory.Delete(runtimeOutside, true);
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
            finally { try { Directory.Delete(outsideRoot, true); } catch { } }
            return 0;
        }
        catch (Exception ex)
        {
            WriteDiagnostic("Development-tool self-test exception: " + ex.ToString());
            return 33;
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}


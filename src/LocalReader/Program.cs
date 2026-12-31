using System.Buffers.Binary;
using System.Diagnostics;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Win32;

namespace EMPTY1.LocalReader;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--native-host")
            return NativeHost.Run();

        if (args.Length > 0 && args[0] == "--self-test")
            return SelfTest.Run();

        ApplicationConfiguration.Initialize();
        Application.Run(new SetupForm());
        return 0;
    }
}

internal sealed class SetupForm : Form
{
    private readonly TextBox folderBox = new();
    private readonly Label status = new();

    public SetupForm()
    {
        Text = "EMPTY1 Local File Reader";
        Width = 720;
        Height = 360;
        MinimumSize = new System.Drawing.Size(660, 320);
        StartPosition = FormStartPosition.CenterScreen;

        Controls.Add(new Label
        {
            Text = "Connect ChatGPT to one folder on this PC",
            AutoSize = true,
            Font = new System.Drawing.Font("Segoe UI", 15, System.Drawing.FontStyle.Bold),
            Location = new System.Drawing.Point(24, 20)
        });

        Controls.Add(new Label
        {
            Text = "Choose the folder ChatGPT may read. This tool is read-only: it cannot run commands, change files, or list your folders.",
            AutoSize = false,
            Width = 650,
            Height = 46,
            Location = new System.Drawing.Point(26, 62)
        });

        folderBox.Location = new System.Drawing.Point(26, 122);
        folderBox.Width = 520;
        folderBox.ReadOnly = true;
        Controls.Add(folderBox);

        var browse = new Button { Text = "Choose folder…", Location = new System.Drawing.Point(558, 119), Width = 120 };
        browse.Click += (_, _) => ChooseFolder();
        Controls.Add(browse);

        var install = new Button { Text = "Install / Update", Location = new System.Drawing.Point(26, 166), Width = 145, Height = 34 };
        install.Click += (_, _) => InstallBridge();
        Controls.Add(install);

        var chrome = new Button { Text = "Open Chrome extensions", Location = new System.Drawing.Point(182, 166), Width = 190, Height = 34 };
        chrome.Click += (_, _) => OpenUrl("chrome://extensions");
        Controls.Add(chrome);

        var edge = new Button { Text = "Open Edge extensions", Location = new System.Drawing.Point(382, 166), Width = 180, Height = 34 };
        edge.Click += (_, _) => OpenUrl("edge://extensions");
        Controls.Add(edge);

        var copy = new Button { Text = "Copy extension folder path", Location = new System.Drawing.Point(26, 210), Width = 210, Height = 32 };
        copy.Click += (_, _) => CopyExtensionPath();
        Controls.Add(copy);

        var remove = new Button { Text = "Uninstall bridge", Location = new System.Drawing.Point(246, 210), Width = 135, Height = 32 };
        remove.Click += (_, _) => UninstallBridge();
        Controls.Add(remove);

        status.Location = new System.Drawing.Point(26, 258);
        status.Width = 650;
        status.Height = 54;
        status.Text = "1. Choose a folder.  2. Install.  3. In Chrome or Edge, enable Developer mode and choose Load unpacked.";
        Controls.Add(status);

        Load += (_, _) => LoadExistingConfig();
    }

    private static string AppFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EMPTY1", "FileReader");

    private static string ExtensionFolder => Path.Combine(AppFolder, "Extension");

    private void LoadExistingConfig()
    {
        try
        {
            var configPath = Path.Combine(AppFolder, "config.json");
            if (File.Exists(configPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
                folderBox.Text = doc.RootElement.GetProperty("root").GetString() ?? "";
            }
        }
        catch { }
    }

    private void ChooseFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Choose the one folder EMPTY1 is allowed to read",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = false
        };
        if (Directory.Exists(folderBox.Text))
            dialog.SelectedPath = folderBox.Text;
        if (dialog.ShowDialog(this) == DialogResult.OK)
            folderBox.Text = dialog.SelectedPath;
    }

    private void InstallBridge()
    {
        try
        {
            var root = folderBox.Text.Trim();
            if (!Directory.Exists(root))
            {
                MessageBox.Show(this, "Choose an existing folder first.", "EMPTY1", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var sourceExe = Environment.ProcessPath;
            var sourceExtension = Path.Combine(AppContext.BaseDirectory, "Extension");
            if (string.IsNullOrWhiteSpace(sourceExe) || !File.Exists(sourceExe) || !Directory.Exists(sourceExtension))
                throw new InvalidOperationException("The package is incomplete. Run EMPTY1.Reader.exe from the extracted EMPTY1-Local-Reader folder.");

            Directory.CreateDirectory(AppFolder);
            var installedExe = Path.Combine(AppFolder, "EMPTY1.Reader.exe");
            if (!string.Equals(Path.GetFullPath(sourceExe), Path.GetFullPath(installedExe), StringComparison.OrdinalIgnoreCase))
                File.Copy(sourceExe, installedExe, true);

            CopyDirectory(sourceExtension, ExtensionFolder);
            File.WriteAllText(
                Path.Combine(AppFolder, "config.json"),
                JsonSerializer.Serialize(new { root = Path.GetFullPath(root) }, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));

            var hostManifest = new
            {
                name = "com.empty1.localreader",
                description = "EMPTY1 read-only local file reader",
                path = installedExe,
                type = "stdio",
                allowed_origins = new[] { "chrome-extension://hhoeffbcgaeichemalnloimkgonbjndl/" }
            };
            var manifestPath = Path.Combine(AppFolder, "native-host.json");
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(hostManifest, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

            RegisterHost(@"Software\Google\Chrome\NativeMessagingHosts\com.empty1.localreader", manifestPath);
            RegisterHost(@"Software\Microsoft\Edge\NativeMessagingHosts\com.empty1.localreader", manifestPath);

            status.Text = "Bridge installed. Next: open Chrome or Edge extensions, turn Developer mode on, choose Load unpacked, and select the extension folder shown below.";
            MessageBox.Show(
                this,
                "The read-only bridge is installed for your Windows account.\n\nNow open Chrome or Edge extensions, enable Developer mode, choose Load unpacked, and select:\n\n" + ExtensionFolder,
                "EMPTY1 installed",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "EMPTY1 setup error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static void RegisterHost(string keyPath, string manifestPath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(keyPath, true)
            ?? throw new InvalidOperationException("Could not register the browser bridge.");
        key.SetValue("", manifestPath, RegistryValueKind.String);
    }

    private void CopyExtensionPath()
    {
        if (!Directory.Exists(ExtensionFolder))
        {
            status.Text = "Install the bridge first.";
            return;
        }
        Clipboard.SetText(ExtensionFolder);
        status.Text = "Extension folder path copied to the clipboard.";
    }

    private void UninstallBridge()
    {
        var answer = MessageBox.Show(this, "Remove the browser connection and EMPTY1 local reader files?", "Uninstall EMPTY1", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;

        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Google\Chrome\NativeMessagingHosts\com.empty1.localreader", false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Edge\NativeMessagingHosts\com.empty1.localreader", false);
            if (Directory.Exists(AppFolder))
                Directory.Delete(AppFolder, true);
            folderBox.Clear();
            status.Text = "The local reader was removed. Remove the unpacked extension from your browser's extensions page as well.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "EMPTY1 uninstall error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true);
        foreach (var directory in Directory.GetDirectories(source))
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }
}

internal sealed class HostRequest
{
    public string? Action { get; set; }
    public string? Path { get; set; }
}

internal sealed class HostResponse
{
    public bool Ok { get; init; }
    public string? Path { get; init; }
    public string? Content { get; init; }
    public string? Error { get; init; }

    public static HostResponse Failure(string message) => new() { Ok = false, Error = message };
}

internal static class NativeHost
{
    private const int MaxRequestBytes = 64 * 1024;
    private const int MaxResponseBytes = 900 * 1024;

    public static int Run()
    {
        try
        {
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            Span<byte> header = stackalloc byte[4];
            ReadExactly(input, header);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length < 2 || length > MaxRequestBytes)
                return WriteResponse(output, HostResponse.Failure("Invalid request size."));

            var requestBytes = new byte[length];
            ReadExactly(input, requestBytes);
            var request = JsonSerializer.Deserialize<HostRequest>(requestBytes, JsonOptions);
            if (request is null || !string.Equals(request.Action, "read", StringComparison.Ordinal))
                return WriteResponse(output, HostResponse.Failure("Only the read action is supported."));

            var configPath = Path.Combine(AppContext.BaseDirectory, "config.json");
            if (!File.Exists(configPath))
                return WriteResponse(output, HostResponse.Failure("The local reader is not configured. Run the setup program first."));

            using var config = JsonDocument.Parse(File.ReadAllText(configPath));
            var root = config.RootElement.GetProperty("root").GetString();
            if (string.IsNullOrWhiteSpace(root))
                return WriteResponse(output, HostResponse.Failure("The allowed folder is not configured."));

            var response = LocalFileReader.Read(root, request.Path ?? "");
            return WriteResponse(output, response);
        }
        catch (Exception)
        {
            return 1;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static int WriteResponse(Stream output, HostResponse response)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(response, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        if (bytes.Length > MaxResponseBytes)
            bytes = JsonSerializer.SerializeToUtf8Bytes(HostResponse.Failure("The file is too large to return through the browser bridge. The limit is approximately 150 KB."));

        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        output.Write(header);
        output.Write(bytes);
        output.Flush();
        return 0;
    }

    private static void ReadExactly(Stream stream, Span<byte> buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = stream.Read(buffer[offset..]);
            if (read == 0) throw new EndOfStreamException();
            offset += read;
        }
    }
}

internal static class LocalFileReader
{
    private const int MaxFileBytes = 150 * 1024;

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".json", ".log", ".csv", ".tsv", ".xml", ".yaml", ".yml", ".ini", ".toml",
        ".py", ".js", ".ts", ".tsx", ".jsx", ".cs", ".c", ".cpp", ".h", ".hpp", ".java", ".rs",
        ".go", ".ps1", ".bat", ".cmd", ".sh", ".sql", ".html", ".css", ".config", ".sln", ".csproj",
        ".props", ".targets", ".gradle", ".properties"
    };

    private static readonly HashSet<string> AllowedSpecialNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gitignore", ".gitattributes", ".editorconfig", "Dockerfile", "Makefile", "CMakeLists.txt",
        "README", "LICENSE"
    };

    public static HostResponse Read(string allowedRoot, string requestedPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(requestedPath) || requestedPath.Length > 4096)
                return HostResponse.Failure("Provide one file path.");
            if (requestedPath.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
                return HostResponse.Failure("The file path contains invalid characters.");

            var root = Path.GetFullPath(allowedRoot);
            var candidate = Path.IsPathRooted(requestedPath)
                ? requestedPath
                : Path.Combine(root, requestedPath);

            var normalizedInput = requestedPath.Replace('/', '\\');
            if (normalizedInput.Split('\\').Any(part => part == ".."))
                return HostResponse.Failure("Parent-folder traversal is not allowed.");

            var fullPath = Path.GetFullPath(candidate);
            var rootPrefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                return HostResponse.Failure("That file is outside the folder you authorized.");

            if (!File.Exists(fullPath))
                return HostResponse.Failure("The file was not found, or it is not a regular file.");

            EnsureNoReparsePoints(root, fullPath);

            var fileName = Path.GetFileName(fullPath);
            var extension = Path.GetExtension(fullPath);
            if (!AllowedExtensions.Contains(extension) && !AllowedSpecialNames.Contains(fileName))
                return HostResponse.Failure("This first version reads text/code files only. That file type is not allowed.");

            var info = new FileInfo(fullPath);
            if (info.Length > MaxFileBytes)
                return HostResponse.Failure("The file is larger than the 150 KB limit for this first version.");

            var bytes = File.ReadAllBytes(fullPath);
            if (bytes.Any(b => b == 0))
                return HostResponse.Failure("The file appears to be binary, so it was not returned.");

            string content;
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                content = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                content = Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            else if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                content = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            else
                content = Encoding.UTF8.GetString(bytes);

            var relative = Path.GetRelativePath(root, fullPath);
            return new HostResponse { Ok = true, Path = relative, Content = content };
        }
        catch (UnauthorizedAccessException)
        {
            return HostResponse.Failure("Windows denied access to that file.");
        }
        catch (SecurityException)
        {
            return HostResponse.Failure("Windows security permissions blocked access to that file.");
        }
        catch (Exception)
        {
            return HostResponse.Failure("The file could not be read. Check the path and folder permissions.");
        }
    }

    private static void EnsureNoReparsePoints(string root, string file)
    {
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The authorized folder cannot be a symbolic link or junction.");

        var relative = Path.GetRelativePath(root, file);
        var current = root;
        foreach (var part in relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Symbolic links and junctions are not followed.");
        }
    }
}

internal static class SelfTest
{
    public static int Run()
    {
        var temp = Path.Combine(Path.GetTempPath(), "EMPTY1-Reader-Test-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(temp, "allowed");
        Directory.CreateDirectory(root);
        var configPath = Path.Combine(AppContext.BaseDirectory, "config.json");
        var previousConfig = File.Exists(configPath) ? File.ReadAllBytes(configPath) : null;

        try
        {
            File.WriteAllText(Path.Combine(root, "sample.txt"), "reader test content");
            File.WriteAllText(Path.Combine(temp, "outside.txt"), "outside");
            File.WriteAllText(Path.Combine(root, "blocked.exe"), "not executable");

            var good = LocalFileReader.Read(root, "sample.txt");
            if (!good.Ok || good.Content != "reader test content") return 1;

            var traversal = LocalFileReader.Read(root, Path.Combine("..", "outside.txt"));
            if (traversal.Ok) return 2;

            var outside = LocalFileReader.Read(root, Path.Combine(temp, "outside.txt"));
            if (outside.Ok) return 3;

            var blocked = LocalFileReader.Read(root, "blocked.exe");
            if (blocked.Ok) return 4;

            // Exercise the actual Chrome native-messaging stdio protocol, including
            // the WinExe process that the browser will launch.
            File.WriteAllText(configPath, JsonSerializer.Serialize(new { root }));
            var request = JsonSerializer.SerializeToUtf8Bytes(new { action = "read", path = "sample.txt" });
            var frame = new byte[4 + request.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), request.Length);
            request.CopyTo(frame.AsSpan(4));

            var psi = new ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? throw new InvalidOperationException("Executable path unavailable."),
                Arguments = "--native-host",
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var child = Process.Start(psi) ?? throw new InvalidOperationException("Could not start native host test process.");
            child.StandardInput.BaseStream.Write(frame);
            child.StandardInput.BaseStream.Flush();
            child.StandardInput.Close();

            Span<byte> responseHeader = stackalloc byte[4];
            ReadExactly(child.StandardOutput.BaseStream, responseHeader);
            var responseLength = BinaryPrimitives.ReadInt32LittleEndian(responseHeader);
            if (responseLength < 2 || responseLength > 900 * 1024) return 5;
            var responseBytes = new byte[responseLength];
            ReadExactly(child.StandardOutput.BaseStream, responseBytes);

            if (!child.WaitForExit(5000)) return 6;
            if (child.ExitCode != 0) return 7;

            using var response = JsonDocument.Parse(responseBytes);
            if (!response.RootElement.GetProperty("ok").GetBoolean()) return 8;
            if (response.RootElement.GetProperty("content").GetString() != "reader test content") return 9;

            return 0;
        }
        catch
        {
            return 10;
        }
        finally
        {
            try
            {
                if (previousConfig is null)
                    File.Delete(configPath);
                else
                    File.WriteAllBytes(configPath, previousConfig);
            }
            catch { }
            try { Directory.Delete(temp, true); } catch { }
        }
    }

    private static void ReadExactly(Stream stream, Span<byte> buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = stream.Read(buffer[offset..]);
            if (read == 0) throw new EndOfStreamException();
            offset += read;
        }
    }
}

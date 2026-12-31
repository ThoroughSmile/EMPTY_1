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
        if (args.Length > 0 && args[0] == "--self-test")
            return SelfTest.Run();

        // Firefox launches native hosts with the native-manifest path and add-on ID.
        // Chromium launches them with the extension origin and (on Windows) parent-window.
        // Neither browser passes our application's former invented --native-host switch.
        if (args.Length > 0)
            return NativeHost.Process(Console.OpenStandardInput(), Console.OpenStandardOutput());

        ApplicationConfiguration.Initialize();
        Application.Run(new SetupForm());
        return 0;
    }
}

internal sealed class SetupForm : Form
{
    private const string SettingsKey = @"Software\EMPTY1\LocalAccess";
    private string Home { get; set; } = LoadStoredHome();
    private string ExtensionPath => Path.Combine(Home, "Extension");
    private readonly Label status = new() { Location = new(25, 224), Width = 640, Height = 42 };

    public SetupForm()
    {
        Text = "EMPTY1 Local File Access";
        Width = 700; Height = 325; MinimumSize = new(660, 285);
        StartPosition = FormStartPosition.CenterScreen;
        Controls.Add(new Label { Text = "Let ChatGPT read files on this PC", AutoSize = true,
            Font = new("Segoe UI", 15, System.Drawing.FontStyle.Bold), Location = new(24, 20) });
        Controls.Add(new Label { Text = "Install / Update opens a Windows folder picker. Choose where EMPTY1 should be placed; no drive or folder is preselected for a first install.",
            AutoSize = false, Width = 645, Height = 48, Location = new(26, 64) });
        AddButton("Install / Update", 26, 132, 145, Install);
        AddButton("Open Firefox add-on setup", 184, 132, 190, () => Open("about:debugging#/runtime/this-firefox"));
        AddButton("Open add-on folder", 386, 132, 180, OpenExtensionFolder);
        AddButton("Open Chrome extensions", 26, 178, 180, () => Open("chrome://extensions"));
        AddButton("Open Edge extensions", 216, 178, 180, () => Open("edge://extensions"));
        AddButton("Uninstall", 416, 178, 105, Uninstall);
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
        try
        {
            var sourceExe = Environment.ProcessPath;
            var sourceExtension = Path.Combine(AppContext.BaseDirectory, "Extension");
            if (string.IsNullOrWhiteSpace(sourceExe) || !File.Exists(sourceExe) || !Directory.Exists(sourceExtension))
                throw new InvalidOperationException("Extract the complete ZIP and run EMPTY1.Reader.exe from its folder.");

            using var picker = new FolderBrowserDialog
            {
                Description = "Choose the folder where EMPTY1 should be installed. EMPTY1-LocalAccess will be created inside the folder you select.",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true
            };

            var previousHome = LoadStoredHome();
            var previousParent = string.IsNullOrWhiteSpace(previousHome) ? null : Directory.GetParent(previousHome)?.FullName;
            if (!string.IsNullOrWhiteSpace(previousParent) && Directory.Exists(previousParent))
                picker.SelectedPath = previousParent;

            if (picker.ShowDialog(this) != DialogResult.OK)
                return;

            var newHome = Path.Combine(picker.SelectedPath, "EMPTY1-LocalAccess");
            bool sameAsPrevious = PathsEqual(newHome, previousHome);
            if (Directory.Exists(newHome) && !sameAsPrevious && Directory.EnumerateFileSystemEntries(newHome).Any())
                throw new InvalidOperationException("The EMPTY1-LocalAccess folder already exists and is not the installation location saved by this program. Choose another parent folder so existing files are not overwritten.");

            Directory.CreateDirectory(newHome);
            var runtimeDirectory = Path.Combine(newHome, "Runtime");
            if (Directory.Exists(runtimeDirectory) && !sameAsPrevious && Directory.EnumerateFileSystemEntries(runtimeDirectory).Any())
                throw new InvalidOperationException("The Runtime folder already exists and is not part of the saved EMPTY1 installation. Choose another parent folder so existing files are not overwritten.");

            RuntimeDeployment.CopyFiles(Path.GetDirectoryName(sourceExe)!, runtimeDirectory);
            var installedExe = Path.Combine(runtimeDirectory, Path.GetFileName(sourceExe));
            var newExtensionPath = Path.Combine(newHome, "Extension");
            if (!PathsEqual(sourceExtension, newExtensionPath))
                CopyDirectory(sourceExtension, newExtensionPath);

            var chromiumManifest = new
            {
                name = "com.empty1.localreader",
                description = "EMPTY1 read-only local file access",
                path = installedExe,
                type = "stdio",
                allowed_origins = new[] { "chrome-extension://hhoeffbcgaeichemalnloimkgonbjndl/" }
            };
            var chromiumManifestPath = Path.Combine(newHome, "native-host-chromium.json");
            File.WriteAllText(chromiumManifestPath,
                JsonSerializer.Serialize(chromiumManifest, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
            Register(@"Software\Google\Chrome\NativeMessagingHosts\com.empty1.localreader", chromiumManifestPath);
            Register(@"Software\Microsoft\Edge\NativeMessagingHosts\com.empty1.localreader", chromiumManifestPath);

            var firefoxManifest = new
            {
                name = "com.empty1.localreader",
                description = "EMPTY1 read-only local file access",
                path = installedExe,
                type = "stdio",
                allowed_extensions = new[] { "empty1-local-access@mozilla.org" }
            };
            var firefoxManifestPath = Path.Combine(newHome, "native-host-firefox.json");
            File.WriteAllText(firefoxManifestPath,
                JsonSerializer.Serialize(firefoxManifest, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
            Register(@"Software\Mozilla\NativeMessagingHosts\com.empty1.localreader", firefoxManifestPath);

            SaveStoredHome(newHome);
            if (!string.IsNullOrWhiteSpace(previousHome) && !PathsEqual(previousHome, newHome))
                RemoveOwnedFiles(previousHome);

            Home = newHome;
            status.Text = "Installed at: " + Home;
            OpenExtensionFolder();
            MessageBox.Show(this,
                "EMPTY1 is installed at:\n\n" + Home +
                "\n\nFile Explorer has opened the Extension folder. In Firefox, open about:debugging, choose This Firefox, then Load Temporary Add-on and select manifest.json from that folder. Firefox temporary add-ons must be reloaded after Firefox restarts.",
                "EMPTY1 installed", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "EMPTY1 setup error", MessageBoxButtons.OK, MessageBoxIcon.Error);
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

    private static void Register(string keyPath, string manifestPath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(keyPath, true)
            ?? throw new InvalidOperationException("Could not register browser bridge.");
        key.SetValue("", manifestPath, RegistryValueKind.String);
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
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Mozilla\NativeMessagingHosts\com.empty1.localreader", false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Google\Chrome\NativeMessagingHosts\com.empty1.localreader", false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Edge\NativeMessagingHosts\com.empty1.localreader", false);
            Registry.CurrentUser.DeleteSubKeyTree(SettingsKey, false);
            RemoveOwnedFiles(Home);
            Home = "";
            status.Text = "Removed EMPTY1. Other files in the selected folder were left untouched.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "EMPTY1 uninstall error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static void RemoveOwnedFiles(string home)
    {
        if (!Directory.Exists(home))
            return;
        string[] files =
        {
            "EMPTY1.Reader.exe",
            "native-host-chromium.json",
            "native-host-firefox.json",
            Path.Combine("Extension", "manifest.json"),
            Path.Combine("Extension", "background.js"),
            Path.Combine("Extension", "content.js")
        };
        foreach (var relative in files)
        {
            var file = Path.Combine(home, relative);
            if (File.Exists(file))
                File.Delete(file);
        }
        var extension = Path.Combine(home, "Extension");
        if (Directory.Exists(extension) && !Directory.EnumerateFileSystemEntries(extension).Any())
            Directory.Delete(extension);
        var runtime = Path.Combine(home, "Runtime");
        if (Directory.Exists(runtime))
            Directory.Delete(runtime, true);
        if (!Directory.EnumerateFileSystemEntries(home).Any())
            Directory.Delete(home);
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
        foreach (var directory in Directory.GetDirectories(source))
            CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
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
        Directory.CreateDirectory(destinationDirectory);
        foreach (var sourceFile in Directory.GetFiles(sourceDirectory))
        {
            var targetFile = Path.Combine(destinationDirectory, Path.GetFileName(sourceFile));
            if (!string.Equals(Path.GetFullPath(sourceFile), Path.GetFullPath(targetFile), StringComparison.OrdinalIgnoreCase))
                File.Copy(sourceFile, targetFile, true);
        }

        foreach (var sourceSubdirectory in Directory.GetDirectories(sourceDirectory))
        {
            // The browser extension is installed beside Runtime, not inside the native host folder.
            if (string.Equals(Path.GetFileName(sourceSubdirectory), "Extension", StringComparison.OrdinalIgnoreCase))
                continue;
            var targetSubdirectory = Path.Combine(destinationDirectory, Path.GetFileName(sourceSubdirectory));
            CopyFiles(sourceSubdirectory, targetSubdirectory);
        }
    }
}

internal sealed class Request { public string? Action { get; set; } public string? Path { get; set; } public int? StartLine { get; set; } public int? EndLine { get; set; } }
internal sealed class Response
{
    public bool Ok { get; init; } public string? Path { get; init; } public string? Content { get; init; }
    public long? SizeBytes { get; init; } public string? ModifiedUtc { get; init; } public bool Truncated { get; init; } public string? Error { get; init; }
    public static Response Fail(string message) => new() { Ok = false, Error = message };
}

internal static class NativeHost
{
    private const int MaxRequest = 64 * 1024, MaxResponse = 900 * 1024;
    public static int Process(Stream input, Stream output)
    {
        try
        {
            Span<byte> header = stackalloc byte[4]; ReadExactly(input, header);
            int size = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (size < 2 || size > MaxRequest) return Write(output, Response.Fail("Invalid request size."));
            var json = new byte[size]; ReadExactly(input, json);
            var request = JsonSerializer.Deserialize<Request>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (request?.Action != "read") return Write(output, Response.Fail("Only the read action is supported."));
            return Write(output, Reader.Read(request));
        }
        catch { return 1; }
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

internal static class Reader
{
    private const int MaxInput = 8 * 1024 * 1024, MaxChars = 380_000;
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
            string file = Path.Combine(root, "folder with spaces", "sample.anyext"); Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "one\ntwo\nthree", new UTF8Encoding(false));
            var full = Reader.Read(new Request { Action = "read", Path = file }); if (!full.Ok || full.Content != "one\ntwo\nthree") return 1;
            var range = Reader.Read(new Request { Action = "read", Path = file, StartLine = 2, EndLine = 3 }); if (!range.Ok || range.Content != "two\nthree") return 2;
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
            if (File.ReadAllText(Path.Combine(runtimeTarget, "EMPTY1.Reader.dll")) != "managed-assembly") return 6;
            if (File.ReadAllText(Path.Combine(runtimeTarget, "fr", "resources.dll")) != "satellite-assembly") return 7;
            if (Directory.Exists(Path.Combine(runtimeTarget, "Extension"))) return 8;
            var request = JsonSerializer.SerializeToUtf8Bytes(new { action = "read", path = file });
            var frame = new byte[4 + request.Length]; BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), request.Length); request.CopyTo(frame.AsSpan(4));
            using var input = new MemoryStream(frame); using var output = new MemoryStream();
            if (NativeHost.Process(input, output) != 0) return 9;
            var bytes = output.ToArray(); int size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0, 4));
            var response = JsonSerializer.Deserialize<Response>(bytes.AsSpan(4, size), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (response is null || !response.Ok || response.Content != "one\ntwo\nthree") return 10;

            // Launch the actual published executable with Firefox's documented arguments,
            // then exchange a length-prefixed request over the inherited standard streams.
            if (!NativeHostProcessTest(root, file)) return 12;
            return 0;
        }
        catch { return 13; }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static bool NativeHostProcessTest(string root, string file)
    {
        try
        {
            string hostManifest = Path.Combine(root, "native-host-test.json");
            File.WriteAllText(hostManifest, "{}");
            var request = JsonSerializer.SerializeToUtf8Bytes(new { action = "read", path = file });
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
            // Firefox native messaging passes these two arguments on Windows.
            start.ArgumentList.Add(hostManifest);
            start.ArgumentList.Add("empty1-local-access@mozilla.org");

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

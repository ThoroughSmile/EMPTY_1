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
            return NativeHost.Process(Console.OpenStandardInput(), Console.OpenStandardOutput());
        if (args.Length > 0 && args[0] == "--self-test")
            return SelfTest.Run();
        ApplicationConfiguration.Initialize();
        Application.Run(new SetupForm());
        return 0;
    }
}

internal sealed class SetupForm : Form
{
    // Keep EMPTY1 installed on the user's D: drive, not under the Windows profile on C:.
    private static readonly string Home = Path.Combine(@"D:\AI", "EMPTY1", "LocalAccess");
    private readonly Label status = new() { Location = new(25, 218), Width = 610, Height = 42 };
    private string ExtensionPath => Path.Combine(Home, "Extension");

    public SetupForm()
    {
        Text = "EMPTY1 Local File Access";
        Width = 680; Height = 305; MinimumSize = new(620, 265);
        StartPosition = FormStartPosition.CenterScreen;
        Controls.Add(new Label { Text = "Let ChatGPT read files on this PC", AutoSize = true,
            Font = new("Segoe UI", 15, System.Drawing.FontStyle.Bold), Location = new(24, 20) });
        Controls.Add(new Label { Text = "ChatGPT can request a file by its full path on any drive or folder your Windows account can access. Read-only: no edits, deletes, or command execution.",
            AutoSize = false, Width = 615, Height = 52, Location = new(26, 64) });
        AddButton("Install / Update", 26, 132, 145, Install);
        AddButton("Open Firefox add-on setup", 184, 132, 190, () => Open("about:debugging#/runtime/this-firefox"));
        AddButton("Open Chrome extensions", 386, 132, 180, () => Open("chrome://extensions"));
        AddButton("Open Edge extensions", 26, 178, 180, () => Open("edge://extensions"));
        AddButton("Copy extension folder", 216, 178, 190, CopyPath);
        AddButton("Uninstall", 416, 178, 105, Uninstall);
        Controls.Add(status);
        status.Text = "Install once, then load the included browser extension. No folder selection is required.";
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
            if (!Directory.Exists(@"D:\"))
                throw new InvalidOperationException("Drive D: is not available. EMPTY1 is configured to install under D:\\AI\\EMPTY1\\LocalAccess and will not silently install on C:.");
            Directory.CreateDirectory(Home);
            var installedExe = Path.Combine(Home, "EMPTY1.Reader.exe");
            if (!string.Equals(Path.GetFullPath(sourceExe), Path.GetFullPath(installedExe), StringComparison.OrdinalIgnoreCase))
                File.Copy(sourceExe, installedExe, true);
            CopyDirectory(sourceExtension, ExtensionPath);

            var chromiumManifest = new { name = "com.empty1.localreader", description = "EMPTY1 read-only local file access",
                path = installedExe, type = "stdio",
                allowed_origins = new[] { "chrome-extension://hhoeffbcgaeichemalnloimkgonbjndl/" } };
            var chromiumManifestPath = Path.Combine(Home, "native-host-chromium.json");
            File.WriteAllText(chromiumManifestPath, JsonSerializer.Serialize(chromiumManifest, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            Register(@"Software\Google\Chrome\NativeMessagingHosts\com.empty1.localreader", chromiumManifestPath);
            Register(@"Software\Microsoft\Edge\NativeMessagingHosts\com.empty1.localreader", chromiumManifestPath);

            var firefoxManifest = new { name = "com.empty1.localreader", description = "EMPTY1 read-only local file access",
                path = installedExe, type = "stdio",
                allowed_extensions = new[] { "empty1-local-access@mozilla.org" } };
            var firefoxManifestPath = Path.Combine(Home, "native-host-firefox.json");
            File.WriteAllText(firefoxManifestPath, JsonSerializer.Serialize(firefoxManifest, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            Register(@"Software\Mozilla\NativeMessagingHosts\com.empty1.localreader", firefoxManifestPath);

            status.Text = "Installed on D: at " + Home + ". Load the included Extension folder in Firefox.";
            MessageBox.Show(this, "Installed on D: at:\n\n" + Home + "\n\nIn Firefox, open about:debugging, choose This Firefox, then Load Temporary Add-on. Select this file:\n\n" + Path.Combine(ExtensionPath, "manifest.json") + "\n\nFirefox temporary add-ons must be reloaded after Firefox restarts.",
                "EMPTY1 installed", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "EMPTY1 setup error", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    private static void Register(string keyPath, string manifestPath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(keyPath, true) ?? throw new InvalidOperationException("Could not register browser bridge.");
        key.SetValue("", manifestPath, RegistryValueKind.String);
    }

    private void CopyPath()
    {
        if (!Directory.Exists(ExtensionPath)) { status.Text = "Install the reader first."; return; }
        Clipboard.SetText(ExtensionPath); status.Text = "Extension folder path copied.";
    }

    private void Uninstall()
    {
        if (MessageBox.Show(this, "Remove EMPTY1 local access from this PC?", "Uninstall", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Mozilla\NativeMessagingHosts\com.empty1.localreader", false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Google\Chrome\NativeMessagingHosts\com.empty1.localreader", false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Edge\NativeMessagingHosts\com.empty1.localreader", false);
            if (Directory.Exists(Home)) Directory.Delete(Home, true);
            status.Text = "Removed. Also remove the EMPTY1 extension from your browser.";
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "EMPTY1 uninstall error", MessageBoxButtons.OK, MessageBoxIcon.Error); }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
        foreach (var directory in Directory.GetDirectories(source)) CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
    }

    private static void Open(string url) { try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { } }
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
            var request = JsonSerializer.SerializeToUtf8Bytes(new { action = "read", path = file });
            var frame = new byte[4 + request.Length]; BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), request.Length); request.CopyTo(frame.AsSpan(4));
            using var input = new MemoryStream(frame); using var output = new MemoryStream();
            if (NativeHost.Process(input, output) != 0) return 5;
            var bytes = output.ToArray(); int size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0, 4));
            var response = JsonSerializer.Deserialize<Response>(bytes.AsSpan(4, size), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (response is null || !response.Ok || response.Content != "one\ntwo\nthree") return 6;
            return 0;
        }
        catch { return 7; }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}

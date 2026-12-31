# EMPTY1 Local File Access

A Windows companion and browser extension that let ChatGPT read an explicitly requested file from the PC running the browser. The reader accepts a full path on any drive and does not require choosing or configuring a permitted folder.

## How it works

When this browser extension is active in ChatGPT, ask ChatGPT to read a file and provide its full path. ChatGPT returns a local read request in this form:

    [[EMPTY1_READ D:\AI\project\README.md]]

For a large text file, a line range can be requested:

    [[EMPTY1_READ D:\AI\logs\latest.log :: 250-450]]

The extension sends that request to a Windows native helper. The helper reads the file under the permissions of the currently logged-in Windows account, and the extension automatically returns the text to the same ChatGPT conversation. The user does not manually attach the file.

The contents are transmitted to ChatGPT as a chat message when requested. This is read-only: it does not edit files, delete files, list folders, execute commands, or elevate Windows permissions.

## Access and formats

- Any absolute file path on a drive or UNC share that the current Windows account can read.
- No root-folder selection, file-picker step, folder whitelist, or path-specific setup.
- Text files are identified by their contents rather than an extension allowlist; common source, config, log, CSV, and text-document files work.
- UTF-8 and UTF-16 text are supported. Binary files and formats that require document parsing (for example PDF, DOCX, XLSX, images, and archives) are not decoded in this first version.
- Files larger than 8 MB require a line-range request. A response is limited to approximately 380,000 characters to keep it under the browser's native-messaging limit.
- File access follows Windows permissions for the logged-in user. The program does not bypass access controls or request administrator privileges.

## Install in Firefox

1. Extract the complete EMPTY1-Local-Access ZIP.
2. Run EMPTY1.Reader.exe and click Install / Update. This installs the helper for your Windows user and registers its Firefox native-messaging host. No folder needs to be selected.
3. In Firefox, open about:debugging, choose This Firefox, then Load Temporary Add-on.
4. Select Extension/manifest.json from the extracted package (or the installed extension folder shown by the setup program).
5. Reload the ChatGPT tab.

Firefox temporary add-ons remain installed only until Firefox restarts. For permanent installation, the add-on must be signed by Mozilla and installed as a signed XPI. The extension has a fixed Gecko ID so native messaging remains matched to the helper.

## Chrome and Edge

The package also registers native messaging for Chrome and Edge. In either browser, open the extensions page, enable Developer mode, choose Load unpacked, and select the Extension folder.

The executable is self-contained and requires no separate Python or .NET installation. No terminal commands are required.

## Remove

Run EMPTY1.Reader.exe and click Uninstall, then remove EMPTY1 Local File Access from the browser's extensions page (or about:debugging in Firefox).

## Security

Only the fixed add-on ID embedded in the extension manifest is authorized to connect to the Firefox native host. The helper accepts one operation (read) and returns text. It does not accept shell commands or arbitrary program execution. The extension responds only to explicit read-request markers in new assistant messages on ChatGPT pages; it does not scan the disk or read files on its own.

# EMPTY1 Local File Reader (first version)

This branch adds a small Windows companion program and a Chrome/Edge extension. It is deliberately limited to reading one file at a time.

## What it does

When this same ChatGPT conversation is open in Chrome or Edge on your Windows PC, ask ChatGPT to read a file and provide its full path. ChatGPT can respond with a single command line:

    [[EMPTY1_READ D:\AI\logs\latest.log]]

The extension notices that command, asks the Windows companion to read the file, and automatically sends the file text back into the conversation. You do not manually attach the file.

Important: this is a browser bridge for ChatGPT Free, not a custom ChatGPT tool or direct MCP connection. The file text is sent to ChatGPT as a new chat message, so it leaves your PC when you request it and becomes part of the conversation.

## Deliberate limits

- Read-only. No file writes, deletes, process execution, PowerShell, or shell access.
- You choose one permitted root folder during setup.
- Only the exact file path requested is read. The tool cannot list folders or scan the disk.
- Text and source-code formats only; no PDFs, images, archives, databases, or executables.
- 150 KB maximum file size.
- Symbolic links and directory junctions are not followed.
- The extension acts only on new assistant messages containing an exact EMPTY1 read command.
- Works in Chrome or Edge on Windows when the same conversation is open in that browser. It does not work from the ChatGPT Android app by itself.

## Install

1. Download and extract the EMPTY1-Local-Reader.zip package.
2. Run EMPTY1.Reader.exe.
3. Choose the one folder EMPTY1 may read, then click Install / Update. This installs for your Windows user only and does not require administrator access.
4. In Chrome or Edge, open the extensions page, turn on Developer mode, select Load unpacked, and choose the extension folder shown by the setup program:
   %LOCALAPPDATA%\EMPTY1\FileReader\Extension
5. Keep the extension enabled and open this ChatGPT conversation in that browser.

The companion is self-contained and does not require Python or a separately installed .NET runtime.

## Remove

Run EMPTY1.Reader.exe again and select Uninstall bridge, then remove the unpacked extension from the browser extensions page.

## Security

The native host accepts only one operation: read a single text file inside the folder selected by the user. It does not expose a listening network port. Chrome/Edge can start it only through the registered extension ID. Requests outside the selected folder, unsupported file types, oversized files, and reparse points are rejected.

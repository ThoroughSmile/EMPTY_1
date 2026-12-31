# EMPTY1 Local File Access

A Windows companion and browser extension that let ChatGPT read an explicitly requested file from the PC running the browser. The reader accepts a full path on any drive and does not require choosing or configuring a permitted folder.

## The downloadable repository ZIP contains the program

Download the repository using **Code → Download ZIP** from the `main` branch. The compiled, self-contained Windows application is included in:

`dist/EMPTY1-Local-Access/`

The folder contains `EMPTY1.Reader.exe` and all required runtime files, plus an `Extension` subfolder. You do not need a separate Actions artifact or a second download.

## How it works

When this browser extension is active in ChatGPT, ask ChatGPT to read a file and provide its full path. ChatGPT returns a local read request in this form:

    [[EMPTY1_READ D:\AI\project\README.md]]

For a large text file, a line range can be requested:

    [[EMPTY1_READ D:\AI\logs\latest.log :: 250-450]]

The extension sends that request to a Windows native helper. The helper reads the file under the permissions of the currently logged-in Windows account, and the extension automatically returns the text to the same ChatGPT conversation. The user does not manually attach the file.

The contents are transmitted to ChatGPT as a chat message when requested. This is read-only: it does not edit files, delete files, list folders, execute commands, or elevate Windows permissions.

## Install in Firefox

1. Download **Code → Download ZIP** from `main` and extract it.
2. Open `dist/EMPTY1-Local-Access/` and run `EMPTY1.Reader.exe`.
3. Click **Install / Update**. This installs the helper under `D:\AI\EMPTY1\LocalAccess` and registers its Firefox native-messaging host. No folder needs to be selected. The installer refuses to silently fall back to C: if D: is unavailable.
4. In Firefox, open `about:debugging`, choose **This Firefox**, then **Load Temporary Add-on**.
5. Select `manifest.json` from `%LOCALAPPDATA%\EMPTY1\LocalAccess\Extension\`.
6. Reload the ChatGPT tab.

Firefox temporary add-ons remain installed only until Firefox restarts. For permanent installation, the add-on must be signed by Mozilla and installed as a signed XPI. The extension has a fixed Gecko ID so native messaging remains matched to the helper.

## Chrome and Edge

The program also registers native messaging for Chrome and Edge. In either browser, open the extensions page, enable Developer mode, choose **Load unpacked**, and select `%LOCALAPPDATA%\EMPTY1\LocalAccess\Extension\`.

The included program is self-contained and requires no separate Python or .NET installation. No terminal commands are required.

## Remove

Run `EMPTY1.Reader.exe` from the installed program folder and click **Uninstall**, then remove EMPTY1 Local File Access from the browser's extensions page (or `about:debugging` in Firefox).

## Security

Only the fixed add-on ID embedded in the extension manifest is authorized to connect to the Firefox native host. The helper accepts one operation (read) and returns text. It does not accept shell commands or arbitrary program execution. The extension responds only to explicit read-request markers in new assistant messages on ChatGPT pages; it does not scan the disk or read files on its own.

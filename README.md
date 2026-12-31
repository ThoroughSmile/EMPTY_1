# EMPTY1 Local Development Tools

A Windows companion and Firefox/Chromium extension that let ChatGPT read and modify files, search project code, run programs, build and test projects, and inspect or stop background processes on the PC running the browser.

## The downloadable repository ZIP contains the program

Download the repository using **Code → Download ZIP** from the `main` branch. The compiled, self-contained Windows application is included in:

`dist/EMPTY1-Local-Access/`

The folder contains `EMPTY1.Reader.exe` and all required runtime files, plus an `Extension` subfolder. You do not need a separate Actions artifact or a second download.

## How it works

When this browser extension is active in ChatGPT, ChatGPT can issue a local development-tool request in the same conversation. The extension forwards the structured request to the Windows companion, then returns the actual result to the conversation.

The original read marker remains supported:

    [[EMPTY1_READ D:\AI\project\README.md]]

Development operations use a JSON marker:

    [[EMPTY1_TOOL {"action":"read","path":"D:\\AI\\project\\README.md"}]]

Only a marker in a new assistant response after a user-submitted message is eligible to run. Existing conversation messages are ignored on page load and refresh. Results are returned automatically as a new message so ChatGPT can continue a multi-step task.

## Development tools

The native service supports these operations:

| Action | Purpose |
|---|---|
| read | Read a text file, optionally by line range |
| list | List files and directories |
| search | Search text within files |
| write / create / update | Create or update a file; overwrite must be explicitly enabled for an existing file |
| replace / edit / patch | Replace exact text in a file |
| copy / move | Copy or move files and directories |
| delete / mkdir | Delete files or create directories |
| run / build / test / debug | Run a program and capture output, errors, exit code, and timeout |
| start | Start a background process and receive a jobId |
| status / output / stop | Inspect, retrieve output from, or stop a background process |

Program execution takes an executable or command in fileName, a separate arguments array, and an optional absolute workingDirectory. A foreground run returns standard output, standard error, and the exit code. A background start returns a jobId for later status, output, and stop requests. The debug action uses the same captured execution path so compiler and runtime errors are returned to ChatGPT.

File paths are absolute and are not restricted to a selected folder by default. The Windows account's existing permissions still apply.

## Optional workspace restriction and administrative access

The Windows companion includes an Advanced setting to restrict operations to a selected project folder. It is disabled by default. When enabled, operations targeting that folder can proceed without an EMPTY1 permission prompt; operations outside it require one-time approval.

An operation can request administrative execution with runAsAdmin: true. Within an enabled restricted workspace, EMPTY1 does not show an additional permission prompt. Windows may still show its own UAC elevation dialog unless EMPTY1 is already running elevated. Outside the selected workspace, an additional one-time EMPTY1 permission is required.

The workspace restriction checks the explicit paths in a tool request. It is not a Windows security sandbox for arbitrary programs launched by the run tool; a launched program runs with the permissions of the EMPTY1 process.

## Install in Firefox

1. Download **Code → Download ZIP** from `main` and extract it.
2. Open `dist/EMPTY1-Local-Access/` and run `EMPTY1.Reader.exe`.
3. Click **Install / Update**. A Windows folder picker opens. Choose the parent folder where you want EMPTY1 installed; the program creates an `EMPTY1-LocalAccess` folder inside it. No drive or destination is preselected on a first install. The selected location is remembered for later updates.
4. After installation, EMPTY1 places the complete native-host executable and its required .NET runtime files together in the selected `EMPTY1-LocalAccess\Runtime` folder. The Firefox extension is in the sibling `Extension` folder. File Explorer opens the `Extension` folder. In Firefox, open `about:debugging`, choose **This Firefox**, then **Load Temporary Add-on**.
5. In Firefox's file picker, select `manifest.json` from the Extension folder that File Explorer opened.
6. Reload the ChatGPT tab.

Firefox temporary add-ons remain installed only until Firefox restarts. For permanent installation, the add-on must be signed by Mozilla and installed as a signed XPI. The extension has a fixed Gecko ID so native messaging remains matched to the helper.

## Chrome and Edge

The program also registers native messaging for Chrome and Edge. In either browser, open the extensions page, enable Developer mode, choose **Load unpacked**, and browse to the `Extension` folder inside the installation location you selected.

The included program is self-contained and requires no separate Python or .NET installation. No terminal commands are required.

## Remove

Run `EMPTY1.Reader.exe` from the extracted downloaded package and click **Uninstall**, then remove EMPTY1 Local Development Tools from the browser's extensions page (or `about:debugging` in Firefox). The copy under the installed `Runtime` folder is used by Firefox as the background native host; use the downloaded package to manage or uninstall EMPTY1. Uninstall removes EMPTY1's known files and its dedicated `Runtime` folder, leaving other files in the selected parent folder untouched.

## Security

Only the fixed add-on ID embedded in the extension manifest is authorized to connect to the native host. Tool requests are accepted from ChatGPT pages and are processed by the Windows companion under the current Windows account's permissions. The extension only executes a tool marker in a new assistant response after a user-submitted message; old conversation messages are ignored on load and refresh.

Operations are unrestricted by default. The optional Advanced workspace restriction limits explicit file and working-directory paths to a selected project folder and asks before operations outside it. This is an application-level path policy, not an operating-system sandbox for programs launched by the run tool. Administrative requests outside an enabled workspace require one-time EMPTY1 approval; Windows may also display its standard UAC dialog.

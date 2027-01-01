# EMPTY1 Local Development Tools

EMPTY1 consists of a self-contained Windows companion and separate Firefox and Chromium browser extensions. It lets ChatGPT read and modify files, search project code, run programs, build and test projects, and inspect or stop background processes on the PC running the browser.

## Download

Download Code → Download ZIP from the main branch. The compiled Windows application is included in:

    dist/EMPTY1-Local-Access/

No separate Actions artifact or second download is required.

## Required GPT instructions

EMPTY1 is a browser response-marker bridge, not a native ChatGPT tool registration. The extension cannot change the model's instructions. Before using EMPTY1 with a custom GPT, open `GPT-INSTRUCTIONS.md`, copy its contents into that GPT's **Configure → Instructions** field, and save the GPT. Without this step, the assistant may never emit a marker and EMPTY1 will correctly ignore ordinary replies. The same instructions are included in the packaged download as `GPT-INSTRUCTIONS.txt`.

## How it works

The browser extension detects a complete EMPTY1 request marker in a new assistant response, forwards the structured request to the Windows native host, then returns the actual result as a new ChatGPT message. It supports both the legacy message-role DOM and the newer Chat / Work conversation DOM. Automated fixtures cover both layouts; a health notification alone does not prove end-to-end model-to-result execution.

Original read marker:

    [[EMPTY1_READ D:\AI\project\README.md]]

Structured development-tool marker:

    [[EMPTY1_TOOL {"action":"read","path":"D:\\AI\\project\\README.md"}]]

Existing conversation history is baselined and ignored. When ChatGPT loads, the extension performs a native-host health check and briefly displays its connection state as a transient notification; it does not keep a fixed overlay on the chat. A successful check confirms the extension, browser native messaging, Windows registry registration, and native executable are communicating.

## Supported actions

| Action | Purpose |
|---|---|
| ping | Verify the native host connection |
| read | Read text files, optionally by line range |
| list | List files and directories |
| search | Search text within files |
| write / create / update | Create or update files; overwrite must be explicit |
| replace / edit / patch | Replace exact text |
| copy / move | Copy or move files and directories |
| delete / mkdir | Delete files or create directories |
| run / build / test / debug | Run a program and capture output, errors, exit code, and timeout |
| start | Start a detached background process and return a jobId |
| status / output / stop | Inspect, retrieve output from, or stop a background process |

Program execution accepts an executable in fileName, a separate arguments array, and an optional absolute workingDirectory. Background jobs first attempt to break away from the browser's native-host process job. If Windows denies breakaway, EMPTY1 launches the supervisor through the Windows Task Scheduler under the current signed-in account, so the job is independent of the one-shot native host. The worker records status and bounded stdout/stderr logs; use `status`, `output`, and `stop` with the returned `jobId`.

File paths are absolute and unrestricted by default under the current Windows account's permissions.

## Compact results and diagnostics

Small operation results remain inline. Large responses are stored in local browser extension storage and returned with a short `resultId` and preview. Retrieve a selected section with:

    [[EMPTY1_TOOL {"action":"fetch_result","resultId":"R-...","field":"content","offset":0,"length":8000}]]

Supported fields are `content`, `stdout`, `stderr`, and `json`; each retrieval is limited to 10,000 characters. EMPTY1 retains up to 20 results within a bounded cache budget; older entries may be evicted.

The extension retains up to 500 local diagnostic events. Retrieve recent events with:

    [[EMPTY1_TOOL {"action":"diagnostics","limit":20}]]

Diagnostics include request timing, submission matching, native-host transport, and result-bubble confirmation. They retain limited DOM attributes and paths for troubleshooting, but do not store file contents or full command output.

## Optional workspace restriction and administrative access

The Windows companion includes an Advanced setting to restrict operations to a selected project folder. It is disabled by default. When enabled, operations targeting that folder can proceed without an EMPTY1 permission prompt; operations outside it request permission.

An operation can request administrative execution with runAsAdmin: true. Windows may display its standard UAC dialog. The optional folder restriction is an application-level path policy, not an operating-system sandbox for programs launched by the run tool.

## Install in Firefox

1. Download Code → Download ZIP from main and extract it.
2. Open dist/EMPTY1-Local-Access/ and run EMPTY1.Reader.exe.
3. Select Install / Update. Choose the parent folder where EMPTY1 should be installed. The program creates EMPTY1-LocalAccess inside the selected folder.
4. File Explorer opens the installed Extension folder. In Firefox, open about:debugging, choose This Firefox, then Load Temporary Add-on.
5. Select manifest.json from the root of the installed Extension folder.
6. Refresh ChatGPT. A brief EMPTY1 notification should report that the Windows native host is connected.

Firefox temporary add-ons are removed after Firefox restarts. Reload the temporary add-on after restarting Firefox.

## Install in Chrome or Edge

1. Run EMPTY1.Reader.exe from the extracted package and select Install / Update.
2. Open the installed Extension\chromium folder.
3. In Chrome or Edge, open the extensions page, enable Developer mode, and choose Load unpacked.
4. Select the chromium extension folder, then refresh ChatGPT.

Firefox and Chromium use separate Manifest V3 background configurations. The installer derives the allowed Chromium native-host origin from the public key embedded in the Chromium manifest rather than relying on a separately maintained ID.

## Verify or remove

Run EMPTY1.Reader.exe from the extracted package. Verify installation checks the installed files, browser manifests, and Firefox, Chrome, and Edge native-host registry entries, then launches the installed Windows host with a real Firefox-style native-messaging ping. This verifies the installed executable and message framing; refresh ChatGPT to verify the live browser-extension connection. Uninstall removes EMPTY1's registered browser hosts and its dedicated installation files.

## Security and diagnostics

The fixed Firefox add-on ID and fixed Chromium public key authorize their respective native hosts. The extension accepts tool requests only from HTTPS ChatGPT tabs. Tool operations execute under the current Windows account's permissions.

When ChatGPT loads, a transient status notification verifies the browser-to-Windows native-messaging ping. It does not verify model instructions, live-turn matching, tool execution, or result delivery. If the extension reports that the native host failed, use Install / Update and Verify installation in the Windows companion. If no notification appears, the browser may not have injected the extension into the ChatGPT tab.

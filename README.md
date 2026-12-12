# Server Update Manager

A GUI tool for Windows administrators. Over WinRM it shows which devices have updates waiting in Software Center (Configuration Manager), detects IIS servers, installs updates without a restart, checks pending restarts, and restarts servers — in parallel or one by one, with per-server locking so multiple jobs can run at the same time.

> **Fast IIS vulnerability remediation:** With built-in **IIS detection (`W3SVC`)**, concurrent per-server jobs, and immediate Software Center update installation, this tool is ideal for quickly identifying IIS servers and rolling out urgent patches such as **IIS2Bleed (CVE-2026-145705)** and **NemesIIS (CVE-2026-142748)** across your environment.

## Features

- **Sign-in** with a domain account you type in. The password stays in memory only (`SecureString`) and is never saved.
- **AD browser**: searches enabled computer accounts via LDAP (no RSAT needed), with a **Type** selector for **Servers**, **Windows 10 / 11**, or **All devices**, plus filters by name, OS, and inactivity.
- **Custom server groups** (stored locally in `%APPDATA%\ServerUpdateManager\groups.json`), with import, export, and remove-from-group. Selecting several groups runs actions on all their servers.
- **Collapsible Groups sidebar**: use **Hide groups / Show groups** to collapse the sidebar and use the full window width for the servers table.
- **Per-server locking & concurrent jobs**: running a job on one or more servers locks only those servers, so you can immediately start other jobs on the remaining servers in the same group. **Cancel job** cancels only selected busy servers, or all running jobs when none are selected.
- **IIS detection**: optional **Detect IIS** checkbox checks whether IIS (`W3SVC`) is installed and running during *Check status*, shown in the **IIS** column, server detail window, and CSV export — ideal for prioritizing emergency IIS patching (e.g., **IIS2Bleed – CVE-2026-145705** and **NemesIIS – CVE-2026-142748**).
- **Actions** on the selected servers, or on all available (non-busy) servers of the selected groups:
  - *Check status*: OS, last boot, optional IIS (`W3SVC`) state, Software Center updates, pending restart.
  - *Install updates*: everything Software Center offers (`CCM_SoftwareUpdatesManager.InstallUpdates`), without a restart, with per-update progress in Server Details and automatic local fallback when WS-Man rejects embedded CIM instances.
  - *Check restart*: ConfigMgr (`DetermineIfRebootPending`), CBS, Windows Update; `PendingFileRenameOperations` is shown for information only.
  - *Restart*: `Win32ShutdownTracker` with a comment in the event log, then waits until the server is back and `CcmExec` is running.
  - *SCCM scan*: Software Updates Scan and Deployment Evaluation Cycle (`SMS_Client.TriggerSchedule`, with automatic local fallback if needed).
- **Mode**: in parallel (at most N at a time, 1–50) or one by one; optionally stop at the first error.
- **Logs** in `%LOCALAPPDATA%\ServerUpdateManager\logs\`, CSV export of the server table.
- Custom Windows 11 app icon and version shown in the window title.

### Interpreting results

**Server Details** refreshes each KB during installation. New settings default to a 10-second polling interval. Existing profiles keep their saved InstallPollSeconds. A missing update needs positive installation evidence from ConfigMgr before SUM counts it as installed. If the last outstanding update disappears without confirmation, SUM keeps the server locked for up to three additional polling intervals within the monitoring timeout. Monitoring resumes if the update reappears. Review unverified IDs in the job message. A timeout ends monitoring only. Check status before restarting.

**Check restart** includes individual Software Center restart requests and rechecks CVE-2026-105519 when enabled. Completed updates and those awaiting a restart are excluded from the outstanding update count.

**Select pending restart** disables Restart if the selection is empty. Run Check restart and repeat the selection, or select the intended servers manually.

**Patch checks** show Unknown if the known KB list or restart timing cannot establish the result. A date without a time cannot establish the order of installation and reboot on the same day. Run a full Check status after a failed scan.

**AD browser** caches results separately for each domain and account. A canceled query cannot overwrite the active results.

## Download

`ServerUpdateManager.exe` and `Sign-Tool.ps1` are in [Releases](https://github.com/JW-0042/server-update-manager/releases/latest) and can be downloaded without a GitHub account. The release build is unsigned; sign it as described under Signing.

To publish a new release: on GitHub open Releases → *Draft a new release* → new tag such as `v0.4.2` on `main` → *Publish release*. The build stamps the tag's version into the .exe and attaches the .exe and `Sign-Tool.ps1` within a few minutes. Pushing a `v*` tag from the command line works too.

## How it works

One self-contained .exe (.NET 10, WPF). It talks to servers through CIM over WinRM (WS-Man), directly to the ConfigMgr client's WMI classes in `ROOT\ccm\ClientSDK` and `ROOT\ccm`. When WS-Man rejects embedded CIM instances on `InstallUpdates` or `TriggerSchedule`, it falls back to invoking the CIM method locally on the target server via `Win32_Process.Create` (Windows PowerShell 5.1 is enough). The fallback records the method result in a temporary volatile key under HKLM\SOFTWARE\SUM-{GUID} on the target. SUM reads it through StdRegProv and requests cleanup. A missing result or a timeout is reported as a failure.

WinRM: HTTPS (5986) first; if the listener is missing or the port does not answer, HTTP (5985) with Kerberos encryption. A certificate or sign-in error does not fall back to HTTP; it is shown instead.

## Requirements

| Where | What |
| --- | --- |
| Admin PC | Windows 10/11 or Server 2016+, x64, domain-joined. Nothing to install. |
| Servers | WinRM listener (HTTPS and/or HTTP), ConfigMgr client, firewall open from the admin PC. |
| Account | Local administrator on the servers; a normal domain account is enough to read AD. |
| Names | Servers are addressed by FQDN (Kerberos). |

On first start the .exe unpacks itself to `%TEMP%\.net\ServerUpdateManager\` (the CIM library is native code and cannot be loaded straight from the bundle). Later starts are fast.

## Build

GitHub Actions (`.github/workflows/build.yml`) builds on `windows-latest`: tests, `dotnet publish`, and an artifact `ServerUpdateManager-<commit>` with the .exe, `Sign-Tool.ps1` and this README.

Locally (Windows, or Linux with the .NET 10 SDK):

```
dotnet test tests/ServerUpdateManager.Tests
dotnet publish src/ServerUpdateManager.App -c Release -o publish
```

The version comes from `<Version>` in `Directory.Build.props`; a release build overrides it with the tag (`v0.4.2` → `0.4.2`).

## Signing

On the PC with the code-signing certificate, put `Sign-Tool.ps1` next to `ServerUpdateManager.exe` and run:

```
powershell -ExecutionPolicy Bypass -File .\Sign-Tool.ps1
```

The script finds valid code-signing certificates (CurrentUser\My, LocalMachine\My), lets you choose when there are several, signs with SHA256 and a timestamp, and verifies the signature. It uses only the built-in PowerShell 5.1.

## Layout

| Folder | Contents |
| --- | --- |
| `src/ServerUpdateManager.Core` | CIM remoting, AD search, install and restart workflows, job runner, per-server locks, storage |
| `src/ServerUpdateManager.App` | WPF GUI (MVVM, CommunityToolkit.Mvvm), app icon |
| `tests/ServerUpdateManager.Tests` | Unit tests for the job runner, locks, workflows, storage and LDAP filters (no real servers) |
| `tools/Sign-Tool.ps1` | Signs the .exe on another PC |

## License

This project is **open-source** under the [MIT License](LICENSE). You are free to use, modify, and fork it, **provided that you keep the copyright notice and include clear attribution to the original author (Jozef / JW-0042) in any forks or redistributions**.

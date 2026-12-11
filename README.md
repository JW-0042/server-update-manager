# Server Update Manager

A GUI tool for Windows administrators. Over WinRM it shows which servers have updates waiting in Software Center (Configuration Manager), installs them without a restart, shows which servers have a pending restart, and restarts them, in parallel or one by one.

## Features

- **Sign-in** with a domain account you type in. The password stays in memory only and is never saved.
- **AD browser**: finds enabled computer accounts with a server OS (LDAP, no RSAT needed), filters by name, OS and inactivity.
- **Custom server groups** (stored locally in `%APPDATA%\ServerUpdateManager\groups.json`), with import and export. Selecting several groups runs actions on all their servers.
- **Actions** on the selected servers, or on all servers of the selected groups:
  - *Check status*: OS, last boot, Software Center updates, pending restart.
  - *Install updates*: everything Software Center offers (`CCM_SoftwareUpdatesManager.InstallUpdates`), without a restart, with progress.
  - *Check restart*: ConfigMgr (`DetermineIfRebootPending`), CBS, Windows Update; PendingFileRenameOperations is shown for information only.
  - *Restart*: `Win32ShutdownTracker` with a comment in the event log, then waits until the server is back and CcmExec is running.
  - *SCCM scan*: Software Updates Scan and Deployment Evaluation Cycle.
- **Mode**: in parallel (at most N at a time) or one by one; optionally stop at the first error; cancel a running job.
- **Logs** in `%LOCALAPPDATA%\ServerUpdateManager\logs\`, CSV export of the server table.
- The version is shown in the window title.

## Download

`ServerUpdateManager.exe` and `Sign-Tool.ps1` are in [Releases](https://github.com/JW-0042/server-update-manager/releases/latest) and can be downloaded without a GitHub account. The release build is unsigned; sign it as described under Signing.

To publish a new release: on GitHub open Releases → *Draft a new release* → new tag such as `v0.2.0` on `main` → *Publish release*. The build stamps the tag's version into the .exe and attaches the .exe and `Sign-Tool.ps1` within a few minutes. Pushing a `v*` tag from the command line works too.

## How it works

One self-contained .exe (.NET 10, WPF). It talks to servers through CIM over WinRM (WS-Man), directly to the ConfigMgr client's WMI classes in `ROOT\ccm\ClientSDK`. No script runs on the servers, so PowerShell 5.1 and a running WinRM service are enough.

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

The version comes from `<Version>` in `Directory.Build.props`; a release build overrides it with the tag (`v0.2.0` → `0.2.0`).

## Signing

On the PC with the code-signing certificate, put `Sign-Tool.ps1` next to `ServerUpdateManager.exe` and run:

```
powershell -ExecutionPolicy Bypass -File .\Sign-Tool.ps1
```

The script finds valid code-signing certificates (CurrentUser\My, LocalMachine\My), lets you choose when there are several, signs with SHA256 and a timestamp, and verifies the signature. It uses only the built-in PowerShell 5.1.

## Layout

| Folder | Contents |
| --- | --- |
| `src/ServerUpdateManager.Core` | CIM remoting, AD search, install and restart workflows, job runner, storage |
| `src/ServerUpdateManager.App` | WPF GUI (MVVM, CommunityToolkit.Mvvm) |
| `tests/ServerUpdateManager.Tests` | Unit tests for the job runner, workflows and LDAP filter (no real servers) |
| `tools/Sign-Tool.ps1` | Signs the .exe on another PC |

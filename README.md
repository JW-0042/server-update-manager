# Server Update Manager (SUM)

**Patch day for Windows servers, from one window.** SUM is a small desktop tool for Windows administrators. It shows which servers are waiting for updates in Software Center (Microsoft Configuration Manager / SCCM), installs those updates right away without restarting the servers, tells you which servers need a restart and why, and then restarts them in a controlled way, one by one or several at a time.

![Server Update Manager main window](docs/images/02-main-window.png)

*The main window after **Check status** on a group of six web servers (demo data). Green rows are done, orange rows need attention, red rows could not be checked.*

📘 **[Read the User Guide](docs/SUM-User-Guide.md)** for a step-by-step walkthrough with screenshots ([PDF version](docs/SUM-User-Guide.pdf)).

---

## Why use it

- **No more remote desktop marathons.** You don't have to sign in to every server, open Software Center and click *Install*. SUM does it for a whole group at once over WinRM.
- **Install now, restart when *you* decide.** Updates are installed immediately, even outside maintenance windows, but SUM never restarts a server on its own. Restarts are a separate, deliberate step.
- **See everything at a glance.** One table shows each server's OS, waiting updates, last installed update, pending restart (and the reason), last boot, uptime and the result of the last job. Rows are coloured green, orange or red.
- **Restarts you can trust.** SUM restarts a server, waits until it is really back (new boot time, ConfigMgr client running, update scan finished) and only then moves on to the next one, so a cluster or a web farm never loses more than one node at a time.
- **Ready for patch emergencies.** Built-in IIS detection and one-click compliance checks for the December 2026 IIS and Windows vulnerabilities (IIS2Bleed CVE-2026-145705, NemesIIS CVE-2026-142748, CVE-2026-105519) show which servers are still exposed.
- **Several jobs at the same time.** Each server is locked only while it is busy, so you can install on some servers while you check or restart others in the same group.
- **Nothing to install, nothing left behind.** One `.exe` on your admin PC. No agent on the servers, no RSAT, no PowerShell modules. Your password stays in memory only.
- **Audit trail included.** Every action is written to a daily log, and the table can be exported to CSV for change records.

## What it can do

| Area | Features |
| --- | --- |
| **Find servers** | AD browser that searches enabled computer accounts over LDAP (no RSAT): *Servers*, *Windows 10 / 11* or *All devices*, optional OU, filters by name, OS and inactivity. Import a TXT list of server names and match it against AD. |
| **Organise** | Your own server groups (stored locally, nothing changes in AD): create, rename, delete, add servers by FQDN, import and export as JSON. Select several groups to work on all their servers together. |
| **Check status** | OS and build, WinRM transport (HTTPS/HTTP), server local time and time zone, IIS (`W3SVC`) state, Software Center updates, last installed update and the last five updates, pending restart with reasons, last boot and uptime, optional CVE patch checks. |
| **Install updates** | Installs everything Software Center offers (`CCM_SoftwareUpdatesManager.InstallUpdates`) without a restart, with live per-update progress in *Server details*. |
| **Check restart** | Pending restart from ConfigMgr, Software Center updates, CBS and Windows Update (`PendingFileRenameOperations` shown for information only). |
| **Restart** | Planned restart with a comment in the server's event log (`Win32ShutdownTracker`), then waits until the server is back, the ConfigMgr client is running and an update scan has finished. |
| **SCCM scan** | Triggers the Software Updates Scan and Deployment Evaluation cycles. |
| **Run safely** | In parallel (1–50 at a time) or one by one, optional *Stop at first error*, per-server locking, cancel selected or all jobs. |
| **Report** | Live job summary and log, daily log files, CSV export, copy a cell, a server name or a whole row. Show or hide table columns (remembered between runs). |

## Download

Get `ServerUpdateManager.exe` and `Sign-Tool.ps1` from the [latest release](https://github.com/JW-0042/server-update-manager/releases/latest). No GitHub account is needed. The release build is **unsigned**; sign it with your code-signing certificate as described under [Signing](#signing), or Windows SmartScreen may warn when you start it.

On the first start the .exe unpacks itself once to `%TEMP%\.net\ServerUpdateManager\` (the CIM library contains native code). Later starts are fast.

## Quick start

1. Start `ServerUpdateManager.exe` and sign in with a domain account that is a local administrator on your servers.
2. Click **AD browser…**, search for your servers and add them to a new group (or create a group and paste FQDNs with **+ Servers**).
3. Select the group and click **Check status**.
4. Click **Install updates**. SUM installs everything Software Center offers, without restarting.
5. Click **Select pending restart**, choose **One by one**, and click **Restart**.
6. Click **Export CSV** if you need a record of the result.

The [User Guide](docs/SUM-User-Guide.md) explains each step, every column and what to do when something goes wrong.

## Requirements

| Where | What |
| --- | --- |
| Admin PC | Windows 10/11 or Windows Server 2016+, x64, domain-joined. Nothing to install. |
| Servers | WinRM listener (HTTPS and/or HTTP), Configuration Manager client, firewall open from the admin PC. Windows PowerShell 5.1 is enough. |
| Account | Local administrator on the servers. A normal domain account is enough to search AD. |
| Names | Servers are addressed by FQDN (Kerberos). |

## How it works

One self-contained .exe (.NET 10, WPF). SUM talks to servers through CIM over WinRM (WS-Man), directly to the ConfigMgr client's WMI classes in `ROOT\ccm\ClientSDK` and `ROOT\ccm`.

- **WinRM:** HTTPS (default port 5986) first. If the listener is missing or the port does not answer, HTTP (default 5985) with Kerberos encryption. A certificate or sign-in error never falls back to HTTP; it is shown instead. Both ports can be changed on the sign-in screen.
- **Local fallback:** when WS-Man rejects embedded CIM instances on `InstallUpdates` or `TriggerSchedule`, SUM runs the CIM method locally on the target through `Win32_Process.Create`. The result is passed back in a temporary volatile registry key (`HKLM\SOFTWARE\SUM-{GUID}`), read through `StdRegProv` and removed. A missing result or a timeout is reported as a failure.
- **Install monitoring:** SUM polls each update until it is installed, waiting for a restart, failed or blocked (for example by a maintenance window). An update that disappears from the list counts as installed only with positive evidence from ConfigMgr; otherwise it is reported as *not verified*.
- **Patch checks:** decided from the OS build revision (UBR), the installed KBs, the .NET Framework `System.Web.dll` version and the restart state. When the evidence is not enough, the result is *Unknown* rather than a guess.

## Security and privacy

- The password is kept only in memory as a `SecureString` and is never written to disk or to a log.
- AD searches use LDAP with Kerberos/Negotiate signing and sealing.
- Settings and groups are stored per user in `%APPDATA%\ServerUpdateManager\`, logs in `%LOCALAPPDATA%\ServerUpdateManager\logs\`.

## Build

GitHub Actions (`.github/workflows/build.yml`) builds on `windows-latest`: tests, `dotnet publish`, and an artifact `ServerUpdateManager-<commit>` with the .exe, `Sign-Tool.ps1` and this README.

Locally (Windows, or Linux with the .NET 10 SDK):

```
dotnet test tests/ServerUpdateManager.Tests
dotnet publish src/ServerUpdateManager.App -c Release -o publish
```

The version comes from `<Version>` in `Directory.Build.props`; a release build overrides it with the tag (`v0.5.8` → `0.5.8`).

**To publish a release:** on GitHub open *Releases → Draft a new release*, create a new tag such as `v0.5.9` on `main`, and click *Publish release*. Within a few minutes the build stamps the version into the .exe and attaches the .exe and `Sign-Tool.ps1`. Pushing a `v*` tag from the command line works too.

### Screenshots

The images in `docs/images` are taken from the real application windows by `tools/Screenshots`, which runs the real commands (Check status, Install updates, Restart, AD search) against scripted demo servers in a fictional `corp.example.com` domain. To refresh them after a UI change, run the **screenshots** workflow from the Actions tab; it commits the new images to the branch it ran on.

## Signing

On the PC with the code-signing certificate, put `Sign-Tool.ps1` next to `ServerUpdateManager.exe` and run:

```
powershell -ExecutionPolicy Bypass -File .\Sign-Tool.ps1
```

The script finds valid code-signing certificates (CurrentUser\My, LocalMachine\My), lets you choose when there are several, signs with SHA256 and a timestamp, and verifies the signature. It uses only the built-in Windows PowerShell 5.1.

## Repository layout

| Folder | Contents |
| --- | --- |
| `src/ServerUpdateManager.Core` | CIM remoting, AD search, install and restart workflows, CVE patch checks, job runner, per-server locks, storage |
| `src/ServerUpdateManager.App` | WPF GUI (MVVM, CommunityToolkit.Mvvm), app icon |
| `tests/ServerUpdateManager.Tests` | Unit and regression tests for the job runner, locks, workflows, patch checks, storage and LDAP filters (no real servers) |
| `tools/Sign-Tool.ps1` | Signs the .exe on another PC |
| `tools/Screenshots` | Generates the User Guide screenshots from the real windows with demo data |
| `docs` | User Guide (Markdown and PDF) and screenshots |

## License

This project is **open source** under the [MIT License](LICENSE). You are free to use, modify and fork it, **provided that you keep the copyright notice and include clear attribution to the original author (Jozef / JW-0042) in any forks or redistributions**.

# Server Update Manager (SUM) — User Guide

Server Update Manager (SUM) is a Windows desktop tool for administrators to check Software Center (Configuration Manager) updates, detect IIS servers, verify patch compliance for critical CVEs, install updates without forcing immediate restarts, check pending reboots, and orchestrate restarts across servers and workstations over WinRM.

---

## 1. Prerequisites & First Launch

| Component | Requirement |
| --- | --- |
| **Admin PC** | Windows 10/11 or Windows Server 2016+, x64, domain-joined. Self-contained single `.exe` — no .NET runtime or RSAT required. |
| **Target Servers** | WinRM listener enabled (HTTPS 5986 and/or HTTP 5985), firewall open from the admin PC, ConfigMgr client (`CcmExec`) for update actions. |
| **Account** | Local administrator on target servers; any standard domain account is sufficient to browse Active Directory. |
| **Hostnames** | Use FQDNs so Kerberos authentication succeeds. |

> **First launch:** On first start, `ServerUpdateManager.exe` unpacks its native CIM library once to `%TEMP%\.net\ServerUpdateManager\`. Subsequent starts are fast.

---

## 2. Signing In

When SUM opens, enter the domain credentials used to query Active Directory and connect to target servers over WinRM:

![Sign-in dialog](images/01-login.png)

- **Domain:** DNS domain name (e.g. `corp.example.com`). Pre-filled from `USERDNSDOMAIN`.
- **User name:** Accepts `username`, `DOMAIN\username`, or `username@domain`.
- **Password:** Stored strictly in memory as a `SecureString` and cleared on exit. It is never saved to disk or written to logs.
- **WinRM options:**
  - *Try WinRM over HTTPS (5986) first* (recommended).
  - *If HTTPS fails, use HTTP (5985)* — Kerberos still encrypts the payload. Certificate and authentication errors **never** fall back to HTTP; they are shown directly.

---

## 3. Main Window, Columns & Right-Click Copy

The main window combines the collapsible **Groups** sidebar on the left, the **Servers** workspace and action/patch-check toolbars on the right, and the live **Job summary & Log** pane at the bottom:

![Main window](images/02-main-window.png)

### Key controls
- **Top bar:**
  - **Hide groups / Show groups:** Collapses the Groups sidebar so the servers table uses the full width of your display.
  - **AD browser…:** Opens the Active Directory search window.
  - **Export CSV:** Saves the current server table (including IIS status, CVE patch checks, uptime, last update date, boot time, updates, and messages) to a CSV file.
  - **Log folder:** Opens `%LOCALAPPDATA%\ServerUpdateManager\logs\` in File Explorer.
- **Groups panel (left):**
  - Groups are stored locally in `%APPDATA%\ServerUpdateManager\groups.json` (nothing changes in AD).
  - Use **New**, **Rename**, **Delete**, **+ Servers** (paste FQDNs separated by commas, spaces, or newlines), **Import**, and **Export**.
  - Hold `Ctrl` or `Shift` to select multiple groups and act on all their servers together.
  - Use **Remove from group** in the server toolbar to remove selected servers from a single selected group.
- **Server table columns:**
  - Shows **Server**, **WinRM**, **OS**, **IIS**, optional CVE compliance columns (**IIS2Bleed**, **NemesIIS**, **CVE-2026-105519**), **Updates**, **Last update** (most recent installed update date), **Pending restart**, **Last boot**, **Uptime** (sortable duration, e.g. `21d 20h 23m`), **Job**, **Progress**, and **Message**.
- **Right-click context menu:**
  - Right-click any cell in the server table to **Copy cell**, **Copy server name**, **Copy row** (tab-separated), or open **Server details…**.

---

## 4. Finding Devices with the AD Browser

Click **AD browser…** to discover computers in Active Directory without RSAT:

![AD browser](images/03-ad-browser.png)

1. **Search in (OU):** Leave blank to search the whole domain, type an OU distinguished name manually (e.g. `OU=Servers,DC=corp,DC=example,DC=com`), or click **Load OUs** to populate the dropdown on demand with all OUs containing matching devices.
2. **Type:** Choose which enabled computer accounts to search and display:
   - **Servers** — computers whose OS contains `Server`.
   - **Windows 10 / 11** — Windows 10 and Windows 11 workstations.
   - **All devices** — all enabled computer accounts.
3. Click **Search AD** (click **Cancel** anytime to stop a running AD query). Results are cached locally so filtering is instant.
4. Narrow results locally with **Name** (substring or wildcard like `sql*`), **OS** (e.g. `2022`), and **Hide inactive** (90+ days without logon).
5. Right-click any cell in the results table to **Copy cell**, **Copy DNS name**, or **Copy row**.
6. Select rows (`Ctrl` / `Shift`) and click **Add selected** (into the chosen **Group**) or **New group from selection…**.

---

## 5. Running Actions, Patch Checks & Per-Server Concurrent Jobs

### Target selection & per-server locking
- **With rows selected:** Actions apply only to the selected servers.
- **With no rows selected:** Actions apply to all available servers shown in the grid.
- **Per-server locking:** Starting a job locks **only the servers in that job**. You can immediately start other jobs on the remaining servers in the same group. Each server unlocks as soon as it finishes, and busy servers are skipped automatically when starting a new action.

### Available actions
| Action | What it does |
| --- | --- |
| **Check status** | Queries OS version, last boot, uptime, last 5 installed updates & latest update date, ConfigMgr updates, pending reboot status, optional IIS (`W3SVC`) status, and selected CVE patch checks. |
| **Install updates** | Installs all updates offered in Software Center immediately, even outside maintenance windows, **without restarting**. Displays live percentage progress. |
| **Check restart** | Checks pending reboot flags from ConfigMgr, CBS, and Windows Update. `PendingFileRenameOperations` is shown in details for information only. |
| **Restart** | Triggers a planned forced restart (`Win32ShutdownTracker`) with an audit comment, then waits until `LastBootUpTime` advances and `CcmExec` is `Running`. |
| **SCCM scan** | Triggers Software Updates Scan (`0113`) and Deployment Evaluation (`0108`) cycles. Wait a few minutes, then run **Check status**. |
| **Cancel job** | Cancels **only the selected busy servers**, or **all** running jobs when no busy servers are selected. |

### Patch checks & execution options
- **Patch checks:** Check any of the following to display a dedicated **Yes / No** compliance column during **Check status**:
  - **IIS2Bleed (CVE-2026-145705):** Checks for the Dec 8, 2026 Windows cumulative update (or superseding Dec 10 OOB update).
  - **NemesIIS (CVE-2026-142748):** Checks for the Dec 8, 2026 .NET Framework cumulative update.
  - **CVE-2026-105519:** Checks for the Dec 10, 2026 out-of-band Windows update **and** a completed restart (Hotpatch-aware). Shows `No` until the server has rebooted.
- **In parallel, at most N (1–50):** Runs up to `N` servers at once. **One by one:** Runs sequentially (recommended for clusters and HA farms).
- **Stop at first error:** Skips remaining queued servers in the job if any server fails.
- **Detect IIS:** Checks the `W3SVC` service during **Check status** and populates the **IIS** column (`No`, `Yes (Running)`, `Yes (Stopped)`).
- **Select pending restart:** Selects all rows currently waiting for a reboot.
- **Row colors:** **Green** = Ok, **Orange** = Attention (updates available or restart pending), **Red** = Error.

---

## 6. Inspecting a Server (Server Details)

Double-click any server row (or right-click → **Server details…**) to open **Server Details**, showing OS/WinRM/IIS/boot info, pending reboot reason badges, ConfigMgr reboot deadline, all pending **Software Center updates**, and the **Last 5 installed updates** with their installation dates:

![Server details](images/04-server-detail.png)

---

## 7. Playbook: Rapid IIS & CVE Remediation

Recommended workflow to quickly locate IIS servers and verify/remediate **IIS2Bleed (CVE-2026-145705)**, **NemesIIS (CVE-2026-142748)**, and **CVE-2026-105519**:

1. **Discover:** Open **AD browser…**, click **Load OUs** to pick an OU (or search the whole domain), set **Type** to `Servers`, click **Search AD**, and add your servers to a group.
2. **Detect IIS & check compliance:** Check **Detect IIS** and all three **Patch checks**, then run **Check status** in parallel (e.g. 10–20 at a time).
3. **Prioritize unpatched IIS servers:** Sort by **IIS** or any CVE column (`No`) to immediately see which IIS servers are still unpatched. Run **SCCM scan** first if deployments were just released.
4. **Install without reboot:** Select unpatched servers and click **Install updates** in parallel. Because SUM locks per server, you can run separate jobs on remaining servers at the same time.
5. **Controlled restarts:** Click **Select pending restart**, switch to **One by one** with **Stop at first error**, and click **Restart**.
6. **Verify & export:** SUM refreshes each server automatically once online (verifying `CVE-2026-105519` flips to `Yes` after reboot). Click **Export CSV** for an audit report.

---

## 8. Files, Logs & Troubleshooting

| Path | Purpose |
| --- | --- |
| `%APPDATA%\ServerUpdateManager\groups.json` | Saved server groups. |
| `%APPDATA%\ServerUpdateManager\settings.json` | Saved UI options and timeouts (`ConnectTimeoutSeconds`, `InstallTimeoutMinutes`, `RebootTimeoutMinutes`, `HideInactiveDays`). |
| `%LOCALAPPDATA%\ServerUpdateManager\logs\YYYY-MM-DD.log` | Daily tab-separated audit log. |

| Error / Symptom | Likely Cause & Resolution |
| --- | --- |
| `Unreachable over HTTPS and HTTP` | WinRM service is stopped or firewall blocks ports 5986/5985. Run `winrm quickconfig` and verify firewall rules. |
| Certificate or `AccessDenied` (`0x80070005`) | Untrusted HTTPS certificate or account is not a local administrator on the target server. |
| `ConfigMgr client (CcmExec) is not installed / Stopped` | SCCM client is missing or stopped. Start `CcmExec` before running update or scan actions. |
| `Waiting for maintenance window` | ConfigMgr blocked installation due to a maintenance window or user session. Inspect in Server Details. |
| Restart times out | Server took longer than `RebootTimeoutMinutes` (default 20 min) or `CcmExec` did not start. |

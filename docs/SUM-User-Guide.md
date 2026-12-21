# Server Update Manager (SUM): User Guide

*For version 0.5.8. All screenshots were taken from the real application, connected to a demo environment with fictional servers in the `corp.example.com` domain.*

---

## Contents

1. [What SUM does for you](#1-what-sum-does-for-you)
2. [Before you start](#2-before-you-start)
3. [Signing in](#3-signing-in)
4. [A quick tour of the main window](#4-a-quick-tour-of-the-main-window)
5. [Building your server lists](#5-building-your-server-lists)
6. [Patch day, step by step](#6-patch-day-step-by-step)
7. [Emergency playbook: finding and fixing vulnerable IIS servers](#7-emergency-playbook-finding-and-fixing-vulnerable-iis-servers)
8. [Good to know](#8-good-to-know)
9. [Troubleshooting](#9-troubleshooting)
10. [Files and settings](#10-files-and-settings)

---

## 1. What SUM does for you

Patching Windows servers with Configuration Manager (SCCM) usually means one of two things: you wait for maintenance windows and hope everything installed, or you connect to each server, open Software Center, click *Install*, wait, check whether it needs a restart, restart it, and wait again until it is back. With twenty servers that is an afternoon.

Server Update Manager (SUM) does the same work from one window, for many servers at once:

| Instead of… | SUM lets you… |
| --- | --- |
| Signing in to every server over remote desktop | See all servers of a group in one table, with their updates, restart state and uptime |
| Clicking *Install* in Software Center on each server | Install everything Software Center offers on all selected servers with one click |
| Guessing which servers still need a restart | Get a clear *Pending restart* column with the reason (ConfigMgr, CBS, Windows Update…) |
| Restarting servers and pinging them until they answer | Restart them one by one; SUM waits until each server is fully back before it moves on |
| Building reports by hand | Export the table to CSV and keep the daily log as an audit trail |

A few things SUM deliberately **does not** do:

- It **never restarts a server on its own.** Installing and restarting are two separate steps, and you decide when the restart happens.
- It **does not install anything on the servers.** It uses WinRM and the ConfigMgr client that is already there.
- It **does not store your password.** The password lives only in memory while SUM is open.

---

## 2. Before you start

| You need | Details |
| --- | --- |
| **An admin PC** | Windows 10/11 or Windows Server 2016 or newer, 64-bit, joined to the domain. Nothing needs to be installed: SUM is a single `.exe`. |
| **WinRM on the servers** | A WinRM listener over HTTPS (port 5986) and/or HTTP (port 5985), and the firewall open from your admin PC. Windows PowerShell 5.1 on the server is enough. |
| **The ConfigMgr client** | Installed and running on the servers (`CcmExec` service) for everything related to updates. |
| **The right account** | A domain account that is a **local administrator** on the servers. Any domain account can search Active Directory. |
| **Server names as FQDNs** | For example `web01.corp.example.com`, so Kerberos authentication works. |

**Getting SUM:** download `ServerUpdateManager.exe` from the [latest release](https://github.com/JW-0042/server-update-manager/releases/latest). The release is unsigned. If your organisation requires signed tools, sign it with `Sign-Tool.ps1` (see the README).

**First start:** the first time you run it, SUM unpacks a few files to `%TEMP%\.net\ServerUpdateManager\`. This takes a few seconds once; later starts are fast.

---

## 3. Signing in

When SUM starts, it asks for the account it should use, both for Active Directory and for connecting to your servers.

![Sign-in window](images/01-sign-in.png)

- **Domain:** the DNS name of your domain, for example `corp.example.com`. SUM fills it in for you.
- **User name:** `adm.ops`, `CORP\adm.ops` and `adm.ops@corp.example.com` all work.
- **Password:** kept only in memory and cleared when you close SUM. It is never saved to disk or written to a log.
- **Try WinRM over HTTPS first:** recommended. The connection is encrypted with the server's certificate.
- **If HTTPS fails, fall back to HTTP:** if a server has no HTTPS listener, SUM uses HTTP. Kerberos still encrypts the traffic. A certificate or sign-in problem **never** falls back to HTTP; you see the error instead, so you don't hide a real problem.
- **HTTPS port / HTTP port:** change these only if your servers use non-standard WinRM ports.

Click **Sign in**. SUM checks the account against Active Directory and opens the main window. The domain, user name and WinRM options are remembered for next time; the password is not.

---

## 4. A quick tour of the main window

![Main window after Check status](images/02-main-window.png)

The window has five areas:

1. **Top bar**
   - **Hide groups / Show groups** collapses the group list when you need more room for the table.
   - **Columns ▾** lets you hide columns you don't need. The button shows how many are hidden (here the *Time zone* column), and SUM remembers your choice. You can also right-click a column header to hide it.
   - **AD browser…** finds servers in Active Directory (see [section 5](#5-building-your-server-lists)).
   - **Export CSV** saves the table, for example for a change record.
   - **Log folder** opens the folder with SUM's daily log files.
2. **Groups (left).** Your own lists of servers. Click a group to show its servers; hold `Ctrl` or `Shift` to show several groups together.
3. **Actions and options (top right).** The buttons that do the work, how many servers run at once, and which checks to include. The grey line below them always tells you what the next action will target, for example *Target: all servers shown (6)*.
4. **Server table.** One row per server.
5. **Job summary and log (bottom).** What is running right now and a live log of every step.

### Row colours

| Colour | Meaning |
| --- | --- |
| 🟩 **Green** | All good: no waiting updates, no pending restart, the selected patch checks passed. |
| 🟧 **Orange** | Needs attention: updates are waiting, a restart is pending, or a patch check says *No*. |
| 🟥 **Red** | SUM could not finish the job on this server. The *Message* column says why. |
| White | Not checked yet, or a patch check could not decide (*Unknown*). |

In the screenshot above, `web01` and `web04` are fully patched, `web02` and `web06` have updates waiting, `web03` has already installed its updates but still needs a restart, and `web05` refused the connection because the account is not an administrator there.

### Columns

| Column | What it tells you |
| --- | --- |
| **Server** | The server's FQDN. |
| **WinRM** | How SUM connected: `HTTPS` or `HTTP` (fallback). |
| **OS** | Windows edition, for example *Windows Server 2022 Standard*. |
| **Server time / Time zone** | The server's local clock and time zone. Handy when you plan restarts across sites. |
| **IIS** | Whether the IIS web server is installed and its state: `No`, `Yes (Running)` or `Yes (Stopped)`. Shown when **Detect IIS** is on. |
| **IIS2Bleed, NemesIIS, CVE-2026-105519** | Patch checks for the December 2026 vulnerabilities: `Yes` (protected), `No` (still exposed) or `Unknown`. Shown when the matching **Patch checks** box is on. |
| **Updates** | How many updates Software Center still has to install. Updates that are only waiting for a restart are not counted. |
| **Last update** | When the most recent update was installed. |
| **Pending restart** | `No`, or `Yes:` followed by who is asking for the restart (ConfigMgr, SCCM update, CBS, Windows Update). |
| **Last boot / Uptime** | When the server was last started and how long it has been running. Sorting by *Uptime* sorts by the real duration. |
| **Job / Progress / Message** | The state of the last action on this server, a progress bar while it runs, and its result or error. |

**Tip:** right-click any cell to **Copy cell**, **Copy server name** or **Copy row**, or to open **Server details…**. Double-clicking a row opens the details too.

---

## 5. Building your server lists

SUM works with **groups**: your own lists of servers, for example "Web farm (IIS)" or "SQL servers". Groups are stored on your PC only; nothing is changed in Active Directory.

### Find servers in Active Directory

Click **AD browser…** in the top bar.

![AD browser](images/09-ad-browser.png)

1. **Search in (OU):** leave it empty to search the whole domain, type an OU (for example `OU=Servers,DC=corp,DC=example,DC=com`), or click **Load OUs** to choose from a list of OUs that contain matching computers.
2. **Type:** choose **Servers**, **Windows 10 / 11** or **All devices**.
3. Click **Search AD**. Only enabled computer accounts are shown. You can **Cancel** a long search at any time. The result is remembered, so next time the list appears immediately.
4. Narrow the list with **Name** (part of the name, or a pattern such as `sql*`), **OS** (for example `2019`) and **Hide inactive**, which hides computers that have not signed in to the domain for 90 days or more (old, forgotten accounts).
5. Select servers with `Ctrl` or `Shift` and either choose a **Group** at the bottom and click **Add selected**, or click **New group from selection…**.

In the screenshot, two application servers are selected and about to be added to the existing group *Application servers*.

### Import a list from a text file

Got a list of servers from a ticket or a spreadsheet? Save it as a `.txt` file with one name per line (short names or FQDNs, any letter case) and click **Import TXT…**. SUM matches the names against Active Directory, shows and selects the ones it found, and tells you which names it could not find. **Copy unmatched** puts those names on the clipboard so you can check them. **Clear TXT** shows all computers again.

### Other ways to manage groups

The buttons under the group list:

- **New**, **Rename**, **Delete:** manage groups.
- **+ Servers:** paste one or more FQDNs separated by commas, spaces or new lines.
- **Import / Export:** share groups with colleagues as a JSON file.
- **Remove from group** (next to the action buttons): removes the selected servers from the selected group.

---

## 6. Patch day, step by step

This is the typical flow. Each step works on the **selected servers**, or on **all servers shown** when nothing is selected.

### Step 1: Check status

Select a group and click **Check status**. SUM connects to each server and fills in the table: OS, IIS, waiting updates, last installed update, pending restart, last boot and uptime, and the patch checks you turned on.

You get the picture from section 4: green servers are done, orange ones need work, red ones need your attention before SUM can help.

> If a deployment was released only a few minutes ago and Software Center does not show it yet, click **SCCM scan** first. It asks the ConfigMgr client to look for new updates and evaluate deployments. Wait a few minutes, then click **Check status** again.

### Step 2: Install updates

Select the servers you want to patch (or select nothing to patch all servers shown) and click **Install updates**. SUM asks for confirmation and then installs **everything Software Center offers** on those servers, right away, even outside maintenance windows. **No server is restarted.**

![Installing updates on two servers while a status check runs on the others](images/03-install-in-progress.png)

While a job runs:

- The **Job**, **Progress** and **Message** columns update live (*Installing: 1/3 done*).
- The servers in the job are **locked**, but only those servers. Here, updates are installing on `web02` and `web06` while a second job, *Check status*, runs on the other servers of the same group. The job summary at the bottom says *Running 2 jobs*, and the grey target line shows how many servers are still free for another action.
- **Cancel job** stops the selected busy servers, or every running job when no busy server is selected. Cancelling stops SUM from watching; ConfigMgr may still finish an installation it already started, so run **Check status** afterwards.

### Step 3: Watch the details (optional)

Double-click a server to open **Server details**. During an installation you see every update with its state and progress:

![Server details during installation](images/04-server-details-installing.png)

Here the servicing stack update is already *Installed*, the Windows cumulative update is *Installing* and the .NET update is *Waiting to install*. The window refreshes on its own.

When the installation has finished, the same window explains **why the server needs a restart** (the orange badges) and shows the **last five installed updates** with their full names and dates:

![Server details after installation, waiting for a restart](images/06-server-details-pending-restart.png)

> **How SUM decides that an update is installed:** an update counts as installed only when ConfigMgr confirms it. If an update simply disappears from the list, SUM keeps checking for a little while and, if it still cannot confirm it, reports it as *not verified* in the message, so you never get a false "all done".

### Step 4: Select the servers that need a restart

When the installations are done, click **Select pending restart**. SUM selects every server in the table that is waiting for a restart:

![Servers waiting for a restart are selected](images/05-select-pending-restart.png)

Check the selection. You can add or remove servers with `Ctrl`-click before you restart.

> If nothing is waiting for a restart, SUM tells you so and the **Restart** button stays disabled until you run **Check restart** or select servers yourself. This protects you from accidentally restarting a whole group.

### Step 5: Restart, one by one

For web farms, clusters and anything highly available, choose **One by one** and tick **Stop at first error**. Then click **Restart** and confirm the list of servers.

![Restarting servers one by one](images/07-restart-one-by-one.png)

For each server, SUM:

1. starts a planned restart with a comment (*Server Update Manager: restart after installing updates*) that appears in the server's event log,
2. waits until the server goes down and comes back with a new boot time,
3. waits until the ConfigMgr client is running again and asks it to rescan updates,
4. checks the server's status, and only then
5. moves on to the next server (here `web03` and `web06` are *Queued* while `web02` restarts).

With **Stop at first error**, if a server does not come back within the time limit (20 minutes by default), SUM stops and leaves the remaining servers untouched. With **In parallel, at most N** you can restart several servers at once instead, for example a group of independent file servers.

### Step 6: Check the result and keep a record

Each restarted server reports *Online after restart* with its new boot time. Click **Check status** once more (with nothing selected) to refresh the whole group. The patch checks turn to **Yes** once the new updates are active after the restart:

![All patched servers are green after the restart](images/08-after-restart.png)

Only `web05` is still red: SUM could not connect because the account is not a local administrator there. Fix the permission and run **Check status** on it.

Click **Export CSV** to save the table for your change ticket. Every step is also recorded in the daily log (**Log folder**).

---

## 7. Emergency playbook: finding and fixing vulnerable IIS servers

When a critical web server vulnerability is announced, the first questions are always *"Which of our servers run IIS?"* and *"Which of them are still exposed?"*. SUM answers both in minutes.

SUM 0.5.8 includes patch checks for three December 2026 vulnerabilities:

| Check | SUM shows **Yes** when |
| --- | --- |
| **IIS2Bleed (CVE-2026-145705)** | The December 8, 2026 Windows cumulative update (or the December 10 out-of-band update that replaces it) is installed and active. |
| **NemesIIS (CVE-2026-142748)** | The December 8, 2026 .NET Framework cumulative update is installed. |
| **CVE-2026-105519** | The December 10, 2026 out-of-band Windows update is installed **and** the server has restarted since then (Hotpatch updates need no restart). |

The checks look at the real build number of Windows, the installed updates, the version of the .NET Framework file and the restart state. If the evidence is not enough, the result is **Unknown** rather than a guess.

**The playbook:**

1. **Discover.** Open **AD browser…**, set **Type** to *Servers*, search, and put the servers into a group (or use an existing one).
2. **Find IIS and exposure.** Tick **Detect IIS** and all three **Patch checks**. Choose **In parallel, at most** 10 to 20 and click **Check status**.
3. **Prioritise.** Click the **IIS** column header to sort, then look at the patch columns. Every `Yes (Running)` server with a `No` is your top priority.
4. **Make sure the updates are visible.** If the patch was just deployed, run **SCCM scan** on those servers and wait a few minutes.
5. **Install.** Select the exposed servers and click **Install updates**. Because SUM locks only the servers that are busy, you can keep checking or patching other servers at the same time.
6. **Restart in a controlled way.** **Select pending restart**, switch to **One by one** with **Stop at first error**, and click **Restart**.
7. **Prove it.** After the restarts, the patch columns turn to **Yes**. **Export CSV** gives you the evidence for your security team.

---

## 8. Good to know

- **What an action targets.** With rows selected, an action runs on the selected servers only. With nothing selected, it runs on all servers shown. Busy servers are always skipped. The grey *Target:* line tells you exactly what will happen.
- **In parallel vs. one by one.** *In parallel, at most N* (1 to 50) is fast and fine for checks, scans and installs. *One by one* is the safe choice for restarts of servers that back each other up.
- **Stop at first error** skips the servers that are still queued in that job when one server fails. Servers already running are allowed to finish.
- **Check restart** is a fast check of only the restart state (ConfigMgr, Software Center updates, CBS, Windows Update). *PendingFileRenameOperations* is shown in the details for information but does not count as a pending restart, because antivirus and drivers set it all the time.
- **Install timing.** By default SUM watches an installation for up to 120 minutes and checks every 10 seconds. If the time runs out, SUM stops watching (ConfigMgr may still be working) and says so in the message: run **Check status** before you restart.
- **Updates waiting for a maintenance window or a user.** If ConfigMgr refuses to install an update now (for example *Waiting for maintenance window*), SUM reports it as *blocked* and the row turns red. The update's state is shown in **Server details**.
- **Several groups at once.** `Ctrl`-click several groups to work on all their servers together; a server that is in two groups appears only once.
- **Your settings are remembered:** parallel count, Detect IIS, patch checks, hidden columns, the group list visibility and the last AD search.

---

## 9. Troubleshooting

| What you see | What it usually means and what to do |
| --- | --- |
| `Unreachable over HTTPS and HTTP` | WinRM is not running on the server, or a firewall blocks ports 5986/5985. On the server, run `winrm quickconfig` and check the firewall rules. |
| `HTTPS: Access is denied. (0x80070005)` | The account is not a local administrator on that server. Add it (or the group it is in) to the local Administrators group. |
| A certificate error | The server's HTTPS certificate is not trusted or does not match the name. Fix the certificate; SUM deliberately does not fall back to HTTP in this case. |
| `ConfigMgr client (CcmExec) is not installed` or `…is Stopped` | Install or start the Configuration Manager client before installing updates or running a scan. |
| An update shows *Waiting for maintenance window* | ConfigMgr policy blocks the installation right now. Check the deployment settings or wait for the window. |
| *Not verified* in the message after an installation | An update disappeared from Software Center without confirmation. Run **Check status**; if it is gone and the server shows the update in **Last 5 installed updates**, it is fine. |
| `Server did not come back within 20 min after the restart` | The server is taking a long time to start, or the ConfigMgr client did not start. Check the server's console. The limit can be changed in `settings.json` (`RebootTimeoutMinutes`). |
| A patch check shows *Unknown* | SUM could not find enough evidence (for example a build it does not know). Run **Check status** again after an **SCCM scan**, or check the server manually. |
| Nothing happens when I click Restart | No server is selected and nothing reports a pending restart. Run **Check restart**, use **Select pending restart**, or select servers yourself. |

---

## 10. Files and settings

| Path | What it contains |
| --- | --- |
| `%APPDATA%\ServerUpdateManager\groups.json` | Your server groups. |
| `%APPDATA%\ServerUpdateManager\settings.json` | Your options and the timeouts: `ConnectTimeoutSeconds` (30), `OperationTimeoutSeconds` (120), `InstallTimeoutMinutes` (120), `InstallPollSeconds` (10), `RebootTimeoutMinutes` (20), `HideInactiveDays` (90). Close SUM before you edit it. |
| `%LOCALAPPDATA%\ServerUpdateManager\logs\YYYY-MM-DD.log` | The daily log: time, your account, server, action and result, separated by tabs. |
| `%LOCALAPPDATA%\ServerUpdateManager\ad-cache-*.json` | The last AD search result, per domain and account, so the AD browser opens instantly. |

Nothing else is written to your PC, and nothing is left on the servers. The password is never stored anywhere.

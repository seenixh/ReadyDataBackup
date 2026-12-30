# Ready Data Backup

> [!WARNING]
> **This software has not been thoroughly tested. Use it at your own risk.** It is provided as is, without any warranty. Before you rely on it, check that your backups contain what you expect and try restoring a few files, and keep another copy of anything important made some other way.

A Windows backup manager for a two-drive home server. It replaces the robocopy `.bat` files plus Task Scheduler setup with a monitored backup system that has a UI. It still uses robocopy to copy the files.

**Download:** [latest release](https://github.com/seenixh/ReadyDataBackup/releases/latest) · **Source:** [github.com/seenixh/ReadyDataBackup](https://github.com/seenixh/ReadyDataBackup) · **Problems and ideas:** [issues](https://github.com/seenixh/ReadyDataBackup/issues)

![Dashboard](docs/screenshots/dashboard.png)

More screenshots: [jobs](docs/screenshots/jobs.png) · [restore](docs/screenshots/restore.png) · [safety-guard review](docs/screenshots/hold-review.png) · [settings](docs/screenshots/settings.png) · [dark grey theme](docs/screenshots/theme-dark-grey.png)

## What it does

| | |
|---|---|
| **Scheduled backups** | Each job is a Windows scheduled task that runs as **SYSTEM**. Backups happen whether or not anyone is signed in. Missed runs (PC off) are caught up, and two jobs never run on the same disks at once. |
| **Drive identity check** | A marker file must exist on both the source and the destination before anything is copied. This keeps the wrong drive from being mirrored over after drive letters change. Your existing `MainStorSource231.txt`-style markers work as-is. |
| **Previous versions** | In Mirror mode, a file that is about to be overwritten or deleted on the backup is first moved into a dated snapshot (`<backup>\.readydatabackup\versions\…`). Snapshots are kept for 30 days by default and can be restored from the **Restore** page. Without this, deleting a file by accident on the main drive deletes it from the backup at the next run. |
| **Safety guard (ransomware / accident brake)** | Every run is compared first with a dry run. If it would delete more than 5% or overwrite more than 15% of the backup, the run is **paused** and you are alerted. You review the list of changes and approve it or keep it paused. A failing drive, a wrong mount or ransomware therefore can't wipe or overwrite your only good copy. |
| **Verification** | After each run, a sample of new files and random older files is read back from both drives and compared by SHA-256. This catches silent corruption on either disk over time. |
| **Health monitor** | A separate hourly task checks for overdue backups, failures, missing drives or markers, low free space and SMART warnings: reallocated, pending and uncorrectable sectors, and temperature. It also warns about a drive that one of your old robocopy tasks backed up when that task is turned off and no job here took over, and about jobs that were added or imported but never saved. It alerts once, reminds you daily, and tells you when the problem is resolved. A warning you don't need can be turned off; see [Turning a warning off](#turning-a-warning-off). |
| **Alerts** | Desktop notifications from the tray icon, push to your phone via [ntfy](https://ntfy.sh) or Discord, and e-mail. |
| **History** | Every run is kept with its statistics, errors and full robocopy logs, plus a list of every file added, changed or removed. |
| **Import** | Converts your existing robocopy `.bat` files into jobs, including markers and exclusions. Imported jobs don't run until they're saved, so the Jobs page and its menu badge show any that aren't, with **Save all**. Unsaved jobs are kept when the app closes, updates or Windows restarts, and shown again next time. |
| **Other PCs on the network** | Install the small *Ready Data Backup Companion* on another PC, right-click a folder, file or app there and choose **Back up with Ready Data Backup**. tserv copies it every day with the same versions, safety guard and checks as its own drives. A PC that is off at backup time is backed up as soon as it is on again. See [Backing up other PCs](#backing-up-other-pcs-companion). |
| **Web dashboard** | Check health and logs, run, stop, preview, pause and edit jobs, restore files and save logs from a browser on your phone or another PC. It is served by the *Ready Data Backup* Windows service over HTTPS, needs a password, and accepts only devices on your local network (or a VPN such as Tailscale). |
| **Pause** | Pause all scheduled backups for a few hours, until a set time or until you resume, for example while you swap or check a drive. Manual runs still work. |
| **Logs** | Every part of the program writes what it does and any problems to a log; each start names the version and Windows. Personal details are masked as each line is written: names, user and account names and IDs, the PC's and other PCs' names, e-mail and IP addresses, disk serial numbers, and home folders (`C:\Users\<user>`). **Save logs…** (in the app, the web dashboard and the companion) asks where to save, puts the logs into one file there and says where it went. The **Diagnostics** page, in the app and on the web dashboard, also shows the log: filter it, search it and follow it live. *Debug logging* adds detail. See [Saving the logs](#saving-the-logs). |
| **Export / import settings** | Saves every job and setting to a file, to keep a copy or undo a change. Passwords are never exported. A copy of the configuration is also kept automatically each day (the last 30). |
| **Move to a new PC** | A passphrase-protected move file takes the whole setup to a new server: the jobs and settings with their passwords, the web dashboard with its password and certificate, the paired PCs and the history. On the new PC each backup drive is found by its serial number, whatever letter it has there. See [Moving to a new PC](#moving-to-a-new-pc). |
| **Themes** | Light, grey, medium grey, dark grey and dark, or match Windows, in both the desktop app and the web dashboard. |
| **Updates** | The app and the companion check GitHub for a new version (a minute after they start and about once a day; it can be turned off) and show what's new. **Download and install** installs it when you click; the app opens again afterwards and says how it went. See [Updates](#updates). |

## Problems found in the old scripts

The import fixes these automatically. They're listed here so you know what changed.

1. **The folder and file exclusions never worked.** `/xd 'system volume information' /xf 'thumbs.db'` uses single quotes. The Windows command line doesn't treat those as quotes. Your own log header (Dec 1) shows what robocopy actually excluded: folders named `'system`, `volume` and `information'`, and a file named `'thumbs.db'` *with* the quotes. So *System Volume Information* and `Thumbs.db` have been copied on every run.

   The stray `xf/` happened to be harmless. Robocopy added it and the two marker names to the file exclusions, which is what you intended for the markers.
2. **Logs are overwritten every run** (`/log:` instead of `/log+:`), so only the most recent run's log exists.
3. **Nobody may see the warning.** When a marker is missing, the script `START`s a picture. If the task runs while nobody is signed in to tserv, or in another session, nobody sees it.
4. **`/r:0`** means a file that is locked at that moment is skipped without a retry. The new default is 2 retries, 5 s apart.
5. **`/MIR` with no undo.** If the main drive gets wiped or encrypted, the next scheduled mirror faithfully deletes or encrypts the backup too. The safety guard and previous versions exist to stop this.

## Install on the server (tserv)

You need Windows 10 or 11 x64. .NET does not need to be installed: the installer is self-contained.

1. **Download the installer** from the [latest release](https://github.com/seenixh/ReadyDataBackup/releases/latest): `ReadyDataBackup-Setup-<version>.exe`. The same installer is used on every PC: it asks whether the PC is the backup server or another PC that the server backs up, and installs the right app. The installer isn't code-signed, so Windows SmartScreen may say it "protected your PC"; choose **More info › Run anyway**.

   Or **build the installer** yourself (needs the .NET 10 SDK and [Inno Setup 6](https://jrsoftware.org/isdl.php)):

   ```powershell
   powershell -ExecutionPolicy Bypass -File tools\publish.ps1
   ```

   This creates `dist\ReadyDataBackup-Setup-1.5.1.exe`, plus `dist\ReadyDataBackupCompanion-Setup-1.5.1.exe`, the companion's own small installer (see [Backing up other PCs](#backing-up-other-pcs-companion)).

2. **Copy it to tserv**, for example through one of the shares, and run it there. It asks for administrator rights, because backups run as SYSTEM and the web dashboard is a Windows service.

3. On **What is this PC?**, choose **The backup server**.

4. On the **Web dashboard** page, keep *Turn on the web dashboard* ticked, keep port 8740 unless something else uses it, and choose a password (at least 8 characters). Then click **Install**.

Setup installs to `C:\Program Files\Ready Data Backup`, adds a Start menu shortcut, installs and starts the **Ready Data Backup** service, opens the firewall port for the local network only, and starts the app. The app always runs elevated, because backup mode, copying permissions, scheduling and SMART data all need admin rights.

**Unattended install.** The installer also runs without any window, for example from a script or a remote session:

```powershell
ReadyDataBackup-Setup-1.5.1.exe /VERYSILENT /ROLE=server      # the backup server
ReadyDataBackup-Setup-1.5.1.exe /VERYSILENT /ROLE=companion   # another PC
```

- For a new server, set the `READYDATABACKUP_WEB_PASSWORD` environment variable to the web dashboard's password (at least 8 characters) first, and add `/WEBPORT=<port>` for a port other than 8740. Without the variable, the web dashboard stays off until you turn it on in the app.
- Without `/ROLE`, a silent run updates whichever app is already installed.
- Exit code 0 means it is installed. Exit code 7 means Setup stopped before changing anything, for example because a backup was running; the reason is in Setup's log (`/LOG="<file>"` chooses where it goes).

## First-time setup

1. **Jobs › Import**. Select `FileBackup.bat` and `FileBackupMedia.bat`. You get two jobs:
   - `E:\ → G:\` with markers `MainStorSource231.txt` / `BackupStorDestination623.txt`
   - `F:\ → H:\` with markers `MediaSource2976.txt` / `BackupMediaDestination3918.txt`

   Mirror mode, backup mode (`/B`), `/COPYALL` and 2 threads are kept from your scripts.
2. Review each job.
   - The **Locations** section should show *"Reachable · marker found"* for both sides.
   - The schedule defaults to **05:30 and 17:30 every day**. Your old logs show the main backup starting at 5:30 PM and the media backup at 7:00 PM. Copy the times from your old tasks so nothing changes unexpectedly.
   - Main storage holds about 1.3 million files, so its comparison pass takes a few minutes (your last log shows 6 minutes).
   - Click **Save** on each job, or **Save all**. Saving creates the scheduled task under *Task Scheduler › Ready Data Backup*. A job that isn't saved doesn't run: the Jobs page shows a yellow note and a badge until every job is saved, closing the app asks first, and the health monitor warns after 30 minutes.
3. On the **Dashboard**, click **Preview** on each job. This shows exactly what the next backup would copy and delete without touching anything.
   - The very first run will **delete the `System Volume Information` copies and `Thumbs.db` files** that the broken exclusions let through. Expect those in the preview. With versioning on, they go into a snapshot rather than disappearing.
   - If that trips the safety guard, review the changes and approve them.
4. Click **Back up now** on each job and let the first runs finish. Check the **History** page.
5. **Turn off the old tasks.** Go to *Settings › Scheduled tasks*. The app lists the other scheduled tasks that run robocopy, and under each one what it copied and which job backs that up now. Click **Disable** on your two old tasks. They are disabled, not deleted. If no job backs up a task's drive yet, the app says so before disabling it, and the health monitor keeps warning *"E:\ (MainStor) is not backed up"* until a job does.
6. **Set up alerts** in *Settings › Notifications*. A phone push is the most useful, because you'll hear about problems even when you never open the app:
   - Install the **ntfy** app on your phone and subscribe to a long, hard-to-guess topic name.
   - Paste `https://ntfy.sh/<that-topic>` as the URL and click **Send test**.
   - Or use e-mail. For Gmail, use an *App Password*, not your normal password.
7. Leave **Health monitor** on. It is its own scheduled task and runs hourly.
8. **Connect from your phone or PC.** Open `https://tserv:8740` in a browser (*Settings › Web access* in the app lists every address that works). Then trust the dashboard's certificate on that device:
   - The first time, the browser warns that the connection isn't private. The dashboard creates its own certificate, and your devices don't know it yet.
   - On the sign-in page, open *Browser says the connection isn't private?* and use **Download the certificate** (or *Settings › Web access › Save certificate…* in the app). Install it as a trusted root certificate; the sign-in page shows the steps for Windows, iPhone/iPad and Android.
   - After that, the browser shows a normal padlock. Add the page to your home screen for an app-like icon.
9. **Export your settings** once everything works (*Settings › Export settings…*) and keep the file somewhere other than tserv.

## Everyday use

- **The tray icon** shows overall status as a coloured dot: none means everything is fine, blue means a backup is running, amber is a warning and red needs attention. It pops up a notification when a background run finishes with a problem. It starts at logon if *Settings › Start in the notification area* is on.
- **A job is held by the safety guard**: the dashboard shows **Review changes…**. Look at the lists.
  - If you deleted or reorganised those files on purpose, approve the run. The approval covers that amount of change only.
  - If you didn't, check the main drive *before* doing anything else. The backup is untouched.
- **Getting back an old or deleted file**: open **Restore**, pick the job and a snapshot (or search all of them), tick the files and choose **Restore to original location** or **Restore to folder…**. By default an existing file is never overwritten; both copies are kept.
- **Current files** are simply on the backup drive and can be copied straight from G: or H:.
- **Pausing backups** (*Pause backups* on the dashboard, in the app or the web dashboard): scheduled runs are skipped until the pause ends or you click *Resume*. The dashboard, the tray icon and the health monitor all show that backups are paused, so it can't be forgotten.
- **Every change to a job is logged**: jobs added, changed (what changed) and deleted, from the app, the web dashboard or a paired PC, so you can see later when a job appeared or disappeared.
- **Something looks wrong**: **Diagnostics**, in the app and on the web dashboard, shows the program's version and state and its log, filtered by level or text, or followed live. See also [Saving the logs](#saving-the-logs).
- **Themes**: the desktop app's theme is under *Settings › Appearance*. The web dashboard has its own picker (the ◐ button in the top bar, or *Settings › Appearance*), remembered per browser.
- **Finding a setting**, in the desktop app and the web dashboard: the list beside the Settings cards follows the page as it scrolls, and a click goes to that card. **Find a setting** (Ctrl+F) finds a setting by its name, its help text or its choices, the best match first. Enter or a click goes to it and lights it up for a moment, the arrow keys move through what was found, and Esc clears the search. In a narrow window the list and the search box make way for the cards.

## Backing up other PCs (companion)

Folders on the other PCs in the house can be backed up to tserv too. Each PC gets *Ready Data Backup Companion*, a small app next to the clock that only chooses **what** is backed up. tserv does the copying over the network on its own schedule, so the backups get versions, the safety guard, verification and alerts like everything else.

![Companion](docs/screenshots/companion.png)

**1. Choose where tserv keeps them** (once). On tserv, open *Settings › Companion PCs* in the app or the web dashboard:
- **Back up other PCs into**: the app suggests `E:\Companion PCs`. That folder is then also mirrored to G: by *Main storage*, so you get two copies. Each PC gets its own folder inside it.
- Don't use a folder on G: or H:. The *Main storage* and *Media* jobs keep those drives as exact copies and would delete anything else there, so the app refuses it.
- **Daily time for new items**: pick a time the PCs are usually on (12:30 by default). You can change each job's schedule later like any other job.
- **Web access must be on** (*Settings › Web access*). The companion talks to the *Ready Data Backup* service.

**2. Install the companion** on the other PC: run `ReadyDataBackup-Setup-1.5.1.exe` there and choose **Another PC that the server backs up** (it needs administrator rights). `ReadyDataBackupCompanion-Setup-1.5.1.exe` from the same release installs just the companion and is a much smaller download (about 2 MB). If the PC doesn't have Microsoft's .NET 10 Desktop Runtime, Setup downloads and installs it (about 60 MB).

**3. Pair it.**
- On tserv, click **Pair a PC…** in *Settings › Companion PCs*. A code such as `K7QM-2XPA` appears. It works once, for 15 minutes.
- In the companion on the other PC, enter the server (`tserv`) and the code, and click **Connect**.

**4. Choose what to back up.** In File Explorer, right-click a folder, a file (or several), a drive, or an app's shortcut or `.exe`, and choose **Back up with Ready Data Backup**.
- On Windows 11 the entry is in the main right-click menu for files and folders. Windows may group it under **App extensions** instead (it does on recent Windows 11 builds). For a whole drive, it is under **Show more options** (Shift + right-click opens that menu directly).
- Right-clicking the empty space inside a folder backs up that folder.
- For an **app**, the companion offers the folders where the app keeps its settings and data, such as `AppData\Roaming\Thunderbird`. The program folder itself is offered but not ticked, because it can be reinstalled. The Start menu's own right-click menu doesn't have the entry; use a desktop shortcut, or right-click the app in File Explorer.
- Choosing **files** backs up just those files from that folder. Right-click the folder instead to back up everything in it.
- If a folder is **inside one that is already backed up**, or **contains one**, the companion says that it would be stored twice. A folder that is already covered isn't ticked; tick it if you do want a second copy. When you add the outer folder, you can afterwards remove the inner one with 🗑: its earlier backups stay on tserv.
- Windows asks once for administrator approval. You can also use **Add folder…** and **Add files…** in the companion window.

**What happens on that PC.** It creates a hidden local account `RDBBackup`, which can't sign in to Windows. Each chosen folder gets a hidden, read-only share named `RDB-xxxxxxxx$` that only this account may read, and a firewall rule allows file sharing only from tserv's addresses. The account's password goes straight to tserv, which keeps it encrypted. Nothing else on the PC is visible to tserv.

**What happens on tserv.** Each item becomes a job named after the PC and the item, for example *OFFICE-PC – Documents*, backing up into `E:\Companion PCs\OFFICE-PC\Documents`. It appears on the dashboard and in **Jobs** like the others, with the source shown as `OFFICE-PC: C:\Users\Ann\Documents`.

**When the PC is off** at the scheduled time, the run is recorded as *Skipped*, not as a failure. The companion checks in with tserv every few minutes while the PC is on, and tserv then runs the missed backup. An alert is sent only when an item hasn't been backed up for longer than *Alert when not backed up for* (72 hours by default).

**In the companion window**:
- **Back up everything now** (or ▷ on one item) asks tserv to run it right away.
- 🗑 stops backing an item up: the share is removed. The backups already made stay on tserv.
- **Repair sharing** creates the shares again with a new password and sends it to tserv. Use it when tserv reports that the PC refused the sign-in, or that the PC is on but its folders can't be reached.
- The tray icon shows a coloured dot like the main app's (red: an item failed) and pops up a notification when a backup fails.

**Things to know**
- **The Windows 11 menu entry** comes from a small app package that Setup registers with Windows. The package isn't signed: Windows 11 accepts unsigned packages when an administrator installs them, which Setup does. It is registered for the Windows account that ran Setup. If it is missing (another account on the PC, or Windows refused it; Setup's log says which), the entry is still under **Show more options**. Where the package is registered, Windows also lists its entry under **Show more options**, so the companion hides its older copy there for that account each time it starts (drives keep theirs).
- **Network type**: if tserv reports that the PC is on but its shared folders can't be reached, make sure the PC's network is set to *Private* (*Settings › Network & internet*), then click **Repair sharing**.
- **OneDrive "online-only" files** aren't really on the PC, so they can't be copied. Right-click the folder in File Explorer and choose *Always keep on this device*.
- **Open files**: a file that an app keeps open and locked, such as a mail program's database or a browser profile while the browser is open, is retried and then reported as not copied. Pick a time when that app is usually closed.
- **Restoring** a companion backup goes to a folder on tserv (*Restore to folder…*), not straight back to the other PC. Copy it from there, or open `\\tserv\…` from the PC. The current files are also simply in `E:\Companion PCs\<PC>\`.
- **Removing a PC**: *Settings › Companion PCs › Remove* on tserv. You choose whether its jobs are deleted too; the backed-up files stay on the drive either way.
- **Uninstalling the companion** (*Settings › Apps* on that PC) removes its shares, the `RDBBackup` account and the firewall rule, and removes its jobs on tserv. The backups already made stay on tserv.

## Moving to a new PC

When tserv is replaced, *Settings › Move to a new PC* takes its whole setup along, so the new PC carries on where the old one stopped.

**On the old PC**
1. First update the companions on the other PCs to 1.3.0 or later (each one's *Updates and source code* card), so they can follow the server.
2. Click **Make move file…**. It shows what goes in the file and which drives the backups use. Choose a passphrase (at least 8 characters) and where to save the `.rdbmove` file. Scheduled backups on the old PC are paused, so the two PCs never both write to the drives (you can untick that).
3. Copy the file to the new PC, for example on a USB stick.

**On the new PC**
1. Install Ready Data Backup and choose *The backup server*.
2. Move the backup drives over and connect them.
3. Open the app as administrator, then *Settings › Move to a new PC › **Open move file…***, and enter the passphrase.
4. Check the drives. Each one is found by its serial number, whatever letter it has now. A drive that isn't connected keeps its old letter, or you can choose another; **Look again** looks for drives connected since.
5. Click **Move here**. The jobs get the new drive letters and the scheduled tasks are installed. What was set up on the new PC before is kept with the automatic copies of the configuration.

**What the move file holds**: the backup jobs and all settings, the e-mail and network passwords, web access with its password and certificate authority (browsers and phones that trust it go on trusting the new PC), the paired PCs, the history of runs, the jobs' last-backup state and recent notifications. It is encrypted with the passphrase (AES-256-GCM, with a key made from the passphrase by 600,000 rounds of PBKDF2), so the file is useless without it; keep the passphrase with the file. The backed-up files themselves stay on the backup drives.

**The other PCs (companions)**
- If the new PC has the **same name** (tserv), they find it by themselves once the old one is off. Each then shows **Update sharing** once, and asks for administrator approval so its firewall lets the new PC in.
- If it has **another name**, enter that name on the old PC under *Settings › Move to a new PC › Tell the other PCs*, and leave the old PC on until they have checked in. Each first makes sure the new PC is the same backup server (the same certificate, and it knows the PC), then switches. Or, on each PC, type the new name in the companion's **Server moved?** box, which shows when it can't reach the server.
- Companions older than 1.3.0 can't follow a server to another name. With the same name, **Repair sharing** lets the new PC in. Otherwise disconnect them and pair them again.

## Saving the logs

1. If you are tracking down a problem, turn on *Debug logging* on the **Diagnostics** page (it applies right away) and make the problem happen again.
2. Click **Save logs…** on the same page and choose where to save the file. The app says where it went; it doesn't send it anywhere. On the web dashboard, **Save logs** on its *Diagnostics* page downloads it. On another PC, the companion's **Save logs…** is under *About* and in its tray menu.
3. Turn debug logging off again if you turned it on.

The app's file is a zip. It holds a summary (version, Windows, recent problems), the logs, the settings without passwords, the 40 newest backup runs and robocopy's summary and errors for the newest ones. The companion's file is a text file. Personal details are masked in both: names, user and account names and IDs, the names of this PC and the other PCs, e-mail and IP addresses, disk serial numbers, and home folders are replaced by tags such as `<user>` or `<pc-1a2b>`. The same name always gets the same tag, so the logs still show which lines are about the same PC. The details of backup runs leave out the names of backed-up files. There are no passwords, password hashes, certificates or backed-up files in either.

### Turning a warning off

If a warning doesn't matter to you (a disk that always runs a little warm, say), click **Turn off** next to it under *Needs attention* on the Dashboard, in the app or on the web dashboard. It isn't shown or sent by e-mail or notification any more. It comes back by itself if the problem gets worse, and for a disk also if the disk gets a different problem, so turning off "running hot" never hides a failing disk. Turned-off warnings are listed in *Settings › Health monitor* (in both), each with **Turn back on**. To change when a disk counts as hot instead, use *Disk temperature warning* there.

## Where things are

| | |
|---|---|
| Program | `C:\Program Files\Ready Data Backup\` |
| Settings, history, logs | `C:\ProgramData\ReadyDataBackup\`. It is readable only by Administrators and SYSTEM. The e-mail password is encrypted with Windows DPAPI. |
| Run history | `C:\ProgramData\ReadyDataBackup\runs\yyyyMM\` holds a JSON summary, the robocopy logs and a changes list for each run. |
| Previous versions | `<backup root>\.readydatabackup\versions\<date_time>\`. The folder is hidden, and robocopy is told never to touch it. |
| Diagnostic log | `C:\ProgramData\ReadyDataBackup\logs\engine-yyyy-MM.log`, shared by the app, the scheduled runs and the service. Personal details are masked as it is written. |
| Unsaved jobs | `C:\ProgramData\ReadyDataBackup\state\job-drafts.json` holds jobs added or changed in the app but not saved yet, until they're saved or discarded. |
| Configuration copies | `C:\ProgramData\ReadyDataBackup\config-backups\`: one copy per day, plus one before every import. Import one of them to undo a change. |
| Web dashboard certificate | `C:\ProgramData\ReadyDataBackup\web\`. `ca.cer` is the certificate to install on your devices. The other files are private keys, readable only by Administrators and SYSTEM. |
| Service | *Ready Data Backup* (`ReadyDataBackup`) in Services. It runs as LocalSystem, starts automatically, and restarts itself if it crashes. Backups don't depend on it. |
| Companion PCs (on tserv) | The paired PCs are in `C:\ProgramData\ReadyDataBackup\state\companions.json` (only a hash of each PC's key is stored). Their jobs are in the normal configuration, with each PC's backup password encrypted. |
| Companion (on the other PC) | Program in `C:\Program Files\Ready Data Backup Companion\`. `C:\ProgramData\ReadyDataBackupCompanion\client\` holds the link to tserv and `companion.log`; `…\private\` holds the `RDBBackup` password and the list of shares, readable only by Administrators. |

## Command line

`ReadyDataBackup.exe` with no arguments opens the app. The scheduled tasks use the other modes:

| Command | Purpose |
|---|---|
| `--tray` | Start hidden in the notification area. Used at logon. |
| `--run-job <id> [--trigger Manual\|Scheduled\|Approved]` | Run one job headless. Exit codes: 0 success, 1 warnings, 2 failed, 3 safety hold, 4 skipped or cancelled. |
| `--monitor` | Run the health check and send alerts. |
| `--service` | Host the web dashboard. This is what the Windows service runs. |
| `--configure-remote [--enable\|--disable] [--port N]` | Change web access settings. A new password is read from the `READYDATABACKUP_WEB_PASSWORD` environment variable, so it never appears on a command line. Used by Setup. |
| `--install-service`, `--uninstall-service` | Install (or update) and start, or remove, the Windows service. Used by Setup. |
| `--uninstall` | Remove the service, its firewall rule and every scheduled task. Data is kept. Used by the uninstaller. |
| `--export-settings <file>` | Write all jobs and settings (no passwords) to a file, for example from your own scheduled task. |
| `--screenshots <folder>` | Render every page with demo data. This is a development aid. |

`ReadyDataBackupCompanion.exe` (on the other PCs) with no arguments opens its window:

| Command | Purpose |
|---|---|
| `--tray` | Start in the notification area. Used at sign-in. |
| `--add "<path>" …` | What File Explorer's *Back up with Ready Data Backup* runs. The paths go to the copy that is already running. |
| `--cleanup` | Stop sharing everything, remove the `RDBBackup` account and the firewall rule, and tell tserv. Used by the uninstaller. |
| `--apply <request> <result>` | The administrator step that the window starts through the UAC prompt. |
| `--screenshots <folder>` | Render the windows with demo data. This is a development aid. |

## Updates

New versions are published as [GitHub releases](https://github.com/seenixh/ReadyDataBackup/releases). Each release has the installer for both apps (`ReadyDataBackup-Setup-<version>.exe`), the companion's own installer (`ReadyDataBackupCompanion-Setup-<version>.exe`) and a `.sha256` checksum file for each.

- **The app** checks a minute after it starts and then about once a day. A new version shows in the navigation pane and once as a tray notification, and **Settings › Updates** shows what's new, with **Download and install**, **Release page** and **Skip this version** (no more reminders about that version, here or in the web dashboard; it stays on the card in case you change your mind).
- **Download and install** downloads the installer and checks it before running it: its size, the published checksum and GitHub's own checksum of the file, that it is this app's installer, and that it is newer. Setup then closes the app, stops the service, installs the update with its progress showing and opens the app again on **Settings › Updates**, which says that it was updated, or why not (for example because a backup was running; the app doesn't start Setup while one runs). Jobs, settings and history are kept.
- **Updates are only installed when you click**: Setup needs administrator rights, so nothing installs by itself in the background.
- **The web dashboard** shows an *Update* chip in the top bar when the server has found a new version that isn't skipped. Install it from the app on the server.
- **The companion** checks a minute after it starts and then about once a day, and says so once in the tray and at the top of its window. Its **Updates and source code** card works like the app's: after **Download and install** and Windows' administrator prompt, Setup closes the companion, updates it with the companion's own installer (the smaller download) and opens it again on that card.
- A check is only a request to `api.github.com` for the newest release, like opening the releases page in a browser; nothing about you, your PCs or your backups is sent. Turn it off with **Check for updates automatically** (the app's *Settings › Updates*, also *Settings › General* in the web dashboard, or the companion's Updates card).
- Versions before 1.2.0 update to 1.2.0 the way they always did: silently, after they ask you.
- You can always download an installer from the releases page yourself and run it over the installed version.

## Updating and uninstalling

- **Update**: use the built-in update (see [Updates](#updates)), or run a newer installer on tserv (*The backup server* is already chosen). It refuses to run while a backup or health check is in progress, stops the service and closes the app, then puts everything back. Jobs, history, the web password and the certificate are kept, and the web dashboard page is skipped.
- **Uninstall**: *Settings › Apps* (or *Programs and Features*) › **Ready Data Backup** › *Uninstall*. This removes the service, the firewall rule and the scheduled tasks. It then asks whether to delete the settings, history and logs in `C:\ProgramData\ReadyDataBackup`; choose **No** to keep them for a later reinstall.
  - Backup drives are never touched. The hidden `.readydatabackup` folders with previous versions stay on the backup drives until you delete them.
  - Re-enable your old tasks if you want to go back to them.

## A note on redundancy

Both drives are in the same machine. A power surge, theft, fire or ransomware that reaches the backup partitions can still take out both copies. The safety guard and versioning help a lot against the last one, but the usual advice is **3-2-1**: three copies, on two kinds of media, one of them off-site.

A cheap way to get there is a USB drive that you rotate off-site and back up with a third job, or a cloud copy of the irreplaceable folders such as photos and documents.

## Building from source

```powershell
dotnet build src\ReadyDataBackup\ReadyDataBackup.csproj          # Debug build runs without UAC (asInvoker) for development
dotnet run --project tests\ReadyDataBackup.Tests -- <scratch-folder>   # engine tests: real robocopy runs in a sandbox
```

Layout:
- `src/ReadyDataBackup.Core` is the engine: robocopy wrapper and log parser, versioning, safety guard, verifier, scheduler, monitor, notifications, settings export/import and the move file (`Storage/PcMove.cs`).
- `src/ReadyDataBackup.Core/Util/PrivacyMask.cs` masks personal details in logs; the companion compiles it in too. `Storage/LogBundle.cs` is the app's and the web dashboard's **Save logs**.
- `src/ReadyDataBackup.Server` is the Windows service and web dashboard: ASP.NET Core minimal API, sign-in and sessions, certificates, and the browser app in `wwwroot` (plain JavaScript, embedded in the exe).
- `src/ReadyDataBackup` is the WPF app plus the headless modes.
- `src/ReadyDataBackup.Companion` is the companion for the other PCs: window, tray icon, the File Explorer entry's handling, and the elevated step that creates the account, shares and firewall rule.
- `src/ReadyDataBackup.ShellMenu` is the companion's Windows 11 menu entry: a small C++ handler (`ReadyDataBackupShell.dll`) and the unsigned identity package that declares it (`Package\AppxManifest.xml`). `build.ps1` builds both; `tools\publish.ps1` runs it.
- `installer/` holds the Inno Setup scripts. `ReadyDataBackup.iss` and `ReadyDataBackupCompanion.iss` install each app; `ReadyDataBackupSetup.iss` is the installer for both, which asks what the PC is and runs one of the two silently inside it. They show `installer/Warning.txt` before installing. `tools\publish.ps1` builds all three (the two apps' installers into `dist\parts` first) and writes a `.sha256` file next to each released installer.
- `src/ReadyDataBackup.Core/Updates` is the update check, download and verification (`GitHubUpdates.cs`) and the Updates card's logic (`UpdatesModel.cs`); `src/Shared/Updates` is the card itself. The companion compiles all of them in. `installer/UpdateFromApp.iss` is the installers' part of an update started with **Download and install** (`/UPDATE=click /UPDATEPID=<pid>`): it asks the app to close and opens it again at the end.
- Update tests use test copies and need no administrator rights: the installer for both apps and the companion's installer built with `/DTestDir=<folder>` change nothing outside that folder. A test copy has its own data folder (`READYDATABACKUP_DATA`, `READYDATABACKUPCOMPANION_DATA`), runs next to the real apps, and only then (and never when running as administrator) reads releases from `READYDATABACKUP_UPDATE_URL`.
- `tools/icons` holds the icon drawings (SVG): a gold backup ring around a drive on a transparent background, used by both the app and the companion, with a heavier version for 20 to 32 px and a 16 px version whose drive sits on the pixel grid. `tools\make-icon.ps1` turns them into every `.ico` and `.png` the apps, installers, web dashboard and menu package use (Microsoft Edge draws them).
- `tests/` holds the test runner.

Requires the .NET 10 SDK, and Inno Setup 6 to build the installers. The companion's Windows 11 menu handler also needs Visual Studio Build Tools with the C++ workload (`winget install --id Microsoft.VisualStudio.BuildTools --override "--quiet --wait --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended"`); without it, `publish.ps1` warns and the companion installer only has the classic menu entry. The packaging tool (`makeappx.exe`) comes from Microsoft's `Microsoft.Windows.SDK.BuildTools` NuGet package automatically.

**Publishing a new version:** raise `<Version>` in `Directory.Build.props`, commit (the build stamps the commit into the version), run `tools\publish.ps1`, then create a GitHub release tagged `v<version>` with the two installers and their `.sha256` files from `dist`:

```powershell
gh release create v1.5.1 dist\ReadyDataBackup-Setup-1.5.1.exe dist\ReadyDataBackup-Setup-1.5.1.exe.sha256 dist\ReadyDataBackupCompanion-Setup-1.5.1.exe dist\ReadyDataBackupCompanion-Setup-1.5.1.exe.sha256 --title "Ready Data Backup 1.5.1" --notes-file notes.md
```

The installed apps find it on their next check. Keep publishing both installers under these names: apps before 1.1 look for them (the app for `ReadyDataBackup-Setup-`, which it runs with `/SILENT /RELAUNCH=1`; the companion for `ReadyDataBackupCompanion-Setup-`).

For web dashboard development, set `READYDATABACKUP_WEBROOT` to `src\ReadyDataBackup.Server\wwwroot` and `READYDATABACKUP_DATA` to a scratch folder, then run `ReadyDataBackup.exe --service` from a Debug build: the browser files are then read from disk, so edits show on refresh.

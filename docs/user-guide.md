# LinkMouse User Guide (v0.2.7)

> 中文：[使用说明](user-guide.zh-CN.md)

Control several Windows PCs with one keyboard and mouse over a LAN or a direct Bluetooth link — no video stream, no bandwidth hogging.
Keep pushing the cursor past the edge of this screen and it slides onto the other PC, as if both machines shared one monitor.

> **What v0.2.7 fixed**
> - **The app could not start after exiting in Bluetooth mode**: an error box appeared with `System.ArgumentOutOfRangeException: "0" is not a valid value for "Value"`. On startup the port box's allowed range had not switched to Bluetooth (channel 0 = auto) together with the transport, yet it was assigned 0. This is now fixed — **just replace the exe; settings and pairings are kept**.
> - Also fixed: when starting in Bluetooth mode, the host panel labels "Remote IP / Port" now correctly show "BT address / Channel", and the "Scan" button is disabled as expected (scanning only works on LAN).

> **What v0.2.6 fixed**
> - **Could not control Microsoft Store, Task Manager and similar windows**: those apps run as administrator, and input events sent by a standard-privilege LinkMouse were silently dropped by Windows (no error appeared in the UI). LinkMouse now **automatically runs with administrator rights** under an administrator account, so it can control them normally.
> - **Autostart moved to Task Scheduler**: once the app elevates, a registry Run key would trigger a UAC prompt at every logon; a scheduled task now starts it **silently with no prompt** after logon (see "How autostart works" below).
>
> **Upgrade note**: when you double-click LinkMouse.exe manually, Windows asks once "Do you want to allow this app to make changes to your device?" — click **Yes**. The controlled side (the PC being controlled) must be v0.2.6 or later to have administrator rights; the host side can be older.

> **What v0.2.5 fixed**
> - **Connections often dropped soon after connecting**: concurrent encrypted sends from multiple threads collided on the nonce, the peer failed verification and disconnected immediately. Fixed (a "concurrent encrypted sends" case was added to the self-test; before the fix only 40 of 16,000 frames arrived).
> - **Disconnects after sleep/hibernation**: the heartbeat timeout now uses a clock that ignores sleep, so sleep time is no longer counted as lost heartbeats.
> - **Re-entering the IP after a disconnect**: the host now remembers every device it has connected to and **reconnects automatically** (paired devices need no pairing code, and a changed IP is still found by machine identity); the controlled side **starts listening automatically** on launch.
> - **Text clipped on another PC**: the window did not scale with DPI, so fixed-height labels clipped text at 125%/150% scaling; the UI now scales proportionally.

---

## 1. First use (two PCs)

### 1. Copy the program

Copy `dist\LinkMouse.exe` (a single file of about 70 MB, **no .NET runtime needed**) to each PC and double-click it.

Windows will ask "Do you want to allow this app to make changes to your device?" — click **Yes**. The app needs administrator rights to control windows running as administrator, such as Microsoft Store and Task Manager. Standard accounts get no prompt, but they do not get administrator rights either.

On first run Windows shows a firewall prompt: **tick "Private networks" and click "Allow access"**. If you cancel or the prompt never appears, connections will fail (see troubleshooting item 1).

### 2. Controlled side (the PC to be controlled, B)

1. Choose **Controlled · Receive**
2. Click **Start listening** (from then on it starts listening automatically at every launch; click **Stop listening** to turn that off)
3. The window shows the **Local address** (for example `192.168.31.190 · Wi-Fi`) and the **6-digit pairing code** (for example `482913`)
   - The adapter type is shown after the address; when a PC has several adapters (virtual machines, VPN) you can pick among them in the drop-down
   - Click **Copy** next to it to copy the IP; if the network changes, click **Refresh**
4. Tell the host side the IP and pairing code (or read them yourself if both screens are in front of you)

### 3. Host side (the PC with the keyboard and mouse, A)

1. Choose **Host · Control**
2. Enter B's IP, or click **Scan** to discover it automatically (both PCs must be on the same subnet)
3. Click **Connect** and type the 6-digit pairing code shown on B in the dialog
4. The device appears in the list, placed on the **Right** by default

Pairing is one-time. Afterwards the same pair of PCs reconnects without a pairing code.

**Devices you have connected to stay in the "Devices" list.** Each row shows a status:

| Status | Meaning | What to do |
|---|---|---|
| Connected | In use | — |
| Reconnecting… | The other side is off / asleep / offline; the host retries every few seconds | Nothing — it recovers automatically when the other side is back |
| Pairing required | The other side cleared its pairings | Click **Connect** on that row and enter the pairing code once |
| Disconnected | You clicked **Disconnect**, so it no longer reconnects automatically | Click **Connect** when you want it back |

Buttons on each row: **Take over** (send the cursor there), **Disconnect / Connect**, **Remove** (forget the device, stop reconnecting), and a drop-down for the side.

If the other side changes IP (router reassignment, different Wi-Fi) you do not need to re-enter it: the host finds it again on the LAN by machine identity and updates the address in the list.

### 4. Start crossing screens

Move the cursor to the right edge of A's screen and **keep pushing outward** (about 20 pixels); the pointer slides onto B.

- B's cursor follows your hand; clicks, wheel and keyboard input all act on B
- Push the cursor back past B's left edge and control returns to A automatically
- You can also press `Ctrl + Alt + Space` to switch manually, or click **Take over** on the device row

### 5. Side settings

The drop-down on the right of a device row decides which side of A holds B: **Right / Left / Top / Bottom**.
For example, if B sits to the left of A on the desk, choose **Left**; pushing out past A's left edge then enters B.

Several devices can share one edge; they are segmented automatically by their screen sizes.

### 6. No LAN: Bluetooth connection

When both PCs have Bluetooth but there is no router, cable, or wish to plug one in, you can use Bluetooth. The protocol is exactly the same as on LAN; only the link changes to a direct Bluetooth connection.

**Prerequisite**: both PCs are already **paired in Windows Settings** (Settings → Bluetooth & devices → Add device). Pairing must be done by Windows; LinkMouse does not do it for you, and without pairing the connection fails.

1. On the **controlled** side click **Start listening**. If a Bluetooth adapter exists, an extra line appears: `Bluetooth AA:BB:CC:DD:EE:FF · channel 5 (click to copy)`. Click that line to copy the address.
2. On the **host** side switch the transport in the top row from **LAN** to **Bluetooth**; the address box becomes **BT address** and the port becomes **Channel**.
3. Enter the Bluetooth address shown on the other PC, leave the channel at `0` (auto), click **Connect** and enter the pairing code — same as on LAN.
4. Once connected, usage is identical to LAN: side settings and auto-reconnect work as usual.

Desktop PCs without a Bluetooth adapter are unaffected: the controlled side reports "Bluetooth unavailable" and LAN keeps working.

**When Bluetooth is unavailable the reason is shown directly** (for example "The Bluetooth adapter is not enabled — check the Bluetooth switch, Airplane mode, or Device Manager (error code 10050)"). After turning Bluetooth on, **click that line to retry** — no need to stop and restart listening, and LAN connections are not interrupted. Common causes: Bluetooth switched off / Airplane mode / adapter disabled in Device Manager / desktop has no adapter / Bluetooth Support Service not running.

**Bluetooth limitations** (caused by bandwidth, not bugs):

- **No file transfer**: Bluetooth only offers 100–200 KB/s; file transfers are skipped and noted in the log. Clipboard **text** still syncs as usual.
- **The cursor feels slightly laggy**: noticeable when flicking the mouse quickly; a step below LAN.
- **Range is about 10 m**, and walls reduce it. After going out of range and disconnecting, it reconnects automatically when back in range.
- Both Bluetooth adapters must support **Classic Bluetooth (BR/EDR)**. BLE-only adapters are not supported and a note appears in the log.

See "Bluetooth cannot connect" in section 5 for troubleshooting.

### 7. UI language

The UI language follows the system by default: Chinese Windows shows Chinese, other systems show English.

- **Switch in the app**: click the **English** / **中文** link in the top-right corner; the choice is saved and the app restarts automatically to apply it
- Command line: `LinkMouse.exe --lang en` or `LinkMouse.exe --lang zh` (also `--lang=en` / `--lang=zh`)
- Environment variable: `LINKMOUSE_LANG=en` or `LINKMOUSE_LANG=zh`

Precedence: command line > saved in-app preference (`Language` in `%APPDATA%\LinkMouse\config.json`) > environment variable > system language.

---

## 2. Feature list

| Capability | Description |
|---|---|
| Edge crossing | Push the cursor out past a screen edge to switch; works in both directions |
| Keyboard follows | Wherever the cursor is, keys go there; includes IMEs, key chords and key repeat |
| Multiple devices | One host drives several controlled PCs, each with its own side |
| Fail-safe | Lost heartbeats / peer exit / unplugged network: control returns within 1 second and held keys are released |
| Auto-reconnect | Connected devices stay in the list and reconnect automatically without re-entering the IP; paired devices skip the code; a changed IP is found again |
| Controlled auto-listen | After **Start listening** has been clicked once, listening starts automatically at the next launch |
| High-DPI support | On 125% / 150% displays the whole UI scales proportionally so text is not clipped |
| Pairing & encryption | ECDH + 6-digit pairing code, then AES-256-GCM end to end; pairing data is stored locally |
| Clipboard sync | Text syncs both ways; **copied files sync too** (see below) |
| LAN discovery | Click **Scan** on the host to find PCs that are listening |
| Local IP display | Lists every adapter's IPv4 with a Wi-Fi / Ethernet label, preferring the one with a gateway; one-click copy, refreshable |
| Launch at startup | When ticked, creates a Task Scheduler task that starts silently as administrator at logon, minimised to the tray (falls back to the registry Run key if the task cannot be created) |
| Tray resident | Closing the window only hides it to the tray; right-click to switch control, toggle clipboard sync, clear pairings |

### How file transfer works

In Explorer on one PC **press Ctrl+C on a file**, then **press Ctrl+V on the other PC**.

How it works: copying a file puts a file list on the clipboard; LinkMouse transfers the files to the other PC's temporary folder and sets that PC's clipboard to those files, so pasting yields the original files.

Limits: each file ≤ 256 MB, and whatever fits on the clipboard in one go; oversized files are skipped with a note in the log ("skipped").

### How autostart works, and what happens if you move the exe

When **Launch at startup** is ticked, the app creates a task named `LinkMouse` in **Task Scheduler** (search "Task Scheduler" in the Start menu → Task Scheduler Library):

| Setting | Value | Why |
|---|---|---|
| Trigger | At logon of the current user | Same as the old startup entry: starts after logon |
| Run as | Current user, **only when this user is logged on** | The tray icon must appear on the desktop; it cannot run as a background service |
| Run level | **Run with highest privileges** | Administrator rights are needed to control Microsoft Store and similar windows; a scheduled task starts this way **without a UAC prompt**, whereas a registry Run key prompts at every logon |
| Power | Run on battery, do not stop on battery | Task Scheduler defaults to refusing both, which would kill it every time a laptop lid is closed and reopened |
| Time limit | Unlimited | Task Scheduler defaults to killing tasks after 72 hours |
| Arguments | `--minimized` | Goes straight to the tray at logon, no window |

- The log window states the result: success reads "Autostart enabled (Task Scheduler: silent elevated start at logon)"; if it says "Autostart fell back to the registry Run key", the task could not be created (see the troubleshooting table), and Windows will prompt for UAC at every logon — click Yes to start.
- Unticking removes both the scheduled task and the registry value, whichever was in use.
- Older versions (v0.2.5 and earlier) left a registry Run key; v0.2.6 migrates it to a scheduled task on startup and logs "Autostart migrated".

**What happens if you move the exe?** The startup entry stores an absolute path, so moving the file invalidates the old path.

Since v0.2.1 the app heals itself: on every launch it checks the path in the scheduled task and registry, and **if the old location no longer exists it updates it to the current exe**. So after moving the file, launch it manually once and autostart follows.

Two exceptions:

| Case | Effect | Fix |
|---|---|---|
| The file still exists at the old location (copied, not moved) | Autostart still points to the old copy; the log notes the path | Untick and re-tick **Launch at startup** to point at the current copy |
| Never launched manually after moving | Autostart points at the old path and Windows fails silently with no message | Launch it manually once |

To avoid all of this, keep it in a stable folder such as `%LOCALAPPDATA%\LinkMouse\` or `C:\Program Files\LinkMouse\`, not on the Desktop, in Downloads or on a USB stick.

### What is left behind, and how to uninstall

The app writes no service, installs no driver, registers no COM and creates no shortcuts, so **it does not appear under "Settings → Apps"** and cannot be uninstalled from there — the price of a portable single file. Windows can only see four traces:

| Location | Contents | On uninstall |
|---|---|---|
| Task Scheduler Library → `LinkMouse` | Autostart (only present when ticked); in rare cases a fallback `HKCU\...\CurrentVersion\Run\LinkMouse` | Removed automatically (both kinds) |
| `%APPDATA%\LinkMouse` | Identity private key, pairings, port and other settings | Removed automatically |
| `%TEMP%\LinkMouse` | Temporary folder used when receiving files | Removed automatically |
| Windows Firewall | Allow rule by program path | **Kept**; remove manually |

**To uninstall**: right-click the tray icon → **Uninstall LinkMouse…**. After confirmation the app removes the three items above and deletes its own exe 2 seconds later (deleting the folder too if it becomes empty).

If the exe was already deleted manually and only leftovers remain:

1. Delete the folder `%APPDATA%\LinkMouse`
2. Open Task Scheduler and delete the task named `LinkMouse` in the library (skip if absent)
3. (Old-version leftovers only) Delete `LinkMouse` under `HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run` in the registry editor
4. (Optional) Delete the LinkMouse rule in "Windows Firewall → Allow an app through Windows Firewall"

---

## 3. Shortcuts

| Shortcut | Action |
|---|---|
| `Ctrl + Alt + Space` | Switch to the first device / return control to this PC |

The hotkey is global and works even when the LinkMouse window is in the background.

---

## 4. Known limitations (Windows security boundaries, not bugs)

1. **UAC prompts, the lock screen and Ctrl+Alt+Del cannot be controlled**: they live on the "secure desktop", out of reach even for administrator processes. When you hit one, use the hotkey to pull control back and act locally.
2. **Elevated windows such as Microsoft Store and Task Manager**: since v0.2.6 the app runs as administrator by default and can control them. If the log says "Running with standard privileges" (the Windows account is not an administrator, or you clicked No on the UAC prompt at launch), such windows still cannot be controlled — right-click LinkMouse.exe → "Run as administrator", or add the Windows account to the Administrators group.
3. **Service windows running as SYSTEM** (very few system components): a level above administrator; they still reject input, which is expected.
4. **Some games / anti-cheat / full-screen exclusive apps do not respond**: they use Raw Input or block synthetic input; expected behaviour.
5. **While controlling the remote PC the local cursor parks at screen centre**: it is pinned at the anchor used to compute deltas; it looks like a stationary pointer and does not affect use.
6. Antivirus software may flag it as a "keylogger": global keyboard/mouse hooks are typical of such tools, but this app records nothing, writes nothing to disk and sends nothing out. Add it to your allowlist.
7. Clipboard sync covers **text and files only**; images and rich text are not synchronised yet.

---

## 5. Troubleshooting

| Symptom | What to do |
|---|---|
| Connection times out | ① Are both PCs on the same subnet (first three IP octets equal)? ② Does B's firewall allow it? ③ Did B click Start listening? First run `ping B's IP` to confirm reachability |
| Disconnects soon after connecting | Fixed in v0.2.5 (concurrent sends colliding on the nonce). Make sure both ends run v0.2.5 or later: hosts on v0.2.4 or earlier still drop |
| Status stays at "Reconnecting…" | The other side is not running LinkMouse / not listening / on a different network. The log records each attempt |
| Status "Pairing required" | The other side cleared its pairings (or reinstalled Windows). Click Connect on that row and enter the pairing code again |
| Do not want a device to reconnect | Click Disconnect on its row (pause) or Remove (forget) |
| Scan finds no devices | Broadcasts are blocked by the firewall/router; type the IP manually — corporate networks often block broadcasts |
| "Listen failed" message | Port 47823 is in use: find the process with `netstat -ano \| findstr 47823`, or choose another port (same on both ends) |
| Cursor will not push out | ① Is the device row's side correct? ② Is the cursor on the outermost local monitor? ③ Push far enough (about 20 px) |
| Cursor slides over and immediately bounces back | When the other screen is much smaller, edge mapping feels sensitive; that is normal — use the Take over button instead |
| Wrong pairing code | The pairing code is regenerated every time listening starts; check the digits B currently shows |
| "Saved pairing data differs" message | One end was reinstalled or had its config cleared. Use **Clear pairings** in the tray menu, then pair both ends again |
| Chinese (or other IME) input does not work | Injection uses scancodes, equivalent to a real keyboard; if it still misbehaves, switch the input method once on B |
| Clicking in Microsoft Store / Task Manager does nothing | The controlled side lacks administrator rights. Check the start of B's log: "Running with standard privileges" → upgrade B to v0.2.6 or later and click Yes on the UAC prompt; if it says "Running as administrator" and still fails → see limitation 3 |
| After a double-click: `ArgumentOutOfRangeException`, "0 is not a valid value for Value" | Startup crash in v0.2.6 and earlier, triggered when the last exit was in Bluetooth mode. Upgrade to v0.2.7; settings and pairings are kept |
| Input injection rejected message | The foreground window is an elevated window; follow the previous row |
| Autostart log says "fell back to the registry Run key" | The scheduled task could not be created; the reason is in parentheses: "Access denied" → the current Windows account is not an administrator; "Task Scheduler is not available on this system" → the Task Scheduler service is disabled (enable it in `services.msc`). Each logon will then prompt for UAC — click Yes |
| Pasting a file does nothing | Files over 256 MB are skipped; check the log window |
| **Bluetooth cannot connect** | Check the reason in the log: **"The other PC is not responding"** → Bluetooth is off on the other side, out of range (about 10 m) or not paired; **"Nothing is listening on that channel"** → the other side did not click Start listening, or the versions differ; **"The system rejected the Bluetooth connection"** → pair the two PCs in Windows Settings first; **"The Bluetooth adapter is not enabled"** → check the Bluetooth switch, Airplane mode, Device Manager |
| Controlled side shows no Bluetooth address | Bluetooth is unavailable. That line states the reason (with the Windows error code); after turning Bluetooth on, **click the line to retry** — no need to stop listening. LAN use is unaffected |
| No file transfer over Bluetooth | By design: Bluetooth bandwidth is insufficient, so files are skipped with a notice. Switch to LAN to send files |
| Cursor stutters over Bluetooth | ① Too far apart or something in between — move closer; ② Device Manager → Bluetooth adapter → Power Management → untick "Allow the computer to turn off this device to save power"; ③ 2.4 GHz interference near the adapter (USB 3.0 ports, wireless routers) |

The log window records connections, pairing, injection failures and file transfers — check it first when troubleshooting.

---

## 6. Self-test

On either PC run:

```
LinkMouse.exe --selftest
```

It writes `selftest.log` next to the executable and checks: process bitness, `INPUT` struct layout, screen enumeration, protocol encode/decode, layout segmentation, **pairing handshake + encrypted round trip**, rejection of a wrong pairing code, **concurrent encrypted sends from multiple threads**, **queued send (the send path used by Bluetooth)**, **Bluetooth adapter availability**, controlled engine session, **auto-reconnect after disconnect (including restarts of the controlled side)**, **heartbeat keep-alive and timeout cleanup**, the sleep-proof clock, global hook install/uninstall, and current privileges (should be "Administrator"). All PASS means the environment is fine. Running from a command line triggers one UAC prompt.

---

## 7. Build from source

Requires the .NET 8 SDK (on this machine in `C:\Program Files\dotnet`).

```bat
build.cmd
```

Or:

```
dotnet publish src\LinkMouse.App\LinkMouse.App.csproj -c Release -r win-x64 ^
  --self-contained true -p:PublishSingleFile=true ^
  -p:EnableCompressionInSingleFile=true ^
  -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o dist
```

Project layout:

```
src/LinkMouse.Core     protocol, frame codec, ECDH/AES-GCM, coordinates and layout
src/LinkMouse.Win32    global hooks, SendInput injection, monitors/DPI, clipboard sequence
src/LinkMouse.App      WinForms UI, host/controlled engines, discovery, clipboard and file transfer
```

Configuration and pairing data: `%APPDATA%\LinkMouse\config.json` (contains the identity private key — do not share it).
Complete uninstall: delete the exe and that folder; no registry entries are written (if autostart was ticked there is one scheduled task, removed by unticking it).

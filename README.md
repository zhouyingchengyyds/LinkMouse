<div align="center">

<img src="docs/icon.png" width="110" alt="LinkMouse">

# LinkMouse

**One keyboard, one mouse, many Windows PCs.**
Push the cursor past the edge of the screen and it lands on the next machine — as if they shared one monitor.

[![Release](https://img.shields.io/github/v/release/zhouyingchengyyds/LinkMouse?color=2f6fdd&label=release)](https://github.com/zhouyingchengyyds/LinkMouse/releases)
[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D4?logo=windows&logoColor=white)](#)
[![License](https://img.shields.io/github/license/zhouyingchengyyds/LinkMouse?color=green)](LICENSE)
[![Build](https://github.com/zhouyingchengyyds/LinkMouse/actions/workflows/build.yml/badge.svg)](https://github.com/zhouyingchengyyds/LinkMouse/actions/workflows/build.yml)

[中文](README.zh-CN.md) · [User guide](docs/user-guide.md) · [Design notes](docs/design.md) · [Bluetooth evaluation](docs/bluetooth-evaluation.md)

<img src="docs/ui-ip-host.png" width="640" alt="LinkMouse UI">

</div>

---

## What it is

LinkMouse is a **software KVM**: it sends input events, not pixels.

- Push the cursor past the screen edge and it appears on the other machine — clicks, wheel and keyboard all act there
- Push it back and control returns to this machine
- Direct over the LAN (Wi-Fi or Ethernet), or over **Bluetooth** — no router, no account, no internet
- A single portable `.exe` with **no .NET runtime to install** — copy it over, double-click, done

It is not in the same category as remote desktop. RDP / VNC / ToDesk stream your screen, which means encoding latency, colour loss and a local display that goes black. LinkMouse moves a few hundred bytes per second of pointer and key events instead — 5–15 ms latency on a LAN, and both screens stay pixel-perfect at native resolution.

---

## Features

| | |
|---|---|
| **Seamless edge crossing** | Four directions, 20 px push threshold with hysteresis; leave the edge at any height and you arrive at the same height on the other side |
| **Full keyboard takeover** | Forwards scancode + extended flag, so IMEs, Ctrl/Alt/Win chords, key repeat and Caps/Num state all behave |
| **Multiple devices** | One host drives several controlled machines, each placed on its own side (right / left / up / down); several on the same edge are segmented by screen size |
| **Multi-monitor & mixed DPI** | Every machine contributes the union of its screens; physical pixels end to end, so 125% / 150% scaling stays aligned |
| **Clipboard sync** | Text both ways, and **files**: Ctrl+C on A, Ctrl+V on B pastes the file out |
| **Pairing & encryption** | ECDH (P-256) with a 6-digit PIN, then AES-256-GCM on every frame with an incrementing nonce to stop replay |
| **Fail-safe** | Three lost heartbeats, the peer quitting or an unplugged cable hands control back within a second and releases held keys — you never get stranded on the remote |
| **Auto-reconnect** | Known devices stay in the list and reattach on their own; paired devices skip the PIN; a changed IP is still found by machine identity |
| **Bluetooth direct** | No LAN at all? The whole encrypted channel is reused, with TCP swapped for Bluetooth RFCOMM ([evaluation](docs/bluetooth-evaluation.md)) |
| **Elevated windows work** | `highestAvailable` manifest: under an admin account it elevates itself, so Store apps, Task Manager and other UIPI-protected windows accept input |
| **Silent autostart** | A scheduled task at highest privilege starts it to the tray after login — no UAC prompt, and it isn't throttled on battery |
| **Built-in self-test** | `--selftest` runs 19 environment and protocol checks, from hook installation to an encrypted round trip, concurrent sends and reconnect |
| **Bilingual UI** | Chinese on Chinese Windows, English everywhere else; click the **English / 中文** link in the top-right corner, or override with `--lang zh\|en` / `LINKMOUSE_LANG` |
| **Clean uninstall** | No service, no driver, no registry Run key; one click in the tray removes the config and the scheduled task |

---

## Quick start

### 1. Portable, no install

1. Grab `LinkMouse.exe` from [Releases](https://github.com/zhouyingchengyyds/LinkMouse/releases) and put a copy on both machines
2. Run it and click **Yes** on the UAC prompt (admin rights are needed to drive admin windows)
3. On first run, allow it through the firewall for **private networks**
4. On the machine to be controlled: **Controlled · Receive** → **Start listening**, then note the **IP** and the **6-digit code**
5. On the machine with the keyboard: **Host · Control** → enter the IP (or hit **Scan**) → **Connect** → type the code
6. Push the cursor past the screen edge

The UI is Chinese on Chinese Windows and English elsewhere. Click the **English** / **中文** link in the top-right corner to switch (saved and applied via a quick restart), or force either with `LinkMouse.exe --lang zh` / `--lang en` (or the `LINKMOUSE_LANG` environment variable).

Pairing is one-time. Full step-by-step with screenshots, Bluetooth setup and the troubleshooting table is in the **[user guide](docs/user-guide.md)** ([中文](docs/user-guide.zh-CN.md)).

### 2. Build from source

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0):

```bat
build.cmd
```

Or directly:

```bash
dotnet publish src/LinkMouse.App/LinkMouse.App.csproj -c Release -r win-x64 \
  --self-contained true \
  -p:PublishSingleFile=true \
  -p:EnableCompressionInSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -o dist
```

The output is `dist/LinkMouse.exe`, a self-contained single file of about 70 MB.

---

## How it works

Three things have to hold: **capture without losing events, move them fast, inject them cleanly.**

```mermaid
flowchart LR
  subgraph A["Host A · physical keyboard and mouse"]
    direction TB
    HK["WH_MOUSE_LL / WH_KEYBOARD_LL<br/>low-level hooks, own thread + message pump"]
    Q["ring buffer<br/>callback only enqueues, no I/O"]
    V["virtual pointer + edge test<br/>20px threshold / 8px dead zone / 150ms cooldown"]
    ENC["frame encode + AES-256-GCM"]
    HK --> Q --> V --> ENC
  end

  subgraph B["Controlled B"]
    direction TB
    DEC["decrypt + decode"]
    INJ["SendInput<br/>absolute coords + KEYEVENTF_SCANCODE"]
    DEC --> INJ
  end

  ENC ==>|"TCP :47823 (NoDelay)<br/>or Bluetooth RFCOMM"| DEC
```

The parts that actually decide whether this works — each one learned the hard way:

- **Never do I/O in a hook callback.** A low-level hook callback slower than ~1 ms gets the hook *silently uninstalled* by Windows — the mouse just dies, with no error anywhere. So the callback only tags injected events, enqueues and returns, and a watchdog reinstalls the hook if it vanishes.
- **Tag your own injections** with `dwExtraInfo = 0x4C4D4F55`, or the hook re-captures them and you build a feedback loop.
- **Edge testing uses a virtual pointer, not the system cursor.** While local, the virtual pointer follows the real cursor; while remote, it keeps accumulating in the target's coordinate space.
- **Proportional landing**: `t = (y - edgeTop) / edgeHeight` — the height you leave at is the height you arrive at, which holds across different resolutions.
- **Absolute coordinate injection** is immune to "Enhance pointer precision" acceleration, so nothing drifts.
- **Pointer events are latest-value-wins** — under network jitter you drop intermediate frames instead of building a backlog; key events get their own reliable queue.

Design rationale, DPI handling, fail-safe design, risks and milestones: **[docs/design.md](docs/design.md)** ([中文](docs/design.zh-CN.md)).

---

## Protocol & security

Frames are `[4B length][1B type][payload]`, little-endian. TCP 47823 by default, UDP discovery on 47824.

| Type | Name | Meaning |
|---|---|---|
| `0x01` | Hello | Version, machine name, role, screen rectangle, DPI |
| `0x02/0x03` | AuthChallenge / Response | ECDH public keys + PIN proof |
| `0x04` | AuthResult | Success + session key confirmation |
| `0x10` | PointerAbs | Physical-pixel coordinates in the target screen |
| `0x11` | PointerRel | Relative delta (fallback mode) |
| `0x12/0x13` | Button / Wheel | Buttons and wheel, horizontal included |
| `0x14` | Key | Scancode + extended flag + down/up |
| `0x1F` | Batch | Batched frames under high frequency |
| `0x20` | Clipboard | UTF-8 text / file manifest |
| `0x30/0x31` | Heartbeat / Stats | 1 s heartbeat, latency stats |
| `0x40` | ReturnRequest | Reverse crossing, asks for control back |

**Security model**:

1. First pairing: the host shows a 6-digit PIN, the client types it, and both sides run ECDH (P-256). `HKDF(shared, salt=PIN, info=transcript)` derives the session key
2. Credentials are sealed with **DPAPI** on the local machine, so reconnecting needs no PIN
3. Transport is **AES-256-GCM** with an incrementing per-frame nonce, which stops replay and tampering
4. LAN only. No outbound connections, no telemetry, no accounts, no cloud

> **About antivirus**: global keyboard and mouse hooks plus `SendInput` are the signature of a keylogger, so false positives are expected. The code is fully open source and auditable: **nothing is recorded, persisted or transmitted** — the log holds connection state and error reasons only. Add it to your allowlist.

---

## Known limitations

These are Windows security boundaries, not bugs, and there are no plans to work around them:

| Limitation | Why |
|---|---|
| UAC prompts, the lock screen and Ctrl+Alt+Del can't be driven | The secure desktop rejects input from ordinary processes; it would take a SYSTEM service. When you hit one, `Ctrl + Alt + Space` pulls control back |
| Windows running as SYSTEM don't receive input | Their integrity level sits above admin — by Windows design |
| Some games, anti-cheat and full-screen exclusive apps don't respond | They use Raw Input or block synthetic input; no workarounds are attempted |
| The local cursor parks at screen centre while you drive the remote | It is pinned there as the anchor for delta; harmless in practice |
| Clipboard syncs text and files only | Images and rich text are not supported yet |
| No file transfer over Bluetooth, slight pointer lag | Bluetooth tops out at 100–200 KB/s; clipboard text works as usual |
| Windows only | macOS and Linux are on the roadmap; the code already has the abstraction |

---

## Self-test

When something misbehaves, run the built-in self-test before guessing:

```
LinkMouse.exe --selftest
```

It writes `selftest.log` next to the executable. The 19 checks cover: process bitness, `INPUT` struct layout, screen enumeration, protocol encode/decode, layout segmentation, the pairing handshake, an encrypted round trip, rejection of a wrong PIN, **concurrent encrypted sends from multiple threads**, queued sends, Bluetooth adapter availability, the controlled-side session, reconnect, heartbeat timeout recovery, a clock that ignores sleep, hook install/uninstall and current privileges. All PASS means the environment is fine.

---

## Roadmap

- [x] v0.2 — edge crossing, encrypted pairing, clipboard sync, multiple devices, multi-monitor
- [x] v0.2.5 — fixed the concurrent-nonce race (the root cause of dropped connections), heartbeat moved to a sleep-proof clock, auto-reconnect
- [x] v0.2.6 — UIPI permission fix, autostart moved to the scheduled task
- [x] v0.2.7 — fixed a startup crash in Bluetooth mode (`ArgumentOutOfRangeException`)
- [ ] Clipboard images / rich text
- [ ] Visual layout editor (drag screens into place)
- [ ] Over the internet (relay server)
- [ ] macOS / Linux support

---

## Documentation

| Document | Contents |
|---|---|
| [User guide](docs/user-guide.md) · [中文](docs/user-guide.zh-CN.md) | Step-by-step setup, Bluetooth, shortcuts, limitations, full troubleshooting table |
| [Design notes](docs/design.md) · [中文](docs/design.zh-CN.md) | Technology choices, architecture, coordinates and DPI, fail-safe design, protocol draft, risks |
| [Bluetooth evaluation](docs/bluetooth-evaluation.md) · [中文](docs/bluetooth-evaluation.zh-CN.md) | Cost comparison of Bluetooth PAN / RFCOMM / BLE and the path taken |

---

## Project layout

```
LinkMouse/
├── src/
│   ├── LinkMouse.App/     WinForms app (Host + Client roles, tray, config, self-test)
│   ├── LinkMouse.Core/    protocol, frame codec, ECDH/AES-GCM, input model
│   └── LinkMouse.Win32/   hooks, injection, screens/DPI, Bluetooth
├── docs/                  screenshots and documents
├── build.cmd              single-file publish script
└── dist/                  build output (not tracked)
```

About 9,200 lines of C#, no third-party NuGet dependencies.

---

## License

[MIT](LICENSE) © 2026 zhouyingchengyyds

If it saved you a KVM switch, a ⭐ is welcome.

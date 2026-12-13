<div align="center">

<img src="docs/icon.png" width="110" alt="LinkMouse">

# LinkMouse

**One keyboard, one mouse, many Windows PCs.**
Push the cursor past the edge of the screen and it lands on the next machine — as if they shared one monitor.

[![Release](https://img.shields.io/github/v/release/zhouyingchengyyds/LinkMouse?color=2f6fdd&label=release)](https://github.com/zhouyingchengyyds/LinkMouse/releases)
[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D4?logo=windows&logoColor=white)](#)
[![License](https://img.shields.io/github/license/zhouyingchengyyds/LinkMouse?color=green)](LICENSE)

[中文](README.md) · [User guide (CN)](docs/使用说明.md) · [Design notes (CN)](docs/DESIGN.md)

<img src="docs/ui-ip-host.png" width="640" alt="LinkMouse UI">

</div>

---

## What it is

A software KVM for Windows. It sends **input events, not pixels**.

RDP / VNC / ToDesk stream your screen, which means encoding latency, colour loss, and a locked local display. LinkMouse moves a few hundred bytes per second of pointer and key events instead — 5–15 ms latency on a LAN, both screens stay pixel-perfect at native resolution.

No account, no cloud, no telemetry, no internet required. A single 70 MB self-contained `.exe` — no .NET runtime to install.

## Features

- **Seamless edge crossing** — four directions, 20 px push threshold with hysteresis, proportional landing point so mismatched resolutions line up naturally
- **Full keyboard takeover** — raw scancode + extended flags, so IMEs, Ctrl/Alt/Win chords, key repeat and Caps/Num state all behave
- **Multiple clients** — place each remote screen on any side of the host; several on one edge are segmented by screen size
- **Multi-monitor & mixed DPI** — everything in physical pixels, correct at 125% / 150% scaling
- **Clipboard sync** — text both ways, and **files**: Ctrl+C on A, Ctrl+V on B
- **ECDH + PIN pairing, AES-256-GCM** — per-frame incrementing nonce, replay-safe; credentials sealed with DPAPI
- **Fail-safe by design** — three lost heartbeats, a quit or an unplugged cable releases control within a second and un-sticks held keys. `Ctrl+Alt+Space` always pulls control home
- **Auto-reconnect** — paired devices stay in the list and reattach on their own, even after a DHCP change
- **Bluetooth transport** — no LAN at all? TCP is swapped for RFCOMM underneath the same encrypted channel
- **Elevated windows work** — `highestAvailable` manifest, so Task Manager and Store apps accept injected input (UIPI)
- **Silent autostart** — scheduled task at highest privilege, no UAC prompt at login
- **`--selftest`** — 19 built-in checks from hook installation to concurrent encrypted frame sends

## Quick start

1. Grab `LinkMouse.exe` from [Releases](https://github.com/zhouyingchengyyds/LinkMouse/releases) and copy it to both machines
2. Run it, accept the UAC prompt, allow it through the firewall (private networks)
3. On the machine to be controlled: **Controlled · receive** → **Start listening**, note the IP and 6-digit code
4. On the machine with the keyboard: **Host · control** → enter the IP (or hit **Scan**) → **Connect** → type the code
5. Push the cursor past the edge

Pairing is one-time. Full step-by-step (in Chinese, with troubleshooting tables) is in [docs/使用说明.md](docs/使用说明.md).

### Build from source

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```bash
dotnet publish src/LinkMouse.App/LinkMouse.App.csproj -c Release -r win-x64 \
  --self-contained true \
  -p:PublishSingleFile=true \
  -p:EnableCompressionInSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -o dist
```

## How it works

```mermaid
flowchart LR
  subgraph A["Host A"]
    HK["WH_MOUSE_LL / WH_KEYBOARD_LL<br/>low-level hooks, own thread + pump"] --> Q["ring buffer<br/>callback enqueues only"]
    Q --> V["virtual pointer + edge test<br/>20px threshold / dead zone"]
    V --> ENC["frame encode + AES-256-GCM"]
  end
  subgraph B["Controlled B"]
    DEC["decrypt + decode"] --> INJ["SendInput<br/>absolute coords + scancodes"]
  end
  ENC ==>|"TCP :47823 (NoDelay) or Bluetooth RFCOMM"| DEC
```

The parts that actually decide whether this works:

- **Never do I/O in a hook callback.** A low-level hook callback slower than ~1 ms gets the hook *silently uninstalled* by Windows — the mouse just dies with no error. So the callback only tags injected events, enqueues, and returns. A watchdog reinstalls the hook if it vanishes.
- **Tag your own injections** with `dwExtraInfo = 0x4C4D4F55`, or you create a feedback loop.
- **Edge testing uses a virtual pointer**, not the system cursor, so the remote position keeps accumulating in the target's coordinate space.
- **Proportional landing**: `t = (y - edgeTop) / edgeHeight` — exit height maps to entry height across different resolutions.
- **Absolute coordinate injection** bypasses pointer acceleration entirely, so nothing drifts.
- **Pointer events are latest-value-wins**; key events get their own reliable queue.

Design rationale, DPI handling, failure modes and the protocol draft: [docs/DESIGN.md](docs/DESIGN.md) (Chinese).

## Security model

ECDH P-256 with a 6-digit PIN binding via `HKDF(shared, salt=PIN, info=transcript)`, then AES-256-GCM with an incrementing per-frame nonce. Credentials sealed locally with DPAPI. LAN-only, no outbound connections, no analytics.

> Antivirus will occasionally flag it: global hooks plus `SendInput` are the signature of a keylogger. It is open source — nothing is recorded, persisted, or transmitted. Log output is connection state and error reasons only.

## Known limitations

UAC secure desktop, the lock screen and Ctrl+Alt+Del can't be reached (needs a SYSTEM service). SYSTEM-level windows and anti-cheat/raw-input games ignore synthetic input. Local cursor parks at screen centre while you drive the remote (it's the anchor for delta). Clipboard handles text and files, not images.

## License

[MIT](LICENSE) © 2026 zhouyingchengyyds

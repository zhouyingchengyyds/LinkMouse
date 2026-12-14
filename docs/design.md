# LinkMouse — Design Notes

> 中文：[设计方案](design.zh-CN.md)

> Goal: two PCs on the same Wi-Fi sharing one keyboard and mouse; the pointer crosses the screen edge and enters the other PC.
> Version: v0.2.7 · 2026-12-02
>
> This document is the **plan written at design time**, preserving the original reasoning (including the trade-offs and risk judgements of that moment).
> Where implementation differs from the plan, it is noted below; the actual code in `src/` is authoritative.

## Progress

| Phase | Status | Notes |
|---|---|---|
| M0 Skeleton | ✅ Done | Solution, tray, config, logging, single instance |
| M1 Input path | ✅ Done | Hook capture → TCP → SendInput injection; hotkey switching; automatic return on disconnect |
| M2 Seamless crossing | ✅ Done | Four-direction edge detection, 20 px push threshold + hysteresis, return-edge mapping, multi-device segmentation by size |
| M3 Productisation | ✅ Done | ECDH + pairing code + AES-256-GCM; UDP discovery; clipboard text/file sync both ways; one host, many controlled PCs; multi-monitor |
| M4 Polish | ✅ Done | Single-file publish, autostart, tray, self-test (12 checks), user guide and troubleshooting table |
| M5 Stability fixes v0.2.5 | ✅ Done | Fixed the SecureChannel concurrent-nonce race (root cause of disconnects); heartbeat moved to a sleep-proof clock; host auto-reconnect + device list rework + controlled auto-listen; high-DPI scaling; self-test grew to 17 checks |
| M6 Privilege fix v0.2.6 | ✅ Done | Manifest changed to `highestAvailable`: auto-elevates under an administrator account, so Microsoft Store and other elevated windows can be controlled (root cause of the UIPI limitation); autostart moved to Task Scheduler (Schedule.Service COM, highest privileges + interactive token + no time limit + runs on battery), falling back to the Run key when unavailable; old Run keys migrate automatically |
| M7 Startup crash fix v0.2.7 | ✅ Done | After exiting in Bluetooth mode, the next launch always crashed (`ArgumentOutOfRangeException`: assigning 0 to a port box whose minimum was 1024). Root cause: at startup the transport index did not change, so `SelectedIndexChanged` never fired and the port range never switched to Bluetooth. Reworked to not rely on events — set the range first, then the value; also fixed the missed "BT address / Channel" labels and "Scan" disabling at startup; `Port` outside 1024–65535 falls back to the default port |

Confirmed scope: **Windows only**; v1 includes **clipboard sync + file transfer + one host, many controlled PCs**.

Differences between implementation and plan:
- UI uses **WinForms** instead of WPF — tray icon, single-file publishing and code size are all cheaper, and the UI needs are light.
- "Drag-and-drop file transfer" became **clipboard file sync**: copy a file → automatically transferred to the peer → paste with Ctrl+V. Cross-screen dragging has no system-level interface on Windows; forcing it means simulating it, with a worse experience.
- No MSI installer; delivery is a portable single file plus an autostart toggle.

Deliverable: `dist\LinkMouse.exe` (about 70 MB self-contained single file, no runtime to install).

---

## 1. Goals and non-goals

### Goals
- The cursor leaves A's screen edge and appears at the corresponding edge of B's screen, with no key press and no window switching
- The keyboard follows the PC that has the cursor (keys go wherever the cursor is)
- Support: left/right/middle buttons, wheel, horizontal wheel, every key (including Chinese IME pinyin, Ctrl/Alt/Win chords, key repeat)
- On disconnect, exit or sleep, return control to the local PC **immediately** — never lock the user out
- LAN auto-discovery + PIN pairing + end-to-end encryption

### Non-goals (out of v1 scope)
- No video streaming (not remote desktop / not screen mirroring)
- No crossing the internet (same subnet only; cross-network needs a relay server, deferred to v2)
- No macOS / Linux support (abstraction layer kept in code, to be extended in v2)
- No one-host-many-controlled simultaneously online (v2)
- Cannot drive the UAC secure desktop, the lock screen or Ctrl+Alt+Del (Windows limitation, see §8)
- Anti-cheat games and some full-screen exclusive apps reject injection (see §8)

---

## 2. Why "software KVM" and not something else

| Approach | Principle | Verdict |
|---|---|---|
| Remote desktop (RDP / VNC / ToDesk) | Stream video + input | Encoding latency, compression artefacts, resolution issues, and the local screen goes black/locked. **Does not meet the "seamless" requirement** |
| Hardware KVM / switch | Physically switch USB + video | Must buy hardware, plug cables, and it is still "switching", not "seamless" |
| **Software KVM (this approach)** | A captures local input → sends events over the network → B injects with system APIs | Only a few hundred bytes per second, 5–15 ms latency, truly seamless pointer. Synergy / Deskflow / PowerToys Mouse Without Borders take the same route |
| Existing tools | PowerToys "Mouse without Borders" / Deskflow | If you need it now, install PowerToys first; building our own buys no accounts, customisation (custom hotkeys, layouts, later clipboard/files, internal distribution) |

Technically fully feasible; the core is three things: **capture reliably, move fast, inject cleanly**.

---

## 3. Technology choices

| Layer | Choice | Reason |
|---|---|---|
| Language / runtime | **C# / .NET 8** | P/Invoke to Win32 (hooks, SendInput, multi-monitor, DPI) is most convenient; single-file publishing is simple |
| UI | **WinForms** (tray + one window) | Light requirements; avoids XAML and WPF dependencies; `NotifyIcon` is native |
| Transport | TCP (`NoDelay`) + custom binary frames; UDP broadcast for discovery | LAN TCP latency 1–4 ms, and reliability is less worrisome than UDP; pointer events use "latest-value coalescing" to avoid backlog |
| Encryption | ECDH(P-256) + PIN binding → AES-256-GCM | No certificate infrastructure; pairing is trust |
| Packaging | `PublishSingleFile` self-contained exe (about 70 MB, no runtime to install) | Double-click on both machines; copy to a USB stick and it installs |

---

## 4. Architecture

Each machine has both capabilities and chooses a role at launch (the choice can be remembered):

- **Host**: has the physical keyboard and mouse; captures input, detects edges, encodes and sends
- **Controlled (Client)**: decodes, injects, reports status back

### Module breakdown

```
LinkMouse.App (WinForms, tray)
├── LinkMouse.Win32       P/Invoke layer
│   ├── LowLevelHook      WH_MOUSE_LL / WH_KEYBOARD_LL (own thread + message pump)
│   ├── Injector          SendInput (absolute coordinates / scancode / unicode)
│   ├── ScreenInfo        EnumDisplayMonitors + DPI (PerMonitorV2)
│   └── PowerAndSession   lock/sleep/session-change monitoring
├── LinkMouse.Core
│   ├── Layout            virtual desktop layout model + edge mapping + hysteresis
│   ├── Protocol          frame encode/decode, batches, heartbeats
│   ├── Discovery         UDP 47824 broadcast/reply
│   ├── Crypto            ECDH + HKDF + AES-GCM
│   └── Pairing           PIN pairing, fingerprint check, local credentials (DPAPI)
└── LinkMouse.UI          tray, pairing, layout editor, settings, status panel
```

### Data flow (one mouse move)

1. Host's `WH_MOUSE_LL` callback receives dx/dy → only enqueues (**never does I/O**)
2. A worker thread updates the virtual pointer position and checks whether it crosses an edge that "has a neighbour"
3. Not crossed: the event passes through and the local cursor moves normally. Crossed: the event is swallowed and state switches to REMOTE
4. Encode as `PointerAbs` (physical-pixel coordinates in the target screen) → coalesce and send one frame every 6–8 ms
5. Client decodes → `SendInput(MOUSEEVENTF_MOVE|ABSOLUTE|VIRTUALDESK)` injects
6. Client sends heartbeats (1 s) and latency stats; pointer crosses back over the original edge → return request → Host switches back to LOCAL

---

## 5. Key mechanisms (details that decide success)

### 5.1 Capture and interception
- Low-level hooks must have a message loop on **the thread that installed the hook**; run `GetMessage` on a dedicated thread
- The callback only: checks the injection tag → enqueues into a lock-free ring buffer → `return 1` (swallow) or `CallNextHookEx` (pass through)
- Must return in < 1 ms, otherwise Windows **silently removes** the hook (`LowLevelHooksTimeout`); keep a watchdog that periodically checks and reinstalls it
- Events we inject ourselves carry the magic `dwExtraInfo = 0x4C4D4F55`; the callback recognises and passes them through, avoiding a feedback loop

### 5.2 Seamless crossing algorithm
- Each machine describes its monitor set as one rectangle (union of all screens); layout uses "relative placement + per-screen scale" and allows different resolutions
- Edge tests use a **virtual pointer** (not the system cursor): in LOCAL the virtual pointer follows the real cursor; in REMOTE it keeps accumulating in the target screen's coordinate space
- Landing position on the target screen is mapped proportionally: `t = (y - edgeTop) / edgeHeight`, so the height you leave at is the height you arrive at
- **Hysteresis**: 8 px dead zone + 150 ms cooldown prevent jitter at the edge; returning requires crossing the target screen's "entry edge" in the opposite direction
- The keyboard does not test edges separately: in REMOTE everything is forwarded; a hotkey can temporarily pin the keyboard locally (useful for IMEs/passwords)

### 5.3 Coordinates and DPI (the most bug-prone part)
- The process manifest declares **PerMonitorV2**; the whole chain uses **physical pixels** only
- Host sends absolute coordinates in the target screen's virtual desktop; Client converts with `SM_XVIRTUALSCREEN / XVIRTUALSCREEN / CXVIRTUALSCREEN` to 0–65535
- Absolute movement is unaffected by the "Enhance pointer precision" acceleration curve, so nothing drifts; relative mode is only a fallback

### 5.4 Keyboard
- Forward **scanCode + extended flag**; Client injects with `KEYEVENTF_SCANCODE` → IMEs, keyboard layouts and key chords behave normally
- Caps/Num/Scroll state must be synchronised (read `GetKeyState` on key down and send it along; emit toggle events when needed)
- Plain text input (later clipboard paste / direct Chinese input) uses `KEYEVENTF_UNICODE`

### 5.5 Fail-safe (mandatory)
- Three lost heartbeats → immediately LOCAL, show a tray notification
- Host lock / sleep / user switch → immediately LOCAL and disconnect
- Global emergency hotkey `Ctrl+Alt+Space`: pulls control back immediately in any state
- Single-instance mutex; Client cannot enter REMOTE while not connected

---

## 6. Protocol draft

Frame format: `[4B length][1B type][payload]`, little-endian; a batch frame may contain several events.

| Type | Name | Meaning |
|---|---|---|
| 0x01 | Hello | Version, machine name, role, screen rectangle, DPI |
| 0x02/0x03 | AuthChallenge / Response | ECDH public keys + PIN proof |
| 0x04 | AuthResult | Success + session key confirmation |
| 0x10 | PointerAbs | x, y (physical pixels in target screen), u16×2 |
| 0x11 | PointerRel | dx, dy (fallback mode) |
| 0x12 | Button | button, down/up |
| 0x13 | Wheel | delta, horizontal |
| 0x14 | Key | scanCode, flags, down/up |
| 0x1F | Batch | count + N events (under high frequency) |
| 0x20 | Clipboard | UTF-8 text (optional in v1) |
| 0x30/0x31 | Heartbeat / Stats | 1 s heartbeat, latency and dropped-frame stats |
| 0x40 | ReturnRequest | Pointer crossed back over the edge, asks for control back |

Ports: TCP **47823**, UDP discovery **47824**. First launch needs a firewall allow rule (add a `netsh advfirewall` rule as administrator at install time, or prompt the user to click "Allow access").

---

## 7. Security

1. First pairing: Host shows a 6-digit PIN; Client types it, both sides run ECDH, and derive the session key with `HKDF(shared, salt=PIN, info=transcript)`; both sides show the same 4-digit verification code to prevent man-in-the-middle
2. Afterwards: credentials are stored locally encrypted with DPAPI, so reconnecting needs no PIN; settings offer "unpair"
3. Transport: AES-256-GCM with an incrementing per-frame nonce, preventing replay
4. Listens on LAN segments only; optional manual IP allowlist

---

## 8. Known limitations (stated up front to avoid disputes at acceptance)

| Limitation | Reason | Response |
|---|---|---|
| Elevated windows do not receive injection | UIPI integrity-level isolation | **Solved in v0.2.6**: manifest `highestAvailable`, auto-elevates under an administrator account (one UAC prompt when launched manually); autostart via Task Scheduler has no prompt. Standard accounts cannot elevate and remain affected |
| Service windows running as SYSTEM do not receive injection | Integrity level above administrator | Very few system components; documented |
| UAC prompts / lock screen / Ctrl+Alt+Del cannot be operated | Secure desktop rejects ordinary injection; needs a SYSTEM service | Explicitly unsupported in v1; use the hotkey to return locally |
| Some games, anti-cheat, full-screen exclusive apps do not respond | Use Raw Input or block synthetic input | Documented; no bypass attempted |
| Antivirus may flag it as a "keylogger" | Global hooks + SendInput are typical traits | Open-source and auditable, captures without writing to disk, self-signed certificate and allowlisting instructions |
| Wi-Fi jitter makes the pointer feel rough | Wireless power saving, 2.4 GHz interference | Recommend 5 GHz; docs explain disabling NIC power saving; settings show live latency |

---

## 9. Milestones and acceptance

| Phase | Content | Acceptance criteria |
|---|---|---|
| **M0** Skeleton (0.5 d) | Solution, tray, config, logging, single instance | Double-click starts; tray has a menu; logs are readable |
| **M1** Input path (1–1.5 d) | Manual IP connection; capture → transport → injection; hotkey switching (no edges yet) | Type Chinese into Notepad on B with A's keyboard, drag windows, scroll; subjective latency < 20 ms |
| **M2** Seamless crossing (1–2 d) | Layout editor (draggable screens), two-way edge crossing, interception, hysteresis, emergency hotkey, return on disconnect | Drag a window on B leftward onto A; the window follows smoothly without sticking or jitter |
| **M3** Productisation (~2 d) | PIN pairing + encryption, UDP discovery, firewall rules, clipboard text, autostart, multi-monitor/mixed DPI, auto-reconnect, status panel | A new PC pairs in under 3 minutes; unplugging the network returns control within 1 s |
| **M4** Polish (1–2 d) | Single-file publish, install script, user guide, 30-minute stress test, privilege self-check wizard | Copy to two clean machines and double-click; no .NET dependency |

**No second PC is needed during development**: two instances on one machine (different ports) + loopback can verify protocol and injection; real machines are for integration testing.

---

## 10. Risks and mitigations

| Risk | Impact | Mitigation |
|---|---|---|
| Hook callback times out and Windows removes it | Keyboard/mouse suddenly dead | Callback only enqueues + watchdog check |
| High-rate events flood TCP | Cursor trails, growing latency | Pointer events "latest value wins"; key events use a separate reliable queue |
| Mixed-DPI coordinate mismatch | Pointer lands off-target | Physical pixels throughout + log screen rectangles at startup for self-check |
| Injection failure goes unnoticed | User thinks the app is broken | Check return value on every injection; notify after repeated failures |
| Locked out on the remote PC | Cannot operate the local PC | Three safeguards: hotkey, heartbeat timeout, tray "Force return control" |

---

## 11. Directory structure

Planned structure (**the actual implementation differs**, see the next section):

```
共享鼠标键盘/
├── PLAN.md
├── src/
│   ├── LinkMouse.App/          WPF main app (Host + Client roles)
│   ├── LinkMouse.Core/         protocol, layout, crypto, discovery
│   └── LinkMouse.Win32/        hooks, injection, screens, DPI
├── tests/
│   └── LinkMouse.Tests/        layout mapping, frame codec, loopback integration
└── docs/
    ├── 使用说明.md
    └── 排错.md
```

---

## 12. Implementation vs plan (added afterwards)

| Plan | Actual | Reason |
|---|---|---|
| UI with WPF | **WinForms** | Tray icon, single-file publishing and code size are all cheaper; the UI needs are light |
| Separate `tests/LinkMouse.Tests` project | **None**; replaced by built-in `--selftest` (19 checks) | The core risks live in the real local environment (can hooks install, can the encrypted channel round-trip, concurrent nonces, reconnects); xunit cannot assert those, only real machines can |
| Drag-and-drop file transfer | **Clipboard file sync** (Ctrl+C → Ctrl+V) | Cross-screen dragging has no system-level interface on Windows; simulating it gives a worse experience |
| Folder `PLAN.md` | Renamed to `docs/design.zh-CN.md` (English: `docs/design.md`) | After open-sourcing, the root is reserved for the README |
| Separate `docs/排错.md` | Merged into chapter 5 of `docs/user-guide.zh-CN.md` (English: `docs/user-guide.md`) | Splitting it into two files made it harder to search |
| LAN only | Added **Bluetooth RFCOMM** transport | The protocol layer only knows `Stream`, so swapping the link cost almost nothing; see `docs/bluetooth-evaluation.zh-CN.md` (English: `docs/bluetooth-evaluation.md`) |
| No MSI planned | Portable single file + tray uninstall | Zero-install is a core experience advantage for this kind of tool |

---

## 13. Future directions

The v1 scope is fully delivered (M0–M7). Candidate directions after that, ordered by value:

1. **Clipboard images / rich text** — only text and files sync today; images are the most frequent gap
2. **Visual layout editor** — currently a Right/Left/Top/Bottom drop-down; complex multi-monitor arrangements need drag-and-drop placement
3. **Across the internet** — requires a relay server, involving NAT traversal and bandwidth cost; last on the list
4. **macOS / Linux** — `LinkMouse.Core` already has no Windows dependency; what is missing is hooks and injection per platform

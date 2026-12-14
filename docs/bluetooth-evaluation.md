# Bluetooth Feasibility Evaluation

> 中文：[蓝牙接入可行性评估](bluetooth-evaluation.zh-CN.md)

> Evaluated: LinkMouse 0.2.6 (.NET 8.0-windows / WinForms)
> Goal: let two PCs share one keyboard and mouse over Bluetooth (no LAN, no router, no cables)
> This document is an evaluation only; it contains no code changes

---

## 1. Conclusion

**Technically feasible, but the three routes differ in cost by an order of magnitude, and none of them is "flip a switch".**

| Option | Principle | Lines of code | Latency | Verdict |
|---|---|---|---|---|
| A. Bluetooth PAN (virtual adapter) | IP over Bluetooth, reusing existing TCP | 0–40 lines | 3–10 ms | **Worth a zero-cost trial first, not suitable as the shipping solution** |
| B. Bluetooth RFCOMM direct | Open a Bluetooth socket directly, wrap it as a Stream | about 550–750 lines | 5–15 ms | **The only reliable option** |
| C. BLE GATT | Read/write low-energy characteristics | — | 30–100 ms | Not suitable, not recommended |

Recommended path: **spend half an hour first checking whether A works** (no code changes, pure system configuration); once the Bluetooth link itself is confirmed reachable between the two machines, decide whether to invest in B.
If A fails because of PAN configuration, B is the only deliverable option.

---

## 2. Current state: this architecture is very friendly to Bluetooth

The key fact: **the protocol layer only knows `Stream`, not TCP.**

| Location | Code | Note |
|---|---|---|
| `Crypto.cs:217-234` | `public SecureChannel(Stream stream, ...)` | The encrypted channel depends only on Stream |
| `Crypto.cs:255` | `_stream.Write(frame, 0, frame.Length)` | Synchronous blocking write |
| `Protocol.cs:86` | `Frames.TryRead(Stream stream, ...)` | Frame parsing depends only on Stream |
| `HostEngine.cs:1043` | `var stream = tcp.GetStream()` | The only place a TCP connection appears |
| `ClientEngine.cs:328` | `var stream = _tcp.GetStream()` | Same, on the controlled side |

In other words, as long as the Bluetooth link can be wrapped as a `Stream` implementing synchronous `Read` / `Write`, **everything above it is reused**: ECDH handshake, pairing-code verification, AES-GCM encryption, frame encode/decode, pointer/key/wheel, clipboard, file transfer, heartbeats, auto-reconnect — not a single line needs changing.

This is the fundamental reason the project can be adapted. Most similar tools embed TCP directly in business logic, raising the adaptation cost by an order of magnitude.

### Existing parameters to be aware of

| Parameter | Value | Where | Impact on Bluetooth |
|---|---|---|---|
| Heartbeat interval | 1000 ms | `HostEngine.cs:205` | Good: keeps waking the Bluetooth link |
| Heartbeat timeout | 8000 ms | `HostEngine.cs:117` | Should tolerate Bluetooth jitter; needs real-world testing |
| File chunk size | 48 KB | `FileTransfer.cs:8` | **On the large side**; must be lowered for Bluetooth |
| Single frame limit | 1 MB | `Protocol.cs:73` | Needs an extra limit for Bluetooth |
| Pointer refresh throttle | 3 ms | `HostEngine.cs:538` | Already coalesces redundant moves; friendly to Bluetooth |
| Local address filter | Drops 169.254.* | `NetworkInfo.cs` | **The main obstacle for option A** |

---

## 3. Option A: Bluetooth PAN (virtual adapter)

### Principle

Windows Bluetooth PAN creates a virtual adapter in the system ("Bluetooth Network Connection") carrying standard IP. From the application's point of view it is an ordinary adapter; `TcpListener` / `TcpClient` work as usual.

### Two sub-paths with very different costs

**A1. Via ICS sharing (try this first)**

On one machine share an internet-connected adapter with the Bluetooth adapter:

> Control Panel → Network Connections → right-click "WLAN" → Properties → Sharing →
> tick "Allow other network users to connect through this computer's Internet connection" → choose "Bluetooth Network Connection"

ICS usually assigns `192.168.137.1/24` to the Bluetooth adapter; the other end joins the PAN and receives `192.168.137.x`.

**In this case the existing app works with zero changes**: just enter the peer's `192.168.137.x` in the UI.

**A2. Without ICS (pure PAN)**

Bluetooth PAN gets no DHCP and falls back to `169.254.x.x` (APIPA). `NetworkInfo.GetLocalAddresses()` has a line that specifically drops them:

```csharp
// 169.254.x.x is a temporary address without DHCP; the peer usually cannot reach it
if (ip.StartsWith("169.254.", StringComparison.Ordinal))
    continue;
```

Result: the Bluetooth adapter does not appear in the "Local address" list at all, and the user cannot copy it. Supporting this path requires:

1. In `NetworkInfo`, allow `169.254.*` for Bluetooth-type adapters and tag `Kind` as "Bluetooth"
2. Allow the user to type any IP manually (the input box may have restrictions today; verify)
3. Sort the Bluetooth adapter last so it does not steal the default

About 30–40 lines, low risk.

### Pros

- Reuses the entire existing codebase and existing tests
- No P/Invoke to write
- Can **verify link reachability today with system settings alone**

### Cons (why it is not recommended as the shipping solution)

1. **One side must act as an ICS hotspot**; this configuration is notoriously fragile on Windows and often fails silently after reboots, network changes or adapter driver updates, leaving users unable to diagnose it
2. Windows support for "acting as a NAP host" is a legacy feature found only in Control Panel, not in the Settings app
3. If the Bluetooth adapter driver is BLE-only (some integrated adapters on newer platforms), PAN is unavailable outright
4. What the user sees is "two IP addresses", which does not match the concept of "a Bluetooth connection"; the product story breaks

---

## 4. Option B: Bluetooth RFCOMM direct

### Principle

Bypass the IP stack and open a stream socket directly on Winsock's Bluetooth address family:

```
socket(AF_BTH=32, SOCK_STREAM, BTHPROTO_RFCOMM=3)
```

After both ends are paired, the server `bind`s + `listen`s on some RFCOMM channel, the client `connect`s to the peer's Bluetooth MAC + channel number, and from then on it is a bidirectional byte stream with exactly the same semantics as TCP.

### Why it works

1. **No SDP service registration needed**. Both ends have LinkMouse installed; the server scans channels 1–30 starting from 5, the client tries them in order and uses the first that connects. This saves `WSASetService` + assembling binary SDP records (roughly 200 lines and a lot of debugging).
2. **Authentication fully reused**. RFCOMM has link-layer encryption, but that is "device-level trust"; LinkMouse's own ECDH + pairing code is "application-level trust". The two run in parallel without conflict, and the result is stronger.
3. **Synchronous I/O matches naturally**. `Socket.Receive` / `Socket.Send` in blocking mode are synchronous, matching `SecureChannel`'s synchronous `Read` / `Write` with no async adapter layer.

### Code-level change list

| Module | File | Content | Estimate |
|---|---|---|---|
| Bluetooth native layer | `LinkMouse.Win32/Bluetooth.cs` (new) | P/Invoke `ws2_32`: `socket`/`bind`/`listen`/`accept`/`connect`/`getsockname`/`closesocket`; `SOCKADDR_BTH` struct; MAC string ↔ 6-byte big-endian conversion; local Bluetooth address lookup; adapter presence check | 220 lines |
| Stream adapter | `LinkMouse.Win32/BthStream.cs` (new) | `Stream` subclass, `Read`/`Write` mapped to `Receive`/`Send`, `CanRead`/`CanWrite`/`CanSeek`, timeout mapping, `Dispose` closes the socket | 110 lines |
| Server | `ClientEngine.cs` (changed) | New Bluetooth listening branch alongside the existing `TcpListener`; channel scan | 80 lines |
| Client | `HostEngine.cs` (changed) | New Bluetooth connection branch replacing `new TcpClient()`; retry other channels on failure | 90 lines |
| Address parsing | `AppConfig.cs` (changed) | `PeerPref` gains `Transport` (Tcp/Bth) and `BthAddress` fields; old config deserialises compatibly | 40 lines |
| UI | `MainForm.cs` (changed) | Transport selector (IP / Bluetooth), local Bluetooth MAC display, peer selection or manual MAC entry | 130 lines |
| Degradation | `FileTransfer.cs` (changed) | Disable drag file transfer over Bluetooth with a notice; `ChunkSize` 48 KB → 8 KB | 50 lines |
| Self-test | `SelfTest.cs` (changed) | New cases for Bluetooth stream connection, reconnect and chunk integrity | 80 lines |
| **Total** | | | **about 550–750 lines** |

### Capability degradation that must be accepted up front

| Capability | LAN today | Over Bluetooth |
|---|---|---|
| Pointer smoothness | Imperceptible (< 2 ms) | Slight lag, noticeable on fast flicks |
| Clipboard | Text + images | Recommend text only |
| Drag file transfer | Over TCP, fast | **Must be disabled** (1 GB takes about 2 hours) |
| Device count | One host, many controlled | Practically one-to-one |
| Range | The whole LAN | About 10 m; walls degrade it badly |

---

## 5. Key technical risks

Ordered by severity. The first two must be handled at design time; skipping them fails outright.

### R1 [High] Send lock + blocking write = cursor stutter

`SecureChannel.Send()` performs `_stream.Write(...)` inside `lock (_sendLock)`:

```csharp
lock (_sendLock)
{
    ...
    _stream.Write(frame, 0, frame.Length);   // blocking
    _sendCounter++;
}
```

On LAN the write returns almost instantly, so the design is fine. But a Bluetooth link offers only 120–190 KB/s; once the socket send buffer fills, `Write` blocks and **the lock is held for a long time**, so:

- Pointer frames queue behind it → cursor stutters
- Heartbeat frames queue too → may trigger the 8-second timeout → **false disconnect**

This is the most dangerous chain reaction.

**Mitigation (mandatory)**: give the Bluetooth link its own writer thread + bounded queue; pointer frames may drop old values (keep only the newest absolute coordinates), control frames (keys, heartbeats, files) are never dropped. This requires abstracting a layer of `SecureChannel`'s send path, adding roughly 80 lines on top of the 550-line estimate.

### R2 [High] 48 KB chunks exceed the RFCOMM frame size

The negotiated RFCOMM MTU is usually only around 1011 bytes. A 48 KB `Write` is split by the stack into dozens of L2CAP segments; it can still go out, but sending takes long, R1 blocking is more likely, and retransmission after loss is expensive.

**Mitigation**: lower `ChunkSize` to 8 KB over Bluetooth and throttle the send loop.

### R3 [Medium] Windows Bluetooth power saving

Adapters enable "Allow the computer to turn off this device to save power" (Selective Suspend) by default. Waking an idle link can cause latency spikes above 100 ms.

**Mitigation**: the existing 1-second heartbeat keeps feeding the link, so it is largely immune. Users who manually tick the power-saving option can still hit problems; document it explicitly, or detect and warn at startup.

### R4 [Medium] Pairing state cannot be reliably determined programmatically

Windows 10/11 uses SSP numeric comparison; pairing must be completed by the user in system settings (calling `BluetoothAuthenticateDeviceEx` triggers a system prompt, but the result cannot be reliably obtained). The program can only "try to connect and tell the user to pair in the system on failure", which is a worse experience than typing an IP on LAN.

**Mitigation**: on first connection failure, explicitly guide "pair this device in Windows Bluetooth settings first" instead of dumping a socket error code.

### R5 [Medium] BLE-only adapters

On some newer platforms (certain ARM laptops, some Intel adapters) Bluetooth is BLE-only with no BR/EDR capability, so RFCOMM is unavailable outright.

**Mitigation**: detect adapter capability at startup (`BthGetLocalRadioInfo` or attempting to create a socket); if unsupported, say so clearly and guide the user back to LAN mode instead of leaving them guessing at error codes.

### R6 [Low] RFCOMM channel conflicts

Fixed channels may be occupied by other Bluetooth apps (serial ports, transfer tools).

**Mitigation**: the server scans 1–30 starting from 5, skips channels that fail to bind, records the successful channel; the client tries in order. Already included in this plan.

### R7 [Low] The app needs administrator rights

`app.manifest` requests elevation (to inject input into elevated windows). Bluetooth sockets themselves do not need administrator rights; the two do not conflict, but it means Bluetooth mode also shows a UAC prompt on every launch — existing behaviour, not a new risk.

---

## 6. Test checklist

### Connection setup

- [ ] Both ends paired → direct connection succeeds, handshake passes, pointer crosses
- [ ] Both ends not paired → prompts to pair in system settings, no crash, no hang
- [ ] Bluetooth off on one end → clear failure notice, retryable
- [ ] Adapter is BLE-only → clear "not supported" notice
- [ ] Extreme case where channels 1–30 are all occupied → graceful error

### Stability

- [ ] Continuous use for 2 hours without accumulating latency or false disconnects (validates R1 queue design)
- [ ] Flick the mouse rapidly for 30 seconds → cursor never freezes, drifts or disconnects
- [ ] Hold a key + move → key state stays consistent (`_downKeys` release logic)
- [ ] Let the link idle for 10 minutes, then act → first response latency < 300 ms (validates R3)
- [ ] Move to the edge of range (about 8–10 m) with a wall in between → observe whether disconnect behaviour recovers
- [ ] Disconnect on purpose → cursor returns properly to the local PC, not stuck on the peer screen

### Features

- [ ] Clipboard plain-text sync both ways
- [ ] Drag file transfer over Bluetooth → clear "not supported" notice, UI does not hang
- [ ] Change side (Right/Left/Top/Bottom) → same behaviour as LAN
- [ ] Exit and restart → Bluetooth device and side settings restored correctly
- [ ] Mix with LAN devices (one Bluetooth + one Ethernet) → side detection does not interfere

### Regression

- [ ] All existing LAN TCP cases pass unchanged
- [ ] `SelfTest` all green
- [ ] Old `config.json` (no `Transport` field) upgrades cleanly without losing device records

---

## 7. Recommended decision

1. **Do a zero-cost check this week**: no code changes; configure ICS sharing per A1 and see whether the two machines can reach each other on `192.168.137.x`. If they can, the Bluetooth link is physically usable and the adapters support BR/EDR.
2. **If the need is temporary**, A1 is enough; do not invest in B. But accept that "you may have to reconfigure after a reboot".
3. **For a product-grade feature**, go straight to B and accept two prerequisites:
   - First rework `SecureChannel`'s send path (R1's writer thread + bounded queue), otherwise Bluetooth will inevitably stutter and disconnect
   - Accept the "Bluetooth mode degradation": no file transfer, slightly worse pointer feel, one-to-one only
4. **Do not** go with BLE GATT: connection interval, MTU and notification mechanisms make it unsuitable for a real-time pointer stream, with a terrible return on investment.

**In one sentence**: feasibility is not a problem and the architecture is clean enough; the real cost is not "will it connect" but "will it stay stable once connected" — R1 and R2 decide whether this feature is usable, they are must-haves, not nice-to-haves.

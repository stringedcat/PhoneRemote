# PhoneRemote

**Your phone is the trackpad. No app to install.**

Run one executable on a Windows PC, scan the QR code it prints, and your phone
becomes a trackpad, keyboard, media remote and power switch. The phone installs
nothing — it opens a web page the PC serves over your own network, so there is
no App Store, no Xcode, and no Apple developer account in the way. On iOS,
*Share → Add to Home Screen* makes it launch full-screen like a native app.

Built for driving a PC from across the room, or from bed.

<!-- Drop a screen recording at docs/demo.gif: cursor moving, two-finger
     scroll, then the now-playing panel. Keep it under ~8 seconds. -->
![PhoneRemote in use](docs/demo.gif)

## Quick start

1. Download `PhoneRemote.exe` from [Releases](../../releases).
2. Run it. It prints a PIN and a QR code.
3. Scan the QR with your phone camera, on the same network as the PC.
4. Enter the PIN once. Add to Home Screen if you want it full-screen.

Windows will block the port the first time. If the phone cannot reach the page,
run `PhoneRemote.exe --setup-firewall` once and accept the prompt.

Nothing else is required: the executable is self-contained, so there is no
runtime to install.

### Running from source

Needs the .NET 11 SDK.

```powershell
git clone https://github.com/stringedcat/PhoneRemote
cd PhoneRemote
dotnet run
```

## What it does

| | |
| --- | --- |
| **Trackpad** | Drag to move, tap to click, two fingers to scroll, double-tap-then-drag to drag |
| **Keyboard** | Full text entry, including accented characters, regardless of the host layout |
| **Media** | Play, pause, skip, volume — plus a seek bar that works in any player |
| **Power** | Sleep, lock, shut down, restart, each behind a press-and-hold |

## How it works

Three pieces:

| Piece | File | Role |
| --- | --- | --- |
| Input injection | `Input/Win32Input.cs` | P/Invokes `SendInput` so synthetic events enter the same queue real hardware feeds — every app treats them as genuine input. |
| Wire protocol | `Input/CommandDispatcher.cs` | Parses one frame and executes it. |
| Transport + host | `Program.cs` | Kestrel on `0.0.0.0`, static files, and a WebSocket at `/ws`. |
| Client | `wwwroot/index.html` | Touch surface, gesture recognition, and the WebSocket sender. |

### Wire format

Terse pipe-delimited text rather than JSON. A finger dragging across the pad
emits a frame per animation tick, so per-frame parsing cost shows up directly
as cursor lag.

```
m|dx|dy    move cursor by a delta
c|L        click (L, R, M)
d|L        button down  — press-and-hold, for dragging
u|L        button up
s|notches  scroll vertically (positive = up)
h|notches  scroll horizontally
t|text     type literal text
k|vk       tap a Win32 virtual-key code
x|action   power action: sleep, lock, shutdown, restart
p|seconds  seek the active media session
```

Downstream (PC to phone) is the one exception to the terse format. Media
snapshots are JSON:

```json
{ "hasSession": true, "title": "...", "artist": "...",
  "isPlaying": true, "canSeek": true, "position": 109.5, "duration": 4376.6 }
```

Infrequent and structured, so clarity beats the handful of bytes saved — the
opposite tradeoff from the per-frame cursor deltas.

### Design notes

- **Relative, not absolute, positioning.** The page never learns where the
  cursor is; it only sends deltas. That keeps the phone stateless and means
  screen resolution and multi-monitor layout need no handling at all.
- **Sub-pixel accumulation.** Deltas are integers on the wire, so the client
  keeps the fractional remainder and carries it into the next frame. Without
  this, slow precise movement rounds to zero and the cursor feels stuck.
- **Frame coalescing.** Pointer events are accumulated and flushed once per
  `requestAnimationFrame`. A ProMotion display generates up to 120 move events
  per second; sending each one separately only builds latency.
- **Unicode keystrokes.** Typing uses `KEYEVENTF_UNICODE`, so characters arrive
  independently of the host keyboard layout — accents and non-Latin text land
  correctly with no remapping.
- **Windows pointer ballistics apply.** `MOUSEEVENTF_MOVE` passes through the
  OS pointer-speed curve and "Enhance pointer precision", so the effective
  sensitivity is the client `SENSITIVITY` constant times the system setting.
  Tune `SENSITIVITY` in `wwwroot/index.html` to taste.

## Gestures

| Gesture | Result |
| --- | --- |
| One finger drag | Move cursor |
| One finger tap | Left click |
| Double-tap, then drag | Hold left button while dragging (drag-lock) |
| Two finger drag | Scroll, vertical and horizontal |

Plus on-screen buttons for left/right click, a keyboard toggle, media keys, and
Esc / arrows / Space / Enter.

## Now playing

The phone shows what is playing on the PC — title, artist, a progress bar, and
a scrubber that seeks. The source is the Windows System Media Transport
Controls session, the same thing the volume-key overlay reads, so it works for
Spotify, VLC, a browser tab, or anything else that registers a session, with no
per-application code. The tradeoff is that it only reports what SMTC models:
no queue, no library, no shuffle state.

Seeking is the reason this exists. Every other media control here is a
synthetic keystroke, and there is no virtual key for "jump to 1:23".

### Choosing which player to show

Windows exposes several sessions at once -- a browser tab and a music app
commonly both register. `GetCurrentSession()` returns only one, and it is
routinely the wrong one: a paused browser tab will happily outrank actively
playing music.

So the monitor enumerates `GetSessions()` and prefers one whose status is
`Playing`, falling back to the system's current session when nothing is. The
panel names the source app next to the artist, since otherwise it is baffling
that a browser tab shows while Spotify is open.

`GET /sessions?pin=...` lists everything SMTC can see with each status, which
is the fastest way to diagnose the panel showing an unexpected app:

```
Brave        [Playing]
Spotify.exe  [Paused]
```

### Position is interpolated, not streamed

The server pushes a snapshot when something actually changes, plus a slow
5-second resync. The client extrapolates from the last reading using its own
clock while playback is running, so the bar advances smoothly instead of
climbing a staircase. Pushing a frame per second would be the lazy alternative
and would cost 300× the traffic for a worse result.

A scrub optimistically assumes it landed rather than waiting for confirmation.
This is not cosmetic: a player updates its SMTC timeline *after* it seeks, so
the first snapshot following a seek still carries the old position. Without the
optimistic update the bar visibly snaps backward before correcting.

## Power controls

The `⏻` button reveals a row with Sleep, Lock, Shut down and Restart. Each one
requires a press-and-hold of 900ms, shown as a fill animation, so lifting early
cancels. Two reasons it works this way rather than as a tap with a confirm
dialog:

- These actions are one-way. Once the machine sleeps or powers off, the server
  is gone and there is no second command that could undo it.
- `confirm()` blocks the page, and a blocked page stops sending input frames.

`Sleep` requests S3 via `SetSuspendState`. `Shut down` and `Restart` shell out
to `shutdown.exe`, which avoids having to enable `SeShutdownPrivilege` on the
process token.

## Waking the PC

There is no "power on" button here, and there cannot be one: the button would
have to be served by a PC that is switched off. Waking has to come from outside
this app entirely, via a Wake-on-LAN magic packet sent straight to the network
card, which stays partly powered and listens for it.

A browser cannot send one — there is no raw UDP in JavaScript — so the phone
needs a small native WoL app rather than this page. Point it at:

- **MAC address** — the `Ethernet` adapter, from `Get-NetAdapter`
- **Broadcast address** of the subnet, port 9

Host-side prerequisites, in order of how often they are the problem:

1. **BIOS/UEFI** — needs the "Wake on PCI-E" / "Power on by PCI-E" option
   enabled. Not visible or settable from Windows; this is the usual culprit.
2. **NIC driver** — `*WakeOnMagicPacket` must be 1, and `S5WakeOnLan` must be 1
   to wake from a full shutdown rather than only from sleep. Both live under
   `HKLM:\SYSTEM\CurrentControlSet\Control\Class\{4d36e972-...}\<index>`.
3. **Fast Startup** — a hybrid-shutdown PC often ignores magic packets. It is
   inert when hibernation is disabled; check with `powercfg /a`.

### Prefer sleep over shutdown

Waking from sleep resumes the logged-in session, so PhoneRemote is already running
and the phone reconnects on its own. Waking from a full shutdown lands at the
lock screen instead, and a per-user autostart entry does not run until someone
logs in — leaving no server for the phone to reach, and no way to log in from
the phone. Running the server as a Windows service would fix that, since
services start before login.

## Running

```powershell
dotnet run
```

The console prints the PIN and the URLs to open on the phone. Both devices must
be on the same network.

The PIN stops anything else on the Wi-Fi from driving the cursor. It lives in
`appsettings.json` under `PhoneRemote:Pin`; delete that key to have a fresh random
PIN minted on every run. The phone remembers it in `localStorage`, so it is
entered once.

### Firewall

Windows blocks the inbound port by default. Once, as administrator:

```powershell
netsh advfirewall firewall add rule name="PhoneRemote" dir=in action=allow protocol=TCP localport=5005
```

## Security

LAN-only by design. Anything that reaches the port and passes the gate has full
mouse and keyboard control of the machine, so the gate matters.

### Origin checking

Browsers do not apply CORS to WebSocket connections the way they do to fetch.
Any page a user visits can open a socket to a LAN address, and `onopen` versus
`onerror` tells that page whether a guessed PIN was right. A short PIN with no
other defence is a few thousand guesses a script finishes in seconds, and the
prize is the keyboard.

So every entry point rejects a request whose `Origin` is not this server. A
request with no `Origin` at all is allowed, since non-browser clients send
none and the threat here is specifically a web page. The page this server
serves always matches, so the real phone is unaffected.

### Rate limiting

Five wrong PINs from one address trigger a 30 second lockout, during which even
the correct PIN is refused. Failures older than five minutes are forgotten. PIN
comparison is fixed-time.

### What is still true

- Traffic is plain HTTP, so anyone already on the network can read the PIN off
  the wire. The origin check does not change that.
- The PIN lives in the query string, so it reaches server logs.
- Do not forward the port through a router, and do not run this on a network
  you do not trust.

## Requirements

- Windows (the `SendInput` P/Invoke makes this Windows-only; the TFM says
  `net11.0-windows` so the compiler enforces it)
- .NET 11 SDK
- A phone with a modern browser — Safari on iOS 13+, or any current Chrome

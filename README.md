# BadWolfMouseLink 0.1.2

Windows-to-Windows mouse forwarding over a trusted local IPv4 network. One application, two roles. Keyboard input stays on the sender. Windows Forms / C# 12 / .NET 8, no external packages or drivers.

## Build

Open `BadWolfMouseLink.sln` in Visual Studio 2022 17.8+ with the .NET desktop development workload and .NET 8 SDK. Set `BadWolfMouseLink` as the startup project and build Release.

Or from PowerShell in the solution directory:

```powershell
dotnet build .\BadWolfMouseLink.sln -c Release
dotnet run --project .\BadWolfMouseLink.ProtocolTests -c Release
```

For a portable Windows x64 distribution (includes the runtime, no installation on the other PC):

```powershell
dotnet publish .\BadWolfMouseLink\BadWolfMouseLink.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\publish
```

Copy `publish` to both PCs. The archive contains source, not a compiled EXE. The build and Windows integration have not been executed in the authoring environment; the protocol test harness is supplied but has not been run.

## Connect

Version 0.1.2 retains protocol BML2 and is compatible with 0.1.1. Updating both computers is recommended for consistent versioning. The latency-related changes are on the sender. The application requests administrator rights at startup to support elevated windows on the normal desktop. This does not grant access to the secure desktop.

1. Connect both PCs to the same trusted LAN, preferably via Ethernet. Do not forward the UDP port from the Internet.
2. On the controlled PC, select **Receiver**, leave port `47777` and bind IPv4 `0.0.0.0` (or choose the address of the LAN adapter). Click **Generate**, **Copy** and **Start receiver**. Allow the app through the firewall on **Private** networks only. Transfer the random key securely to the other PC.
3. On the PC with the physical mouse, select **Sender**. Enter the receiver's LAN IPv4 (shown in the Receiver tab), same UDP port and pairing key.
4. Release every mouse button. Press **Switch to remote** or **Ctrl+Alt+F10**. Only after the authenticated handshake is successful will ordinary physical mouse messages be suppressed locally.
5. Press **Ctrl+Alt+F10** again to immediately restore local mouse control. The app may be minimized, but do not close it while using it. The key and IP are not persisted in this first version.

If Windows does not show a firewall prompt, run PowerShell as administrator on the receiver, substituting the actual sender address:

```powershell
New-NetFirewallRule -DisplayName "BadWolfMouseLink LAN" -Direction Inbound -Action Allow -Protocol UDP -LocalPort 47777 -RemoteAddress 192.168.1.20 -Profile Private
```

To remove the rule:

```powershell
Remove-NetFirewallRule -DisplayName "BadWolfMouseLink LAN"
```

## Input and latency

- Raw Input receives relative physical motion, left/right/middle/X1/X2 button edges and vertical/horizontal wheel events. A dedicated WH_MOUSE_LL hook suppresses ordinary physical mouse messages locally; the hook does not do network work.
- The dedicated sender thread wakes on input, sends one authenticated UDP snapshot per raw report, and sends a heartbeat every 50 ms during idle time. There is no fixed movement sampling timer and no wait for per-movement acknowledgements. Since 0.1.2, the sender also wakes on a Winsock FD_READ event rather than periodically polling for ACKs using a short timed wait. Its remaining timed wait is for maintenance, not for input or incoming packets.
- Each datagram contains cumulative relative X/Y and any unacknowledged button/wheel events with their motion coordinates. The receiver rejects stale sequences, replays missing discrete events in order, and applies the remaining displacement. This repairs net displacement after loss, not the original trajectory or exact timing. The receiver acknowledges discrete events immediately and otherwise at roughly 50 ms intervals.
- The sender fails open after 600 ms without a fresh acknowledgement, on queue overload or on loss of the network worker. The receiver releases buttons owned by the remote session after 750 ms without valid fresh data, or on an authenticated Stop message. Windows scheduling and secure desktop restrictions can affect exact timeouts/release behavior.
- HMAC-SHA256 (128-bit tag) authenticates datagrams using a random 256-bit pairing key and per-session challenges. It protects against unauthenticated input and stale-session replay; it does **not** encrypt movement. Do not share the key or expose the listener to untrusted networks. A private firewall rule limited to the sender is recommended.
- `SendInput` injects relative motion with `MOUSEEVENTF_MOVE_NOCOALESCE`. Receiver mouse sensitivity/acceleration may change perceived motion; for consistent desktop behavior consider disabling Enhance pointer precision. The sender status displays the last measured application RTT, including acknowledgement processing/scheduling. RTT is not input-to-display latency or a direct one-way measurement. The last input-callback-to-UDP-send metric measures elapsed time from the sender enqueue callback to the successful return of the socket send call; it excludes mouse hardware/OS delivery before the callback and network, receiver and display latency. Neither metric is a rolling average. To compare versions, use the same LAN, compare idle RTT and RTT during movement, and check `ping -n 50 <receiver-ip>` separately. Verify handshake, idle heartbeat, button/wheel/drag, UAC resume, emergency hotkey and network disconnect on Windows.

## Secure desktop and automatic resumption

- Both network workers periodically check the active input desktop using `OpenInputDesktop` and compare it with their own desktop. They do not switch desktops, disable UAC or attempt to inject into the secure desktop.
- If the receiver cannot access its ordinary desktop, it suspends replay for the entire old session and sends an authenticated `Paused` response. The sender restores local control, discards pending input and starts a fresh authenticated handshake. While the receiver answers `Paused`, the handshake remains pending; if those responses stop for three seconds, it fails open.
- If the sender itself switches to an unavailable desktop, it ends the old network session and waits for its own desktop to return. It checks that all local mouse buttons are released before restoring forwarding. The receiver releases remotely held buttons once its ordinary desktop is accessible. Old mouse movement and clicks are not intentionally replayed after suspension.
- The user must confirm or dismiss UAC locally, for example using the receiver's keyboard. No remote clicks are sent to UAC itself. Ctrl+Alt+F10 cancels pending automatic resumption when the sender is on its ordinary desktop. An ordinary network failure during active forwarding still requires manual reactivation.
- Windows integration checks: start both updated applications; switch to remote; launch an elevated application on the receiver, leave UAC open for at least 10 seconds, move/click on the sender, then dismiss UAC locally and check automatic resumption with no replayed clicks. Repeat while holding a mouse button, with UAC on the sender, and with the network disconnected during the pause. Confirm that the hotkey cancels resumption. These are manual checks, not results from an executed Windows test.

## Limitations / Windows validation

- This is a driverless prototype, not a virtual USB mouse. A low-level hook can suppress traditional mouse messages but cannot guarantee suppression for local apps reading raw input directly; some games and anti-cheat-protected applications may ignore injected input. Verify both behaviors for the intended applications before use. Do not use it to circumvent a game's anti-cheat restrictions.
- `SendInput` is subject to Windows integrity-level restrictions. The application requests elevation, but protected windows may still reject injection. Remote input into the UAC secure desktop or lock screen is not supported. Absolute pointing devices and reliable per-device selection are not supported. The sender hook is global for physical mouse input in the active desktop, not specific to a single physical mouse. Higher polling rates have not been benchmarked.
- Use the hotkey for immediate return to local control. A hook may be removed silently by Windows if its callback exceeds the OS timeout; the user-mode design cannot conclusively detect that. Avoid using this first version in safety-critical contexts.
- The receiver does not suppress a physical mouse attached to it. Avoid using that mouse simultaneously with a remote drag; Windows has one shared system mouse state.
- Initial validation on two PCs: move without clicking; switch back by hotkey; verify left/right/middle/X1/X2 and wheel; verify dragging; disconnect the LAN cable while dragging and verify local control returns and the remote button is released; reconnect and switch again; test the intended target game/application separately.

## Source layout

- `MouseCapture.cs`: dedicated native message loop, raw mouse, hotkey, low-level hook.
- `NativeMouse.cs`: Windows mouse injection and button release.
- `DesktopAvailability.cs`: read-only detection of input desktop switches.
- `app.manifest`: explicit administrator elevation request.
- `Protocol.cs`: authenticated packet codec, cumulative movement and discrete-event history/replay.
- `Network.cs`: UDP handshake, transmission, acknowledgements, watchdog and latency measurements.
- `SocketReadSignal.cs`: Winsock FD_READ notification for the sender worker.
- `MainForm.cs`: two-role UI and pairing configuration.
- `BadWolfMouseLink.ProtocolTests`: standalone .NET 8 protocol tests plus a Windows-only loopback smoke test for Winsock read notification and rearming; no third-party test libraries. The protocol tests can also run on non-Windows systems.

## References

- https://learn.microsoft.com/windows/win32/winmsg/lowlevelmouseproc
- https://learn.microsoft.com/windows/win32/inputdev/about-raw-input
- https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-sendinput
- https://learn.microsoft.com/windows/win32/api/winuser/ns-winuser-mouseinput

- https://learn.microsoft.com/windows/win32/api/winsock2/nf-winsock2-wsaeventselect
- https://learn.microsoft.com/windows/win32/api/winsock2/nf-winsock2-wsaenumnetworkevents

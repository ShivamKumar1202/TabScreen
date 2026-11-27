# Remote access: connecting over the internet

## What is implemented now: SSH tunnel

The secure remote path ships as an **SSH tunnel**, and it needs no port forwarding of the
streaming port.

```
   tablet ──SSH (encrypted, authenticated)──► PC sshd ──loopback──► TabScreen :1445
```

How it works:

1. The PC runs **OpenSSH Server** (a built-in Windows optional feature). You only expose
   SSH (port 22 by default), which is designed to face the internet.
2. TabScreen on the PC is set to **loopback only**, so its streaming port is bound to
   `127.0.0.1` and is unreachable from the LAN or the internet. This was verified: the port
   answers on loopback and is refused on the machine's LAN address.
3. The tablet connects over SSH, authenticates with the PC account, and forwards a local
   port to `127.0.0.1:1445` on the PC.
4. The tablet's streaming client then connects to its own loopback forward, and everything
   travels inside the SSH channel — encrypted and authenticated end to end.

This means **only SSH is exposed**, and the video/input protocol is never on the wire in
plaintext. If someone scans the PC, they find sshd (which is meant to be found and is
hardened), not an unauthenticated screen-share port.

### Host-key pinning (this is the part that makes it actually secure)

On the first connection the tablet records the PC's SSH host-key fingerprint and shows it.
Every later connection must present exactly that key. Without this, an attacker who can
intercept traffic could present their own SSH server and sit in the middle — encryption
alone would not stop that. A changed key is refused with an explicit message rather than
silently accepted.

The fingerprint is stored in encrypted storage on the tablet along with the (optionally
saved) SSH password, backed by the Android Keystore.

### Setup on the PC (once)

```powershell
# Run an elevated PowerShell.

# 1. Install and start OpenSSH Server (built into Windows 10/11).
Add-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0
Set-Service -Name sshd -StartupType Automatic
Start-Service sshd

# 2. Confirm it is listening.
Get-NetTCPConnection -LocalPort 22 -State Listen

# 3. Allow it through the firewall (Private profile; add Public only if you
#    actually intend to accept connections from the internet).
New-NetFirewallRule -Name "OpenSSH-Server-In-TCP" -DisplayName "OpenSSH Server (sshd)" `
  -Enabled True -Direction Inbound -Protocol TCP -Action Allow -LocalPort 22 -Profile Private
```

Your Windows account password is what the tablet logs in with. If your account has no
password (Microsoft-account PINs do not count here), SSH password login will fail; set a
password or use an SSH key instead.

### Reaching the PC from outside the LAN

You still need *some* way to reach the PC's SSH port from the internet. In order of
preference:

1. **Tailscale / WireGuard** (recommended). Gives the PC a stable private IP reachable from
   your phone anywhere, with no port forwarding and no public exposure. Combine with the SSH
   tunnel above for defence in depth. This is the lowest-effort secure option.
2. **Router port forward of port 22** to the PC, plus **DDNS** because home IPs change.
   Works, but exposes sshd to the internet; use key-only auth and consider `fail2ban`
   equivalents. Fails on CGNAT.
3. **A relay** (below), which needs neither.

### App-initiated reconnects (the remote-recovery problem)

Pressing "Start streaming" used to be the only way to open the port, which meant a dropped
remote session could not be restarted without someone physically at the PC. Two changes fix
that:

- **Auto-listen:** TabScreen starts listening when it opens, so the port is up without a
  click.
- **The tablet initiates:** established with the SSH login. The tablet dials in; the PC does
  not dial out. A reconnect is just the tablet logging in again.

So the recovery path is: the tablet reconnects, authenticates over SSH, and the PC accepts
because that device is trusted (valid SSH credentials, and — once pairing lands — a pinned
device identity). Nothing needs to be clicked on the PC.

**Residual gap to be honest about:** if the *PC reboots*, something must still launch
TabScreen. Auto-listen covers a dropped network, not a restart. Closing that gap means either
adding TabScreen to the user's Startup folder (it then auto-listens on login) or running it as
a service. That is deliberately left as a deployment choice, because a streaming server that
starts silently at boot is a security decision, not a convenience one.

---

## The broader picture (not yet implemented)

The rest of this document is the design for what comes after SSH: a relay for users who
cannot or will not open port 22, and pairing that does not depend on the OS account. SSH is
the right first step because it needs no new server and no new cryptography of our own; the
relay removes the remaining "must be reachable" requirement.

## The two questions this document originally answered

1. Can the tablet and PC connect over the internet instead of the LAN?
2. Is there a way to avoid port forwarding and router setup entirely?

Short answers: **yes**, and **yes — but it needs a relay (or a tunnel).** The SSH tunnel
above is the first, working answer to both: it is a tunnel, and it exposes only SSH.

## Why the streaming protocol cannot simply be opened to the internet

`docs/ARCHITECTURE.md` and `protocol/README.md` are explicit: v1 is plain TCP with no
encryption, no authentication, and no pairing. Anything that can reach the port can watch
the screen and inject input (mouse, keyboard, and now typed text). Exposing port 1445 to
the internet as-is would hand that capability to the whole internet.

So the mandatory prerequisites, in order, are:

1. **Pairing** — the tablet proves it is the intended device once, and gets a long-lived key.
2. **Encryption** — every session is encrypted with a key derived from that pairing.
3. **Authentication** — the host rejects anything that cannot prove the pairing key.

Only after those exist does *how* the packets travel (LAN, tunnel, relay) stop being a
security question and become a routing question.

## Option A — Port forwarding (what you described)

Forward a TCP port on the router to the PC's LAN address, then connect to the router's
public IP.

- **Works today** with the existing code, once encryption exists.
- **Requirements:** a static or DDNS-mapped public IP, router access, and an open inbound
  port. Many mobile carriers use CGNAT, where there is no inbound port to forward at all.
- **Downsides:** exposes a port to the internet (scanners find it within hours), the IP
  changes, and it fails on CGNAT and on locked-down routers (hotel, office, campus).
- **Verdict:** a fallback for users who want it, not the default.

## Option B — Relay (no port forwarding, works behind CGNAT)

This is the "bare minimum requirement of internet access" path. Neither device accepts
inbound connections. Both dial **out** to a small relay server, which forwards bytes
between them.

```
   tablet ──outbound──► relay ◄──outbound── PC
```

Why this is the right default:

- No router configuration, no port forwarding, no public IP.
- Works through CGNAT, carrier networks, corporate firewalls — anything that allows
  outbound HTTPS.
- The relay only has to move bytes; it never needs the media keys (see below).

The relay can be tiny. Two reasonable implementations:

- **On a small VPS** (a $5/month instance) running a minimal TCP-splicing or WebSocket
  relay. You control it; no third party sees traffic beyond ciphertext.
- **On a free tunnel service** (Cloudflare Tunnel, ngrok, Tailscale/Headscale) during
  development, to avoid running infrastructure while proving the flow.

The connection flow:

1. PC registers with the relay using a stable **device id** (derived from its pairing key),
   and keeps an outbound control channel open.
2. Tablet asks the relay for that device id.
3. Relay pairs the two outbound connections and splices their bytes.
4. The existing TabScreen protocol runs unchanged over that spliced pipe, wrapped in the
   session encryption from prerequisite 2 — so **the relay sees only ciphertext.**

This is the same shape Tailscale, RustDesk, and Parsec use for their "easy" mode. It is
well-trodden, and none of it requires the video pipeline to change.

## Option C — Peer-to-peer with NAT traversal (best latency, most work)

Attempt a direct connection between the two devices using STUN to discover public
addresses, hole-punching to open a path, and the relay only as a fallback when punching
fails. This gives the lowest latency (no relay hop) but is significantly more engineering
effort and behaves differently on every network. It is the natural upgrade to Option B
later, not the first step.

## Recommended sequence

1. **Now (LAN):** keep the current direct model; it is excellent on a trusted network.
2. **Next:** pairing + encryption (v0.3). Nothing remote ships before this.
3. **Then:** Option B relay. This is the "no port forwarding, internet only" experience you
   asked for, and it is the smallest step that actually delivers it safely.
4. **Later:** Option C for latency, with the relay retained as fallback.

## What this costs

- A relay to run (or a tunnel service to depend on).
- The pairing/encryption work, which is the real prerequisite and is not optional.
- Bandwidth: relaying video means the relay carries the stream. With JPEG at ~5 Mbps the
  relay needs to sustain that per session; H.264 and Opus (v0.2) cut this substantially and
  make relaying far cheaper.

## Security notes that are not negotiable

- **Never** expose the unencrypted port publicly, even "just to try it". A scanner will find
  it. If you want to test remote access before encryption exists, tunnel it (SSH port
  forward or WireGuard) so the transport itself is encrypted.
- The relay must be treated as untrusted: if it can read plaintext, it is a backdoor into
  every user's screen. Design it so it cannot.
- Pairing must be revocable per device (a lost tablet can be un-paired from the PC).

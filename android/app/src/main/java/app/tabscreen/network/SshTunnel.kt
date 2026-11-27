package app.tabscreen.network

import com.jcraft.jsch.JSch
import com.jcraft.jsch.Session
import java.util.Properties

/**
 * Opens an SSH tunnel from the tablet to the PC's SSH server and forwards a
 * local port to the streaming port on the PC.
 *
 * After [open], the streaming client connects to `127.0.0.1:localPort` as if the
 * host were local. The host's TabScreen listener is bound to loopback only in
 * secure mode, so *this tunnel is the only way in* — nothing on the LAN or the
 * internet can reach the streaming port directly.
 *
 * Security properties that matter here:
 *  - The transport is encrypted and authenticated by SSH (password auth).
 *  - **Host-key pinning**: the PC's SSH key fingerprint is recorded on first
 *    use and must match on every later connection. Without this, an attacker on
 *    the network could present their own SSH server and sit in the middle.
 *    The original JSch default would silently accept a different key.
 *
 * JSch is used on a background thread; [open] blocks until the tunnel is up.
 */
class SshTunnel(
    private val sshHost: String,
    private val sshPort: Int,
    private val username: String,
    private val password: String,
    private val remoteHost: String,
    private val remotePort: Int,
    private val localPort: Int,
    private val pinning: PinningKnownHosts,
) {
    private var session: Session? = null
    private var localForwardPort: Int = -1

    /** The loopback port the streaming client should connect to. */
    val localForwardedPort: Int get() = localForwardPort

    /** Fingerprint pinned (or already trusted) for this host. */
    val hostKeyFingerprint: String? get() = pinning.pinnedFingerprint()

    /**
     * Connects and starts forwarding. Throws [SshException] with a user-facing
     * message on failure.
     */
    fun open() {
        try {
            val jsch = JSch()
            jsch.hostKeyRepository = pinning
            jsch.setKnownHosts(java.io.ByteArrayInputStream(ByteArray(0)))

            val s = jsch.getSession(username, sshHost, sshPort)
            s.setPassword(password)
            val props = Properties()
            // 'yes' makes any key that the repository does not approve fatal,
            // which is what we want: PinningKnownHosts is the sole authority.
            props["StrictHostKeyChecking"] = "yes"
            props["PreferredAuthentications"] = "password,keyboard-interactive"
            s.setConfig(props)
            s.serverAliveInterval = 15_000
            s.serverAliveCountMax = 3
            s.connect(SSH_CONNECT_TIMEOUT_MS)

            val bound: Int
            if (localPort > 0) {
                s.setPortForwardingL(localPort, remoteHost, remotePort)
                bound = localPort
            } else {
                // 0 lets the OS pick a free port, avoiding collisions.
                bound = s.setPortForwardingL(0, remoteHost, remotePort)
            }

            session = s
            localForwardPort = bound
        } catch (e: Exception) {
            close()
            throw SshException(describe(e), e)
        }
    }

    fun close() {
        val s = session
        session = null
        localForwardPort = -1
        try { s?.disconnect() } catch (_: Exception) {}
    }

    private fun describe(e: Exception): String {
        val msg = e.message.orEmpty()
        return when {
            msg.contains("Auth fail", ignoreCase = true) ||
                msg.contains("Auth cancel", ignoreCase = true) ->
                "SSH login failed. Check the username and password."
            msg.contains("UnknownHostKey", ignoreCase = true) ||
                msg.contains("HostKey has been changed", ignoreCase = true) ||
                msg.contains("reject HostKey", ignoreCase = true) ->
                "The PC's SSH identity changed. If you reinstalled or regenerated the SSH " +
                    "host key, clear the saved fingerprint and connect again."
            msg.contains("Connection refused", ignoreCase = true) ->
                "SSH refused the connection. Is OpenSSH Server running on the PC, and is port $sshPort open?"
            msg.contains("timed out", ignoreCase = true) || e is java.net.SocketTimeoutException ->
                "Timed out reaching the PC over SSH."
            msg.contains("No route", ignoreCase = true) || msg.contains("Unreachable", ignoreCase = true) ->
                "No network route to $sshHost."
            else -> "SSH tunnel failed: ${msg.ifBlank { e.javaClass.simpleName }}"
        }
    }

    companion object {
        private const val SSH_CONNECT_TIMEOUT_MS = 15_000
        const val DEFAULT_SSH_PORT = 22
    }
}

class SshException(message: String, cause: Throwable? = null) : Exception(message, cause)

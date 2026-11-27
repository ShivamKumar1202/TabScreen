package app.tabscreen.network

import android.util.Log
import com.jcraft.jsch.HostKey
import com.jcraft.jsch.HostKeyRepository
import com.jcraft.jsch.UserInfo
import java.security.MessageDigest

/**
 * Trust-on-first-use store for the PC's SSH host key.
 *
 * The first time a key is seen for a host it is pinned; every later connection
 * must present exactly that key. This is what turns "encrypted with SSH" into
 * "encrypted with *the right computer*": an attacker who intercepts the network
 * and presents their own SSH server is refused.
 *
 * Why the pin happens in [HostKeyRepository.check]: JSch only calls `add()` on
 * its interactive "ask" path. With `StrictHostKeyChecking=yes` an unrecorded key
 * would simply be rejected, so TOFU would never pin anything. `check()` is the
 * one hook guaranteed to run for the negotiated host key, so that is where the
 * decision (and the pin) belongs.
 */
class PinningKnownHosts(private val store: FingerprintStore) : HostKeyRepository {

    override fun check(host: String, key: ByteArray): Int {
        val presented = fingerprint(key)
        val pinned = store.pinnedFingerprint()

        if (pinned == null) {
            // Trust on first use: remember this key for next time.
            store.pin(host, presented)
            Log.i(TAG, "Pinned SSH host key for $host: $presented")
            return HostKeyRepository.OK
        }

        if (pinned == presented) return HostKeyRepository.OK

        // A different key for a host we already trust: possible MITM, or the
        // user regenerated the PC's host key. Never auto-accept; the tunnel is
        // torn down and the reason is surfaced to the user.
        Log.w(TAG, "SSH host key mismatch for $host: pinned=$pinned presented=$presented")
        return HostKeyRepository.CHANGED
    }

    /** The fingerprint the user should be shown on first connection. */
    fun pinnedFingerprint(): String? = store.pinnedFingerprint()

    override fun getKnownHostsRepositoryID(): String = "tabscreen-tofu"

    override fun getHostKey(): Array<HostKey> = emptyArray()

    override fun getHostKey(host: String?, type: String?): Array<HostKey> = emptyArray()

    override fun add(hostkey: HostKey?, ui: UserInfo?) {
        // Pinning already happened in check(); nothing to do here.
    }

    override fun remove(host: String?, type: String?) = store.clear()

    override fun remove(host: String?, type: String?, key: ByteArray?) = store.clear()

    companion object {
        private const val TAG = "TabScreenSsh"

        /** SHA-256 fingerprint of an SSH host key, in OpenSSH's `SHA256:base64` form. */
        fun fingerprint(key: ByteArray): String {
            val digest = MessageDigest.getInstance("SHA-256").digest(key)
            val b64 = android.util.Base64.encodeToString(
                digest, android.util.Base64.NO_WRAP or android.util.Base64.NO_PADDING
            )
            return "SHA256:$b64"
        }
    }
}

/** Persists the single pinned fingerprint. Backed by encrypted storage. */
interface FingerprintStore {
    fun pinnedFingerprint(): String?
    fun pin(host: String, fingerprint: String)
    fun clear()
}

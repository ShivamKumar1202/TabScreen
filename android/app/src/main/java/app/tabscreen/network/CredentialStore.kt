package app.tabscreen.network

import android.content.Context
import android.content.SharedPreferences
import android.util.Log
import androidx.security.crypto.EncryptedSharedPreferences
import androidx.security.crypto.MasterKey

/**
 * Saved connection details, so "one-time login then it just works" is safe.
 *
 * The SSH password is the sensitive part: it is stored with
 * [EncryptedSharedPreferences], which keeps the key in the Android Keystore, so
 * a plain adb backup or a filesystem dump does not expose it. Non-secrets
 * (host, port, username, the pinned host-key fingerprint) sit alongside it.
 *
 * If the encrypted store cannot be opened (e.g. the Keystore was reset), this
 * falls back to non-persistent behaviour rather than crashing: the user simply
 * has to log in again.
 */
class CredentialStore(context: Context) {

    private val prefs: SharedPreferences? = try {
        val masterKey = MasterKey.Builder(context)
            .setKeyScheme(MasterKey.KeyScheme.AES256_GCM)
            .build()
        EncryptedSharedPreferences.create(
            context,
            FILE_NAME,
            masterKey,
            EncryptedSharedPreferences.PrefKeyEncryptionScheme.AES256_SIV,
            EncryptedSharedPreferences.PrefValueEncryptionScheme.AES256_GCM,
        )
    } catch (e: Exception) {
        Log.w(TAG, "Encrypted storage unavailable; credentials will not be persisted", e)
        null
    }

    var profile: SavedProfile
        get() = SavedProfile(
            sshHost = prefs?.getString(KEY_SSH_HOST, null).orEmpty(),
            sshPort = prefs?.getInt(KEY_SSH_PORT, SshTunnel.DEFAULT_SSH_PORT) ?: SshTunnel.DEFAULT_SSH_PORT,
            username = prefs?.getString(KEY_USERNAME, null).orEmpty(),
            password = prefs?.getString(KEY_PASSWORD, null).orEmpty(),
            streamPort = prefs?.getInt(KEY_STREAM_PORT, 1445) ?: 1445,
            remember = prefs?.getBoolean(KEY_REMEMBER, false) ?: false,
            autoConnect = prefs?.getBoolean(KEY_AUTO_CONNECT, false) ?: false,
        )
        set(value) {
            val p = prefs ?: return
            p.edit()
                .putString(KEY_SSH_HOST, value.sshHost)
                .putInt(KEY_SSH_PORT, value.sshPort)
                .putString(KEY_USERNAME, value.username)
                .apply {
                    if (value.remember) putString(KEY_PASSWORD, value.password)
                    else remove(KEY_PASSWORD)
                    putInt(KEY_STREAM_PORT, value.streamPort)
                    putBoolean(KEY_REMEMBER, value.remember)
                    putBoolean(KEY_AUTO_CONNECT, value.autoConnect)
                }
                .apply()
        }

    /** Last address typed on the LAN connect screen. */
    var lastLanAddress: String
        get() = prefs?.getString(KEY_LAN_ADDRESS, null).orEmpty()
        set(value) { prefs?.edit()?.putString(KEY_LAN_ADDRESS, value)?.apply() }

    var lastLanPort: Int
        get() = prefs?.getInt(KEY_LAN_PORT, 1445) ?: 1445
        set(value) { prefs?.edit()?.putInt(KEY_LAN_PORT, value)?.apply() }

    /** Forgets the saved password but keeps the rest of the profile. */
    fun forgetPassword() {
        prefs?.edit()?.remove(KEY_PASSWORD)?.apply()
    }

    fun clearAll() {
        prefs?.edit()?.clear()?.apply()
    }

    /** The pinned SSH host-key fingerprint, set on first successful connection. */
    var pinnedHostKey: String?
        get() = prefs?.getString(KEY_PINNED_KEY, null)
        set(value) { prefs?.edit()?.putString(KEY_PINNED_KEY, value)?.apply() }

    /** Adapter so [PinningKnownHosts] can persist its pin here. */
    fun asFingerprintStore(): FingerprintStore = object : FingerprintStore {
        override fun pinnedFingerprint(): String? = pinnedHostKey
        override fun pin(host: String, fingerprint: String) { pinnedHostKey = fingerprint }
        override fun clear() { pinnedHostKey = null }
    }

    companion object {
        private const val TAG = "TabScreenCreds"
        private const val FILE_NAME = "tabscreen_secure"

        private const val KEY_SSH_HOST = "ssh_host"
        private const val KEY_SSH_PORT = "ssh_port"
        private const val KEY_USERNAME = "ssh_user"
        private const val KEY_PASSWORD = "ssh_pass"
        private const val KEY_STREAM_PORT = "stream_port"
        private const val KEY_REMEMBER = "remember"
        private const val KEY_AUTO_CONNECT = "auto_connect"
        private const val KEY_LAN_ADDRESS = "lan_address"
        private const val KEY_LAN_PORT = "lan_port"
        private const val KEY_PINNED_KEY = "pinned_host_key"
    }
}

data class SavedProfile(
    val sshHost: String,
    val sshPort: Int,
    val username: String,
    val password: String,
    val streamPort: Int,
    val remember: Boolean,
    val autoConnect: Boolean,
) {
    val isComplete: Boolean
        get() = sshHost.isNotBlank() && username.isNotBlank() && password.isNotEmpty()
}

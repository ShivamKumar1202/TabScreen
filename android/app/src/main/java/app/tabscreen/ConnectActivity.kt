package app.tabscreen

import android.content.Intent
import android.os.Bundle
import android.view.inputmethod.EditorInfo
import android.view.View
import androidx.appcompat.app.AppCompatActivity
import androidx.lifecycle.lifecycleScope
import app.tabscreen.databinding.ActivityConnectBinding
import app.tabscreen.network.CredentialStore
import app.tabscreen.network.PinningKnownHosts
import app.tabscreen.network.SshException
import app.tabscreen.network.SshTunnel
import app.tabscreen.protocol.Wire
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

/**
 * Landing screen. Two ways to reach the PC:
 *
 *  - **Local network:** dial the PC's LAN address directly (fast, trusted LAN only).
 *  - **Secure (SSH):** log in to the PC's SSH server over the internet; the app
 *    forwards the streaming port through the tunnel and then connects to it on
 *    loopback. Credentials are stored encrypted, so the login can be remembered.
 *
 * The last used settings are remembered so reconnecting is one tap.
 */
class ConnectActivity : AppCompatActivity() {

    private enum class Mode { LAN, SECURE }

    private lateinit var binding: ActivityConnectBinding
    private lateinit var creds: CredentialStore
    private var mode = Mode.LAN

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityConnectBinding.inflate(layoutInflater)
        setContentView(binding.root)

        creds = CredentialStore(this)
        restoreInputs()
        wireModeButtons()
        wireConnect()

        // Auto-connect when the user asked for it and we have a saved login.
        val profile = creds.profile
        if (profile.autoConnect && profile.isComplete) {
            selectMode(Mode.SECURE)
            connectSecure(fromAuto = true)
        }
    }

    private fun restoreInputs() {
        val profile = creds.profile

        binding.addressInput.setText(creds.lastLanAddress)
        binding.portInput.setText(creds.lastLanPort.toString())

        binding.sshHostInput.setText(profile.sshHost)
        binding.sshPortInput.setText(profile.sshPort.toString())
        binding.streamPortInput.setText(profile.streamPort.toString())
        binding.usernameInput.setText(profile.username)
        binding.passwordInput.setText(profile.password)
        binding.rememberCheck.isChecked = profile.remember
        binding.autoConnectCheck.isChecked = profile.autoConnect

        // If a secure profile exists, land on that tab: it is the established setup.
        selectMode(if (profile.sshHost.isNotBlank()) Mode.SECURE else Mode.LAN)
    }

    private fun wireModeButtons() {
        binding.modeLanButton.setOnClickListener { selectMode(Mode.LAN) }
        binding.modeSecureButton.setOnClickListener { selectMode(Mode.SECURE) }
    }

    private fun selectMode(m: Mode) {
        mode = m
        val lan = m == Mode.LAN
        binding.lanGroup.visibility = if (lan) View.VISIBLE else View.GONE
        binding.secureGroup.visibility = if (lan) View.GONE else View.VISIBLE
        binding.emulatorButton.visibility = if (lan) View.VISIBLE else View.GONE
        binding.hintText.setText(
            if (lan) R.string.hint_lan else R.string.hint_secure
        )
        // Highlight the active mode button.
        binding.modeLanButton.setBackgroundResource(
            if (lan) R.drawable.bg_button_primary else R.drawable.bg_button_secondary
        )
        binding.modeSecureButton.setBackgroundResource(
            if (lan) R.drawable.bg_button_secondary else R.drawable.bg_button_primary
        )
    }

    private fun wireConnect() {
        binding.connectButton.setOnClickListener {
            when (mode) {
                Mode.LAN -> connectLan()
                Mode.SECURE -> connectSecure(fromAuto = false)
            }
        }
        binding.emulatorButton.setOnClickListener {
            binding.addressInput.setText("10.0.2.2")
            binding.portInput.setText(Wire.DEFAULT_PORT.toString())
        }
        binding.portInput.setOnEditorActionListener { _, actionId, _ ->
            if (actionId == EditorInfo.IME_ACTION_GO) { connectLan(); true } else false
        }
    }

    // ---------------- Direct LAN ----------------

    private fun connectLan() {
        val address = binding.addressInput.text?.toString()?.trim().orEmpty()
        if (address.isEmpty()) {
            binding.statusText.text = "Enter the PC's address first."
            return
        }
        val port = binding.portInput.text?.toString()?.toIntOrNull() ?: Wire.DEFAULT_PORT

        creds.lastLanAddress = address
        creds.lastLanPort = port

        startActivity(
            Intent(this, DisplayActivity::class.java)
                .putExtra(DisplayActivity.EXTRA_HOST, address)
                .putExtra(DisplayActivity.EXTRA_PORT, port)
        )
    }

    // ---------------- Secure SSH ----------------

    private fun connectSecure(fromAuto: Boolean) {
        val host = binding.sshHostInput.text?.toString()?.trim().orEmpty()
        val sshPort = binding.sshPortInput.text?.toString()?.toIntOrNull() ?: SshTunnel.DEFAULT_SSH_PORT
        val streamPort = binding.streamPortInput.text?.toString()?.toIntOrNull() ?: Wire.DEFAULT_PORT
        val username = binding.usernameInput.text?.toString()?.trim().orEmpty()
        val password = binding.passwordInput.text?.toString().orEmpty()

        if (host.isEmpty() || username.isEmpty() || password.isEmpty()) {
            binding.statusText.text = "Enter the PC address, username and password."
            return
        }

        val remember = binding.rememberCheck.isChecked
        val autoConnect = binding.autoConnectCheck.isChecked
        creds.profile = app.tabscreen.network.SavedProfile(
            sshHost = host, sshPort = sshPort, username = username, password = password,
            streamPort = streamPort, remember = remember, autoConnect = autoConnect,
        )

        setBusy(true)
        binding.statusText.text = if (fromAuto) "Reconnecting securely…" else "Opening secure tunnel…"

        lifecycleScope.launch {
            try {
                // SSH setup blocks; keep it off the main thread.
                val tunnel = withContext(Dispatchers.IO) {
                    val t = SshTunnel(
                        sshHost = host,
                        sshPort = sshPort,
                        username = username,
                        password = password,
                        remoteHost = "127.0.0.1",
                        remotePort = streamPort,
                        localPort = 0,
                        pinning = PinningKnownHosts(creds.asFingerprintStore()),
                    )
                    t.open()
                    t
                }

                // The host-key pin was written during the handshake, so the
                // profile now carries it. Re-saving keeps the record consistent.
                creds.profile = creds.profile
                binding.statusText.text = "Tunnel open. Connecting to the PC…"

                startActivity(
                    Intent(this@ConnectActivity, DisplayActivity::class.java)
                        .putExtra(DisplayActivity.EXTRA_HOST, "127.0.0.1")
                        .putExtra(DisplayActivity.EXTRA_PORT, tunnel.localForwardedPort)
                        .putExtra(DisplayActivity.EXTRA_KEEP_TUNNEL, true)
                )
                // The tunnel must outlive this activity but die with the display,
                // so it is handed to a small singleton that the display releases.
                TunnelHolder.set(tunnel)
            } catch (e: SshException) {
                setBusy(false)
                binding.statusText.text = e.message
            } catch (e: Exception) {
                setBusy(false)
                binding.statusText.text = "Secure connection failed: ${e.message ?: e.javaClass.simpleName}"
            }
        }
    }

    private fun setBusy(busy: Boolean) {
        binding.connectButton.isEnabled = !busy
        binding.modeLanButton.isEnabled = !busy
        binding.modeSecureButton.isEnabled = !busy
    }
}

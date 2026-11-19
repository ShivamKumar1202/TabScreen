package app.tabscreen

import android.content.Intent
import android.os.Bundle
import android.view.inputmethod.EditorInfo
import androidx.appcompat.app.AppCompatActivity
import app.tabscreen.databinding.ActivityConnectBinding
import app.tabscreen.protocol.Wire

/**
 * Landing screen: collects the host address and starts a streaming session.
 * The last address is remembered so reconnecting is one tap.
 */
class ConnectActivity : AppCompatActivity() {

    private lateinit var binding: ActivityConnectBinding

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityConnectBinding.inflate(layoutInflater)
        setContentView(binding.root)

        val prefs = getSharedPreferences(PREFS, MODE_PRIVATE)
        binding.addressInput.setText(prefs.getString(KEY_LAST_ADDRESS, ""))
        binding.portInput.setText(prefs.getInt(KEY_LAST_PORT, Wire.DEFAULT_PORT).toString())

        binding.connectButton.setOnClickListener { connect() }

        binding.emulatorButton.setOnClickListener {
            binding.addressInput.setText("10.0.2.2")
            binding.portInput.setText(Wire.DEFAULT_PORT.toString())
        }

        binding.portInput.setOnEditorActionListener { _, actionId, _ ->
            if (actionId == EditorInfo.IME_ACTION_GO) {
                connect()
                true
            } else false
        }
    }

    private fun connect() {
        val address = binding.addressInput.text?.toString()?.trim().orEmpty()
        if (address.isEmpty()) {
            binding.statusText.text = "Enter the PC's address first."
            return
        }
        val port = binding.portInput.text?.toString()?.toIntOrNull() ?: Wire.DEFAULT_PORT

        getSharedPreferences(PREFS, MODE_PRIVATE).edit()
            .putString(KEY_LAST_ADDRESS, address)
            .putInt(KEY_LAST_PORT, port)
            .apply()

        startActivity(
            Intent(this, DisplayActivity::class.java)
                .putExtra(DisplayActivity.EXTRA_HOST, address)
                .putExtra(DisplayActivity.EXTRA_PORT, port)
        )
    }

    companion object {
        private const val PREFS = "tabscreen"
        private const val KEY_LAST_ADDRESS = "last_address"
        private const val KEY_LAST_PORT = "last_port"
    }
}

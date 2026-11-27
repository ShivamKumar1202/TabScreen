package app.tabscreen

import app.tabscreen.network.SshTunnel

/**
 * Hands the open SSH tunnel from the connect screen to the display screen.
 *
 * The tunnel is owned by whoever is streaming, not by the connect activity:
 * a connect activity that finishes must not tear down the tunnel that the
 * display activity is actively using. [DisplayActivity] releases it on destroy,
 * which is the one point where the session is genuinely over.
 */
object TunnelHolder {
    private var tunnel: SshTunnel? = null

    fun set(t: SshTunnel) {
        tunnel?.close()
        tunnel = t
    }

    fun get(): SshTunnel? = tunnel

    fun release() {
        tunnel?.close()
        tunnel = null
    }
}

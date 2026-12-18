package com.viora.nativeplayer.tv

import android.content.Intent
import androidx.activity.result.ActivityResultLauncher
import androidx.activity.result.contract.ActivityResultContracts
import java.security.cert.X509Certificate

/** AndroidTest offers one fixed loopback root in memory, never in an exported Intent. */
internal class CatalogPortal private constructor(private var scope: Scope?) {
    private class Scope(val port: Int, val anchor: X509Certificate)
    private val lease = DetailLease()
    val label: String get() = "模拟 HTTPS 片库"

    // These transitions all run on the Activity main thread. An ordinary onStop leaves
    // the detail live; destroying the original MainActivity retires even a claimed one.
    class DetailLease {
        private var open = true
        private var revoke: (() -> Unit)? = null

        fun claim(cancel: () -> Unit): Boolean {
            if (!open || revoke != null) return false
            revoke = cancel
            return true
        }

        fun disarm() {
            open = false
            revoke = null
        }

        fun close() {
            val cancel = revoke
            disarm()
            cancel?.invoke()
        }
    }

    fun detail(owner: MainActivity): Intent? {
        val owned = scope ?: return null
        scope = null
        return Intent(owner, FixtureCatalogActivity::class.java)
            .setAction(FixtureCatalogActivity.offerHostedDetail(owner, owned.port, owned.anchor, lease))
    }

    fun close(owner: MainActivity) {
        scope = null
        FixtureCatalogActivity.cancelHostedDetail(owner)
        lease.close()
    }

    // A stable, separate key never shifts the ordinary ActivityResult registry order.
    fun register(owner: MainActivity, returned: () -> Unit): ActivityResultLauncher<Intent> =
        owner.activityResultRegistry.register("com.viora.fixture.catalog.result", owner,
            ActivityResultContracts.StartActivityForResult()) { returned() }

    companion object {
        private val pending = FixtureActionSlot<CatalogPortal>("com.viora.fixture.catalog.shell.")

        @JvmStatic fun prepareHostedShell(owner: Any, port: Int, anchor: X509Certificate): String {
            FixtureCatalogActivity.checkFixtureAnchor(port, anchor)
            return pending.offer(owner, CatalogPortal(Scope(port, anchor)))
        }

        @JvmStatic fun cancelHostedShell(owner: Any) = pending.cancel(owner)

        fun take(intent: Intent): CatalogPortal? =
            if (intent.data == null && intent.extras?.isEmpty != false) pending.take(intent.action) else null
    }
}

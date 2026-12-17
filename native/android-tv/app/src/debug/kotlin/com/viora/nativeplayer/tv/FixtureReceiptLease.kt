package com.viora.nativeplayer.tv

/**
 * The provider's current receipt owns an open and at most one unread window.
 * Account/version transitions and transfer to a consumer share this lock.
 */
internal class FixtureReceiptLease {
    private var active = true
    private var owner: Any? = null
    private val window = Window()

    @Synchronized fun begin(open: Any): Boolean {
        if (!active || owner != null) return false
        owner = open
        return true
    }

    @Synchronized fun <T : Any> use(open: Any, consume: (Window) -> T): T? =
        if (active && owner === open) consume(window) else null

    @Synchronized fun end(open: Any) {
        if (owner === open) {
            owner = null
            window.discard()
        }
    }

    @Synchronized fun whileActive(action: () -> Boolean): Boolean = active && action()

    @Synchronized fun retireIf(transition: () -> Boolean): Boolean {
        if (!transition()) return false
        active = false
        owner = null
        window.discard()
        return true
    }

    internal class Window {
        private var data: ByteArray? = null
        private var offset = 0

        val hasBytes: Boolean get() = data != null

        fun install(bytes: ByteArray) {
            check(!hasBytes && bytes.isNotEmpty())
            data = bytes
        }

        fun copy(to: ByteArray, start: Int, length: Int): Int {
            val bytes = checkNotNull(data)
            val size = minOf(length, bytes.size - offset)
            bytes.copyInto(to, start, offset, offset + size)
            offset += size
            if (offset == bytes.size) discard()
            return size
        }

        fun discard() {
            data?.fill(0)
            data = null
            offset = 0
        }
    }
}

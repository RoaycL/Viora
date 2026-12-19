package com.viora.nativeplayer.tv

import org.junit.Test
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue

class CatalogPortalLeaseTest {
    @Test fun closingParentBeforeDetailClaimCannotRestoreAuthority() {
        val lease = CatalogPortal.DetailLease()
        lease.close()
        assertFalse(lease.claim { error("closed scope dispatched") })
    }

    @Test fun parentDestroyRevokesLiveDetailExactlyOnce() {
        val lease = CatalogPortal.DetailLease()
        var callbacks = 0
        assertTrue(lease.claim { callbacks++ })
        assertFalse(lease.claim { error("duplicate owner installed") })
        lease.close()
        lease.close()
        assertEquals(1, callbacks)
        assertFalse(lease.claim { error("revoked detail was revived") })
    }

    @Test fun detailDestroyUnlinksParentCallbackAndCannotResurrect() {
        val lease = CatalogPortal.DetailLease()
        assertTrue(lease.claim { error("destroyed detail was retained") })
        lease.disarm()
        lease.close()
        assertFalse(lease.claim { error("destroyed detail was revived") })
    }
}

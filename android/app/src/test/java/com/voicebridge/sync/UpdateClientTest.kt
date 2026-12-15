package com.voicebridge.sync

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class UpdateClientTest {
    @Test fun parsesUpdateMetadata() {
        val update = parseAppUpdate("""{"ok":true,"available":true,"version_code":4,"version_name":"1.3.0","changelog":"修复问题","size_bytes":321,"sha256":"abc"}""")
        assertTrue(update.available)
        assertEquals(4L, update.versionCode)
        assertEquals("1.3.0", update.versionName)
        assertEquals("修复问题", update.changelog)
        assertEquals(321L, update.sizeBytes)
        assertEquals("abc", update.sha256)
    }

    @Test fun comparesVersionCodesNumerically() {
        assertTrue(isNewerVersion(2, 1))
        assertFalse(isNewerVersion(1, 1))
        assertFalse(isNewerVersion(1, 2))
    }
}

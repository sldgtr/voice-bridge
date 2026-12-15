package com.voicebridge.sync

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.Base64

class SyncCoreTest {
    @Test fun parsesShareCodeAndRemovesBridgePath() {
        val json = """{"ws":"wss://bridge.example.com/ws/bridge","token":"secret"}"""
        val encoded = Base64.getUrlEncoder().withoutPadding().encodeToString(json.toByteArray())
        val parsed = SyncCore.parseShareCode("vb1://$encoded")
        assertEquals("https://bridge.example.com", parsed.serverBaseUrl)
        assertEquals("secret", parsed.token)
    }

    @Test fun normalizesManualServerAddress() {
        assertEquals("http://192.168.1.8:18100", SyncCore.normalizeBaseUrl("http://192.168.1.8:18100/ws/bridge/"))
    }

    @Test fun titleMustMatchAnAllowedContact() {
        assertEquals("Alice", SyncCore.matchContactTitle("Alice", listOf("Alice", "Bob")))
        assertEquals("Alice", SyncCore.matchContactTitle("Alice (备注)", listOf("Alice", "Bob")))
        assertNull(SyncCore.matchContactTitle("群聊 (12)", listOf("Alice", "Bob")))
    }

    @Test fun directionIgnoresCenterAndDedupUsesSha256() {
        assertEquals(BubbleDirection.INCOMING, SyncCore.direction(300, 1000))
        assertEquals(BubbleDirection.IGNORE, SyncCore.direction(500, 1000))
        assertEquals(BubbleDirection.OUTGOING, SyncCore.direction(700, 1000))
        assertEquals(SyncCore.messageHash("Alice", "incoming", "Hi"), SyncCore.messageHash("Alice", "incoming", "Hi"))
        assertFalse(SyncCore.messageHash("Alice", "incoming", "Hi").isBlank())
    }

    @Test fun lruEvictsOldestAfterCapacity() {
        val set = SyncCore.LruSet(2)
        set.add("a"); set.add("b"); set.add("c")
        assertFalse(set.contains("a")); assertTrue(set.contains("b")); assertTrue(set.contains("c"))
    }

    @Test fun backfillStopsAfterTwoConsecutiveEmptyPages() {
        val first = SyncCore.recordBackfillPage(BackfillProgress(), 0, 15)
        assertEquals(BackfillStopReason.NONE, first.second)
        assertEquals(1, first.first.consecutiveEmptyPages)
        val second = SyncCore.recordBackfillPage(first.first, 0, 15)
        assertEquals(BackfillStopReason.REACHED_TOP, second.second)
        assertTrue(second.first.stopped)
    }

    @Test fun backfillStopsAtMaximumPageCount() {
        val first = SyncCore.recordBackfillPage(BackfillProgress(), 4, 2)
        assertEquals(BackfillStopReason.NONE, first.second)
        val second = SyncCore.recordBackfillPage(first.first, 3, 2)
        assertEquals(BackfillStopReason.MAX_PAGES, second.second)
        assertEquals(2, second.first.pages)
        assertTrue(second.first.stopped)
    }

    @Test fun backfillRequiresMatchingSingleChatTitle() {
        val targets = listOf("Carol", "Dave")
        assertTrue(SyncCore.isEligibleBackfillTitle("Carol", targets))
        assertFalse(SyncCore.isEligibleBackfillTitle("Carol 群聊 (12)", targets))
        assertFalse(SyncCore.isEligibleBackfillTitle("陌生联系人", targets))
        assertFalse(SyncCore.isEligibleBackfillTitle("Alice, Carol, Dave", targets))
    }
}


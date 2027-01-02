package local.mitvcast.tv

import com.google.gson.JsonObject
import com.google.gson.JsonParser
import okio.ByteString.Companion.encodeUtf8
import org.junit.After
import org.junit.Assert.*
import org.junit.Test
import java.util.UUID

class VodTransportTest {
    private val http = OnlineHttp()
    private val bridge = VodBridge()
    private val address = "https://source.example/api.php/provide/vod/?key=private&ac=list&pg=1"
    private val source = address.encodeUtf8().sha256().hex()
    private val reader = VodBridge.Offer(UUID.randomUUID().toString(), "电脑", "192.168.0.5", cinema = true)
    private val transport = VodTransport(http, bridge) { if (it == source) reader.deviceId else null }
    private val poster = "https://images.example:443/cover.jpg?token=private"
    private val movie = """{"list":[{"vod_id":"42","type_id":5,"type_name":"动作片","vod_name":"山河",
        "vod_pic":"$poster","vod_area":"中国大陆","vod_year":"2026","vod_play_url":
        "https://media.example/v.mp4#http://media.example/b.mp4#https://media.example/a.m3u8?user=secret"}]}"""

    @After fun close() {
        bridge.detach()
        http.close()
    }

    private fun respond(handler: (JsonObject) -> String) {
        val connection = object : VodBridge.Channel {
            override fun browse(source: String, requestId: String, id: String) = throw AssertionError()
            override fun cinema(source: String, requestId: String, query: String) {
                assertEquals(this@VodTransportTest.source, source)
                assertFalse(query.contains("private"))
                assertFalse(query.contains("https"))
                val body = JsonParser.parseString(query).asJsonObject
                assertTrue(body.entrySet().all { it.value.asJsonPrimitive.isString })
                val result = handler(body).encodeUtf8().base64()
                assertTrue(bridge.cinemaPage(this, requestId, 0, result.length, result))
            }
        }
        bridge.announce(connection, source, reader)
    }

    @Test fun selectedSourceSendsOnlyOperationFieldsAndHashesTheOriginalPoster() {
        respond { query ->
            when {
                query.has("poster") -> {
                    assertEquals(setOf("poster"), query.keySet())
                    assertEquals(poster.encodeUtf8().sha256().hex(), query["poster"].asString)
                    "image"
                }
                query["ac"].asString == "list" -> {
                    assertEquals(setOf("ac", "pg"), query.keySet())
                    """{"class":[{"type_id":"5","type_name":"动作片"}]}"""
                }
                query.has("ids") -> {
                    assertEquals(setOf("ids", "ac"), query.keySet())
                    assertEquals("42", query["ids"].asString)
                    movie
                }
                else -> {
                    assertEquals(setOf("ac", "pg", "t", "year", "area"), query.keySet())
                    assertEquals("大陆", query["area"].asString)
                    assertEquals("2026", query["year"].asString)
                    assertEquals("5", query["t"].asString)
                    movie
                }
            }
        }
        VodCatalog(listOf(address), transport).use { catalog ->
            val item = catalog.page(VodQuery(VodSection.MOVIE, year = 2026, area = "中国大陆"), true).items.single()
            assertArrayEquals("image".toByteArray(), transport.poster(item.poster!!))
            val line = catalog.lines(item).single()
            assertEquals("https://media.example/v.mp4", line.episodes.single().url)
        }
    }

    @Test fun restoringAfterReconnectRequiresTheSameSourceToReturnTheSavedIdBeforeRetry() {
        val operations = mutableListOf<String>()
        val key = listOf(VodVariant(source, "42"))
        var exact = false
        respond { query ->
            if (query.has("ids")) {
                operations.add("detail")
                if (operations.size == 3) movie else ""
            } else {
                operations.add("search")
                assertEquals("山河", query["wd"].asString)
                if (exact) movie else movie.replace("42", "55")
            }
        }
        VodCatalog(listOf(address), transport).use { catalog ->
            assertThrows(OnlineCatalog.Invalid::class.java) { catalog.resolve(key, "山河") }
            assertEquals(listOf("detail", "search"), operations)
            operations.clear()
            exact = true
            val result = catalog.resolve(key, "山河")
            assertEquals(key, result.variants)
            assertEquals(1, catalog.lines(result).size)
            assertEquals(listOf("detail", "search", "detail"), operations)
        }
    }
}

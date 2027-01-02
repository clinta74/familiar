package app.familiar.shared

import app.familiar.shared.api.FamiliarApi
import app.familiar.shared.protocol.SpeakerRequest
import app.familiar.shared.protocol.SpeakerView
import app.familiar.shared.protocol.SpeakersView
import app.familiar.shared.ui.settings.newSpeaker
import app.familiar.shared.ui.settings.speakerStatus
import io.ktor.client.HttpClient
import io.ktor.client.engine.mock.MockEngine
import io.ktor.client.engine.mock.respond
import io.ktor.client.engine.mock.toByteArray
import io.ktor.http.HttpHeaders
import io.ktor.http.HttpStatusCode
import io.ktor.http.headersOf
import kotlinx.coroutines.test.runTest
import kotlin.test.Test
import kotlin.test.assertEquals
import kotlin.test.assertNull

class SpeakerTests {
    private fun speaker(id: String, online: Boolean = true, upToDate: Boolean = true, reportedAt: String? = "2027-01-02T03:00:00Z") = SpeakerView(
        id = id, name = "Office", room = "Office", online = online, upToDate = upToDate, wakeWords = listOf("hey_jarvis"), volume = 80, sounds = true,
        followUp = true, microphone = "default", loudspeaker = "default", microphones = emptyList(), loudspeakers = emptyList(), reportedAt = reportedAt,
    )

    @Test
    fun says_how_each_one_is() {
        assertEquals("Connected", speakerStatus(speaker("s1")))
        assertEquals("Connected, and changing its settings…", speakerStatus(speaker("s1", upToDate = false)))
        assertEquals("Not connected", speakerStatus(speaker("s1", online = false)))
        assertEquals("Not connected yet", speakerStatus(speaker("s1", online = false, reportedAt = null)))
    }

    @Test
    fun notices_the_one_a_code_was_for() {
        val view = SpeakersView(listOf(speaker("s1"), speaker("s2")), emptyList(), emptyList())
        assertEquals("s2", newSpeaker(view, setOf("s1"))?.id)
        assertNull(newSpeaker(view, setOf("s1", "s2")))
    }

    @Test
    fun moving_one_sends_its_name_and_room_and_leaves_the_rest() = runTest {
        val sent = mutableListOf<String>()
        val engine = MockEngine { request ->
            sent += "${request.method.value} ${request.url.encodedPath} ${request.body.toByteArray().decodeToString()}"
            if (request.url.encodedPath.endsWith("chime")) respond("", HttpStatusCode.NoContent)
            else respond("""{"speakers":[],"wakeWords":[],"rooms":["Den"]}""", HttpStatusCode.OK, headersOf(HttpHeaders.ContentType, "application/json"))
        }
        val api = FamiliarApi("https://nas:7280", "fam_x_y", HttpClient(engine))

        assertEquals(listOf("Den"), api.updateSpeaker("s1", SpeakerRequest(name = "Office", room = "Den")).rooms)
        api.identifySpeaker("s1")

        assertEquals(listOf("""PUT /api/speakers/s1 {"name":"Office","room":"Den"}""", "POST /api/speakers/s1/chime "), sent)
    }
}

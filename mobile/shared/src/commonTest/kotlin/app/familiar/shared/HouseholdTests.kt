package app.familiar.shared

import app.familiar.shared.api.ApiException
import app.familiar.shared.api.FamiliarApi
import app.familiar.shared.protocol.HouseholdDetailView
import app.familiar.shared.protocol.HouseholdInvitationView
import app.familiar.shared.protocol.HouseholdMemberView
import app.familiar.shared.protocol.HouseholdView
import app.familiar.shared.ui.settings.Route
import app.familiar.shared.ui.settings.householdAbout
import app.familiar.shared.ui.settings.memberAbout
import app.familiar.shared.ui.settings.removalQuestion
import app.familiar.shared.ui.settings.versions
import app.familiar.shared.ui.settings.whyNot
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
import kotlin.test.assertFailsWith
import kotlin.test.assertTrue

class HouseholdTests {
    private val at = "2026-12-28T12:00:00Z"
    private val alex = HouseholdMemberView("a1", "Alex", at, you = true, canRemove = true)
    private val sam = HouseholdMemberView("a2", "Sam", at, you = false, canRemove = true)
    private fun household(vararg members: HouseholdMemberView) = HouseholdDetailView("h1", "Home", members.toList(), emptyList())

    @Test
    fun settings_says_who_is_asking_and_who_is_in_it() {
        assertEquals(Route.Household.about, householdAbout(null))
        assertEquals(Route.Household.about, householdAbout(HouseholdView(null, emptyList(), "alex")))
        assertEquals(
            "Sam has asked you to join Home",
            householdAbout(HouseholdView(null, listOf(HouseholdInvitationView("i1", "Home", "Sam", at)), "alex")),
        )
        assertEquals("Home", householdAbout(HouseholdView(household(alex), emptyList(), "alex")))
        assertEquals("Home, with Sam", householdAbout(HouseholdView(household(alex, sam), emptyList(), "alex")))
    }

    @Test
    fun leaving_says_what_happens_to_what_is_shared() {
        assertTrue("it ends" in removalQuestion(household(alex), alex))
        assertTrue("stay with the others" in removalQuestion(household(alex, sam), alex))
        assertTrue("They keep their own account" in removalQuestion(household(alex, sam), sam))
    }

    @Test
    fun whoever_the_speakers_use_is_shown_with_the_username_they_sign_in_with() {
        val home = HouseholdMemberView("a3", "Household Computer", at, you = false, canRemove = true, home = true, username = "pi-kitchen")
        assertEquals("Signs in as pi-kitchen · Used by your speakers", memberAbout(home))
        assertEquals("You", memberAbout(alex))
        assertEquals("You · Signs in as alex99", memberAbout(alex.copy(username = "alex99")))
        assertEquals(null, memberAbout(sam))
        assertTrue("they keep working" in removalQuestion(household(alex, home), home))
    }

    @Test
    fun settings_shows_both_versions_or_the_one_it_knows() = runTest {
        val engine = MockEngine { respond("""{"version":"0.3.43","revision":"18da643"}""", HttpStatusCode.OK, headersOf(HttpHeaders.ContentType, "application/json")) }
        assertEquals("0.3.43", FamiliarApi("https://nas:7280", client = HttpClient(engine)).serverVersion())
        assertEquals("App version 0.3.44 · Server version 0.3.43", versions("0.3.44", "0.3.43"))
        assertEquals("App version 0.3.44", versions("0.3.44", null))
        assertEquals(null, versions(null, null))
    }

    @Test
    fun each_change_goes_where_the_server_expects_and_answers_with_how_it_is_now() = runTest {
        val asked = mutableListOf<String>()
        val engine = MockEngine { request ->
            asked += "${request.method.value} ${request.url.encodedPath} ${request.body.toByteArray().decodeToString()}".trim()
            respond("""{"household":null,"invitations":[],"suggestedName":"Alex"}""", HttpStatusCode.OK, headersOf(HttpHeaders.ContentType, "application/json"))
        }
        val api = FamiliarApi("https://nas:7280", client = HttpClient(engine))

        assertEquals("Alex", api.household().suggestedName)
        api.createHousehold("Home", "Alex")
        api.renameHousehold("Upstairs")
        api.renameInHousehold("Al")
        api.inviteToHousehold("sam")
        api.joinHousehold("i1", "Sam")
        api.withdrawInvitation("i1")
        api.removeFromHousehold("a2")

        assertEquals(
            listOf(
                "GET /api/household",
                """POST /api/household {"name":"Home","yourName":"Alex"}""",
                """PUT /api/household {"name":"Upstairs"}""",
                """PUT /api/household/me {"name":"Al"}""",
                """POST /api/household/invitations {"username":"sam"}""",
                """POST /api/household/invitations/i1/accept {"name":"Sam"}""",
                "DELETE /api/household/invitations/i1",
                "DELETE /api/household/members/a2",
            ),
            asked,
        )
    }

    @Test
    fun the_servers_reason_for_refusing_is_what_shows() = runTest {
        val engine = MockEngine { respond("""{"error":"There's no account called sam."}""", HttpStatusCode.BadRequest, headersOf(HttpHeaders.ContentType, "application/json")) }
        val failure = assertFailsWith<ApiException> { FamiliarApi("https://nas:7280", client = HttpClient(engine)).inviteToHousehold("sam") }
        assertEquals("There's no account called sam.", whyNot(failure))
        assertTrue("taken back" in whyNot(ApiException(404, FamiliarApi.describe(404, null))))
    }
}

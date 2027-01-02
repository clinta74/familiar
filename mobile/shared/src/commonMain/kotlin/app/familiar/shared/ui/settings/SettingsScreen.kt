package app.familiar.shared.ui.settings

import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import app.familiar.shared.protocol.HouseholdView
import app.familiar.shared.session.FamiliarSession

/** The screens besides the chat, and what each is called. */
enum class Route(val title: String, val about: String) {
    Chat("Chat", ""),
    Shopping("Shopping list", ""),
    Settings("Settings", ""),
    Familiar("Your familiar", "Its name, personality and voice"),
    Studio("Studio", "How it looks"),
    Memories("What it remembers", "Things it has picked up about you"),
    Calendars("Calendars", "The calendars it can see"),
    Household("Household", "The people you live with"),
    Speakers("Speakers", "The ones in your home, and their rooms"),
    Connections("Connections", "Home Assistant, webhooks and MCP tools"),
    Account("Account", "Your details and password"),
    Devices("Devices", "The phones signed in to your account"),

    /** One MCP server, under Connections: its sign-in and its tools. Opened with the server's id. */
    McpServer("MCP server", ""),
}

/** Everything a user can change, as on the web's Settings page (user admin stays on the web). */
@Composable
fun SettingsScreen(session: FamiliarSession, open: (Route) -> Unit, onBack: () -> Unit) {
    var household by remember { mutableStateOf<HouseholdView?>(null) }
    LaunchedEffect(Unit) { runCatching { session.api.household() }.onSuccess { household = it } }

    ScreenFrame("Settings", onBack) {
        Scrolling {
            Card {
                val routes = listOf(Route.Familiar, Route.Studio, Route.Memories, Route.Calendars, Route.Household, Route.Speakers, Route.Connections, Route.Account, Route.Devices)
                routes.forEachIndexed { index, route ->
                    if (index > 0) Divider()
                    ItemRow(route.title, if (route == Route.Household) householdAbout(household) else route.about, onClick = { open(route) })
                }
            }
            Muted("Signed in to ${session.signedIn.server} as ${session.signedIn.username}. Users are managed on the web.")
        }
    }
}

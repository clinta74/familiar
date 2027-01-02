package app.familiar.shared.ui.settings

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.input.KeyboardCapitalization
import androidx.compose.ui.unit.dp
import app.familiar.shared.api.ApiException
import app.familiar.shared.protocol.HouseholdDetailView
import app.familiar.shared.protocol.HouseholdInvitationView
import app.familiar.shared.protocol.HouseholdMemberView
import app.familiar.shared.protocol.HouseholdView
import app.familiar.shared.session.FamiliarSession
import kotlinx.coroutines.launch

/** As long as the server takes; it also checks they're plain enough for the others' familiars to be told. */
private const val MAX_NAME = 24
private const val MAX_HOUSEHOLD_NAME = 40
private const val MAX_USERNAME = 32

/**
 * Makes changes, and shows how the household is after one, or why it couldn't be made - in the card it
 * was made from, as the top of the page may be out of sight behind the keyboard.
 */
private class Changes(val busy: Boolean, val failed: Pair<String, String>?, val make: (card: String, done: () -> Unit, change: suspend () -> HouseholdView) -> Unit) {
    @Composable
    fun Problem(card: String) {
        failed?.takeIf { it.first == card }?.let { ErrorText(it.second) }
    }
}

private const val MEMBERS = "members"
private const val ASK = "ask"
private const val CREATE = "create"

/** The Household line in Settings: who's asking, when someone is, as nothing else in the app says so. */
fun householdAbout(view: HouseholdView?): String = when {
    view?.household != null -> view.household.members.filter { !it.you }.map { it.name }
        .let { others -> if (others.isEmpty()) view.household.name else "${view.household.name}, with ${others.joinToString(", ")}" }
    view != null && view.invitations.isNotEmpty() -> view.invitations.first().let { "${it.invitedBy} has asked you to join ${it.household}" }
    else -> Route.Household.about
}

/** Why a change wasn't made. Not found is an invitation taken back or someone who's left, not a wrong server. */
fun whyNot(problem: Throwable): String =
    if (problem is ApiException && problem.status == 404) "That's not there any more: it was taken back, or they've left." else problem.shown("Couldn't change that.")

/** What taking [member] out means, before it's done: leaving, ending it, or removing someone else. */
fun removalQuestion(household: HouseholdDetailView, member: HouseholdMemberView): String = when {
    !member.you && member.home == true ->
        "Your speakers use its account: they keep working, but nobody else can change their settings."
    !member.you -> "They keep their own account. The family calendar and the shared shopping list stay with the household."
    household.members.size == 1 -> "You're the only one in it, so it ends, and the family calendar with it. You keep the shopping list."
    else -> "The family calendar and the shared shopping list stay with the others."
}

/** The line under someone's name: whether they're you, what they sign in with, and whether the speakers use it. */
fun memberAbout(member: HouseholdMemberView): String? = listOfNotNull(
    "You".takeIf { member.you },
    member.username?.let { "Signs in as $it" },
    "Used by your speakers".takeIf { member.home == true },
).joinToString(" · ").ifEmpty { null }

/**
 * The household: the people someone lives with, so their familiars can pass messages between them.
 * The same as the website's page; each change answers with how it is now.
 */
@Composable
fun HouseholdScreen(session: FamiliarSession, open: (Route) -> Unit, onBack: () -> Unit) {
    val scope = rememberCoroutineScope()
    var view by remember { mutableStateOf<HouseholdView?>(null) }
    var busy by remember { mutableStateOf(false) }
    var loadError by remember { mutableStateOf<String?>(null) }
    var failed by remember { mutableStateOf<Pair<String, String>?>(null) }

    LaunchedEffect(Unit) {
        runCatching { session.api.household() }.onSuccess { view = it }.onFailure { loadError = it.shown("Couldn't load your household.") }
    }

    val changes = Changes(busy, failed) { card, done, make ->
        busy = true
        failed = null
        scope.launch {
            runCatching { make() }
                .onSuccess {
                    view = it
                    done()
                }
                .onFailure { problem ->
                    failed = card to whyNot(problem)
                    // Refused, what it was about may be gone: an invitation taken back, someone who's left.
                    if (problem is ApiException) runCatching { session.api.household() }.onSuccess { view = it }
                }
            busy = false
        }
    }

    ScreenFrame(Route.Household.title, onBack) {
        Scrolling {
            val now = view
            if (now == null) {
                loadError?.let { ErrorText(it) } ?: Loading()
                return@Scrolling
            }

            val household = now.household
            if (household != null) {
                Members(session, household, changes, open)
            } else {
                Muted(
                    "A household is the people you live with, each with an account of their own. Your familiars can pass " +
                        "messages between you, and you share a family calendar and a shopping list.",
                )
                now.invitations.forEach { Invitation(session, it, now.suggestedName, changes) }
                changes.failed?.takeIf { (card, _) -> card != CREATE && now.invitations.none { it.id == card } }?.let { ErrorText(it.second) }
                Create(session, now.suggestedName, changes)
            }
        }
    }
}

@Composable
private fun NameField(value: String, onChange: (String) -> Unit) = OutlinedTextField(
    value,
    { onChange(it.take(MAX_NAME)) },
    label = { Text("What they call you") },
    placeholder = { Text("Sam, Mum…") },
    singleLine = true,
    keyboardOptions = KeyboardOptions(capitalization = KeyboardCapitalization.Words),
    modifier = Modifier.fillMaxWidth(),
)

@Composable
private fun Invitation(session: FamiliarSession, invitation: HouseholdInvitationView, suggested: String, changes: Changes) {
    var name by remember(invitation.id) { mutableStateOf(suggested) }
    Card("Join ${invitation.household}?") {
        Text("${invitation.invitedBy} has asked you to join.")
        NameField(name) { name = it }
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.CenterVertically) {
            BusyButton("Join", changes.busy, enabled = name.isNotBlank()) { changes.make(invitation.id, {}) { session.api.joinHousehold(invitation.id, name.trim()) } }
            TextButton(enabled = !changes.busy, onClick = { changes.make(invitation.id, {}) { session.api.withdrawInvitation(invitation.id) } }) { Text("No thanks") }
        }
        changes.Problem(invitation.id)
    }
}

@Composable
private fun Create(session: FamiliarSession, suggested: String, changes: Changes) {
    var name by remember { mutableStateOf("") }
    var yourName by remember { mutableStateOf(suggested) }
    Card("Start a household") {
        OutlinedTextField(
            name,
            { name = it.take(MAX_HOUSEHOLD_NAME) },
            label = { Text("Its name") },
            placeholder = { Text("Home") },
            singleLine = true,
            keyboardOptions = KeyboardOptions(capitalization = KeyboardCapitalization.Words),
            modifier = Modifier.fillMaxWidth(),
        )
        NameField(yourName) { yourName = it }
        BusyButton("Start it", changes.busy, enabled = name.isNotBlank() && yourName.isNotBlank()) {
            changes.make(CREATE, {}) { session.api.createHousehold(name.trim(), yourName.trim()) }
        }
        changes.Problem(CREATE)
    }
}

@Composable
private fun Members(session: FamiliarSession, household: HouseholdDetailView, changes: Changes, open: (Route) -> Unit) {
    var username by remember { mutableStateOf("") }
    var renaming by remember { mutableStateOf(false) }
    var renamingMe by remember { mutableStateOf(false) }
    var removing by remember { mutableStateOf<HouseholdMemberView?>(null) }
    // Someone to name in the example: a person, not the speakers.
    val other = household.members.firstOrNull { !it.you && it.home != true }

    Card {
        ItemRow(household.name) { TextButton(enabled = !changes.busy, onClick = { renaming = true }) { Text("Rename") } }
        Muted(
            (other?.let { "Say \"tell ${it.name} dinner's ready\" and their familiar tells them, or their phone shows it." }
                ?: "Ask someone to join, and you can send each other messages through your familiars.") +
                " You can remind each other too (\"remind everyone to put the bins out at eight\"), and you share a family calendar " +
                "(\"put the school play on the family calendar, Friday at six\") and one shopping list.",
        )
    }

    Card("Who's in it") {
        household.members.forEachIndexed { index, member ->
            if (index > 0) Divider()
            ItemRow(member.name, memberAbout(member)) {
                if (member.you) TextButton(enabled = !changes.busy, onClick = { renamingMe = true }) { Text("Rename") }
                if (member.canRemove) TextButton(enabled = !changes.busy, onClick = { removing = member }) { Text(if (member.you) "Leave" else "Remove") }
            }
        }
        household.invited.forEach { invited ->
            Divider()
            ItemRow(invited.username, "Asked by ${invited.invitedBy}. They can say yes in their own Settings, under Household.") {
                TextButton(enabled = !changes.busy, onClick = { changes.make(MEMBERS, {}) { session.api.withdrawInvitation(invited.id) } }) { Text("Cancel") }
            }
        }
        changes.Problem(MEMBERS)
    }

    // Making an account is for an administrator in a browser, as Users is; a phone's sign-in can't.
    val home = household.members.firstOrNull { it.home == true }
    Card("The speakers' account") {
        if (home != null) {
            Muted(
                "The speakers in your rooms are signed in as ${home.name}${home.username?.let { " (username $it)" }.orEmpty()}, not as any one of you, " +
                    "because anyone in the room can talk to them. Everyone in ${household.name} can add speakers and change their settings.",
            )
            Divider()
            ItemRow(Route.Speakers.title, Route.Speakers.about, onClick = { open(Route.Speakers) })
        } else {
            Muted(
                "The speakers in your rooms share one account, and everyone in the household can change their settings. " +
                    "An administrator who's in the household can set it up on the website, in Settings, under Household.",
            )
        }
    }

    Card("Ask someone to join") {
        OutlinedTextField(
            username,
            { username = it.take(MAX_USERNAME) },
            label = { Text("Their username") },
            supportingText = { Text("They need an account here already.") },
            singleLine = true,
            keyboardOptions = KeyboardOptions(capitalization = KeyboardCapitalization.None, autoCorrectEnabled = false),
            modifier = Modifier.fillMaxWidth(),
        )
        BusyButton("Ask them", changes.busy, enabled = username.isNotBlank()) {
            changes.make(ASK, { username = "" }) { session.api.inviteToHousehold(username.trim()) }
        }
        changes.Problem(ASK)
    }

    if (renaming) {
        RenameDialog("The household's name", household.name, MAX_HOUSEHOLD_NAME, { renaming = false }) { name ->
            changes.make(MEMBERS, {}) { session.api.renameHousehold(name) }
        }
    }
    if (renamingMe) {
        RenameDialog("What they call you", household.members.first { it.you }.name, MAX_NAME, { renamingMe = false }) { name ->
            changes.make(MEMBERS, {}) { session.api.renameInHousehold(name) }
        }
    }
    removing?.let { member ->
        Confirm(
            title = if (member.you) "Leave ${household.name}?" else "Take ${member.name} out of ${household.name}?",
            text = removalQuestion(household, member),
            confirm = if (member.you) "Leave" else "Remove",
            onConfirm = { changes.make(MEMBERS, {}) { session.api.removeFromHousehold(member.accountId) } },
            onDismiss = { removing = null },
        )
    }
}

@Composable
private fun RenameDialog(title: String, value: String, max: Int, onDismiss: () -> Unit, save: (String) -> Unit) {
    var name by remember { mutableStateOf(value) }
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(title) },
        text = {
            OutlinedTextField(
                name,
                { name = it.take(max) },
                singleLine = true,
                keyboardOptions = KeyboardOptions(capitalization = KeyboardCapitalization.Words),
                modifier = Modifier.fillMaxWidth(),
            )
        },
        confirmButton = {
            TextButton(enabled = name.isNotBlank(), onClick = {
                onDismiss()
                save(name.trim())
            }) { Text("Save") }
        },
        dismissButton = { TextButton(onClick = onDismiss) { Text("Cancel") } },
    )
}

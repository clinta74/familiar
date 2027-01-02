package app.familiar.shared.ui.settings

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.FilterChip
import androidx.compose.material3.MaterialTheme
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
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.input.KeyboardCapitalization
import androidx.compose.ui.unit.dp
import app.familiar.shared.protocol.SpeakerCodeView
import app.familiar.shared.protocol.SpeakerRequest
import app.familiar.shared.protocol.SpeakerView
import app.familiar.shared.protocol.SpeakersView
import app.familiar.shared.session.FamiliarSession
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

/** As long as the server takes. */
private const val MAX_SPEAKER_NAME = 40
private const val MAX_ROOM = 60

/** How often to look again while the page is open: one being added turns up, one that's moved says so. */
private const val LOOK_AGAIN = 4000L

/** What there is to say about how a speaker is, in a line. */
fun speakerStatus(speaker: SpeakerView): String = when {
    !speaker.online -> if (speaker.reportedAt == null) "Not connected yet" else "Not connected"
    speaker.reportedAt == null -> "Connected, but its program needs updating"
    speaker.upToDate -> "Connected"
    else -> "Connected, and changing its settings…"
}

/** A speaker that's come since [before], the ones there when the code was asked for. */
fun newSpeaker(view: SpeakersView?, before: Set<String>): SpeakerView? = view?.speakers?.firstOrNull { it.id !in before }

/**
 * The speakers in the home: which is which, the room each is in, and adding one. How each listens and
 * sounds (wake words, volume, microphone) is on the website's page.
 */
@Composable
fun SpeakersScreen(session: FamiliarSession, onBack: () -> Unit) {
    val scope = rememberCoroutineScope()
    var view by remember { mutableStateOf<SpeakersView?>(null) }
    var busy by remember { mutableStateOf(false) }
    var error by remember { mutableStateOf<String?>(null) }
    var placing by remember { mutableStateOf<SpeakerView?>(null) }
    var code by remember { mutableStateOf<Pair<SpeakerCodeView, Set<String>>?>(null) }

    LaunchedEffect(Unit) {
        while (true) {
            // Not while a change is being made: an answer from before it would put the old room back.
            if (!busy) {
                runCatching { session.api.speakers() }
                    .onSuccess { if (!busy) view = it }
                    .onFailure { if (view == null) error = it.shown("Couldn't load the speakers.") }
            }
            delay(LOOK_AGAIN)
        }
    }

    fun make(fallback: String, change: suspend () -> Unit) {
        busy = true
        error = null
        scope.launch {
            runCatching { change() }.onFailure { error = it.shown(fallback) }
            busy = false
        }
    }

    ScreenFrame(Route.Speakers.title, onBack) {
        Scrolling {
            val now = view
            if (now == null) {
                error?.let { ErrorText(it) } ?: Loading()
                return@Scrolling
            }

            error?.let { ErrorText(it) }
            if (now.speakers.isEmpty()) Muted("No speakers yet. A speaker is a small computer in a room that you talk to with a wake word.")
            now.speakers.forEach { speaker ->
                Speaker(
                    speaker,
                    busy,
                    onIdentify = { make("Couldn't reach it.") { session.api.identifySpeaker(speaker.id) } },
                    onPlace = { placing = speaker },
                )
            }

            val added = code?.let { (_, before) -> newSpeaker(now, before) }
            Card("Add a speaker") {
                val waiting = code
                if (waiting != null && added == null) {
                    Text("On the speaker, run familiar-speaker setup, and give it this address and code:")
                    SelectionContainer {
                        Column {
                            Text(session.signedIn.server)
                            Text(waiting.first.code, style = MaterialTheme.typography.headlineSmall)
                        }
                    }
                    Muted("It's good for one speaker, for ten minutes.")
                    TextButton(onClick = { code = null }) { Text("Done") }
                } else {
                    if (added != null && added.room == null) Text("${added.name} is signed in. Say which room it's in, above.")
                    Muted("Get a code, type it on the speaker, and it turns up here for you to name and give a room.")
                    BusyButton("Get a code", busy) {
                        make("Couldn't make a code.") { code = session.api.speakerCode() to now.speakers.map { it.id }.toSet() }
                    }
                }
            }
            Muted("Wake words, volume, and the microphone and loudspeaker each one uses are on the website, in Settings under Speakers.")
        }
    }

    placing?.let { speaker ->
        PlaceDialog(speaker, view?.rooms.orEmpty(), onDismiss = { placing = null }) { name, room ->
            placing = null
            make("Couldn't change that.") { view = session.api.updateSpeaker(speaker.id, SpeakerRequest(name = name, room = room)) }
        }
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun Speaker(speaker: SpeakerView, busy: Boolean, onIdentify: () -> Unit, onPlace: () -> Unit) {
    Card(speaker.name) {
        Text(speaker.room?.let { "In the $it" } ?: "No room yet")
        Muted(speakerStatus(speaker))
        speaker.problem?.let { ErrorText(it) }
        FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            TextButton(enabled = !busy, onClick = onPlace) { Text(if (speaker.room == null) "Name it and choose a room" else "Move or rename") }
            if (speaker.online && speaker.reportedAt != null) TextButton(enabled = !busy, onClick = onIdentify) { Text("Identify") }
        }
    }
}

/** Its name and room: one of the home's, to tap, or another, typed. */
@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun PlaceDialog(speaker: SpeakerView, rooms: List<String>, onDismiss: () -> Unit, save: (name: String, room: String?) -> Unit) {
    var name by remember(speaker.id) { mutableStateOf(speaker.name) }
    var room by remember(speaker.id) { mutableStateOf(speaker.room.orEmpty()) }
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("Where is it?") },
        text = {
            Column(Modifier.verticalScroll(rememberScrollState()), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                val words = KeyboardOptions(capitalization = KeyboardCapitalization.Words)
                OutlinedTextField(
                    name, { name = it.take(MAX_SPEAKER_NAME) }, label = { Text("Name") }, singleLine = true, keyboardOptions = words, modifier = Modifier.fillMaxWidth(),
                )
                OutlinedTextField(
                    room, { room = it.take(MAX_ROOM) }, label = { Text("Room") }, singleLine = true, keyboardOptions = words, modifier = Modifier.fillMaxWidth(),
                )
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    rooms.forEach { FilterChip(selected = it == room, onClick = { room = it }, label = { Text(it) }) }
                }
            }
        },
        confirmButton = { TextButton(enabled = name.isNotBlank(), onClick = { save(name.trim(), room.trim().ifEmpty { null }) }) { Text("Save") } },
        dismissButton = { TextButton(onClick = onDismiss) { Text("Cancel") } },
    )
}

package com.krishna.remindly

import android.content.Context
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Checkbox
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.RadioButton
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.google.android.gms.auth.api.signin.GoogleSignIn
import com.google.android.gms.common.api.ApiException
import kotlinx.coroutines.flow.MutableStateFlow

/*
 * Account switcher screens (approved design D4):
 *  1 the ACCOUNT block in the ☰ drawer, 2 the Switch account sheet, 3 the confirmation, 4 the line after a
 *  switch, 5 the rows in Settings → Google Account, and the "Missed while away" summary.
 * Every sheet is the house EditorSheet: 25% bottom clearance and one row of equal-width buttons.
 */

/** Opens the Switch account sheet from anywhere (the drawer, Settings). */
object AccountUi {
    val sheetOpen = MutableStateFlow(false)
    /** Asks the host to open Google's account chooser for a new ID. */
    val addRequested = MutableStateFlow(0)
    fun open() { sheetOpen.value = true }
    fun requestAdd() { addRequested.value = addRequested.value + 1 }
}

fun accountColour(hex: String?): Color =
    runCatching { Color(android.graphics.Color.parseColor(hex ?: ACCOUNT_COLOURS[0])) }.getOrDefault(Color(0xFF2563EB))

/** How a saved account reads in a list: its e-mail, and what its reminders are doing. Pure, so it is unit-tested. */
fun accountRowStatus(a: SavedAccount, activeUid: String): String {
    val email = a.email.ifBlank { "Google ID" }
    return if (a.uid == activeUid) "$email · active" else "$email · reminders paused"
}

/** The confirmation text, in the words of the approved design. Pure, so it is unit-tested. */
fun switchConfirmBody(targetName: String, currentName: String?): String =
    if (currentName.isNullOrBlank()) "While $targetName is active, only its reminders, shop arrivals and call reminders ring on this phone."
    else "While $targetName is active, $currentName's reminders, shop arrivals and call reminders stay silent on this phone. " +
        "They are not lost and return when you switch back."

fun missedTitle(account: String): String = "Missed while away · $account"

/** At most eight lines, then "and N more". Pure, so it is unit-tested. */
fun missedLines(titles: List<String>, max: Int = 8): List<String> =
    if (titles.size <= max) titles else titles.take(max) + "and ${titles.size - max} more"

@Composable
fun AccountDot(name: String?, colour: String?, size: Int = 28) {
    Box(
        contentAlignment = Alignment.Center,
        modifier = Modifier.size(size.dp).clip(CircleShape).background(accountColour(colour))
    ) { Text(accountInitial(name), color = Color.White, fontWeight = FontWeight.Bold, fontSize = (size * 0.46f).sp) }
}

/** 1 · The ACCOUNT block above MODE in the ☰ drawer. Tapping it opens the Switch account sheet. */
@Composable
fun AccountDrawerBlock(onOpen: () -> Unit) {
    val file by Accounts.state.collectAsState()
    val active = activeAccount(file)
    Text("ACCOUNT", style = MaterialTheme.typography.labelSmall, color = InkHint, fontWeight = FontWeight.Bold,
        modifier = Modifier.padding(start = 10.dp, bottom = 4.dp))
    Row(
        verticalAlignment = Alignment.CenterVertically,
        modifier = Modifier.fillMaxWidth().padding(vertical = 2.dp)
            .clip(RoundedCornerShape(12.dp))
            .clickable { onOpen() }
            .semantics { contentDescription = "Account " + (active?.let(::accountLabel) ?: "$NO_ACCOUNT_NAME, no account") + ". Switch account" }
            .padding(horizontal = 12.dp, vertical = 10.dp)
    ) {
        AccountDot(active?.name ?: NO_ACCOUNT_NAME, active?.colour ?: "#6B7280")
        Spacer(Modifier.width(10.dp))
        Column(Modifier.weight(1f)) {
            Text(active?.name ?: NO_ACCOUNT_NAME, style = MaterialTheme.typography.bodyLarge, fontWeight = FontWeight.Bold,
                color = InkPrimary, maxLines = 1, overflow = TextOverflow.Ellipsis)
            Text(active?.email?.ifBlank { null } ?: "No account", style = MaterialTheme.typography.bodySmall, color = InkSubtle,
                maxLines = 1, overflow = TextOverflow.Ellipsis)
        }
        Text("▾", color = InkSubtle, fontWeight = FontWeight.Bold)
    }
    Spacer(Modifier.height(10.dp))
}

/** The thin strip in the active account's colour along the top, only while more than one ID is saved. */
@Composable
fun AccountStrip() {
    val file by Accounts.state.collectAsState()
    if (!showsAccountIdentity(file)) return
    val active = activeAccount(file) ?: return
    Box(Modifier.fillMaxWidth().height(4.dp).background(accountColour(active.colour))
        .semantics { contentDescription = "Account ${active.name}" })
}

/** One host at the activity root: the Switch account sheet, the confirmation, the summary, Google's chooser. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun AccountHost() {
    val context = LocalContext.current
    val file by Accounts.state.collectAsState()
    val open by AccountUi.sheetOpen.collectAsState()
    val busy by Accounts.busy.collectAsState()
    val notice by Accounts.notice.collectAsState()
    val missed by Accounts.missed.collectAsState()
    val needsChooser by Accounts.needsChooser.collectAsState()
    val addRequested by AccountUi.addRequested.collectAsState()
    var confirmFor by remember { mutableStateOf<SavedAccount?>(null) }
    val accent = SettingsAccent

    val chooser = rememberLauncherForActivityResult(ActivityResultContracts.StartActivityForResult()) { res ->
        val task = GoogleSignIn.getSignedInAccountFromIntent(res.data)
        try {
            val acct = task.getResult(ApiException::class.java)
            Accounts.onGoogleSignedIn(context, acct.email, acct.idToken)
        } catch (e: ApiException) {
            Accounts.onChooserCancelled(context)
            when (e.statusCode) {
                12501, 12502 -> Unit    // closed without choosing
                7 -> Accounts.notice.value = "No internet connection. Try again."
                else -> {
                    Logger.e(context, "ACCOUNT", e, "Google's account chooser failed (code ${e.statusCode})")
                    Accounts.notice.value = "Google sign-in failed (code ${e.statusCode}). Nothing was changed."
                }
            }
        }
    }

    fun startAdd(ctx: Context) {
        // Google's chooser only appears when no ID is selected in its client, so that is cleared first.
        runCatching {
            GoogleSync.client(ctx).signOut().addOnCompleteListener {
                runCatching { chooser.launch(GoogleSync.signInIntent(ctx)) }
                    .onFailure { Logger.e(ctx, "ACCOUNT", it, "Google's account chooser could not be opened") }
            }
        }.onFailure {
            Logger.e(ctx, "ACCOUNT", it, "Google's account chooser could not be opened")
            Accounts.notice.value = "Google's account chooser could not be opened."
        }
    }

    // A request from Settings ("Add another Google ID") lands here, where the chooser lives.
    val addSeen = remember { mutableStateOf(addRequested) }
    LaunchedEffect(addRequested) {
        if (addRequested != addSeen.value) { addSeen.value = addRequested; startAdd(context) }
    }

    // 4 · the line after a switch, and every other result, is one line.
    LaunchedEffect(notice) {
        val line = notice ?: return@LaunchedEffect
        runCatching { android.widget.Toast.makeText(context.applicationContext, line, android.widget.Toast.LENGTH_LONG).show() }
            .onFailure { Logger.e(context, "ACCOUNT", it, "notice could not be shown: $line") }
        Accounts.notice.value = null
    }

    // Google refused the silent sign-in of a saved ID: its own chooser, one extra tap.
    LaunchedEffect(needsChooser) {
        val email = needsChooser ?: return@LaunchedEffect
        Accounts.needsChooser.value = null
        runCatching { chooser.launch(Accounts.googleClientFor(context, email).signInIntent) }
            .onFailure { Logger.e(context, "ACCOUNT", it, "Google's account chooser could not be opened for a saved ID") }
    }

    fun requestSwitch(a: SavedAccount) {
        if (file.confirmSwitch) confirmFor = a
        else { AccountUi.sheetOpen.value = false; Accounts.switchTo(context, a.uid) }
    }

    // 3 · Confirm the switch — the first time, and every time until "Do not ask again" is ticked.
    confirmFor?.let { target ->
        var dontAsk by remember(target) { mutableStateOf(false) }
        EditorSheet(
            title = "Switch to ${target.name}?",
            accent = accent,
            onDismiss = { confirmFor = null },
            actions = {
                EditorActionRow(
                    accent = accent,
                    onCancel = { confirmFor = null },
                    onSave = {
                        if (dontAsk) Accounts.stopConfirming(context)
                        confirmFor = null
                        AccountUi.sheetOpen.value = false
                        Accounts.switchTo(context, target.uid)
                    },
                    saveEnabled = !busy,
                    saveLabel = "Switch"
                )
            }
        ) {
            Text(switchConfirmBody(target.name, activeAccount(file)?.name), style = MaterialTheme.typography.bodyMedium, color = InkPrimary)
            Spacer(Modifier.height(6.dp))
            Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth().clickable { dontAsk = !dontAsk }) {
                Checkbox(checked = dontAsk, onCheckedChange = { dontAsk = it })
                Text("Do not ask again", style = MaterialTheme.typography.bodyMedium, color = InkPrimary)
            }
        }
        return
    }

    // "Missed while away" after switching back.
    missed?.let { m ->
        EditorSheet(
            title = missedTitle(m.account),
            accent = accent,
            onDismiss = { Accounts.missed.value = null },
            actions = {
                Button(
                    onClick = { Accounts.missed.value = null },
                    colors = ButtonDefaults.buttonColors(containerColor = accent),
                    modifier = Modifier.fillMaxWidth().height(50.dp)
                ) { Text("OK", color = Color.White, fontWeight = FontWeight.Bold) }
            }
        ) {
            Text(
                if (m.titles.size == 1) "1 reminder came due while this account was paused. It is in its list, marked overdue."
                else "${m.titles.size} reminders came due while this account was paused. They are in their lists, marked overdue.",
                style = MaterialTheme.typography.bodyMedium, color = InkPrimary
            )
            Spacer(Modifier.height(6.dp))
            missedLines(m.titles).forEach { Text("•  $it", style = MaterialTheme.typography.bodyMedium, color = InkPrimary, maxLines = 2, overflow = TextOverflow.Ellipsis) }
        }
        return
    }

    if (!open) return

    // 2 · Switch account
    EditorSheet(
        title = "Switch account",
        accent = accent,
        onDismiss = { AccountUi.sheetOpen.value = false },
        actions = {
            EditorActionRow(
                accent = accent,
                onCancel = { AccountUi.sheetOpen.value = false },
                onSave = { AccountUi.sheetOpen.value = false; startAdd(context) },
                saveEnabled = !busy && canAddAccount(file),
                saveLabel = if (file.accounts.isEmpty()) "Sign in" else "Add Google ID",
                cancelLabel = "Close"
            )
        }
    ) {
        if (file.active.isEmpty()) AccountRow(NO_ACCOUNT_NAME, "#6B7280", "No account · active", trailing = { Text("✓ Active", color = accent, fontWeight = FontWeight.Bold) })
        file.accounts.forEach { a ->
            val isActive = a.uid == file.active
            AccountRow(a.name, a.colour, accountRowStatus(a, file.active), trailing = {
                if (isActive) Text("✓ Active", color = accent, fontWeight = FontWeight.Bold)
                else OutlinedButton(onClick = { requestSwitch(a) }, enabled = !busy) { Text("Switch", fontWeight = FontWeight.Bold) }
            })
        }
        Spacer(Modifier.height(8.dp))
        Text(
            if (canAddAccount(file)) "＋ Add another Google ID · ${accountCountLabel(file)} saved"
            else "$MAX_ACCOUNTS of $MAX_ACCOUNTS Google IDs are saved. Remove one in Settings → Google Account to add another.",
            style = MaterialTheme.typography.bodySmall, color = InkSubtle
        )
        Text("Reminders ring for the active account only.", style = MaterialTheme.typography.bodySmall, color = InkSubtle)
    }
}

@Composable
private fun AccountRow(name: String, colour: String, status: String, trailing: @Composable () -> Unit) {
    Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth().padding(vertical = 6.dp)) {
        AccountDot(name, colour, 34)
        Spacer(Modifier.width(10.dp))
        Column(Modifier.weight(1f)) {
            Text(name, style = MaterialTheme.typography.bodyLarge, fontWeight = FontWeight.Bold, color = InkPrimary, maxLines = 1, overflow = TextOverflow.Ellipsis)
            Text(status, style = MaterialTheme.typography.bodySmall, color = InkSubtle, maxLines = 2, overflow = TextOverflow.Ellipsis)
        }
        Spacer(Modifier.width(8.dp))
        trailing()
    }
}

/**
 * 5 · Settings → Google Account: the saved IDs. The active one first; a paused one offers Switch and, under ⋮,
 * Rename and "Remove from this phone". Below: "Add another Google ID".
 */
@Composable
fun AccountSettingsRows() {
    val context = LocalContext.current
    val file by Accounts.state.collectAsState()
    val busy by Accounts.busy.collectAsState()
    var removing by remember { mutableStateOf<SavedAccount?>(null) }
    var renaming by remember { mutableStateOf<SavedAccount?>(null) }
    if (file.accounts.isEmpty()) return

    Text("Google IDs on this phone · ${accountCountLabel(file)}", style = MaterialTheme.typography.labelLarge, fontWeight = FontWeight.SemiBold)
    file.accounts.sortedByDescending { it.uid == file.active }.forEach { a ->
        val isActive = a.uid == file.active
        var menu by remember(a.uid) { mutableStateOf(false) }
        AccountRow(a.name, a.colour, accountRowStatus(a, file.active), trailing = {
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(2.dp)) {
                if (isActive) Text("✓ Active", color = SettingsAccent, fontWeight = FontWeight.Bold)
                else TextButton(onClick = { AccountUi.open() }, enabled = !busy) { Text("Switch", fontWeight = FontWeight.Bold) }
                Box {
                    // No renaming or removing while a switch is under way: it works on the list the switch is changing.
                    TextButton(onClick = { menu = true }, enabled = !busy, modifier = Modifier.semantics { contentDescription = "More for ${a.name}" }) { Text("⋮", fontWeight = FontWeight.Bold) }
                    DropdownMenu(expanded = menu, onDismissRequest = { menu = false }) {
                        DropdownMenuItem(text = { Text("Rename") }, onClick = { menu = false; renaming = a })
                        // D1: the active ID can be removed too — the phone signs out of it first, then switches on.
                        DropdownMenuItem(text = { Text("Remove from this phone", color = OverdueRed) }, onClick = { menu = false; removing = a })
                    }
                }
            }
        })
    }
    TextButton(onClick = { AccountUi.requestAdd() }, enabled = !busy && canAddAccount(file)) {
        Text(if (canAddAccount(file)) "＋ Add another Google ID" else "$MAX_ACCOUNTS of $MAX_ACCOUNTS Google IDs saved", fontWeight = FontWeight.Bold)
    }
    Text("One account is active at a time. Reminders, shop arrivals and call reminders ring for the active account only.",
        style = MaterialTheme.typography.labelSmall, color = InkHint)

    removing?.let { a ->
        val isActive = a.uid == file.active
        val others = file.accounts.filter { it.uid != a.uid }
        var next by remember(a.uid) { mutableStateOf(accountAfterRemoving(file, a.uid)?.uid) }
        AlertDialog(
            onDismissRequest = { removing = null },
            title = { Text("Remove ${a.name} from this phone?") },
            text = {
                Column {
                    Text("${a.email.ifBlank { a.name }}: its tasks, lists and calls leave this phone. A backup copy is kept first " +
                        "(Settings → Backup & Restore → set-aside data) until you delete it. The Google account and its cloud data are not touched.")
                    if (isActive) {
                        Text(
                            if (others.isEmpty()) "${a.name} is the active ID and the only one saved. The phone signs out of it first and then stays on \"This phone, no account\"."
                            else "${a.name} is the active ID. The phone signs out of it first, removes it, then switches to:",
                            modifier = Modifier.padding(top = 8.dp), fontWeight = FontWeight.SemiBold
                        )
                        others.forEach { o ->
                            Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.fillMaxWidth().clickable { next = o.uid }) {
                                RadioButton(selected = next == o.uid, onClick = { next = o.uid })
                                Text(accountLabel(o), style = MaterialTheme.typography.bodyMedium)
                            }
                        }
                    }
                }
            },
            confirmButton = {
                TextButton(onClick = {
                    val problem = if (isActive) Accounts.removeActive(context, a.uid, next) else Accounts.remove(context, a.uid)
                    removing = null
                    Accounts.notice.value = problem ?: "${a.name} was removed from this phone. A backup copy was kept."
                }) { Text("Remove", color = OverdueRed, fontWeight = FontWeight.Bold) }
            },
            dismissButton = { TextButton(onClick = { removing = null }) { Text("Cancel") } }
        )
    }
    renaming?.let { a ->
        var name by remember(a.uid) { mutableStateOf(a.name) }
        var problem by remember(a.uid) { mutableStateOf<String?>(null) }
        AlertDialog(
            onDismissRequest = { renaming = null },
            title = { Text("Rename account") },
            text = {
                Column {
                    OutlinedTextField(value = name, onValueChange = { name = it.take(20); problem = null }, singleLine = true, label = { Text("Name") })
                    Text(a.email, style = MaterialTheme.typography.bodySmall, color = InkSubtle)
                    problem?.let { Text(it, style = MaterialTheme.typography.bodySmall, color = OverdueRed) }
                }
            },
            confirmButton = {
                TextButton(onClick = {
                    problem = Accounts.rename(context, a.uid, name)
                    if (problem == null) renaming = null
                }) { Text("Save", fontWeight = FontWeight.Bold) }
            },
            dismissButton = { TextButton(onClick = { renaming = null }) { Text("Cancel") } }
        )
    }
}

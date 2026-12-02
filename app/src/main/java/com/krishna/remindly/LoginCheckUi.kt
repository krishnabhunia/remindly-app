package com.krishna.remindly

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.RadioButton
import androidx.compose.material3.RadioButtonDefaults
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import java.io.File

/*
 * v2.22 — the login-check sheets (approved design D2, issue #32).
 *
 * One host at the activity root shows the sheet for cases B, D, F and G wherever the person is (the
 * check can start at app launch, after the Google account chooser, or when Cloud sync is switched on).
 * Every sheet is the house EditorSheet, so it carries the 25% bottom clearance and the one-row,
 * equal-width action buttons. Cases A, C and E never open a sheet: they show one line.
 */

/** The heading of each sheet, in the words of the approved design. Pure, so it is unit-tested. */
fun loginSheetTitle(check: LoginCheckResult): String = when (check.outcome) {
    LoginOutcome.ASK_COPY_OR_BLANK -> "This Google ID has no Remindly data yet"
    LoginOutcome.ASK_MERGE_OR_CLOUD_ONLY -> "This Google ID already has data"
    LoginOutcome.STOP_OTHER_ACCOUNT -> "This phone's data belongs to " + (check.ownerEmail?.takeIf { it.isNotBlank() } ?: "another Google ID")
    LoginOutcome.CHECK_FAILED -> "Could not check this account"
    else -> "Checking this account"
}

/** The two choices of a sheet as (choice, title, hint), in the order they are shown. */
fun loginSheetOptions(check: LoginCheckResult): List<Triple<LoginChoice, String, String>> {
    val me = check.email?.takeIf { it.isNotBlank() } ?: "this Google ID"
    val owner = check.ownerEmail?.takeIf { it.isNotBlank() } ?: "The other Google ID"
    return when (check.outcome) {
        LoginOutcome.ASK_COPY_OR_BLANK -> listOf(
            Triple(LoginChoice.BACKUP_AND_MERGE, "Copy this phone's data in", "A backup is saved first."),
            Triple(LoginChoice.SET_ASIDE_THEN_LINK, "Start blank", "Phone data is set aside. Nothing is uploaded.")
        )
        LoginOutcome.ASK_MERGE_OR_CLOUD_ONLY -> listOf(
            Triple(LoginChoice.BACKUP_AND_MERGE, "Merge both (recommended)", "Backup first; the newer change wins."),
            Triple(LoginChoice.SET_ASIDE_THEN_LINK, "Use the account's data only", "Phone data is set aside.")
        )
        LoginOutcome.STOP_OTHER_ACCOUNT -> listOf(
            Triple(LoginChoice.SET_ASIDE_THEN_LINK, "Keep separate (recommended)", "$owner's data is set aside in a backup."),
            Triple(LoginChoice.BACKUP_AND_MERGE, "Merge into $me…", "Asks once more. Cannot be undone.")
        )
        else -> emptyList()
    }
}

fun loginSheetBody(check: LoginCheckResult): String {
    val me = check.email?.takeIf { it.isNotBlank() } ?: "this Google ID"
    return when (check.outcome) {
        LoginOutcome.ASK_COPY_OR_BLANK -> "Signed in as $me. This phone has ${check.counts} not linked to any Google ID."
        LoginOutcome.ASK_MERGE_OR_CLOUD_ONLY -> "Signed in as $me. This phone also has ${check.counts} not linked to any Google ID."
        LoginOutcome.STOP_OTHER_ACCOUNT -> "You signed in as $me."
        LoginOutcome.CHECK_FAILED -> "Remindly could not read this Google ID's cloud area. Nothing was uploaded and Cloud sync stays off."
        else -> ""
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun LoginCheckHost() {
    val context = LocalContext.current
    val check by LoginGate.pending.collectAsState()
    val busy by LoginGate.busy.collectAsState()
    val notice by LoginGate.notice.collectAsState()

    // Cases A and C (and the result of a choice) are one line, never a question.
    LaunchedEffect(notice) {
        val line = notice ?: return@LaunchedEffect
        runCatching { android.widget.Toast.makeText(context.applicationContext, line, android.widget.Toast.LENGTH_LONG).show() }
            .onFailure { Logger.e(context, "LOGIN", it, "notice could not be shown: $line") }
        LoginGate.notice.value = null
    }

    val current = check ?: return
    var choice by remember(current) { mutableStateOf(preselectedChoice(current.outcome)) }
    var confirmMerge by remember(current) { mutableStateOf(false) }
    val failed = current.outcome == LoginOutcome.CHECK_FAILED
    val accent = SettingsAccent

    EditorSheet(
        title = loginSheetTitle(current),
        accent = accent,
        onDismiss = { LoginGate.later() },
        actions = {
            if (failed) EditorActionRow(
                accent = accent,
                onCancel = { LoginGate.signOut(context) },
                onSave = { LoginGate.retry(context) },
                saveEnabled = !busy,
                saveLabel = "Try again",
                cancelLabel = "Sign out"
            ) else EditorActionRow(
                accent = accent,
                onCancel = { LoginGate.cancel(context) },
                onSave = {
                    val picked = choice ?: return@EditorActionRow
                    // Merging another account's data into this one is the only step that cannot be taken back.
                    if (current.outcome == LoginOutcome.STOP_OTHER_ACCOUNT && picked == LoginChoice.BACKUP_AND_MERGE) confirmMerge = true
                    else LoginGate.choose(context, current, picked)
                },
                // Case B has no pre-selected choice: Continue stays disabled until the person picks one.
                saveEnabled = choice != null && !busy,
                saveLabel = "Continue"
            )
        }
    ) {
        Text(loginSheetBody(current), style = MaterialTheme.typography.bodyMedium, color = InkPrimary)
        loginSheetOptions(current).forEach { (value, title, hint) ->
            val selected = choice == value
            Spacer(Modifier.height(8.dp))
            Surface(
                shape = RoundedCornerShape(12.dp),
                color = SurfaceCard,
                border = BorderStroke(if (selected) 2.dp else 1.dp, if (selected) accent else InkHint),
                modifier = Modifier.fillMaxWidth().clickable(role = Role.RadioButton) { choice = value }
            ) {
                Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.padding(end = 12.dp, top = 4.dp, bottom = 4.dp)) {
                    RadioButton(selected = selected, onClick = { choice = value }, colors = RadioButtonDefaults.colors(selectedColor = accent))
                    Column(Modifier.weight(1f)) {
                        Text(title, fontWeight = FontWeight.SemiBold, color = InkPrimary)
                        Text(hint, style = MaterialTheme.typography.bodySmall, color = InkSubtle)
                    }
                }
            }
        }
        if (!failed && choice == null) {
            Spacer(Modifier.height(6.dp))
            Text("Choose one to continue.", style = MaterialTheme.typography.labelSmall, color = InkHint)
        }
    }

    if (confirmMerge) ConfirmDialog(
        title = "Merge two accounts?",
        text = "The data on this phone belongs to ${current.ownerEmail?.takeIf { it.isNotBlank() } ?: "another Google ID"}. " +
            "Merging uploads it to ${current.email?.takeIf { it.isNotBlank() } ?: "this Google ID"} as well. " +
            "A backup is saved first, but the upload cannot be undone.",
        confirmLabel = "Merge",
        onConfirm = { LoginGate.choose(context, current, LoginChoice.BACKUP_AND_MERGE) },
        onDismiss = { confirmMerge = false }
    )
}

/** Settings → Google Account: whose data this phone holds, and the way back into a postponed check. */
@Composable
fun LoginLinkRows() {
    val context = LocalContext.current
    val waiting by LoginGate.waiting.collectAsState()
    val busy by LoginGate.busy.collectAsState()
    val pending by LoginGate.pending.collectAsState()
    // Re-read when a check finishes, so the line follows the link.
    val owner = remember(waiting, busy, pending) { LoginGate.linkedEmail(context) }
    val linked = remember(waiting, busy, pending) { LoginGate.linkedUid(context) != null }
    if (linked) Text(
        "This phone's data belongs to ${owner ?: "a Google ID"}.",
        style = MaterialTheme.typography.bodySmall, color = InkSubtle
    )
    if (waiting) {
        Text(
            "Cloud sync is waiting: this account has not been checked yet, so nothing is uploaded.",
            style = MaterialTheme.typography.bodySmall, color = OverdueRed
        )
        OutlinedButton(enabled = !busy, onClick = { LoginGate.retry(context) }) { Text(if (busy) "Checking…" else "Check this account") }
    }
}

/** Settings → Backup & Restore: the set-aside copies, kept until the person deletes them. */
@Composable
fun SetAsideRows() {
    val context = LocalContext.current
    var tick by remember { mutableStateOf(0) }
    val pending by LoginGate.pending.collectAsState()
    val busy by LoginGate.busy.collectAsState()
    val files = remember(tick, pending, busy) { SetAside.files(context) }
    var restore by remember { mutableStateOf<File?>(null) }
    var delete by remember { mutableStateOf<File?>(null) }
    var message by remember { mutableStateOf<String?>(null) }
    if (files.isEmpty() && message == null) return

    Spacer(Modifier.padding(4.dp))
    Text("Set-aside data", style = MaterialTheme.typography.labelLarge, fontWeight = FontWeight.SemiBold)
    Text(
        "Copies made when a different Google ID took over this phone. They stay until you delete them.",
        style = MaterialTheme.typography.bodySmall, color = InkSubtle
    )
    files.forEach { f ->
        Text(f.name.removeSuffix(".json"), style = MaterialTheme.typography.bodySmall, fontWeight = FontWeight.SemiBold)
        Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
            OutlinedButton(onClick = { restore = f }) { Text("Restore") }
            OutlinedButton(onClick = { delete = f }) { Text("Delete", color = OverdueRed) }
        }
    }
    message?.let { Text(it, style = MaterialTheme.typography.bodySmall, color = InkSubtle) }

    restore?.let { f ->
        val owner = LoginGate.linkedEmail(context)
        ConfirmDialog(
            title = "Restore this copy?",
            text = "Its records are added to the data on this phone" +
                (if (owner != null) ", which syncs to $owner" else "") +
                ". Nothing here is removed, and the set-aside copy is kept.",
            confirmLabel = "Restore",
            onConfirm = {
                val blob = SetAside.restore(context, f)
                message = if (blob == null) "That copy could not be read. It was left untouched."
                else "Restored ${countsText(blob)}."
                tick++
            },
            onDismiss = { restore = null }
        )
    }
    delete?.let { f ->
        ConfirmDialog(
            title = "Delete this copy for good?",
            text = "${f.name} cannot be recovered afterwards.",
            confirmLabel = "Delete",
            onConfirm = {
                message = if (SetAside.delete(context, f)) "Deleted ${f.name}." else "That copy could not be deleted."
                tick++
            },
            onDismiss = { delete = null }
        )
    }
}

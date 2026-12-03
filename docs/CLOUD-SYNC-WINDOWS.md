# Android ↔ Windows cloud sync (beta)

Both apps must sign in to the **same Google account in the same Firebase project**. The
Windows app uses the system browser and a Google **Desktop application** OAuth client;
it does not accept your Google password or an Android/Web OAuth client.

## Sign in on Windows

1. Select **Sign in with Google** at the top right or in **Settings → Account & Sync**.
   In the browser, choose the Google account you use on Android.
2. Remindly checks the account before anything is uploaded (the **login check**, 2.22.0):
   whose data is on this PC, and is the Google ID's cloud area empty? A new account on an
   empty PC starts fresh and an existing account downloads, both without a question. If this
   PC has data that is not linked to a Google ID, or data that belongs to a different ID,
   Remindly asks first. Before it uploads this PC's records into an account it saves
   `%LOCALAPPDATA%\Remindly\backups\pre-cloud-sync-*.json`; data that is set aside goes to
   `backups\set-aside-<email>-<date-time>.json` and stays until you delete it
   (Settings → Backup and your phone).
3. On Android open **Settings → Google Account**, sign in with the same account and
   enable **Cloud sync (beta)**. Both devices require network access.
4. Windows **Settings → Account & Sync** shows connection state, errors and **Sync now**.

Official Windows portable and installed releases include Remindly's Desktop OAuth
client. A build made locally without the embedded client can use **Select Google
Desktop client JSON** once on that Windows profile. A previously saved desktop
client remains available after signing out.

## Configure the release once

1. Open Google Auth Platform → **Clients** in the Firebase project used by Android.
   Reuse the existing **Desktop app** client if you have its downloaded JSON, or
   create a Desktop app client and save the JSON when Google offers it. While the
   consent screen is in Testing, add the Google accounts that will sign in.
   [Remindly project credentials](https://console.cloud.google.com/apis/credentials?project=remindly-5c1e6)
2. Under the GitHub repository's **Settings → Secrets and variables → Actions**,
   set `WINDOWS_OAUTH_CLIENT_JSON` to the downloaded JSON contents. Keep the
   existing `GOOGLE_SERVICES_JSON` Firebase configuration in place.
3. Run the build again. It checks the Desktop client type, client ID, client
   secret and project against Firebase before embedding the client. Install the
   newly built version to use the preconfiguration.

Users still authorize Remindly in their browser. The shipped desktop client is
public application configuration. Personal refresh tokens stay protected by
Windows Data Protection API on the signed-in user's Windows profile.

## Data safety and scope

- Windows reads Firestore **before** writing, then merges records by stable ID and
  `updatedAt`. A newer phone record wins over an older PC record and vice versa.
- Writes go through `documents:commit` with an update-time precondition in the request body
  ("still at the commit time this PC read", or "does not exist yet" for a new record), so a
  concurrent phone edit is never overwritten blindly. A write whose precondition fails is
  skipped, not forced: the newer cloud copy arrives and the next cycle decides by the stamps.
  One record the cloud refuses (rules, size) no longer stops the others; Settings shows the count.
- The `json/updatedAt/schemaVer` envelope matches Android schema 71.
  Unknown Android-only record fields are preserved on Windows writes.
- Soft-delete `deletedAt` tombstones are included. The local file and initial backup remain.
- When cloud sync has been set up, Windows **Delete forever** and **Empty the Bin** hide
  entries in that PC's Bin while retaining deletion tombstones for Android. Android's
  own retention and Bin behavior are unchanged; an individual permanently deleted
  record can remain visible in the Android Bin until its normal expiry.
- **How Windows learns what the cloud holds (since 2.24.1, issue #23).** A live Firestore
  listener (the gRPC `Listen` call the Android SDK's snapshot listeners use) keeps a copy of
  `items`, `calls`, `places`, `shops` and `settings/app`. Every change arrives within seconds,
  **whatever `updatedAt` the writing device stamped on it** — including a phone that put an
  older copy back. Settings → Account & Sync shows **Live updates: connected / not connected**.
- **When the listener is not connected** (offline, a firewall that blocks gRPC): every
  15 seconds Windows asks for documents whose `updatedAt` is above the newest stamp it has seen,
  and every 10 minutes — and on **Sync now** — it reads everything again. The quick query cannot
  see a change stamped at or below that mark (that was 2.16.0's only source, and its daily
  full read never ran because its clock was reset on every cycle); the full re-read does.
- **The re-send rule.** In every cycle each local record that is newer than the cloud's copy is
  uploaded. That is also what repairs a stale overwrite: when the cloud holds an older copy than
  this PC, the PC sends its copy again and both devices end on the newest version.
- **Stamps.** `updatedAt` is the editing device's clock, but an edit is always stamped above
  the stamp the record already carries (both apps), so the later edit wins even when that
  device's clock is behind.
- Local changes are uploaded within about 15 seconds. Firestore use is subject to the Firebase
  project's quotas/billing: each (re)connection of the listener reads every document once, then
  only changes; without the listener a full re-read costs one read per document.
- **Android side (same release).** The phone no longer uploads every record each time its
  process starts. It waits for the first snapshot that is up to date with the server, then
  uploads only records the cloud lacks or that are newer on the phone (`SyncRules.kt`).
- Current Android `Sync.kt` covers items (Tasks, Learn, Buy), calls, saved places, shops
  and the settings document (including shopping lists). Android's city, chain and product
  catalogues are still **local-only**; use manual backup/import for them until Android
  transport and Firebase rules are expanded. Do not label these as cloud-synced.
- Windows retains local appearance, updater, tray and other desktop-only settings.
- Sign-out stops syncing but does not delete local records or backups.
- **Login check (2.22.0).** This PC's data is linked to one Google ID (Settings → Account & Sync
  shows which). Sync runs only while the signed-in ID is that one: signing in a different ID,
  or pressing Sync now, uploads nothing until the account check has been completed. A check
  that cannot be done (offline, or the read is refused) uploads nothing. A PC that was already
  syncing is linked to its ID once, automatically, after the update. The link is stored on the
  PC only; it is never uploaded and an imported backup never changes it.
- Windows cannot create the cloud list settings of a **brand-new** Google ID by itself. Its
  lists reach the cloud after Remindly on Android has signed in to that ID with Cloud sync on.

## Verification checklist (two physical devices and backend)

- [ ] Google browser sign-in establishes the same Firebase UID as Android.
- [ ] First connection makes a pre-sync backup; the phone's existing records survive.
- [ ] Create, edit, complete and delete an item on Android; verify it appears on Windows.
- [ ] Repeat Windows → Android, including a record made while offline and later reconnected.
- [ ] Repeat for calls, shops, saved places, and a renamed/deleted shopping list.
- [ ] Make conflicting edits; verify the newer `updatedAt` version wins.
- [ ] A deleted record must not reappear when the other device reconnects.
- [ ] Settings → Account & Sync shows **Live updates: connected**; edit a task on the phone and
  watch it change on the PC within a few seconds, without pressing Sync now.
- [ ] Phone app force-stopped: tick a task on the PC, wait for "UpToDate", open the phone app.
  The task must be ticked on the phone and must STAY ticked on the PC (2.16.0: the phone put its
  open copy back and the two disagreed).
- [ ] Set the PC clock two minutes ahead, edit a task on the PC, then edit the same task on the
  phone: the phone's later edit must win on both devices. Restore the clock.
- [ ] Unplug the network on the PC: the line reads "Live updates: not connected"; plug it back and
  it returns to "connected" without restarting Remindly.
- [ ] With expired credentials / security-rule denial / offline network, verify the error
  appears in Windows Settings and local changes remain intact.
- [ ] Confirm sign-out stops cloud work, and re-sign-in resumes after explicit opt-in.
- [ ] Repeat navigation in Fluent, Day Board, Command Dark and Today Hub themes.

The automated suite runs the real engine against an in-memory Firestore, and — when
`FIRESTORE_EMULATOR_HOST` is set — the real listener and engine against the Firestore emulator
(`EmulatorLiveSyncTests`; CI has no emulator, so there they return at once). It **cannot prove**
a live Google sign-in, the production security rules or two-device convergence. Do not close
issue #16 before these real-device/backend checks pass.

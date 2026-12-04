# Remindly for Windows — changelog

Each `## X.Y.Z` section is built into the app (ⓘ Info → What's new) and becomes the notes of the update
feed for that version. Write the section for the version a PR releases (beta builds of it show the same
section). Versions 2.12.0 to 2.17.0 shipped without a section here; their notes are on GitHub Releases.

## 2.29.0 — Reminder popups you control at Windows start-up (04-Dec-2026)

### New
- **Dismiss on every reminder card**, and a larger ✕ (32 px) that turns red under the mouse. Dismiss closes the
  card; the reminder is not marked done and stays in the app.
- **Two popup layouts** in Settings → Reminder popups: **A** puts Done · Snooze · Open · Dismiss in one row;
  **B** (default) puts Done and Snooze on the left, Open and Dismiss on the right, with Esc = Dismiss and
  Enter = Done. **Show a sample popup** and **Show a sample summary card** preview them without changing data.
- **At Windows startup**: turn start-up popups on or off, and choose how the reminders already due are shown:
  **Each popup** (most at once: 1, 3 or 5; the rest go on a "+N more" card), **One summary card** (default:
  Done per reminder, Show all, Snooze all, Dismiss all) or **Tray badge only**. **Wait after sign-in**: right
  away, 1 (default), 2 or 5 minutes. With popups off, the tray says "3 reminders due" until you open Remindly.

### Unchanged
- Reminders that come due while the PC is running still pop up as before. These settings stay on this PC.

## 2.28.0 — Choose the browser for Google sign-in (03-Dec-2026)

### New
- **Open Google sign-in in…** The account window lists the browsers on this PC (the Windows default first) and
  **Other program…** for any other browser. Nothing opens until you press **Open sign-in**.
- **Copy sign-in link.** Copies Remindly's own sign-in link, which works in any browser on this PC while the
  countdown runs. Copy it from Remindly, not from the browser's address bar.
- **Remembered per profile.** Tick "Use this browser … from now on"; next time that profile opens sign-in in it
  directly. Change it in Settings → Account & Sync → **Sign-in browser**.
- **Open in another browser ▾** while waiting, and a countdown with **Get a new link** when the 5 minutes run out.

### Changed
- On a profile's first sign-in the browser no longer opens by itself.
- A chosen browser that cannot be started is reported; the default browser is not opened in its place.

## 2.27.1 — phone and PC stay in step (03-Dec-2026)

### Fixed
- **A change on your phone reaches the PC within seconds**, whatever the two clocks say. The PC now listens
  to the cloud live, like the phone does. Before, it asked every 15 seconds for "anything newer than the
  newest change I have seen" and so skipped a phone change that carried an earlier time.
- **A change on the PC is no longer undone when the phone app starts.** The phone stops uploading every
  record at start-up, and when the cloud does end up with an older copy than the PC has, the PC sends its
  copy again.
- **An edit wins even when that device's clock is behind** the device that changed the record before it
  (both apps).
- **One record the cloud refuses no longer holds the others back.** Settings → Account & Sync says how
  many were refused and why.

### Changed
- **Settings → Account & Sync** shows **Live updates: connected** or **not connected**. While they are
  not connected, Remindly still checks the cloud every 15 seconds and re-reads everything every
  10 minutes, and whenever you press **Sync now**.
- Uploads go through Firestore's commit call (the earlier call was refused by Firestore's test server
  whenever an existing record was updated).

### Still not synced
- Cities, chains and products stay on each device.

## 2.27.0 — Separate Update and Downgrade windows (03-Dec-2026)

### New
- **Update window.** It lists only versions newer than the one you run, with the filters **All**, **New Release** and
  **Beta Updates**; each filter shows how many versions it holds and the newest release is already chosen. The
  **Update to vx.y.z** button at the top right and **Settings → Updates → Update…** open it.
- **Downgrade window.** It lists only older versions, with **All Older Version**, **Old Beta Version** and
  **Old Release Version**. Only **Settings → Updates → Downgrade…** opens it.

### Changed
- **Version history is now two windows.** Updating and going back are separate, so an older version never shows up
  where you look for an update.
- **Fewer questions for a release, more for a step back.** A release update installs once you press
  **Update to vx.y.z**. A beta asks once more, and a downgrade always asks. Your data is backed up first, as before.


## 2.26.0 — Remove any profile; choose the default profile (03-Dec-2026)

### New
- **★ Make default** in Settings → Profiles. The default profile is the one the Start-menu icon, an old shortcut
  and Windows start-up open. The profile menu marks it with ★ and Settings shows a **★ Default** label.

### Changed
- **Any profile can be removed**, the first one too. Its folder is kept for 30 days in `profiles\_removed\`,
  exactly like the others. The Google account and its cloud data are not touched.
- **The profile of this window can be removed** from its own Settings: the window closes and the default profile opens.
- **Removing the default profile** asks which profile becomes the default (the first other one is pre-selected).
- **Removing the last profile** starts Remindly again with one new empty profile called "Profile", not signed in.
- A desktop shortcut of the first profile now always opens that profile, even when another profile is the default.

### Good to know
- Going back to a version older than 2.26.0 after removing the first profile, or with another profile as the
  default, opens the first profile from the Start menu again. The version picker says so before it changes version.
- Android: the active Google ID can now be removed too. The phone signs out of it, keeps a backup of its data,
  removes it and switches to the ID you choose.
## 2.25.0 — Share and copy a task list (03-Dec-2026)

### New
- **Share ▾** inside every task list, on Unsorted, All tasks and Learn. The text is one task per line, for example
  `Pay rent - Done` and `Call the bank - Active`.
- **One-click copies** in the Share ▾ menu: **Copy full list**, **Copy Active only**, **Copy Done only** and
  **Copy item names only**. Paste the result anywhere with Ctrl+V. **Ctrl+Shift+C** copies the full open list.
- **Share window** (Share ▾ → Share… or Choose items…): choose **Full list**, **Active**, **Done** or **Choose items**
  and tick the tasks you want. Three switches set each line: Show status, List name on top, Number the lines.
  The preview shows exactly what is sent. Then **Copy**, **WhatsApp** or **E-mail**.
- **Lists page:** each list card's ⋯ menu has **Share…** and **Copy full list**, so a list can be shared without opening it.
- **Settings → Sharing a list → Task lists:** three switches set how the Share window opens and what the one-click
  copies write.

### Good to know
- Only the task name and its status are written. Notes, due dates, reminders and priority are never shared.
  Personal tasks are left out and the message says how many.
- The order is the page's sort with Done and Active mixed: by due date, then tasks without a date in the order added.
- A very long list cannot be handed to WhatsApp or a mail app as a link. Remindly copies it instead and tells you to paste it.
- Sharing only reads the list. Nothing is changed, moved or synced.
- The design's fourth button, **More apps…** (the Windows Share window), is not in this version: it needs a change to
  how Remindly is built. Shopping lists keep the share they already had.

## 2.24.0 — Android account switcher; no change on Windows (02-Dec-2026)

### Good to know
- This version adds the account switcher to the Android app (up to five Google IDs on one phone, one active at a time).
- Nothing changed in Remindly for Windows. Profiles (one window per Google ID) arrived in 2.23.0.

## 2.23.0 — Profiles: one window per Google ID (02-Dec-2026)

### New
- **Profiles.** Open up to five Remindly windows on this PC, each signed in to a different Google ID. Every profile
  has its own data, its own sign-in, its own backups and its own icon in the notification area.
- **Profile chip** beside the sync state (top right, in all four designs). It opens the profile menu: every profile
  on this PC, whether it is open, **＋ Add profile…** and **Manage profiles…**.
- **Add profile** asks for a name and a colour, then opens an empty window. Sign in there; the browser lets you
  choose the other Google ID. A new profile does not start with Windows unless you tick it.
- **Settings → Profiles:** Start with Windows, Rename, Colour, Create desktop shortcut and Remove, per profile.
- **One Google ID, one profile.** Signing in to an ID that another profile already holds is refused, because two
  profiles on one ID would ring every reminder twice. The dialog offers **Choose another ID** or **Go to** that profile.
- **A different Google ID inside a profile** can now **open in a new profile** (pre-selected), so the profile you
  are in stays exactly as it is. "Keep separate here" and "Merge" are still offered.
- **Reminder cards, balloons and the tray tooltip name their profile** once a second profile exists, and each tray
  icon carries its profile's colour dot.

### Changed
- Starting Remindly for a different profile opens a new window. Starting the same profile again brings its window forward.
- Once a second profile exists the window title reads "Remindly 2.23.0 — <profile name>" and a thin colour stripe runs
  along the top. With one profile the title and the tray look as before.
- An update or Setup closes every open profile, updates, and reopens the same set. Profiles that were hidden in the
  notification area come back hidden. With several profiles open, the update asks first.
- **Start with Windows** moved from Settings → General to Settings → Profiles, one switch per profile. The one Windows
  start-up entry starts every profile that has it on.
- Removing a profile closes its window, signs it out and moves its folder to `profiles\_removed\`, where it is kept for
  30 days. The Google account and its cloud data are not touched. The first profile cannot be removed.

### Good to know
- Your existing data is the first profile, called "Default" until you rename it. It stays in the same folder; nothing moves.
- Other profiles live in `%LOCALAPPDATA%\Remindly\profiles\<name>\`. Downloads for updates are shared.
- Update settings (Auto update, beta updates, a pinned version) are kept per profile, but the program itself is shared:
  an update installed from any profile updates all of them.
- A profile that is signed out keeps its data on this PC and still shows its reminders.

## 2.22.0 — Login check: a new or an existing account (01-Dec-2026)

### New
- **Remindly now checks the account before anything is uploaded.** After you choose your Google account, it looks
  at two things: whether that Google ID already has Remindly data, and whose data is on this PC.
- **New account, empty PC:** starts fresh, no question. **Existing account, empty PC:** your data downloads, no question.
- **This PC has data that is not linked to any Google ID:** Remindly asks. For a new account: copy this PC's data
  in, or start blank. For an existing account: merge both (pre-selected), or use the account's data only.
- **This PC's data belongs to a different Google ID:** Remindly stops and asks. **Keep separate** (pre-selected)
  sets the other ID's data aside in a backup; **Merge** asks once more because it cannot be undone.
- **Set-aside data** stays until you delete it. Bring it back or delete it under Settings → Backup and your phone.
- Settings → Account & Sync shows which Google ID this PC's data belongs to.

### Changed
- Signing in with a different Google ID, or turning sync back on after changing the ID, no longer uploads this
  PC's data into that account without asking.
- If the account cannot be checked (no connection, or the read is refused), nothing is uploaded and sync stays off
  until **Try again** succeeds.
- A PC that was already signed in and syncing is linked to that Google ID automatically after the update. Nothing moves.

### Good to know
- A brand-new Google ID gets its lists in the cloud only after Remindly on your phone has signed in to it with
  Cloud sync on. Until then Windows shows "Cloud list settings are not initialized".

## 2.21.0 — Google sign-in on Windows

### New
- Select **Sign in with Google** in the installed or portable Windows app to open your browser and choose your account. New Windows profiles use Remindly’s included desktop client automatically.
- If this PC already has a saved Google desktop client, Remindly keeps using it. You can switch to the built-in client from the sign-in window.

## 2.20.0 — Done animation and your phone's settings (09-Nov-2026)

### New
- **Tick a task** and it does what the phone does: a green **"Moving to Done in 3s · UNDO"** chip counts down
  (the phone's delay for that tab), then a green tick pops over the card, it shrinks away and the gap closes.
  Nothing is saved until the countdown ends; UNDO or unticking keeps it. Works in all four designs, in Buy, the
  Today Hub and Calls.
- **Untick in Done** and the card slides out and comes back in Active with a short glow. The Active / Done count pops.
- With the phone's delay **Off**, the tick plays at once and a "Moved to Done · Undo" snackbar follows.
- **Settings → Follows your phone** shows the phone's settings Windows now uses: Move-to-Done delay, auto-clear
  Done items (to the Bin on the PC), delete style, card details and the reminder-type chip, the "Medium" tag,
  sort (Date, Group, Priority, None), visible tabs, count badges, call card details, 12/24-hour time, the time
  date-only items ring, snooze length, a new item's due date and schedule, and alerts per tab.

### Changed
- Snooze length and the date-only ring time now come from the phone (90 min and 18:00 by default) instead of the
  PC-only settings.
- When Windows "Animation effects" is off, cards only fade.

## 2.19.0 — task lists, finished (09-Nov-2026)

### New
- **Pinned lists** sit under a **Pinned** heading above **All lists**, with a pin icon instead of the word "Pinned".
- **Inside a list**, a **⋯** button next to **Edit list…** offers Edit list, Pin / Unpin and Delete list.
- **Esc** goes back from a list (as Alt+Left does), unless you are typing in a box.
- **List icons**: Edit list now has an icon picker instead of a text box. An icon set on the phone is kept.
- **Calls, Shops and Products**: one click on the name opens it for editing, like tasks and lists.

### Changed
- The top bar shows sync in plain words (**Up to date**, **Syncing…**, **Paused**, **Sync problem**) with a
  coloured dot and a cloud icon; Settings → Account & Sync and ⓘ Info use the same words.

## 2.18.0 — the Info window (09-Nov-2026)

### New
- **ⓘ Info** next to the version in every design (A Fluent, B Day Board, C Command Dark, D Today Hub),
  also on **F1** and in **Settings → About**. Four tabs:
  - **This build** — version, Beta or Stable, the pull request and commit it was made from, when it was
    built, its GitHub tag, its download and how it is installed. A test build says so at the top.
  - **What's implemented** — every feature with the version that first had it; search it or show only
    what is new in this version.
  - **What's new** — this section.
  - **Under the hood** — what this copy uses: C# on .NET 8 with WPF, the data file and sync, updates,
    the design and its fonts; buttons to open the data folder and the log file.
- **Copy build info** puts two lines on the clipboard for a bug report: version, channel, PR, commit, build
  time, then Windows, how Remindly is installed and .NET.
- A test build shows a small **Beta** chip next to the version.

### Changed
- A test build's number (`x.y.z-betaNNN`) is now reserved as its tag on the pull request's commit, so
  running the same build again keeps its number and a new commit always gets the next one.
- The phone's update notes come from this changelog when the version has a section here.

## Next minor release — four designs to choose from (09-Oct-2026)

**Settings → Appearance** now offers four designs for the Windows app. Design **A** is the default; the
choice is kept on this PC only (Android is unchanged, and importing a backup never changes it).

| SrNo. | Design | Layout | Look |
|---|---|---|---|
| 1 | **A · Fluent** (default) | left menu with the Task/Shop switch and counts; your list with a **details pane** beside it | Windows 11: Segoe UI, light grey ground, indigo / green |
| 2 | **B · Day Board** | top bar with a centred Task/Shop pill and section tabs; Tasks/Learn as **Overdue · Today · Tomorrow · Later columns** (with "Move all to today" and "+ Add to today"); Buy shows your **lists side by side** | Manrope, blue / orange |
| 3 | **C · Command Dark** | dark sidebar with **quick views** (Today, Overdue, Next 7 days, Repeating, Personal) and your lists; a **Ctrl+K command bar** that adds to the open section; dense table rows; Buy opens on **everything to buy, grouped by shop** | dark, IBM Plex, violet / mint |
| 4 | **D · Today Hub** | new **Today** home (due today with overdue, call-backs with Call/WhatsApp, next 7 days, learning progress, today's shopping) and a Shop **Overview** (list progress rings, Buy now by store, cheapest shop seen, next trip) | rounded tiles, Plus Jakarta Sans, violet / green |

- Every design keeps the installed version in the main window and the top-right **Update to vX.Y.Z** button,
  which appears only when GitHub offers a newer eligible version.
- New keyboard shortcuts in every design: **Ctrl+1…4** open the menu entries, **Ctrl+M** switches Task / Shop.
- Right-click a task (board cards, rows, tiles) for Edit · Done · Snooze · **Move to today** · Open link · Delete.
- The UI smoke test now opens every screen in every design.
- Fonts bundled under the SIL Open Font License 1.1: Manrope, IBM Plex Sans / Mono, Plus Jakarta Sans.

## 2.11.0 — first Windows release, in step with Android 2.11 (29-Sep-2026)

**Remindly now runs on Windows 10 and 11**, with the same records as the phone.

- **Task mode** — Tasks · Learn · Calls. Quick add, Active / Done, grouped Overdue · Today · Tomorrow ·
  later days, priorities, repeats (daily, weekly on days, monthly on days or "second Monday / last
  Friday", quarterly, yearly, every N, spaced revision), end after N times, snooze, Personal items.
  Completing a recurring item moves it to Done and it comes back on its next day — exactly like Android.
- **Shop mode** — Buy · Shops · Products. **The Buy tab opens on your Lists (Android 2.11):** each card
  shows what is left to buy, a progress bar, where the items are bought, an estimated total and the
  shopping day. Sort by Recent, A–Z or your own order; pin favourites. New list: name, icon, usual
  shop, shopping day (reminder at 9 AM), Private.
- **List menu** — send to WhatsApp, share (copy), preview what is shared, pin, edit, make default,
  duplicate, restart, mark all bought, merge into another list, delete (keep the items in Unsorted,
  move them, or delete them) — with Undo.
- **Inside a list** — everything you add belongs to it; group by date, shop, category or priority;
  "recently bought in this list" and product suggestions while typing; a warning when the item is
  already on another list. **Buy Now** shows every open item from every list, optionally for one shop,
  with "Bought everything here".
- **Sharing** uses the Android format: `Groceries:-`, a blank line, then `1. Milk - 2 / L - Urgent - Bought`.
- **Reminders** pop up bottom-right (Done · Snooze · Open; Call · WhatsApp for call-backs); Ring keeps
  sounding until you act. Remindly keeps running in the notification area and can start with Windows.
- **Import your phone's data** — Settings → Backup → Import reads the Android backup file
  (`remindly-data-*.json`); records merge by id, the newer copy wins, importing twice changes nothing.
- **Version on the home window** — the header always shows "Version X.Y.Z · Installed / Portable".
- **Auto update** (Settings → Updates, on by default) — checks GitHub once a day, the first time on the
  next day, and installs a new version in the background. An installed copy runs the new Setup
  silently; a portable copy swaps its exe; either way Remindly restarts by itself when you are not
  using it. The download is verified (SHA-256) before anything is installed.
- **Setup detects a running Remindly** — it closes it gracefully, updates it and starts it again.
- **Download** — one zip with two folders: `installer/` (Setup) and `portable/` (Remindly.exe).

Stays on the phone: geofenced shop arrivals, call-log detection of missed calls, maps, the home-screen
widgets and cloud sync.

# Remindly for Windows — changelog

Each `## X.Y.Z` section is built into the app (ⓘ Info → What's new) and becomes the notes of the update
feed for that version. Write the section for the version a PR releases (beta builds of it show the same
section). Versions 2.12.0 to 2.17.0 shipped without a section here; their notes are on GitHub Releases.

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

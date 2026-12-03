What the Remindly Windows app can do today, and the version that first had it (shown in the app under ⓘ Info → What's implemented). Add or update a row in every PR that adds a feature; CI checks this table. Features of the Android app only (for example the account switcher, issue #36) are in `docs/RELEASE-NOTES.md`, not in this table.

| SrNo. | Area | What it does | Since |
|---|---|---|---|
| 1 | Tasks | Quick add, Active / Done, grouped Overdue · Today · Tomorrow · later days, priorities, snooze and Personal items. | 2.11.0 |
| 2 | Repeats | Daily, weekly on days, monthly on days or "second Monday / last Friday", quarterly, yearly, every N, spaced revision and end after N times; a done repeat comes back on its next day. | 2.11.0 |
| 3 | Learn | Learning items in their own Learn section, with the same priorities and repeats, including spaced revision. | 2.11.0 |
| 4 | Calls | Call-back reminders; the reminder card offers Call and WhatsApp. | 2.11.0 |
| 5 | Buy lists | Buy opens on your lists: what is left, progress, where items are bought, an estimated total and the shopping day; sort, pin, private lists. | 2.11.0 |
| 6 | List menu | Send to WhatsApp, share or preview, pin, edit, make default, duplicate, restart, mark all bought, merge and delete with Undo. | 2.11.0 |
| 7 | Inside a list | Group by date, shop, category or priority, recently bought suggestions, a warning for items already on another list, and Buy Now across every list. | 2.11.0 |
| 8 | Shops and Products | Keep your shops and products; product suggestions while typing. | 2.11.0 |
| 9 | Reminders | Pop-up cards bottom-right with Done · Snooze · Open; Ring keeps sounding until you act; runs in the notification area and can start with Windows. | 2.11.0 |
| 10 | Phone backup import | Settings → Backup → Import reads the Android backup file; records merge by id, the newer copy wins, importing twice changes nothing. | 2.11.0 |
| 11 | Automatic updates | Checks GitHub, verifies the SHA-256 and installs in the background; Setup closes a running Remindly, updates it and starts it again. | 2.11.0 |
| 12 | One download | One Remindly_x.y.z.zip with portable/, windows-x64/ (installer), Android/ and an empty macOS/ folder. | 2.12.0 |
| 13 | Beta updates | Optional "Include beta updates" in Settings → Updates, off by default and kept per PC. | 2.12.0 |
| 14 | Update button | The main window shows the installed version; "Update to vx.y.z" appears at the top right only when GitHub offers a newer version; checks at start-up. | 2.13.0 |
| 15 | Designs | Settings → Appearance: A Fluent (default), B Day Board, C Command Dark and D Today Hub, remembered on this PC. | 2.14.0 |
| 16 | Today Hub | Design D's Today home and Shop Overview: due today, call-backs, next 7 days, learning progress, list progress rings and Buy now by store. | 2.14.0 |
| 17 | Shortcuts | Ctrl+1…4 open the menu entries and Ctrl+M switches Task / Shop in every design; Ctrl+K opens design C's command bar. | 2.14.0 |
| 18 | Task menu | Right-click a task for Edit · Done · Snooze · Move to today · Open link · Delete. | 2.14.0 |
| 19 | Version history | Settings → Updates → Version history: choose an exact stable or beta version, with rollback warnings and a data snapshot before installing. | 2.15.0 |
| 20 | Account and sync | Sign in with Google and sync live with the Android app through Firestore; Settings → Account & Sync shows the state and Sync now. | 2.16.0 |
| 21 | Sync in the header | The top bar shows your account and the sync state. | 2.16.0 |
| 22 | Deleting with sync | Delete forever and Empty the Bin hide the records on this PC and keep the deletion for the phone. | 2.16.0 |
| 23 | Short beta names | Test builds are named x.y.z-betaNNN (for example 2.17.0-beta001); updates rank them above older beta names and below the stable version. | 2.17.0 |
| 24 | Release notes | Settings → Updates → What's New / Implementations shows what a release contains, also for a version chosen in Version history. | 2.17.0 |
| 25 | Info window | ⓘ next to the version, F1 or Settings → About: this build, what's implemented, what's new and what's under the hood, with Copy build info. | 2.18.0 |
| 26 | Beta chip | A test build shows a small Beta chip next to the version in every design. | 2.18.0 |
| 27 | Task-list parity | Windows reads and merges Android task lists, including empty lists, icons and pins. Tasks opens on list cards in all four designs; All tasks and Unsorted remain available. Create, rename or remove lists and select a task's list in its editor. | 2.18.1 |
| 28 | Full sync retry | Sync now rereads collections instead of relying on device timestamps; scheduled full reads run daily without the deadline sliding on every poll. Late offline changes may require this full read. Invalid cloud records are reported instead of claiming complete sync. | 2.18.1 |
| 29 | Task workspace R1 | Single-click lists and task names, selected view tabs, Back and breadcrumbs, context-aware creation, explicit task destinations, scoped search, list badges and protected editor drafts in all four designs. | 2.18.2 |
| 30 | Task lists finish | Pinned lists under a Pinned heading with a pin icon; a ⋯ menu inside a list (Edit, Pin, Delete); Esc goes back; an icon picker for lists; one click on a call, shop or product name opens it; the header shows sync as plain words with a coloured dot. | 2.19.0 |
| 31 | Done animation and phone settings | Ticking shows the phone's "Moving to Done" countdown with UNDO, then a green tick and the card closing up; unticking in Done slides it back with a glow. Windows follows the phone's settings: Done delay, auto-clear, delete style, card details, Medium tag, sort, visible tabs, badges, call card details, time format, ring time, snooze, new item's due date and per-tab alerts (Settings → Follows your phone). | 2.20.0 |
| 32 | Google sign-in | Official Windows builds include Remindly's Google Desktop client, so users can continue to Google directly without selecting a JSON file. | 2.21.0 |
| 33 | Login check | Before anything is uploaded, Remindly checks whether the Google ID is new or existing and whose data is on this PC. A new account on an empty PC starts fresh, an existing account downloads, and a PC holding unlinked data or another ID's data asks first; another ID's data can be set aside in a backup and restored from Settings. | 2.22.0 |
| 34 | Profiles | One window per Google ID on this PC, up to five. Each profile has its own data, sign-in, backups, tray icon and colour; the chip beside the sync state opens the profile menu. The same Google ID is refused in a second profile, a different ID can open in a new profile, an update reopens the profiles that were open, and Settings → Profiles has Start with Windows, Rename, Colour, Create desktop shortcut and Remove. | 2.23.0 |
| 35 | Share a task list | Share ▾ inside a task list, on Unsorted, All tasks and Learn: copy the full list, only Active, only Done or the item names in one click, or open the Share window to choose items, switch the status, list name and numbering, preview the exact text and send it to the clipboard, WhatsApp or e-mail. A list card's ⋯ menu has Share… and Copy full list; Ctrl+Shift+C copies the open list; Settings → Sharing a list holds the three Task lists switches. | 2.25.0 |
| 36 | Any profile removable, default profile | Every profile can be removed — the first one and the one in this window too (its folder is kept 30 days in profiles\_removed\; removing the last one starts again with one empty profile). **★ Make default** in Settings → Profiles chooses the profile the Start-menu icon, an old shortcut and Windows start-up open; the profile menu marks it with ★. Removing the default asks which profile becomes the default. | 2.26.0 |

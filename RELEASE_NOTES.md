# Latest release notes

This file always holds the notes for the most recent version. Per-version notes live in the `release-notes/` folder, and every change is in `CHANGELOG.md`.

## Tempo 1.0.330

**Roblox brought back after any unexpected end · launches on the version Roblox plays · captions that start on every PC · notifications kept while you're away · tooltips on hover everywhere · smoother tab switches**

### Roblox and accounts
- **A Roblox that ends in the middle of a game is never silent now.** Tempo says whether it crashed, closed by itself, froze or was closed by Roblox's own update, and why when it can tell (Roblox's crash report, Windows' crash record, a graphics driver reset, low memory). Saved accounts are brought back, also after "closed by itself". For an account that isn't saved, the notice has a "Click here to join it again" link.
- **Stuck between games:** a client left on a black or white screen after a teleport, or a join that never reaches a server, is restarted into the game it was in (at most once every 10 minutes, never while you're playing in it).
- **The version picker no longer gets your clients closed.** An older Roblox calls Roblox's installer when it starts, and the installer closed every running client. Launches now start the version Roblox plays, and Tempo tells you when the one you picked can't be kept. Launches wait while the installer runs, and the clients it closes are put back.
- **No double launches:** an account whose client is in a game or still starting isn't launched a second time (Roblox closes one of them with error 276), and one batch of launches runs at a time.
- **The crash & freeze guard** works while the vault is locked, brings each client back into the game it was last in and with the right account, and never brings back a kick, a ban or "playing on another device". With "Tell me when a Roblox client…" off it stays quiet; on, it says "Back in …" after every bring-back.

### Anti-AFK
- **Your PC stays awake** while a client is in a game, and for 3 minutes after, so a teleport or a rejoin doesn't let it sleep. Clicker and macro runs keep it awake too.
- **It works with the clicker and macros running:** presses no longer wait up to 18 minutes. A playing macro stands still for about half a second while anti-AFK presses, and the clicker pauses without its start sound.
- When presses fail (Roblox on another virtual desktop, the focus refused), the status line says so in the warning colour, with the reason.
- A disconnect notice says how long the client had been idle and why no key could be pressed. A Tempo action bound to F13 no longer fires at every press.

### Live Captions
- **Captions start on PCs without Microsoft's Visual C++ runtime** (fresh Windows installs and virtual machines, where "installing a model didn't work"). Tempo carries Microsoft's own runtime files and uses them only when Windows' are missing or older.
- **When captions can't start, Tempo says why** (no sound device, no microphone, no speech model) instead of falling back to Windows' captions bar, which Windows 10 doesn't have. After a sound device problem they try again by themselves.
- Plugging in headphones or changing the default microphone reconnects captions. When Tempo isn't in front, its questions about sound devices come as a notification instead of a box over your game.
- **Model downloads** pick up again after a stall, cancel at once, and are checked against their known size and SHA-256. Closing the download window during a download could crash Tempo.
- **Speakers:** fewer phantom speakers in reaction videos (a new voice is named only after a second look agrees), and small faces such as a webcam in a corner are found.
- The transcript no longer jumps to the top while you read back, and memory goes back to Windows after captions stop.

### Notifications
- **Nothing is missed while you're away.** Notifications that come while Windows is locked or a full-screen app is in front are held, then one card says how many came. Click it to open the history.
- The history marks what's new since you last read it and keeps Tempo's notifications shown through Windows too.
- Five notifications that were English in every language follow your language now, and numbers on screen are written the way your language writes them.
- Windows notifications work on Windows 10 1809. They fell back to balloons there.

### Tooltips
- **Tooltips show when you hover,** in every Tempo window, on the Accounts tab, the status bar, lists and charts. Some showed only after a click, and on the Accounts tab none showed at all.
- **Greyed-out controls show their tooltip,** with what turns them on, and about 70 controls that had none have one now.

### Smoother Tempo
- **Tab switches start moving at the click,** about 8 ms after it instead of 50 to 130 ms, and Tempo follows Windows' "Animation effects" switch.
- **Every page is made ahead** while Tempo waits in the tray, so the first visit to a tab doesn't hold the window.
- **Slower PCs:** Tempo paces itself to how fast the PC makes windows, holds back while a full-screen game runs, and Live debug names anything that holds the window for 100 ms or more.
- **The status bar** always shows the right state, a macro's progress and the second cursor's spam-clicking.

### Macros and keybinds
- A macro stopped by a failing Script step or an error is no longer announced as finished.
- **Input Windows refuses** (for example when the app in front runs as administrator) is told once per run, naming the app.
- The macro editor's delay prompts accept numbers the way your language writes them (1.500, 37,5).
- **Keybinds:** keys that a turned-off feature has let go of are dimmed, and their section says why. Right-click a key for "Clear this key" or "Use the default".

### Look and feel
- **The theme picker shows each theme's colours.**
- **Every scale and language:** buttons and choices cut off at 125 to 200 % are fixed, and a dialog too big for a small screen scrolls instead of squeezing its buttons.
- **A see-through window** (Settings › Window opacity) no longer flashes solid as it opens and closes, and the opacity slider's knob no longer sits in a faint square.
- **Live debug** keeps your place while new lines arrive, colours every warning and fits the screen's scale.

### Fixed
- Leaving the Accounts tab while the vault was still unlocking left it unlocked, even with auto-lock on.
- With a feature turned off, the Tab key could still reach the controls under its cover.
- Ctrl+PageUp/PageDown could land on a tab kept in its own window.
- Game mode no longer takes a maximised borderless window for a game unless it's a known game.

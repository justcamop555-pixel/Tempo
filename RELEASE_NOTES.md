# Latest release notes

This file always holds the notes for the most recent version. Per-version notes live in the `release-notes/` folder, and every change is in `CHANGELOG.md`.

## Tempo 1.0.331

**Press the wheel to autoscroll · smoother scroll bars · Roblox crashes that went unnoticed are caught · settings that take effect at once · the taskbar keeps your logo**

### Scrolling
- **Press the mouse wheel to autoscroll,** as in a browser. It works on any page, list, text or dialog that scrolls: move the pointer away from the mark and it scrolls by itself, faster the further you go. Press and release, then click to stop, or hold the wheel and let go. Turn it off under Settings › Window.
- **Scroll bars are smoother.** A step of a scroll-bar drag takes about 3 ms instead of 10 to 20, and the arrows and the track answer quicker too. Statistics and the macro list repaint far less at each step.
- The wheel no longer stops dead over the macro list or the captions transcript once they reach their end: the page goes on scrolling.
- At 200 % on a 1920-pixel screen, Keybinds fits the window instead of running past its edge.

### Roblox and accounts
- **Crashes that went unnoticed are caught now.** A client is closed and brought back as the same account in the same game when its game window is gone, it shows Roblox's crash message, it stays frozen, or a message sits unanswered while nobody is at the PC. Tempo also reads Roblox's own crash handler, and says so when the graphics driver was reset under Roblox.
- **A game you close yourself stays closed.** That holds when Roblox crashes on its way out, when you close it and walk away, and when you end a client in Task Manager after a freeze Roblox came through. Each of these could put the game back.
- A client that closes while nobody has used the PC for a minute is told and brought back.
- When a client can't come back at once, the notice says why: Roblox is busy, the client didn't start, or Roblox can't be reached. A crash on Roblox's home screen says so, and the status line counts clients with a problem apart from the connected ones.
- Unlocking the vault holds the window about a third less, and smoother play no longer runs while the account manager is off.

### Settings
- **Six switches take effect the moment you change them,** not only after Save: "Hide window to tray when clicking starts", "Minimise to tray instead of closing", "Sleep in tray", "Allow Escape key as emergency stop", "Confirm before exit while running" and "Minimise window during macro record & playback".
- "Record session history and statistics" is saved now (it never was), and while it's off no sessions or macro plays are counted.
- "Launch Tempo when I sign in to Windows" takes effect at once. Turning on "Check that Tempo hasn't been tampered with" checks straight away. With "Write a log file to disk" off, Tempo writes no log from its very first line.
- Loading a profile applies its window settings at once: always on top, opacity, the clicking indicator and the tray menu.

### Look and feel
- **The taskbar button keeps the logo you chose.** After a logo change, Windows could go on showing the old picture there. An animated logo still plays.
- **Picture backdrops stay clean:** no old edges left behind after Tempo scrolls a page for you, a window resize or an animated frame. The sidebar rows follow a new picture, and the profile cards stay centred with their row.
- Buttons on a turned-off feature's cover and in a tab's own window draw over the backdrop, and thin lines along the edges of buttons, drop-downs and list rows are gone.

### Live debug and reliability
- **Live debug** has right-click menus, and Alt+↓ / Alt+↑ jump from problem to problem. It holds still while you drag one of its scroll bars, and has new lines for autoscroll, the taskbar button and where a scroll step's time goes.
- The responsiveness monitor no longer reports Windows shutting down, the PC's sleep or an old message as Tempo freezing.
- Autoscroll leaves the middle button to hold-to-click when that's its trigger, and stays out of the way while a menu is open.

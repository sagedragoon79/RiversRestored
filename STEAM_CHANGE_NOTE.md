[h1]Rivers Restored v1.8.1[/h1]
Save fixes and speed. Maps look the same.

[h2]Fixed[/h2]
[list]
[*][b]Autosaves no longer swap rivers between towns.[/b] Every town's autosaves are named AutoSave 1 and AutoSave 2, so loading one town's autosave could restore another town's rivers and lose its coast. River and coast data are now stored per town. Older saves still load, and a save whose data another town overwrote loads without rivers instead of with the wrong ones.
[*][b]Loading a save after a map preview no longer hangs.[/b] A preview that timed out could freeze the next save load.
[/list]

[h2]New[/h2]
[list]
[*][b]Saved preview images show their seed.[/b] Each PNG in [code]UserData/RiversRestored/Previews/[/code] has the seed code in its corner and at the start of its file name.
[/list]

[h2]Faster[/h2]
[list]
[*][b]New maps[/b] skip work the game throws away: terrain writes it overwrites a moment later (about 3 seconds on a Large map) and scene-wide asset scans (about 0.4 seconds each).
[*][b]Save loads, autosaves, and the New Settlement screen[/b] no longer repeat a slow lookup that cost about 45 ms each time: about a dozen times per load, and twice per frame while the map preview showed.
[*][b]The main menu stays smooth[/b] after you preview a map.
[*]Less log spam: diagnostics that ran for every player now need VerboseDiagnostics.
[/list]

[h2]Changed[/h2]
[list]
[*][b]Fishermen spread out along rivers[/b] instead of crowding the same spot.
[*]The Flowing-Water Animation setting now says what it costs: graphics-card time, not CPU.
[/list]

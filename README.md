# Wallpaper Playlist Shuffler

Shuffles the order of a [Wallpaper Engine](https://www.wallpaperengine.io/) playlist, so a playlist set to **Sorted** plays in a fresh random order.

## The problem

Wallpaper Engine playlists have only two play orders:

- **Sorted** plays the wallpapers in list order. New wallpapers always sit at the end, and after a while you know what comes next.
- **Random** picks at random each time, so wallpapers repeat and some show up far more than others. With a 365-wallpaper playlist, that doesn't work well.

Reordering a big list by dragging it in Wallpaper Engine's UI is tedious. This tool shuffles the list once, properly (every wallpaper exactly once, in random order), and you keep the playlist on Sorted. Run it whenever you add wallpapers, so the new ones are mixed in with the old.

## Use

1. Check the playlists to shuffle and press **Shuffle**. It closes Wallpaper Engine once, shuffles every checked playlist, and starts Wallpaper Engine again. Your checks are remembered.
2. **Undo** restores the order from before the last shuffle of each checked playlist (the same close, edit, restart), in case you shuffled one you had arranged by hand. Up to 10 shuffles per playlist are kept, and they survive restarts. Wallpapers added since the shuffle go to the end.

Wallpaper Engine has to be closed for this to work: it keeps its own copy of the config in memory, ignores changes to the file while it runs, and writes its copy back when it exits.

It is closed the way the tray menu's **Quit** closes it, so its "did not shut down correctly" Safe Start dialog doesn't appear on the next start and "Protect against crashes" can stay on. There is no quit command in its command line and its tray menu can't be reached reliably (the taskbar may be auto-hidden), so the engine's message loop is ended with `WM_QUIT`: it shuts down normally and takes its UI processes with it. (Ending the processes instead leaves the `HKCU\Software\WallpaperEngine\faultyShutdown` flag set, which is what triggers that dialog.) Anything still running after 10 seconds is ended. Then the engine is started again with the same arguments; the Wallpaper Engine window isn't reopened.

A playlist set to Random in Wallpaper Engine ignores its list order; the list marks those, and the window says so when one is checked.

## How it works

Playlists are stored in Wallpaper Engine's `config.json` (in its install folder, e.g. `steamapps\common\wallpaper_engine`) under `<steam user>.general.playlists`. The same playlist is also copied into each monitor's current selection.

The tool finds the file through the running Wallpaper Engine or your Steam libraries, then rewrites only the text of the playlist's `items` entries, in place. The rest of the file stays byte-for-byte identical. Copies of the playlist that hold the same wallpapers are reordered too. A copy of `config.json` is saved to `backups\` before every change (last 5 kept).

## Install

Needs Windows 10/11; no SDK. The UI code is the [FluentUI](https://github.com/RVillani/FluentUI) submodule, so clone with it:

```
git clone --recurse-submodules https://github.com/RVillani/WallpaperPlaylistShuffler.git
```

(in an existing clone: `git submodule update --init`). Then run `Install.cmd`. It compiles the exe with the C# compiler that ships with Windows and adds a Start menu shortcut; `Uninstall.cmd` removes the shortcut.

## Testing

Build with `/target:exe` and run `--selftest <copy of config.json>`. For every playlist it checks that a shuffle only reorders wallpapers (same file length, same data otherwise) and that undo restores the order. `--config <file>` points the window at a copy and leaves Wallpaper Engine's processes alone.

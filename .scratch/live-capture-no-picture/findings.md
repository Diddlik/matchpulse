# Live capture: no picture while bf6.exe is in front

Status: needs-info

## What happened (2026-11-30)

- The match ended at 22:30:38 (`match_ended`, defeat, 27 kills). Up to then, capture worked the whole evening.
- From 22:35:57, MatchPulse 0.8.8 reported "No picture from monitor 131073 while bf6.exe is in front". It kept doing so (22:37:03, 22:37:15, ...).
- Composition Nudge, window redraw and capture restart did not bring the picture back.

## What the diagnosis logged

```
93 new image(s), 0 pointer-only, 0 all black, 93 unchanged, 0 check(s) with nothing,
capture 2560x1440 B8G8R8A8_UNorm, rotation Identity, desktop image in system memory False;
bf6 window 5120,731 2560x1440, style 94000000; in front bf6 "Battlefield™ 6"
```

- Monitors: `DISPLAY2` 0,0 5120x2160 (primary), `DISPLAY1` 5120,731 2560x1440.
- The bf6 window covers DISPLAY1 exactly. Its style is `WS_POPUP | WS_VISIBLE | WS_CLIPSIBLINGS`, so it is a borderless window. It is not minimized, and it is the foreground window.
- Desktop Duplication delivers new frames all the time, but they never change.
- The saved screens (`%APPDATA%\MatchPulse\nopicture\2026-11-30_22-35-57.jpg` and later) show only the wallpaper and the taskbar on DISPLAY1. The game is not in the picture at all.

## Window capture test (Windows.Graphics.Capture)

The idea was to capture the bf6 window directly, in case the game bypasses the composed desktop (independent flip). A test build captured the bf6 window with Windows.Graphics.Capture for 15 s at 22:5x:

```
Windows delivers no picture | 0 new image(s), 0 pointer-only, 0 all black, 0 unchanged, 94 check(s) with nothing, window capture 2560x1440
```

- Not one frame arrived, not even the first frame. Windows.Graphics.Capture always sends a first frame when the window has content.
- The same code captured the Discord window at once (full 2560x1440 image). So the window capture works, but the bf6 window has no image for Windows to give.

## Conclusion

Windows itself has no picture of the game window: the desktop composer shows the wallpaper behind it, and window capture gets nothing. This is how exclusive fullscreen behaves (the game owns the display and DWM does not compose it). A game window that has stopped rendering would show the same result. No screen capture API can fix either case; only a game hook could, and MatchPulse does not touch the game process (ADR 0001).

The game settings say borderless: `PROFSAVEbf6mp_profile` has `GstRender.FullscreenMode 2` (file written 22:49:55). Windows game settings do not force fullscreen: `GameDVR_FSEBehaviorMode 0`, no AppCompat layer for bf6.

## Open questions

- Was the game picture visible on DISPLAY1 between 22:35 and 22:55, and did the game react (menus, match)?
- Did anything happen at about 22:35: alt-tab, a display or settings change, an overlay (Steam, Discord, NVIDIA)?
- Does the picture come back after switching the game display mode once (borderless → fullscreen → borderless) or after a restart of bf6.exe?

## Code state

The window capture fallback (`LiveFrameSource.WindowCapture`, switched in `GameWatcher` at each missing picture) is built and works for normal windows, but it did not help here. It is not committed.

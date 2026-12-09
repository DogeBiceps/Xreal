# Footage manifest

## footage/vo.wav — narration (source of truth for timing)
- 70.784 s · WAV · English · transcribed with parakeet-tdt-0.6b-v3 (`footage/transcript.json`, 185 words)
- Speech 1.84 s → 70.25 s. Sets the video length: **70.784 s**.

## footage/2.mp4 — worn test session (source, one long take)
- 40.16 s · stored 1920x1080 with rotation −90 → plays **portrait 1080x1920** · 60 fps · has an AAC track (muted in the edit)
- Contact sheets: `thumbs/2.jpg` (12 frames @ 3.35 s) and `thumbs/2-17to40.jpg` (1 s interval, 17–40 s)

| # | In – Out | Shows | Use |
|---|---|---|---|
| 1 | 00:00 – 00:16 | seated person gestures at the table; second person handles the robot | rejected — robot handled by hand, glasses barely visible |
| 2 | 00:19.0 – 00:21.7 | person wearing the glasses, open palm raised | Section 3, 50.1 s (spoken-confirmation beat) |
| 3 | 00:22.0 – 00:28.0 | camera pans to the robot walking on the floor, then back to the seated wearer | Section 3, 58.4 s ("sees what Heracles sees… without walking over") |
| 4 | 00:27.0 – 00:40.0 | wearer seated, hand on the glasses, steady shot | Section 3, 52.8 s (HUD walkthrough) |

Dead stretches: none long; 00:17–00:18 is a close hand without glasses.
Problems: portrait clip in a landscape canvas → placed in a portrait panel beside the HUD (contain, no stretch). No private data on screen beyond the participants' faces (the user supplied the clip for this purpose).

## Stills / exports
- `footage/HudGlassesView.png` — 1280x720 raster, the HUD as seen through the glasses (battery 72 %, Connected, Standing; speaker/mic/hand/camera icons; camera-feed panel placeholder). Hero of Section 3, shown whole with `contain`.
- `footage/title-card-html/Titel.dc.html` — Figma export, 1920x1080 frame. Reference: `footage/title-card.png`. Placed as real HTML, own copy untouched.
- `footage/diagram-html/Main.dc.html` — Figma export, 1920x1080 frame, 3 raster assets (343x466, 406x510, 681x709). Reference: `footage/diagram.png`. Placed as real HTML at 1:1 (frame = canvas, no crop), revealed part by part.
- Both exports load Space Grotesk 500/700 + Inter 400/500 from Google Fonts at runtime → replaced with local `@font-face` files in `composition/assets/fonts/`.

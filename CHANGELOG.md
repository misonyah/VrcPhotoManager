# Changelog

## Unreleased

### Google Photos

- New "Google Photos…" window: pick photos on Google's own page and the app copies them to this PC, upright, with their date and
  without their location. They start in no gallery. It needs your own free Google app; the window explains the steps.

### Several galleries

- New "Galleries…" window: up to 8 sets of photos in one world, each with a name and a place in the list. You choose which
  one new instances start with. A new gallery is private until you tick Public. The instance master switches between them inside the world.
- Right-click photos > Galleries puts them in one or more, before or after uploading. The status filter can show one gallery.
- A gallery world that is already set up needs "Make room for more galleries…" once, and one more world upload. The photos
  that are online stay where they are.
- An update no longer rewrites lists that didn't change.
- Claude can list and change the galleries and put photos in them, and can find and select photos by file name.

### Fixed

- Photos without a VRChat file name, like a camera photo, were dated 1 January 1970. They now have the date of the file.
- After an upload, such a photo was marked as uploaded but its address on VRCDN was never found, so it stayed out of the gallery.

## 1.2.0

### New photos & QR codes

- New photos in your library folders are added without a scan, also those taken while the app was
  closed. A folder that was never scanned still waits for its first Scan Libraries.
- New "QR Codes…" window: the codes found in your photos, with their links. New photos are checked
  by themselves, older ones with a button.

### Selection & filters

- New "Selected only" filter. A photo you deselect while it's on stays visible, dimmed, until the
  next filter change.
- A filter change that would hide (and so deselect) selected photos now asks first; Cancel puts the
  previous filter back. Turning off a library in Settings asks too, and no longer leaves that
  library's selected photos selected but hidden.
- The face-match confidence sliders apply when released, not on every step of a drag.
- The Faces filter gains 2+ to 5+.

### Claude / MCP

- New `--mcp` mode: an MCP server that lets Claude search, select, filter and upload photos in the
  running app. See "Use it from Claude (MCP)" in the README.
- Claude can see why a photo is blocked, set ratings and mark photos "Never share", each after a
  preview. It can't unblock a photo.
- Settings > General > Advanced > "Let Claude connect to this app directly" (off by default): all
  Claude sessions share the open app over a local, key-protected connection instead of each
  starting an `--mcp` process.

### Gallery world

- New "Publish" panel: choose photos, upload, update the gallery, with the next step always spelled out and a switch that updates
  the gallery by itself after uploads and removals.
- New gallery for a VRChat world whose rooms, photos and signs all come from what the app publishes, so new photos need no
  world upload. Photos can be removed, approved or rejected inside VRChat.
- The photo grid marks what the gallery shows; the cloud badge says why a photo on VRCDN isn't in it. New status filters "In the
  gallery" and "On VRCDN, not in the gallery".
- New right-click "Take out of the gallery", on one photo or the whole selection.
- New "Clean up gallery…": suggests repeats, QR codes, prints, avatar errors and very dark or blurry photos to take out.
- New "Room videos": sharp photos as one short video per room, uploaded to your own Cloudflare R2 bucket. The R2 key is saved
  encrypted, and "Test connection" checks the setup. Needs ffmpeg.
- New "Photographers" window: how many photos each photographer has in the library, on VRCDN and in the gallery world.
- New "Edit Info…" on photos (one or the whole selection): correct the photographer, world and date the
  gallery shows, or add a caption. Photographer names and captions go online only when switched on in Settings.
- "Save people file…" in Settings > General > Advanced writes `gallery_people.json`: who is tagged in which photo, names only as
  salted hashes, so your own world build can highlight a visitor's photos. A private file: don't share or publish it.

### General

- Suggest a rescan in a dismissible bar above the photo grid when the last library scan is a week
  or more old (or there has never been one) and new photos can't be noticed by themselves.
- New "Delete..." on photos (one or the whole selection): moves the files to the Recycle Bin after asking. Photos still on
  VRCDN are kept. It also removes entries whose file is already gone.
- Side panel: every button has an icon, and short ones sit two in a row.
- Shorter right-click menu: rating and sharing are together, and "Copy VRCDN URL" shows only on uploaded photos.
- Read the photographer and world VRChat itself writes into a screenshot when VRCX's note is missing, and find
  VRCX's note again in photos edited with Lightroom. The next Scan Library rechecks photos without a photographer once.
- Block photos that shouldn't be shared (questionable, explicit, unrated or marked "Never share")
  from uploads, the gallery and the VRCDN index, with a per-photo "OK to share" override.
- New "Review Ratings": decide photo by photo what may be shared, most doubtful first.
- Avatar names for tagged friends, taken from VRCX's avatar history, on the badge and in the Avatar
  filter. No name is shown when VRCX may have missed a change.
- New "Best Photos": groups near-identical shots into moments, picks the best one (smiles, eyes, faces
  in frame, sharpness), asks about close calls, and lists what to upload next and which photos on
  VRCDN are repeats. It learns from your choices once that demonstrably works better.
- Fix automatic VRCDN re-login, which stopped at VRCDN's sign-in page. It now also runs at startup,
  and the saved login is shared between versions instead of kept beside each exe.

## 1.1.0

### Face detection & matching

- Replace the bundled LBP cascade face detector with a YOLOv8 model (deepghs/anime_face_detection)
  - a real, measured recall win, especially on close-up multi-person photos.
- Switch face matching from a general-purpose CLIP model to CCIP (contrastively trained to tell
  anime characters apart), with nearest-neighbor scoring for well-populated people and an averaged
  centroid fallback for small/noisy reference sets.
- Add per-photo elimination to Suggest Faces (a person already confirmed or claimed elsewhere in
  the same photo is excluded as a candidate for its other faces) and fix a stale-suggestion bug it
  exposed.
- Fix face-tag identity merging around VRCX's empty-string "unresolved player" sentinel, which had
  been silently merging unrelated unresolved people.

### Tag Faces

- The person picker now shows a friend/self indicator glyph, and ranks "in this instance"
  candidates by live match score against the face being tagged.
- Split the old combined "All tagged" button into independent "Confirm N faces" (accepts pending
  suggestions) and "Remove N untagged faces" (clears bad detections) actions.
- Add sort-by-suggestion-confidence and sort-by-tagging-value options to the main grid.

### Metadata & gamelog

- Add a "Traveled together" section to Photo Metadata: friends whose departure from your previous
  instance and arrival into this one both fall within a configurable window of your own
  transition - a portal/invite-hop detector, in other words.

### General

- Persist the main window's filters and sort order across restarts, the same way window size
  already was.
- Split the Settings window into tabs (Models / Upload & Sharing / General) now that it had grown
  past a single comfortable column.
- Add a Gist-published photo index, VRCDN quota display, and rework crop/upload tracking.
- Add CODE_SIGNING.md and PRIVACY.md ahead of a SignPath Foundation application.

## 1.0.1

- Add an installer and automatic background updates via [Velopack](https://velopack.io) -
  releases now publish to GitHub Releases via CI on a version tag push. See the README's
  Installing/Releasing sections.

## 1.0.0

First versioned release.

### Highlights

- Thumbnail grid with filtering (rating, upload status, face count, world occupancy, face-match
  confidence, avatar type, player, upload crop) and sorting, adjustable thumbnail size, and a
  hover preview pop-up.
- VRCDN session login via embedded WebView2, with automatic background re-login when the session
  expires (reusing the persisted Patreon session) and a red Login-button highlight plus a
  10-minute keep-alive ping when it can't recover on its own.
- Upload / Sync Metadata / Remove from VRCDN, with robust filename matching against VRCDN's
  server-side filename reformatting.
- Per-photo upload cropping: hover a photo and press `[` / `]` to cycle it through crop-ratio
  presets, and arrow keys to nudge the crop's position within the photo - both remembered until
  the photo is actually uploaded. A live crop-line preview shows exactly what will be cut (or, for
  an already-uploaded photo, what was actually cut). See the README's Keyboard Shortcuts section.
- Local, on-device ML: WD14 nudity/content classifier, an avatar-base classifier trained on
  Booth.pm listings, anime-style face detection, and CLIP-based face-match suggestions.
- Face tagging with alias tracking, duplicate-person merge prompts, and gamelog cross-referencing
  for photos with no VRCX player data.
- VRCX metadata capture (author/world/players) embedded in each photo's PNG at capture time.
- Crop Print Borders for VRChat's in-game Print format.
- Session-state persistence (window size/position, thumbnail size, scroll position) and a
  single-instance guard to prevent concurrent SQLite writers.

# Privacy Policy

VRC Photo Manager does not collect analytics or telemetry, and does not transfer any
information to networked systems except as described below.

## Automatic (no explicit per-use request)

- **Update check**: on startup, the app asks GitHub's public Releases API whether a newer
  version exists, and downloads it in the background if so (applied on your next restart - see
  [CHANGELOG.md](CHANGELOG.md) and [CODE_SIGNING.md](CODE_SIGNING.md)). No information about you
  or your files is sent - only a standard HTTP request for the latest release metadata.
- **VRCDN session** (only after you logged in): on startup and every few minutes, the app asks VRCDN whether your login still
  works, and renews an expired one through your saved Patreon login.
- **Gallery world** (only when "Update the gallery by itself" is on): after an upload or a removal, the app does what "Update
  gallery" does, see below.

## User-initiated (only when you take the corresponding action)

- **VRCDN login/upload/sync/remove**: logging in, uploading photos, syncing metadata, or
  removing photos from VRCDN sends your session cookie and (for uploads) the photo itself to
  [VRCDN](https://vrcdn.live)'s servers. See VRCDN's own privacy policy for how they handle it.
- **Gallery world**: "Update gallery" puts small versions of the photos and the lists of rooms on secret GitHub gists on your account. With
  "Show photographer names and captions" on, the lists also hold the display name of who took each photo by someone else, and your
  captions. Anyone who has the address of a list can read it.
- **Room videos** (off by default): updating the gallery uploads your photos as videos to the Cloudflare R2 bucket you set up, with the
  key you entered. Anyone who has a video's address can open it.
- **VRCDN photo index**: "Update VRCDN Index" puts a list with the addresses and sizes of your uploaded photos on a secret GitHub gist.
- **Discord libraries** (only when you add one): Scan Libraries reads the channels you chose through Discord's API, with the bot
  token you entered, and downloads their photos. Nothing is posted there.
- **Links in QR codes**: a link opens in your browser only when you click "Open link".
- **Local model downloads**: clicking Download in Settings fetches model files from
  [Hugging Face](https://huggingface.co) (misonyah/vrc-avatar-classifier, SmilingWolf/wd-vit-tagger-v3,
  deepghs/ccip_onnx, deepghs/anime_face_detection, deepghs/anime_person_detection).

## Local-only (never leaves your machine)

- Your photo library, VRCX's own local database (read-only), face-tagging/classification
  results, ratings, and app settings are stored entirely in a local SQLite database under
  `%LOCALAPPDATA%\VrcdnManager\` (the pre-rename folder name, kept stable so existing installs
  keep their data). Nothing here is transmitted anywhere.
- All ML classification (nudity/content rating, avatar-base detection, face detection,
  face-match suggestions) runs on-device via ONNX Runtime, and so does reading QR codes - no photo or classification result is
  sent anywhere for this.
- **`gallery_people.json`** (only when you click "Save people file…" in Settings > General > Advanced), for your own world build. It lists who is tagged in which
  photo, with display names as salted hashes, and it contains the salt. The app never uploads it;
  don't share or publish it.

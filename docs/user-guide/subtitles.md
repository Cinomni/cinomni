# Subtitles

## Where subtitles come from

A video can have subtitles from three places:

- **Inside the file.** Many releases carry subtitle tracks. Cinomni lists them in the player as they
  are.
- **Beside the file.** A text subtitle (`.srt`, `.ass`, `.ssa`, `.vtt`) you keep next to a video, named
  after it with the language, such as `Film (2020).en.srt`, counts as the subtitle for that language: it
  plays, no other is searched for, and Cinomni never changes or replaces it. A *wanted language* is
  looked for there when the video is imported and again before each search. If you add the file later, or
  correct one Cinomni downloaded or synchronized, your file stays as you left it.
- **Downloaded by Cinomni.** After a file is imported, Cinomni searches the subtitle providers for
  every *wanted language* the file does not already carry as a text track and that is not beside it, and
  saves the best match next to the video. It never overwrites a file that is already there: a download
  whose name is taken is dropped, and the search keeps the reason. A language the file carries only as
  pictures (PGS, VobSub) is still searched, because a text subtitle plays without a conversion. If
  nothing is found yet, it searches again later on its own.

The providers are **OpenSubtitles** and **SubDL**; each works once the administrator has configured
its API key. Without either, downloaded subtitles are simply not available and everything else works.

A title's page shows, for each file, the subtitle searches Cinomni made and their outcome.

## Choosing subtitles in the player

Open **Settings → Subtitles** in the player, or press **C** to turn them on and off. The text size can
be changed in the same menu.

There are two kinds of subtitle track:

| Kind | Examples | What happens |
|---|---|---|
| **Text** | SRT, ASS, WebVTT | Shown by the player over the video. Never causes a conversion. |
| **Picture** | PGS (Blu-ray), VobSub (DVD) | Browsers cannot draw them, so the server burns them into the video. This forces a **transcode**, which costs server resources and counts against the conversion limit. |

When both exist, prefer a text track.

A picture subtitle is drawn from the moment the new stream begins, so a line that is already being spoken when
you turn it on, or when you go back to before the part being played, can be missing. The next line is there.

## For administrators

Under **Console → Settings → Subtitles**:

| Setting | Meaning |
|---|---|
| Wanted languages | Two-letter codes in search order, for example `en, es`. Empty fetches none. A change also applies to titles already in the library. |
| Hearing-impaired only | On: only a subtitle with sound descriptions counts for a language. Off: such a subtitle does not count. |
| Forced only | On: only a forced subtitle (just the foreign-language lines) counts. Off: a forced one does not. |

The OpenSubtitles key is `OPENSUBTITLES_API_KEY` in `.env`. The SubDL key is the
`Subtitles__Subdl__ApiKey` setting in the `cinomni` service's environment. Whether picture subtitles
may be burned in is **Burn in picture subtitles** under **Console → Settings → Playback**.

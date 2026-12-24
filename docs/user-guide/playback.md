# Watching

Press **Play** on a movie or an episode. The video plays in the browser, full width, with Cinomni's
own controls.

## Picking up where you left off

Your position is saved as you watch, per account, and **Home → Continue watching** takes you back to
it. A title you left part way through offers **Resume**; one you finished offers **Play again** and
starts from the beginning. Watching a finished title again and leaving it in the middle makes it
resumable again: Cinomni keeps that you finished it before, and the number of times, either way.

How often the position is saved: **every 10 seconds while the video plays**, and at once when you pause,
seek, reach the end, switch tabs or close the page. If a browser is killed without a word, you lose at
most those 10 seconds. If you watch the same title on two devices, the one you started last is the one
that counts for a couple of minutes after it last reported, so a slow report from the first device does
not undo it.

Continue watching shows the episode (S02E03) and, for a series whose last episode you finished, the
next one. The server picks it: the episode you were part way through; otherwise the first one after the
last one you watched that has a file and that you have not finished. Episodes covered by the same file
are offered once, and specials follow specials.

**Mark as watched** and **Mark as unwatched** are on a film, an episode and a season. Saying it twice
changes nothing. If you mark a title that is open in another tab, whichever happens last wins: that tab's
next report is the later word.

The audio and subtitle choices you make are remembered for the title, and for the series by
language, so the next episode starts with the same language even when its file lists its tracks in
another order. Turning subtitles off is remembered too. Your defaults (audio language, whether
subtitles are off, forced only or always, and in what language) and **Autoplay next episode** are in
**Your account → Playback**; they apply when nothing more specific was chosen. Quality is remembered
per device.

**Watch history** lists what you have watched, newest first; removing an entry also forgets its
position and that you watched it.

## The controls

Move the mouse or tap the video to bring the controls back. **Settings** (the gear) opens:

| Setting | Choices |
|---|---|
| **Audio** | Every audio track in the file, by language and format. |
| **Subtitles** | Off, the subtitles inside the file, and the subtitles Cinomni downloaded; plus the text size. |
| **Quality** | The original, or a lower quality for a slow connection (which converts the video). |
| **Speed** | Slower or faster playback. |

Picture-in-picture and full screen are next to the gear. A film whose file carries black bars inside
its picture stays cropped in full screen. On an iPhone, full screen for such a film fills the whole
window rather than Safari's own full screen. In picture-in-picture it stays cropped in Chrome and Edge;
in Safari and Firefox the bars show again, unless the server is converting the video, which crops them
out of the stream itself.

## Keyboard shortcuts

| Key | Action |
|---|---|
| **Space** or **K** | Play / pause |
| **←** / **J** | Back 10 seconds |
| **→** / **L** | Forward 10 seconds |
| **↑** / **↓** | Volume up / down |
| **M** | Mute |
| **C** | Subtitles on / off |
| **F** | Full screen |
| **Esc** | Close the settings |

## Direct Play, Remux and Transcode

Before a video starts, Cinomni compares the file with what your browser says it can play, and picks
one of three ways to deliver it. The badge at the top of the player names the method; select it to
see **why**.

| Method | What happens | Cost to the server |
|---|---|---|
| **DirectPlay** | The file is sent as it is. | Almost nothing. |
| **Remux** | The video and audio are kept as they are but repackaged into a format the browser accepts. | Low. |
| **Transcode** | The video (and possibly the audio) is converted on the fly. | High: CPU or GPU for as long as you watch. |

Common reasons for a transcode: a video codec your browser does not play (HEVC in some browsers, for
example), a picture subtitle you turned on, a quality lower than the original, or a limit the
administrator set on resolution or bitrate.

To avoid one: choose the original quality, prefer text subtitles, or use a browser that plays the
codec (the *why* panel names it).

## When playback will not start

- **"The server is converting as many streams as it can right now"** or **"You already have as many
  streams being converted as your account allows"**: the server limits how many videos it converts at
  once, in total and per account. Direct Play is never limited. Stop another stream, or try again
  later.
- **"This title is not available right now"**: the file is not where the library says it is. The
  administrator sees what to check: that the library folder is mounted and the file is still there.
- **Buffering on a 4K or HDR film**: the server may not convert it fast enough. Ask your
  administrator; see [Transcoding and hardware](../administration/transcoding.md).
- **Colours look washed out**: an HDR film is being converted without tone mapping. Ask your
  administrator.

A stream that nobody watches for a few minutes (a closed tab, for instance) is stopped by the server.
Pressing play again starts a new one from where you were.

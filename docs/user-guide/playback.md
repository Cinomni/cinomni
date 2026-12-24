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

**Start from the beginning** sits next to **Resume** on a film's and a series' page, in an episode's
menu and in the menu of a Continue watching tile. A film you finished shows a **Watched** tick on its
poster in the library and says **Play again**, never Resume.

**Mark as watched** and **Mark as unwatched** are in the menu (⋯) of a film, of every episode and of a
season, for every account, not only administrators. Saying it twice
changes nothing. If you mark a title that is open in another tab, whichever happens last wins: that tab's
next report is the later word.

The audio and subtitle choices you make are remembered for the title, and for the series by
language, so the next episode starts with the same language even when its file lists its tracks in
another order. Turning subtitles off is remembered too. Your defaults (audio language, whether
subtitles are off, forced only or always, and in what language) and **Play the next episode automatically** are in
**Your account → Playback**; they apply when nothing more specific was chosen. Quality is remembered
per device.

**Watch history** lists what you have watched, newest first; removing an entry also forgets its
position and that you watched it.

### Jumping around

Jump to any point with the timeline or the arrow keys. In a file played as it is, or in the part of a stream
the server has already prepared, the picture moves again within half a second. Further on, or behind the point
where the stream began, the server starts the stream again from the place you asked for: a few seconds, longer
on a busy server.

A broadcast recording (`.ts`, `.m2ts`, `.mpg`, `.vob`) has no index of the points where its picture can begin,
so the server looks for the nearest one before it starts, and the picture and the sound begin together at the
place you asked for. In a recording with its picture damaged, or with more than 40 seconds between those
points, a jump can still show a still picture until the next one arrives; it moves by itself.

## When an episode ends

The final position is saved, then a card shows what comes next: **Up next · S01E03 · title**, with a ten
second countdown, **Play now** and **Cancel** (or **Esc**). When the countdown ends the next episode
starts by itself. After **Cancel** nothing starts on its own for that episode; **Play next episode**
still starts it, once. If the episode was the last one, or the title is a film, the card says you are done
and offers **Play again** and the way back to the title. The countdown can be switched off for good in
**Your account → Playback → Play the next episode automatically**; the card then waits for you.

In a series the controls also have **Previous episode** and **Next episode** buttons (**P** and **N**),
and in the last minute and a half of an episode a **Next episode** button appears over the picture. Cinomni
does not detect credits: that button is shown by time alone.

## If the connection drops

A short network cut, a server that restarts, or a stream the server closed does not end the film. The
player says **Reconnecting…**, waits a moment (1, 2, 4, 8, 15 and 30 seconds between tries, a little
randomised so many tabs do not call at once) and opens the stream again at the same place with the same
audio and subtitles. The moment the network is back it tries at once. After six tries it stops and shows
**Playback stopped** with **Retry**; a stream that comes back and is lost again within a minute counts as
another try. If your session has ended, you are taken to sign in and come back to the same title.

When the server ended a conversion because it could not keep up or ran out of memory, nothing is tried again by
itself: **Playback stopped** says why, and what an administrator can change.

If you had paused the film, nothing is opened again until you press play: it then carries on where you were. A
computer that wakes up, or a tab the browser had put to sleep, after longer than the server keeps a stream
(below) does the same: a film that was playing reconnects, and a paused one waits for you.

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
| **N** / **P** | Next / previous episode (series) |
| **Esc** | Close the settings or the *Why* panel, or cancel the countdown to the next episode; focus goes back to the button that opened it |

## Direct Play, Remux and Transcode

Before a video starts, Cinomni compares the file with what your browser says it can play, and picks
one of three ways to deliver it. The badge at the top of the player names the method; select it to
see **why**.

| Method | What happens | Cost to the server |
|---|---|---|
| **DirectPlay** | The file is sent as it is. | Almost nothing. |
| **Remux** | The picture is kept as it is and repackaged into a format the browser accepts. The sound is too, or is converted to AAC when your browser cannot play it (Dolby, DTS, FLAC and others). | Low. |
| **Transcode** | The video (and possibly the audio) is converted on the fly. | High: CPU or GPU for as long as you watch. |

Common reasons for a transcode: a video codec your browser does not play (HEVC in some browsers, for
example), a picture subtitle you turned on, a quality lower than the original, or a limit the
administrator set on resolution or bitrate.

To avoid one: choose the original quality, prefer text subtitles, or use a browser that plays the
codec (the *why* panel names it).

## When playback will not start

- **"The server is converting as many streams as it can right now"** or **"You already have as many
  streams being converted as your account allows"**: the server limits how many videos it converts at
  once, in total and per account. Direct Play is never limited. Under the message are **your own** streams that
  take up a place, with the title, whether each is paused and how long nothing has been heard from it. **End and
  play here** ends that one and starts this film. If none of them is yours, it says so and nothing about whose
  they are; try again when somebody has stopped watching.
- **"You ended this stream"**: you ended it from another device or tab, and this one did not take the place
  back by itself. **Retry** plays here again, from where you were.
- **"This title is not available right now"**: the file is not where the library says it is. The
  administrator sees what to check: that the library folder is mounted and the file is still there.
- **"Playing at 1080p: this 2160p video is converted…"**: a line under the title says the server converts
  on its processor and holds the picture to its limit; dismiss it with the **×**. An administrator is told
  where to raise the limit (**Console → Settings**, *Software encoder maximum resolution*) and that
  hardware encoding avoids it.
- **Buffering on a 4K or HDR film**: the server may not convert it fast enough. Ask your
  administrator; see [Transcoding and hardware](../administration/transcoding.md).
- **Colours look washed out**: an HDR film is being converted without tone mapping. Ask your
  administrator.

Closing the tab or leaving the player ends its stream at once. A player that disappears without a word (the
browser crashed, the device was switched off, the network went away) cannot say so, and the server notices by
its silence:

- One that was on the screen gives up its place **after one minute** if somebody is waiting for it, you
  included, and after two to two and a half minutes in any case.
- One in a background tab or on a locked phone keeps its place for **five minutes**, because browsers slow
  such pages down, or put them to sleep, while you may still come back to them. A film paused in a background
  tab that is still awake keeps its place for as long as you leave it there, up to six hours.

Your position is kept either way, and pressing play starts a new stream from where you were.

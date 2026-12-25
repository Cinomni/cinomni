# Your account

**Your account** (in the side bar) shows who you are signed in as, your role, and what you are allowed
to watch and request.

## Two-factor sign-in

Administrators' reset buttons call it "two-step sign-in"; it is the same thing.

Two-factor sign-in asks for a six-digit code from an authenticator app (any app that supports
time-based codes) after your password. It is optional and per account. Turn it on if your Cinomni is
reachable from the internet, and always for an administrator.

To turn it on:

Needs `CINOMNI_SECRET_KEY` to be set on the server. If the page says the server has no master key, ask
whoever runs it.

1. **Your account → Two-factor authentication**, then confirm your password.
2. Scan the code with your authenticator app, or type the **setup key** into it.
3. Enter the **code from your app** to confirm.
4. Cinomni shows **ten recovery codes**, once. Save them somewhere safe, away from your phone, and
   confirm that you have.

From then on, sign-in asks for the authentication code after the password.

### Recovery codes

If you lose your phone, sign in with a recovery code instead of the authentication code. Each code
works once. When you are back in, turn two-factor off and on again to get a new authenticator and a
new set of codes.

If the only administrator loses both the authenticator and every recovery code, the way back needs shell
access to the server; see
[DEPLOYMENT.md, "If you are locked out of an account"](../../DEPLOYMENT.md#if-you-are-locked-out-of-an-account).

### Turning it off

**Two-factor authentication → Turn off** asks for your password and a current code. Afterwards the
password alone signs the account in, and every other session of the account is signed out.

## Playback

**Your account → Playback** sets how you like to watch, on every device: the **audio language**, whether
**subtitles** are off, only for dialogue in another language, or always (and in which language), and
whether the **next episode plays automatically**. They apply to a title you have not picked a track for.
A track you pick in the player is remembered for that series and wins over them. Until you press **Save**,
each file plays with its own defaults. The quality you pick in the player is remembered only on that
device, per account.

## Watch history

**Watch history** (in the side bar, and under **Your account**) lists what you have watched, newest first,
with the episode named, how far you got and how many times you finished it. **Play** opens it; the bin
removes the entry after you confirm, which also forgets where you stopped and that you watched it. Nobody
else's history is touched.

## Passwords

Your first password is set by whoever created your account. Change it under **Your account →
Password**: it asks for the current one, so a session left open is not enough to take the account over.
Every other session of the account is signed out; this one stays.

## Signing out

**Sign out** at the bottom of the side bar ends the session on this browser.

## Your sessions

**Your account → Where you are signed in** lists where you are signed in, as a browser and system name (for example
"Firefox on Linux"), when it was started and when it was last active, with this one marked. You can
sign one out, or **sign out all others**. No address is stored.

If an administrator reset your password or two-factor sign-in, every device is signed out. When you
sign in again (with the temporary password they gave you, or your old one after a two-factor reset) Cinomni
says what they did and asks you to **choose a new password** before showing anything else. After that,
two-factor sign-in can be set up again from **Your account**.

## Sharing a browser

Signing out leaves nothing of you on the screen, and the next person starts from the front page: what
you were looking at, your requests and your notifications are not kept for them. Your quality choice in
the player is remembered per account, so each person keeps their own.

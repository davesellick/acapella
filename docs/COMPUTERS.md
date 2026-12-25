# Dave's computers

Every computer runs its own copy of Acapella, and since 02/10/2026 the Windows copies share
settings, dictionary, history and keys through sync. So a change made on one computer can
need something on the others: the same build (sync behaviour lives in each copy, and an older
build can undo a fix through what it pulls or pushes), a one-off repair to data a bug has
already damaged, or nothing at all. This file is where that gets remembered, because it lives
in the repo and reaches every computer with the code.

## The computers

| Computer | OS | App | Installed build | Updated |
|---|---|---|---|---|
| Sidgrove_9950x | Windows 11 | Windows app, signed in to sync | 7a090f5 | 25/12/2026 |
| Sidgrove_Razer | Windows 11 | Windows app, not signed in to sync (its previous build, 3e7d572, predated sync) | 822f093 | 25/10/2026 |
| Name not known yet: the other PC signed in to sync, seen pushing changes on 20/10/2026 | Windows | Windows app, signed in to sync | not known | not known |
| Mac | macOS 26 | Mac app, no sync yet | not known | not known |

Fill in a row the first time a computer is updated from this file; the name is what `hostname`
prints there.

## When Dave asks to update the app on a computer

**On Windows, `windows\update.ps1` does steps 1, 3 and 4 in one command**, and "git pull" from
Dave means this. Run `windows\update.ps1 -CheckOnly` first (about two seconds, changes
nothing): it fetches, lists the incoming commits and says whether a rebuild is needed, which
is only when something that goes into the app (`windows/src`, the build props or `shared/`) changed since the installed build. If it
is, ask Dave before the real run, because installing force-stops the app. Then run
`windows\update.ps1`, which fast-forwards to origin/main, publishes with the self-test,
installs, checks the version and updates this computer's row. Report what it printed rather
than repeating its steps by hand, then do steps 2, 5 and 6 below. It refuses a checkout with
uncommitted changes or commits of its own, so run it from a clean branch that main can
fast-forward.

1. **Find what it runs now.** On Windows the installed exe carries the commit it was built
   from, after the `+`:

   ```powershell
   (Get-Item "$env:LOCALAPPDATA\Programs\Acapella\Acapella.exe").VersionInfo.ProductVersion
   ```

   The Mac app does not stamp a commit yet, so go by the table.
2. **Do what is waiting for it.** Every entry below that names this computer gets done as
   part of the update, not after it.
3. **Install.** Windows: `windows\publish.ps1`, then `windows\install.ps1`, then read the
   version back as in step 1 and check it is the commit you meant. `install.ps1` only copies
   whatever is in that checkout's `windows\dist`, which git does not track, so on its own it
   could quietly put an old build back, as it did on Sidgrove_9950x on 27/11/2026. Since
   02/12/2026 it refuses a build older than the installed one unless given `-AllowOlder`; a
   refusal means run `publish.ps1` first, not add the switch. It also force-stops the app, so a dictation in progress
   is lost: ask Dave first. Mac: `make install`.
4. **Update its row** in the table.
5. **Then think about the others.** Run `git log <build>..HEAD` from the oldest build in the
   table and look for anything that touches sync, settings, keys or a file format. For each
   computer still on an older build, add an entry below saying what it needs and why, and tell
   Dave in the reply which other computers now need updating. An update is not finished while
   the other computers go unmentioned.
6. **Commit this file** with the update. The other computers only see it once it is pushed,
   so ask Dave about pushing.

When a change is made rather than installed, the same rule applies: if it will need anything
on another computer, add the entry in the same commit as the change.

## Waiting on other computers

Remove an entry once every computer it names has had it.

- **9ec772c, sync keeps settings changed on the PC doing the pulling.**
  Needed on: every Windows computer signed in to sync. Done on Sidgrove_9950x (04/11/2026);
  still needed on the other PC.
  Why: the fix lives in the copy doing the pulling. A computer on an older build still lets a
  first sync after signing in overwrite settings chosen on it (how cloud hearing went off on
  Sidgrove_9950x on 19/10/2026), and it still logs nothing when a pull changes a setting.
  After installing: check that "Also hear me in the cloud" is set as Dave wants it there, and
  note that computer's name in the table; its log names other computers in lines that start
  `sync: settings from`.
- **601bb47, a rarely said fix waits for a second edit when Jev thinks it a change of mind.**
  Needed on: every Windows computer. Done on Sidgrove_9950x (04/11/2026); still needed on the
  others. It sat on a local branch on Sidgrove_9950x from 23/10/2026 until it was merged on
  03/11/2026, so no build before then has it.
  Why: the learner lives in each copy, so a computer on an older build still learns a hardly
  ever said fix after one edit whatever Jev made of it (how `not importantly` became
  `importantly not` on 23/10/2026). Nothing to repair; a rule already learnt that way can be
  removed in the Dictionary tab.
- **Clean-up moves to `gemini-3.5-flash-lite` and cloud hearing to `scribe_v3_live` (19/11/2026).**
  Needed on: every Windows computer, before 01/12/2026. Done on Sidgrove_9950x (19/11/2026);
  still needed on the others.
  Why: from 01/12/2026 Google sends `gemini-2.5-flash` requests to `gemini-3.5-flash-lite`,
  and an older build still asks for 2.5 Flash with a zero thinking budget, which 3.5
  Flash-Lite refused on 10/10/2026. If the rerouting does not allow for that, clean-up fails
  on every dictation and the words are typed as heard. Until a computer has the build, typing
  `gemini-3.5-flash-lite` into Settings, Clean-up, Model does the same job; on a computer
  signed in to sync that setting reaches the others. The Scribe change is not urgent: v2
  still works.
  After installing: dictate once and check the log says `clean-up: Whole by
  gemini-3.5-flash-lite` and `cloud transcription by scribe_v3_live`. If Scribe v3 hears Dave
  worse, put `scribe_v2_realtime` in `CloudTranscriptionModel` in `settings.json`.
- **Claude does the clean-up when Gemini gives no answer (14/12/2026).**
  Needed on: every Windows computer. Done on Sidgrove_9950x (14/12/2026); still needed on the
  others.
  Why: Google's monthly spend cap refused 31 of 182 clean-ups on Sidgrove_9950x on 14/12/2026
  and each was typed as spoken. Every computer signed in to sync uses the same Google project,
  so all of them are refused. The computer needs an Anthropic key: one signed in to sync gets
  it from Sidgrove Intelligence, Sidgrove_Razer is not signed in and needs one typed into
  Settings, Clean-up. Nothing to repair.
  After installing: a refusal shows in the log as `gave no answer (...), so claude-haiku-5-5
  did it`.
- **The app takes out any em or en dash the clean-up model writes (14/12/2026).**
  Needed on: every Windows computer. Done on Sidgrove_9950x (14/12/2026); still needed on the
  others.
  Why: the prompt forbids dashes and Gemini still writes one now and then, so the rule has to be
  in each copy of the app. Nothing to repair.
- **A dictation only loses its opening capital when it carries on a sentence the last
  dictation left open (15/12/2026).**
  Needed on: every Windows computer. Done on Sidgrove_9950x; still needed on the others.
  Why: the old rule trusted the text before the cursor, which in Claude, Chrome and Slack is
  often the page around an empty message box, and lower-cased 57 fresh starts in five days.
  Nothing to repair.
- **The clean-up decides where sentences end, instead of keeping the recogniser's full stops
  (16/12/2026).**
  Needed on: every Windows computer. Done on Sidgrove_9950x; still needed on the others.
  Why: the recogniser puts a full stop at each pause and the clean-up handed them straight
  back, so everything came out as short sentences. The fix is in each copy of the app; the
  rule about full stops in the synced custom instructions did not cure it on its own. Nothing
  to repair.
  Take bbed125 or later: 500ab05 on its own joins a broken-off start to its restart with a
  hyphen, which bbed125 stops.
- **Every dictionary word reaches the clean-up, and Scribe gets the 50 said most (22/12/2026).**
  Needed on: every Windows computer. Done on Sidgrove_9950x (22/12/2026); still needed on the
  others.
  Why: each copy sent only the first 40 words of the dictionary, in file order, to both. The
  synced dictionary has 83, so Acapella, Astra, Raz, PayCircle and everything learnt lately was
  missing from all of them. The Mac needs nothing: its list goes only to Apple's own speech
  engine, where the limit of 40 is deliberate. Nothing to repair.
- **A real word or name is no longer learnt as a swap (24/12/2026).**
  Needed on: every Windows computer. Done on Sidgrove_9950x (25/12/2026); still needed on the
  others.
  Why: the learner lives in each copy and the dictionary syncs, so one computer on an older
  build goes on turning a single fix into a swap that rewrites a real word on every one that
  syncs ("a bit more precise" came out with a name from the dictionary in it five times out of
  five). An older build also takes a suggestion marked as a word for a swap, so pressing Add
  there makes one. The same build moves Jev to 1.16.0, sends Scribe the whole dictionary rather than the 50
  words said most and pastes anything over six characters. The Mac needs nothing: it has no
  learner and uses neither Jev nor Scribe.
  To repair, once for all of them as the dictionary syncs: the swaps learnt before are still in
  it, because the new build does not take them out. Ask Dave whether any are left and remove
  them in the Dictionary tab. One learnt in the last 14 days is under "Learnt by itself", where
  Undo also stops it being learnt again; an older one is deleted from the list below that.
  After installing: a fix to a real word shows in the log as `dictionary: learnt the word ...,
  typed as ...`.

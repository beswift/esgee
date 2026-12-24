# 2026-12-22 — claude — zero-filled captures on HQ are blank clipboard restores

Agent: claude (side session of a fleet status check), machine alphalfa, branch
`claude/nervous-satoshi-f7dad1` off main @ 50cd8e9 (v0.3.8).

## Question
Some HQ captures are files of a plausible size with every byte zero. Lost on
disk, or blank before the save?

## Evidence (HQ, read-only over the peer API)
- Downloaded all 2,457 rows' files and hashed them: 2,456 match the index
  SHA-256, 1 is missing (id 1069, 2026-09-11, 404). **0 mismatches.** The hash
  is taken in memory before `File.WriteAllBytes`, so the zeros were there
  before the write. HQ's disk is not the cause.
- 16 files are all zero: 560, 624, 728, 730, 732, 900, 1023, 2284, 2287, 2307,
  2371, 2383, 2390, 2429, 2433, 2438 (2026-08-18 to 2026-12-17). No other file
  has even one zeroed 4 KB block, so there is no partial damage.
- All 16, and no other image, are stored as 0x0. Only `FromPngBytes` (the
  clipboard "PNG" format) can produce that; esgee's own captures carry the
  bitmap's size.
- All 16 are exactly as long as an earlier good capture, 14 of them the one
  immediately before. Among 2,414 good images only 10 lengths are shared by
  different pictures, so this is not chance. **No image was lost.**
- `/health`: 3 captures "via clipboard (unknown)" in 7 days = the 3 blank ones
  in that window (foreground ChatGPT 1, claude 2).
- 624 falls between good copies of the same picture (623, 625-634), the
  restore-echo runs from before the August known-hash guard.
- alphalfa: 52 of 56 ignored restores land within 2.5 s of a Wispr Flow paste
  (timing columns of its flow.sqlite only), against 0 of 286 captures.

## Cause
A clipboard save/restore re-published an image esgee had already saved, with a
buffer of the right size and no content. The known-hash guard compares SHA-256,
so a blank copy looked new.

Not proven: which program on HQ did it, and why it is sometimes blank. Wispr
Flow is the likely one. TeamViewer is also in use there. alphalfa and blackbook
have none. HQ's esgee.log around 2026-12-17 04:05:47, 09:06:13 and 10:21:36
would show what surrounded each one.

## What changed
- `Esgee.Core/Store/PngBytes.cs`: header check, no decode.
- `ClipboardWatcher`: known images are remembered with their length. Damaged
  PNG of a known length: WARN, dropped. Other damaged PNG: WARN, bitmap format,
  else nothing captured.
- `ShotStore.Add`: throws `InvalidDataException` on non-PNG bytes before
  writing anything.
- No verify-after-write: 2,456 of 2,456 files on HQ read back as written.

## Verified
- Both projects build with 0 warnings.
- v0.3.8 source and this branch ran side by side in a private window station
  (its own clipboard, so the user's esgee and archive never saw the test).
  Content was published with raw Win32 and no owner window, as on HQ:

  | Clipboard content | v0.3.8 | This branch |
  | --- | --- | --- |
  | New image | captured | captured |
  | Same image again | ignored | ignored |
  | Zeros, length of a known image | captured 0x0 | WARN, ignored |
  | Zeros, unknown length, good bitmap | captured 0x0 | WARN, captured from the bitmap |
  | Zeros, unknown length, no bitmap | captured 0x0 | WARN, nothing captured |
  | Zeros of a known length, first event after a restart | captured 0x0 | WARN, ignored |

- `ShotStore.Add` with zeroed, empty and garbage bytes: refused, no file, no
  row. A good PNG still saves.
- Three screen captures on the live desktop (3440x1440, scratch archive): valid
  PNGs, and the clipboard's PNG was byte-identical to each file.

## Left alone
- HQ's 16 blank rows and the missing file for 1069 (told not to touch HQ).
- `mac/`: blackbook had 0 blank files in 856.

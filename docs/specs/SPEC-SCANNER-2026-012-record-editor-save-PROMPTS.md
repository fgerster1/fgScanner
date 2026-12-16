# SPEC-SCANNER-2026-012 — Prompt pack

**Run order:** 1 → 2 → 3 → 4 → 5. Franz stops: Prompt 5 (try it yourself, then decide when it ships).

## Rules for every prompt

- Branch `record-editor-save`. Tests first: write the failing test, run it red, then build.
- `dotnet build -c Release` (warnings are errors), `dotnet test -c Release`, `dotnet format --verify-no-changes`.
- Never clear an `ObservableCollection` bound to a `SelectedItem` (CLAUDE.md).
- Never touch the export contract, `index.json`/`manifest.json` keys, or the live stations' data.
  The manual walk uses `--data-dir C:\FGScanner\station` (Jim's copy) only.
- "Already done" = the prompt's named tests exist and pass; skip to the checkpoint.

## Prompt 1: Prove the cause
Franz stop: none
- Write `RecordEditorSaveTests` (App.Tests) for AC-1/AC-2 and `GroupDetailPersistQueueTests` for AC-3, and run them red.
- Drive the real window by UI Automation on Jim's copy and record which of H1–H3 lose a value.
- Not in this prompt: any fix.
- **Checkpoint:** the new tests fail for the stated reason; the run log names the confirmed causes.

## Prompt 2: One save queue per group
Franz stop: none
- `PersistRowAsync` → an ordered queue (one writer at a time, newest snapshot per row wins); one re-export per drain; `PersistBatchFieldsAsync` drains the queue before its reload.
- **Checkpoint:** AC-3, AC-6 green; the full suite green.

## Prompt 3: Commit before every move, and the Save button
Franz stop: none
- Before the selection changes or the window closes, commit the focused box's binding (`UpdateSource()`, never by moving focus: R5).
- A Save button and Ctrl+S: commit, `await` drain, reload, reselect by id, then show "Saved HH:mm — n page(s)" / "Save failed: …".
- The same commit-before-move rule on the Groups grid.
- **Checkpoint:** AC-1, AC-2, AC-4, AC-5 green; the full suite green.

## Prompt 4: Code review
Franz stop: none
- `/code-review max` in a cold-reader subagent (brief it: do not switch branches). Fix spec-decided findings; anything else goes to `fg-fix-findings`.
- **Checkpoint:** findings resolved or written down; the suite green.

### Revision B fix prompts
Revision B (spec §05) was written 2026-11-14 from the Prompt 4 review. Everything in it is a bug against the approved spec, except B8, which Franz decided ("stay open, say why"). Nothing was declined.

## Prompt 4a: The queue keeps every value (Revision B, B1–B4, T1–T4)
Franz stop: none
- Failing tests first: second Save after a failure (T4), a reload of any kind waits (B3, AC-9), batch test made real (T1), trashed page's write dropped (B4), re-export counted once (T2), failure logs the document id (T3).
- Then: re-queue on failure, sticky failure; the flush awaits the batch save; one reload at a time; `ReloadRowsAsync` flushes first; Propose flushes first; a missing document is logged at Warning.
- **Checkpoint:** RecordEditorSaveTests all green; App.Tests green.

## Prompt 4b: The window closes honestly (Revision B, B5–B8)
Franz stop: none
- No commit on a null selection; a `_closing` guard; the form disabled while flushing, with a 10 s bound and a status line; DatePicker text committed; a failed write keeps the window open once (B8).
- **Checkpoint:** builds clean; a cold-reader re-review of 4a+4b finds nothing new at CONFIRMED.

### Revision C fix prompts
Revision C (spec §05) was written 2026-11-16 from the 4b re-review and the first AC-7 walk. Every item is a bug against the approved spec or against B8; nothing was declined and nothing went to Franz.

## Prompt 4c: Writes carry what was edited (Revision C, C1, C2, C4, C5, C7)
Franz stop: none
- Failing tests first: a retried write after Propose keeps the DocNo (C1, AC-11); a reload after a failure still shows the typed value and says "Save failed" (C2); a failed re-export is retried by the next flush (C4); a failed batch save is reported by Save (C5).
- Then: `RowValues.ValueChanged` names its field; the queue holds edited fields per document, merged per field; failed fields return under newer ones; reload overlays failed fields; the re-export is owed until it succeeds; the batch failure is kept and retried; `_reload` is set before the reload runs.
- **Checkpoint:** RecordEditorSaveTests green; App.Tests green.

## Prompt 4d: The window (Revision C, C3, C6, C8, C9)
Franz stop: none
- Failing tests first: the page keys are handled before the form's ScrollViewer (C9, AC-12); closing again after a kept-open close still saves (C3); a reload commits the box first (C6).
- Then: Ctrl+PageDown/PageUp in PreviewKeyDown; the close decision moves into `PrepareToCloseAsync`; `ReloadStarting` hooked by the editor; empty picker text clears the date.
- **Checkpoint:** full suite green, format clean; a cold-reader re-review of 4c+4d finds nothing new at CONFIRMED.

## Prompt 4e: The 4d re-review (Revision D, D1–D6)
Franz stop: none
- Failing tests first: a failed blank does not erase what Propose filled (D2); a failure overtaken by a newer edit leaves nothing unsaved (D3).
- Then: the reload's commit-and-flush loop runs right before the clear; Propose and apply-to-all save everything first; no empty failed entries; no page keys while a drop-down is open.
- **Checkpoint:** full suite green, format clean.

## Prompt 5: Walk it, then document
Franz stop: **yes**, Franz repeats the AC-7 walk himself and says when it ships.
- Claude walks AC-7 by UI Automation and reports. Then FEATURE-PARITY.md, a CLAUDE.md line, a memory, the spec index row → Built.
- **Checkpoint:** AC-7 passes for Claude and for Franz; PR open.

## Run log

| Date | Prompt | Result |
|---|---|---|
| 2026-11-14 | 1 | Red first: `RecordEditorSaveTests` 9 of 10 failed against placeholder APIs. **H2 proven**: with write 1 held 400 ms, "first" overwrote "second"; ten quick edits ended at "v1", not "v10". H1 (move/close with no focus change) red on all three routes. H3 passed only because the placeholder flush waited 1.5 s, so it is kept as a regression test. The real-window UI Automation walk is deferred to Prompt 5: the installed FG Scanner was open on this PC, and the single-instance lock is machine-wide. |
| 2026-11-14 | 2 | `GroupDetailViewModel`: one write queue per group (`PersistRow` snapshots on the edit's thread, and a newer snapshot replaces a queued one), `_draining` flag (not `Task.IsCompleted`: closes the stranded-edit window), one re-export per drain, `FlushPendingWritesAsync` → `WriteDrain(PagesWritten, Failure)`. `PersistBatchFieldsAsync` flushes before its reload (H3). AC-6 is proven by the committed group's `index.json` holding the newest value, not by counting exports: no seam counts them, and correctness is what the portal sees. |
| 2026-11-14 | 3 | Record editor: `CommitPendingEdit` (window → `UpdateSource()` on the focused box plus `EntryGrid.CommitEdit`, never by moving focus: R5), called by every `SelectedRow` change; `PrepareToCloseAsync` on Closing (cancels once, flushes, then closes); a Save button and Ctrl+S (commit → flush → reload → "Saved HH:mm — n pages written"; on failure "Save failed: …" with no reload). D6: the Groups grid shares the queue, which fixes its H2; its DataGrid already commits a cell on row change, so no extra hook. 10/10 green; format clean; full suite 1,398 passed, 19 CLI station tests red **only** because the installed app holds the station lock ("NOT OK — FG Scanner is open"). They are to be re-run with it closed. |
| 2026-11-14 | 4 | Cold-reader review of 54442cd..27a92a1: 7 findings + 4 test gaps, all checked against the code and all true → Revision B (spec §05). One spec-silent item (B8, close on a failed write) went to Franz: stay open, say why. |
| 2026-11-14 | 4a | Red first: 5 of the 6 new tests failed (second Save after a failure, any reload waits, real batch test, trashed page's write, re-export counted). Fix: failed writes kept and retried at the next flush or edit; the flush awaits the chained batch save; reloads chained one at a time and flushing first; Propose flushes before its fill; `MergeFieldValuesAsync` returns false for a missing document (Warning, not a failure); one Debug line per drain re-export. 15/15 green. |
| 2026-11-14 | 4b | No commit on a null selection (B5); the closing guard, the form disabled while flushing, a 10 s bound with a status line (B6); DatePicker text committed (B7); a failed write keeps the window open once with the reason (B8). Full suite **1,422 passed, 0 failed, 3 skipped** (FG Scanner closed, so the 19 station tests pass). |
| 2026-11-14 | 5 (first walk) | AC-7 by UI Automation on a scratch copy of Jim's station: **0 of 20** values on the page typed for (page 1 held page 2's text, page 2 held page 5's; pages 3–5 untouched). Each Ctrl+PageDown left the page where it was; the Next button moved it. A cold-reader re-review of 27a92a1..243705c found 8 more → Revision C. |
| 2026-11-16 | 4c, 4d | C9 cause: the form's ScrollViewer takes PageDown/PageUp before the window's KeyBinding, so the walk's data needed no probe (Franz stopped the GUI probe). Red first: 6 of the 10 new tests failed (batch failure, reload after failure, re-export retry, close counting, both page-key rows); the run then died on a stack overflow in the nested-reload test, the C7 bug recursing, so C1/C3-retry/C6/C7 were not seen red. Fixes: writes carry the edited fields only, merged per field; reload overlays failed values and keeps "Save failed"; the re-export result is checked (a locked `index.json` came back as an outcome, not an exception) and is owed until it succeeds; batch failure kept, reported and retried; `_reload` set before the reload runs; `ReloadStarting` commits the box; each close saves, and the second failure in a row leaves; page keys in PreviewKeyDown; an emptied date clears. RecordEditorSaveTests 27/27; full suite **1,434 passed, 0 failed, 3 skipped**; format clean. |
| 2026-11-16 | 4d re-review, 4e | Cold reader on 243705c..8e993d4: no value lost in ordinary use; 3 CONFIRMED + 3 PLAUSIBLE → Revision D. Red first: D3 failed ("Save failed" with nothing unsaved). The D2 test first passed on the old code: a "failed" blank of a never-stored field is a no-op that EF never sends. Reworked so the failed write carries the blank with a real change; it then failed on the old code (proposed "1" erased to null) and passed with the fix. Suite **1,436 passed, 0 failed, 3 skipped**; format clean. |
| 2026-12-15 | 5 (AC-7 walk) | UI Automation on a scratch copy of Jim's station, group "CAR Folder Contents for 2002 Toyota Avalon": DocDate/Title/Parties/Notes on pages 1–5, moving by Ctrl+PageDown, Next, Ctrl+S, a grid-row click, Previous, Ctrl+PageUp, and Escape with the cursor still in Notes. **20/20 on screen after reopen and 20/20 in the database**, no other field or group changed. **But closing the editor with nothing unsaved crashed the app**: `OnClosing` re-called `Close()` inside the Closing event, because with nothing to write every await finished at once (`InvalidOperationException … while a Window is closing`). Red first: `Close_with_nothing_unsaved_closes_the_window` (the real window, off-screen, on an STA dispatcher) failed with that exception; fixed by queuing the re-close on the dispatcher; 10/10 green alone. Full suite 1,437 passed / 0 failed / 3 skipped on 3 consecutive runs (one earlier run had a single failure that never recurred and was not captured). Re-walk on a fresh copy: 20/20 on screen and in the database; Close button and window × both close with the app alive. Franz's own walk still to come. |

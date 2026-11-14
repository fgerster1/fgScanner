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

## Prompt 5: Walk it, then document
Franz stop: **yes**, Franz repeats the AC-7 walk himself and says when it ships.
- Claude walks AC-7 by UI Automation and reports. Then FEATURE-PARITY.md, a CLAUDE.md line, a memory, the spec index row → Built.
- **Checkpoint:** AC-7 passes for Claude and for Franz; PR open.

## Run log

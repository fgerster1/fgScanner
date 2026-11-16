# SPEC-SCANNER-2026-012 — Record editor: edits that always save, and a Save button

| | |
|---|---|
| **Status** | Approved |
| **Revision** | A (approved 2026-11-14) · B — 2026-11-14: the Prompt 4 review's 7 findings + 4 test gaps; no open items · C — 2026-11-16: the 4b re-review's 8 findings + the AC-7 walk's page-key bug; no open items · D — 2026-11-16: the 4d re-review's 3 confirmed + 3 plausible; no open items |
| **Tier** | Patch |
| **Author** | Claude, for Franz Gerster |
| **Date** | 2026-11-14 |
| **Project** | FgmakerScanner |
| **Supersedes** | — |

---

## 01 · Management summary

- **What we are building**: a fix so that every value typed into the Record editor is
  saved, plus a **Save** button (and Ctrl+S) that writes everything now, re-reads the
  page from the database and says "Saved" on screen.
- **Why**: Franz types a value, moves to another page and comes back, and the value is
  gone. Every DocNo, Title and DocDate that disappears has to be found and typed again,
  and one that is lost without anyone noticing reaches the portal wrong.
- **What it costs**: 5 prompts in 1 phase, about a day. Nothing recurring.
- **What could go wrong**: the fix touches the one path every grid edit takes to the
  database, so a mistake there could affect the Groups grid as well. That path gets the
  first tests.
- **What we need from you**: answers to the questions in §05 (review page, Round A), and
  10 minutes at the end to try it on the real window (AC-7).

## 02 · Outcomes

- **Goal**: a value typed into the Record editor is in the database the moment the
  operator leaves the field, however they leave it: the mouse, Tab, Enter, Ctrl+PageDown,
  Previous/Next, Esc/Close, or clicking another grid row. The operator can also prove it:
  press Save and see the values come back from the database.
- **Who benefits**: Franz (indexing Jim's copy) and Jim (station operator).
- **How we will know it worked**: the AC-7 walk. 20 edits across 5 pages using every way
  of moving, then close, reopen and check. All 20 values are still there. Today that walk
  loses values.

## 03 · Scope and non-goals

**In scope**
- The cause(s) of the lost edits (§04 H1–H3), fixed at the source, with failing tests
  first.
- A **Save** button on the Record editor toolbar, plus **Ctrl+S** in that window. It
  commits the field being typed in, waits until every queued write has finished, reloads
  the rows from the database, keeps the operator on the same page, and puts
  "Saved HH:mm — n page(s)" on the status line. A failure there says
  "Save failed: …" and leaves the typed values in place.
- **Saves happen one at a time.** Every row edit goes through one queue per group, so an
  older write can never land after a newer one.
- Closing the Record editor saves first (Esc, Close, the window's ×).
- The same commit-before-move rule for the Groups page grid, because it shares the save
  path (`GroupDetailViewModel.PersistRowAsync`).

**Non-goals**
- No "unsaved changes" mode. Saving on leaving a field stays the normal behaviour, and Save
  is the extra "write it now and show me" button, not the only way values are kept.
- No change to what is stored, the export files, `index.json` or `manifest.json`.
- No change to batch fields, apart from them also waiting in the Save queue.
- No Save button on the Scan page's pre-scan panel.

## 04 · Current state

- **Record editor**: `src/FgScanner.App/Views/Dialogs/RecordEditorWindow.xaml(.cs)` and
  `Views/RecordEditorViewModel.cs` (SPEC-2026-002). The form's `FormField` writes straight
  into the selected row's `RowValues`, which is the object the grid binds. There is no
  second copy of a value.
- **Save path**: `RowValues.this[]` setter raises `ValueChanged`
  (`Views/DocumentRow.cs:63-71`) → `GroupDetailViewModel` fire-and-forget
  `_ = PersistRowAsync(row)` (`GroupDetailViewModel.cs:267`). That calls
  `IndexingService.MergeFieldValuesAsync` (read the stored JSON, merge, write, in a new
  DbContext each time), then `ReexportAsync` when the group is committed
  (`GroupDetailViewModel.cs:938-963`).
- **Bindings**: form text boxes `UpdateSourceTrigger=LostFocus`
  (`RecordEditorWindow.xaml:48,64`); grid columns the same (`EntryGridColumns.cs:55`).
- **Likely causes** (to be proven in Prompt 1, never assumed):
  - **H1: moving without moving focus.** Ctrl+PageDown/PageUp (`RecordEditorWindow.xaml:12-13`)
    and Esc (`IsCancel` Close, `:119`) never take focus from the text box, so `LostFocus`
    never fires. `Follow()` rebinds the form to the next row, the box is refreshed from
    the new row, and the typed text is gone without ever being written.
  - **H2: writes finishing out of order.** Each edit starts a save that is not awaited and
    snapshots the *whole* row. Two quick edits mean two snapshots racing through
    read-merge-write, and if the older one finishes last it writes the old value back.
    On a committed group each edit also starts its own re-export.
  - **H3: a reload during an edit.** A batch-field change runs `ReloadRowsAsync`, which
    replaces every `DocumentRow`. A row save still running at that moment, or a box still
    holding typed text, belongs to a row nothing shows any more.
- **Patterns to match**: MVVM Toolkit `[RelayCommand]`; status line through
  `StatusText`; inline English strings; xunit.v3 + AwesomeAssertions;
  App.Tests use the real `GroupDetailViewModel` over SQLite (see existing
  `RecordEditorViewModelTests`).
- **Data**: no schema change. Jim's copy (37 groups, 3,206 pages, all open) is in
  `C:\FGScanner\station` for the AC-7 walk. **Never on the live stations.**
- **Not examined**: `EntryGridColumns` beyond its binding line; the Index section (it has
  its own drafts store and is not touched); the WPF focus order inside the DatePicker.

## 05 · Questions for Franz

**Blocking**: none. The spec can be built on the recommendations below.

**Non-blocking.** Answered 2026-11-14 on the Lavish review page (D2–D7). Franz chose (a), the
recommendation, on every question, and no section changed as a result:

1. **What Save does after writing.** (a) Reload the rows from the database and stay on
   the same page *(recommended: it proves the save)*; (b) only write, no reload.
2. **Ctrl+S in the Record editor**: (a) yes *(recommended)*; (b) button only.
3. **Moving to another page**: (a) saves automatically as well, so Save is optional
   *(recommended: a forgotten Save must not lose work)*; (b) moving is blocked until
   you press Save.
4. **Closing the editor**: (a) saves silently *(recommended)*; (b) asks "Save changes?".
5. **The Groups page grid** gets the same commit-before-move fix: (a) yes *(recommended,
   it shares the save path)*; (b) Record editor only.
6. **A Save button on the Groups page too**: (a) no, the fix is enough *(recommended)*;
   (b) yes.

**Revision B — the Prompt 4 review** (2026-11-14). A cold-reader subagent reviewed
`git diff 54442cd..27a92a1`. Claude checked every finding against the code and all of them hold.

| # | Finding (file:line) | Kind | Fix | Prompt |
|---|---|---|---|---|
| B1 | A failed write is dropped from the queue, so the next Save reports success and reloads the old value (`GroupDetailViewModel` DrainAsync catch; `RecordEditorViewModel.SaveAsync`) | bug against §10 AC-5 | Re-queue the snapshot unless a newer one exists; the failure stays until a later write succeeds | 4a |
| B2 | Ctrl+S in a batch box starts a fire-and-forget batch save whose reload overlaps Save's, so the rows can be doubled (`GroupDetailViewModel.cs:1113`, `GroupsViewModel.cs:39`) | bug against §03 ("waits until every queued write") | The flush also awaits the batch save in flight; reloads run one at a time | 4a |
| B3 | Only the batch reload flushes first; OCR, apply-to-all, Propose, delete and GroupContentChanged reloads read stale rows, and a stale blank DocNo can erase a proposed one (`IndexingService.cs:99`) | bug against §02 / H3 | `ReloadRowsAsync` flushes before it clears; Propose flushes before `FillBlankFieldAsync` | 4a |
| B4 | A queued write for a trashed page fails as "Sequence contains no elements" and blocks Save (`TrashService.cs:73`) | bug against §12 | A missing document is logged at Warning and dropped, not a failure | 4a |
| B5 | `CommitPendingEdit` runs inside the grid's null write-back during a reload | bug against §16 R3/R5 | No commit when the new selection is null | 4b |
| B6 | Closing re-enters on a second Esc/×; the wait is unbounded and silent; typing during the flush is lost | bug against §12 | `_closing` guard, form disabled while flushing, 10 s bound with a status line | 4b |
| B7 | A date typed in a DatePicker is not committed by Ctrl+PageDown/Esc | bug against AC-2 | Commit the picker's typed text | 4b |
| B8 | Closing when a write fails (spec silent) | **Franz, 2026-11-14: stay open, say why** | Status "Save failed: … — press Save to try again, or Close again to leave without it"; a second Close goes | 4b |
| T1 | `A_batch_change_waits…` can pass without the fix (never awaits the batch reload, never checks the screen) | bug in the tests | Await the reload; edit the *new* row; assert the screen and the database | 4a |
| T2 | AC-6 "one re-export" is not counted | bug in the tests | A Debug log line per drain re-export ("Re-exported … after n row writes", useful for §14 too); counted with a capturing sink | 4a |
| T3 | AC-5 "logs the document id" is not checked | bug in the tests | Capturing-sink assertion | 4a |
| T4 | No test for a second Save after a failure | bug in the tests | `A_second_save_after_a_failure_retries_and_keeps_the_value` | 4a |

**Prompt 4a, the queue (B1–B4, T1–T4).** *My call:* the fixes in the table.
**Prompt 4b, the window (B5–B8).** *My call:* B5–B7 as in the table. B8 was decided by Franz.

> **AC-8**: After a failed Save, a second Save with the disk back retries the same value and
> reports "Saved". *Proven by:* `A_second_save_after_a_failure_retries_and_keeps_the_value`
> **AC-9**: A reload of any kind never shows a value older than one typed before it.
> *Proven by:* `Any_reload_waits_for_queued_row_writes`
> **AC-10**: Closing with a failing write keeps the window open with the reason; a second Close leaves. *Manual (AC-7 walk).*

**Revision C — the Prompt 4b re-review and the first AC-7 walk** (2026-11-16). A cold-reader
subagent reviewed `git diff 27a92a1..243705c`. Claude's AC-7 walk (UI Automation, a scratch copy
of Jim's station) put **0 of 20** values on the page they were typed for. Every finding was
checked against the code; all hold. None is spec-silent, so there are no open items.

| # | Finding (file:line) | Kind | Fix | Prompt |
|---|---|---|---|---|
| C1 | A failed snapshot retried later carries the whole row, so it writes old values over newer ones stored since, e.g. Propose's DocNo (`GroupDetailViewModel` RetryFailedWrites, PersistRow) | bug against §10 AC-3 | A write carries **only the fields edited**, merged per field; a retried field never beats a newer edit of it | 4c |
| C2 | A reload after a failure shows the stored (old) value, so the screen contradicts "the typed value stays", and its status line hides the failure (`ReloadRowsCoreAsync`) | bug against AC-5 | The reload lays failed values back over the rows, and the status keeps "Save failed" while any remain | 4c |
| C3 | `_mayClose` stays true after one kept-open close, so every later close skips the commit and the flush (`RecordEditorWindow.xaml.cs` OnClosing) | bug against B8 | Each close commits and flushes; only the second *failure in a row* leaves without saving; a good Save resets it | 4d |
| C4 | A failed re-export of a committed group is never tried again (`ReexportIfCommittedAsync`) | bug against AC-6 / §02 | The re-export is owed until one succeeds, and is retried at the next flush | 4c |
| C5 | A failed batch save is invisible to Save and close (`PersistBatchFieldsAsync` catches everything) | bug against AC-5 | The failure is kept, reported by the flush, and the batch save retried at the next flush | 4c |
| C6 | A background reload (OCR, AI) throws away text half-typed in a box: the form rebinds and refreshes it (`ReloadRowsAsync`; B5 removed the commit on null) | bug against §02 | A reload asks the editor to commit the box first (`ReloadStarting`) | 4d |
| C7 | A reload started inside another's synchronous part chains after the wrong task, so two interleave (`ReloadRowsAsync`) | bug against B2 | `_reload` is set before the reload starts running (a cold task run synchronously) | 4c |
| C8 | Clearing a date's text is not committed by Ctrl+PageDown/Esc (`CommitFocusedBox`) | bug against AC-2 | Empty picker text clears the date | 4d |
| C9 | **Ctrl+PageDown/PageUp do nothing while the cursor is in a form box**: the form's ScrollViewer takes PageDown/PageUp before the window's KeyBinding sees them, so the operator types the next page's values over the page still on screen. This matches Franz's "edits are not saved" (AC-7 walk: page 1 held page 2's text, page 2 held page 5's) | bug against AC-1 | The window handles Ctrl+PageDown/PageUp in PreviewKeyDown, before any control | 4d |

**Prompt 4c, the queue (C1, C2, C4, C5, C7).** *My call:* as in the table.
**Prompt 4d, the window (C3, C6, C8, C9).** *My call:* as in the table.

> **AC-11**: A failed write retried after Propose filled the DocNo leaves the proposed DocNo.
> *Proven by:* `A_retried_write_never_overwrites_a_newer_value`
> **AC-12**: Ctrl+PageDown and Ctrl+PageUp change page wherever focus is. *Proven by:*
> `Page_keys_reach_the_window_from_a_form_box`, then the AC-7 walk.

**Revision D — the 4d re-review** (2026-11-16). A cold-reader subagent reviewed
`git diff 243705c..8e993d4`. It found no value lost in ordinary use. Three findings were CONFIRMED and
three PLAUSIBLE, and Claude checked each one against the code. None is spec-silent, so there are no
open items.

| # | Finding (file:line) | Kind | Fix | Prompt |
|---|---|---|---|---|
| D1 | `ReloadStarting` fired when the reload was asked for, but the rows are cleared only after the earlier reload and the flush, so text typed during that wait was refreshed away (`ReloadRowsAsync`) | bug against C6 | Commit, flush, and commit again until nothing is queued. The clear then follows with no await in between | 4e |
| D2 | A failed blank of a field that Propose (or apply-to-all) then filled was retried later, which erased the fill (`ProposeDocumentsAsync`, `ApplyToAllAsync`) | bug against AC-11 | A fill retries every failed write first, and fills nothing while a save is failing; apply-to-all now flushes too | 4e |
| D3 | A failed write whose every field had been edited again left an empty entry, which gave a false "Save failed" and an empty write | bug against AC-5 | An entry is kept only for a field | 4e |
| D4 | A nested reload's commit ran inside the grid's reset (PLAUSIBLE) | bug against B5 | Gone with D1: the commit now runs inside the reload, which chains after the outer one | 4e |
| D5 | Ctrl+PageDown with a list's drop-down open (PLAUSIBLE) | bug against AC-2 | The page keys are ignored while a drop-down is open | 4e |
| D6 | An edit during a reload's database read is shown old (PLAUSIBLE) | bug against AC-9 | Gone with D1: nothing is queued when the rows are cleared, and the cleared form cannot be edited | 4e |

## 10 · Acceptance criteria

> **AC-1**: A value typed in a form box and followed by **Ctrl+PageDown** is stored on
> the page it was typed on, and the next page's box shows that page's own value.
> *Proven by:* `RecordEditorSaveTests` → `Typed_value_survives_ctrl_page_down`

> **AC-2**: The same for **Previous/Next**, **Esc**, **Close**, and **clicking another
> grid row**. *Proven by:* `RecordEditorSaveTests` (one test per route)

> **AC-3**: Ten quick edits to one row, each started before the last finished, leave the
> database holding the **last** value of every field.
> *Proven by:* `GroupDetailPersistQueueTests` → `Later_edit_always_wins`

> **AC-4**: **Save** (button or Ctrl+S) commits the box being typed in, waits until the
> queue is empty, reloads, stays on the same page, and shows "Saved HH:mm — n page(s)".
> *Proven by:* `RecordEditorSaveTests` → `Save_commits_reloads_and_reports`

> **AC-5**: A failing write shows "Save failed: …", keeps the typed value on screen, and
> logs the document id. *Proven by:* `RecordEditorSaveTests` → `Save_failure_is_said_and_kept`

> **AC-6**: On a committed group, ten edits start **one** re-export after the queue
> drains, not ten. *Proven by:* `GroupDetailPersistQueueTests` → `Committed_reexport_runs_once_per_drain`

> **AC-7**: *Manual (Claude drives the real window by UI Automation, then Franz repeats):*
> on Jim's copy (`--data-dir C:\FGScanner\station`), 20 edits across 5 pages using every
> way of moving; close, reopen, all 20 values are there.

## 12 · Edge cases and failure modes

| Case | Expected behaviour | Where handled |
|---|---|---|
| Save with nothing changed | Reload, "Saved", no write, no re-export | Save command |
| Save while a write is failing | "Save failed: …", values stay on screen | Save command |
| Page deleted while its write is queued | Write is dropped, logged at Warning, no crash | queue |
| Batch field changed mid-edit | Row writes drain **before** the reload | `PersistBatchFieldsAsync` |
| Value longer than MaxLength | Refused as today (TextLengthGuard) | unchanged |
| List value no longer in the choices | Never written as null (existing `ListValue` guard) | unchanged |
| Editor closed during a write | Close waits for the queue (bounded; status says why) | window Closing |
| Database locked (Back up running, WorkGate) | Waits, then "Save failed: …" | queue |

## 16 · Regression risk

| # | What could break | Why | Evidence | Mitigation |
|---|---|---|---|---|
| R1 | Groups grid edits | Same `PersistRowAsync` path | `GroupDetailViewModel.cs:267` | Queue tests run against the Groups path too |
| R2 | Committed-group re-export | Moves from once per edit to once per drain | `GroupDetailViewModel.cs:953-956` | AC-6; the existing re-export tests stay green |
| R3 | Selection crash on reload | Save reloads, and clearing a bound collection crashed navigation before | CLAUDE.md hard rule | Reuse `ReloadRowsAsync` as it is; AC-7 on the real window |
| R4 | Undo/Redo | Undo records an edit when it is written | `UndoCommand` on the detail | Undo tests stay green; one new test (undo after Save) |
| R5 | Delete key in the form | Moving focus to commit must not land on a toolbar button | `RecordEditorWindow.xaml.cs:57-70` | Commit the binding directly (`UpdateSource()`), never move focus |
| R6 | Duplex/annotated staging | Not touched: those are Scan page values | — | None needed; the suite proves it |

## 20 · Prompt pack

See [SPEC-SCANNER-2026-012-record-editor-save-PROMPTS.md](SPEC-SCANNER-2026-012-record-editor-save-PROMPTS.md).
**Franz stops:** only AC-7's second half (try it yourself) and the merge-to-release decision.

## 21 · Definition of done

- [ ] AC-1 to AC-7 met
- [ ] Failing tests written first, now passing
- [ ] `dotnet test -c Release` green, `dotnet format --verify-no-changes` clean
- [ ] `/code-review max` run by a cold-reader subagent, findings resolved or accepted
- [ ] FEATURE-PARITY.md row, CLAUDE.md line ("row writes go through one queue")
- [ ] AC-7 walked on Jim's copy, never on a live station
- [ ] Ships in the next release (pre-release first, ladder rung: `docs/release.md`)

## 22 · Sign-off

| | |
|---|---|
| **Review round answered** | ☑ 2026-11-14, Lavish page `.lavish/project-document.html` (D2–D7, all (a)) |
| **Franz approved** | ☑ 2026-11-14 ("I answered all of the questions") |
| **Built** | ☐ date: |
| **Verified in production** | ☐ date: |

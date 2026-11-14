# SPEC-SCANNER-2026-012 — Record editor: edits that always save, and a Save button

| | |
|---|---|
| **Status** | Approved |
| **Revision** | A |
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

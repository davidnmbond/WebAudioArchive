# Plan 6: Multi-host phase 1, push merged hours and release originals Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** On this PC, merge each hour about 15 minutes after it closes (backlog included, a few hours at a time), copy
each merged hour to the second host and verify it there, then delete this PC's originals for that hour at once.

**Architecture:** The consolidator (container, `--consolidate`) gains settings for its minimum age, pass interval,
hours per pass and hold period, and a `release` mode: hold, recheck at once, and delete a held original once every
merged hour holding its frames has a **push receipt**. A new host-side command `--push` (scheduled task, like
`--pull`, because the container has no ssh) copies merged hours to the second host over SSH, checks their sha256
there and writes the receipts. Recorder crash recovery also rebuilds a sidecar that was never written.

**Tech Stack:** .NET 10, xUnit, the system's ssh/scp, Docker Compose, Windows Task Scheduler.

**Spec:** `docs/superpowers/specs/2026-12-02-multi-host-recording-design.md` (sections 4.3, 4.4, 4.4a, 5 phase 1).

## Global Constraints

- .NET 10, nullable enabled, warnings as errors; no new NuGet packages. Follow `.editorconfig` (tabs or spaces as it says).
- Tests first. Never skip or weaken a test. Test audio is synthetic only (`tests/WebAudioArchive.Tests/Support`).
- Audio is never re-encoded: merged and pushed files are byte copies.
- All times UTC. No em dashes in code, comments, docs or commit messages.
- Never stop both recorders together; container steps in Task 6 need the owner's go-ahead at the time.
- Deletion needs a verified copy on another host (spec 4.4.2): in phase 1, every auto-deletion waits for a push
  receipt whose sha256 matches the merged hour's current `merge.sha256`.
- Defaults keep today's behaviour: `MinAge` 24 h, interval 1 h, hold period 7 days, mode `merge`, no per-pass cap.
  The new behaviour comes only from settings in `docker/docker-compose.yml`.
- The repository is public: no hostnames other than those already in it, no account names, no IPs beyond those
  already in it, no paths under a user's home in committed files.
- Commit with explicit paths (`git commit -- <paths>`); other sessions share this checkout.

## Review Focus

1. A merged hour re-merged after it was pushed (new sha256): its old receipt must not release originals (Task 3 test).
2. The second host unreachable for hours: merging pauses at `MaxUnpushedHours`, nothing is deleted, disk use stays
   bounded (Task 3 test).
3. A push interrupted mid-copy: the remote holds only a temp name, no receipt is written, the next run redoes it
   (Task 4 test).
4. A `.json.tmp` of zero bytes beside a complete `.mp3` (the 2026-12-02 and 2026-11-03 cases): rebuilt sidecar,
   `.json.tmp` removed, audio untouched (Task 1 test).
5. `release` mode with `WAA_ANALYSIS` set: refused at start, because analysis still reads originals (spec 4.5 not
   built) (Task 2 test).

---

## File Structure

| File | Responsibility |
|---|---|
| `src/WebAudioArchive.Core/Recording/SidecarRepair.cs` (create) | Rebuild a missing sidecar from an `.mp3`'s frames. |
| `src/WebAudioArchive.Core/Recording/MasterRecorder.cs` (modify) | `RecoverCrashedSegments` also calls `SidecarRepair`. |
| `src/WebAudioArchive.Worker/RepairSidecarsCommand.cs` (create) | `--repair-sidecars <recorderRoot> <station> <instanceId>`, once, for folders no recorder starts on. |
| `src/WebAudioArchive.Core/Consolidation/Eligibility.cs`, `Holding.cs` (modify) | `MinAge` and `HoldPeriod` become parameters. |
| `src/WebAudioArchive.Worker/Consolidation/ConsolidatorSettings.cs` (modify) | New settings and `release` mode. |
| `src/WebAudioArchive.Worker/Consolidation/ConsolidatorService.cs` (modify) | Per-pass cap, unpushed cap, release step, configurable interval. |
| `src/WebAudioArchive.Core/Sync/PushReceipts.cs` (create) | Receipt record, paths, read and write. |
| `src/WebAudioArchive.Core/Sync/MergedPush.cs` (create) | Push logic over `IRemoteStore`. |
| `src/WebAudioArchive.Core/Sync/SshRemoteStore.cs` (create) | `IRemoteStore` over ssh/scp. |
| `src/WebAudioArchive.Worker/PushCommand.cs` (create) | `--push <push-config.json>`. |
| `docker/docker-compose.yml`, `docs/operations.md` (modify) | Settings and runbook. |

---

### Task 1: Rebuild sidecars that were never written

**Files:**
- Create: `src/WebAudioArchive.Core/Recording/SidecarRepair.cs`, `src/WebAudioArchive.Worker/RepairSidecarsCommand.cs`
- Modify: `src/WebAudioArchive.Core/Recording/MasterRecorder.cs` (`RecoverCrashedSegments`), Worker's argument dispatch (where `--pull` is dispatched)
- Test: `tests/WebAudioArchive.Tests/SidecarRepairTests.cs`

**Interfaces:**
- Produces: `static int SidecarRepair.Repair(string masterDir, string instanceId, string stationId, ILogger log)`:
  for every `*.mp3` under `masterDir` with no `.json` beside it (a `.json.tmp` of any size may be there), count whole
  frames as `RecoverOne` does, write the sidecar with `SegmentMetaStore.Write` (start from the path, end = the
  `.mp3`'s last-write time, `stream` null, no titles, no gaps, `endedBy: "crash"`), then delete the `.json.tmp`.
  Never modifies the `.mp3`. Returns the number repaired. One failure is logged and the rest continue.
  `StartFromPath` moves here as `internal static` and `MasterRecorder` calls it.
- `--repair-sidecars <recorderRoot> <station> <instanceId>` runs `Repair(Path.Combine(root, station, "master"), ...)` once, exit 0 / 1.

- [ ] **Step 1: Write the failing tests**
  - `An_mp3_with_an_empty_json_tmp_gets_a_sidecar_and_the_tmp_is_removed`: build a closed segment with
    `SegmentFiles` helpers, delete its `.json`, create an empty `<stem>.json.tmp`; after `Repair`: `.json` exists,
    `Frames` equals the frame count, `Bytes` equals the file length, `EndedBy == "crash"`, `Instance` is the given id,
    `.json.tmp` gone, `.mp3` bytes unchanged (sha256 before and after equal), return value 1.
  - `An_mp3_with_a_sidecar_is_left_alone`: return value 0, sidecar bytes unchanged.
  - `A_restart_name_keeps_its_start_time`: `120017-1.mp3` gets `StartUtc` 12:00:17 on the folder's date.
  - `Recovery_on_start_repairs_a_missing_sidecar`: `MasterRecorder.RecoverCrashedSegments()` with such a file present repairs it.
- [ ] **Step 2:** `dotnet test tests/WebAudioArchive.Tests --filter SidecarRepairTests`. Expected: FAIL (type not defined).
- [ ] **Step 3:** Implement `SidecarRepair.Repair`, call it at the end of `RecoverCrashedSegments`, add the command.
- [ ] **Step 4:** Same filter, then the full suite (`dotnet test tests/WebAudioArchive.Tests`). Expected: PASS; confirm the new tests appear in the run.
- [ ] **Step 5:** `git commit -m "Recovery rebuilds a sidecar that was never written; --repair-sidecars for idle folders" -- <files>`

---

### Task 2: Consolidator settings and release mode

**Files:**
- Modify: `ConsolidatorSettings.cs`, `Eligibility.cs`, `Holding.cs`, and their callers
- Test: `tests/WebAudioArchive.Tests/ConsolidatorSettingsTests.cs` (create, or extend where settings are tested now), `EligibilityTests.cs`, `HoldingTests.cs`

**Interfaces:**
- `ConsolidatorSettings` gains, at the end of the record: `TimeSpan MinAge`, `TimeSpan Interval`,
  `int MaxHoursPerPass`, `TimeSpan HoldPeriod`, `int MaxUnpushedHours`, and `const string ReleaseMode = "release"`;
  `Holds` is true for `hold` and `release`; `bool Releases => Mode == ReleaseMode`.
- Environment (minutes are whole numbers): `WAA_MIN_AGE_MINUTES` (default 1440), `WAA_INTERVAL_MINUTES` (default 60),
  `WAA_MAX_HOURS_PER_PASS` (default 0 = no cap), `WAA_HOLD_DAYS` (default 7; 0 allowed), `WAA_MAX_UNPUSHED_HOURS`
  (default 12; used only in release mode). Errors for non-numbers, negatives, interval 0.
- `release` with a non-empty `WAA_ANALYSIS` is an error: "release mode deletes originals that analysis reads; set
  WAA_ANALYSIS empty until analysis reads merged hours (spec 4.5)".
- `Eligibility.MinAge` stays as the default value; `Eligibility.Hours(...)` gains a `TimeSpan minAge` parameter.
  `Holding.HoldPeriod` stays as the default; `Holding.Recheck(string heldJson, DateTimeOffset now, TimeSpan holdPeriod)`.

- [ ] **Step 1: Write the failing tests**
  - Settings: defaults equal today's values (1440, 60, 0, 7, 12) and mode `merge`; `release` parses; `release` plus
    `WAA_ANALYSIS=/data/analysis` gives the error above; `WAA_INTERVAL_MINUTES=0` and `WAA_MAX_HOURS_PER_PASS=-1` are errors.
  - `An_hour_closed_15_minutes_ago_is_eligible_with_a_15_minute_minimum_age` and not with the default.
  - `A_hold_rechecks_at_once_when_the_hold_period_is_zero`: `Holding.Recheck(path, heldUtc, TimeSpan.Zero)` returns `Ready`.
- [ ] **Step 2:** Run the three test classes. Expected: FAIL.
- [ ] **Step 3:** Implement; pass `settings.MinAge` everywhere `Eligibility.MinAge` was used in the service (merge loop, `Hold`, `ResolvedEmpty`) and `settings.HoldPeriod` to `Recheck`.
- [ ] **Step 4:** Full suite. Expected: PASS, existing tests unchanged.
- [ ] **Step 5:** `git commit -m "Consolidator: minimum age, interval, per-pass cap and hold period as settings; release mode" -- <files>`

---

### Task 3: Per-pass cap, push gate and immediate release

**Files:**
- Modify: `ConsolidatorService.cs`
- Test: `tests/WebAudioArchive.Tests/ConsolidatorReleaseTests.cs` (create; build A and B with `SegmentFiles.Live` as `HourMergerTests` does, run `RunOnceAsync` with a fake clock)

**Interfaces:**
- Consumes: Task 2 settings; Task 4's `PushReceipts.Read(string mergedStationDir, DateTimeOffset hourUtc) -> PushReceipt?`.
- Behaviour:
  - Merge loop stops after `MaxHoursPerPass` new merged hours (when > 0).
  - In release mode, merging does not start a new hour while `MaxUnpushedHours` or more merged hours have no receipt
    matching their current `merge.sha256`; `/healthz` gains `unpushedHours`.
  - Release step, after `Recheck`, in release mode only: for each `Ready` record, if every file in `MergedFiles` has a
    receipt whose `Sha256` equals that merged sidecar's `merge.sha256`, call
    `Holding.Delete(path, "auto: merged copy verified on " + receipt.Peer, now, DeletionsLog)`. A `HoldingException`
    is logged and the record left for the next pass.
  - `Interval` comes from settings.

- [ ] **Step 1: Write the failing tests**
  - `With_a_cap_of_2_a_pass_merges_the_two_oldest_hours_only`.
  - `In_release_mode_an_original_is_deleted_in_the_pass_after_its_hours_are_pushed`: hold period 0; pass 1 merges
    and holds; write receipts; pass 2 deletes; the held `.mp3` is gone, its `.held.json` says `deleted`, the original's
    `.json` remains, `deletions.jsonl` has the line naming the peer.
  - `A_receipt_for_an_older_sha256_does_not_release` (Review Focus 1).
  - `Merging_pauses_when_unpushed_hours_reach_the_limit` (Review Focus 2): limit 2, no receipts, four eligible hours: two merged, none deleted.
  - `Merge_mode_never_deletes`: same set-up in `merge` mode, receipts present, nothing deleted.
- [ ] **Step 2:** Run `--filter ConsolidatorReleaseTests`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Full suite. Expected: PASS.
- [ ] **Step 5:** `git commit -m "Consolidator: per-pass cap; release deletes originals once their merged hours are pushed" -- <files>`

---

### Task 4: Push receipts and push logic

**Files:**
- Create: `src/WebAudioArchive.Core/Sync/PushReceipts.cs`, `src/WebAudioArchive.Core/Sync/MergedPush.cs`
- Test: `tests/WebAudioArchive.Tests/MergedPushTests.cs` (fake `IRemoteStore` over a temp folder)

**Interfaces:**
- `sealed record PushReceipt(DateTimeOffset HourUtc, string Peer, string RemotePath, string Sha256, long Bytes, DateTimeOffset PushedUtc)`.
- `static class PushReceipts`: `string PathFor(string mergedStationDir, DateTimeOffset hourUtc)` =
  `<mergedStationDir>/pushed/<yyyy>/<MM-dd>/<HHmmss>.json`; `PushReceipt? Read(string mergedStationDir, DateTimeOffset hourUtc)`;
  `void Write(string mergedStationDir, PushReceipt r)` (temp file then move).
- `interface IRemoteStore { string? Sha256(string relativePath); void Upload(string localFile, string relativePath); }`:
  `Upload` writes under a temp name and renames, replacing an existing file only after moving it aside to
  `<name>.replaced-<utc>`; `relativePath` is `<yyyy>/<MM-dd>/<HHmmss>.mp3|.json`.
- `sealed class MergedPush(IRemoteStore remote, string peer, string mergedStationDir, TimeProvider time, ILogger log)`
  with `PushResult Run(CancellationToken ct)` (`PushResult(int Pushed, IReadOnlyList<string> Problems)`): merged
  hours oldest first; skip an hour whose receipt sha256 equals its sidecar's `merge.sha256`; otherwise upload `.mp3`
  then `.json`, read the remote sha256 of the `.mp3`, and write the receipt only if it equals `merge.sha256`. Stops
  at the first failure (same rule as the pull). Writes `<mergedStationDir>/push.json` with last run, pushed count and problems.

- [ ] **Step 1: Write the failing tests**
  - `Each_merged_hour_is_uploaded_verified_and_receipted_oldest_first`.
  - `A_hour_with_a_matching_receipt_is_not_uploaded_again`.
  - `A_remote_checksum_mismatch_writes_no_receipt_and_stops_the_run`.
  - `An_upload_that_throws_writes_no_receipt_and_the_next_run_retries` (Review Focus 3).
  - `A_re_merged_hour_is_uploaded_again_and_its_receipt_replaced`.
- [ ] **Step 2:** `--filter MergedPushTests`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Full suite. Expected: PASS.
- [ ] **Step 5:** `git commit -m "Push: copy merged hours to a peer, verify their checksum there, write receipts" -- <files>`

---

### Task 5: SSH store and the --push command

**Files:**
- Create: `src/WebAudioArchive.Core/Sync/SshRemoteStore.cs`, `src/WebAudioArchive.Worker/PushCommand.cs`
- Modify: Worker's argument dispatch
- Test: `tests/WebAudioArchive.Tests/PushCommandTests.cs` (config parsing and argument validation only; no network)

**Interfaces:**
- `SshRemoteStore(string host, string remoteMergedMaster) : IRemoteStore`, using the same host and path patterns,
  ssh options and timeouts as `SshRemoteFiles` (reuse them, do not copy). `Sha256` runs `sha256sum` on the remote
  path (null when the file is missing); `Upload` uses `scp` to `<path>.push-tmp`, then `mkdir -p` and `mv` over ssh.
  Remote paths are built only from parsed hour values, never from remote text.
- `sealed record PushConfig(string Host, string Peer, string RemoteMergedMaster, string MergedStationDir)` with
  `static PushConfig Load(string path)` (same style and errors as `PullConfig.Load`).
- `--push <push-config.json>` runs `MergedPush.Run` once; exit 0 when no problems, 1 otherwise.

- [ ] **Step 1: Write the failing tests**: `PushConfig.Load` round trip; missing fields name the field; `SshRemoteStore` rejects a host with spaces and a relative remote path.
- [ ] **Step 2:** `--filter PushCommandTests`. Expected: FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** Full suite. Expected: PASS.
- [ ] **Step 5:** `git commit -m "--push: SSH store for merged hours on the second host" -- <files>`

---

### Task 6: Roll out on this PC (owner's go-ahead for each container step)

**Files:**
- Modify: `docker/docker-compose.yml` (consolidator environment), `docs/operations.md` (new section "Phase 1: push and release")

- [ ] **Step 1:** Compose environment for the consolidator: `WAA_CONSOLIDATE_MODE: release`, `WAA_MIN_AGE_MINUTES: "15"`,
  `WAA_INTERVAL_MINUTES: "5"`, `WAA_MAX_HOURS_PER_PASS: "6"`, `WAA_HOLD_DAYS: "0"`, `WAA_MAX_UNPUSHED_HOURS: "12"`,
  `WAA_ANALYSIS: ""` (unchanged). Run `DeploymentFilesTests`; expected PASS.
- [ ] **Step 2:** Runbook section: what release does, the receipts folder, `push.json`, how to pause (set mode back
  to `merge`), the push config shape with `<user>` placeholders, and the scheduled task (every 5 minutes,
  `conhost.exe --headless`, as for the pull).
- [ ] **Step 3:** Commit compose and runbook. `git commit -m "Phase 1 rollout settings and runbook" -- docker/docker-compose.yml docs/operations.md`
- [ ] **Step 4 (owner go-ahead):** Repair sidecars in idle folders: `--repair-sidecars data/b burst home-b` (the
  local B never starts again). Recorder A repairs its own on its next start (do not restart it for this).
  Expected: `data/b/burst/master/2026/11-03/160000.json`, `12-02/150000.json`, `12-02/170000.json` exist.
- [ ] **Step 5 (owner go-ahead):** On the second host, create `~/WebAudioArchive/data/merged-from-home/burst/master`
  owned by the SSH user; write `data/merged/burst/push-config.json` (outside the repository's tracked files); publish
  the worker to `C:/ProgramData/WebAudioArchive/pull` again; run one `--push` by hand (nothing merged yet: expected
  "pushed 0"); register the "WebAudioArchive push merged" task.
- [ ] **Step 6 (owner go-ahead):** `docker compose -f docker/docker-compose.recorders.yml build recorder-a` (builds
  the shared image, leaves the running recorder alone), then `mkdir data/merged` if missing and
  `docker compose -f docker/docker-compose.yml up -d consolidator`.
- [ ] **Step 7:** Verify over two hours: `http://127.0.0.1:8096/healthz` shows merges and `unpushedHours` at or below
  12; `push.json` shows pushes with no problems; `deletions.jsonl` grows; on the second host
  `sha256sum` of a pushed hour equals its sidecar's `merge.sha256`; free space on C: rises; both recorders' `/healthz`
  stay green throughout.
- [ ] **Step 8:** Rerun the gap table script against `data/merged` to confirm no hour lost coverage.

---

## Out of scope (spec references)

- Analysis reading merged hours (4.5): analysis is not running; Task 2 refuses release mode while `WAA_ANALYSIS` is
  set, so it cannot be switched on before 4.5 lands.
- Rule 4.4.3 by sidecar `instance`: not needed in phase 1, because every deletion on this PC waits for a push receipt
  whatever recorded the original. It becomes needed in phase 2, when the second host deletes too.
- Host agent, segment API, alerts, Postgres: phases 2 and 3.

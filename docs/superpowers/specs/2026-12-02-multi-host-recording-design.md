# Multi-host recording, peer copies and a shared catalogue

Status: draft v2 for the owner's review, 2026-12-02. Extends the main spec
(`2026-10-15-webaudioarchive-design.md`, sections 3.8, 3.10, 3.13 and 3.14) and replaces its "two instances, no
reconciliation" non-goal. Owner decisions are marked **(decided)**; my calls are marked **(builder's call)**.

## 1. Why

The archive's promise (main spec section 1) is "every second of the stream is on disk on two independent machines".
It has not been kept. From 2026-10-15 to 2026-12-02 neither recorder holds audio for 3 days 21 hours (about 92%
coverage), and every long hole hit A and B at the same moment, because both ran in one Docker Desktop on one PC:

| Outage (UTC) | Length | Cause |
|---|---|---|
| 2026-10-20 23:21 to 10-22 23:47 | 2 d 0 h 26 m | Docker Desktop auto-update stopped Docker; nothing restarted it (recorded) |
| 2026-11-08 18:39 to 23:15 | 4 h 35 m | Not investigated; both stopped together, so the PC or its Docker |
| 2026-11-10 18:21 to 11-11 01:44 | 7 h 23 m | Not investigated, as above |
| 2026-11-11 05:44 to 09:03 | 3 h 20 m | Not investigated, as above |
| 2026-11-24 14:12 to 11-25 17:21 | 1 d 3 h 8 m | Not investigated, as above |
| 2026-12-02 15:43 to about 16:39 | about 56 m | WSL hung and Docker Desktop stopped |

A second PC outage the same day (17:39 to 17:54, C: full: Docker's disk image had reached 270 GB) is not a hole: B
on the second host recorded it.

Plus about twenty shorter holes of 30 s to 26 min. The only time one recorder covered for the other was 2026-11-23,
when A alone lost 1 h 29 m.

The October plan to move recorder B to pdl-rune-02 was written but never carried out, and Docker on pdl-rune-02 had
itself been down since 2026-11-21 (corrupt BuildKit cache). Both were fixed on 2026-12-02: B records on pdl-rune-02
(`rune-02-b`, from 17:36:54 UTC) and this PC pulls its closed segments every 5 minutes. The 17:39 to 17:54 PC outage
that afternoon is the first one the second host covered.

The owner's goals: upgrade the stream recorders without gaps; remove duplicate data as soon as possible; one full copy
on each disk; recorders on different machines with access to each other's stores; a CloudNativePG (CNPG) cluster for
the database and config, needed once there is sign-in and the app runs off this PC.

## 2. Goals, non-goals, anti-goals

Goals:

1. **No shared failure.** Any one host (its Docker, disk, OS update, power or network) can fail or be upgraded without
   a gap, as long as one other recording host keeps running.
2. **One full copy on each recording host's disk**, made of every frame any recorder caught, back to 2026-10-15
   **(decided: backfill)**.
3. **Duplicates gone quickly**: within about an hour of an hour closing, on every host.
4. **N recorders, not two.** Adding a third host (another server, a Kubernetes node, a cloud VM) is configuration.
5. **A shared catalogue and config** in Postgres (CNPG), so the web app, sign-in and analysis can run anywhere.
6. **Know about an outage within minutes**, not days.

Non-goals:

- A shared or network file system. Each recorder writes only to its own local disk.
- Re-encoding or trimming. Frames are copied as broadcast (unchanged rule).
- Real-time failover. Recorders all record all the time; nothing switches over.

Anti-goals (failure even if it works):

- A recorder that stops, stalls or slows because the network, a peer, Postgres or the web app is down.
- Deleting a frame's last copy on another host, or leaving any frame on fewer than two disks longer than necessary.
- A disk filling because cleanup waits on a host that is down.
- Silent outages.

## 3. Approaches considered

| Approach | Trade-off | Decision |
|---|---|---|
| **Peers copy each other's closed segments** and each host merges locally (extends today's `--pull`) | Builds on tested code (pull rules, `FrameMerge`, `HourMerger`); no shared storage to run; each host keeps its own full copy by construction | **(decided)** |
| Shared object storage (MinIO spread across hosts, or S3) | Natural for Kubernetes, but more infrastructure, and the store's health becomes part of every recorder's path | Not now; the segment API (4.2) can later be backed by it |
| Shared network drives (SMB, NFS) | Ties recording to the network: the same shared-failure shape that caused the gaps | Rejected |
| Recorders buffer in memory and negotiate which one writes (raised by the owner) | Frame alignment already exists (`FrameIndex` SHA-1 hashes, `FrameMerge` 8-frame anchors), so de-duplicating after the fact gives the same saving without coupling recorders live; a crash loses nothing buffered | Not pursued |

## 4. Design

### 4.1 Hosts and roles

A **recording host** runs, each as its own container or service:

- **recorder**: unchanged. Writes `data/<recorder>/<station>/master/...` on local disk. Knows nothing about peers.
- **host agent** (new; the consolidator grows into it): serves the segment API (4.2), pulls from peers, merges (4.3),
  deletes (4.4), watches health (4.7) and, in phase 3, publishes to the catalogue (4.6).

Hosts today: `home` (this PC, recorder `a`) and `rune-02` (recorder `b`). Recorder ids are unique estate-wide. A host
lists its peers by name and base URL in config.

The web app, analysis and Postgres are not on the recording path.

### 4.2 Segment API and peer sync

`home` is a Windows PC with no SSH server, so rune-02 cannot pull A the way `home` pulls B today (the pull lists remote
files with GNU `find`). The read-only HTTPS **segment API** therefore comes in phase 2, not phase 3 **(builder's
call)**:

- `GET /v1/segments?recorder=&station=&since=`: closed segments (stem, start, end, bytes, sha256), in time order.
- `GET /v1/segments/{recorder}/{station}/{yyyy}/{MM-dd}/{stem}.mp3|.json`: file, with range support.
- `GET /v1/merged?station=&since=` and `GET /v1/merged/{station}/{yyyy}/{MM-dd}/{HHmmss}.mp3|.json`: merged hours.
- `GET /v1/have?station=&since=`: which time spans this host holds in merged hours (4.4).
- Auth: a per-peer bearer token from the credential store, TLS with a certificate the peers pin. Served on the LAN
  address only. Read-only; nothing in the API writes or deletes.

Peer sync keeps every rule of today's pull (one way, never deletes, `.mp3` first and `.json` last under temp names,
time order, stop at first failure, `caughtUpToUtc` never passes a hole, never overwrite a same-named file of another
size, skip stems with a tombstone) and:

- pulls each peer's own recorder's originals into `data/<peer recorder>/...`;
- pulls a peer's **merged hour** instead when the peer has deleted the originals for it, using it as an extra merge
  input;
- replaces today's SSH pull for B once `rune-02`'s agent runs; the SSH pull stays until then.

**Backfill (decided).** Every merged hour `home` holds back to 2026-10-15 (about 60 GB; rune-02 has 603 GB free)
reaches rune-02, oldest first: through the phase 1 push if chosen, otherwise when rune-02's agent pulls in phase 2.
After that both disks hold every hour.

### 4.3 Merging as it runs

- `Eligibility.MinAge` becomes a setting, default **15 minutes** (today 24 hours).
- An hour is eligible once every recorder's segments covering it are closed here, and every reachable peer's sync
  state is past the hour's end; a peer unreachable for longer than `PeerWait` (default 2 hours) is not waited for, and
  the hour is merged from what is here and marked `partial`.
- `HourMerger` / `FrameMerge` generalise from fixed A and B to N inputs, merged hours included **(builder's call)**.
- **Re-merging a partial hour.** When a late copy arrives for a `partial` hour, the agent merges again and replaces the
  merged hour only if the new one is a strict superset (every old frame present, less missing time). This relaxes
  today's "never re-merge once originals were held against it" rule safely, because the old merged hour is itself an
  input. The replaced file is moved aside (`.replaced-<utc>`) and removed after the new one verifies.

### 4.4 Deleting duplicates

**(decided)** Straight away once safe; no 7-day hold and no manager confirmation. An original of recorder R on host H
is deleted when:

1. every one of its frames is in H's verified merged copy (today's holding check); and
2. if R is H's own recorder: **at least one other host** reports, through `/v1/have`, a merged copy holding all its
   frames, or holds the original itself **(decided)**. One host being down never blocks cleanup on another as long as
   one peer has the frames.
3. if R is a peer's recorder: nothing more (the peer keeps its own original until rule 2 holds there).

"Own recorder" is decided by the sidecar's `instance`, never the recorder folder name: `data/b` on this PC holds B
segments recorded **on this PC** (`home-b`, up to 2026-12-02 17:39) that exist nowhere else, alongside segments pulled
from the second host (`rune-02-b`). The `home-b` ones are treated as this host's own and follow rule 2.

**Batches.** Today's consolidator merges every eligible hour in a pass before it holds any. The backlog (about 1,150
hours) would then need about 57 GB of extra space at once. The agent caps a pass at `MaxHoursPerPass` (default 6) and
completes merge, copy to a peer (phase 1) and deletion for those hours before taking more, so the extra space in use
is never more than a few hours.

The original's `.json` sidecar and a tombstone stay (the pull's skip rule needs them so a deleted segment is never
copied back) **(builder's call)**. Each deletion is logged with time, checksum, bytes and the merged files that hold
its frames (`deletions.jsonl`, and the catalogue from phase 3).

**Disk guard.** Below 50 GB free, the agent alerts; it never relaxes rule 2 on its own.

### 4.4a Segments that never closed

Five segments have an `.mp3` but only a `.json.tmp` sidecar (A and B at 15:00 and 17:00 on 2026-12-02, B at 16:00
on 2026-11-03): the recorder stopped while writing the sidecar, and crash recovery does not finish a `.json.tmp`. No
reader counts them as closed, so their audio never reaches a merged hour (the gap table in section 1 counted them as
recorded, so it slightly understates the holes). The recorder's recovery is fixed to complete or rebuild the sidecar
from the `.mp3` on start (frames, bytes and times from `FrameIndex`), and a one-off repair runs over existing ones
before the first merge.

### 4.5 Analysis reads merged hours

**(decided)** Analysis (issue #111) reads `data/merged/<station>/master/...` instead of per-recorder originals, as the
main spec 3.14 already expects for re-analysis. Analysis job state is keyed by merged hour. The consolidator's
analysis gate (`WAA_ANALYSIS`) is no longer needed to protect originals and is removed. This ships with or before
phase 1, so no hour's input disappears before it can be analysed.

### 4.6 Catalogue, config and sign-in in Postgres (phase 3)

**(decided)** One Postgres instance for now (this is the development environment); CloudNativePG on Kubernetes later.
CNPG is a Kubernetes operator, so it needs a cluster; nothing below depends on CNPG, and moving later is a
dump-and-restore plus a connection string.

**Where.** Postgres 18 in Docker on the second host (pdl-rune-02), compose project `waa-db`, its own volume, port
5432 published on the LAN address only, with `pg_hba` allowing only the two hosts **(builder's call: the Linux host
is the steadier of the two; this PC's Docker Desktop failed twice on 2026-12-02)**. Roles: `waa_app` (read and write
the `waa` schema) and `waa_ro` (read only); passwords from the credential store.

**Survives the database going missing (decided).** Upgrades and reboots of either machine take Postgres away for a
while. Recorders never connect to it. Host agents carry on merging, copying and deleting from files and peers, and
queue catalogue updates in their outbox. The web app shows recordings from files (as today) and says sign-in and
catalogue features are unavailable until the database is back.

**Backups.** A nightly `pg_dump` from the second host, kept 30 days there and copied by this PC's agent into
`data/backups/`, so a copy lives on both disks. The catalogue can be rebuilt from files in any case.

**Later, on Kubernetes.** A CNPG `Cluster` of 3 instances with a `Pooler`, Barman Cloud WAL archiving to object
storage, the same roles and schema; the web app and analysis move with it.

**Schema** (`waa` schema, migrations with plain versioned SQL run by the web app at start):

| Table | Holds |
|---|---|
| `station` | id, name, stream page URL, timezone, enabled |
| `host` | id, name, base URL, token hash, last seen |
| `recorder` | id, host, station, enabled |
| `segment` | recorder, station, stem, start, end, bytes, frames, sha256, gaps (jsonb), state (present/deleted), per host seen |
| `merged_hour` | station, hour, sha256, frames per source, missing (jsonb), partial, per host present |
| `deletion` | host, recorder, stem, utc, sha256, bytes, merged hours holding it |
| `schedule_show` | station, id, title, start, end (cache of the parsed schedule) |
| `analysis_job`, `analysis_result` | per merged hour: status, transcript and detector output references |
| `app_user`, `user_role`, `user_show_grant` | Google subject, email, role (manager/presenter), presenter's shows |
| `session` | server-side sessions for the web app |
| `audit` | who did what (sign-in, download, hold, config change) |

**Rules.**

- **Recorders never talk to Postgres.** Host agents publish catalogue rows through a local outbox (append-only file,
  replayed when Postgres is back). While Postgres is down they keep working from files; the `/v1/have` API, not the
  catalogue, is what deletion relies on, so cleanup continues too.
- Files remain the source of truth for audio and sidecars; `waa-catalogue --rebuild` rescans every host's API.
- Config (stations, recorders, peers) is edited in the web app, stored in Postgres, and written by each host agent to
  a local `config/effective.json` that recorders read at start. A recorder always starts with the last good file.

**Web app.** Sign-in follows main spec 3.8 (Google OpenID Connect; managers see everything, presenters only their own
shows), with users, roles and sessions in Postgres. The web app reads audio through the hosts' segment APIs
(preferring the host with the merged hour, falling back to the other) instead of a local disk, so it can run on
either host now and on Kubernetes later. Until then the PC's web container keeps running against local files.

**Analysis** reads merged hours through the segment API too, which removes the `ReadWriteMany` requirement in
`k8s/analysis`.

### 4.7 Monitoring

- Each host agent polls every peer's `/healthz` and its own recorder. Alert (push notification first, email later)
  when: a recorder has written no frame for 2 minutes; a peer is unreachable for 15 minutes; free disk is below 50 GB;
  the Docker daemon is not active; a pull or merge has failed for 30 minutes.
- Status page shows each host, each recorder and the alerts.
- A daily coverage report from merged sidecars (the table in section 1) so holes are seen the next morning.

### 4.8 Host hardening (from the 2026-12-02 failures)

- This PC: keep Docker Desktop updates manual (UniGetUI must exclude it); start only one Docker Desktop instance;
  watch `docker_data.vhdx` (it reached 270 GB and filled C:). Longer term, move recorder A off Docker Desktop, to
  another Linux host or a Windows service.
- Linux hosts: after an unclean shutdown check `systemctl is-active docker`; a corrupt BuildKit cache stops dockerd.
- Upgrades stay one recorder at a time, only while the Status page shows every other recorder healthy.

## 5. Phases

| Phase | Delivers | Main changes |
|---|---|---|
| 0 (done 2026-12-02) | B recording on pdl-rune-02; B pulled to this PC every 5 minutes | Ops only |
| 1 | Duplicates removed on this PC hour by hour, backlog included, and every merged hour also on the second host (the backfill) | 4.4a repair; `MinAge` and `MaxHoursPerPass` settings; **push**: after merging an hour, copy the merged `.mp3` and `.json` to the second host over the SSH that already works, check its sha256 there, then delete this PC's originals for the hour (rule 4.4.2 holds: the second host has the frames); 4.5 alongside |
| 2 | Host agent with segment API on both hosts; the second host merges its own B with what it receives and deletes its duplicates; the push is replaced by peers pulling through the API; alerts | 4.1 to 4.4, 4.7 |
| 3 | Single Postgres on the second host; catalogue, config, sign-in; web app and analysis read through the API (CNPG on Kubernetes later) | 4.6 |

**Push now (decided).** This PC has no SSH server, so the second host cannot pull from it
today, but this PC can push to the second host. The push in phase 1 is a separate small tool that writes only into
the second host's `data/merged-from-home/` and verifies each file; it frees about 57 GB on this PC within days and
does the backfill at the same time. Without it, nothing can be deleted until the phase 2 agent and API exist on both
hosts. Until phase 2, the second host holds B originals plus merged hours, so it carries some duplication of its own.

Analysis is not running yet (#111), so phase 1 deleting originals costs no analysis as long as 4.5 lands before
analysis is switched on.

## 6. Left to the builder

- Exact API payloads, outbox format and migration tooling.
- The push channel for alerts.
- Pacing of the backfill and the first merges.
- Certificate issuance for the segment API.

## 7. Open, for the owner

Settled 2026-12-02: push now (section 5); one Postgres instance now, CNPG later (4.6).

1. **Later, for the CNPG move:** which Kubernetes cluster, and which object store for its backups.

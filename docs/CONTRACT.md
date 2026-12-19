# JellyPlay plugin ↔ client contract

One document for the wire protocol. Versioning rule: every breaking change bumps
`contractVersion` in `GET jellyplay/capabilities`; clients refuse contracts they
don't understand. Additive changes never bump it.

**Auth**: standard Jellyfin bearer (`Authorization: MediaBrowser Token="…"`).
Admin routes additionally require the `RequiresElevation` policy.
**Route prefix**: `jellyplay/` (exceptions noted).
**Bootstrap**: clients call `GET jellyplay/capabilities`; 404 means plugin absent —
the app stays fully functional and merely hides gated features.

## Capabilities

```
GET jellyplay/capabilities
→ 200 { contractVersion: 1, pluginVersion: "0.11.3", features: ["settings-sync", …], serverNow, deviceProfiles: ["", "desktop", "phone", "tv"], serverSimilarPipeline: true|false }
```

`serverSimilarPipeline` (additive, default false) reports whether the plugin's
similar-items scorer registered into the HOST's pipeline — Jellyfin 12+ hosts
only (the registration is reflection-guarded and a no-op on 10.11). When true,
the stock `GET /Items/{id}/Similar` returns the same scored list the
`recommendations` route serves, and clients should render one similar row, not
two.

Feature keys: `settings-sync`, `device-profiles`, `admin-defaults`, `config-backup`,
`events`, `messages`, `seerr-bridge`, `newsletter`, `ratings`, `omdb-awards`, `custom-rows`,
`seasonal-rows`, `hero`, `anime-markers`, `recommendations`, `user-ratings`, `bookmarks`,
`transcodes`, `push`, `analytics`, `arr-bridge`, `shoko`, `spoiler-guard`, `hidden-content`, `video-bookmarks`, `user-reviews`, `activity-feed`, `maintenance-mode`, `seerr-automations`, `tag-cache`, `catch-up`, `dtdd`, `wikidata-awards`, `anilist-reviews`, `translation`, `leaving-soon`, `branding`, `usage-stats`.
Keys are removed (not emptied) when the module is unconfigured (e.g. no Seerr URL/key);
`arr-bridge`/`shoko` are database-backed — they appear only once an enabled instance of
the kind exists in the plugin's server store.

## Settings sync (`settings-sync`, `device-profiles`)

Opaque per-user JSON blobs. The server never interprets values; clients own schema
versions and migrations. Profiles are device classes (`""` base, `desktop`, `phone`, `tv`).

```
GET    jellyplay/settings?profile=&cursor=&limit=   → { head, profile, settings: [{ns, key, schemaVersion, updatedAt, deviceId, value}], nextCursor? }
GET    jellyplay/settings/changed?since=SEQ&profile=&cursor=&limit=
                                                    → same shape + additive `deleted`: [{ns, key}]
POST   jellyplay/settings                           body { profile?, deviceId, writes: [{ns, key, schemaVersion, updatedAt, value, deleted?}] }
                                                    → { head, applied: [{ns, key, updatedAt, seq, deleted?}], rejected: [{ns, key, reason}] }
DELETE jellyplay/settings/{ns}?profile=             → 204 (reset namespace — tombstone batch, see below)
GET    jellyplay/settings/resolved/{profile}?       → merged: forced-defaults > profile overlay > base > suggested-defaults
                                                    + additive `modes`: { "<ns>/<key>": "unset"|"suggested"|"forced" }
POST   jellyplay/settings/profile/{profile}         → batch into a device profile (captures a restore point first)
GET    jellyplay/settings/stream                    → SSE (events: settings.changed, settings.reset)
GET    jellyplay/settings/catalog                   → { catalogSchema, settings: [{ns, key, label, description, group, valueType, defaultValue, min, max, options, optionLabels}] }
```

**Pagination** (additive, no bump): `GET settings` and `GET settings/changed`
accept `cursor` (opaque; echo `nextCursor` back verbatim) and `limit`. The
response carries `nextCursor` ONLY when more rows follow — absent means last
page. The default limit is deliberately far above any real store (10 000 rows,
clamped to 100 000), so current clients never see a second page. `deleted[]`
is never paginated (it lists whole keys). Old clients ignore all of it.

**Tombstones** (additive, no bump): a write carrying `"deleted": true` — the
flag is the canonical and ONLY tombstone form; a JSON-`null` `value` without
the flag is stored verbatim like any value (the pre-v7 behavior) — removes
the key instead of writing a value. The server appends a
`del` change-log row,
the deletion roams to every peer through the delta's additive `deleted:
[{ns, key}]` half, and stale pushes cannot resurrect the key (a put must beat
the key's latest change-log entry — put OR del — when no live row exists).
`applied[]` entries for deletes carry `deleted: true`. Reset (`DELETE
settings/{ns}`) is a tombstone batch now: the change log records one `del` row
per removed key (it is no longer wiped), so a reset reaches every peer's next
delta and `GET sync/history/{seq}/keys` lists exactly what the reset removed.
`del` rows are exempt from the change-log retention prune (only `put` rows
age out after `Sync:ChangeLogRetentionDays`, default 30): tombstones are tiny
and ARE the anti-resurrection watermark, so a stale offline put stays
rejected no matter how old the delete is.

**Clock-skew clamp**: a write whose `updatedAt` is more than 5 minutes ahead of
the server clock is rejected with reason `clock-skew` (per-write, in
`rejected[]`). Everything else stays pure client-clock LWW.

**LWW rule**: a write applies iff `updatedAt` is strictly greater than the
stored one (and than the key's latest tombstone when the row is absent). Equal
timestamps reject (`stale-write`) — deterministic, no oscillation.
Clients should stamp `updatedAt` from their own wall clock (ms).

**Quotas** (server-enforced, rejected reasons: `key-too-large`, `quota-exceeded`,
`key-limit-reached`, `stale-write`, `clock-skew`, `device-revoked`,
`ns-quota-exceeded`): 256 KB/key, 5 MB/user, 2000 keys/user by default, plus
per-namespace byte caps (`Sync:NamespaceQuotaBytes`, adjustable admin-side):
`prefs` 3 MB, `reader` 1.5 MB, `search`/`cw`/`homelayout` 64 KB. Namespaces
absent from the map are bounded only by the per-user total. A write crossing
its namespace cap rejects with `ns-quota-exceeded`. Writes from a revoked
device (see the device registry) reject with `device-revoked`.

**Catalog**: the settings catalog is GENERATED, never hand-maintained — the
client repo's `:shared:core:datastore:generateSettingsCatalog` Gradle task
walks the client's `PreferenceSpec` declarations (the same rows the stores
persist through) and writes the artifact embedded at
`src/Jellyfin.Plugin.JellyPlay/Resources/jellyplay-settings-catalog.json`.
Human-facing metadata is derived too: `label`/`description` resolve from the
client's settings-search resource strings (the same text the in-app settings
search shows), `group` carries the client's domain grouping, `optionLabels`
mirror the enum `options` with display names (the wire values stay the raw
constants), and `min`/`max` advertise audited numeric clamps (absent when the
client declares none). The client's `checkSettingsCatalog` task (wired into
`check`) fails when the committed artifact drifts from the declarations, so
keys, types, enum
vocabularies and defaults cannot silently diverge between client and plugin.
The catalog is advisory: unknown keys stay legal on the sync surface (forward
compatibility — a newer client against an older plugin), and secrets/identity
keys are structurally excluded by the generator's allowlist policy.
`catalogSchema` bumps only on breaking artifact-shape changes.

**Resolved `modes`** (additive field on the resolved response only, no bump):
the tri-state provenance per key for THIS user after the user-scope merge —
`forced` = the resolved value came from a forced default (clients should
force-lock it), `suggested` = the value was filled by a suggested default
(the user had not set the key), `unset` = the value is the user's own (base
or profile overlay), including a suggested default that lost to an existing
user value (user scope wins). Absent on plain `GET settings` / `changed`
snapshots; old clients ignore it.

**Sync protocol for clients**: on connect → `GET settings/resolved/{myProfile}`;
apply locally if newer than local copies; keep `head`. On local change → debounce
~3s → `POST settings` with changed keys (deletes ride the same batch with
`deleted: true`); on partial success (`rejected`) re-pull delta. Subscribe to
`settings/stream`; on `settings.changed` → `GET settings/changed?since=head` —
apply `settings[]` AND remove everything in `deleted[]` (a key can be absent
from `settings[]` yet tombstoned; ignoring `deleted[]` makes deletes resurrect).

**SSE streams** (both `settings/stream` and `events/stream`): after every ~15s of
quiet the server writes a comment frame `: keepalive` — EventSource ignores it,
but it resets idle proxies (nginx default 60s). Comment frames carry no `id`, so
they never disturb `Last-Event-ID` resumption.

**SSE ids & resume** (additive, no bump): every settings-stream event's `id:` is
the user's change-log head AT PUBLISH — a reconnecting client sends its last
`id` as `Last-Event-ID`, then resumes `GET settings/changed?since=<that id>`
(pulling both `settings[]` and `deleted[]`). Events-stream ids stay the hub's
monotonic sequence; `events/stream` additionally replays from a per-user
in-memory ring (last 256 events) when the request carries `Last-Event-ID` —
replayed frames arrive (in id order) before the live feed. The ring is
best-effort: events older than the window, or everything after a server
restart, is a ring MISS — the client detects nothing and must reconcile via
the inbox (fetch messages) after every reconnect anyway. Old clients that
never send `Last-Event-ID` see exactly the old behavior.

### Sync observability (additive, under `settings-sync`)

```
GET jellyplay/sync/status
    → { head, keys, bytes, quotaBytes, quotaKeys, historyRetentionDays,
        namespaces: [{ns, keys, bytes}], perDevice: [{deviceId, lastSyncAt, lastOp}] }
GET jellyplay/sync/history?since=<unix ms, optional>&limit=<default 50, max 200>
    → { entries: [{seq, ts, deviceId, op, keysApplied, keysRejected, rejects?: [{ns, key, reason}],
        fromSeq?, toSeq?}] }
GET jellyplay/sync/history/{seq}/keys?limit=<default 200, clamp 1..200>
    → { seq, op, keys: [{ns, key, updatedAt}] }  |  404 (not found / not owned)
GET jellyplay/admin/sync/overview [admin]
    → { users: [{userId, userName, keys, bytes, lastSyncAt, deviceCount}] }
GET jellyplay/admin/sync/user/{userId} [admin]
    → { userId, userName, status: <the sync/status shape above>,
        devices: [{deviceId, name, platform, appVersion, lastSeen, model?, caps?: […], revoked}] }
DELETE jellyplay/admin/sync/user/{userId}/devices/{deviceId} [admin] → 204 | 404 (user owns no such device)
GET jellyplay/admin/sync/export?userId=&format=csv|json&limit=<default 200, max 1000> [admin]
    → (json) { userId, exportedAt, history: [{seq, ts, deviceId, op, keysApplied, keysRejected,
               rejects?: [{ns, key, reason}], fromSeq?, toSeq?, keys: [{ns, key, updatedAt}]}] }
    |  (csv)  text/csv download — one row per per-key diff entry, header
              seq,ts,deviceId,op,keysApplied,keysRejected,fromSeq,toSeq,ns,key,keyUpdatedAt
              (operations without a usable diff range render as one row with empty key columns)
    |  400 {error: "unsupported-format"}
```

`status.head` is the user's current change-log seq (same cursor
`changed?since=` uses); `keys`/`bytes` are the user's live totals against the
configured quotas (256 KB/key, 5 MB/user, 2000 keys by default);
`namespaces` aggregates settings rows per namespace (all profiles folded);
`perDevice` folds the latest recorded operation per device.

`history` lists the server-recorded sync operations newest-first for the
caller's user: `push` on each accepted batch (with applied/rejected counts and
the approximate byte size of what applied), `pull` on each `changed?since=`
delta serve (`keysApplied` = returned count; full `GET settings` reads are NOT
recorded), `reset` on namespace deletes (tombstone batches), `wipe` on device
revocations (tombstone batch over the revoked device's rows). `seq` is the
history entry id; `ts` is unix ms; `rejects` lists at most the first 10
rejections per operation and is absent when nothing was rejected. History
recording is best-effort server-side and never affects the sync operation
itself.

**Per-key diff** (additive): each history entry also carries `fromSeq`/`toSeq`
(absent on rows recorded before the field existed) — the change-log range the
operation covered: a push brackets the head before/after the batch, a pull the
requested `since` cursor through the served head, and a reset/wipe the
tombstone batch it appended (non-zero-width since tombstones entered the
change log — its key list IS the list of removed keys). `GET
sync/history/{seq}/keys` returns that range's change-log rows —
`{ seq, op, keys: [{ns, key, updatedAt}] }`, newest-first, `limit` default
200 clamped 1..200 — for the caller's OWN row only (404 otherwise). Only
rows with a zero-width or missing range (pre-v7 resets, no-op operations)
return `keys: []`. Rows pruned from the change log simply don't appear in
the diff.

Retention: history entries older than `Sync:HistoryRetentionDays` (default 30)
are deleted by the daily prune task, which also reports the pruned row counts
in its log. `status.historyRetentionDays` surfaces the configured value.

### Admin drill-down, live monitor & preview (additive, elevation-gated)

Dashboard-facing glue over the same record the observability endpoints serve.

```
GET jellyplay/admin/users [admin]
    → { users: [{userId, userName}] }
GET jellyplay/admin/settings/preview?userId=&profile= [admin]
    → the resolved merge (the exact shape of GET settings/resolved/{profile},
      additive modes map included) for ANY user — pure read: nothing is
      written, no restore point and no history entry. The dashboard's
      authoring simulator (pick user + profile → merged view) rides this.
GET jellyplay/admin/stream [admin]
    → SSE (event: sync.op)
```

`sync.op` — one event per RECORDED sync operation (push / pull / reset /
wipe), broadcast to every elevated subscriber regardless of the user the
operation belongs to:

`{type: "sync.op", userId, op, deviceId, keysApplied, keysRejected, ts}`

Ids ride the hub's monotonic sequence (no per-user anchor and no replay
ring): the stream is a live view; `sync/history` + `admin/sync/export` are
the durable record. Payloads carry raw user ids — the surface is
elevation-gated. `DELETE jellyplay/admin/sync/user/{userId}/devices/{deviceId}`
is the drill-down's revoke action: identical semantics to the owner's
`DELETE jellyplay/devices/{id}` — including the caps gate (capped devices:
row flagged `revoked`, excluded from push, writes rejected, settings rows
tombstone-wiped with a recorded `wipe` operation; capless legacy devices:
plain unregister).

The dashboard page is `configurationpage?name=JellyPlaySync` (linked from the
main JellyPlay config page); its strings resolve through the same
`dashboard-strings` table.

### Restore points (additive, under `settings-sync`)

Rolling per-user snapshots of the WHOLE settings store (all profiles). One is
captured automatically before each admin defaults push (`admin-push` origin)
and before every cross-profile batch write (`profile-copy` origin); clients
can create their own (`manual`). Rolling keep-last 5 is enforced at insert;
age retention is `Sync:SnapshotRetentionDays` (default 30, daily prune).

```
GET  jellyplay/settings/snapshots                 → [{id, createdAt, origin, keys, bytes}]  (newest-first)
GET  jellyplay/settings/snapshots/{id}            → { id, createdAt, origin,
                                                       profiles: [{profile, settings: [{ns, key, schemaVersion, updatedAt, deviceId, value}]}] }
                                                  |  404 (not found / not owned / corrupt payload)
POST jellyplay/settings/snapshots                 → { id }  (manual capture)
POST jellyplay/settings/snapshots/{id}/restore    → { head, applied: […], rejected: […] }  |  404 (not owned)
```

The `{id}` read (additive, no bump) returns the snapshot's stored rows for a
restore-preview UI — grouped per profile exactly like the export bundle's
`profiles` half, values verbatim; no modes map (a snapshot stores rows only).
Pure read: nothing is written, no history entry. Owner-scoped like the
restore route — 404 when the id belongs to another user.

Restore = a diff-first tombstone pass — only the keys present now but absent
from the snapshot are tombstoned (re-tombstoning keys the re-apply would
immediately recreate is pure change-log noise) — followed by the snapshot
re-applied, server-stamped one millisecond past the NEWEST stamp any
overlapping live row carries (a client clock may run up to the skew ceiling
into the future), so the restore provably wins LWW regardless of client
clocks. It rides the ordinary batch pipeline: change log, anchored
`settings.changed` SSE and history recording all happen. `rejected` is
normally empty; entries there mean the restored value crossed a quota as-is.

### Export / import (additive, under `settings-sync`)

```
GET  jellyplay/settings/export             → { exportedAt, pluginVersion, catalogSchema, catalogSettings,
                                             profiles: [{profile, settings: [{ns, key, schemaVersion, updatedAt, deviceId, value}]}],
                                             modes: { "<profile>": { "<ns>/<key>": "forced"|"suggested"|"unset" } } }
POST jellyplay/settings/import?deviceId=      body (the same bundle shape) → { head, applied: […], rejected: […] }
```

The export is the caller's own rows for every stored profile plus the
resolved tri-state modes maps (admin defaults appear only through `modes`,
never as rows) and the settings-catalog stamp. Import re-applies the bundle
for the caller through the ordinary batch pipeline with a SERVER-NOW
timestamp — it beats anything older than now (per LWW) but never clobbers a
legitimately newer local change pushed after the import.

## Events (`events`) — SSE only

```
POST   jellyplay/devices                      body { deviceId, name, platform, appVersion, model?, caps?, push? } → 204
POST   jellyplay/devices/{deviceId}           body { name?, model? } → 204/404   (rename; null fields keep their value)
DELETE jellyplay/devices/{deviceId}           → 204/404   (caps-gated: revoke + wipe for capped devices, plain unregister for capless legacy ones — see below)
GET    jellyplay/devices                      → [rows]
GET    jellyplay/events/stream                → SSE (sends `Last-Event-ID` for ring replay)
POST   jellyplay/broadcast   [admin]          body { title, body, url? } → 202
```

**Device registry v7** (additive): registrations may self-report `model`
(informational) and `caps` (a JSON array of capability strings, overwritten on
each registration). Device rows additionally carry `model`, `caps` (the parsed
array) and `revoked`. `DELETE jellyplay/devices/{deviceId}` is CAPS-GATED. A
device that registered caps (v7 clients — the app always sends at least
`"silent-push"`) is REVOKED, not row-removed: the row survives flagged
`revoked: true`, is excluded from every push fan-out, re-registering it is
rejected (`400 {error: "device-revoked"}`), and — crucially — every settings
row that device wrote is tombstone-wiped (one recorded `wipe` operation, one
anchored `settings.changed` event) so its keys cannot linger on other
devices; revocation is irreversible for these devices only. A device that
NEVER registered caps (a legacy pre-v7 client) gets the OLD semantics
instead — a plain unregister: the row (and its push registration) is removed,
no revoked flag, no wipe, and re-registering the same deviceId later
succeeds. Legacy clients call DELETE as their routine push-detach
(distributor loss) and re-register with the same stable deviceId — revoking
there would brick them. A `400 {error: "device-revoked"}` is also returned by
registration of a revoked id; settings writes carrying a revoked deviceId
reject per-write with reason `device-revoked`.

The optional `push` registration block is documented under [Push](#push-push--plugin-side-push-notifications).

SSE event names + payloads (JSON):
- `new-media`: `{type, itemId, seriesId?, seasonIndex?, title, episodeCount, libraryId?, ts}` (episodes grouped per season window). Delivery respects the server's new-media audience setting: `admins` reaches only admin SSE subscribers, `all` (default) reaches every subscriber.
- `broadcast`: `{type, title, body, url?, ts}` (admin broadcasts and Seerr webhook activity)
- `session-started` / `playback-started` / `user-locked-out`: `{type, username, ts}`

## Push (`push`) — plugin-side push notifications

The plugin is the push server: when `Push:Enabled` is set in the plugin
configuration, new-media / broadcast / message events are ALSO fanned out to
device-registered ntfy and generic UnifiedPush HTTP endpoints, and — when FCM
is configured — through Google FCM for devices registered with the `fcm` kind
(Play-Store client builds; UnifiedPush/ntfy remain the self-hosted default
and need no third-party service). Push is **fire-and-forget with no delivery
guarantee and no retry** (per-endpoint 10s budget, failures logged
server-side only) — SSE remains the reliable in-session channel. The `push`
feature key is only advertised when the module is enabled.

**FCM transport** (`fcm` kind) prerequisites: `Push:FcmProjectId` (the
Firebase project id) and `Push:FcmServiceAccountJson` (the RAW Firebase
service-account key JSON, pasted in full; the service account must hold a
Firebase Cloud Messaging admin role). The plugin authenticates to FCM with an
OAuth2 JWT-bearer grant on that key and caches the access token until five
minutes before expiry. The service-account JSON is a server-held secret: it
never appears in any log or API response — the admin overview reports only a
boolean `fcmConfigured`. FCM delivery additionally requires a client build
with the Firebase SDK; the device's endpoint is its FCM registration token.

**Registration** (additive on the device registry):

```
POST jellyplay/devices   body { deviceId?, name, platform, appVersion, model?, caps?: ["silent-push", …], push?: { kind: "generic"|"ntfy"|"fcm", endpoint } | null }
                         → 204 | 400 {error: "deviceId-required"} | 400 {error: "invalid-push-registration"}
                         | 400 {error: "push-kind-unavailable"} (kind "fcm" but FCM not configured)
                         | 400 {error: "device-revoked"} (registry v7: the device was revoked)
POST jellyplay/devices/{deviceId}   body { name?, model? } → 204/404   (rename; null fields keep their value)
DELETE jellyplay/devices/{deviceId}                    → 204/404 (caps-gated revoke + wipe / plain unregister — see the Events section)
GET    jellyplay/devices                               → [{deviceId, userId, name, platform, appVersion, lastSeen, model?, caps?: […], revoked, push?: {kind, endpoint}}]
```

- `push` present with a valid `kind` ("generic" | "ntfy" | "fcm") and a
  non-blank `endpoint` (the full publish URL; for `fcm` the FCM registration
  token) → validated and **overwritten**; re-POSTing the same `deviceId`
  re-registers idempotently (distributors may rotate endpoints). POSTing
  without a `push` block preserves any existing registration. An explicit
  JSON `null` (`"push": null`) **detaches**: the push registration is
  cleared server-side while the device row survives (the client's
  toggle-off / distributor-revoked path — unlike DELETE, which revokes
  capped v7 devices instead of removing the row; capless legacy devices are
  plain-unregistered). Invalid kind or
  blank endpoint → 400 `invalid-push-registration`; kind `fcm` while FCM is
  unconfigured → 400 `push-kind-unavailable`; a revoked deviceId → 400
  `device-revoked` (a revoked device cannot reinstate itself).
- `model` and `caps` (registry v7, additive): self-reported hardware model
  and capability strings, overwritten on each registration. `caps` is what
  gates the silent `sync-nudge` push (below). A device can update them any
  time by re-POSTing.
- `GET jellyplay/devices` returns only the requesting user's own devices, and
  the `push` block (containing the secret endpoint URL) is included **only**
  there — never echoed for another user in any non-admin surface. The field is
  omitted when the device has no push registration. Revoked devices remain
  listed with `revoked: true`.

**Dispatch audiences** (identical to the SSE events they mirror):

- `new-media` → the server's new-media audience: `admins` reaches only admin
  users' devices, `all` (default) reaches every user's devices.
- `broadcast` (admin broadcast, incl. Seerr-driven activity) → every user.
- `message` (on message **creation** only; edits do not re-push) → the
  message's audience (`all` → every user, `admins` → admins, `users` → the
  explicit user ids).
- `sync-nudge` (registry v7, silent) → delivered ONLY to devices whose
  registered `caps` include `"silent-push"`, and only for users with no live
  settings-stream SSE subscriber (the push is the "you're not connected"
  trigger to flush the sync queue). The cap gate protects old clients: a
  client that never advertised `silent-push` never receives `sync-nudge`, so
  unknown kinds can never surface as a visible notification.
  The SSE gate is a per-USER approximation of "not connected" (per-device
  gating needs device-tagged subscriptions, deferred): one live
  settings-stream subscriber — say the user's desktop — silences nudges to
  that user's OTHER, offline devices. `sync-nudge` is best-effort anyway; a
  missed nudge only delays the flush, which the SSE stream
  (`settings.changed` after reconnect), the periodic pull or the client's
  next focus-triggered flush still drains.

Not pushed as notifications: session/playback/lockout events.

**Per-device payloads** (both `Content-Type: application/json`, `POST`):

- `generic` — body `{"title": …, "body": …, "kind": "new-media"|"broadcast"|"message"|"sync-nudge", "itemId": …?}`
  (`itemId` present only when set).
- `ntfy` — endpoint is the full publish URL (e.g. `https://ntfy.sh/mytopic`);
  body is the ntfy JSON publish format with the topic extracted from the last
  URL path segment:
  `{"topic": …, "title": …, "message": …, "tags": ["jellyplay"], "priority": "default", "headers": {"X-JellyPlay-Kind": …, "X-JellyPlay-ItemId": …?}}`
  (machine fields ride ntfy ≥ 2.x's per-message `headers` map; `X-JellyPlay-ItemId`
  only when set).
- `fcm` — endpoint is the FCM registration token; the plugin POSTs
  `https://fcm.googleapis.com/v1/projects/{FcmProjectId}/messages:send` with
  `Authorization: Bearer <OAuth2 access token>` and body
  `{"message": {"token": <registration token>, "notification": {"title": …, "body": …}, "data": {"kind": …, "itemId": …?}, "android": {"priority": "NORMAL"}}}`
  (`data` values are always strings; `itemId` only when set; the silent
  `sync-nudge` kind ships DATA-ONLY — the `notification` block is omitted).
  When FCM is unconfigured (or the token cannot be minted) `fcm` devices are
  skipped with a server-side Debug log.

**Admin overview**:

```
GET jellyplay/admin/push/overview [admin]
    → { enabled, fcmConfigured, devices: [{deviceId, userName, deviceName, kind, endpointHost, registeredAt}] }
```

`endpointHost` is the endpoint's host only — never scheme, port or path (the
ntfy topic is a secret too; `fcm` rows surface an empty host — the endpoint
is a registration token, not a URL). `userName` resolves via the host's user
manager (raw id fallback); `registeredAt` is the device's first-registration
time (unix ms; pre-existing rows surface their last-seen time).

## Messages (`messages`)

```
GET    jellyplay/messages                     → { messages: [{id, title, body, color, linkUrl, linkLabel, startsAt?, endsAt?, order, createdAt, read}] }
POST   jellyplay/messages/{id}/read           → 204
GET    jellyplay/admin/messages    [admin]    → { messages: [...] } (raw rows)
POST   jellyplay/admin/messages    [admin]    body { id?, title, body, color, linkUrl?, linkLabel?, audience {type: all|admins|users, userIds[]}, startsAt?, endsAt?, orderIndex }
DELETE jellyplay/admin/messages/{id} [admin]  → 204/404
```

Audience `users` matches by Jellyfin user id (string). Window: message visible
while `now ∈ [startsAt, endsAt]` (nulls open-ended).

## Seerr bridge (`seerr-bridge`)

```
POST   jellyplay/seerr/login                  body { authType: password|quickconnect, username?, password?, quickConnectSecret? } → 200 | 401 {error}
GET    jellyplay/seerr/status                 → { configured, serverUrl?, linked, createdAt? }
GET    jellyplay/seerr/validate               → { valid } — a real validation: GET {seerr}/api/v1/auth/me is issued with the stored session cookie; any 2xx is valid, 401/403/transport failure/expiry is not (60s server-side cache per user)
DELETE jellyplay/seerr/logout                 → 204/404
ANY    jellyplay/seerr/{**path}               → proxy to {seerr}/api/v1/{path} with the user's stored session (401 {seerr-not-linked} when unlinked)
GET    jellyplay/seerr/radarr/calendar        → proxied calendar (non-admin friendly)
GET    jellyplay/seerr/sonarr/calendar
POST   jellyplay/seerr/webhook   [anon]       inbound Seerr webhook; requires header X-JellyPlay-Webhook-Secret → 200 | 400 (bad JSON) | 401 (bad/missing secret, constant-time compared) | 429 {error: "rate-limited"} (30/min per remote client; rate-limit identity is the remote IP, or the X-Forwarded-For first hop only when the server's TrustProxyHeaders flag is set)
GET    jellyplay/seerr/webhookInfo [admin]    → { autoProvision, secretConfigured, webhookPath, baseUrl, baseUrlSource: "config"|"request" } — baseUrl is the effective externally reachable Jellyfin address (configured value, else derived from the calling request; "request" derivation is informational until persisted via reprovision)
POST   jellyplay/seerr/reprovision [admin]    → { provisioned, baseUrl, baseUrlSource: "request" } | 502 — re-registers the webhook into Seerr using the base URL derived from the incoming request (reverse-proxy path base included) and persists it into config so startup auto-provision works afterwards
```

Startup auto-provision runs only when the base URL is configured; otherwise it
is skipped with a warning (no blind localhost attempts). The Seerr API key
never leaves the server. Client direct-connection mode remains
the fallback when the capability is absent.

## *arr bridge & Shoko (`arr-bridge`, `shoko`)

Encrypted Sonarr/Radarr/Bazarr/Shoko server configs + per-instance path mappings
live in the plugin database (schema v10); API keys are SecretBox-encrypted at
rest and decrypted only inside the proxy. Clients prefer the bridge when the
capability is present and fall back to their direct connections when it is not.

```
GET    jellyplay/arr/servers                          → { servers: [{ id, kind, name, baseUrl, enabled, hasApiKey }] } — key-free, any authenticated client
POST   jellyplay/arr/servers            [admin]       body { id?, kind: sonarr|radarr|bazarr|shoko, name, baseUrl, apiKey?, enabled? } → { id } | 400 {error} — blank apiKey on update keeps the stored key
DELETE jellyplay/arr/servers/{id}       [admin]       → 204/404 (deletes the server's path mappings too)
GET    jellyplay/arr/servers/{id}/status [admin]      → { id, reachable, statusCode? } — one probe GET against the instance's status route; any HTTP response counts reachable
GET    jellyplay/arr/pathMappings?serverId=           → { mappings: [{ id, serverId, jellyfinPath, arrPath }] }
POST   jellyplay/arr/pathMappings       [admin]       body { id?, serverId, jellyfinPath, arrPath } → { id } | 400 {error}
DELETE jellyplay/arr/pathMappings/{id}  [admin]       → 204/404
ANY    jellyplay/arr/{}/{**path}                      → proxy to {server}/api/v3/{path} (sonarr/radarr, X-Api-Key) or {server}/api/{path} (bazarr, X-Api-Key); 503 {error: "arr-not-configured"} for unknown/disabled ids
ANY    jellyplay/shoko/{}/{**path}                    → proxy to {server}/api/v3/{path} (apikey header); 503 {error: "arr-not-configured"} for unknown/disabled/non-shoko ids
```

## Spoiler Guard (`spoiler-guard`)

Per-user protections for unwatched Series/Movies/Collections live in the plugin
database (schema v11: `spoiler_guard`, `spoiler_guard_pending`,
`spoiler_guard_overrides`). While the module is enabled, a startup-filter
middleware shapes GET payloads outside `jellyplay/` for the calling user:
protected unplayed items lose spoiler fields (episode/season titles become
positional placeholders, overviews read "Spoiler Guard activated", ratings,
air dates, cast and taglines clear, chapter names stay hidden until playback
position passes them, stream titles degrade to the stream type) and artwork
is blurred (radius 5–100) or stock-substituted per config. Clients enforce
the same policy locally for surfaces the middleware cannot reach (Seerr
cards, offline rows) and degrade to no-op when the key is absent.

Pending pre-arms are Seerr-side intents keyed by provider id
(`tmdb:{id}`/`tvdb:{id}`), capped at 500/user (oldest evicted), auto-promoting
when the item arrives (library-add hook + the daily "spoiler guard apply"
task). Auto-enable triggers (admin config): S1E1 playback start with zero
played episodes, library adds (per-kind/library scope), and the apply task's
existing-titles sweep. Category overrides reveal individual field families
per user; `advancedNextEpisode` reveals just the next unwatched episode.

```
GET    jellyplay/spoiler/guard                  → { guard: [{ itemId, kind: series|movie|collection, tmdbId?, tvdbId?, enabled, createdAt, updatedAt }] } — caller's rows, enabled and disabled
POST   jellyplay/spoiler/guard                  body { itemId, kind, tmdbId?, tvdbId?, enabled? } → { entry } | 400 {error: "invalid-protection"} — upsert; consumes matching pending pre-arms
DELETE jellyplay/spoiler/guard/{itemId}         → 204/404
GET    jellyplay/spoiler/pending                → { pending: [{ providerKey, mediaType, title?, createdAt }] } — oldest first
POST   jellyplay/spoiler/pending                body { mediaType, tmdbId?, tvdbId?, title? } → { pending } | 400 {error: "missing-provider-id"} — 500/user cap, oldest evicted
DELETE jellyplay/spoiler/pending/{providerKey}  → 204/404 — providerKey is "tmdb:{id}" or "tvdb:{id}"
GET    jellyplay/spoiler/overrides              → { overrides: [{ category, reveal, updatedAt }], advancedMode }
POST   jellyplay/spoiler/overrides              body { category, reveal } → { overrides, advancedMode } | 400 {error: "unknown-category"} — categories: descriptions, episodeTitles, seasonTitles, chapterTitles, cast, ratings, airDates, tags, reviews, seekPreviews, seasonPosters, advancedNextEpisode
```

## Hidden Content (`hidden-content`)

Per-user suppressions live in the plugin database (schema v12:
`hidden_content`). Target types: `movie|series|season|episode|person|
collection|library|playlist|item` (`item` = migrated ids whose type was
never recorded). Scopes: `global` (every surface), `continuewatching`,
`nextup`, `home`. While enabled, a startup-filter middleware shapes GET
JSON outside `jellyplay/` for the calling user: hidden items drop from
item arrays (root arrays and `Items` query results, `TotalRecordCount`
decremented) and hidden people drop from cast lists. Surface scope folds
from the path — Resume → `continuewatching`, NextUp → `nextup`,
Upcoming/Latest/Suggestions → `home`, everything else `global` (Library,
SearchHints included). Starting playback of an item clears its
`continuewatching` row only. Clients mirror the list locally for offline
surfaces and degrade to no-op when the key is absent.

```
GET    jellyplay/hidden?scope=                       → { hidden: [{ itemId, targetType, scope, seriesId?, createdAt }] } — caller's rows
POST   jellyplay/hidden                              body { itemId, targetType, scope?, seriesId? } → { entry } | 400 {error: "invalid-hidden-entry"} — scope defaults to global
DELETE jellyplay/hidden/{itemId}?scope=              → 204/404 — absent scope lifts every scope for the item
POST   jellyplay/hidden/clear                        body { scope? } → { cleared } — absent scope clears everything
GET    jellyplay/hidden/admin/{userId}?scope= [admin] → { hidden: [...] } — another account's rows
POST   jellyplay/hidden/admin/{userId}      [admin]  body { itemId, targetType, scope?, seriesId? } → { entry } | 400 — hide for another account
DELETE jellyplay/hidden/admin/{userId}/{itemId}?scope= [admin] → 204/404
POST   jellyplay/hidden/admin/{userId}/clear [admin] body { scope? } → { cleared }
```

## Video Bookmarks (`video-bookmarks`)

Timestamped playback pins per item live in the plugin database (schema v13:
`video_bookmarks`), deliberately separate from the book-reader `bookmarks`
store. Each row carries provider ids + season/episode coordinates so a pin
survives a library replacement: reads for an item resolve exact item-id
matches (`matchKind: "exact"`) plus provider fallbacks (`"provider"`,
narrowed by season/episode when both sides carry them) — clients color the
two pin kinds differently. Labels cap at 100 chars. Merge-duplicates keeps
the earliest-created row; batch offset shifts selected pins (or every pin
of one item) by a tick delta for re-encoded files; relink re-points an
orphaned pin at its replacement item. Clients mirror locally for offline
playback and degrade to no-op when the key is absent.

```
GET    jellyplay/video-bookmarks?itemId=&tmdbId=&tvdbId=&season=&episode= → { bookmarks: [{ id, itemId, timestampTicks, label, tmdbId?, tvdbId?, seasonNumber?, episodeNumber?, matchKind, createdAt, updatedAt }] } — with itemId: exact + provider-fallback resolved; without: every bookmark the caller owns
POST   jellyplay/video-bookmarks                  body { id?, itemId, timestampTicks, label, tmdbId?, tvdbId?, seasonNumber?, episodeNumber? } → { entry } | 400 {error: "invalid-video-bookmark"}
DELETE jellyplay/video-bookmarks/{id}             → 204/404
POST   jellyplay/video-bookmarks/merge            body { ids: [...] } → { entry } | 404 — earliest-created survives
POST   jellyplay/video-bookmarks/offset           body { ids?, itemId?, deltaTicks } → { bookmarks: [...] } — ids empty + itemId set shifts that item's pins
POST   jellyplay/video-bookmarks/{id}/relink      body { itemId, tmdbId?, tvdbId? } → { entry } | 400/404
```

## Household Reviews & Activity Feed (`user-reviews`, `activity-feed`)

Shared reviews and a household sighting log live in the plugin database
(schema v14: `user_reviews`, `activity_feed`). One review per (user, item):
rating 1.0–5.0 in 0.5 steps and/or body ≤ 2,000 chars; reviews from
disabled/deleted authors hide from other viewers when configured, and the
optional ×2 mirror writes the author's Jellyfin rating (0–10). The feed
records watched sightings (playback stop at ≥5% runtime), favorites
(user-data saves carrying IsFavorite, de-duped hourly), and review writes;
non-admin viewers see only their own rows when `ActivityFeedOwnOnlyForNonAdmins`
is on. Rows prune to the newest 5,000.

```
GET    jellyplay/reviews?itemId=              → { reviews: [{ id, userId, userName, itemId, rating?, body, createdAt, updatedAt }], householdAverage? } — householdAverage is the visible mean ×2 (/10), null when unrated
POST   jellyplay/reviews                      body { itemId, rating?, body? } → { entry } | 400 {error: "invalid-review"}
DELETE jellyplay/reviews/{id}                 → 204/404 — the author's own review
DELETE jellyplay/reviews/admin/{id} [admin]   → 204/404 — any author's review
GET    jellyplay/activity?limit=&since=       → { activity: [{ id, userId, userName, itemId, itemName, kind: watched|favorited|reviewed, detail?, ts }] } — viewer-filtered, newest first, limit capped at 200
```

## Maintenance Mode (`maintenance-mode`)

Manual and daily-scheduled maintenance windows live in the plugin database
(schema v15: `maintenance_state` + the crash-safe `maintenance_lock_journal`).
While a window is active, targeted non-admin accounts lock per `lockMode`
(`accounts` = IsDisabled, `remote` = EnableRemoteAccess off, `both`) —
admins never lock. Each target's pre-lock policy facts journal BEFORE its
lock lands; unlocking (window end, clear, or startup recovery after a
crash) restores exactly those facts and consumes the rows. A 30s scheduler
tick opens/closes windows on time (daily windows are local wall-clock
minute ranges and may cross midnight); transitions broadcast
`maintenance` on the events stream, and non-admin playback starts during a
window get a `maintenance-reminder` at most once per 15 minutes. Message
templates render `{countdown}` (human remaining span) and `{ends_at}`
(local timestamp).

```
GET    jellyplay/maintenance/public                → { active, message, endsAt?, mode } — anonymous (login screen)
GET    jellyplay/maintenance                       → { state: { active, mode, message, endsAt?, dailyStartMinute?, dailyEndMinute?, lockMode?, lockedCount } }
POST   jellyplay/maintenance            [admin]    body { enabled, mode: manual|daily, message?, endsAt?, dailyStartMinute?, dailyEndMinute?, lockMode?: accounts|remote|both, userIds? } → { state } | 400 {error: "invalid-maintenance-window"} — empty userIds = all non-admins
POST   jellyplay/maintenance/clear      [admin]    → { state } — disables the window and restores every journaled account
```

## Seerr Automations, Arr Progress & Import Pickup (`seerr-automations`, `arr-bridge`)

Server-side automations (off by default) ride the configured Seerr session
per user: auto season requests near a finale, auto next-collection-movie
requests after a watched threshold, auto removal of fully-watched
requests, bidirectional watchlist sync (retention table, schema v16;
removal policies jellyfin/seerr/both/never), debounced recently-added
scans on library adds, and Jellyfin→Seerr user import with a permission
audit. Queue progress is read live from the bridged Sonarr/Radarr queues
(10s memo) keyed by provider id, and a 15s poller turns fresh
downloadFolderImported history into library validation + `arr-arrival`
SSE broadcasts (`{key, kind, jellyfinItemId, ts}`) naming the Jellyfin
successor so clients refresh/redirect in place.

```
GET    jellyplay/arr/progress?keys=tmdb:1,tvdb:2   → { progress: [{ key, fraction, state, kind }] } — only keys currently downloading/importing appear
GET    jellyplay/seerrautomation/audit    [admin]  → { audit: [{ jellyfinUserId, jellyfinUsername, jellyfinIsAdmin, hasSeerrAccount, seerrUsername?, seerrPermissions?, mismatch }] }
POST   jellyplay/seerrautomation/import-users [admin] → { created } — creates Seerr accounts for Jellyfin users missing one (blocked ids skipped)
POST   jellyplay/seerrautomation/sync-watchlist [admin] → { added, removed } — runs one sync pass for every Jellyfin user
```

## Extended Media Tags (`tag-cache`)

One precomputed payload per library item (schema v17: `tag_cache`,
`tag_look_overrides`, `matroska_language_cache`) covering all ten tag
groups: quality (resolution/source/edition/codecs/HDR/audio TRaSH rank/
runtime/aspect/fps/bitrate incl. the series aggregation policy),
genre, language (audio/subtitle/SDH + partial-series coverage), age
rating, named ratings (community/critic/MDBList native scales), awards,
status (priority tiers with raw dates), logos (studios), custom rules
(≤20, genre/tag/library matchers) and people tags on Person items.
Series/season quality aggregates episodes per `MediaTags.SeriesAggregation`
(representative|latest|best|shared|mixed). The feed is incremental:
`since` is the revision cursor (unix-ms build stamp), a
`filterRevision` mismatch (aggregation/min-resolution/rules changed)
forces a full snapshot, `knownStrip` carries the client's spoiler-strip
digest (`stripDigest` in the response names the server's strip config for
the viewer), and `facets=1` adds resolution/source/status counts.
Per-user spoiler stripping drops ratings/awards and language+naming
facts for protected items unless the user revealed those categories.
Admin look overrides pin a client look payload per item or whole series
(≤500 keys). A daily rebuild task plus a library-change monitor keep
entries fresh; `POST tag-cache/rebuild` forces a full pass.

```
GET    jellyplay/tag-cache/{userId}?since=&filterRevision=&knownStrip=&facets=&limit= → { entries: [tagEntry…], filterRevision, stripDigest, knownStripMatches, full, headRevision, facets? } | 403 {error: "tag-cache-user-mismatch"} — caller or admin only
GET    jellyplay/tag-cache/item/{itemId}     → { entry } | 404 — cached or built on demand (Person items included)
GET    jellyplay/tag-cache/look-overrides    [admin] → { overrides: [{ itemId, scope, lookJson, updatedAt, updatedBy }] }
PUT    jellyplay/tag-cache/look-overrides    [admin] body { itemId, scope: item|series, lookJson } → { entry } | 400 {error: "invalid-look-override"}
DELETE jellyplay/tag-cache/look-overrides/{itemId}?scope= [admin] → 204/404
POST   jellyplay/tag-cache/rebuild           [admin] → { built }
```

## Catch Up (`catch-up`)

Rotating deck-action log (schema v18: `catchup_log`, retained newest
`CatchUp.LogRetentionRows`). Clients record watched/dismissed/watchlisted
swipes; Undo deletes the caller's newest row so the Admin Summary always
reflects net actions. The caller's dismissed set feeds the deck sampler's
exclusion list. Wave 4.3 companions documented below as they land:
`dtdd`, `wikidata-awards`, `anilist-reviews`, `translation`, `leaving-soon`.

```
POST   jellyplay/catchup                      body { itemId, action, itemName? } → 204 | 400 {error: "invalid-catchup-action"}
POST   jellyplay/catchup/undo                 → 204/404 — deletes caller's newest row
GET    jellyplay/catchup/dismissed            → { itemIds: [string] }
GET    jellyplay/catchup/feed?userId=&action=&search=&since=&limit= → { entries: [{ id, userId, userName, itemId, itemName, action, ts }] } — admins see all (filters apply), others own rows only
GET    jellyplay/catchup/summary    [admin]   → { summary: { users: [{ userId, userName, watched, dismissed, watchlisted }], topWatched: [{ itemId, title, count }], topDismissed: [...], topWatchlisted: [...] } }
```

## DoesTheDogDie Content Warnings (`dtdd`)

Server-cached community trigger votes (schema v19: `dtdd_cache` +
`dtdd_catalog`): found hits live 30d, confirmed misses 14d, unconfirmed
retries hourly, and lookups pause when the monthly budget would fall to
`Dtdd.MonthlyReserve`. Clients render severity chips (red ≥90%, orange
75–89%, yellow 50–74%) plus green "not reported" chips for the user's
tracked triggers.

```
GET    jellyplay/dtdd/warnings?mediaType=&tmdbId= → { warnings: { mediaType, tmdbId, found, confirmed, name?, topics: [{ id, name, yes, no, yesPercent }] } }
GET    jellyplay/dtdd/catalog                      → { topics: [{ id, name, category, group }] }
GET    jellyplay/dtdd/usage                [admin] → { usage: { remainingMonth?, limitMonth?, pausedUntilUnixMs? } }
```

## Wikidata Awards & Chart Ribbons (`wikidata-awards`)

Cached SPARQL award claims (schema v20: `wikidata_awards_cache`, 30d hits /
7d misses): title awards fold direct claims UNION person claims qualified
"for work"; person awards carry their works. Ribbons merge RT Certified
Fresh (MDBList tomatoes `certified` flag, cache-only) and the Letterboxd
Top 250 rank (ranked MDBList list, `Wikidata.LetterboxdListId`) — and the
same ribbons enrich the tag-cache Awards group.

```
GET    jellyplay/wikidata/awards?mediaType=&tmdbId= → { awards: { cacheKey, found, awards: [{ award, result, year?, recipients[], works[] }] } }
GET    jellyplay/wikidata/person-awards?tmdbId=     → { awards: { cacheKey, found, awards: [...] } }
GET    jellyplay/wikidata/ribbons?mediaType=&tmdbId=&imdbId= → { ribbons: { certifiedFresh, letterboxdRank? } }
```

## AniList Reviews & Translation (`anilist-reviews`, `translation`)

Top-10 AniList reviews (GraphQL, in-memory 7d/1d cache) with bodies
sanitized server-side (spoiler blocks masked, markdown/HTML stripped).
Translation proxies the admin-configured LibreTranslate instance
(`ReviewsExtra.LibreTranslateUrl`, never hardcoded) with a SQLite cache
(schema v21: `translation_cache`, keyed by target+text hash, pruned
weekly past 30d by `ClearTranslationCacheTask`); requests chunk
paragraph-wise and preserve blank-line structure.

```
GET    jellyplay/anilist/reviews?anilistId= → { reviews: { siteUrl?, reviews: [{ author?, authorUrl?, summary?, body, score?, rating, ratingAmount, createdAt?, url? }] } }
POST   jellyplay/translation                body { text, target } → { result: { translated, target } } | 400 {error: "translation-unconfigured"|"translation-failed"}
GET    jellyplay/translation/languages      → { languages: [string] }
```

## Leaving Soon (`leaving-soon`)

Maintainerr + Reclaimerr removal watch (schema v22: `leaving_soon_entries`).
`RefreshLeavingSoonTagsTask` (daily) re-snapshots dated removals —
Maintainerr delete times computed as addDate + `deleteAfterDays`,
Reclaimerr from its `/api/v1/leaving-soon` feed — resolves Jellyfin ids,
and patches the tag-cache Leaving fact per item (status tier 1 on
posters). Actions address the governing provider (collection/candidate):
Maintainerr keep = remove-from-collection, postpone = `/postpone`;
Reclaimerr keep = protect/cancel-schedule, postpone = postpone/reschedule,
user removal requests ride the trusted-proxy header when configured.

```
GET    jellyplay/leaving-soon                → { entries: [{ itemKey, jellyfinItemId?, title, leavesAt, providerKey, sizeBytes }], totalReclaimableBytes }
POST   jellyplay/leaving-soon/refresh        → { count }
POST   jellyplay/leaving-soon/keep           body { jellyfinItemId } → 204/404
POST   jellyplay/leaving-soon/postpone       body { jellyfinItemId, days? } → 204 | 400 {error: "invalid-postpone-days"} | 404
POST   jellyplay/leaving-soon/mark           body { jellyfinItemId } → 204/404 (Maintainerr manual collection)
POST   jellyplay/leaving-soon/request-removal body { jellyfinItemId, reason? } → 204/404 (Reclaimerr user request)
```

## Server Ops: Branding, Cache Epoch, What's New, Usage (`branding`, `usage-stats`)

Schema v23 ops state: the branding singleton, the cache-invalidation
epoch, and daily usage counters. Branding assets are proxied same-origin
at `/jellyplay/branding/assets/{logo|splash|banner}` by a startup-filter
middleware. `POST admin/cache/invalidate` bumps the epoch and broadcasts
`cache-invalidated {epoch}` on the events stream; clients compare
`GET cache/epoch` at connect and wipe on mismatch. Usage counters are
opt-in (`UsageStats.Enabled`); the preview is always local and the daily
send task posts only to the admin-configured `UsageStats.EndpointUrl`.

```
GET    jellyplay/branding                        → { branding: { enabled, logoUrl?, splashUrl?, bannerUrl?, serverName? } }
GET    jellyplay/branding/public                 → { branding: {...} } (anonymous — login screen)
PUT    jellyplay/branding                [admin] body { enabled, logoUrl?, splashUrl?, bannerUrl?, serverName? } → { branding }
GET    jellyplay/sessions/active                 → { sessions: [{ userId?, userName?, deviceName?, clientName?, itemId?, itemName?, mediaType?, playMethod?, transcodeReasons[], progressPercent?, isPaused, remoteEndPoint? }] } — remoteEndPoint redacted (null) for non-admins
GET    jellyplay/cache/epoch                     → { epoch }
POST   jellyplay/admin/cache/invalidate  [admin] → { epoch } (+ SSE cache-invalidated broadcast)
GET    jellyplay/admin/whatsnew          [admin] → { entries: [{ id, title, settingKey?, routeKind, version }] }
GET    jellyplay/admin/usage/preview     [admin] → { preview: { events: [{ eventName, day, count }], generatedAt, payloadJson } }
POST   jellyplay/admin/usage/send        [admin] → { sent }
POST   jellyplay/usage/event                     body { name } → 204 (opt-in counters)
```

## Newsletter (`newsletter`) — root-level routes (pre-existing client stubs)

```
POST /newsletter/send  [admin]   → 204 | 400 { error: "smtp-unconfigured" } — weekly digest from last 7 days
POST /newsletter/test  [admin]   → 204 | 400 { error: "smtp-unconfigured" }
```

## Ratings (`ratings`)

```
GET jellyplay/mdblist/ratings?imdbId=      → { imdbId, ratings: [{source, score?, votes?, url?}] } | 404
GET jellyplay/mdblist/keyInfo  [admin]     → served VERBATIM: this endpoint intentionally proxies the upstream MDBList body through as-is (raw `Content`, not the plugin's camelCase gate)
POST jellyplay/mdblist/clearCache?imdbId=  [admin] → 204
GET jellyplay/tmdb/seasonRatings?tmdbId=&seasonNumber=  → { season, episodes: {"<n>": {tmdbScore, tmdbVotes, entries[]}} }
GET jellyplay/tmdb/nextEpisode?tmdbId=     → { name?, airDate? }
GET jellyplay/imdb/charts                  → { chart: "top250", entries: [{rank, title, year?, imdbId?, rating?}], fetchedAt }
```

MDBList multi-scale + sync (Wave 4.2, scheduled tasks only — no new
routes): `MdblistRatingsFetchTask` warms the per-IMDb cache for library
titles and stops spending once the account's remaining quota would fall to
`Ratings.MdblistFetchReserveRequests` (read live from the MDBList user
endpoint, which does not itself count against quota). `MdblistRatingsSyncTask`
then copies cached scores into Jellyfin's `CommunityRating` (0–10) and
`CriticRating` (0–100) from the configured primary/fallback sources
(`MdblistCommunitySource`/`MdblistCriticSource`, source aliases folded —
tomatoes ≡ rottentomatoes ≡ rtcritics, Roger Ebert on its native /4 scale);
by default it only fills empty fields, and `MdblistSyncOverwriteExisting`
turns it into a full mirror. Sync is off unless `MdblistSyncEnabled`.
Clients render the native-scale values through their own per-source scale
preferences (`media_tag_config`). Two further daily tasks mirror metadata
tags the clients render as clickable synced-tag chips:
`ArrTagsSyncTask` (`TagSync.ArrTagsEnabled`, default off) writes
`JE Arr Tag: <label>` from bridged Sonarr/Radarr tag lists (tvdb/tmdb
matched, stale synced tags cleaned when `ArrTagsClearOld`), and
`AudioLanguageTagsSyncTask` (`TagSync.AudioLanguageTagsEnabled`, default
off) writes `JE Language: <name>` from the tag-cache audio languages.

## OMDb awards (`omdb-awards`)

```
GET jellyplay/omdb/awards?imdbId=          → { imdbId, awards?, boxOffice?, imdbRating? } | 404
```

The awards enrichment behind the client detail screen's awards badge, keyed by
IMDb id. 404 when the OMDb API key is unconfigured (the MDBList no-key
behavior) or the upstream has no usable data for the id (OMDb's HTTP-200
`Response:"False"` error shape maps to a miss, not a fault). Cached per id
under the shared ratings TTL; served through the same resilient-fetch /
circuit-breaker chassis as the other ratings sources.

## Rows (`custom-rows`, `seasonal-rows`)

```
GET jellyplay/rows               → { rows: [{title, source, limit}] }  (admin-defined catalog)
GET jellyplay/rows/items?title=   → { title, source, items: [{title, year?, imdbId?, tmdbId?, localItemId?}] } | 404
GET jellyplay/seasonal/row?keyword= → RowResult (keyword optional; auto-picked by season)
```

`localItemId` set when the title matched a local library item — clients render
native cards for those, deep-link/ex otherwise. Row sources: `letterboxd`,
`imdb`, `mdblist`, `tmdb` (TMDB v3 `GET /list/{id}` using the ratings TMDB API
key). All upstream fetches are circuit-broken — an open breaker answers from
cache if present, otherwise 404.

## Hero (`hero`)

Admin-curated home hero billboards. Configuration-only authoring (the plugin
config's `Hero:Candidates`, dashboard YAML editor; no separate API). Item ids
only — clients resolve them against their own library (`/Items?Ids=` plugin-rows
pattern), so art and metadata are always the client's local read and an id the
library no longer knows simply drops.

```
GET jellyplay/hero → { candidates: [{itemId, headline?, subhead?, weight}] }
```

Candidates arrive in serve order: `weight` descending, config order breaking
ties (stable sort — an equal-weight list is exactly the authored order),
capped at 10. An empty/unconfigured list serves an empty `candidates` array.
`headline`/`subhead` are optional overrides the client renders over the item's
own metadata when present.

## Anime markers (`anime-markers`)

```
GET jellyplay/animemarkers/series?seriesId=&providerSeriesId= → { seriesId, aniListId?, malId?, markers: [{type: filler|mixed|canon|recap, episodeNumber, note?}] }
GET jellyplay/animemarkers/items?seriesId=&from=&to=[&providerSeriesId=] → { markers }
```

Provider-id resolution: `providerSeriesId` (when given) is preferred; otherwise
the ids come from the series' Jellyfin `ProviderIds` (`anilist`, `mal`, `tvdb`,
`tmdb` — any of them) and are cross-mapped to `(anilistId, malId)` through the
Fribb anime list. AnimeFillerList markers are keyed on a title slug (the
explicit `providerSeriesId`, else the slugified series name); when the slug
yields nothing the result degrades to Tenrai-only markers. A series with no
markers at all resolves to 404 (negative results are cached briefly).

Admin-managed series overrides: `Anime:SeriesOverrides` in the plugin
configuration (dashboard "Anime overrides" editor or YAML; config-only, no
separate API) maps a Jellyfin series id to explicit `aniListId`/`malId` and
takes precedence over the auto-derivation above for that series — resolution
order is explicit override > provider-id auto-derive > name-slug fallback.

## Recommendations (`recommendations`)

```
GET jellyplay/items/{itemId}/similar?limit=12 → { items: [{itemId, name, score}] }
```

## User data (`user-ratings`, `bookmarks`)

```
GET   jellyplay/userratings/mine?filter=likes|dislikes|rated → { ratings: [{itemId, name, itemType, likes?, rating?, lastPlayedDate?, playCount}] }
GET   jellyplay/bookmarks/{itemId}     → { bookmarks: [{id, itemId, position, chapterIndex?, label, notes, createdAt, updatedAt}] }
POST  jellyplay/bookmarks/{itemId}     body { id?, position, chapterIndex?, label, notes } → BookmarkDto
DELETE jellyplay/bookmarks/{itemId}/{bookmarkId} → 204/404
```

**Deprecated** (retained one release, then removed at the next contract
bump): the dedicated bookmark routes above are superseded by the `books`
NAMESPACE on the general settings-sync protocol — clients sync bookmarks as
opaque `books/{itemId}/{positionTicks}` settings rows whose value carries
the full payload (including the EPUB CFI this route's fixed DTO drops).
The routes stay servable so pre-migration clients keep working; the
`bookmarks` feature key stays advertised for the same window.

## Transcodes (`transcodes`) — the active-streams monitor

Route ids keep the historic `transcodes` name; the data is every actively
playing session (direct play included — the host's `SessionInfo.TranscodingInfo`
is null for direct plays, so filtering on it would hide them) with the
re-encode detail when the server is transcoding.

```
GET    jellyplay/transcodes/active  [admin] → { transcodes: [{sessionId, userName?, deviceName?, itemName?, videoCodec?, audioCodec?, playMethod?, videoBitrate?, transcodeReasons?: [namedFlagBit...], positionTicks, isPaused}] }
DELETE jellyplay/transcodes/active/{sessionId} [admin] → 204/404
GET    jellyplay/transcodes/mine            → filtered to caller's username
```

`videoCodec`/`audioCodec` are null for direct-play axes (`IsVideoDirect` /
`IsAudioDirect`); `transcodeReasons` decomposes the host's `[Flags]`
`TranscodeReason` into its named bits (`"VideoCodecNotSupported"`, ...) and is
absent when not transcoding.

## Analytics (`analytics`) — playback activity recording & admin reporting

When `Analytics:Enabled` is set in the plugin configuration, finished playback
sessions are recorded server-side from the host's session pipeline (the same
session data the transcode monitor folds, captured at playback stop / graceful
close instead of live) and reported through an **admin-only** reporting surface
plus a per-user "Your watching" endpoint (the caller's own rows only). The
`analytics` feature key is only advertised while the module is enabled.

```
GET jellyplay/admin/analytics/overview?days=30 [admin]
    → { days, totals: {plays, playSeconds, transcodeSeconds, uniqueUsers, uniqueItems},
        perDay:   [{day, plays, playSeconds, transcodeSeconds}],
        perUser:  [{userId, userName, plays, playSeconds, transcodeSeconds}],
        topItems: [{itemId, itemName, itemType, plays, playSeconds}] }
GET jellyplay/admin/analytics/sessions?userId=&since=&limit= [admin]
    → { sessions: [{id, userId, itemId, itemName, itemType, seriesName?, playMethod,
                    videoCodec?, audioCodec?, bitrate?, transcodeReasons?: [namedFlagBit...],
                    positionTicks, durationTicks?, startedAt, endedAt, clientName?, deviceName?}] }
GET jellyplay/analytics/me?days=30            (any authenticated user, NOT elevation-gated)
    → { days, totals: {plays, playSeconds, transcodeSeconds, uniqueItems},
        perDay:   [{day, plays, playSeconds, transcodeSeconds}],
        topItems: [{itemId, itemName, itemType, plays, playSeconds}] }
```

- `analytics/me` is the admin overview's shape minus `perUser` (and
  `uniqueUsers`, which would always be the caller), scoped strictly to the
  caller's own rows — the established userratings/bookmarks caller-scoping
  pattern. `days` defaults to 30, clamped 1..365.

- `days` defaults to 30, clamped 1..365; the window is the last `days` UTC
  days. `perDay`/`perUser`/`totals` fold the daily per-user rollups
  (`transcodeSeconds`/`transcodeReasons` classify via `PlayMethod`).
- `topItems` (top 10 by plays) and `uniqueItems` come from raw session rows,
  so they degrade to empty/0 for days whose raw rows are already pruned —
  never an error. `userName` resolves via the host's user manager (raw id
  fallback, like every admin surface).
- `sessions` is the raw feed, newest-first; `since` (unix ms) filters on
  `endedAt`, `limit` defaults to 50 (max 200).

**Retention & disable semantics**: raw sessions are pruned after
`Analytics:RawRetentionDays` (default 90); the derived daily rollups are
retained forever. **Disabling analytics is a data-erasure switch**: the next
daily maintenance pass (`JellyPlay: analytics maintenance`) purges ALL
recorded analytics data (raw + rollups), so turning the module off wipes its
history. Rollup recomputes are idempotent and never re-derive a day from
pruned raw rows.

**Recording rules** (anti-noise, applied before anything is stored):

- Only sessions with an item id and a resolvable user are recorded.
- Skipped: wall time < 30 s or watch position < 60 s (scrub-away noise).
- Dedup: at most one row per (user, item, start-minute bucket); `startedAt`
  is the minute-bucketed start (unix ms), `endedAt` the real end.
- Sessions that never receive a stop event (client dropped, next item started,
  server restart) are closed gracefully: a same-user/device switch to another
  item ends the previous one immediately, and in-flight sessions with no
  progress for > 10 minutes are closed at their last-seen time on the next
  observed event. Unfinished in-flight state is memory-only — a server restart
  abandons it rather than fabricating rows.
- Recording is fire-and-forget: it never throws into the host event pipeline
  and never blocks playback. Not recorded: failed starts, live TV channel
  flips below the noise floors, non-library items (no id).

## Admin defaults & backup (`admin-defaults`, `config-backup`)

```
GET  jellyplay/defaults [admin]                    → { "<ns>/<key>": {mode: unset|suggested|forced, value?} }
POST jellyplay/defaults [admin]                    body same shape → 204
POST jellyplay/admin/pushDefaults/{userId?} [admin] → { users, keysPushed, dryRun? }
GET  jellyplay/admin/configBackup [admin]          → JSON download (admin defaults + messages)
POST jellyplay/admin/configBackup [admin]          body backup JSON → restore
```

**Push dry-run** (additive, no bump): `POST
jellyplay/admin/pushDefaults/{userId?}?dryRun=true` simulates the push and
writes NOTHING — no rows, no restore points, no history. `keysPushed` is 0
and the response carries the additive `dryRun` report:
`{wouldApply, wouldReject, wouldRejects: [{userId, ns, key, reason}] (capped
at the first 100), problems: [catalogValidationProblem…]}`. `wouldRejects`
reason is always `stale-write` (the same LWW rule the batch pipeline
applies); `problems` lists the catalog-validation findings in the STORED
defaults maps (global + per-target user scopes).

## Plugin config (dashboard + YAML editor)

Dashboard page: events, Seerr, ratings, newsletter sections, a tri-state
client-defaults editor (the `jellyplay/defaults` map + push/backup/restore
actions), and the YAML editor at `configurationpage?name=JellyPlayYaml`;
API: `GET/POST jellyplay/config/yaml` [admin]. The pages' `data-i18n` text
resolves through:

```
GET  jellyplay/config/yaml [admin]                 → { value: "<yaml of the full plugin configuration>" }
POST jellyplay/config/yaml [admin]                 body { value } → { error, message } — round-trips the YAML through UpdateConfiguration (webhook secret auto-generated when blank)
GET jellyplay/dashboard-strings?lang=  → { key: localizedString }   (en embedded; not feature-gated)
```

`POST jellyplay/defaults` stores the WHOLE map it receives (a removed key is a
key absent from the body — there is no per-key unset verb).

## Versioning & deprecation

- Additive endpoints/fields: no bump, old clients ignore. The schema-v7 wave
  (tombstones, pagination, registry, snapshots, export/import, quotas,
  silent push, admin observability) is entirely additive: `deleted[]`,
  `nextCursor`, `modes`, `Op`, device `caps`/`revoked` and the new routes
  are ignored by clients that predate them, and the defaults (limit 10 000,
  un-paged reads, no `Last-Event-ID` header) preserve the pre-v7 wire
  byte-for-byte.
- Silent push is gated by caps, not versions: `sync-nudge` is delivered only
  to devices whose registered `caps` include `"silent-push"`, so old
  clients — which render unknown push kinds as visible notifications — can
  never receive it, whatever the plugin version.
- Renames/removals/semantic changes: bump `contractVersion`; keep the previous
  contract shippable for one minor plugin release when feasible. The
  dedicated bookmark routes are the current example: deprecated in favor of the
  `books` namespace, retained one release (see User data).
- Deliberate exceptions shipped under `contractVersion` 1 (reasoned in
  ADR-0005): `DELETE settings/{ns}` (reset became a tombstone batch) and
  `DELETE devices/{id}` (became revoke + wipe) changed semantics without a
  bump. The old reset wiped the change log, so peers kept their stale keys
  regardless — no client could regress; the devices revoke is caps-gated to
  v7 clients, and capless legacy devices keep the plain-unregister behavior.
- Feature keys are the stability boundary: never ship a behavior change under an
  existing feature key without a contract bump.

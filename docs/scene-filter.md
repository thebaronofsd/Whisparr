# Scene Filter & Library Purge — Fork Feature Reference

This fork adds a **Scene Filter** to Whisparr: a rule-driven gate that decides which scenes are
allowed into the library, plus two maintenance tools (**Scrub** and **Purge**) that enforce those
decisions against the library you already have. This document explains what the feature does, how
each piece works, and the exact semantics the implementation guarantees.

Upstream Whisparr declined this contribution (it does not accept AI-assisted work), so the feature
lives here and is maintained independently. See the fork notice in the top-level `README.md`.

---

## 1. What the Scene Filter is

The Scene Filter is a single settings record (id `1`) plus an evaluator that runs at four points:

| Point | What happens |
|---|---|
| **Add** | A new scene is checked before it enters the library. A definitive failure rejects it permanently. |
| **Download** | The same evaluator gates grabs, so a rejected scene is not downloaded. |
| **Scrub** | The existing library is re-evaluated; scenes that now fail are removed (DB records only). |
| **Purge** | Age-based curation removes old scenes unless they are protected. |

Every decision is made by one shared evaluator (`SceneFilterEvaluator`) so that adds, downloads,
scrub, and purge agree on what "allowed" means. There is no second, divergent code path.

---

## 2. Criteria

The filter decides using the criteria below. A scene is evaluated against all of them; the outcome
is **Allow**, **Deny**, or **Unknown** (see §5).

### 2.1 Scene types (genres)
- **Denied scene types** — a global veto. A scene whose type is on the deny list is rejected outright,
  regardless of any other rule.
- **Allowed scene types** — when a rule specifies an allow set, the scene must match it.

### 2.2 Performers
- **Performer allow / deny lists** — performers matched by ID or by exact clean-name match.
- **Blocked Performers (the kill list)** — a global floor (see §3). No rule can weaken it.
- **Composition bounds** — minimum/maximum female and male credit counts.
- **Attribute exclusions** — by gender and ethnicity.

### 2.3 Attribute criteria (with an `eros` caveat)
- Required breast type and minimum cup rank.
- **Caveat:** upstream `eros` no longer stores breast-type / cup-size fields on performers, and no
  longer stores `Credit.PersonName`. Those criteria therefore route to the **unknown-data policy**
  (§5) rather than producing a definitive pass/fail. They are retained so the feature stays correct if
  the upstream data model changes.

---

## 3. Blocked Performers — the canonical kill list

Blocked performers are stored as a single canonical **`KillList`** (the source of truth). Each entry is
one of:

- `"name"` — **deny-only**: the performer is blocked from new adds/downloads.
- `"name\u0000PURGE"` — **deny + purge**: blocked, *and* the performer's scenes are also removed by
  Purge regardless of the usual protections.

`DeniedPerformers` and `OverridePerformers` are **computed, get-only projections** over `KillList` —
they are not independently stored. This keeps the wire format and the database consistent: there is one
list, and the legacy two-list view is derived from it.

**Semantics (binding):**
- Blocking a performer denies them at add **and** (if purge-flagged) purges them. There is no
  "allow but deny" escape hatch — the kill list is the floor no rule can weaken.
- A purge-flagged entry overrides favorite-performer and exempt-genre protections at purge time.
- Dedupe is **override-wins**: if a performer appears twice, the purge-flagged variant wins, so a
  purge flag can never be silently dropped by a duplicate.

**UI:** a single **Blocked Performers** list (Settings → Scene Filter). Each row has the performer name,
a per-entry **"also purge"** toggle (the `\u0000PURGE` flag), and a remove control. Add via the
performer typeahead (pick a suggestion, or type a name and press Enter to commit free text).

---

## 4. Scrub — re-evaluate the existing library

**Scrub** re-runs the evaluator over the library you already have and removes scenes that now fail.

- **Deletes DB records only — never media files.** Scrub never touches files on disk.
- **Dry-run preview first.** A preview lists what *would* be removed; the real run is bound to that
  preview, so you cannot scrub something you did not preview.
- **Fail-closed on unknown.** If a scene's outcome is Unknown (metadata absent, unlinked credit, unset
  attribute), scrub does **not** delete it. Unknown means "hold", not "remove".

API: `POST /api/v3/sceneFilterSettings/scrub`.

---

## 5. Unknown-data policy

When the evaluator cannot reach a definitive answer, the outcome is **Unknown**, governed by policy:

- **`Accept`** — let it through (treat unknown as allowed).
- **`RejectTemporary`** — hold/retry (treat unknown as "not yet allowed", re-evaluate later).

Unknown arises from: unlinked credits, unset attributes (including the `eros`-missing breast/cup and
person-name fields), and unknown scene type. A scene with **no metadata at all** is Unknown, never a
silent pass and never a definitive reject — it is held per policy. This is a safety property: a scene
that *would* have been vetoed but whose metadata is absent must hold, not slip through.

Definitive failures always reject permanently; only policy-governed unknowns reject temporarily.

---

## 6. Purge — the library purge utility

**Purge** is age-based curation. It removes scenes older than a threshold, unless they are protected.

### 6.1 What it removes
Scenes whose age exceeds the configured purge threshold, **unless** one of the protections applies.

### 6.2 Protections (in precedence order)
1. **Override performers (kill-list purge flag).** A purge-flagged blocked performer's scenes are
   removed **regardless of every other protection**. This is the strongest lever: if a performer is on
   the kill list with the purge flag on, their scenes are purged even if favorited or genre-exempt.
2. **Favorite performers.** Favorited performers' scenes are protected — *unless* the performer is
   purge-flagged (see above).
3. **Exempt genres.** Scenes in exempt genres are protected — *unless* the performer is purge-flagged.

The override-beats-protections behavior is deliberate and tested: a purge-flagged performer is the one
case that overrides favorites and genre exemptions.

### 6.3 Safety guarantees
- **Deletes DB records only — never media files.** Purge is wired so that media-file deletion never
  fires for a purge run. (This is load-bearing: purge publishing `deleteFiles:true` would trigger the
  media-deletion path; the purge route is deterministically gated so it cannot.)
- **Dry-run preview first.** A preview lists what *would* be purged; the real run is bound to that
  preview.
- **Age threshold** is configurable; the purge age threshold still applies even to overrides — an
  override removes a protected scene *if it is old enough*, it does not purge brand-new scenes.

API: `POST /api/v3/sceneFilterSettings/purge`.

---

## 6.5 Quotas — library-wide planner (F5, migration 253)

When `QuotaEnabled`, the manual purge endpoint plans library-wide evictions to bring the
library under `QuotaMaxTitles` and/or `QuotaMaxSizeGb` (title size = sum of its
`MovieFile.Size`). Quota eviction is **manual-only**: the scheduled unattended purge never
evicts for quota. Eviction rides the same preview-token + settings-hash gate as purge, and
a mass-delete breaker (`max(50, 25% of scanned)`) refuses the whole plan rather than
partial-executing. Precedence: PurgeOverride-kill entries evict regardless of protections;
favorites, `PurgeExemptGenres`, and `QuotaExempt*` (genres prefix-matched, titles as
case-insensitive substring patterns) shield; otherwise oldest-first. Unknown-size titles
are kept and reported. The titles cap is soft (Q3): over-quota warns and continues — no
add-time hard block. Overshoot reports `library X% over quota; enable purge or trim.`
All quota fields are covered by the canonical settings hash.

Frontend quota settings UI: deferred (named follow-up in the F5 build report) — the API
boundary already exposes and validates the quota fields.

---

## 7. Rules (multiple named custom rules)

Beyond the global veto layer (denied scene types + global kill list), the filter supports **multiple
named custom rules**. Each rule can specify allow/deny predicates (gender, ethnicity, composition,
attributes) and overrides.

Evaluation order (simplified):
1. **Global veto first.** Denied scene types and the global kill list reject a scene outright.
2. **Per-rule evaluation.** A rule with a non-empty allow set requires a match; a rule's deny list
   produces a definitive reject on a match.
3. **Unknown routing.** If any rule produced an unknown outcome, or the global veto was unevaluable,
   the scene is Unknown (policy-governed), not a silent pass or a definitive reject.

A globally blocked performer stays blocked no matter what a rule says — the kill list is the floor.

Merge algebra (strictly ordered, terminal at A; dgx amend-4): **A** positive global veto →
definitive reject. **Veto-unevaluable** (no metadata / credits unlinked while the kill list is
active) → terminal hold, before any accept. **C** any rejecting unknown → hold (unknown precedes
accept and definitive reject). **B** any rule accepts → accept. **D** deny-list match (deny-only
or allow-carrying rule) → definitive reject. **E(a)** allow-carrying set with no accept →
definitive reject ("no rule accepted"). **E(b)** deny-only set, all abstain → hold (fail-closed).
Scrub deletes only on A/D/E(a). A deny-only rule never accepts. Declared deltas: deny-only +
metadata-absent now holds (policy-gated) instead of accepting unconditionally, and deny-only
configs no longer auto-accept — both EXECUTE-approved.

Rules live in the `SceneFilterRules` table (migration 252); the legacy singleton is backfilled
into one rule named "Default", and an empty rules table synthesizes from the legacy columns.
Per-rule `AllowedGenders` (empty = all; `Gender.Unknown` routes through `UnsetAttributePolicy`)
and per-rule `EthnicityOverrides` (override beats that rule's ethnicity exclusion only — never
performer lists or the global kill list). `Gender.Unknown` (F1b mapper fix): blank/unrecognized
TPDB genders map to Unknown instead of Female; existing rows keep coerced Female until refresh.
Gender predicates do not drive scrub deletes until a post-fix soak confirms Unknown population.
Scrubber and purge share ONE canonical effective-settings hash (`SceneFilterSettingsHash`);
field changes invalidate outstanding preview tokens (fail closed at upgrade).

---

## 8. API

| Endpoint | Purpose |
|---|---|
| `GET /api/v3/sceneFilterSettings/1` | Read the settings record. |
| `PUT /api/v3/sceneFilterSettings/1` | Update settings (canonical `KillList` on the wire; legacy denied/override fields are backward-compat fallbacks). |
| `GET /api/v3/sceneFilterSettings/genres` | Genre list for the typeahead / allow-deny pickers. |
| `GET /api/v3/sceneFilterSettings/performerSuggestions` | Library-backed performer typeahead suggestions. |
| `GET/POST /api/v3/sceneFilterRules`, `GET/PUT/DELETE /api/v3/sceneFilterRules/{id}` | F1 rule CRUD. |
| `POST /api/v3/sceneFilterSettings/scrub` | Run scrub (preview / real). |
| `POST /api/v3/sceneFilterSettings/purge` | Run purge (preview / real). |

---

## 9. Migrations & tests

- **Migration 249** — scene-filter settings table + disabled singleton.
- **Migration 250** — purge settings columns.
- **Migration 251** — canonical `KillList` column; backfills from the legacy denied ∪ override lists with
  the override-wins purge flag, preserving the exact prior semantics.

- **Migration 252** — `SceneFilterRules` table; backfills the singleton into one "Default" rule.

**Tests:** `src/NzbDrone.Core.Test/SceneFilters/` — evaluator, add gate, scrubber, purge, resource
round-trip, F1a kill-list cases, and the F1/F1b/F2 merge-matrix, hash-coverage, mapper-fix, and
ethnicity-override gates. **160 tests** pass.

---

## 9. Discover Performers — TPDB-only (F6, no migration)

A "Discover Performers" panel searches TPDB through the existing SkyHook
`performer/search` (`SkyHookProxy.SearchForNewPerformer`) via a thin proxied
endpoint (`GET /api/v3/sceneFilterDiscover/search`), 5-minute per-term cache,
10 upstream searches/minute. It is **off by default**:
`WHISPARR_SCENE_FILTER_DISCOVER_ENABLED=true` enables it (403 otherwise).

- **Block** writes the canonical `KillList` **deny-only**
  (`PurgeOverride=false`). It never upgrades or downgrades an existing flag.
  Enabling the purge flag requires an explicit `confirmed:true` request
  (`POST /sceneFilterDiscover/purgeFlag`) with an inline confirm in the UI —
  a one-click Block is never a mass-delete surface.
- **Star** adds to `FavoritePerformers` (purge protection) and, optionally,
  to one named rule's `AllowedPerformers` (add-gate allow). One storage,
  two projections; no second favorites store.
- No IMDb provider exists in the fork and none is built; discovery is
  TPDB/SkyHook only.

## 9.5 Reverse Import — Plex library to Whisparr DB (F4, migration 254)

Off by default (`WHISPARR_SCENE_FILTER_REVERSE_IMPORT_ENABLED=1/true` or
`ReverseImportEnabled`). Scan is read-only and dry-run first; nothing mutates
until a per-item action. Paths come only from the new Plex metadata fetch
(`library/metadata/{ratingKey}` → `Media.Part.location`); unresolved items are
report-only. Per-item actions: Import, Ignore, Update-Retry-Decision
(re-runs `ImportDecisionMaker`, no mutation), and Delete-reviewed with all
eight R3 rails (execute-time size+mtime revalidation, purge-mirrored
containment, recycle-bin honesty with explicit hard-delete consent,
DB-mapped refusal, favorite/PurgeExemptGenres/kill-list protections).
Persistent report in `SceneFilterReverseImportReport`; API
`/api/v3/sceneFilterReverseImport`.

## 10. Provenance

This feature was designed and built with a **Mixture-of-Agents (MoA)** process: a local multi-model
review (steward + gate seats across independent local models), adversarial review rounds, and
evidence-based verification against the live source. It is human-directed, AI-written, and was not
accepted upstream for that reason. See `CONTRIBUTING.md` for this fork's contribution policy.

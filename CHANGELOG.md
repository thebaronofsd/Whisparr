# Changelog

All notable changes to this fork are documented here. Upstream history lives in the `eros` branch of [Whisparr/Whisparr](https://github.com/Whisparr/Whisparr); this file covers fork-only work.

## [Unreleased] — scene-filter feature

Fork branch `scene-filter`, on top of upstream `eros` tip `cc3fb2abc`.

### Added (F1 + F1b + F2)

### Added (F4)

- **Reverse import (Plex → Whisparr, migration 254)**: read-only scan of Plex movie sections via new `library/metadata/{ratingKey}` fetch (`Media.Part.location`), persistent cannot-import report, per-item Import / Ignore / Update-Retry-Decision / Delete-reviewed with all eight R3 delete rails. Off by default.

### Added (F6)

- **Discover Performers (TPDB-only)**: proxied, cached, rate-limited search over the existing SkyHook `performer/search` (`GET /api/v3/sceneFilterDiscover/search`), with local blocked/favorite/rule-allow status. **Off by default** — set `WHISPARR_SCENE_FILTER_DISCOVER_ENABLED=true`. Block writes the canonical `KillList` deny-only (`PurgeOverride=false`); purge-flagging requires an explicit confirmed request. Star adds to `FavoritePerformers` (purge protection) and optionally to a named rule's `AllowedPerformers`. No migration, no second favorites store, no IMDb provider.

- **Library quotas (F5, migration 253)**: manual-only, preview-token-gated library-wide planner with mass-delete breaker, protection precedence (PurgeOverride > favorites/exempts > oldest-first), soft (warn-and-continue) titles cap, and hash coverage for all quota fields. API-exposed on `sceneFilterSettings`; frontend UI deferred.
- **Multiple named custom rules** (migration 252, `SceneFilterRules` table): global veto (denied scene types + kill list) terminal-first, OR-across-rules acceptance, total A/B/C/D/E(a)/E(b) merge algebra with veto-unevaluable and unknown-precedence holds (dgx amend-4). Rule CRUD at `GET/POST /api/v3/sceneFilterRules`; rule cards + Add Rule in the UI.
- **Per-rule `AllowedGenders`** and the `Gender.Unknown` mapper fix: blank/unrecognized TPDB genders now map to `Gender.Unknown` instead of being coerced to Female; existing rows keep coerced Female until performer refresh.
- **Per-rule `EthnicityOverrides`**: beats the rule's ethnicity exclusion only.
- **One canonical settings hash** shared by scrubber and purge over every decision-relevant field (rules, kill list + flags, genders, ethnicities, overrides, composition, policies, purge fields).

- **Scene-filter settings** (`Settings → Scene Filter`): allow/deny lists for scene types (genres) and performers, composition bounds (min/max female and male credits), required breast type, minimum cup rank, and gender/ethnicity exclusions. Singleton settings record (id 1).
- **Blocked Performers (canonical kill list)**: a single global list of blocked performers stored as one canonical `KillList`; each entry is deny-only or deny + purge (per-entry toggle). `DeniedPerformers`/`OverridePerformers` are computed projections over it. The kill list is the floor no rule can weaken; a purge-flagged entry overrides favorite/exempt protections at purge time. Dedupe is override-wins so a purge flag is never silently dropped.
- **Add and download gating**: the shared evaluator runs on adds and downloads. Definitive failures reject permanently; unknown-data conditions (unlinked credits, unset attributes, unknown scene type) reject temporarily only when their policy says so.
- **Library scrub** (`POST /api/v3/sceneFilterSettings/scrub`): re-evaluates the existing library and deletes DB records only — never media files. Dry-run preview first; real runs are bound to the preview.
- **Library purge** (`POST /api/v3/sceneFilterSettings/purge`): age-based curation with favorite, exempt-genre, and override-performer protections; a purge-flagged blocked performer overrides those protections. Deletes DB records only — never media files. Dry-run preview first; real runs are bound to the preview.
- **API**: `GET/PUT /api/v3/sceneFilterSettings/1`, `GET .../genres`, `GET .../performerSuggestions` (library-backed performer typeahead).
- **Frontend**: Scene Filter settings page, scrub and purge panels, performer typeahead, plus the React Query fetch layer (`fetchJson`, `useApiQuery`/`useApiMutation`, pending-changes store, settings hooks) the page builds on.
- **Migrations**: 249 (scene-filter settings table + disabled singleton), 250 (purge settings columns), 251 (canonical kill list; backfills legacy denied ∪ override with an override-wins purge flag, preserving prior semantics).
- **Tests**: 127 tests in `src/NzbDrone.Core.Test/SceneFilters/` (evaluator, add gate, scrubber, purge, settings-resource round-trip, and F1a kill-list / block-default cases).

### Notes

- Adapted to `eros`: credits resolve through `MovieMetadata.Credits` and `Performer.Name`. `eros` no longer stores `Credit.PersonName` or performer breast-type/cup-size fields, so those attribute criteria route to the unknown-data policy instead of definitive decisions.
- Upstream declined this contribution (AI-assisted work is not accepted there), so the feature is maintained in this fork. See the fork notice in `README.md`.

Idea-by: thebaronofsd
Written-by: Watson (Hermes agent; models: Qwen, Glimmer, Nano — Mixture-of-Agents)
Reviewed-by: adversarial local-model review lanes (multi-round)
AI-generated: yes — human-directed, AI-written

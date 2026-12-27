import React, { useCallback, useMemo } from 'react';
import CheckInput from 'Components/Form/CheckInput';
import IconButton from 'Components/Link/IconButton';
import { icons, kinds } from 'Helpers/Props';
import translate from 'Utilities/String/translate';
import PerformerTypeahead from './PerformerTypeahead';
import styles from './BlockedPerformersList.module.css';

// Kill-list entry encoding — mirrors the backend SceneFilterSettings exactly:
//   "name"             -> deny-only (scene rejected, file kept)
//   "name\u0000PURGE"  -> deny + purge (kill: purged regardless of favorites,
//                         genre exemptions or age)
// The \u0000 separator cannot occur in normalized performer names or UUIDs,
// so the split is unambiguous. Toggle
// state is DERIVED from the flag — there is no separate React state to drift
// out of sync.
const PURGE_SEP = '\u0000';
const PURGE_FLAG = 'PURGE';

export const decodeName = (entry: string): string => {
  const sep = entry.indexOf(PURGE_SEP);
  return sep >= 0 ? entry.slice(0, sep) : entry;
};

export const isPurgeFlagged = (entry: string): boolean =>
  entry.indexOf(PURGE_SEP) >= 0 && entry.endsWith(PURGE_FLAG);

const encodeEntry = (name: string, purge: boolean): string =>
  purge ? `${name}${PURGE_SEP}${PURGE_FLAG}` : name;

interface BlockedPerformerRowProps {
  entry: string;
  onTogglePurge: (entry: string, purge: boolean) => void;
  onRemove: (entry: string) => void;
}

// One row of the blocked-performer list: name, per-entry "also purge" toggle,
// remove. Handlers are zero-arg useCallbacks closing over this row's entry —
// the codebase idiom for per-row actions (see Activity/Blocklist/BlocklistRow)
// — so no inline arrows leak into JSX (react/jsx-no-bind).
function BlockedPerformerRow({
  entry,
  onTogglePurge,
  onRemove,
}: BlockedPerformerRowProps) {
  const name = decodeName(entry);
  const purge = isPurgeFlagged(entry);

  const handleTogglePurge = useCallback(() => {
    onTogglePurge(entry, !purge);
  }, [entry, purge, onTogglePurge]);

  const handleRemove = useCallback(() => {
    onRemove(entry);
  }, [entry, onRemove]);

  return (
    <li className={styles.row}>
      <span className={styles.name} title={name}>
        {name}
      </span>

      <span className={styles.purgeToggle}>
        <CheckInput
          name={`blockedPerformerPurge-${name}`}
          value={purge}
          containerClassName={styles.purgeCheckbox}
          onChange={handleTogglePurge}
        />
        <span className={styles.purgeLabel}>{translate('AlsoPurge')}</span>
      </span>

      <IconButton
        title={translate('RemoveBlockedPerformer')}
        name={icons.REMOVE}
        kind={kinds.DANGER}
        onPress={handleRemove}
      />
    </li>
  );
}

interface BlockedPerformersListProps {
  // Canonical kill list from settings (entries "name" / "name\u0000PURGE").
  killList: string[];

  // Called with the full new list on every add / purge-toggle / remove.
  onChange: (killList: string[]) => void;
}

// Single "Blocked Performers" list (F1a, operator ruling Q5 = inline toggle):
// one row per blocked performer with a per-entry "also purge" checkbox and a
// remove button. Replaces the old separate Denied / Override tag lists — the
// two are now computed projections of this one canonical list. Adding goes
// through the library typeahead (picking a suggestion stores the verified
// foreign id when present — identity-grade per C-2/C-7); pressing Enter on
// text that matches no suggestion commits it as a free-text custom entry
// (onCommitTyped), restoring the capability the old TEXT_TAG inputs had.
// Entries are deduped on a whitespace/case-insensitive normalized key so the
// UI never creates two rows the backend would merge (see dedupeKey).
function BlockedPerformersList({
  killList,
  onChange,
}: BlockedPerformersListProps) {
  // useMemo so the dependency arrays below see a stable identity (the
  // exhaustive-deps rule rejects a bare `killList ?? []` logical expression).
  const entries = useMemo(() => killList ?? [], [killList]);

  // Normalize a name for client-side dedupe: lowercase + strip whitespace.
  // This is NOT a perfect match for the backend's CleanMovieTitle (which also
  // removes accents/umlauts and non-alphanumerics), but it catches the common
  // "Tori Black" vs "toriblack" divergence that would otherwise let two rows
  // collapse into one on save and silently drop the second entry's purge flag.
  // The backend remains the source of truth; this just stops the UI from
  // creating entries it will merge.
  const dedupeKey = (s: string): string => s.toLowerCase().replace(/\s+/g, '');

  const addEntry = useCallback(
    (name: string, foreignId: string | null) => {
      const value = foreignId ?? name;
      const decoded = decodeName(value).trim();

      // Guard degenerate entries: an empty name renders a blank row and the
      // backend silently drops it on save (NormalizeKillList skips blank names).
      if (!decoded) {
        return;
      }

      // Dedupe on the normalized key so case/whitespace variants of the same
      // performer can't both be added (the backend would merge them anyway).
      const key = dedupeKey(decoded);
      const alreadyPresent = entries.some(
        (entry) => dedupeKey(decodeName(entry)) === key
      );

      if (alreadyPresent) {
        return;
      }

      // New blocks are deny-only by default (F6: Block default
      // PurgeOverride=false); the operator upgrades an entry to purge with the
      // inline toggle.
      onChange([...entries, encodeEntry(decoded, false)]);
    },
    [entries, onChange]
  );

  // Typeahead suggestion pick: store the verified foreign id when present
  // (identity-grade per C-2/C-7), else the display name.
  const handlePick = useCallback(
    (name: string, foreignId: string | null) => {
      addEntry(name, foreignId);
    },
    [addEntry]
  );

  // Free-text commit (Enter on text matching no suggestion): no library record,
  // so foreignId is null and the typed name is stored verbatim. This restores
  // the free-text capability the old TEXT_TAG inputs had.
  const handleCommitTyped = useCallback(
    (name: string) => {
      addEntry(name, null);
    },
    [addEntry]
  );

  // Toggle / remove operate on the entry VALUE (not an index): entries are
  // deduped by decoded name, so the value is a stable unique key.
  const handleTogglePurge = useCallback(
    (entry: string, purge: boolean) => {
      const idx = entries.indexOf(entry);
      if (idx < 0) {
        return;
      }

      const next = entries.slice();
      next[idx] = encodeEntry(decodeName(entry), purge);
      onChange(next);
    },
    [entries, onChange]
  );

  const handleRemove = useCallback(
    (entry: string) => {
      onChange(entries.filter((e) => e !== entry));
    },
    [entries, onChange]
  );

  return (
    <div className={styles.wrapper}>
      <PerformerTypeahead
        placeholder={translate('AddPerformer')}
        onPick={handlePick}
        onCommitTyped={handleCommitTyped}
      />

      {entries.length === 0 ? (
        <p className={styles.empty}>{translate('NoBlockedPerformers')}</p>
      ) : (
        <ul className={styles.list}>
          {entries.map((entry) => (
            <BlockedPerformerRow
              key={entry}
              entry={entry}
              onTogglePurge={handleTogglePurge}
              onRemove={handleRemove}
            />
          ))}
        </ul>
      )}
    </div>
  );
}

export default BlockedPerformersList;

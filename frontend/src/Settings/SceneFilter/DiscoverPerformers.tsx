import React, { useCallback, useEffect, useState } from 'react';
import translate from 'Utilities/String/translate';
import {
  DiscoveredPerformer,
  DiscoverRule,
  useSceneFilterDiscoverBlock,
  useSceneFilterDiscoverPurgeFlag,
  useSceneFilterDiscoverRules,
  useSceneFilterDiscoverSearch,
  useSceneFilterDiscoverStar,
  useSceneFilterDiscoverUnblock,
  useSceneFilterDiscoverUnstar,
} from './useSceneFilterDiscover';
import styles from './DiscoverPerformers.module.css';

// F6 "Discover Performers": TPDB-only (SkyHook) search. Block is deny-only
// (PurgeOverride=false by construction); enabling the purge flag goes
// through an explicit inline confirm, never a one-click delete. Star adds
// to FavoritePerformers, optionally also allowing the performer in a named
// rule. The panel is gated server-side (off by default); a 403 on search
// hides the panel entirely.
interface DiscoverRowProps {
  performer: DiscoveredPerformer;
  rules: DiscoverRule[];
  onBlock: (key: string) => void;
  onUnblock: (key: string) => void;
  onStar: (key: string, ruleId?: number) => void;
  onUnstar: (key: string) => void;
  onPurgeFlag: (key: string, purge: boolean) => void;
}

// Whitespace-aware identity key: matches the backend (foreign id when
// non-blank, else display name). A nullish-only fallback would send an
// empty key for an empty-string foreignId.
const effectiveKey = (performer: DiscoveredPerformer): string =>
  performer.foreignId?.trim() ? performer.foreignId : performer.name;

function DiscoverRow({
  performer,
  rules,
  onBlock,
  onUnblock,
  onStar,
  onUnstar,
  onPurgeFlag,
}: DiscoverRowProps) {
  const [confirmingPurge, setConfirmingPurge] = useState(false);
  const [starRuleId, setStarRuleId] = useState('');
  const [confirmingRestrict, setConfirmingRestrict] = useState(false);

  const key = effectiveKey(performer);
  const selectedRule = rules.find((rule) => rule.id === Number(starRuleId));
  // Empty AllowedPerformers = unconstrained axis; starring into it would
  // silently restrict the rule (Ron ruling: WARN, never silent).
  const wouldRestrict =
    Boolean(selectedRule) &&
    (selectedRule?.allowedPerformers?.length ?? 0) === 0;

  const handleBlock = useCallback(() => {
    onBlock(key);
  }, [key, onBlock]);

  const handleUnblock = useCallback(() => {
    onUnblock(key);
  }, [key, onUnblock]);

  const handleStar = useCallback(() => {
    if (wouldRestrict && !confirmingRestrict) {
      // First click only surfaces the warning; the write needs a second
      // deliberate click via handleConfirmRestrict.
      setConfirmingRestrict(true);
      return;
    }

    setConfirmingRestrict(false);
    onStar(key, starRuleId ? Number(starRuleId) : undefined);
  }, [key, starRuleId, onStar, wouldRestrict, confirmingRestrict]);

  const handleCancelRestrict = useCallback(() => {
    setConfirmingRestrict(false);
  }, []);

  const handleUnstar = useCallback(() => {
    onUnstar(key);
  }, [key, onUnstar]);

  const handleAskPurge = useCallback(() => {
    setConfirmingPurge(true);
  }, []);

  const handleStarRuleChange = useCallback(
    (event: React.ChangeEvent<HTMLSelectElement>) => {
      setStarRuleId(event.target.value);
      // A rule change re-arms the WARN gate: every restriction gets its own
      // fresh two-click confirm, never carried across a rule switch.
      setConfirmingRestrict(false);
    },
    []
  );

  const handleCancelPurge = useCallback(() => {
    setConfirmingPurge(false);
  }, []);

  const handleConfirmPurge = useCallback(() => {
    setConfirmingPurge(false);
    onPurgeFlag(key, true);
  }, [key, onPurgeFlag]);

  return (
    <li className={styles.row}>
      {performer.imageUrl && (
        <img
          className={styles.image}
          src={performer.imageUrl}
          alt={performer.name}
          loading="lazy"
        />
      )}
      <div className={styles.info}>
        <span className={styles.name}>{performer.name}</span>
        <span className={styles.chips}>
          <span className={styles.chip}>{performer.gender}</span>
          {performer.ethnicity && (
            <span className={styles.chip}>{performer.ethnicity}</span>
          )}
        </span>
        <span className={styles.status}>
          {performer.isBlocked &&
            (performer.isPurgeFlagged
              ? translate('DiscoverStatusBlockedAndPurge')
              : translate('DiscoverStatusBlocked'))}
          {performer.isFavorite && translate('DiscoverStatusFavorite')}
          {performer.allowedInRules.length > 0 &&
            translate('DiscoverStatusAllowedIn', {
              rules: performer.allowedInRules.join(', '),
            })}
        </span>
      </div>
      <div className={styles.actions}>
        {performer.isBlocked ? (
          <button type="button" onClick={handleUnblock}>
            {translate('DiscoverUnblock')}
          </button>
        ) : (
          <button type="button" onClick={handleBlock}>
            {translate('DiscoverBlock')}
          </button>
        )}
        {performer.isFavorite ? (
          <button type="button" onClick={handleUnstar}>
            {translate('DiscoverUnstar')}
          </button>
        ) : (
          <span className={styles.starGroup}>
            <button type="button" onClick={handleStar}>
              {translate('DiscoverStar')}
            </button>
            {rules.length > 0 && (
              <select
                aria-label={translate('DiscoverAlsoAllowInRule')}
                value={starRuleId}
                onChange={handleStarRuleChange}
              >
                <option value="">{translate('DiscoverAlsoAllowInRule')}</option>
                {rules.map((rule) => (
                  <option key={rule.id} value={rule.id}>
                    {rule.name}
                  </option>
                ))}
              </select>
            )}
            {confirmingRestrict && wouldRestrict && selectedRule && (
              <span className={styles.confirm}>
                <span>
                  {translate('DiscoverRestrictWarning', {
                    rule: selectedRule.name,
                  })}
                </span>
                <button type="button" onClick={handleStar}>
                  {translate('DiscoverRestrictYes')}
                </button>
                <button type="button" onClick={handleCancelRestrict}>
                  {translate('Cancel')}
                </button>
              </span>
            )}
          </span>
        )}
        {performer.isBlocked &&
          !performer.isPurgeFlagged &&
          !confirmingPurge && (
            <button type="button" onClick={handleAskPurge}>
              {translate('DiscoverAlsoPurge')}
            </button>
          )}
        {confirmingPurge && (
          <span className={styles.confirm}>
            <span>{translate('DiscoverPurgeConfirm')}</span>
            <button type="button" onClick={handleConfirmPurge}>
              {translate('DiscoverPurgeYes')}
            </button>
            <button type="button" onClick={handleCancelPurge}>
              {translate('Cancel')}
            </button>
          </span>
        )}
      </div>
    </li>
  );
}

function DiscoverPerformers() {
  const [term, setTerm] = useState('');
  const [debouncedTerm, setDebouncedTerm] = useState('');
  const [actionError, setActionError] = useState(false);
  const { results, isFetching, isError, errorStatus, refetch } =
    useSceneFilterDiscoverSearch(debouncedTerm);
  // Only fetch rules once a search has run without error, so a disabled
  // deployment doesn't fire a guaranteed 403 on every settings-page load.
  const rules = useSceneFilterDiscoverRules(
    debouncedTerm.trim().length > 0 && !isError
  );
  const block = useSceneFilterDiscoverBlock();
  const unblock = useSceneFilterDiscoverUnblock();
  const purgeFlag = useSceneFilterDiscoverPurgeFlag();
  const star = useSceneFilterDiscoverStar();
  const unstar = useSceneFilterDiscoverUnstar();

  const handleTermChange = useCallback(
    (event: React.ChangeEvent<HTMLInputElement>) => {
      setTerm(event.target.value);
    },
    []
  );

  useEffect(() => {
    const timer = setTimeout(() => setDebouncedTerm(term), 300);
    return () => clearTimeout(timer);
  }, [term]);

  const refresh = useCallback(() => {
    refetch();
  }, [refetch]);

  const handleActionError = useCallback(() => {
    setActionError(true);
  }, []);

  const handleBlock = useCallback(
    (key: string) => {
      block.mutate({ key }, { onSuccess: refresh, onError: handleActionError });
    },
    [block, refresh, handleActionError]
  );

  const handleUnblock = useCallback(
    (key: string) => {
      unblock.mutate(
        { key },
        { onSuccess: refresh, onError: handleActionError }
      );
    },
    [unblock, refresh, handleActionError]
  );

  const handleStar = useCallback(
    (key: string, ruleId?: number) => {
      star.mutate(
        { key, ruleId },
        { onSuccess: refresh, onError: handleActionError }
      );
    },
    [star, refresh, handleActionError]
  );

  const handleUnstar = useCallback(
    (key: string) => {
      unstar.mutate(
        { key },
        { onSuccess: refresh, onError: handleActionError }
      );
    },
    [unstar, refresh, handleActionError]
  );

  const handlePurgeFlag = useCallback(
    (key: string, purge: boolean) => {
      purgeFlag.mutate(
        { key, purge, confirmed: true },
        { onSuccess: refresh, onError: handleActionError }
      );
    },
    [purgeFlag, refresh, handleActionError]
  );

  // 403 only means "feature off" — hide the panel. 429 / other failures
  // keep the input usable and say what actually happened.
  if (isError && errorStatus === 403 && debouncedTerm.trim().length > 0) {
    return <p className={styles.hint}>{translate('DiscoverDisabled')}</p>;
  }

  return (
    <div className={styles.wrapper}>
      <input
        className={styles.search}
        type="search"
        value={term}
        placeholder={translate('DiscoverSearchPlaceholder')}
        onChange={handleTermChange}
      />
      {isFetching && (
        <p className={styles.hint}>{translate('DiscoverSearching')}</p>
      )}
      {isError && errorStatus === 429 && (
        <p className={styles.hint}>{translate('DiscoverRateLimited')}</p>
      )}
      {isError && errorStatus !== 403 && errorStatus !== 429 && (
        <p className={styles.hint}>{translate('DiscoverError')}</p>
      )}
      {actionError && (
        <p className={styles.hint}>{translate('DiscoverActionError')}</p>
      )}
      {results.length > 0 && (
        <ul className={styles.list}>
          {results.map((performer) => (
            <DiscoverRow
              key={effectiveKey(performer)}
              performer={performer}
              rules={rules}
              onBlock={handleBlock}
              onUnblock={handleUnblock}
              onStar={handleStar}
              onUnstar={handleUnstar}
              onPurgeFlag={handlePurgeFlag}
            />
          ))}
        </ul>
      )}
    </div>
  );
}

export default DiscoverPerformers;

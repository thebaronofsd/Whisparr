import React, { useCallback, useState } from 'react';
import Button from 'Components/Link/Button';
import LoadingIndicator from 'Components/Loading/LoadingIndicator';
import { kinds, sizes } from 'Helpers/Props';
import translate from 'Utilities/String/translate';
import { PurgeReport, useSceneFilterPurge } from './useSceneFilterPurge';
import styles from './PurgePanel.module.css';

// Manual library-purge trigger. Flow:
// Idle -> [Scan for purge] -> Scanning (dry run) -> Preview (review list)
// -> [Confirm purge] -> Purging (real delete) -> Done
// [Cancel] at any preview step aborts back to Idle without deleting anything.
// This is also the manual-only path when PurgeAutoRun is disabled.
//
// Safety (hardening):
// - The dry run returns a previewId; Confirm sends it back so the backend
// deletes EXACTLY the reviewed set (refused if settings changed).
// - Confirm is disabled while errors > 0: the operator must never confirm a
// scan where some scenes failed evaluation (partial picture).
// - refusalReason / alreadyRunning from the backend are surfaced, not swallowed.

type Phase = 'idle' | 'scanning' | 'preview' | 'purging' | 'done';

interface PurgePanelProps {
  // Whether the purge feature is currently enabled in settings. When false the
  // scan button is disabled with a hint to enable it first.
  purgeEnabled: boolean;
}

export function PurgePanel({ purgeEnabled }: PurgePanelProps) {
  const { purge } = useSceneFilterPurge();
  const [phase, setPhase] = useState<Phase>('idle');
  const [report, setReport] = useState<PurgeReport | null>(null);
  const [error, setError] = useState<string | null>(null);

  const isBusy = phase === 'scanning' || phase === 'purging';

  const handleScan = useCallback(async () => {
    setPhase('scanning');
    setError(null);
    try {
      const data = await purge.mutateAsync({ dryRun: true });
      setReport(data);
      setPhase('preview');
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
      setPhase('idle');
    }
  }, [purge]);

  const handleConfirm = useCallback(async () => {
    if (!report?.previewId) {
      return; // no preview token — refuse to fire a blind real run
    }

    setPhase('purging');
    setError(null);
    try {
      const data = await purge.mutateAsync({
        dryRun: false,
        previewId: report.previewId,
      });
      setReport(data);
      setPhase('done');
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
      setPhase('preview');
    }
  }, [purge, report]);

  const handleCancel = useCallback(() => {
    setPhase('idle');
    setReport(null);
    setError(null);
  }, []);

  // Confirm is only allowed on a CLEAN scan: no evaluation errors, no
  // already-running refusal, and something to delete.
  const scanHasErrors = (report?.errors ?? 0) > 0;
  const canConfirm =
    !!report &&
    report.wouldPurge > 0 &&
    !scanHasErrors &&
    !report.alreadyRunning &&
    !report.refusalReason &&
    !isBusy;

  const skippedTotal = report
    ? report.skippedNoMetadata +
      report.skippedNoCredits +
      report.skippedUnresolvedCredits +
      report.skippedUnknownAge
    : 0;

  return (
    <div className={styles.container}>
      {!purgeEnabled && (
        <p className={styles.hint}>{translate('PurgeDisabledHint')}</p>
      )}

      {error && (
        <p className={styles.error}>
          {translate('PurgeError')}: {error}
        </p>
      )}

      {phase === 'idle' && (
        <Button
          kind={kinds.PRIMARY}
          size={sizes.MEDIUM}
          isDisabled={!purgeEnabled || isBusy}
          onPress={handleScan}
        >
          {translate('ScanForPurge')}
        </Button>
      )}

      {phase === 'scanning' && (
        <div className={styles.busy}>
          <LoadingIndicator />
          <span>{translate('PurgeScanning')}</span>
        </div>
      )}

      {phase === 'preview' && report && (
        <div className={styles.preview}>
          {report.refusalReason && (
            <p className={styles.error}>
              {translate('PurgeRefused')}: {report.refusalReason}
            </p>
          )}

          {scanHasErrors && (
            <p className={styles.error}>
              {translate('PurgeScanHasErrors', { count: report.errors })}
            </p>
          )}

          <div className={styles.summary}>
            <span className={styles.purgeCount}>
              {translate('WouldDeleteCount', { count: report.wouldPurge })}
            </span>
            {report.purgedOverride > 0 && (
              <span className={styles.overrideCount}>
                {translate('PurgeOverrideCount', {
                  count: report.purgedOverride,
                })}
              </span>
            )}
            <span className={styles.keptCount}>
              {translate('PurgeKeptSummary', {
                favorite: report.keptFavorite,
                exempt: report.keptExemptGenre,
              })}
            </span>
            {skippedTotal > 0 && (
              <span className={styles.keptCount}>
                {translate('PurgeSkippedSummary', { count: skippedTotal })}
              </span>
            )}
            {report.blockedPath > 0 && (
              <span className={styles.error}>
                {translate('PurgeBlockedPaths', { count: report.blockedPath })}
              </span>
            )}
          </div>

          {report.wouldPurge === 0 ? (
            <p className={styles.hint}>{translate('PurgeNothingToDelete')}</p>
          ) : (
            <>
              <p className={styles.listLabel}>
                {translate('PurgePreviewList')}
              </p>
              <ul className={styles.titleList}>
                {report.purgedTitles.map((title, index) => (
                  <li key={`${title}-${index}`} className={styles.titleItem}>
                    {title}
                  </li>
                ))}
              </ul>
              {report.wouldPurge > report.purgedTitles.length && (
                <p className={styles.hint}>
                  {translate('PurgeListTruncated', {
                    shown: report.purgedTitles.length,
                    total: report.wouldPurge,
                  })}
                </p>
              )}
            </>
          )}

          <div className={styles.actions}>
            <Button
              kind={kinds.DANGER}
              size={sizes.MEDIUM}
              isDisabled={!canConfirm}
              onPress={handleConfirm}
            >
              {translate('ConfirmPurge', { count: report.wouldPurge })}
            </Button>
            <Button
              kind={kinds.DEFAULT}
              size={sizes.MEDIUM}
              isDisabled={isBusy}
              onPress={handleCancel}
            >
              {translate('Cancel')}
            </Button>
          </div>
        </div>
      )}

      {phase === 'purging' && (
        <div className={styles.busy}>
          <LoadingIndicator />
          <span>{translate('PurgePurging')}</span>
        </div>
      )}

      {phase === 'done' && report && (
        <div className={styles.done}>
          {report.refusalReason && (
            <p className={styles.error}>
              {translate('PurgeRefused')}: {report.refusalReason}
            </p>
          )}
          <p className={styles.doneSummary}>
            {translate('PurgeDoneSummary', {
              purged: report.purged,
              errors: report.errors,
            })}
          </p>
          {report.blockedPath > 0 && (
            <p className={styles.hint}>
              {translate('PurgeBlockedPaths', { count: report.blockedPath })}
            </p>
          )}
          {report.skippedIdentityChanged > 0 && (
            <p className={styles.hint}>
              {translate('PurgeSkippedIdentityChanged', {
                count: report.skippedIdentityChanged,
              })}
            </p>
          )}
          <Button
            kind={kinds.DEFAULT}
            size={sizes.MEDIUM}
            onPress={handleCancel}
          >
            {translate('Done')}
          </Button>
        </div>
      )}
    </div>
  );
}

export default PurgePanel;

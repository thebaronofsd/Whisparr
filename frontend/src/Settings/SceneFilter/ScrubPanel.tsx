import React, { useCallback, useState } from 'react';
import Button from 'Components/Link/Button';
import LoadingIndicator from 'Components/Loading/LoadingIndicator';
import { kinds, sizes } from 'Helpers/Props';
import translate from 'Utilities/String/translate';
import { ScrubReport, useSceneFilterScrub } from './useSceneFilterScrub';
import styles from './ScrubPanel.module.css';

// Manual library-scrub trigger. Flow:
//   Idle -> [Scan for rejects] -> Scanning (dry run) -> Preview (review list)
//     -> [Confirm scrub] -> Scrubbing (real DB delete) -> Done
//   [Cancel] at any preview step aborts back to Idle without deleting anything.
//
// Safety:
//   - The dry run returns a previewId; Confirm sends it back so the backend
//     deletes EXACTLY the reviewed set (refused if settings changed).
//   - Confirm is disabled while errors > 0: the operator must never confirm a
//     scan where some scenes failed evaluation (partial picture).
//   - refusalReason / alreadyRunning from the backend are surfaced, not swallowed.
//   - The scrubber deletes DATABASE RECORDS only; media files are never touched.
type Phase = 'idle' | 'scanning' | 'preview' | 'scrubbing' | 'done';

interface ScrubPanelProps {
  // Whether the scene filter is currently enabled. When false the scan button
  // is disabled with a hint to enable it first (the scrubber refuses inert
  // configs anyway — this just surfaces it before the round trip).
  filterEnabled: boolean;
}

export function ScrubPanel({ filterEnabled }: ScrubPanelProps) {
  const { scrub } = useSceneFilterScrub();
  const [phase, setPhase] = useState<Phase>('idle');
  const [report, setReport] = useState<ScrubReport | null>(null);
  const [error, setError] = useState<string | null>(null);

  const isBusy = phase === 'scanning' || phase === 'scrubbing';

  const handleScan = useCallback(async () => {
    setPhase('scanning');
    setError(null);
    try {
      const data = await scrub.mutateAsync({ dryRun: true });
      setReport(data);
      setPhase('preview');
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
      setPhase('idle');
    }
  }, [scrub]);

  const handleConfirm = useCallback(async () => {
    if (!report?.previewId) {
      return; // no preview token — refuse to fire a blind real run
    }

    setPhase('scrubbing');
    setError(null);
    try {
      const data = await scrub.mutateAsync({
        dryRun: false,
        previewId: report.previewId,
      });
      setReport(data);
      setPhase('done');
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
      setPhase('preview');
    }
  }, [scrub, report]);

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
    report.wouldDelete > 0 &&
    !scanHasErrors &&
    !report.alreadyRunning &&
    !report.refusalReason &&
    !isBusy;

  return (
    <div className={styles.container}>
      {!filterEnabled && (
        <p className={styles.hint}>{translate('ScrubDisabledHint')}</p>
      )}

      {error && (
        <p className={styles.error}>
          {translate('ScrubError')}: {error}
        </p>
      )}

      {phase === 'idle' && (
        <Button
          kind={kinds.PRIMARY}
          size={sizes.MEDIUM}
          isDisabled={!filterEnabled || isBusy}
          onPress={handleScan}
        >
          {translate('ScanForRejects')}
        </Button>
      )}

      {phase === 'scanning' && (
        <div className={styles.busy}>
          <LoadingIndicator />
          <span>{translate('ScrubScanning')}</span>
        </div>
      )}

      {phase === 'preview' && report && (
        <div className={styles.preview}>
          {report.refusalReason && (
            <p className={styles.error}>
              {translate('ScrubRefused')}: {report.refusalReason}
            </p>
          )}

          {scanHasErrors && (
            <p className={styles.error}>
              {translate('ScrubScanHasErrors', { count: report.errors })}
            </p>
          )}

          <div className={styles.summary}>
            <span className={styles.deleteCount}>
              {translate('ScrubWouldDeleteCount', {
                count: report.wouldDelete,
              })}
            </span>
            <span className={styles.unknownCount}>
              {translate('ScrubKeptSummary', {
                kept: report.kept,
                unknown: report.unknownKept,
              })}
            </span>
            <span className={styles.unknownCount}>
              {translate('ScrubScannedSummary', { count: report.scanned })}
            </span>
          </div>

          {report.wouldDelete === 0 ? (
            <p className={styles.hint}>{translate('ScrubNothingToDelete')}</p>
          ) : (
            <>
              <p className={styles.listLabel}>
                {translate('ScrubPreviewList')}
              </p>
              <ul className={styles.titleList}>
                {report.candidateTitles.map((title, index) => (
                  <li key={`${title}-${index}`} className={styles.titleItem}>
                    {title}
                    {report.candidateReasons[index] && (
                      <span className={styles.titleReason}>
                        {report.candidateReasons[index]}
                      </span>
                    )}
                  </li>
                ))}
              </ul>
              {report.wouldDelete > report.candidateTitles.length && (
                <p className={styles.hint}>
                  {translate('ScrubListTruncated', {
                    shown: report.candidateTitles.length,
                    total: report.wouldDelete,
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
              {translate('ConfirmScrub', { count: report.wouldDelete })}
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

      {phase === 'scrubbing' && (
        <div className={styles.busy}>
          <LoadingIndicator />
          <span>{translate('ScrubScrubbing')}</span>
        </div>
      )}

      {phase === 'done' && report && (
        <div className={styles.done}>
          {report.refusalReason && (
            <p className={styles.error}>
              {translate('ScrubRefused')}: {report.refusalReason}
            </p>
          )}
          <p className={styles.doneSummary}>
            {translate('ScrubDoneSummary', {
              deleted: report.deleted,
              errors: report.errors,
            })}
          </p>
          {report.skippedVerdictChanged > 0 && (
            <p className={styles.hint}>
              {translate('ScrubSkippedVerdictChanged', {
                count: report.skippedVerdictChanged,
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

export default ScrubPanel;

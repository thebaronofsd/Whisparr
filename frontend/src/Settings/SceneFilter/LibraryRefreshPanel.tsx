import React, { useCallback, useState } from 'react';
import Button from 'Components/Link/Button';
import LoadingIndicator from 'Components/Loading/LoadingIndicator';
import { kinds, sizes } from 'Helpers/Props';
import translate from 'Utilities/String/translate';
import {
  LibraryRefreshReport,
  useSceneFilterLibraryRefresh,
} from './useSceneFilterLibraryRefresh';
import styles from './LibraryRefreshPanel.module.css';

// Full-library rescan trigger (F3 v2). Ron ruling 2026-12-27: explicit BUTTON —
// a manual administrative action, NOT automatic-on-purge, and NOT per-movie.
// Flow:
// Idle -> [Preview] -> Previewing (dry run, nothing sent) -> Preview (review)
// -> [Rescan now] -> Refreshing (real rescan) -> Done.
// [Cancel] at any preview step aborts back to Idle.
//
// Purpose: forces Plex to rescan its movie sections at the section-root level
// so removed scenes drop out of the media server library. Emby/Jellyfin
// rescan is blocked (no library-root primitive without a new shared proxy
// method) and is reported as skipped, never claimed.
//
// Safety:
// - Dry run previews which sections/locations would be rescanned; nothing sent.
// - Real run is best-effort: a throwing server is reported as a failure, never
//   propagated (the backend wraps each server in try/catch).
// - noServerConfigured is surfaced, never swallowed into a silent success.

type Phase = 'idle' | 'previewing' | 'preview' | 'refreshing' | 'done';

export function LibraryRefreshPanel() {
  const { refresh } = useSceneFilterLibraryRefresh();
  const [phase, setPhase] = useState<Phase>('idle');
  const [report, setReport] = useState<LibraryRefreshReport | null>(null);
  const [error, setError] = useState<string | null>(null);

  const isBusy = phase === 'previewing' || phase === 'refreshing';

  const handlePreview = useCallback(async () => {
    setPhase('previewing');
    setError(null);
    try {
      const data = await refresh.mutateAsync({ dryRun: true });
      setReport(data);
      setPhase('preview');
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
      setPhase('idle');
    }
  }, [refresh]);

  const handleRefresh = useCallback(async () => {
    setPhase('refreshing');
    setError(null);
    try {
      const data = await refresh.mutateAsync({ dryRun: false });
      setReport(data);
      setPhase('done');
    } catch (err) {
      setError(err instanceof Error ? err.message : String(err));
      setPhase('preview');
    }
  }, [refresh]);

  const handleCancel = useCallback(() => {
    setPhase('idle');
    setReport(null);
    setError(null);
  }, []);

  const canRescan =
    report !== null &&
    !report.noServerConfigured &&
    !report.enumerationFailed &&
    !report.alreadyRunning &&
    report.serversFailed === 0 &&
    report.previewSections.length > 0;

  // Distinct Plex servers that actually contributed a preview location on the
  // dry run — taken from the backend's authoritative counter, NOT re-derived by
  // parsing previewSections display strings (server names may contain ':' or
  // collide). Falls back to 0 when absent (e.g. a real, non-dry run).
  const previewServerCount = report?.plexServersWithPreviewLocations ?? 0;

  return (
    <div className={styles.container}>
      {error && (
        <p className={styles.error}>
          {translate('LibraryRefreshError')}: {error}
        </p>
      )}

      {phase === 'idle' && (
        <Button
          kind={kinds.PRIMARY}
          size={sizes.MEDIUM}
          isDisabled={isBusy}
          onPress={handlePreview}
        >
          {translate('LibraryRefreshPreview')}
        </Button>
      )}

      {phase === 'previewing' && (
        <div className={styles.busy}>
          <LoadingIndicator />
          <span>{translate('LibraryRefreshPreviewing')}</span>
        </div>
      )}

      {phase === 'preview' && report && (
        <div className={styles.preview}>
          {report.alreadyRunning && (
            <p className={styles.warning}>
              {translate('LibraryRefreshAlreadyRunning')}
            </p>
          )}

          {report.enumerationFailed && (
            <p className={styles.warning}>
              {translate('LibraryRefreshEnumerationFailed')}
            </p>
          )}

          {report.noServerConfigured && (
            <p className={styles.warning}>
              {translate('LibraryRefreshNoServer')}
            </p>
          )}

          {report.plexServersAttempted === 0 &&
            !report.noServerConfigured &&
            !report.enumerationFailed &&
            !report.alreadyRunning && (
              <p className={styles.hint}>{translate('LibraryRefreshNoPlex')}</p>
            )}

          {report.previewSections.length > 0 && (
            <div className={styles.summary}>
              <span className={styles.refreshCount}>
                {translate('LibraryRefreshPreviewSummary', {
                  locations: report.previewSections.length,
                  servers: previewServerCount,
                })}
              </span>
              <ul className={styles.failureList}>
                {report.previewSections.map((section, index) => (
                  <li key={index} className={styles.failureItem}>
                    {section}
                  </li>
                ))}
              </ul>
            </div>
          )}

          {/* "No movie sections found" is only honest when the empty preview is a
              genuinely empty library, NOT when discovery threw (serversFailed > 0)
              — in that case the failure block below already explains it. */}
          {report.previewSections.length === 0 &&
            report.plexServersAttempted > 0 &&
            report.serversFailed === 0 && (
              <p className={styles.hint}>
                {translate('LibraryRefreshNothing')}
              </p>
            )}

          {report.embyServersSkipped > 0 && (
            <p className={styles.hint}>
              {translate('LibraryRefreshEmbyDeferred', {
                count: report.embyServersSkipped,
              })}
            </p>
          )}

          {report.serversFailed > 0 && (
            <div className={styles.failures}>
              <p className={styles.error}>
                {translate('LibraryRefreshFailedServers', {
                  count: report.serversFailed,
                })}
              </p>
              <ul className={styles.failureList}>
                {report.failedServers.map((failure, index) => (
                  <li key={index} className={styles.failureItem}>
                    {failure}
                  </li>
                ))}
              </ul>
            </div>
          )}

          {report.skippedServers.map((skipped, index) => (
            <p key={index} className={styles.hint}>
              {skipped}
            </p>
          ))}

          <div className={styles.actions}>
            <Button
              kind={kinds.PRIMARY}
              size={sizes.MEDIUM}
              isDisabled={isBusy || !canRescan}
              onPress={handleRefresh}
            >
              {translate('LibraryRefreshConfirm')}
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

      {phase === 'refreshing' && (
        <div className={styles.busy}>
          <LoadingIndicator />
          <span>{translate('LibraryRefreshRefreshing')}</span>
        </div>
      )}

      {phase === 'done' && report && (
        <div className={styles.done}>
          {report.alreadyRunning && (
            <p className={styles.warning}>
              {translate('LibraryRefreshAlreadyRunning')}
            </p>
          )}

          {report.enumerationFailed && (
            <p className={styles.warning}>
              {translate('LibraryRefreshEnumerationFailed')}
            </p>
          )}

          {report.noServerConfigured && (
            <p className={styles.warning}>
              {translate('LibraryRefreshNoServer')}
            </p>
          )}

          {report.statusNote && (
            <p className={styles.doneSummary}>{report.statusNote}</p>
          )}

          {report.embyServersSkipped > 0 && (
            <p className={styles.hint}>
              {translate('LibraryRefreshEmbyDeferred', {
                count: report.embyServersSkipped,
              })}
            </p>
          )}

          {report.serversFailed > 0 && (
            <div className={styles.failures}>
              <p className={styles.error}>
                {translate('LibraryRefreshFailedServers', {
                  count: report.serversFailed,
                })}
              </p>
              <ul className={styles.failureList}>
                {report.failedServers.map((failure, index) => (
                  <li key={index} className={styles.failureItem}>
                    {failure}
                  </li>
                ))}
              </ul>
            </div>
          )}

          {report.skippedServers.map((skipped, index) => (
            <p key={index} className={styles.hint}>
              {skipped}
            </p>
          ))}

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

export default LibraryRefreshPanel;

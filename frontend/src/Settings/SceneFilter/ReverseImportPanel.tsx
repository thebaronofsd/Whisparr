import React, { useCallback, useState } from 'react';
import Button from 'Components/Link/Button';
import { kinds, sizes } from 'Helpers/Props';
import translate from 'Utilities/String/translate';
import {
  ReverseImportReportItem,
  useSceneFilterReverseImport,
} from './useSceneFilterReverseImport';
import styles from './ReverseImportPanel.module.css';

type ActionName =
  | 'import'
  | 'ignore'
  | 'updateRetryDecision'
  | 'deleteReviewed';

interface ItemRowProps {
  item: ReverseImportReportItem;
  onAction: (
    item: ReverseImportReportItem,
    action: ActionName,
    hardDeleteConsent?: boolean
  ) => void;
}

// Per-item row: hard-delete consent lives HERE (scoped to this row, reset
// after each delete) and Delete-reviewed requires an explicit confirm step
// echoing the item title before the request fires. No one-click delete.
function ReverseImportItemRow({ item, onAction }: ItemRowProps) {
  const [pendingDelete, setPendingDelete] = useState(false);
  const [hardDeleteConsent, setHardDeleteConsent] = useState(false);

  const handleImport = useCallback(
    () => onAction(item, 'import'),
    [item, onAction]
  );
  const handleIgnore = useCallback(
    () => onAction(item, 'ignore'),
    [item, onAction]
  );
  const handleUpdate = useCallback(
    () => onAction(item, 'updateRetryDecision'),
    [item, onAction]
  );
  const handleAskDelete = useCallback(() => setPendingDelete(true), []);
  const handleCancelDelete = useCallback(() => {
    setPendingDelete(false);
    setHardDeleteConsent(false);
  }, []);
  const handleConsentChange = useCallback(
    (e: React.ChangeEvent<HTMLInputElement>) =>
      setHardDeleteConsent(e.target.checked),
    []
  );
  const handleConfirmDelete = useCallback(() => {
    onAction(item, 'deleteReviewed', hardDeleteConsent);
    setPendingDelete(false);
    setHardDeleteConsent(false);
  }, [item, onAction, hardDeleteConsent]);

  if (pendingDelete) {
    return (
      <div className={styles.item}>
        <div className={styles.itemTitle}>
          {translate('ReverseImportDeleteConfirmTitle')}:{' '}
          {item.title ?? item.ratingKey}
        </div>
        <div className={styles.itemMeta}>{item.resolvedPath}</div>
        <label className={styles.consent}>
          <input
            type="checkbox"
            checked={hardDeleteConsent}
            onChange={handleConsentChange}
          />
          {translate('ReverseImportHardDeleteConsent')}
        </label>
        <div className={styles.row}>
          <Button
            kind={kinds.DANGER}
            size={sizes.MEDIUM}
            onPress={handleConfirmDelete}
          >
            {translate('ReverseImportDeleteReviewed')}
          </Button>
          <Button
            kind={kinds.DEFAULT}
            size={sizes.MEDIUM}
            onPress={handleCancelDelete}
          >
            {translate('Cancel')}
          </Button>
        </div>
      </div>
    );
  }

  return (
    <div className={styles.item}>
      <div className={styles.itemTitle}>
        {item.title ?? item.ratingKey} {item.year ? `(${item.year})` : ''}
      </div>
      <div className={styles.itemMeta}>
        {item.classification} — {item.reason ?? ''}
      </div>
      <div className={styles.itemMeta}>
        {item.resolvedPath ?? translate('ReverseImportUnresolvedPath')}
      </div>
      <div className={styles.row}>
        {item.resolvedPath && (
          <Button
            kind={kinds.DEFAULT}
            size={sizes.MEDIUM}
            onPress={handleImport}
          >
            {translate('Import')}
          </Button>
        )}
        <Button kind={kinds.DEFAULT} size={sizes.MEDIUM} onPress={handleIgnore}>
          {translate('Ignore')}
        </Button>
        {item.resolvedPath && (
          <Button
            kind={kinds.DEFAULT}
            size={sizes.MEDIUM}
            onPress={handleUpdate}
          >
            {translate('ReverseImportUpdateRetry')}
          </Button>
        )}
        {item.resolvedPath && (
          <Button
            kind={kinds.DEFAULT}
            size={sizes.MEDIUM}
            onPress={handleAskDelete}
          >
            {translate('ReverseImportDeleteReviewed')}
          </Button>
        )}
      </div>
    </div>
  );
}

// F4 Plex -> Whisparr reverse import. Scan is read-only; every mutation is an
// explicit per-item action. Unresolved paths are report-only (no delete
// offered). Delete-reviewed requires a confirm step echoing the title, and
// hard-delete consent is per-item and reset after each delete.
export function ReverseImportPanel() {
  const { scan, reportItems, refetchReport, act } =
    useSceneFilterReverseImport();
  const [notice, setNotice] = useState<string | null>(null);

  const handleScan = useCallback(async () => {
    try {
      const data = await scan.mutateAsync({});
      setNotice(
        data.statusNote ??
          `Scanned ${data.itemsScanned} item(s); ${data.unresolvedPaths} unresolved.`
      );
      await refetchReport();
    } catch (err) {
      setNotice(err instanceof Error ? err.message : String(err));
    }
  }, [scan, refetchReport]);

  const handleAction = useCallback(
    async (
      item: ReverseImportReportItem,
      action: ActionName,
      hardDeleteConsent = false
    ) => {
      try {
        await act.mutateAsync({
          ratingKey: item.ratingKey,
          action,
          expectedPath: item.resolvedPath,
          expectedSize: item.fileSize,
          expectedMtimeUtc: item.lastWriteTimeUtc,
          hardDeleteConsent:
            action === 'deleteReviewed' ? hardDeleteConsent : false,
          confirmed: action === 'deleteReviewed' ? true : undefined,
        });
        setNotice(`${action} applied to ${item.title ?? item.ratingKey}.`);
        await refetchReport();
      } catch (err) {
        setNotice(err instanceof Error ? err.message : String(err));
      }
    },
    [act, refetchReport]
  );

  return (
    <div className={styles.root}>
      <div className={styles.row}>
        <Button
          kind={kinds.PRIMARY}
          size={sizes.MEDIUM}
          isDisabled={scan.isPending}
          onPress={handleScan}
        >
          {translate('ReverseImportScan')}
        </Button>
      </div>
      {notice && <div>{notice}</div>}
      <div className={styles.list}>
        {reportItems.map((item) => (
          <ReverseImportItemRow
            key={item.ratingKey}
            item={item}
            onAction={handleAction}
          />
        ))}
      </div>
    </div>
  );
}

export default ReverseImportPanel;

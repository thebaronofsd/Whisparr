import useApiMutation from 'Helpers/Hooks/useApiMutation';
import useApiQuery from 'Helpers/Hooks/useApiQuery';

export interface ReverseImportReportItem {
  id: number;
  ratingKey: string;
  title: string | null;
  year: number | null;
  resolvedPath: string | null;
  classification: string;
  reason: string | null;
  fileSize: number | null;
  lastWriteTimeUtc: string | null;
  ignored: boolean;
  hardDeleteConsent: boolean;
  lastScanUtc: string;
  updatedUtc: string;
}

export interface ReverseImportScanReport {
  enabled: boolean;
  alreadyRunning: boolean;
  enumerationFailed: boolean;
  lastScanUtc: string | null;
  serversAttempted: number;
  serversSucceeded: number;
  itemsScanned: number;
  itemsPersisted: number;
  unresolvedPaths: number;
  failedServers: string[];
  statusNote: string | null;
}

export interface ReverseImportActionResult {
  success: boolean;
  error?: string | null;
  classification?: string | null;
  reason?: string | null;
  refused?: boolean;
}

export interface ReverseImportActionRequest {
  ratingKey: string;
  action: 'import' | 'ignore' | 'updateRetryDecision' | 'deleteReviewed';
  expectedPath?: string | null;
  expectedSize?: number | null;
  expectedMtimeUtc?: string | null;
  hardDeleteConsent?: boolean;
  confirmed?: boolean;
}

export const useSceneFilterReverseImport = () => {
  const scan = useApiMutation<ReverseImportScanReport, Record<string, never>>({
    method: 'POST',
    path: '/sceneFilterReverseImport/scan',
  });

  const { data: reportItems, refetch } = useApiQuery<ReverseImportReportItem[]>(
    {
      path: '/sceneFilterReverseImport/report',
    }
  );

  const act = useApiMutation<
    ReverseImportActionResult,
    ReverseImportActionRequest
  >({
    method: 'POST',
    path: (data) =>
      `/sceneFilterReverseImport/${data.ratingKey}/${data.action}`,
  });

  return { scan, reportItems: reportItems ?? [], refetchReport: refetch, act };
};

export default useSceneFilterReverseImport;

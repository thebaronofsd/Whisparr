import useApiMutation from 'Helpers/Hooks/useApiMutation';

// The purge report returned by POST /sceneFilterSettings/purge. Mirrors the
// backend PurgeReport. `wouldPurge` is the count for BOTH dry and real runs;
// `purged` is only set on a real (non-dry) run.
//
// Safety contract (hardening):
// - A dry run (preview) mints `previewId`. A real run MUST pass it back;
// the backend refuses if settings changed or a target no longer qualifies.
// - `errors` > 0 means some scenes failed evaluation — the UI must gate the
// Confirm button on a clean scan so the operator never confirms a partial
// picture.
// - `refusalReason` explains why a real run did nothing (expired preview,
// settings changed, already running, disabled, no favorites).
export interface PurgeReport {
  filesScanned: number;
  scenesEligible: number;
  keptFavorite: number;
  keptExemptGenre: number;
  purgedOverride: number;
  wouldPurge: number;
  purged: number;
  errors: number;
  skippedNoMetadata: number;
  skippedNoCredits: number;
  skippedUnresolvedCredits: number;
  skippedUnknownAge: number;
  blockedPath: number;
  skippedIdentityChanged: number;
  dryRun: boolean;
  previewId: string | null;
  settingsHash: string | null;
  alreadyRunning: boolean;
  refusalReason: string | null;
  purgedTitles: string[];
  exemptTitles: string[];
  favoriteTitles: string[];
  overrideTitles: string[];
  blockedPathTitles: string[];
}

export interface PurgeRequest {
  dryRun: boolean;
  previewId?: string;
}

// Manual trigger for the library purge. `mutate({ dryRun: true })` runs a
// non-destructive scan and returns a previewId; `mutate({ dryRun: false,
// previewId })` performs the real delete bound to that exact preview. The
// backend defaults to dry-run when the flag is absent, so a real run must
// always be explicit.
export const useSceneFilterPurge = () => {
  const purge = useApiMutation<PurgeReport, PurgeRequest>({
    method: 'POST',
    path: '/sceneFilterSettings/purge',
  });

  return {
    purge,
    isPurging: purge.isPending,
  };
};

export default useSceneFilterPurge;

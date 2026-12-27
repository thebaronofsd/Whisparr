import useApiMutation from 'Helpers/Hooks/useApiMutation';

// The scrub report returned by POST /sceneFilterSettings/scrub. Mirrors the
// backend ScrubReport. `wouldDelete` is the count for a dry run; `deleted` is
// only set on a real run. `unknownKept` counts scenes held under unknown-data
// policy — they are reported, NEVER deleted.
//
// Safety contract:
//   - A dry run (preview) mints `previewId`. A real run MUST pass it back;
//     the backend refuses if settings changed or the reviewed set drifted.
//   - `errors` > 0 means some scenes failed evaluation — the UI must gate the
//     Confirm button on a clean scan so the operator never confirms a partial
//     picture.
//   - `refusalReason` explains why a run did nothing (expired preview,
//     settings changed, already running, breaker tripped, inert config).
export interface ScrubReport {
  dryRun: boolean;
  scanned: number;
  kept: number;
  wouldDelete: number;
  deleted: number;
  unknownKept: number;
  skippedVerdictChanged: number;
  errors: number;
  alreadyRunning: boolean;
  previewId: string | null;
  settingsHash: string | null;
  refusalReason: string | null;
  candidateTitles: string[];
  candidateReasons: string[];
}

export interface ScrubRequest {
  dryRun: boolean;
  previewId?: string;
}

// Manual trigger for the library scrub. `mutate({ dryRun: true })` runs a
// non-destructive scan and returns a previewId; `mutate({ dryRun: false,
// previewId })` performs the real DB delete bound to that exact preview. The
// backend defaults to dry-run when the flag is absent, so a real run must
// always be explicit. The scrubber deletes DB records only — media files are
// never touched by this endpoint.
export const useSceneFilterScrub = () => {
  const scrub = useApiMutation<ScrubReport, ScrubRequest>({
    method: 'POST',
    path: '/sceneFilterSettings/scrub',
  });

  return {
    scrub,
    isScrubbing: scrub.isPending,
  };
};

export default useSceneFilterScrub;

import useApiMutation from 'Helpers/Hooks/useApiMutation';

// The full-library rescan report returned by
// POST /sceneFilterSettings/refreshLibrary (F3 v2). This is a deliberate
// administrative FULL-LIBRARY rescan — NOT per-movie: no title counts, no
// per-title Emby "Deleted" (purge already notifies via the automatic event
// chain). A dry run previews which Plex sections/locations would be rescanned
// (nothing sent); a real run calls the Plex section-refresh endpoint per
// location root.
//
// Safety contract:
// - `noServerConfigured` => fail-open: the backend reports it and sends
//   nothing; the UI must surface it, never imply a rescan happened.
// - `serversFailed` / `failedServers` => best-effort: a throwing server is
//   recorded, never propagated; the UI shows which servers failed.
// - `embyServersSkipped` / `skippedServers` => Emby/Jellyfin rescan is blocked
//   (no library-root primitive in MediaBrowserProxy without a new shared
//   method); Emby servers are reported as skipped, never claimed rescanned.
// - `previewSections` => dry-run only: "Plex:<name>: section <id> -> <path>".
export interface LibraryRefreshReport {
  dryRun: boolean;
  alreadyRunning: boolean;
  enumerationFailed: boolean;
  noServerConfigured: boolean;
  plexServersAttempted: number;
  plexServersSucceeded: number;
  // Distinct Plex servers that actually contributed a preview location on the
  // dry run. Authoritative count for the preview summary — do NOT re-derive by
  // parsing previewSections display strings (server names may contain ':' or
  // collide). Absent from a real (non-dry) run, hence optional.
  plexServersWithPreviewLocations?: number;
  embyServersSkipped: number;
  sectionsRescanned: number;
  locationsRefreshed: number;
  serversFailed: number;
  statusNote: string | null;
  failedServers: string[];
  skippedServers: string[];
  previewSections: string[];
}

export interface LibraryRefreshRequest {
  dryRun: boolean;
}

// Manual trigger for the full-library rescan (Ron ruling 2026-12-27: explicit
// BUTTON, manual action — NOT automatic-on-purge). `mutate({ dryRun: true })`
// runs a non-sending preview; `mutate({ dryRun: false })` performs the real
// rescan. The backend defaults to dry-run when the flag is absent, so a real
// run must always be explicit.
export const useSceneFilterLibraryRefresh = () => {
  const refresh = useApiMutation<LibraryRefreshReport, LibraryRefreshRequest>({
    method: 'POST',
    path: '/sceneFilterSettings/refreshLibrary',
  });

  return {
    refresh,
    isRefreshing: refresh.isPending,
  };
};

export default useSceneFilterLibraryRefresh;

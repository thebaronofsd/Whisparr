import useApiMutation from 'Helpers/Hooks/useApiMutation';
import useApiQuery from 'Helpers/Hooks/useApiQuery';

export interface DiscoveredPerformer {
  name: string;
  foreignId: string | null;
  tpdbId: string | null;
  imageUrl: string | null;
  gender: string;
  ethnicity: string | null;
  isBlocked: boolean;
  isPurgeFlagged: boolean;
  isFavorite: boolean;
  allowedInRules: string[];
}

export interface DiscoverActionRequest {
  key: string;
  ruleId?: number;
  purge?: boolean;
  confirmed?: boolean;
}

export interface DiscoverRule {
  id: number;
  name: string;
  enabled: boolean;
  allowedPerformers: string[];
}

// F6: TPDB-only discovery. Search is proxied + rate-limited + cached
// server-side and is off unless WHISPARR_SCENE_FILTER_DISCOVER_ENABLED=true;
// a 403 (disabled) surfaces as an error and the panel hides itself.
export const useSceneFilterDiscoverSearch = (term: string) => {
  const trimmed = term.trim();

  const { data, isFetching, isError, error, refetch } = useApiQuery<
    DiscoveredPerformer[]
  >({
    path: '/sceneFilterDiscover/search',
    queryParams: { q: trimmed },
    queryOptions: {
      enabled: trimmed.length > 0,
      retry: false,
    },
  });

  return {
    results: data ? [...data] : [],
    isFetching,
    isError,
    errorStatus: error?.statusCode,
    refetch,
  };
};

export const useSceneFilterDiscoverRules = (enabled: boolean) => {
  const { data } = useApiQuery<DiscoverRule[]>({
    path: '/sceneFilterDiscover/rules',
    queryOptions: { enabled, retry: false },
  });

  return data ? [...data] : [];
};

const useDiscoverAction = (path: string) =>
  useApiMutation<unknown, DiscoverActionRequest>({
    method: 'POST',
    path,
  });

export const useSceneFilterDiscoverBlock = () =>
  useDiscoverAction('/sceneFilterDiscover/block');

export const useSceneFilterDiscoverUnblock = () =>
  useDiscoverAction('/sceneFilterDiscover/unblock');

export const useSceneFilterDiscoverPurgeFlag = () =>
  useDiscoverAction('/sceneFilterDiscover/purgeFlag');

export const useSceneFilterDiscoverStar = () =>
  useDiscoverAction('/sceneFilterDiscover/star');

export const useSceneFilterDiscoverUnstar = () =>
  useDiscoverAction('/sceneFilterDiscover/unstar');

import useApiQuery from 'Helpers/Hooks/useApiQuery';

export interface SceneFilterGenresResponse {
  genres: string[];
}

// Distinct genre names already present in the library, sorted A–Z.
// Backs the scene-type picker dropdown. The metadata source exposes no
// popularity metric, so ordering is alphabetical.
export const useSceneFilterGenres = (): string[] => {
  const { data } = useApiQuery<SceneFilterGenresResponse>({
    path: '/sceneFilterSettings/genres',
  });

  return data?.genres ?? [];
};

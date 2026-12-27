import useApiQuery from 'Helpers/Hooks/useApiQuery';

export interface PerformerSuggestion {
  name: string;
  foreignId: string | null;
  sceneCount: number;
}

// Library-backed performer autocomplete. The endpoint returns a bare JSON array
// (GET /sceneFilterSettings/performerSuggestions). Only performers present in
// scenes that have local files, most frequent first. `term` empty => the top of
// the list (a useful starting point before typing). Debouncing is the caller's
// job (the typeahead component debounces the input).
export const usePerformerSuggestions = (
  term: string,
  enabled: boolean = true
): PerformerSuggestion[] => {
  const { data } = useApiQuery<PerformerSuggestion[]>({
    path: '/sceneFilterSettings/performerSuggestions',
    queryParams: { term, limit: 15 },
    queryOptions: { enabled },
  });

  // react-query hands back a readonly array; return a mutable copy so callers
  // can map/filter/slice without fighting the type.
  return data ? [...data] : [];
};

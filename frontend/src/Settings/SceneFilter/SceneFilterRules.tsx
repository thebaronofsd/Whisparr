import React, { useCallback } from 'react';
import useApiMutation from 'Helpers/Hooks/useApiMutation';
import useApiQuery from 'Helpers/Hooks/useApiQuery';
import translate from 'Utilities/String/translate';

export interface SceneFilterRule {
  id: number;
  name: string;
  enabled: boolean;
  allowedSceneTypes: string[];
  allowedPerformers: string[];
  allowedGenders: string[];
  excludedGenders: string[];
  excludedEthnicities: string[];
  ethnicityOverrides: string[];
  requiredBreastType?: string | null;
  minimumCupRank?: number | null;
  compositionMinFemale?: number | null;
  compositionMaxFemale?: number | null;
  compositionMinMale?: number | null;
  compositionMaxMale?: number | null;
  deniedSceneTypes: string[];
  deniedPerformers: string[];
  unlinkedCreditsPolicy?: string | null;
  unsetAttributePolicy?: string | null;
  sceneTypeUnknownPolicy?: string | null;
}

// F1: rule cards + Add Rule. Thin CRUD over /sceneFilterRules; globals
// stay on /sceneFilterSettings/1. Cards surface state and enable/delete;
// per-rule predicate editing is a follow-up editor (see REPORT open items).
function SceneFilterRules() {
  const {
    data: rules,
    refetch,
    isError,
  } = useApiQuery<SceneFilterRule[]>({
    path: '/sceneFilterRules',
  });

  const addRule = useApiMutation<SceneFilterRule, Omit<SceneFilterRule, 'id'>>({
    method: 'POST',
    path: '/sceneFilterRules',
    mutationOptions: { onSuccess: () => refetch() },
  });

  const removeRule = useApiMutation<void, number>({
    method: 'DELETE',
    path: (id: number) => `/sceneFilterRules/${id}`,
    mutationOptions: { onSuccess: () => refetch() },
  });

  const handleDelete = useCallback(
    (event: React.MouseEvent<HTMLButtonElement>) => {
      removeRule.mutate(Number(event.currentTarget.dataset.id));
    },
    [removeRule]
  );

  const handleAdd = useCallback(() => {
    addRule.mutate({
      name: translate('SceneFilterNewRule'),
      enabled: true,
      allowedSceneTypes: [],
      allowedPerformers: [],
      allowedGenders: [],
      excludedGenders: [],
      excludedEthnicities: [],
      ethnicityOverrides: [],
      deniedSceneTypes: [],
      deniedPerformers: [],
    });
  }, [addRule]);

  return (
    <div>
      <h3>{translate('SceneFilterRules')}</h3>
      {isError && <p>{translate('SceneFilterRulesLoadFailed')}</p>}
      {(rules ?? []).map((rule) => (
        <div key={rule.id} data-testid={`scene-filter-rule-${rule.id}`}>
          <strong>{rule.name}</strong>{' '}
          <span>
            {rule.enabled ? translate('Enabled') : translate('Disabled')}
          </span>{' '}
          <button type="button" data-id={rule.id} onClick={handleDelete}>
            {translate('Delete')}
          </button>
        </div>
      ))}
      <button type="button" onClick={handleAdd}>
        {translate('SceneFilterAddRule')}
      </button>
    </div>
  );
}

export default SceneFilterRules;

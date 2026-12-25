import React, { SyntheticEvent, useCallback, useState } from 'react';
import { ChangeEvent } from 'react-autosuggest';
import { useDebounce } from 'use-debounce';
import AutoSuggestInput from 'Components/Form/AutoSuggestInput';
import translate from 'Utilities/String/translate';
import {
  PerformerSuggestion,
  usePerformerSuggestions,
} from './usePerformerSuggestions';
import styles from './PerformerTypeahead.module.css';

interface PerformerTypeaheadProps {
  // Called with the chosen performer's display name AND verified foreign id
  // (null when the library record carries none). Callers should store the
  // foreign id when present — display names can collide; foreign ids are
  // identity-grade (C-2/C-7).
  onPick: (name: string, foreignId: string | null) => void;
  placeholder?: string;
}

// Async typeahead that sources performer names from the local library (via
// /sceneFilterSettings/performerSuggestions). As the user types, matching
// performers pop up; picking one (click or Enter) calls onPick. This sits ABOVE
// the free-text tag input so custom entries remain possible — the typeahead is
// an accelerator, not a restriction.
function PerformerTypeahead({ onPick, placeholder }: PerformerTypeaheadProps) {
  const [value, setValue] = useState('');
  const [debouncedTerm] = useDebounce(value, 200);

  // Fetch library-backed suggestions for the debounced term. Empty term => the
  // most frequent performers in the library (a useful starting point).
  const suggestions = usePerformerSuggestions(debouncedTerm);

  const handleInputChange = useCallback(
    (_event: SyntheticEvent, { newValue }: ChangeEvent) => {
      // react-autosuggest may hand back a non-string (e.g. an object) on some
      // input methods; coerce to a plain string for the controlled value.
      const text =
        typeof newValue === 'string'
          ? newValue
          : newValue == null
            ? ''
            : String(newValue);
      setValue(text);
    },
    []
  );

  const handleSuggestionSelected = useCallback(
    (
      _event: SyntheticEvent,
      { suggestion }: { suggestion: PerformerSuggestion }
    ) => {
      onPick(suggestion.name, suggestion.foreignId);
      setValue('');
    },
    [onPick]
  );

  const getSuggestionValue = useCallback(
    (suggestion: PerformerSuggestion) => suggestion.name,
    []
  );

  const renderSuggestion = useCallback(
    (suggestion: PerformerSuggestion) => (
      <div className={styles.suggestion}>
        <span className={styles.suggestionName}>{suggestion.name}</span>
        {suggestion.sceneCount > 0 ? (
          <span className={styles.suggestionCount}>
            {suggestion.sceneCount} scene{suggestion.sceneCount === 1 ? '' : 's'}
          </span>
        ) : null}
      </div>
    ),
    []
  );

  const shouldRenderSuggestions = useCallback(() => true, []);

  const handleInputBlur = useCallback(() => {
    // Delay clearing so a click on a suggestion registers before we reset.
    setTimeout(() => setValue(''), 150);
  }, []);

  const handleSuggestionsClearRequested = useCallback(() => {}, []);

  // Suggestions are controlled by the async hook; react-autosuggest still
  // requires a fetch callback, which is a no-op here.
  const handleSuggestionsFetchRequested = useCallback(() => {}, []);

  return (
    <div className={styles.wrapper}>
      <AutoSuggestInput<PerformerSuggestion>
        name="performerTypeahead"
        className={styles.input}
        inputContainerClassName={styles.container}
        placeholder={placeholder ?? translate('AddPerformer')}
        value={value}
        suggestions={suggestions}
        getSuggestionValue={getSuggestionValue}
        renderSuggestion={renderSuggestion}
        shouldRenderSuggestions={shouldRenderSuggestions}
        focusInputOnSuggestionClick={false}
        onInputChange={handleInputChange}
        onSuggestionSelected={handleSuggestionSelected}
        onInputBlur={handleInputBlur}
        onSuggestionsFetchRequested={handleSuggestionsFetchRequested}
        onSuggestionsClearRequested={handleSuggestionsClearRequested}
      />
    </div>
  );
}

export default PerformerTypeahead;
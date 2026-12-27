import React, { SyntheticEvent, useCallback, useRef, useState } from 'react';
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
  // Called when the operator presses Enter on text that matches NO suggestion
  // (the free-text path). Without this, typing a name the library doesn't know
  // is silently impossible — the old TEXT_TAG inputs allowed it.
  onCommitTyped?: (name: string) => void;
  placeholder?: string;
}

// Async typeahead that sources performer names from the local library (via
// /sceneFilterSettings/performerSuggestions). As the user types, matching
// performers pop up; picking one (click or Enter) calls onPick. This sits ABOVE
// the free-text tag input so custom entries remain possible — the typeahead is
// an accelerator, not a restriction.
function PerformerTypeahead({
  onPick,
  onCommitTyped,
  placeholder,
}: PerformerTypeaheadProps) {
  const [value, setValue] = useState('');
  const [debouncedTerm] = useDebounce(value, 200);
  // Untyped ref to the react-autosuggest instance (matches TagInput); the
  // highlightedSuggestionIndex property is read via @ts-expect-error below.
  const autoSuggestRef = useRef(null);

  // Fetch library-backed suggestions for the debounced term. Empty term => the
  // most frequent performers in the library (a useful starting point).
  const suggestions = usePerformerSuggestions(debouncedTerm);

  const handleInputChange = useCallback(
    (_event: SyntheticEvent, { newValue }: ChangeEvent) => {
      // react-autosuggest may hand back a non-string (e.g. an object) on some
      // input methods; coerce to a plain string for the controlled value.
      let text = '';
      if (typeof newValue === 'string') {
        text = newValue;
      } else if (newValue != null) {
        text = String(newValue);
      }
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

  // Keyboard handling, mirroring the proven TagInput pattern (see
  // Components/Form/Tag/TagInput.tsx handleInputKeyDown): read the
  // highlighted-suggestion index off the autosuggest ref to disambiguate
  // "select the highlighted suggestion" from "commit free text".
  //   - Tab  → select the top suggestion (preserves the prior AutoSuggestInput
  //            behavior that onInputKeyDown would otherwise replace).
  //   - Enter with NO suggestion highlighted → commit the typed text as a
  //            custom entry (the free-text path the old TEXT_TAG inputs had).
  //   - Enter with a suggestion highlighted → fall through to the normal
  //            selection path (onSuggestionSelected); do not interfere.
  const handleInputKeyDown = useCallback(
    (event: React.KeyboardEvent<HTMLElement>) => {
      const key = event.key;
      const typed = value.trim();

      if (
        key === 'Tab' &&
        suggestions.length > 0 &&
        suggestions[0].name !== value
      ) {
        // Tab-autocomplete: pick the top suggestion.
        event.preventDefault();
        if (typed) {
          onPick(suggestions[0].name, suggestions[0].foreignId);
          setValue('');
        }
        return;
      }

      if (key === 'Enter' && onCommitTyped && typed) {
        // @ts-expect-error Ref isn't typed yet
        const highlighted = autoSuggestRef.current?.highlightedSuggestionIndex;
        if (highlighted == null) {
          // Nothing highlighted → free-text commit.
          event.preventDefault();
          onCommitTyped(typed);
          setValue('');
        }
        // else: a suggestion is highlighted — let onSuggestionSelected fire.
      }
    },
    [value, suggestions, onPick, onCommitTyped]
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
            {suggestion.sceneCount} scene
            {suggestion.sceneCount === 1 ? '' : 's'}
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
        forwardedRef={autoSuggestRef}
        onInputChange={handleInputChange}
        onSuggestionSelected={handleSuggestionSelected}
        onInputBlur={handleInputBlur}
        onSuggestionsFetchRequested={handleSuggestionsFetchRequested}
        onSuggestionsClearRequested={handleSuggestionsClearRequested}
        onInputKeyDown={handleInputKeyDown}
      />
    </div>
  );
}

export default PerformerTypeahead;

import React, { useCallback, useState } from 'react';
import Alert from 'Components/Alert';
import FieldSet from 'Components/FieldSet';
import Form from 'Components/Form/Form';
import FormGroup from 'Components/Form/FormGroup';
import FormInputGroup from 'Components/Form/FormInputGroup';
import FormLabel from 'Components/Form/FormLabel';
import { EnhancedSelectInputValue } from 'Components/Form/Select/EnhancedSelectInput';
import Icon from 'Components/Icon';
import LoadingIndicator from 'Components/Loading/LoadingIndicator';
import PageContent from 'Components/Page/PageContent';
import PageContentBody from 'Components/Page/PageContentBody';
import Tooltip from 'Components/Tooltip/Tooltip';
import {
  icons,
  inputTypes,
  kinds,
  sizes,
  tooltipPositions,
} from 'Helpers/Props';
import SettingsToolbar from 'Settings/SettingsToolbar';
import { InputChanged } from 'typings/inputs';
import SceneFilterSettingsType from 'typings/Settings/SceneFilterSettings';
import translate from 'Utilities/String/translate';
import BlockedPerformersList, {
  decodeName,
  isPurgeFlagged,
} from './BlockedPerformersList';
import DiscoverPerformers from './DiscoverPerformers';
import LibraryRefreshPanel from './LibraryRefreshPanel';
import PerformerTypeahead from './PerformerTypeahead';
import PurgePanel from './PurgePanel';
import ReverseImportPanel from './ReverseImportPanel';
import SceneFilterRules from './SceneFilterRules';
import ScrubPanel from './ScrubPanel';
import { useSceneFilterGenres } from './useSceneFilterGenres';
import { useManageSceneFilterSettings } from './useSceneFilterSettings';
import styles from './SceneFilterSettings.module.css';

// Enum option lists — mirror the backend enums exactly (keys are the enum
// member names the API validates against, case-insensitively). `value` is a
// getter so translate() is evaluated at render time, once localization is loaded.
const BREAST_TYPE_OPTIONS: EnhancedSelectInputValue<string>[] = [
  {
    key: 'Any',
    get value() {
      return translate('BreastTypeAny');
    },
  },
  {
    key: 'Natural',
    get value() {
      return translate('BreastTypeNatural');
    },
  },
  {
    key: 'Fake',
    get value() {
      return translate('BreastTypeFake');
    },
  },
];

const POLICY_OPTIONS: EnhancedSelectInputValue<string>[] = [
  {
    key: 'RejectTemporary',
    get value() {
      return translate('PolicyRejectTemporary');
    },
  },
  {
    key: 'Accept',
    get value() {
      return translate('PolicyAccept');
    },
  },
];

interface HelpLabelProps {
  labelKey: string;
  helpKey: string;
}

// Label with a hoverable info icon: hovering the icon shows the help text as a
// tooltip (the "?" affordance). Replaces the always-visible inline helpText so
// the page stays clean while help remains one hover away.
function HelpLabel({ labelKey, helpKey }: HelpLabelProps) {
  return (
    <FormLabel>
      {translate(labelKey)}
      <Tooltip
        anchor={
          <Icon className={styles.helpIcon} name={icons.INFO} size={12} />
        }
        tooltip={translate(helpKey)}
        kind={kinds.INVERSE}
        position={tooltipPositions.TOP}
      />
    </FormLabel>
  );
}

interface GenrePickerProps {
  genres: string[];
  onPick: (genre: string) => void;
}

// Dropdown of genres already in the library (A–Z). Picking one adds it to the
// scene-type list; the text-tag input below still accepts free-form entries.
function GenrePicker({ genres, onPick }: GenrePickerProps) {
  const [value, setValue] = useState('');

  const handleChange = useCallback(
    (event: React.ChangeEvent<HTMLSelectElement>) => {
      const picked = event.target.value;
      if (picked) {
        onPick(picked);
      }
      setValue(''); // reset to the prompt so the same genre can be re-picked
    },
    [onPick]
  );

  return (
    <div className={styles.genrePickerRow}>
      <select
        className={styles.genrePicker}
        value={value}
        aria-label={translate('AddSceneType')}
        onChange={handleChange}
      >
        <option value="">{translate('AddSceneType')}</option>
        {genres.map((genre) => (
          <option key={genre} value={genre}>
            {genre}
          </option>
        ))}
      </select>
    </div>
  );
}

function SceneFilterSettings() {
  const {
    settings,
    hasSettings,
    isFetching,
    isFetched,
    error,
    isSaving,
    saveError,
    hasPendingChanges,
    validationErrors,
    validationWarnings,
    updateSetting,
    saveSettings,
  } = useManageSceneFilterSettings();

  const genres = useSceneFilterGenres();

  const handleInputChange = useCallback(
    ({ name, value }: InputChanged) => {
      updateSetting(
        name as keyof SceneFilterSettingsType,
        value as SceneFilterSettingsType[keyof SceneFilterSettingsType]
      );
    },
    [updateSetting]
  );

  // Add a genre (from the dropdown) to a scene-type list, skipping duplicates.
  const addSceneType = useCallback(
    (field: 'allowedSceneTypes' | 'deniedSceneTypes', genre: string) => {
      const current = (settings[field].value as string[]) ?? [];
      if (!current.some((g) => g.toLowerCase() === genre.toLowerCase())) {
        updateSetting(field, [...current, genre]);
      }
    },
    [settings, updateSetting]
  );

  // Add a performer (from the typeahead) to a performer list, skipping duplicates.
  // Stores the verified foreign id when present (identity-grade — display names
  // can collide; C-2/C-7). Free-text entries with no library match
  // fall back to the name itself.
  // NOTE: blocked performers no longer flow through here — they live in the
  // canonical killList (see changeKillList / BlockedPerformersList).
  const addPerformer = useCallback(
    (
      field: 'allowedPerformers' | 'favoritePerformers',
      name: string,
      foreignId: string | null
    ) => {
      const value = foreignId ?? name;
      const current = (settings[field].value as string[]) ?? [];
      const alreadyPresent = current.some(
        (p) =>
          p.toLowerCase() === value.toLowerCase() ||
          p.toLowerCase() === name.toLowerCase()
      );
      if (!alreadyPresent) {
        updateSetting(field, [...current, value]);
      }
    },
    [settings, updateSetting]
  );

  // Rewrite the canonical kill list (F1a). The legacy denied/override wire
  // fields are kept in sync as derived projections: the backend prefers
  // KillList when non-empty but FALLS BACK to the legacy merge when it is
  // empty — stale legacy fields would otherwise resurrect deleted entries the
  // moment the operator clears the list.
  const changeKillList = useCallback(
    (killList: string[]) => {
      updateSetting('killList', killList);
      updateSetting('deniedPerformers', killList.map(decodeName));
      updateSetting(
        'overridePerformers',
        killList.filter(isPurgeFlagged).map(decodeName)
      );
    },
    [updateSetting]
  );

  // Add a genre to the purge-exempt list, skipping duplicates.
  const addExemptGenre = useCallback(
    (genre: string) => {
      const current = (settings.purgeExemptGenres.value as string[]) ?? [];
      if (!current.some((g) => g.toLowerCase() === genre.toLowerCase())) {
        updateSetting('purgeExemptGenres', [...current, genre]);
      }
    },
    [settings, updateSetting]
  );

  // Named pick handlers for the genre/performer inputs. The codebase keeps
  // JSX props free of inline arrows (react/jsx-no-bind); each closes over a
  // fixed list/field name and forwards to the shared add helper.
  const handlePickAllowedSceneType = useCallback(
    (genre: string) => addSceneType('allowedSceneTypes', genre),
    [addSceneType]
  );

  const handlePickDeniedSceneType = useCallback(
    (genre: string) => addSceneType('deniedSceneTypes', genre),
    [addSceneType]
  );

  const handlePickAllowedPerformer = useCallback(
    (name: string, foreignId: string | null) =>
      addPerformer('allowedPerformers', name, foreignId),
    [addPerformer]
  );

  const handlePickFavoritePerformer = useCallback(
    (name: string, foreignId: string | null) =>
      addPerformer('favoritePerformers', name, foreignId),
    [addPerformer]
  );

  return (
    <PageContent title={translate('SceneFilterSettings')}>
      <SettingsToolbar
        hasPendingChanges={hasPendingChanges}
        isSaving={isSaving}
        onSavePress={saveSettings}
      />

      <PageContentBody>
        {isFetching && !isFetched ? <LoadingIndicator /> : null}

        {!isFetching && error ? (
          <Alert kind={kinds.DANGER}>
            {translate('SceneFilterSettingsLoadError')}
          </Alert>
        ) : null}

        {hasSettings && isFetched && !error ? (
          <Form
            id="sceneFilterSettings"
            validationErrors={validationErrors}
            validationWarnings={validationWarnings}
          >
            <FieldSet legend={translate('SceneFilterGeneral')}>
              <FormGroup size={sizes.MEDIUM}>
                <HelpLabel
                  labelKey="EnableSceneFilter"
                  helpKey="EnableSceneFilterHelpText"
                />
                <FormInputGroup
                  type={inputTypes.CHECK}
                  name="enabled"
                  onChange={handleInputChange}
                  {...settings.enabled}
                />
              </FormGroup>
            </FieldSet>

            <FieldSet legend={translate('SceneFilterSceneTypes')}>
              <FormGroup size={sizes.LARGE}>
                <HelpLabel
                  labelKey="AllowedSceneTypes"
                  helpKey="AllowedSceneTypesHelpText"
                />
                <GenrePicker
                  genres={genres}
                  onPick={handlePickAllowedSceneType}
                />
                <FormInputGroup
                  type={inputTypes.TEXT_TAG}
                  name="allowedSceneTypes"
                  onChange={handleInputChange}
                  {...settings.allowedSceneTypes}
                />
              </FormGroup>

              <FormGroup size={sizes.LARGE}>
                <HelpLabel
                  labelKey="DeniedSceneTypes"
                  helpKey="DeniedSceneTypesHelpText"
                />
                <GenrePicker
                  genres={genres}
                  onPick={handlePickDeniedSceneType}
                />
                <FormInputGroup
                  type={inputTypes.TEXT_TAG}
                  name="deniedSceneTypes"
                  onChange={handleInputChange}
                  {...settings.deniedSceneTypes}
                />
              </FormGroup>
            </FieldSet>

            <FieldSet legend={translate('SceneFilterPerformers')}>
              <FormGroup size={sizes.LARGE}>
                <HelpLabel
                  labelKey="AllowedPerformers"
                  helpKey="AllowedPerformersHelpText"
                />
                <PerformerTypeahead
                  placeholder={translate('AddPerformer')}
                  onPick={handlePickAllowedPerformer}
                />
                <FormInputGroup
                  type={inputTypes.TEXT_TAG}
                  name="allowedPerformers"
                  onChange={handleInputChange}
                  {...settings.allowedPerformers}
                />
              </FormGroup>

              <FormGroup size={sizes.LARGE}>
                <HelpLabel
                  labelKey="BlockedPerformers"
                  helpKey="BlockedPerformersHelpText"
                />
                <BlockedPerformersList
                  killList={(settings.killList.value as string[]) ?? []}
                  onChange={changeKillList}
                />
              </FormGroup>
            </FieldSet>

            <FieldSet legend={translate('SceneFilterAttributes')}>
              <FormGroup size={sizes.MEDIUM}>
                <HelpLabel
                  labelKey="RequiredBreastType"
                  helpKey="RequiredBreastTypeHelpText"
                />
                <FormInputGroup
                  type={inputTypes.SELECT}
                  name="requiredBreastType"
                  values={BREAST_TYPE_OPTIONS}
                  onChange={handleInputChange}
                  {...settings.requiredBreastType}
                />
              </FormGroup>

              <FormGroup size={sizes.MEDIUM}>
                <HelpLabel
                  labelKey="MinimumCupRank"
                  helpKey="MinimumCupRankHelpText"
                />
                <FormInputGroup
                  type={inputTypes.NUMBER}
                  name="minimumCupRank"
                  onChange={handleInputChange}
                  {...settings.minimumCupRank}
                />
              </FormGroup>
            </FieldSet>

            <FieldSet legend={translate('SceneFilterComposition')}>
              <FormGroup size={sizes.MEDIUM}>
                <HelpLabel
                  labelKey="CompositionMinFemale"
                  helpKey="CompositionMinFemaleHelpText"
                />
                <FormInputGroup
                  type={inputTypes.NUMBER}
                  name="compositionMinFemale"
                  onChange={handleInputChange}
                  {...settings.compositionMinFemale}
                />
              </FormGroup>

              <FormGroup size={sizes.MEDIUM}>
                <HelpLabel
                  labelKey="CompositionMaxFemale"
                  helpKey="CompositionMaxFemaleHelpText"
                />
                <FormInputGroup
                  type={inputTypes.NUMBER}
                  name="compositionMaxFemale"
                  onChange={handleInputChange}
                  {...settings.compositionMaxFemale}
                />
              </FormGroup>

              <FormGroup size={sizes.MEDIUM}>
                <HelpLabel
                  labelKey="CompositionMinMale"
                  helpKey="CompositionMinMaleHelpText"
                />
                <FormInputGroup
                  type={inputTypes.NUMBER}
                  name="compositionMinMale"
                  onChange={handleInputChange}
                  {...settings.compositionMinMale}
                />
              </FormGroup>

              <FormGroup size={sizes.MEDIUM}>
                <HelpLabel
                  labelKey="CompositionMaxMale"
                  helpKey="CompositionMaxMaleHelpText"
                />
                <FormInputGroup
                  type={inputTypes.NUMBER}
                  name="compositionMaxMale"
                  onChange={handleInputChange}
                  {...settings.compositionMaxMale}
                />
              </FormGroup>
            </FieldSet>

            <FieldSet legend={translate('SceneFilterExclusions')}>
              <FormGroup size={sizes.LARGE}>
                <HelpLabel
                  labelKey="ExcludedGenders"
                  helpKey="ExcludedGendersHelpText"
                />
                <FormInputGroup
                  type={inputTypes.TEXT_TAG}
                  name="excludedGenders"
                  onChange={handleInputChange}
                  {...settings.excludedGenders}
                />
              </FormGroup>

              <FormGroup size={sizes.LARGE}>
                <HelpLabel
                  labelKey="ExcludedEthnicities"
                  helpKey="ExcludedEthnicitiesHelpText"
                />
                <FormInputGroup
                  type={inputTypes.TEXT_TAG}
                  name="excludedEthnicities"
                  onChange={handleInputChange}
                  {...settings.excludedEthnicities}
                />
              </FormGroup>
            </FieldSet>

            <FieldSet legend={translate('SceneFilterPurge')}>
              <FormGroup size={sizes.MEDIUM}>
                <HelpLabel
                  labelKey="PurgeEnabled"
                  helpKey="PurgeEnabledHelpText"
                />
                <FormInputGroup
                  type={inputTypes.CHECK}
                  name="purgeEnabled"
                  onChange={handleInputChange}
                  {...settings.purgeEnabled}
                />
              </FormGroup>

              <FormGroup size={sizes.MEDIUM}>
                <HelpLabel
                  labelKey="PurgeAutoRun"
                  helpKey="PurgeAutoRunHelpText"
                />
                <FormInputGroup
                  type={inputTypes.CHECK}
                  name="purgeAutoRun"
                  onChange={handleInputChange}
                  {...settings.purgeAutoRun}
                />
              </FormGroup>

              <FormGroup size={sizes.MEDIUM}>
                <HelpLabel
                  labelKey="PurgeAfterMonths"
                  helpKey="PurgeAfterMonthsHelpText"
                />
                <FormInputGroup
                  type={inputTypes.NUMBER}
                  name="purgeAfterMonths"
                  onChange={handleInputChange}
                  {...settings.purgeAfterMonths}
                />
              </FormGroup>

              <FormGroup size={sizes.LARGE}>
                <HelpLabel
                  labelKey="FavoritePerformers"
                  helpKey="FavoritePerformersHelpText"
                />
                <PerformerTypeahead
                  placeholder={translate('AddFavoritePerformer')}
                  onPick={handlePickFavoritePerformer}
                />
                <FormInputGroup
                  type={inputTypes.TEXT_TAG}
                  name="favoritePerformers"
                  onChange={handleInputChange}
                  {...settings.favoritePerformers}
                />
              </FormGroup>

              <FormGroup size={sizes.LARGE}>
                <HelpLabel
                  labelKey="PurgeExemptGenres"
                  helpKey="PurgeExemptGenresHelpText"
                />
                <GenrePicker genres={genres} onPick={addExemptGenre} />
                <FormInputGroup
                  type={inputTypes.TEXT_TAG}
                  name="purgeExemptGenres"
                  onChange={handleInputChange}
                  {...settings.purgeExemptGenres}
                />
              </FormGroup>

              <PurgePanel purgeEnabled={Boolean(settings.purgeEnabled.value)} />
            </FieldSet>

            <FieldSet legend={translate('SceneFilterLibraryRefresh')}>
              <p className={styles.hint}>
                {translate('LibraryRefreshHelpText')}
              </p>

              <LibraryRefreshPanel />
            </FieldSet>

            <FieldSet legend={translate('SceneFilterReverseImport')}>
              <p className={styles.hint}>
                {translate('ReverseImportHelpText')}
              </p>

              <ReverseImportPanel />
            </FieldSet>

            <FieldSet legend={translate('Discover')}>
              <DiscoverPerformers />
            </FieldSet>

            <FieldSet legend={translate('SceneFilterRules')}>
              <SceneFilterRules />
            </FieldSet>

            <FieldSet legend={translate('SceneFilterScrub')}>
              <p className={styles.hint}>{translate('ScrubHelpText')}</p>

              <ScrubPanel filterEnabled={Boolean(settings.enabled.value)} />
            </FieldSet>

            <FieldSet legend={translate('SceneFilterPolicies')}>
              <FormGroup size={sizes.MEDIUM}>
                <HelpLabel
                  labelKey="UnlinkedCreditsPolicy"
                  helpKey="UnlinkedCreditsPolicyHelpText"
                />
                <FormInputGroup
                  type={inputTypes.SELECT}
                  name="unlinkedCreditsPolicy"
                  values={POLICY_OPTIONS}
                  onChange={handleInputChange}
                  {...settings.unlinkedCreditsPolicy}
                />
              </FormGroup>

              <FormGroup size={sizes.MEDIUM}>
                <HelpLabel
                  labelKey="UnsetAttributePolicy"
                  helpKey="UnsetAttributePolicyHelpText"
                />
                <FormInputGroup
                  type={inputTypes.SELECT}
                  name="unsetAttributePolicy"
                  values={POLICY_OPTIONS}
                  onChange={handleInputChange}
                  {...settings.unsetAttributePolicy}
                />
              </FormGroup>

              <FormGroup size={sizes.MEDIUM}>
                <HelpLabel
                  labelKey="SceneTypeUnknownPolicy"
                  helpKey="SceneTypeUnknownPolicyHelpText"
                />
                <FormInputGroup
                  type={inputTypes.SELECT}
                  name="sceneTypeUnknownPolicy"
                  values={POLICY_OPTIONS}
                  onChange={handleInputChange}
                  {...settings.sceneTypeUnknownPolicy}
                />
              </FormGroup>
            </FieldSet>
          </Form>
        ) : null}

        {saveError ? (
          <Alert kind={kinds.DANGER}>
            {translate('SceneFilterSettingsSaveError')}
          </Alert>
        ) : null}
      </PageContentBody>
    </PageContent>
  );
}

export default SceneFilterSettings;

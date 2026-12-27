// Wire shape for GET/PUT /api/v3/sceneFilterSettings/1 (singleton, id=1).
// Field names match the backend SceneFilterSettingsResource (camelCase JSON).
export default interface SceneFilterSettings {
  id: number;
  enabled: boolean;

  // Scene-type (genre) allow / deny lists.
  allowedSceneTypes: string[];
  deniedSceneTypes: string[];

  // Performer allow / deny lists (UUIDs and/or names).
  allowedPerformers: string[];
  deniedPerformers: string[];

  // F1a: canonical kill list — single source of truth. Entries are "name"
  // (deny-only) or "name\u0000PURGE" (deny+purge), matching the backend
  // SceneFilterSettingsResource.KillList. When present the backend uses this
  // verbatim; deniedPerformers/overridePerformers are legacy fallbacks.
  killList: string[];

  // Attribute criteria (female credits only).
  requiredBreastType: string | null;
  minimumCupRank: number | null;

  // Composition predicate bounds (flattened on the wire).
  compositionMinFemale: number | null;
  compositionMaxFemale: number | null;
  compositionMinMale: number | null;
  compositionMaxMale: number | null;

  // Attribute exclusions (enum-name strings).
  excludedGenders: string[];
  excludedEthnicities: string[];

  // Favorites-based library purge (age curation).
  purgeEnabled: boolean;
  purgeAutoRun: boolean;
  purgeAfterMonths: number;
  favoritePerformers: string[];
  overridePerformers: string[];
  purgeExemptGenres: string[];

  // Unknown-data policies (enum-name strings).
  unlinkedCreditsPolicy: string;
  unsetAttributePolicy: string;
  sceneTypeUnknownPolicy: string;
}
import { useManageSettings, useSettings } from 'Settings/useSettings';
import SceneFilterSettings from 'typings/Settings/SceneFilterSettings';

const PATH = '/sceneFilterSettings/1';

export const useSceneFilterSettings = () => {
  return useSettings<SceneFilterSettings>(PATH);
};

export const useManageSceneFilterSettings = () => {
  return useManageSettings<SceneFilterSettings>(PATH);
};

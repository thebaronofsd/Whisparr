import { useCallback, useMemo, useState } from 'react';

export type PendingChanged<T> = {
  name: keyof T;
  value: T[keyof T];
};

// Plain-state equivalent of the zustand-backed store: same return shape,
// no extra dependency.
export const usePendingChangesStore = <T extends object>(
  initialPendingChanges: Partial<T>
) => {
  const [pendingChanges, setPendingChangesState] = useState<Partial<T>>(
    initialPendingChanges
  );

  const setPendingChange = useCallback(
    <K extends keyof T>(key: K, value: T[K]) => {
      setPendingChangesState((state) => ({ ...state, [key]: value }));
    },
    []
  );

  const unsetPendingChange = useCallback(<K extends keyof T>(key: K) => {
    setPendingChangesState((state) => {
      const next = { ...state };
      delete next[key];
      return next;
    });
  }, []);

  const clearPendingChanges = useCallback(() => {
    setPendingChangesState({});
  }, []);

  const hasPendingChanges = useMemo(
    () => Object.keys(pendingChanges).length > 0,
    [pendingChanges]
  );

  return {
    pendingChanges,
    setPendingChange,
    unsetPendingChange,
    clearPendingChanges,
    hasPendingChanges,
  };
};

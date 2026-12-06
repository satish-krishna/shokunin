export type DraftKind = 'statechart' | 'workflow';

export interface StudioLocalDraft {
  id: string;
  kind: DraftKind;
  isNew: boolean;
  baseVersion: number | null;
  displayName: string;
  text: string;
  updatedAt: string;
}

const STORAGE_PREFIX = 'shokunin-studio.drafts.v1';
const memoryFallback = new Map<string, string>();

function storageKey(kind: DraftKind, namespace: string): string {
  const cleanNs = (namespace || 'default').trim().toLowerCase().replace(/[^a-z0-9._-]+/g, '_');
  return `${STORAGE_PREFIX}.${kind}.${cleanNs}`;
}

function getStorage(): Storage | null {
  try {
    const candidate = globalThis.localStorage;
    if (candidate && typeof candidate.getItem === 'function' && typeof candidate.setItem === 'function') {
      return candidate;
    }
  } catch {
    // localStorage blocked or unavailable
  }
  return null;
}

function readRaw(key: string): string | null {
  const store = getStorage();
  if (store) {
    try {
      return store.getItem(key);
    } catch {
      return memoryFallback.get(key) ?? null;
    }
  }
  return memoryFallback.get(key) ?? null;
}

function writeRaw(key: string, value: string): void {
  const store = getStorage();
  if (store) {
    try {
      store.setItem(key, value);
      return;
    } catch {
      // quota or blocked
    }
  }
  memoryFallback.set(key, value);
}

export function listLocalDrafts(kind: DraftKind, namespace: string): StudioLocalDraft[] {
  const raw = readRaw(storageKey(kind, namespace));
  if (!raw) return [];
  try {
    const parsed = JSON.parse(raw) as unknown;
    if (!Array.isArray(parsed)) return [];
    return parsed
      .filter(
        (item): item is StudioLocalDraft =>
          !!item &&
          typeof item === 'object' &&
          typeof (item as StudioLocalDraft).id === 'string' &&
          typeof (item as StudioLocalDraft).text === 'string',
      )
      .sort((a, b) => (b.updatedAt || '').localeCompare(a.updatedAt || ''));
  } catch {
    return [];
  }
}

export function getLocalDraft(
  kind: DraftKind,
  namespace: string,
  id: string,
): StudioLocalDraft | null {
  return listLocalDrafts(kind, namespace).find((d) => d.id === id) ?? null;
}

export function saveLocalDraft(
  kind: DraftKind,
  namespace: string,
  draft: Omit<StudioLocalDraft, 'kind' | 'updatedAt'> & { updatedAt?: string },
): StudioLocalDraft[] {
  const existing = listLocalDrafts(kind, namespace).filter((d) => d.id !== draft.id);
  const entry: StudioLocalDraft = {
    ...draft,
    kind,
    updatedAt: draft.updatedAt ?? new Date().toISOString(),
  };
  const next = [entry, ...existing];
  writeRaw(storageKey(kind, namespace), JSON.stringify(next));
  return next;
}

export function renameLocalDraft(
  kind: DraftKind,
  namespace: string,
  oldId: string,
  newId: string,
): StudioLocalDraft[] {
  const cleanOld = oldId.trim();
  const cleanNew = newId.trim();
  if (!cleanOld || !cleanNew || cleanOld === cleanNew) {
    return listLocalDrafts(kind, namespace);
  }
  const existing = listLocalDrafts(kind, namespace);
  const target = existing.find((d) => d.id === cleanOld);
  if (!target) return existing;
  const rest = existing.filter((d) => d.id !== cleanOld && d.id !== cleanNew);
  const next: StudioLocalDraft[] = [
    { ...target, id: cleanNew, updatedAt: new Date().toISOString() },
    ...rest,
  ];
  writeRaw(storageKey(kind, namespace), JSON.stringify(next));
  return next;
}

export function removeLocalDraft(
  kind: DraftKind,
  namespace: string,
  id: string,
): StudioLocalDraft[] {
  const next = listLocalDrafts(kind, namespace).filter((d) => d.id !== id);
  writeRaw(storageKey(kind, namespace), JSON.stringify(next));
  return next;
}

export function clearLocalDraftsForTests(): void {
  memoryFallback.clear();
  const store = getStorage();
  if (!store) return;
  try {
    const keys: string[] = [];
    for (let i = 0; i < store.length; i++) {
      const k = store.key(i);
      if (k && k.startsWith(STORAGE_PREFIX)) keys.push(k);
    }
    keys.forEach((k) => store.removeItem(k));
  } catch {
    // ignore
  }
}

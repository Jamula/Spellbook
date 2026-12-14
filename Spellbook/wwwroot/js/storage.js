const spellbookStorageListeners = new Map();
let nextSpellbookStorageListenerId = 1;

window.spellbookStorage = {
  get: key => localStorage.getItem(key),
  set: (key, value) => {
    if (key === 'spellbook.decks.v1') throw new Error('Deck writes require cross-tab coordination. Reload Spellbook.');
    localStorage.setItem(key, value);
  },
  compareExchangeDecks: async (key, value, expected) => {
    if (key !== 'spellbook.decks.v1') throw new Error('Invalid deck storage key.');
    if (typeof navigator === 'undefined' || typeof navigator.locks?.request !== 'function') {
      throw new Error('Safe cross-tab saving is unavailable. Use a current Safari/browser over HTTPS or localhost. Nothing was saved.');
    }
    return navigator.locks.request(key, { mode: 'exclusive' }, () => {
      if (localStorage.getItem(key) !== expected) return false;
      localStorage.setItem(key, value);
      return true;
    });
  },
  remove: key => localStorage.removeItem(key),
  keys: prefix => {
    if (typeof prefix !== 'string' || prefix.length === 0) throw new TypeError('A nonempty storage prefix is required.');
    const matches = [];
    for (let i = 0; i < localStorage.length; i++) {
      const key = localStorage.key(i);
      if (key !== null && key.startsWith(prefix)) matches.push(key);
    }
    return matches;
  },
  subscribe: (key, dotNetRef, methodName = 'OnStorageChanged') => {
    if (typeof window === 'undefined' || typeof window.addEventListener !== 'function') return 0;
    const id = nextSpellbookStorageListenerId++;
    const notify = () => {
      try {
        dotNetRef?.invokeMethodAsync?.(methodName)?.catch?.(() => {});
      } catch {
        // Ignore callbacks if the Blazor component has already been disposed.
      }
    };
    const onStorage = event => {
      if (!event || event.key === null || event.key === key) notify();
    };
    const onVisibilityChange = () => {
      if (typeof document === 'undefined' || document.visibilityState === 'visible') notify();
    };
    window.addEventListener('storage', onStorage);
    if (typeof document !== 'undefined' && typeof document.addEventListener === 'function') {
      document.addEventListener('visibilitychange', onVisibilityChange);
    }
    spellbookStorageListeners.set(id, () => {
      window.removeEventListener('storage', onStorage);
      if (typeof document !== 'undefined' && typeof document.removeEventListener === 'function') {
        document.removeEventListener('visibilitychange', onVisibilityChange);
      }
    });
    return id;
  },
  unsubscribe: id => {
    const cleanup = spellbookStorageListeners.get(id);
    if (!cleanup) return;
    spellbookStorageListeners.delete(id);
    cleanup();
  },
  download: (filename, content, contentType = 'application/json') => {
    const blob = new Blob([content], { type: contentType });
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = filename;
    link.rel = 'noopener';
    link.style.display = 'none';
    const host = document.body ?? document.documentElement;
    if (host) host.appendChild(link);
    try {
      link.click();
    } finally {
      if (typeof link.remove === 'function') link.remove();
      // Keep the blob URL alive while iOS Safari displays its download confirmation sheet.
      setTimeout(() => URL.revokeObjectURL(url), 60000);
    }
  },
  share: async (filename, content, contentType = 'application/json') => {
    if (typeof navigator !== 'undefined' &&
        typeof navigator.share === 'function' &&
        typeof navigator.canShare === 'function' &&
        typeof File === 'function') {
      const file = new File([content], filename, { type: contentType });
      const payload = { files: [file], title: filename };
      let supportsFileSharing = false;
      try {
        supportsFileSharing = navigator.canShare({ files: payload.files });
      } catch {
        supportsFileSharing = false;
      }
      if (supportsFileSharing) {
        try {
          await navigator.share(payload);
          return 'shared';
        } catch (error) {
          if (error && error.name === 'AbortError') return 'cancelled';
          throw error;
        }
      }
    }
    window.spellbookStorage.download(filename, content, contentType);
    return 'downloaded';
  }
};

if (typeof document !== 'undefined' && typeof document.addEventListener === 'function') {
  document.addEventListener('click', event => {
    const target = event?.target;
    if (target && target.tagName === 'INPUT' && target.type === 'file' && !target.disabled) {
      target.value = '';
    }
  });
}

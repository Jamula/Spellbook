window.spellbookAuthTransaction = {
  save(key, value, generationKey, signOutGenerationKey) {
    const generation = Number(sessionStorage.getItem(generationKey) || '0');
    const signOutGeneration =
      window.spellbookAuthSession?.getSignOutGeneration?.() ??
      Number(localStorage.getItem(signOutGenerationKey) || '0');
    sessionStorage.setItem(
      key,
      JSON.stringify({ generation, signOutGeneration, payload: value }));
  },
  take(key, generationKey, signOutGenerationKey) {
    const raw = sessionStorage.getItem(key);
    sessionStorage.removeItem(key);
    if (!raw) return null;
    try {
      const entry = JSON.parse(raw);
      const current = Number(sessionStorage.getItem(generationKey) || '0');
      const currentSignOutGeneration =
        window.spellbookAuthSession?.getSignOutGeneration?.() ??
        Number(localStorage.getItem(signOutGenerationKey) || '0');
      if (!entry ||
          entry.generation !== current ||
          entry.signOutGeneration !== currentSignOutGeneration ||
          typeof entry.payload !== 'string') return null;
      return entry.payload;
    } catch {
      return null;
    }
  },
  revoke(generationKey) {
    const current = Number(sessionStorage.getItem(generationKey) || '0');
    sessionStorage.setItem(generationKey, String(current + 1));
  },
  clear(key) {
    sessionStorage.removeItem(key);
  }
};

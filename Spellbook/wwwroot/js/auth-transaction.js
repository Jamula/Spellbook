window.spellbookAuthTransaction = {
  save(key, value, generationKey, signOutGenerationKey) {
    const generation = Number(sessionStorage.getItem(generationKey) || '0');
    const signOutGeneration =
      window.spellbookAuthSession?.getSignOutGeneration?.() ??
      localStorage.getItem(signOutGenerationKey) ?? '';
    const transaction = JSON.parse(value);
    if (transaction.SignOutMarker !== undefined &&
        transaction.SignOutMarker !== null &&
        transaction.SignOutMarker !== signOutGeneration) {
      sessionStorage.removeItem(key);
      throw new Error('The sign-out marker changed before the sign-in transaction was saved.');
    }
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
        localStorage.getItem(signOutGenerationKey) ?? '';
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
  },
  discard(key, value) {
    const raw = sessionStorage.getItem(key);
    if (!raw) return;
    try {
      const entry = JSON.parse(raw);
      if (entry?.payload === value)
        sessionStorage.removeItem(key);
    } catch {
    }
  }
};

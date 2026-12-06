window.spellbookAuthTransaction = {
  save(key, value, generationKey) {
    const generation = Number(sessionStorage.getItem(generationKey) || '0');
    sessionStorage.setItem(key, JSON.stringify({ generation, payload: value }));
  },
  take(key, generationKey) {
    const raw = sessionStorage.getItem(key);
    sessionStorage.removeItem(key);
    if (!raw) return null;
    try {
      const entry = JSON.parse(raw);
      const current = Number(sessionStorage.getItem(generationKey) || '0');
      if (!entry || entry.generation !== current || typeof entry.payload !== 'string') return null;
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

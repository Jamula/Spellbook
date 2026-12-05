window.spellbookAuthTransaction = {
  save(key, value) {
    sessionStorage.setItem(key, value);
  },
  take(key) {
    const value = sessionStorage.getItem(key);
    sessionStorage.removeItem(key);
    return value;
  },
  clear(key) {
    sessionStorage.removeItem(key);
  }
};

window.spellbookStorage = {
  get: key => localStorage.getItem(key),
  set: (key, value) => localStorage.setItem(key, value),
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
  download: (filename, content, contentType = 'application/json') => {
    const blob = new Blob([content], {type: contentType});
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url; link.download = filename; link.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  }
};

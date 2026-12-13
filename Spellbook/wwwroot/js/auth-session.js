(() => {
  const signalKey = 'spellbook.auth.session.sign-out.v1';
  const generationKey = 'spellbook.auth.session.sign-out-generation.v1';
  const subscriptions = [];

  window.spellbookAuthSession = {
    subscribe(target) {
      const listener = event => {
        if (event.key !== signalKey || event.newValue === null) return;
        Promise.resolve(target.invokeMethodAsync('HandleRemoteSignOutAsync'))
          .catch(() => console.error('Could not process a cross-tab account sign-out event.'));
      };
      window.addEventListener('storage', listener);
      subscriptions.push(listener);
    },
    publishSignOut() {
      const generation = Number(localStorage.getItem(generationKey) || '0');
      const nextGeneration = generation + 1;
      localStorage.setItem(generationKey, String(nextGeneration));
      localStorage.setItem(signalKey, String(nextGeneration));
      localStorage.removeItem(signalKey);
    }
  };
})();

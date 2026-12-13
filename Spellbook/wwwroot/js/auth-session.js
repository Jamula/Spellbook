(() => {
  const signalKey = 'spellbook.auth.session.sign-out.v1';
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
      const eventId = `${Date.now()}-${Math.random().toString(36).slice(2)}`;
      localStorage.setItem(signalKey, eventId);
      localStorage.removeItem(signalKey);
    }
  };
})();

(() => {
  const generationKey = 'spellbook.auth.session.sign-out-generation.v1';
  const channelName = 'spellbook.auth.session.v1';
  const cookieName = 'spellbook-auth-signout-generation';
  const signOutHandlers = [];
  let channel = null;
  let storageListenerInstalled = false;

  function parseGeneration(value) {
    const generation = Number(value || '0');
    return Number.isFinite(generation) && generation >= 0 ? generation : 0;
  }

  function readCookieGeneration() {
    if (typeof document === 'undefined') return 0;
    const match = (document.cookie || '')
      .split(';')
      .map(value => value.trim())
      .find(value => value.startsWith(`${cookieName}=`));
    return parseGeneration(match?.slice(cookieName.length + 1));
  }

  function readGeneration() {
    let storageGeneration = 0;
    try {
      storageGeneration = parseGeneration(localStorage.getItem(generationKey));
    } catch {
    }
    return Math.max(storageGeneration, readCookieGeneration());
  }

  function persistGeneration(generation) {
    try {
      localStorage.setItem(generationKey, String(generation));
    } catch {
    }
    if (typeof document !== 'undefined') {
      const secure = typeof location !== 'undefined' &&
        location.protocol === 'https:' ? '; Secure' : '';
      document.cookie =
        `${cookieName}=${generation}; Path=/; Max-Age=31536000; SameSite=Lax${secure}`;
    }
  }

  window.spellbookAuthSession = {
    subscribe(target) {
      let lastGeneration = readGeneration();
      const handleSignOut = generation => {
        if (generation <= lastGeneration) return;
        lastGeneration = generation;
        Promise.resolve(target.invokeMethodAsync('HandleRemoteSignOutAsync'))
          .catch(() => console.error('Could not process a cross-tab account sign-out event.'));
      };
      signOutHandlers.push(handleSignOut);
      if (!storageListenerInstalled) {
        window.addEventListener('storage', event => {
          if (event.key !== generationKey || event.newValue === null) return;
          const generation = parseGeneration(event.newValue);
          signOutHandlers.forEach(handler => handler(generation));
        });
        storageListenerInstalled = true;
      }
      if (typeof BroadcastChannel === 'function' && channel === null) {
        channel = new BroadcastChannel(channelName);
        channel.onmessage = event => {
          if (event.data?.type !== 'sign-out') return;
          const generation = parseGeneration(event.data.generation);
          signOutHandlers.forEach(handler => handler(generation));
        };
      }
    },
    publishSignOut() {
      const nextGeneration = readGeneration() + 1;
      persistGeneration(nextGeneration);
      if (typeof BroadcastChannel === 'function') {
        const publisher = channel ?? new BroadcastChannel(channelName);
        publisher.postMessage({ type: 'sign-out', generation: nextGeneration });
        if (publisher !== channel)
          publisher.close();
      }
    },
    getSignOutGeneration() {
      return readGeneration();
    }
  };
})();

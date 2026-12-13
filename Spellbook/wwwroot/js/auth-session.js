(() => {
  const generationKey = 'spellbook.auth.session.sign-out-generation.v1';
  const channelName = 'spellbook.auth.session.v1';
  const cookieName = 'spellbook-auth-signout-generation';
  const logoutIntentKey = 'spellbook.auth.session.provider-logout-pending.v1';
  const storageProbeKey = 'spellbook.auth.session.persistence-probe.v1';
  const cookieProbeName = 'spellbook-auth-persistence-probe';
  const signOutHandlers = [];
  const locallyPublishedMarkers = new Set();
  let channel = null;
  let storageListenerInstalled = false;
  let resumeListenerInstalled = false;

  function readCookieMarker() {
    if (typeof document === 'undefined') return '';
    const match = (document.cookie || '')
      .split(';')
      .map(value => value.trim())
      .find(value => value.startsWith(`${cookieName}=`));
    return match?.slice(cookieName.length + 1) ?? '';
  }

  function readDurableMarkers() {
    let storageMarker = '';
    try {
      storageMarker = localStorage.getItem(generationKey) || '';
    } catch {
    }
    const cookieMarker = readCookieMarker();
    return [...new Set([storageMarker, cookieMarker].filter(Boolean))]
      .sort();
  }

  function readMarker() {
    return readDurableMarkers().join('|');
  }

  function persistMarker(marker) {
    let storageStored = false;
    try {
      localStorage.setItem(generationKey, marker);
      storageStored = localStorage.getItem(generationKey) === marker;
    } catch {
    }
    if (typeof document !== 'undefined') {
      const secure = typeof location !== 'undefined' &&
        location.protocol === 'https:' ? '; Secure' : '';
      document.cookie =
        `${cookieName}=${marker}; Path=/; Max-Age=31536000; SameSite=Lax${secure}`;
    }
    const persisted = readDurableMarkers().includes(marker);
    return { persisted, storageStored };
  }

  function setLogoutIntent() {
    const marker = 'pending';
    let storageStored = false;
    try {
      localStorage.setItem(logoutIntentKey, marker);
      storageStored = localStorage.getItem(logoutIntentKey) === marker;
    } catch {
    }
    if (typeof document !== 'undefined') {
      const secure = typeof location !== 'undefined' &&
        location.protocol === 'https:' ? '; Secure' : '';
      document.cookie =
        `spellbook-auth-provider-logout-pending=${marker}; Path=/; Max-Age=31536000; SameSite=Lax${secure}`;
    }
    return storageStored || hasLogoutIntent();
  }

  function hasLogoutIntent() {
    let storagePending = false;
    try {
      storagePending = localStorage.getItem(logoutIntentKey) === 'pending';
    } catch {
    }
    const cookiePending = typeof document !== 'undefined' &&
      (document.cookie || '')
        .split(';')
        .map(value => value.trim())
        .includes('spellbook-auth-provider-logout-pending=pending');
    return storagePending || cookiePending;
  }

  function clearLogoutIntent() {
    try {
      localStorage.removeItem(logoutIntentKey);
    } catch {
    }
    if (typeof document !== 'undefined') {
      document.cookie =
        'spellbook-auth-provider-logout-pending=; Path=/; Max-Age=0; SameSite=Lax';
    }
    return !hasLogoutIntent();
  }

  function getPersistenceCapabilities() {
    let storageWorks = false;
    try {
      const probe = createMarker();
      localStorage.setItem(storageProbeKey, probe);
      storageWorks = localStorage.getItem(storageProbeKey) === probe;
      localStorage.removeItem(storageProbeKey);
    } catch {
    }

    let cookieWorks = false;
    if (typeof document !== 'undefined') {
      try {
        const probe = createMarker();
        document.cookie =
          `${cookieProbeName}=${probe}; Path=/; Max-Age=60; SameSite=Lax`;
        cookieWorks = (document.cookie || '')
          .split(';')
          .map(value => value.trim())
          .includes(`${cookieProbeName}=${probe}`);
        document.cookie = `${cookieProbeName}=; Path=/; Max-Age=0; SameSite=Lax`;
      } catch {
      }
    }

    return {
      storageWorks,
      durable: storageWorks || cookieWorks
    };
  }

  function createMarker() {
    const randomValue = typeof globalThis.crypto?.randomUUID === 'function'
      ? globalThis.crypto.randomUUID()
      : `${Date.now()}-${Math.random().toString(36).slice(2)}`;
    return randomValue;
  }

  window.spellbookAuthSession = {
    subscribe(target) {
      const persistence = getPersistenceCapabilities();
      if (!persistence.durable)
        throw new Error('No durable sign-out marker store is available.');

      if (typeof BroadcastChannel === 'function' && channel === null) {
        try {
          channel = new BroadcastChannel(channelName);
          channel.onmessage = event => {
            if (event.data?.type !== 'sign-out') return;
            const marker = String(event.data.marker || '');
            signOutHandlers.forEach(handler => handler(marker));
          };
        } catch {
        }
      }
      if (!persistence.storageWorks && channel === null)
        throw new Error('No cross-tab sign-out event transport is available.');

      const handledMarkers = new Set(readDurableMarkers());
      const handleSignOut = marker => {
        if (!marker ||
            handledMarkers.has(marker) ||
            locallyPublishedMarkers.has(marker)) return;
        handledMarkers.add(marker);
        Promise.resolve(target.invokeMethodAsync('HandleRemoteSignOutAsync'))
          .catch(() => console.error('Could not process a cross-tab account sign-out event.'));
      };
      signOutHandlers.push(handleSignOut);
      if (!storageListenerInstalled) {
        window.addEventListener('storage', event => {
          if (event.key !== generationKey || event.newValue === null) return;
          signOutHandlers.forEach(handler => handler(String(event.newValue)));
        });
        storageListenerInstalled = true;
      }
      if (!resumeListenerInstalled) {
        const reconcileMarkers = () => {
          const markers = readDurableMarkers();
          signOutHandlers.forEach(handler => {
            markers.forEach(marker => handler(marker));
          });
        };
        window.addEventListener('pageshow', reconcileMarkers);
        if (typeof document !== 'undefined' &&
            typeof document.addEventListener === 'function') {
          document.addEventListener('visibilitychange', () => {
            if (document.visibilityState === 'visible')
              reconcileMarkers();
          });
        }
        resumeListenerInstalled = true;
      }
    },
    publishSignOut() {
      const marker = createMarker();
      locallyPublishedMarkers.add(marker);
      const { persisted, storageStored } = persistMarker(marker);
      const intentStored = setLogoutIntent();
      let broadcastStored = false;
      if (typeof BroadcastChannel === 'function') {
        try {
          const publisher = channel ?? new BroadcastChannel(channelName);
          try {
            publisher.postMessage({ type: 'sign-out', marker });
            broadcastStored = true;
          } finally {
            if (publisher !== channel)
              publisher.close();
          }
        } catch {
        }
      }
      if (!persisted || !intentStored || (!broadcastStored && !storageStored))
        throw new Error('Cross-tab sign-out could not be durably published.');
    },
    getSignOutGeneration() {
      return readMarker();
    },
    hasPendingProviderLogout() {
      return hasLogoutIntent();
    },
    clearPendingProviderLogout() {
      if (!clearLogoutIntent())
        throw new Error('Cross-tab sign-out recovery state could not be cleared.');
    }
  };
})();

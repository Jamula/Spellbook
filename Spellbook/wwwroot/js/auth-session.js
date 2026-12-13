(() => {
  const generationKey = 'spellbook.auth.session.sign-out-generation.v1';
  const channelName = 'spellbook.auth.session.v1';
  const cookieName = 'spellbook-auth-signout-generation';
  const logoutIntentKey = 'spellbook.auth.session.provider-logout-pending.v1';
  const storageProbeKey = 'spellbook.auth.session.persistence-probe.v1';
  const cookieProbeName = 'spellbook-auth-persistence-probe';
  const presenceKeyPrefix = 'spellbook.auth.session.presence.v1.';
  const cleanupAckKeyPrefix = 'spellbook.auth.session.cleanup-ack.v1.';
  const cleanupWaitMilliseconds = 1250;
  const tabId = createMarker();
  const signOutHandlers = [];
  const locallyPublishedMarkers = new Set();
  const peers = new Set();
  let channel = null;
  let pendingCleanup = null;
  let storageListenerInstalled = false;
  let resumeListenerInstalled = false;
  let pagehideListenerInstalled = false;

  function readCookieMarker() {
    if (typeof document === 'undefined') return '';
    try {
      const match = (document.cookie || '')
        .split(';')
        .map(value => value.trim())
        .find(value => value.startsWith(`${cookieName}=`));
      return match?.slice(cookieName.length + 1) ?? '';
    } catch {
      return '';
    }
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
    if (typeof document !== 'undefined') try {
      const secure = typeof location !== 'undefined' &&
        location.protocol === 'https:' ? '; Secure' : '';
      document.cookie =
        `${cookieName}=${marker}; Path=/; Max-Age=31536000; SameSite=Lax${secure}`;
    } catch {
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
    if (typeof document !== 'undefined') try {
      const secure = typeof location !== 'undefined' &&
        location.protocol === 'https:' ? '; Secure' : '';
      document.cookie =
        `spellbook-auth-provider-logout-pending=${marker}; Path=/; Max-Age=31536000; SameSite=Lax${secure}`;
    } catch {
    }
    return storageStored || hasLogoutIntent();
  }

  function hasLogoutIntent() {
    let storagePending = false;
    try {
      storagePending = localStorage.getItem(logoutIntentKey) === 'pending';
    } catch {
    }
    let cookiePending = false;
    if (typeof document !== 'undefined') {
      try {
        cookiePending = (document.cookie || '')
          .split(';')
          .map(value => value.trim())
          .includes('spellbook-auth-provider-logout-pending=pending');
      } catch {
      }
    }
    return storagePending || cookiePending;
  }

  function clearLogoutIntent() {
    try {
      localStorage.removeItem(logoutIntentKey);
    } catch {
    }
    if (typeof document !== 'undefined') try {
      document.cookie =
        'spellbook-auth-provider-logout-pending=; Path=/; Max-Age=0; SameSite=Lax';
    } catch {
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

  function publishPresence(replyRequested) {
    try {
      localStorage.setItem(presenceKeyPrefix + tabId, String(Date.now()));
    } catch {
    }
    if (channel !== null) {
      try {
        channel.postMessage({ type: 'presence', tabId, reply: replyRequested });
      } catch {
      }
    }
  }

  function leavePresence() {
    try {
      localStorage.removeItem(presenceKeyPrefix + tabId);
    } catch {
    }
    if (channel !== null) {
      try {
        channel.postMessage({ type: 'leave', tabId });
      } catch {
      }
    }
  }

  function handleCleanupAck(message) {
    if (!pendingCleanup ||
        message.marker !== pendingCleanup.marker ||
        !pendingCleanup.peers.has(message.tabId)) return;
    pendingCleanup.results.set(message.tabId, message.succeeded === true);
    if (pendingCleanup.results.get(message.tabId) === false) {
      pendingCleanup.reject(
        new Error('A browser tab could not complete sign-out cleanup.'));
      return;
    }
    if ([...pendingCleanup.peers].every(
        peerId => pendingCleanup.results.get(peerId) === true)) {
      pendingCleanup.resolve();
    }
  }

  function acknowledgeCleanup(marker, succeeded) {
    const acknowledgement = {
      type: 'sign-out-ack',
      marker,
      tabId,
      succeeded
    };
    if (channel !== null) {
      try {
        channel.postMessage(acknowledgement);
      } catch {
      }
    }
    try {
      localStorage.setItem(
        `${cleanupAckKeyPrefix}${createMarker()}`,
        JSON.stringify(acknowledgement));
    } catch {
    }
  }

  function beginCleanupWait(marker) {
    const expectedPeers = new Set(peers);
    if (expectedPeers.size === 0)
      return { promise: Promise.resolve(), cancel() {} };

    let resolvePromise;
    let rejectPromise;
    let timeout;
    const promise = new Promise((resolve, reject) => {
      resolvePromise = resolve;
      rejectPromise = reject;
    });
    const cleanup = {
      marker,
      peers: expectedPeers,
      results: new Map(),
      resolve() {
        clearTimeout(timeout);
        if (pendingCleanup === cleanup)
          pendingCleanup = null;
        resolvePromise();
      },
      reject(error) {
        clearTimeout(timeout);
        if (pendingCleanup === cleanup)
          pendingCleanup = null;
        rejectPromise(error);
      }
    };
    timeout = setTimeout(
      () => cleanup.reject(
        new Error('A browser tab did not acknowledge sign-out cleanup.')),
      cleanupWaitMilliseconds);
    pendingCleanup = cleanup;
    return {
      promise,
      cancel() {
        clearTimeout(timeout);
        if (pendingCleanup === cleanup)
          pendingCleanup = null;
      }
    };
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
            if (event.data?.type === 'presence') {
              const peerId = String(event.data.tabId || '');
              if (!peerId || peerId === tabId) return;
              peers.add(peerId);
              if (event.data.reply === true)
                publishPresence(false);
              return;
            }
            if (event.data?.type === 'leave') {
              peers.delete(String(event.data.tabId || ''));
              return;
            }
            if (event.data?.type === 'sign-out-ack') {
              handleCleanupAck(event.data);
              return;
            }
            if (event.data?.type !== 'sign-out') return;
            const marker = String(event.data.marker || '');
            signOutHandlers.forEach(handler => handler(marker));
          };
          publishPresence(true);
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
          .then(
            () => acknowledgeCleanup(marker, true),
            () => {
              acknowledgeCleanup(marker, false);
              console.error('Could not process a cross-tab account sign-out event.');
            });
      };
      signOutHandlers.push(handleSignOut);
      if (!storageListenerInstalled) {
        window.addEventListener('storage', event => {
          if (event.key?.startsWith(presenceKeyPrefix)) {
            const peerId = event.key.slice(presenceKeyPrefix.length);
            if (!peerId || peerId === tabId) return;
            if (event.newValue === null) {
              peers.delete(peerId);
            } else if (!peers.has(peerId)) {
              peers.add(peerId);
              publishPresence(false);
            }
            return;
          }
          if (event.key?.startsWith(cleanupAckKeyPrefix)) {
            if (event.newValue === null) return;
            try {
              handleCleanupAck(JSON.parse(event.newValue));
            } catch {
            }
            try {
              localStorage.removeItem(event.key);
            } catch {
            }
            return;
          }
          if (event.key === generationKey && event.newValue !== null)
            signOutHandlers.forEach(handler => handler(String(event.newValue)));
        });
        publishPresence(true);
        storageListenerInstalled = true;
      }
      if (!pagehideListenerInstalled) {
        window.addEventListener('pagehide', leavePresence);
        pagehideListenerInstalled = true;
      }
      if (!resumeListenerInstalled) {
        const reconcileMarkers = () => {
          publishPresence(true);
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
    async publishSignOut() {
      const marker = createMarker();
      locallyPublishedMarkers.add(marker);
      const cleanupWait = beginCleanupWait(marker);
      const intentStored = setLogoutIntent();
      if (!intentStored) {
        cleanupWait.cancel();
        throw new Error('Cross-tab sign-out could not be durably published.');
      }
      const { persisted, storageStored } = persistMarker(marker);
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
      if (!persisted || (!broadcastStored && !storageStored)) {
        cleanupWait.cancel();
        throw new Error('Cross-tab sign-out could not be durably published.');
      }
      await cleanupWait.promise;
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

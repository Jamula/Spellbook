(() => {
  const generationKey = 'spellbook.auth.session.sign-out-generation.v1';
  const channelName = 'spellbook.auth.session.v1';
  const cookieName = 'spellbook-auth-signout-generation';
  const logoutIntentKey = 'spellbook.auth.session.provider-logout-pending.v1';
  const localPublicationKey =
    'spellbook.auth.session.local-provider-logout-publication.v1';
  const takeoverClaimKey =
    'spellbook.auth.session.provider-logout-takeover-claim.v1';
  const localTakeoverClaimKey =
    'spellbook.auth.session.local-provider-logout-takeover-claim.v1';
  const takeoverClaimCookieName =
    'spellbook-auth-provider-logout-takeover-claim';
  const storageProbeKey = 'spellbook.auth.session.persistence-probe.v1';
  const cookieProbeName = 'spellbook-auth-persistence-probe';
  const presenceKeyPrefix = 'spellbook.auth.session.presence.v1.';
  const suspendedKeyPrefix = 'spellbook.auth.session.suspended.v1.';
  const suspendedCookiePrefix =
    'spellbook-auth-session-suspended-v1-';
  const providerLogoutNavigationKeyPrefix =
    'spellbook.auth.session.provider-logout-navigation.v1.';
  const providerLogoutNavigationCookiePrefix =
    'spellbook-auth-session-provider-logout-navigation-v1-';
  const cleanupAckKeyPrefix = 'spellbook.auth.session.cleanup-ack.v1.';
  const cleanupAckKey = `${cleanupAckKeyPrefix}current`;
  const peerHeartbeatMilliseconds = 500;
  const peerExpiryMilliseconds = 1500;
  const cleanupWaitMilliseconds =
    peerExpiryMilliseconds + peerHeartbeatMilliseconds;
  const peerSuspensionExpiryMilliseconds = peerExpiryMilliseconds;
  const providerLogoutNavigationExpiryMilliseconds = 5 * 60 * 1000;
  const logoutIntentLockName = 'spellbook.auth.session.provider-logout-lock.v1';
  const tabId = createMarker();
  const signOutHandlers = [];
  const locallyPublishedMarkers = new Set();
  const peers = new Map();
  const suspendedPeers = new Map();
  const providerLogoutNavigations = new Map();
  let channel = null;
  let pendingCleanup = null;
  let heartbeatTimer = null;
  let storageListenerInstalled = false;
  let resumeListenerInstalled = false;
  let pagehideListenerInstalled = false;
  let presenceSuspended = false;
  let localProviderLogoutClaim = null;
  let providerLogoutPublicationInProgress = false;
  let presenceRevision = 0;
  let reconciledMarker = '';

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

  function getLocalStorage() {
    try {
      return globalThis.localStorage ?? null;
    } catch {
      return null;
    }
  }

  function readDurableMarkers() {
    let storageMarker = '';
    try {
      storageMarker =
        getLocalStorage()?.getItem(generationKey) || '';
    } catch {
    }
    const cookieMarker = readCookieMarker();
    return [...new Set([storageMarker, cookieMarker].filter(Boolean))]
      .sort();
  }

  function readMarker() {
    return selectMarker(readDurableMarkers());
  }

  function selectMarker(markers) {
    return [...markers]
      .sort(compareMarkers)
      .at(-1) ?? '';
  }

  function compareMarkers(left, right) {
    return getMarkerTimestamp(left) - getMarkerTimestamp(right);
  }

  function getMarkerTimestamp(marker) {
    const match = /^([0-9a-z]+)-/.exec(marker);
    if (!match) return 0;
    const parsed = Number.parseInt(match[1], 36);
    return Number.isFinite(parsed) ? parsed : 0;
  }

  function createSignOutMarker(durableMarkers) {
    const timestamp = durableMarkers.reduce(
      (latest, marker) => Math.max(latest, getMarkerTimestamp(marker)),
      Date.now());
    return `${(timestamp + 1).toString(36)}-${createMarker()}`;
  }

  function recordLocalProviderLogoutPublication(marker, completed) {
    if (typeof globalThis.sessionStorage === 'undefined') return true;
    try {
      globalThis.sessionStorage.setItem(
        localPublicationKey,
        JSON.stringify({
          SignOutGeneration: marker,
          Completed: completed
        }));
      return true;
    } catch {
      return false;
    }
  }

  function getLocalProviderLogoutPublication() {
    if (typeof globalThis.sessionStorage === 'undefined') return null;
    try {
      const publication = JSON.parse(
        globalThis.sessionStorage.getItem(localPublicationKey) || 'null');
      return publication &&
          typeof publication.SignOutGeneration === 'string' &&
          typeof publication.Completed === 'boolean'
        ? publication
        : null;
    } catch {
      return null;
    }
  }

  function getTakeoverClaim(storage, key) {
    try {
      const claim = JSON.parse(storage?.getItem(key) || 'null');
      return isTakeoverClaim(claim)
        ? claim
        : null;
    } catch {
      return null;
    }
  }

  function isTakeoverClaim(claim) {
    return claim &&
      typeof claim.SignOutGeneration === 'string' &&
      typeof claim.TabId === 'string' &&
      (claim.ClaimedAt === undefined ||
        Number.isFinite(claim.ClaimedAt));
  }

  function getCookieTakeoverClaim() {
    try {
      const serialized = readCookie(takeoverClaimCookieName);
      const claim = JSON.parse(
        serialized ? decodeURIComponent(serialized) : 'null');
      return isTakeoverClaim(claim) ? claim : null;
    } catch {
      return null;
    }
  }

  function persistTakeoverClaim(storage, key, claim) {
    try {
      const serialized = JSON.stringify(claim);
      storage.setItem(key, serialized);
      return storage.getItem(key) === serialized;
    } catch {
      return false;
    }
  }

  function persistCookieTakeoverClaim(claim) {
    if (typeof document === 'undefined') return false;
    try {
      const serialized = JSON.stringify(claim);
      const secure = typeof location !== 'undefined' &&
        location.protocol === 'https:' ? '; Secure' : '';
      document.cookie =
        `${takeoverClaimCookieName}=${encodeURIComponent(serialized)}; Path=/; Max-Age=31536000; SameSite=Lax${secure}`;
      const persisted = readCookie(takeoverClaimCookieName);
      return persisted &&
        decodeURIComponent(persisted) === serialized;
    } catch {
      return false;
    }
  }

  function getSharedTakeoverClaims() {
    return [
      getTakeoverClaim(getLocalStorage(), takeoverClaimKey),
      getCookieTakeoverClaim()
    ].filter(Boolean);
  }

  function selectTakeoverClaim(claims) {
    return claims.reduce((selected, claim) => {
      if (selected === null ||
          (claim.ClaimedAt ?? 0) > (selected.ClaimedAt ?? 0)) {
        return claim;
      }
      return selected;
    }, null);
  }

  function persistSharedTakeoverClaim(claim) {
    const storageStored = persistTakeoverClaim(
      getLocalStorage(),
      takeoverClaimKey,
      claim);
    const cookieStored = persistCookieTakeoverClaim(claim);
    return storageStored || cookieStored;
  }

  function persistLocalProviderLogoutClaim(marker) {
    const claim = {
      SignOutGeneration: marker,
      TabId: tabId,
      ClaimedAt: Date.now()
    };
    const sharedStored = persistSharedTakeoverClaim(claim);
    if (typeof globalThis.sessionStorage === 'undefined')
      return sharedStored;
    try {
      persistTakeoverClaim(
        globalThis.sessionStorage,
        localTakeoverClaimKey,
        claim);
    } catch {
    }
    localProviderLogoutClaim = claim;
    return sharedStored;
  }

  function clearTakeoverClaim() {
    const ownedTabIds = new Set([
      ...getSharedTakeoverClaims(),
      getTakeoverClaim(globalThis.sessionStorage, localTakeoverClaimKey),
      localProviderLogoutClaim
    ].filter(Boolean).map(claim => claim.TabId));
    try {
      getLocalStorage()?.removeItem(takeoverClaimKey);
    } catch {
    }
    try {
      globalThis.sessionStorage?.removeItem(localTakeoverClaimKey);
    } catch {
    }
    localProviderLogoutClaim = null;
    if (typeof document !== 'undefined') try {
      document.cookie =
        `${takeoverClaimCookieName}=; Path=/; Max-Age=0; SameSite=Lax`;
    } catch {
    }
    ownedTabIds.forEach(
      peerId => confirmProviderLogoutNavigationCleanup(peerId));
  }

  function persistMarker(marker) {
    let storageStored = false;
    try {
      const storage = getLocalStorage();
      storage?.setItem(generationKey, marker);
      storageStored = storage?.getItem(generationKey) === marker;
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

  function readCookie(name) {
    if (typeof document === 'undefined') return '';
    try {
      const match = (document.cookie || '')
        .split(';')
        .map(value => value.trim())
        .find(value => value.startsWith(`${name}=`));
      return match?.slice(name.length + 1) ?? '';
    } catch {
      return '';
    }
  }

  function readLogoutIntentGenerations() {
    const generations = [];
    try {
      const value = getLocalStorage()?.getItem(logoutIntentKey);
      if (value)
        generations.push(value);
    } catch {
    }
    const cookieValue = readCookie(
      'spellbook-auth-provider-logout-pending');
    if (cookieValue)
      generations.push(cookieValue);
    return [...new Set(generations)];
  }

  function setLogoutIntent(marker) {
    let storageStored = false;
    try {
      const storage = getLocalStorage();
      storage?.setItem(logoutIntentKey, marker);
      storageStored = storage?.getItem(logoutIntentKey) === marker;
    } catch {
    }
    if (typeof document !== 'undefined') try {
      const secure = typeof location !== 'undefined' &&
        location.protocol === 'https:' ? '; Secure' : '';
      document.cookie =
        `spellbook-auth-provider-logout-pending=${marker}; Path=/; Max-Age=31536000; SameSite=Lax${secure}`;
    } catch {
    }
    return storageStored ||
      readLogoutIntentGenerations().includes(marker);
  }

  function hasLogoutIntent() {
    return readLogoutIntentGenerations().length > 0;
  }

  function clearLogoutIntent(expectedSignOutGeneration) {
    const generations = readLogoutIntentGenerations();
    if (generations.length === 0)
      return true;
    const durableMarkers = readDurableMarkers();
    if (expectedSignOutGeneration === '' ||
        expectedSignOutGeneration !== selectMarker(durableMarkers) ||
        generations.some(
          generation => !durableMarkers.includes(generation))) {
      return false;
    }
    try {
      getLocalStorage()?.removeItem(logoutIntentKey);
    } catch {
    }
    if (typeof document !== 'undefined') try {
      document.cookie =
        'spellbook-auth-provider-logout-pending=; Path=/; Max-Age=0; SameSite=Lax';
    } catch {
    }
    clearTakeoverClaim();
    return !hasLogoutIntent();
  }

  async function withLogoutIntentLock(action) {
    if (globalThis.navigator?.locks?.request) {
      return globalThis.navigator.locks.request(
        logoutIntentLockName,
        action);
    }
    if (typeof globalThis.navigator !== 'undefined')
      throw new Error(
        'Cross-tab sign-out coordination requires Web Locks.');
    return action();
  }

  function getPersistenceCapabilities() {
    let storageWorks = false;
    try {
      const probe = createMarker();
      const storage = getLocalStorage();
      storage?.setItem(storageProbeKey, probe);
      storageWorks = storage?.getItem(storageProbeKey) === probe;
      storage?.removeItem(storageProbeKey);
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
    if (presenceSuspended) return;
    try {
      getLocalStorage()?.setItem(
        presenceKeyPrefix + tabId,
        String(Date.now()));
    } catch {
    }
    if (channel !== null) {
      try {
        channel.postMessage({ type: 'presence', tabId, reply: replyRequested });
      } catch {
      }
    }
    refreshPeerMembership();
  }

  function leavePresence(messageType = 'leave') {
    try {
      getLocalStorage()?.removeItem(presenceKeyPrefix + tabId);
    } catch {
    }
    if (channel !== null) {
      try {
        channel.postMessage({ type: messageType, tabId });
      } catch {
      }
    }
  }

  function persistPeerSuspension(peerId, suspendedAt = Date.now()) {
    const suspendedValue = String(suspendedAt);
    let storageStored = false;
    try {
      const storage = getLocalStorage();
      storage?.setItem(
        suspendedKeyPrefix + peerId,
        suspendedValue);
      storageStored =
        storage?.getItem(suspendedKeyPrefix + peerId) ===
          suspendedValue;
    } catch {
    }
    if (typeof document !== 'undefined') try {
      const secure = typeof location !== 'undefined' &&
        location.protocol === 'https:' ? '; Secure' : '';
      document.cookie =
        `${suspendedCookiePrefix}${peerId}=${suspendedValue}; Path=/; Max-Age=31536000; SameSite=Lax${secure}`;
    } catch {
    }
    return storageStored || readCookie(
      `${suspendedCookiePrefix}${peerId}`) === suspendedValue;
  }

  function isPeerSuspensionCurrent(suspendedAt, now = Date.now()) {
    return Number.isFinite(suspendedAt) &&
      suspendedAt > 0 &&
      suspendedAt <= now &&
      now - suspendedAt <= peerSuspensionExpiryMilliseconds;
  }

  function markPeerSuspended(peerId, suspendedAt = Date.now()) {
    if (!peerId || peerId === tabId) return;
    const timestamp = Number(suspendedAt);
    if (!isPeerSuspensionCurrent(timestamp)) {
      if (hasLogoutIntent()) {
        peers.delete(peerId);
        suspendedPeers.set(peerId, timestamp);
        if (pendingCleanup) {
          pendingCleanup.peers.add(peerId);
          pendingCleanup.suspendedPeers.add(peerId);
        }
        return;
      }
      expirePeerSuspension(peerId, timestamp);
      return;
    }
    peers.delete(peerId);
    suspendedPeers.set(peerId, timestamp);
    if (pendingCleanup) {
      pendingCleanup.peers.add(peerId);
      pendingCleanup.suspendedPeers.add(peerId);
    }
  }

  function confirmPeerSuspendedCleanup(peerId) {
    if (!peerId) return;
    suspendedPeers.delete(peerId);
    try {
      getLocalStorage()?.removeItem(suspendedKeyPrefix + peerId);
    } catch {
    }
    if (typeof document !== 'undefined') try {
      document.cookie =
        `${suspendedCookiePrefix}${peerId}=; Path=/; Max-Age=0; SameSite=Lax`;
    } catch {
    }
  }

  function expirePeerSuspension(peerId, suspendedAt) {
    if (!peerId) return false;
    const expected = Number(suspendedAt);
    if (!Number.isFinite(expected)) return false;
    let storageValue = '';
    try {
      storageValue =
        getLocalStorage()?.getItem(suspendedKeyPrefix + peerId) || '';
      if (storageValue !== '' &&
          Number(storageValue) > expected)
        return false;
    } catch {
    }
    const cookieValue = readCookie(
      `${suspendedCookiePrefix}${peerId}`);
    if (cookieValue !== '' &&
        Number(cookieValue) > expected)
      return false;

    if ((suspendedPeers.get(peerId) ?? 0) <= expected ||
        !suspendedPeers.has(peerId))
      suspendedPeers.delete(peerId);
    if (storageValue !== '' &&
        Number(storageValue) <= expected) try {
      getLocalStorage()?.removeItem(suspendedKeyPrefix + peerId);
    } catch {
    }
    if (cookieValue !== '' &&
        Number(cookieValue) <= expected &&
        typeof document !== 'undefined') try {
      document.cookie =
        `${suspendedCookiePrefix}${peerId}=; Path=/; Max-Age=0; SameSite=Lax`;
    } catch {
    }
    return true;
  }

  function persistProviderLogoutNavigation(
    peerId,
    navigatedAt = Date.now()) {
    const navigatedValue = String(navigatedAt);
    let storageStored = false;
    try {
      const storage = getLocalStorage();
      storage?.setItem(
        providerLogoutNavigationKeyPrefix + peerId,
        navigatedValue);
      storageStored =
        storage?.getItem(
          providerLogoutNavigationKeyPrefix + peerId) === navigatedValue;
    } catch {
    }
    if (typeof document !== 'undefined') try {
      const secure = typeof location !== 'undefined' &&
        location.protocol === 'https:' ? '; Secure' : '';
      document.cookie =
        `${providerLogoutNavigationCookiePrefix}${peerId}=${navigatedValue}; Path=/; Max-Age=31536000; SameSite=Lax${secure}`;
    } catch {
    }
    providerLogoutNavigations.set(peerId, Number(navigatedAt));
    return storageStored || readCookie(
      `${providerLogoutNavigationCookiePrefix}${peerId}`) ===
        navigatedValue;
  }

  function isProviderLogoutNavigationCurrent(
    navigatedAt,
    now = Date.now()) {
    return Number.isFinite(navigatedAt) &&
      navigatedAt > 0 &&
      navigatedAt <= now &&
      now - navigatedAt <= providerLogoutNavigationExpiryMilliseconds;
  }

  function markProviderLogoutNavigating(
    peerId,
    navigatedAt = Date.now()) {
    if (!peerId) return;
    const timestamp = Number(navigatedAt);
    if (!isProviderLogoutNavigationCurrent(timestamp)) {
      expireProviderLogoutNavigation(peerId, timestamp);
      return;
    }
    providerLogoutNavigations.set(peerId, timestamp);
  }

  function confirmProviderLogoutNavigationCleanup(peerId) {
    if (!peerId) return;
    providerLogoutNavigations.delete(peerId);
    try {
      getLocalStorage()?.removeItem(
        providerLogoutNavigationKeyPrefix + peerId);
    } catch {
    }
    if (typeof document !== 'undefined') try {
      document.cookie =
        `${providerLogoutNavigationCookiePrefix}${peerId}=; Path=/; Max-Age=0; SameSite=Lax`;
    } catch {
    }
  }

  function expireProviderLogoutNavigation(peerId, navigatedAt) {
    if (!peerId) return false;
    const expected = Number(navigatedAt);
    if (!Number.isFinite(expected)) return false;
    let storageValue = '';
    try {
      storageValue =
        getLocalStorage()?.getItem(
          providerLogoutNavigationKeyPrefix + peerId) || '';
      if (storageValue !== '' &&
          Number(storageValue) > expected)
        return false;
    } catch {
    }
    const cookieValue = readCookie(
      `${providerLogoutNavigationCookiePrefix}${peerId}`);
    if (cookieValue !== '' &&
        Number(cookieValue) > expected)
      return false;

    if ((providerLogoutNavigations.get(peerId) ?? 0) <= expected ||
        !providerLogoutNavigations.has(peerId))
      providerLogoutNavigations.delete(peerId);
    if (storageValue !== '' &&
        Number(storageValue) <= expected) try {
      getLocalStorage()?.removeItem(
        providerLogoutNavigationKeyPrefix + peerId);
    } catch {
    }
    if (cookieValue !== '' &&
        Number(cookieValue) <= expected &&
        typeof document !== 'undefined') try {
      document.cookie =
        `${providerLogoutNavigationCookiePrefix}${peerId}=; Path=/; Max-Age=0; SameSite=Lax`;
    } catch {
    }
    return true;
  }

  function ownsPendingProviderLogoutClaim() {
    if (!hasLogoutIntent()) return false;
    const generation = selectMarker(readDurableMarkers());
    const sharedClaim = selectTakeoverClaim(
      getSharedTakeoverClaims().filter(
        claim => claim.SignOutGeneration === generation));
    return sharedClaim?.TabId === tabId;
  }

  function suspendPresence() {
    presenceSuspended = true;
    presenceRevision += 1;
    persistPeerSuspension(tabId);
    if (channel !== null) {
      try {
        channel.postMessage({ type: 'suspend', tabId });
      } catch {
      }
    }
    leavePresence();
  }

  function retirePresence() {
    presenceSuspended = true;
    presenceRevision += 1;
    confirmPeerSuspendedCleanup(tabId);
    confirmProviderLogoutNavigationCleanup(tabId);
    leavePresence('retire');
  }

  function markPeer(peerId, seenAt = Date.now()) {
    if (!peerId || peerId === tabId) return;
    peers.set(peerId, seenAt);
    if (pendingCleanup) {
      pendingCleanup.peers.add(peerId);
      publishSignOutMarker(pendingCleanup.marker);
    }
  }

  function refreshPeerMembership() {
    const now = Date.now();
    const suspensions = new Map();
    const navigations = new Map();
    try {
      const storage = getLocalStorage();
      for (let index = 0;
          index < (storage?.length ?? 0);
          index += 1) {
        const key = storage?.key(index);
        if (key?.startsWith(presenceKeyPrefix)) {
          const peerId = key.slice(presenceKeyPrefix.length);
          const seenAt = Number(storage?.getItem(key) || '0');
          if (seenAt > 0 &&
              seenAt <= now &&
              now - seenAt <= peerExpiryMilliseconds) {
            markPeer(peerId, seenAt);
          } else {
            peers.delete(peerId);
            storage?.removeItem(key);
            index -= 1;
          }
        } else if (key?.startsWith(suspendedKeyPrefix)) {
          const peerId = key.slice(suspendedKeyPrefix.length);
          const suspendedAt =
            Number(storage?.getItem(key) || '0');
          suspensions.set(
            peerId,
            Math.max(suspensions.get(peerId) || 0, suspendedAt));
        } else if (key?.startsWith(providerLogoutNavigationKeyPrefix)) {
          const peerId = key.slice(
            providerLogoutNavigationKeyPrefix.length);
          const navigatedAt =
            Number(storage?.getItem(key) || '0');
          navigations.set(
            peerId,
            Math.max(navigations.get(peerId) || 0, navigatedAt));
        }
      }
    } catch {
    }
    if (typeof document !== 'undefined') try {
      for (const value of (document.cookie || '')
        .split(';')
        .map(cookie => cookie.trim())) {
        if (value.startsWith(`${suspendedCookiePrefix}`)) {
          const peerId = value
            .slice(suspendedCookiePrefix.length)
            .split('=', 1)[0];
          const suspendedAt = Number(
            value.slice(
              suspendedCookiePrefix.length + peerId.length + 1) ||
            '0');
          suspensions.set(
            peerId,
            Math.max(suspensions.get(peerId) || 0, suspendedAt));
        } else if (value.startsWith(
            `${providerLogoutNavigationCookiePrefix}`)) {
          const peerId = value
            .slice(providerLogoutNavigationCookiePrefix.length)
            .split('=', 1)[0];
          const navigatedAt = Number(
            value.slice(
              providerLogoutNavigationCookiePrefix.length +
                peerId.length +
                1) ||
            '0');
          navigations.set(
            peerId,
            Math.max(navigations.get(peerId) || 0, navigatedAt));
        }
      }
    } catch {
    }
    for (const [peerId, suspendedAt] of suspendedPeers) {
      if (!suspensions.has(peerId))
        suspensions.set(peerId, suspendedAt);
    }
    for (const [peerId, suspendedAt] of suspensions) {
      if (isPeerSuspensionCurrent(suspendedAt, now))
        markPeerSuspended(peerId, suspendedAt);
      else
        expirePeerSuspension(peerId, suspendedAt);
    }
    for (const [peerId, navigatedAt] of providerLogoutNavigations) {
      if (!navigations.has(peerId))
        navigations.set(peerId, navigatedAt);
    }
    for (const [peerId, navigatedAt] of navigations) {
      if (isProviderLogoutNavigationCurrent(navigatedAt, now))
        markProviderLogoutNavigating(peerId, navigatedAt);
      else
        expireProviderLogoutNavigation(peerId, navigatedAt);
    }
    for (const [peerId, seenAt] of peers) {
      if (seenAt > now ||
          now - seenAt > peerExpiryMilliseconds)
        peers.delete(peerId);
    }
  }

  function publishSignOutMarker(marker) {
    if (typeof BroadcastChannel !== 'function') return false;
    try {
      const publisher = channel ?? new BroadcastChannel(channelName);
      try {
        publisher.postMessage({ type: 'sign-out', marker });
        return true;
      } finally {
        if (publisher !== channel)
          publisher.close();
      }
    } catch {
      return false;
    }
  }

  function handleCleanupAck(message) {
    if (!message ||
        typeof message.marker !== 'string' ||
        !message.tabId ||
        message.tabId === tabId) return;
    const peerId = String(message.tabId);
    if (message.succeeded === true &&
        message.marker === readMarker())
      confirmPeerSuspendedCleanup(peerId);
    if (!pendingCleanup || message.marker !== pendingCleanup.marker) return;
    pendingCleanup.peers.add(peerId);
    pendingCleanup.results.set(
      peerId,
      message.succeeded === true);
    if (pendingCleanup.results.get(peerId) === false) {
      pendingCleanup.reject(
        new Error('A browser tab could not complete sign-out cleanup.'));
      return;
    }
    pendingCleanup.resolveWhenReady();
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
      getLocalStorage()?.setItem(
        cleanupAckKey,
        JSON.stringify(acknowledgement));
    } catch {
    }
  }

  function removeLegacyCleanupAcknowledgements() {
    try {
      const storage = getLocalStorage();
      for (let index = 0;
          index < (storage?.length ?? 0);
          index += 1) {
        const key = storage?.key(index);
        if (!key?.startsWith(cleanupAckKeyPrefix) ||
            key === cleanupAckKey) continue;
        storage?.removeItem(key);
        index -= 1;
      }
    } catch {
    }
  }

  function beginCleanupWait(marker) {
    refreshPeerMembership();
    const expectedPeers = new Set([
      ...peers.keys(),
      ...suspendedPeers.keys()
    ]);
    const suspendedExpectedPeers = new Set(suspendedPeers.keys());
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
      suspendedPeers: suspendedExpectedPeers,
      results: new Map(),
      resolveWhenReady() {
        if (this.discoveryComplete &&
            [...this.peers].every(
              peerId => this.results.get(peerId) === true)) {
          this.resolve();
        }
      },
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
    cleanup.discoveryComplete = false;
    pendingCleanup = cleanup;
    timeout = setTimeout(() => {
      if (pendingCleanup !== cleanup) return;
      refreshPeerMembership();
      for (const peerId of cleanup.peers) {
        if (!peers.has(peerId) &&
            !suspendedPeers.has(peerId) &&
            !cleanup.suspendedPeers.has(peerId))
          cleanup.peers.delete(peerId);
      }
      cleanup.discoveryComplete = true;
      if ([...cleanup.peers].every(
          peerId => cleanup.results.get(peerId) === true)) {
        cleanup.resolve();
      } else {
        cleanup.reject(
          new Error('A browser tab did not acknowledge sign-out cleanup.'));
      }
    }, cleanupWaitMilliseconds);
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
      if (typeof globalThis.navigator !== 'undefined' &&
          typeof globalThis.navigator.locks?.request !== 'function')
        throw new Error(
          'Cross-tab sign-out coordination requires Web Locks.');

      if (typeof BroadcastChannel === 'function' && channel === null) {
        try {
          channel = new BroadcastChannel(channelName);
          channel.onmessage = event => {
            if (event.data?.type === 'presence') {
              const peerId = String(event.data.tabId || '');
              if (!peerId || peerId === tabId) return;
              markPeer(peerId);
              if (event.data.reply === true)
                publishPresence(false);
              return;
            }
            if (event.data?.type === 'leave') {
              peers.delete(String(event.data.tabId || ''));
              return;
            }
            if (event.data?.type === 'retire') {
              const peerId = String(event.data.tabId || '');
              peers.delete(peerId);
              suspendedPeers.delete(peerId);
              return;
            }
            if (event.data?.type === 'suspend') {
              peers.delete(String(event.data.tabId || ''));
              markPeerSuspended(String(event.data.tabId || ''), Date.now());
              return;
            }
            if (event.data?.type === 'sign-out-ack') {
              handleCleanupAck(event.data);
              return;
            }
            if (event.data?.type !== 'sign-out') return;
            const marker = String(event.data.marker || '');
            signOutHandlers.forEach(handler => handler(marker, true));
          };
          publishPresence(true);
        } catch {
        }
      }
      if (!persistence.storageWorks && channel === null)
        throw new Error('No cross-tab sign-out event transport is available.');

      const initialMarkers = new Set(readDurableMarkers());
      if (!hasLogoutIntent())
        reconciledMarker = selectMarker(initialMarkers);
      const handledMarkers = new Map();
      const handleSignOut = (marker, replay = false, force = false) => {
        const existing = handledMarkers.get(marker);
        if (existing)
          return existing;
        if (!marker ||
            (!force &&
              initialMarkers.has(marker) &&
              (!replay || !hasLogoutIntent())) ||
            locallyPublishedMarkers.has(marker)) return true;
        const cleanup = Promise.resolve(target.invokeMethodAsync(
            'HandleRemoteSignOutAsync'))
          .then(
            () => {
              reconciledMarker = selectMarker([
                reconciledMarker,
                marker
              ]);
              acknowledgeCleanup(marker, true);
              return true;
            },
            () => {
              handledMarkers.delete(marker);
              acknowledgeCleanup(marker, false);
              console.error('Could not process a cross-tab account sign-out event.');
              return false;
            });
        handledMarkers.set(marker, cleanup);
        return cleanup;
      };
      signOutHandlers.push(handleSignOut);
      removeLegacyCleanupAcknowledgements();
      if (!storageListenerInstalled) {
        window.addEventListener('storage', event => {
          if (event.key?.startsWith(
              providerLogoutNavigationKeyPrefix)) {
            const peerId = event.key.slice(
              providerLogoutNavigationKeyPrefix.length);
            if (!peerId) return;
            if (event.newValue === null) {
              providerLogoutNavigations.delete(peerId);
            } else {
              markProviderLogoutNavigating(
                peerId,
                Number(event.newValue));
            }
            return;
          }
          if (event.key?.startsWith(suspendedKeyPrefix)) {
            const peerId = event.key.slice(suspendedKeyPrefix.length);
            if (!peerId || peerId === tabId) return;
            if (event.newValue === null) {
              peers.delete(peerId);
              suspendedPeers.delete(peerId);
            } else {
              markPeerSuspended(peerId, Number(event.newValue));
            }
            return;
          }
          if (event.key?.startsWith(presenceKeyPrefix)) {
            const peerId = event.key.slice(presenceKeyPrefix.length);
            if (!peerId || peerId === tabId) return;
            if (event.newValue === null) {
              peers.delete(peerId);
            } else {
              const wasKnown = peers.has(peerId);
              markPeer(peerId, Number(event.newValue));
              if (!wasKnown)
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
              getLocalStorage()?.removeItem(event.key);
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
        window.addEventListener('pagehide', event => {
          if (ownsPendingProviderLogoutClaim()) {
            persistProviderLogoutNavigation(tabId);
            suspendPresence();
          } else if (event?.persisted === true) {
            suspendPresence();
          } else {
            retirePresence();
          }
        });
        pagehideListenerInstalled = true;
      }
      if (!resumeListenerInstalled) {
        const reconcileMarkers = async () => {
          presenceSuspended = true;
          const revision = ++presenceRevision;
          leavePresence();
          const marker = readMarker();
          const results = signOutHandlers.map(handler =>
            handler(marker, false, marker !== reconciledMarker));
          const completed = results.every(result => result === true);
          const reconciled = completed
            ? results
            : await Promise.all(results);
          if (revision !== presenceRevision ||
              reconciled.some(result => result === false)) {
            return false;
          }
          confirmPeerSuspendedCleanup(tabId);
          confirmProviderLogoutNavigationCleanup(tabId);
          presenceSuspended = false;
          publishPresence(true);
          return true;
        };
        window.addEventListener('pageshow', reconcileMarkers);
        if (typeof document !== 'undefined' &&
            typeof document.addEventListener === 'function') {
          document.addEventListener('visibilitychange', () => {
            if (document.visibilityState === 'hidden')
              suspendPresence();
            else if (document.visibilityState === 'visible')
              return reconcileMarkers();
          });
        }
        resumeListenerInstalled = true;
      }
      if (heartbeatTimer === null &&
          typeof setInterval === 'function') {
        heartbeatTimer = setInterval(
          () => publishPresence(false),
          peerHeartbeatMilliseconds);
      }
      readDurableMarkers().forEach(marker => handleSignOut(marker, true));
    },
    async publishSignOut() {
      if (providerLogoutPublicationInProgress ||
          pendingCleanup !== null)
        throw new Error('Cross-tab sign-out cleanup is already in progress.');
      providerLogoutPublicationInProgress = true;
      let cleanupWait = null;
      let marker = '';
      try {
        const persistedState = await withLogoutIntentLock(() => {
          marker = createSignOutMarker(readDurableMarkers());
          locallyPublishedMarkers.add(marker);
          publishPresence(true);
          cleanupWait = beginCleanupWait(marker);
          if (!recordLocalProviderLogoutPublication(marker, false)) {
            throw new Error(
              'The local sign-out publication could not be persisted.');
          }
          if (!persistLocalProviderLogoutClaim(marker)) {
            throw new Error(
              'The local sign-out ownership could not be persisted.');
          }
          const intentStored = setLogoutIntent(marker);
          const persistedState = persistMarker(marker);
          return { intentStored, ...persistedState };
        });
        const { intentStored, persisted, storageStored } = persistedState;
        if (!intentStored)
          throw new Error('Cross-tab sign-out could not be durably published.');
        const broadcastStored = publishSignOutMarker(marker);
        if (!persisted || (!broadcastStored && !storageStored))
          throw new Error('Cross-tab sign-out could not be durably published.');
        await cleanupWait.promise;
        if (!recordLocalProviderLogoutPublication(marker, true))
          throw new Error(
            'The completed sign-out publication could not be persisted.');
        return marker;
      } catch (error) {
        cleanupWait?.cancel();
        throw error;
      } finally {
        providerLogoutPublicationInProgress = false;
      }
    },
    getSignOutGeneration() {
      return readMarker();
    },
    getLocalProviderLogoutPublication() {
      return getLocalProviderLogoutPublication();
    },
    async claimPendingProviderLogout(expectedSignOutGeneration) {
      return withLogoutIntentLock(() => {
        const generations = readLogoutIntentGenerations();
        const durableMarkers = readDurableMarkers();
        if (expectedSignOutGeneration === '' ||
            expectedSignOutGeneration !== selectMarker(durableMarkers) ||
            generations.length === 0 ||
            generations.some(
              generation => !durableMarkers.includes(generation))) {
          return false;
        }

        refreshPeerMembership();
        const sharedClaim = selectTakeoverClaim(
          getSharedTakeoverClaims().filter(claim =>
            claim.SignOutGeneration === expectedSignOutGeneration));
        const localClaim = getTakeoverClaim(
          globalThis.sessionStorage,
          localTakeoverClaimKey) ?? localProviderLogoutClaim;
        const isSameTabRecovery =
          sharedClaim &&
          localClaim &&
          sharedClaim.SignOutGeneration ===
            expectedSignOutGeneration &&
          localClaim.SignOutGeneration ===
            expectedSignOutGeneration &&
          sharedClaim.TabId === tabId &&
          localClaim.TabId === tabId;
        const isOwnedByLivePeer =
          sharedClaim &&
          sharedClaim.SignOutGeneration ===
            expectedSignOutGeneration &&
          sharedClaim.TabId !== tabId &&
          (peers.has(sharedClaim.TabId) ||
           suspendedPeers.has(sharedClaim.TabId));
        const isPreservedAcrossProviderNavigation =
          sharedClaim &&
          sharedClaim.SignOutGeneration ===
            expectedSignOutGeneration &&
          sharedClaim.TabId !== tabId &&
          providerLogoutNavigations.has(sharedClaim.TabId);
        if (isOwnedByLivePeer ||
            (isPreservedAcrossProviderNavigation &&
             !isSameTabRecovery)) {
          return false;
        }

        const claim = {
          SignOutGeneration: expectedSignOutGeneration,
          TabId: tabId,
          ClaimedAt: Date.now()
        };
        try {
          persistTakeoverClaim(
            globalThis.sessionStorage,
            localTakeoverClaimKey,
            claim);
        } catch {
        }
        localProviderLogoutClaim = claim;
        const persisted = persistSharedTakeoverClaim(claim);
        if (persisted &&
            sharedClaim?.TabId &&
            sharedClaim.TabId !== tabId)
          confirmProviderLogoutNavigationCleanup(sharedClaim.TabId);
        return persisted;
      });
    },
    hasPendingProviderLogout() {
      return hasLogoutIntent();
    },
    async clearPendingProviderLogout(expectedSignOutGeneration) {
      return withLogoutIntentLock(
        () => clearLogoutIntent(expectedSignOutGeneration));
    }
  };
})();

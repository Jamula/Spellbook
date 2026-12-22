function resourceKind(value, origin) {
  try {
    const url = new URL(value);
    if (url.origin !== origin) return 'other-origin';
    if (url.pathname === '/') return 'decks';
    if (url.pathname === '/settings') return 'settings';
    if (url.pathname.startsWith('/deck/')) return 'deck';
    if (url.pathname.startsWith('/_framework/')) return 'framework';
    if (url.pathname === '/service-worker.js') return 'service-worker';
    if (url.pathname === '/service-worker-assets.js') return 'worker-manifest';
    if (url.pathname === '/appsettings.json') return 'app-config';
    return 'other-same-origin';
  } catch {
    return 'non-http';
  }
}

function errorKind(message) {
  if (/timeout|timed out/i.test(message)) return 'timeout';
  if (/out of bounds|memory access out of bounds/i.test(message)) return 'wasm-memory';
  if (/assertion|NIY encountered/i.test(message)) return 'runtime-assertion';
  if (/failed to start platform|mono_wasm_load_runtime/i.test(message)) return 'runtime-startup';
  return 'other';
}

// Keep only categories: browser messages and URLs can contain account or deck data.
export function createWebKitDiagnostics(page, origin, journey) {
  let phase = 'initial-navigation';
  const events = [];
  let droppedEvents = 0;
  const record = event => {
    if (events.length === 40) {
      events.shift();
      droppedEvents++;
    }
    events.push({ phase, ...event });
  };
  const listeners = {
    framenavigated: frame => {
      if (frame === page.mainFrame())
        record({ type: 'navigation', resource: resourceKind(frame.url(), origin) });
    },
    pageerror: error => record({ type: 'page-error', category: errorKind(error.message) }),
    console: message => {
      if (message.type() === 'error')
        record({ type: 'console-error', category: errorKind(message.text()) });
    },
    crash: () => record({ type: 'page-crash' }),
    requestfailed: request => record({
      type: 'request-failed', resource: resourceKind(request.url(), origin)
    }),
    response: response => {
      if (response.status() >= 400)
        record({ type: 'http-error', resource: resourceKind(response.url(), origin), status: response.status() });
    }
  };
  for (const [name, listener] of Object.entries(listeners)) page.on(name, listener);

  return {
    phase: value => { phase = value; },
    async report(error) {
      let timeout;
      let state;
      try {
        state = await Promise.race([
          page.evaluate(async () => {
            const registration = await navigator.serviceWorker?.getRegistration();
            return {
              document: document.readyState,
              appElementPresent: document.querySelector('#app') !== null,
              workerSupported: 'serviceWorker' in navigator,
              controller: navigator.serviceWorker?.controller?.state ?? null,
              active: registration?.active?.state ?? null,
              waiting: registration?.waiting?.state ?? null,
              installing: registration?.installing?.state ?? null
            };
          }).catch(() => ({ unavailable: 'evaluation-failed' })),
          new Promise(resolve => {
            timeout = setTimeout(() => resolve({ unavailable: 'evaluation-timeout' }), 1000);
          })
        ]);
      } finally {
        clearTimeout(timeout);
      }
      console.error('Spellbook WebKit failure diagnostics', JSON.stringify({
        journey, phase, failure: errorKind(error?.message ?? ''),
        resource: resourceKind(page.url(), origin), events, droppedEvents, state
      }));
    },
    dispose() {
      for (const [name, listener] of Object.entries(listeners)) page.off(name, listener);
    }
  };
}

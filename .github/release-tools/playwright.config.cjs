const fs = require('node:fs');
const path = require('node:path');
const { defineConfig } = require('@playwright/test');

const releaseRoot = path.resolve(__dirname, '../release-site');
const siteDirectory = fs.existsSync(path.join(releaseRoot, 'site', 'index.html'))
  ? path.join(releaseRoot, 'site')
  : releaseRoot;
const port = String(process.env.PORT || '4173');
const baseURL = `http://127.0.0.1:${port}`;

module.exports = defineConfig({
  testDir: '.',
  testMatch: 'smoke.spec.cjs',
  fullyParallel: true,
  timeout: 60000,
  expect: {
    timeout: 30000,
  },
  retries: 0,
  reporter: 'list',
  use: {
    baseURL,
    browserName: 'chromium',
    launchOptions: process.env.CHROMIUM_PATH ? { executablePath: process.env.CHROMIUM_PATH } : {},
  },
  webServer: {
    command: 'node serve-site.cjs',
    cwd: __dirname,
    env: { ...process.env, SPELLBOOK_SITE_DIR: siteDirectory, PORT: port },
    url: baseURL,
    reuseExistingServer: false,
  },
});

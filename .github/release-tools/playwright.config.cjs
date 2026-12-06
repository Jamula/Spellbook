const fs = require('node:fs');
const path = require('node:path');
const { defineConfig } = require('@playwright/test');
const releaseRoot = path.resolve(__dirname, '../release-site');
const siteDirectory = fs.existsSync(path.join(releaseRoot, 'site', 'index.html'))
  ? '../release-site/site'
  : '../release-site';
module.exports = defineConfig({
  testDir: '.', testMatch: 'smoke.spec.cjs', fullyParallel: true,
  timeout: 60000, retries: 0, reporter: 'list',
  use: { baseURL: 'http://127.0.0.1:4173', browserName: 'chromium',
    launchOptions: process.env.CHROMIUM_PATH ? { executablePath: process.env.CHROMIUM_PATH } : {} },
  webServer: { command: `python3 -m http.server 4173 --bind 127.0.0.1 --directory ${siteDirectory}`,
    url: 'http://127.0.0.1:4173', reuseExistingServer: false }
});

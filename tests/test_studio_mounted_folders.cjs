// Run against disposable Compose with a team subfolder containing one prerelease-only package.
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function verify(browser, origin) {
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  const page = await browser.newPage({ viewport: { width: 1340, height: 800 }, colorScheme: 'light' });
  page.setDefaultTimeout(7500);
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  const shot = async name => {
    if (process.env.RIVETLINE_SCREENSHOTS)
      await page.screenshot({ path: process.env.RIVETLINE_SCREENSHOTS + '/' + name + '.png', fullPage: true });
  };
  const button = name => page.getByRole('button', { name, exact: true });
  const dialog = page.getByRole('dialog');
  const folder = name => dialog.getByRole('button', { name, exact: true });
  await page.goto(origin + '/#/explore/packages');
  await button('Connect folder').click();
  await folder('team').waitFor();
  await shot('mount-root');
  await folder('team').click();
  await dialog.getByText('/feeds/team', { exact: true }).waitFor();
  await dialog.getByText('1 .nupkg file in this folder').waitFor();
  await folder('Mount root').click();
  await folder('Enter path').click();
  await dialog.getByLabel('Folder within the mount').fill('team');
  await folder('Open folder').click();
  await dialog.getByText('/feeds/team', { exact: true }).waitFor();
  const name = 'Team packages ' + Date.now();
  await dialog.getByLabel('Package source name').fill(name);
  await shot('mount-picker');
  await folder('Connect folder').click();
  await page.getByRole('heading', { name, exact: true }).waitFor();
  await page.getByRole('link', { name: 'Explore packages' }).click();
  await button('Show prerelease packages').waitFor();
  await page.getByText('1 package · 1 version · 1 prerelease', { exact: true }).waitFor();
  await page.getByText('/feeds/team', { exact: true }).waitFor();
  await page.getByText('Connected', { exact: true }).waitFor();
  await shot('mount-hidden');
  await page.getByLabel('Search packages').fill('NothingMatchesThis.*');
  await page.getByText('No matching packages. Try another search.').waitFor();
  assert.equal(await button('Show prerelease packages').count(), 0);
  await page.getByLabel('Search packages').fill('*');
  await button('Show prerelease packages').click();
  assert(await page.getByLabel('Include prerelease versions').isChecked());
  await page.locator('.catalog-package').waitFor();
  await shot('mount-results');
  await page.emulateMedia({ colorScheme: 'dark' });
  await page.setViewportSize({ width: 390, height: 815 });
  await page.getByLabel('Include prerelease versions').uncheck();
  await button('Show prerelease packages').waitFor();
  await shot('mount-mobile');
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));

  // Exercise the hosted UI with a signed-in workspace. Server route isolation is checked in StudioChecks.
  const calls = [];
  await page.route('**/cloud', r => r.fulfill({ json: { signedIn: true, preview: true } }));
  await page.route('**/cloud/workspaces', r => r.fulfill({ json: [{ id: 'test', name: 'Hosted', role: 'Owner' }] }));
  await page.route('**/api/w/test/**', async r => {
    const path = new URL(r.request().url()).pathname.split('/api/w/test/')[1];
    calls.push(path);
    if (path === 'settings') return r.fulfill({ json: {
      platforms: ['linux/amd64'], defaultPlatform: 'linux/amd64',
      templates: { canManage: true, canAdd: true, manual: true, hello: false }
    } });
    return r.fulfill({ json: [] });
  });
  await page.goto(origin + '/?workspace=test#/explore/packages');
  await button('Connect feed').waitFor();
  assert.equal(await button('Connect folder').count(), 0);
  await page.goto(origin + '/?workspace=test#/sources');
  await button('Connect NuGet feed').waitFor();
  assert.equal(await button('Connect folder').count(), 0);
  assert(!calls.includes('mounted-folders'));
  assert.deepEqual(errors, []);
  console.log('Passed folder navigation, connection, prerelease discovery, responsive layout and cloud controls.');
}

(async () => {
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try { await verify(browser, process.argv[2]); }
  finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

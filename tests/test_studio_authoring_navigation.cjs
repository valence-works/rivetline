// Synthetic profile and authoring inputs. No planner, feeds, registry or cloud account required.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');

async function verify(page, origin) {
  const platform = 'linux/amd64';
  const base = { name: 'Reports host', id: 'base', platforms: [platform], reference: 'example.invalid/host@sha256:' + '1'.repeat(64) };
  const application = { name: 'Reports', primary: 'server', preset: 'reports', labels: {}, targets: { server: 'Backend' },
    capability: 'Scheduling', reference: 'scheduling', baseline: 'core', platform, images: { server: base.reference } };
  const host = { id: 'server', host: 'server', packages: [], enabled: [], closure: [], settings: [], assets: [] };
  const routes = {
    settings: { application, applicationBundles: true, platforms: [platform], defaultPlatform: platform,
      templates: { manual: true }, sampleSource: {} },
    bases: [base], editions: [], builds: [], 'package-sources': [], 'host-definitions': [], contributions: [],
    'application-bundles': { plannerRevision: 'example' },
    'composition-inspection': { catalog: '{"contributions":[]}', mappings: '{"rules":[]}', baseline: { targets: [host] } },
    discovery: { host: 'server', packages: [{ package: { id: 'Reports.Timer', version: '1.0.0' }, staged: true }],
      features: [{ id: 'Reports.Schedule', packageId: 'Reports.Timer', requires: [], publicBooleanSettings: [] }] }
  };
  const failures = [];
  page.on('pageerror', e => failures.push(e.message));
  page.setDefaultTimeout(5000);
  await page.route(origin + '/cloud', r => r.fulfill({ status: 404 }));
  await page.route(origin + '/api/**', r => {
    const key = new URL(r.request().url()).pathname.slice(5);
    if (key === 'host-mappings/preview' && r.request().method() === 'POST')
      return r.fulfill({ json: { definition: r.request().postDataJSON(), plan: { targets: [host] }, mappings: { rules: [] } } });
    if (key === 'contributions/preview') return r.fulfill({ json: { definition: r.request().postDataJSON() } });
    if (r.request().method() !== 'GET' || !Object.hasOwn(routes, key)) {
      failures.push(key);
      return r.fulfill({ status: 404 });
    }
    return r.fulfill({ json: routes[key] });
  });
  const go = path => page.goto(origin + '/#/' + path);
  for (const [path, name, subject] of [
    ['hosts/new', 'Host name', 'host'], ['applications/design', 'Application name', 'application'],
    ['capabilities/new', 'Capability name', 'capability'], ['contributions/new', 'Contribution name', 'contribution'],
    ['capabilities/mappings?new', 'Mapping name', 'host mapping']
  ]) {
    await go(path);
    const input = page.getByRole('textbox', { name: new RegExp('^' + name) }).first();
    await input.fill('Test reports');
    // Keep the discard check independent of the debounced host preview and machine speed.
    if (subject === 'host mapping') await page.getByText('Generated host mapping', { exact: true }).waitFor();
    for (const discard of [false, true]) {
      const leaving = page.waitForEvent('dialog');
      await page.evaluate(() => { location.hash = '#/builds'; });
      const warning = await leaving;
      assert.equal(warning.message(), 'Discard unsaved ' + subject + ' changes?');
      if (discard) await warning.accept();
      else {
        await warning.dismiss();
        await page.waitForURL(origin + '/#/' + path);
        assert.equal(await input.inputValue(), 'Test reports');
        assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
      }
    }
    await page.getByText('No builds yet').waitFor();
  }
  await go('explore/features');
  const feature = page.locator('.feature-browser input[type=checkbox]').first();
  await feature.check();
  await page.getByRole('button', { name: /Review selection/ }).click();
  await page.getByRole('button', { name: 'Back to features' }).click();
  assert(await feature.isChecked());
  await page.getByRole('button', { name: 'Clear selection' }).click();
  await go('builds');
  await page.getByText('No builds yet').waitFor();
  assert.deepEqual(failures, []);
}

(async () => {
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    for (const width of [1366, 390]) {
      const page = await browser.newPage({ viewport: { width, height: 840 }, colorScheme: width === 390 ? 'dark' : 'light' });
      try { await verify(page, process.argv[2]); }
      catch (error) { console.error(page.url(), (await page.locator('#view').innerText()).slice(-400)); throw error; }
      await page.close();
    }
    console.log('Passed authoring navigation and discard recovery on desktop and mobile.');
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

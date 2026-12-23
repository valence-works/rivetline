// Run against local Studio assets. No request reaches Azure.
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

(async () => {
  const origin = process.argv[2];
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    const page = await browser.newPage({ viewport: { width: 390, height: 900 }, colorScheme: 'dark' });
    page.setDefaultTimeout(12000);
    const errors = [];
    page.on('pageerror', e => errors.push(e.message));
    const zero = '00000000-0000-0000-0000-000000000000';
    const sample = { id: 'Nuplane.ImageBuilder.Examples.Hello', version: '0.1.0-preview.2' };
    const platforms = ['linux/amd64'];
    const settings = { predictiveWorkers: true, platforms, defaultPlatform: platforms[0], package: sample,
      sampleSource: { id: zero, builtIn: true, name: 'Hello', kind: 'Offline' }, templates: { hello: true } };
    const recipe = { id: 'example', name: 'Hello', platform: platforms[0], baseId: zero, sourceId: zero,
      packages: [sample], helloEnabled: true };
    const bases = [{ id: zero, builtIn: true, name: 'Stock host', reference: 'stock@sha256:' + '0'.repeat(64), platforms }];
    // A previous workspace pin and a registered current host have different startup capabilities.
    settings.baseImage = bases[0].reference;
    settings.startupBaseImage = 'stock@sha256:' + '1'.repeat(64);
    bases.push({ id: 'current', name: 'Current host', reference: settings.startupBaseImage, platforms });
    recipe.startup = {
      feeds: [{ id: 'deploy', name: 'Deployment', serviceIndex: 'https://example.test/index.json', connected: false }],
      packages: [{ sourceId: 'deploy', id: 'Example.Feature', version: '1.0.0' }]
    };
    const requests = [];
    let rejection = 0;
    await page.route(origin + '/cloud', route => route.fulfill({ json: { signedIn: true } }));
    await page.route(origin + '/cloud/workspaces', route => route.fulfill({ json: [{ id: 'test', name: 'Test', role: 'Owner' }] }));
    await page.route(origin + '/api/w/test/**', route => {
      const request = route.request();
      const path = new URL(request.url()).pathname.slice('/api/w/test/'.length);
      if (request.method() === 'POST') requests.push(path);
      if (path === 'editions/example/worker') {
        if (rejection) return route.fulfill({ status: rejection, json: { error: 'Preview build limit reached.' } });
        return route.fulfill({ json: { state: request.method() === 'POST' ? 'Preparing' : 'Ready',
          expiresAt: new Date(Date.now() + 120000).toISOString() } });
      }
      return route.fulfill({ json: { settings, editions: [recipe], bases }[path] ?? [] });
    });
    const button = name => page.getByRole('button', { name, exact: true });
    await page.goto(origin + '/#/recipes/example');
    await button('Review build').waitFor();
    assert.deepEqual(requests, []);
    await button('Review build').click();
    await page.getByText(/Preparing an isolated worker/).waitFor();
    assert.ok(await button('Build image').isEnabled());
    await page.getByText(/Worker ready until/).waitFor();
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    await button('Back').click();
    rejection = 400;
    await button('Review build').click();
    await page.getByText(/Preview build limit reached/).waitFor();
    assert.ok(await button('Build image').isDisabled());
    assert.equal(await page.getByText(/request a worker when you build/).count(), 0);
    await button('Back').click();
    rejection = 503;
    await button('Review build').click();
    await page.getByText(/request a worker when you build/).waitFor();
    assert.ok(await button('Build image').isEnabled());
    assert.deepEqual(requests, Array(3).fill('editions/example/worker'));
    await button('Back').click();
    await button('Edit recipe').click();
    await page.getByText('Startup and shell settings', { exact: true }).click();
    const mode = page.getByLabel('Nuplane startup mode');
    const additional = mode.locator('option[value="additional"]');
    assert.equal(await mode.inputValue(), 'additional');
    assert.equal(await additional.evaluate(option => option.disabled), true);
    await page.getByLabel('Pinned base image').selectOption('current');
    assert.equal(await additional.evaluate(option => option.disabled), false);
    assert.equal(await mode.inputValue(), 'additional');
    await button('Remove startup package Example.Feature').waitFor();
    assert.deepEqual(requests, Array(3).fill('editions/example/worker'));
    assert.deepEqual(errors, []);
    console.log('Passed predictive review, readiness, no premature build and on-demand fallback.');
  } finally { await browser.close(); }
})();

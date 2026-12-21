// Run against local Studio assets. All workspace APIs use fixtures, including Git and registry requests.
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function verify(page, origin) {
  const zero = '00000000-0000-0000-0000-000000000000';
  const base = { name: 'Stock host', id: zero, platforms: ['linux/amd64'], reference: 'stock@sha256:' + '0'.repeat(64) };
  const settings = { templates: { manual: true, hello: true }, sampleSource: { id: zero, builtIn: true, name: 'Hello' },
    gitRecipes: true, registryPublishing: true, defaultPlatform: base.platforms[0], platforms: base.platforms,
    package: { id: 'Hello', version: '1.0.0' } };
  const source = { name: 'Team feed', id: 'team', kind: 'NuGet', location: 'https://example.org/index.json', protocol: 3 };
  const first = { id: 'Example.Tools', version: '2.0.0' };
  const second = { id: 'Example.Api', version: '1.0.0' };
  const repository = { id: 'demo', branch: 'main', folder: 'recipes', remote: 'https://example.org/team/demo.git' };
  const path = 'recipes/hello.recipe.json';
  const file = { path, revision: '0123456789abcdef', content: JSON.stringify({ targets: [{ name: 'demo', packages: { Hello: '1.0.0' } }] }) };
  const digest = 'sha256:' + 'a'.repeat(64);
  const target = { name: 'api', platform: 'linux/amd64', imageManifestDigest: digest, packages: [{ ...first, sha512: 'new' }, second] };
  const current = { id: 'new', status: 'Verified', createdAt: '2026-01-03T00:00:00Z', edition: { name: 'Demo', id: 'demo' },
    receipt: { targets: [target], lockSha256: 'new' },
    push: { registry: { name: 'Registry' }, status: 'Pushed', tag: 'latest',
      images: [{ reference: 'registry.example:5000/org/demo:latest', digest }, { reference: 'registry.example:5000/org/unconfirmed:latest' }] } };
  const earlier = { ...current, id: 'old', createdAt: '2026-01-02T00:00:00Z',
    receipt: { targets: [{ ...target, packages: [{ ...first, sha512: 'old' }] }], lockSha256: 'old' } };
  const history = [current, earlier, { ...earlier, id: 'other', edition: { id: 'unrelated' } },
    { ...earlier, id: 'deleted', archived: true }, { ...earlier, id: 'failed', status: 'Failed' }];
  const failures = [];
  page.on('pageerror', e => failures.push(e.message));
  page.setDefaultTimeout(7500);
  await page.route(origin + '/cloud', route => route.fulfill({ status: 404 }));
  await page.route(origin + '/api/**', route => {
    const url = new URL(route.request().url());
    const key = url.pathname.slice(5);
    const routes = {
      settings, bases: [base], editions: [], builds: [], 'package-sources': [source],
      'package-sources/team/browse': url.searchParams.get('offset') === '0'
        ? { packages: [first], nextOffset: 1 } : { packages: [second], nextOffset: null },
      'package-sources/team/versions': [first, { ...first, version: '1.2.3' }],
      'git-repositories': [repository], 'git-repositories/demo/recipes': { revision: file.revision, recipes: [path] },
      'git-repositories/demo/recipe': file, 'builds/new': current, 'editions/demo/builds': history
    };
    if (route.request().method() !== 'GET' || !Object.hasOwn(routes, key)) {
      failures.push(route.request().method() + ' ' + key);
      return route.fulfill({ status: 404 });
    }
    return route.fulfill({ json: routes[key] });
  });
  const button = name => page.getByRole('button', { name, exact: true });
  const fit = async () => assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  await page.goto(origin + '/#/recipes');
  await page.getByRole('link', { name: 'Customize Hello' }).waitFor();
  await fit();
  await page.getByRole('link', { name: 'Browse packages' }).click();
  await button('Versions for Example.Tools').click();
  await page.getByLabel('Package version').selectOption({ label: '1.2.3' });
  await button('Use this version').click();
  await button('Next page').click();
  await page.getByLabel('Include Example.Api').check();
  await fit();
  await button('Create recipe from selection').click();
  await page.getByText('2 packages selected', { exact: true }).click();
  assert.equal(await page.getByLabel('Package source', { exact: true }).inputValue(), 'team');
  assert.match(await page.locator('.catalog-selection').innerText(), /Example.Tools 1\.2\.3/);
  assert.match(await page.locator('.catalog-selection').innerText(), /Example.Api 1\.0\.0/);
  assert(await page.getByLabel(/Resolve dependencies with NuGet/).isChecked());
  await fit();

  await page.goto(origin + '/#/repositories/demo');
  await button(path).click();
  await page.getByLabel('Recipe JSON').fill(file.content.replace('1.0.0', '2.0.0'));
  await button('Review and commit').click();
  const dialog = page.getByRole('dialog');
  await dialog.getByText('Changed fields · 1').waitFor();
  assert.match(await dialog.locator('.change-list').innerText(), /targets\[0\] › packages › Hello/);
  assert.deepEqual(await dialog.locator('.change-list code').allTextContents(), ['"1.0.0"', '"2.0.0"']);
  await page.keyboard.press('Escape');
  page.once('dialog', async warning => {
    assert.match(warning.message(), /uncommitted recipe changes/);
    await warning.accept();
  });
  await page.goto(origin + '/#/builds/new');
  await page.getByText('Compare builds', { exact: true }).click();
  await page.getByText('Different locks').waitFor();
  assert.equal(await page.locator('.build-comparison option').count(), 1);
  assert.match(await page.locator('.comparison').innerText(), /Example.Tools 2\.0\.0 · SHA-512/);
  assert.match(await page.locator('.comparison').innerText(), /Example.Api/);
  assert.doesNotMatch(await page.locator('#view').innerText(), /^null$/m);
  await fit();
  await button('Copy pinned reference').click();
  await page.getByText('Copied', { exact: true }).waitFor();
  assert.equal(await page.evaluate(() => navigator.clipboard.readText()), 'registry.example:5000/org/demo@' + digest);
  assert.deepEqual(failures, []);
}

(async () => {
  const origin = process.argv[2];
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    for (const width of [1250, 390]) {
      const page = await browser.newPage({ viewport: { width, height: 850 }, colorScheme: width === 390 ? 'dark' : 'light',
        permissions: ['clipboard-read', 'clipboard-write'] });
      await verify(page, origin);
      await page.close();
    }
    console.log('Passed first recipe, multiple package pins, Git preview, receipt comparison and verified registry reference.');
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

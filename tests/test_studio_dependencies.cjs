// Exercise the dependency review with the same direct, shared and leaf edges as a NuGet lock.
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function verify(page, origin, cloud) {
  const zero = '00000000-0000-0000-0000-000000000000';
  const base = { name: 'Stock host', id: zero, platforms: ['linux/amd64'], reference: 'stock@sha256:' + '0'.repeat(64) };
  const settings = { templates: { manual: true }, sampleSource: { id: zero, name: 'Hello' },
    defaultPlatform: base.platforms[0], platforms: base.platforms };
  const feeds = [{ name: 'Internal', id: 'team', kind: 'NuGet' }, { name: 'NuGet.org', id: 'public', kind: 'NuGet' }];
  const root = { id: 'Contoso.Tools', version: '2.0.0' };
  const shared = { id: 'Public.Shared', version: '1.0.0' };
  const leaf = { id: 'Public.Leaf', version: '1.0.0' };
  const archive = (pkg, dependencies, direct = false) => ({ ...pkg, direct, dependencies,
    sourceId: direct ? 'team' : 'public', sourceName: direct ? 'Internal' : 'NuGet.org', sha512: 'X'.repeat(86) + '==' });
  const extras = Array.from({ length: 19 }, (_, i) => archive({ id: 'Public.Extra' + i, version: '1.1.0' }, {}));
  const packages = [
    archive(root, { 'public.shared': '[1.0.0]', ...Object.fromEntries(extras.map(p => [p.id, '[1.1.0]'])) }, true),
    archive(shared, { 'Public.Leaf': '[1.0.0, 2.0.0)' }), archive(leaf, {}), ...extras
  ];
  const errors = [];
  const reviews = [];
  const saves = [];
  const searches = [];
  let rules = [];
  page.on('pageerror', e => errors.push(e.message));
  page.setDefaultTimeout(15000);
  await page.route(origin + '/cloud', route => route.fulfill(cloud ? { json: { signedIn: true } } : { status: 404 }));
  if (cloud) await page.route(origin + '/cloud/workspaces', r =>
    r.fulfill({ json: [{ id: 'test', name: 'Test', role: 'Owner' }] }));
  const prefix = cloud ? '/api/w/test/' : '/api/';
  await page.route(origin + prefix + '**', route => {
    const req = route.request();
    const path = new URL(req.url()).pathname.slice(prefix.length);
    if (req.method() === 'POST') {
      const body = req.postDataJSON();
      if (path === 'dependency-source-rules') {
        rules = body;
        return route.fulfill({ json: rules });
      }
      if (path === 'dependency-reviews') {
        reviews.push(body);
        if (!rules.length) return route.fulfill({ status: 400, json: { error: 'No trusted source for Public.Shared.', canSearch: true } });
        return route.fulfill({ json: { id: 'approval-' + reviews.length, request: body, packages } });
      }
      if (path === 'dependency-reviews/search') {
        searches.push(body);
        if (!body.additionalSourceIds.includes('public'))
          return route.fulfill({ status: 400, json: { error: 'Still missing Public.Shared.', canSearch: true } });
        return route.fulfill({ json: { id: 'recovered', request: body.request, packages } });
      }
      if (path === 'editions') {
        saves.push(body);
        return route.fulfill({ status: 400, json: { error: 'Choose a unique name.' } });
      }
    } else {
      const data = { settings, bases: [base], editions: [], builds: [], 'package-sources': feeds, 'dependency-source-rules': rules,
        'package-sources/team/browse': { packages: [root], nextOffset: null },
        'package-sources/public/browse': { packages: [shared], nextOffset: null } };
      if (Object.hasOwn(data, path)) return route.fulfill({ json: data[path] });
    }
    errors.push(req.method() + ' ' + path);
    return route.fulfill({ status: 404 });
  });
  const click = name => page.getByRole('button', { name, exact: true }).click();
  const fit = async () => assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  await page.goto(origin + '/#/explore/packages');
  const source = page.getByLabel('Package source', { exact: true });
  await page.getByLabel('Include Contoso.Tools').check();
  await source.selectOption('public');
  await page.getByLabel('Include Public.Shared').check();
  await source.selectOption('team');
  assert(await page.getByLabel('Include Contoso.Tools').isChecked());
  await click('Create recipe from selection');
  await page.getByLabel('Recipe name').fill('Demo');
  await source.selectOption('public');
  await page.getByLabel('Include Public.Shared').check();
  await source.selectOption('team');
  assert(await page.getByLabel('Include Contoso.Tools').isChecked());
  await click('Review recipe');
  await page.getByText('No trusted source for Public.Shared.').waitFor();
  assert(await page.getByText('Save recipe').isHidden());
  await click('Set trusted dependency sources');
  await click('Add source rule');
  await page.getByLabel('Package ID or prefix').fill('Public.*');
  await page.getByRole('dialog').getByRole('combobox', { name: 'Trusted source' }).selectOption('public');
  await click('Save source rules');
  await click('Review dependencies');
  await page.getByText('1 selected · 21 dependencies · 2 sources').waitFor();
  assert.deepEqual(rules, [{ sourceId: 'public', pattern: 'Public.*' }]);
  assert.deepEqual(reviews[0], reviews[1]);
  assert.deepEqual(reviews[1].packages, [root]);
  assert.equal(await page.locator('.dependency-rows details').count(), 20);
  await click('Next page');
  assert.equal(await page.locator('.dependency-rows details').count(), 2);
  await page.getByLabel('Resolved source').selectOption('public');
  await page.getByLabel('Package role').selectOption('selected');
  await page.getByText(/No matches. Change/).waitFor();
  await page.getByLabel('Package role').selectOption('dependency');
  await page.getByLabel('Filter resolved packages').fill('leaf');
  await page.getByLabel('Filter resolved packages').press('Enter');
  await page.locator('.dependency-rows summary').click();
  await page.getByText('Contoso.Tools → Public.Shared → Public.Leaf').waitFor();
  await page.getByText('Public.Shared [1.0.0, 2.0.0)').waitFor();
  await page.getByText(packages[2].sha512).waitFor();
  await fit();
  if (process.env.STUDIO_SHOTS) {
    await page.evaluate(() => window.scrollTo(0, 0));
    await page.screenshot({ path: process.env.STUDIO_SHOTS + '/review-' + page.viewportSize().width + '.png', fullPage: true });
  }
  assert.equal(saves.length, 0);
  await click('Approve resolution');
  await page.getByText('22 packages approved').waitFor();
  await page.getByText('See approved packages').click();
  assert.equal(await page.locator('.dependency-rows details').count(), 20);
  await click('Save recipe');
  await page.getByText('Choose a unique name.').waitFor();
  assert.equal(saves[0].dependencyReviewId, 'approval-2');
  await click('Back');
  await page.getByLabel('Target framework').fill('net9.0');
  await click('Review recipe');
  await page.getByText('Review resolved packages').waitFor();
  assert.equal(reviews[2].targetFramework, 'net9.0');
  await click('Back');
  await click('Set trusted dependency sources');
  await click('Save source rules');
  await click('Review recipe');
  await page.getByText('Review resolved packages').waitFor();
  assert.equal(reviews.length, 4, 'Source edits must require a fresh resolution for unapproved packages.');
  assert.equal(saves.length, 1);

  // The first image has a pending review. Resolve only the second and approve each independently.
  rules = [];
  await click('Back');
  await click('Add image');
  await page.getByLabel('Image name').fill('studio');
  await page.getByLabel('Include Contoso.Tools').check();
  await click('Review recipe');
  const studio = page.getByRole('region', { name: 'studio', exact: true });
  const first = page.getByRole('region', { name: 'demo', exact: true });
  await studio.getByRole('heading', { name: 'Resolution failed for studio' }).waitFor();
  assert.equal(await first.getByRole('alert').count(), 0);
  assert.equal(await studio.getByLabel('NuGet.org').isChecked(), false);
  await fit();
  await click('Find missing packages');
  await studio.getByText('Still missing Public.Shared.').waitFor();
  await studio.getByLabel('NuGet.org').check();
  await click('Find missing packages');
  await studio.getByRole('heading', { name: 'Review resolved packages for studio' }).waitFor();
  assert.deepEqual(searches, [[], ['public']].map(additionalSourceIds => ({ request: reviews[4], additionalSourceIds })));
  assert.equal(reviews.length, 5);
  assert.deepEqual(rules, []);
  await studio.getByRole('button', { name: 'Approve resolution' }).click();
  await studio.getByText('22 packages approved for studio').waitFor();
  assert(await page.getByText('Save recipe').isHidden());
  await first.getByRole('button', { name: 'Approve resolution' }).click();
  await click('Save recipe');
  await page.getByText('Choose a unique name.').waitFor();
  assert.equal(saves[1].dependencyReviewId, 'approval-4');
  assert.equal(saves[1].additionalImages[0].dependencyReviewId, 'recovered');
  assert.deepEqual(saves[1].additionalImages[0].packages, [root]);

  // While the second image is resolving, fix the first image's source rules.
  // A late response from the old mapping must never become approvable.
  await click('Back');
  await page.getByLabel('Target framework').fill('net8.0');
  await click('Edit demo');
  await page.getByLabel('Target framework').fill('net8.0');
  let capture;
  const delayed = new Promise(resolve => { capture = resolve; });
  let attempts = 0;
  await page.route(origin + prefix + 'dependency-reviews', route => {
    if (++attempts === 2) return capture(route);
    return route.fallback();
  });
  await click('Review recipe');
  await studio.getByText(/Resolving dependencies/).waitFor();
  await first.getByRole('button', { name: 'Set trusted dependency sources' }).click();
  await click('Add source rule');
  await page.getByLabel('Package ID or prefix').fill('Public.*');
  await page.getByRole('dialog').getByLabel('Trusted source').selectOption('public');
  await click('Save source rules');
  await page.getByText('Trusted dependency sources saved.').waitFor();
  const response = await delayed;
  await response.fulfill({ json: { id: 'outdated', request: response.request().postDataJSON(), packages } });
  await studio.getByText(/Resolving dependencies/).waitFor({ state: 'hidden' });
  assert.equal(await studio.getByRole('button', { name: 'Approve resolution' }).count(), 0);
  await click('Review dependencies');
  await studio.getByRole('button', { name: 'Approve resolution' }).waitFor();
  assert.equal(attempts, 4);

  // Freeze direct draft edits until the save finishes. A failed save allows recovery.
  await click('Back');
  const pendingSave = new Promise(resolve => { capture = resolve; });
  await page.route(origin + prefix + 'editions', route => capture(route), { times: 1 });
  await click('Save draft');
  const post = await pendingSave;
  const field = page.getByLabel('Image name');
  assert(await field.evaluate(input => !!input.closest('form[inert]')));
  await field.evaluate(input => input.focus());
  await page.keyboard.type('oops');
  assert.equal(await field.inputValue(), 'demo');
  await post.fulfill({ status: 400, json: { error: 'Could not save this draft.' } });
  await page.getByText('Could not save this draft.').waitFor();
  await page.getByLabel('Image name').fill('renamed');
  await click('Edit studio');
  assert.equal(await page.getByLabel('Image name').inputValue(), 'studio');
  assert.deepEqual(errors, []);
}

(async () => {
  const origin = process.argv[2];
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    for (const width of [1250, 390]) {
      const page = await browser.newPage({ viewport: { width, height: 900 }, colorScheme: width === 390 ? 'dark' : 'light' });
      await verify(page, origin, width === 390);
      await page.close();
    }
    console.log('Passed package selection, source recovery, dependency paths, filtering, provenance and approval checks.');
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

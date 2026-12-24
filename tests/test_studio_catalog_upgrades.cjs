// Isolated hosted UI. No external package feeds or real workspace sessions.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');

async function verify(page, origin) {
  const key = '18159283-7824-4569-90cc-d5baf14c23ce';
  const review = '82010051-7d37-4434-a601-48b00d08e5fa';
  const workspace = { id: 'existing', role: 'Owner', name: 'Team' };
  const host = { id: 'reports', label: 'Reports', sourceId: 'offline', packages: [{ id: 'Reports.Runtime', version: '1.0.0' }] };
  const summary = { id: 'reports', name: 'Reports', version: '1.0.0', sha256: 'old', capability: 'Export',
    templates: ['Basic'], presets: ['Basic'], contributions: ['Export'], variants: [{ name: 'Default',
      targets: [{ name: 'Reports', platform: 'linux/amd64', baseImage: 'reports', packages: 1 }] }] };
  const candidate = { ...summary, version: '1.1.0', sha256: 'new' };
  const confirmation = { review, sha256: 'new', previous: key };
  const pending = { confirmation, summary: candidate };
  const profile = { id: 'reports', label: 'Reports', packages: [{ ...host.packages[0], sha512: 'abc' }],
    features: [{ id: 'Export', requires: [] }], mappings: [{ id: 'print', packages: ['Old'] }] };
  const capability = { id: 'export@1.0.0', logicalId: 'export', version: '1.0.0', title: 'Export', contributions: ['writer'] };
  const preset = { id: 'basic@1.0.0', logicalId: 'basic', version: '1.0.0', title: 'Basic', capabilities: [] };
  const fixture = { before: { summary, hosts: [profile], capabilities: [capability], presets: [preset] },
    after: { summary: candidate, capabilities: [{ ...capability, id: 'export@1.1.0', version: '1.1.0', contributions: ['reader', 'writer'] }],
      presets: [{ ...preset, id: 'basic@1.1.0', version: '1.1.0', capabilities: ['export'] }], hosts: [{
    ...profile, mappings: [{ id: 'print', packages: ['New'] }], packages: [{ ...profile.packages[0], sha512: 'xyz' }], features: [{ id: 'Export', requires: ['Writer'], group: 'acme.export' }]
  }] } };
  let editable = false, comparisons = 0, checks = 0, installs = 0, staged;
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  await page.route(origin + '/cloud', r => r.fulfill({ json: { signedIn: true, workspaceSummary: true } }));
  await page.route(origin + '/cloud/workspaces', r => r.fulfill({ json: [workspace] }));
  await page.route(origin + '/api/w/existing/**', r => {
    const url = new URL(r.request().url()), route = url.pathname.slice('/api/w/existing/'.length);
    const send = json => r.fulfill({ json });
    const owner = workspace.role === 'Owner';
    const settings = { applicationLibrary: true, applicationOwner: owner, applicationBundles: owner,
      templates: { manual: true }, sampleSource: {}, platforms: ['linux/amd64'], defaultPlatform: 'linux/amd64' };
    if (route === 'workspace-summary') return send({ settings, builds: [], recipes: [], bases: [],
      sources: [{ id: 'offline', name: 'Internal' }] });
    if (route === 'applications') return send({ applications: [{ key, summary, editable }] });
    assert(owner, 'Member requested an owner endpoint');
    if (route === 'application-bundles') return send({ plannerRevision: 'verified', pending: staged });
    if (route === 'application-bundles/catalog') {
      assert.equal(url.searchParams.get('key'), key);
      return send([{ ...host, sourceId: editable ? host.sourceId : null }]);
    }
    if (route === 'application-bundles/review') {
      assert.equal(url.searchParams.get('from'), key);
      return send(staged = pending);
    }
    if (route === 'application-bundles/comparison') {
      assert.equal(url.searchParams.get('review'), review);
      if (!comparisons++) return r.fulfill({ status: 400, json: { error: 'Try comparison again' } });
      return send(fixture);
    }
    if (route === 'application-bundles/install') {
      assert.deepEqual(r.request().postDataJSON(), confirmation);
      installs++;
      staged = undefined;
      return send({});
    }
    if (route === 'application-bundles/updates') {
      checks++;
      assert.equal(url.searchParams.get('sourceId'), 'offline');
      assert.equal(url.searchParams.get('prerelease'), 'false');
      return send([{ id: 'Reports.Runtime', current: '1.0.0', latest: '1.1.0' }]);
    }
    if (route === 'applications/' + key + '/design') return send({ id: summary.id, name: summary.name, version: summary.version,
      selection: { custom: { primary: host.id, hosts: [{ ...host, provided: [], options: {}, image: 'reports' }] }, platform: 'linux/amd64' } });
    if (route === 'host-definitions') return send([]);
    return r.fulfill({ status: 404 });
  });
  const button = name => page.getByRole('button', { name, exact: true });
  const upgrade = page.getByRole('link', { name: 'Check for updates' });
  const url = origin + '/?workspace=existing#/applications';
  await page.goto(url);
  await upgrade.click();
  assert.equal(await page.locator('#view').getByText('null', { exact: true }).count(), 0);
  const updated = await page.evaluate(async () => {
    const { replaceHostPackages } = await import('/custom-hosts.js');
    const host = { reviewId: 'old', packages: [{ id: 'Reports', version: '1' }, { id: 'Core', version: '2' }],
      packageFeatures: [{ packageId: 'reports', features: ['Old'] }, { packageId: 'Core', features: ['Retained'] }],
      baseDependencies: ['Runtime'] };
    replaceHostPackages(host, new Map([['reports', { id: 'Reports', version: '2' }], ['core', host.packages[1]]]));
    return host;
  });
  assert.equal(updated.reviewId, null);
  assert.deepEqual(updated.baseDependencies, []);
  assert.deepEqual(updated.packageFeatures, [{ packageId: 'Core', features: ['Retained'] }]);
  await page.getByLabel('New catalog bundle').setInputFiles({ name: 'new.zip', mimeType: 'application/zip', buffer: Buffer.from('mock') });
  await button('Compare bundle').click();
  await button('Retry comparison').waitFor();
  const trust = page.getByRole('checkbox', { name: /I trust/ });
  assert(await trust.isDisabled());
  await button('Retry comparison').click();
  await page.getByText(/Package bytes changed without/).waitFor();
  await page.reload();
  await page.getByText('Review catalog upgrade').waitFor();
  await page.getByText('v1.0.0 → v1.1.0').waitFor();
  await page.getByText('Capability definitions · 1', { exact: true }).click();
  await page.getByText('Version 1.0.0 → 1.1.0 · Contributions writer → reader, writer').waitFor();
  await page.getByText('Preset selections · 1', { exact: true }).click();
  await page.getByText('Version 1.0.0 → 1.1.0 · Capabilities None → export').waitFor();
  await page.getByText('Contribution mappings · 1', { exact: true }).click();
  await page.getByText('Packages Old → New').waitFor();
  await page.getByText('Features · 1', { exact: true }).click();
  await page.getByText(/Requires None → Writer/).waitFor();
  await page.setViewportSize({ width: 390, height: 844 });
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  const install = button('Install alongside existing version');
  assert(await install.isDisabled());
  assert.equal(installs, 0);
  await trust.check();
  editable = true;
  await install.click();
  await upgrade.click();
  assert.equal(checks, 0);
  await button('Check versions').click();
  await page.getByLabel(/Reports.Runtime/).check();
  await button('Review selected updates').click();
  assert.equal(await page.getByLabel('Version', { exact: true }).inputValue(), '1.0.1');
  await page.getByText('Reports · Reports.Runtime 1.0.0 → 1.1.0').waitFor();
  assert.equal(installs, 1);
  assert.equal(checks, 1);
  workspace.role = 'Member';
  page.once('dialog', d => d.accept());
  await page.reload();
  await page.getByRole('article').getByText('Open application').waitFor();
  assert.equal(await upgrade.count(), 0);
  assert.deepEqual(errors, []);
}

async function recipeUpgrade(page, origin) {
  const recipe = { id: 'one', name: 'Reports', composition: { preset: 'starter' } };
  const host = { id: 'api', label: 'API', image: 'pinned', platform: 'linux/amd64', context: 'old',
    packages: [{ id: 'Export', version: '1.0.0', sha512: 'abc' }], settings: [], assets: [],
    enabled: ['Print'], closure: ['Print', 'Writer'], disabled: [] };
  const before = { version: '1.0.0', capabilities: ['Print'], hosts: [host, { ...host, id: 'web', label: 'Portal' }] };
  const after = { ...before, version: '1.1.0', hosts: [{ ...host, enabled: ['Print', 'Writer'],
    packages: [{ ...host.packages[0], sha512: 'xyz' }] }, before.hosts[1]] };
  let reads = 0, writes = 0, available = true;
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  await page.route(origin + '/cloud', r => r.fulfill({ json: { signedIn: true, workspaceSummary: true } }));
  await page.route(origin + '/cloud/workspaces', r => r.fulfill({ json: [{ id: 'existing', role: 'Owner', name: 'Team' }] }));
  await page.route(origin + '/api/w/existing/**', r => {
    const url = new URL(r.request().url());
    const settings = { applicationLibrary: true, applicationOwner: true, templates: { manual: true },
      recipeUpgrades: available ? [{ key: 'next', version: after.version }, { key: 'other', version: '1.0.1' }] : [] };
    if (url.pathname.endsWith('/workspace-summary'))
      return r.fulfill({ json: { settings, recipes: [recipe, { id: 'plain', name: 'Manual' },
        { ...recipe, id: 'deleted', name: 'Deleted', archived: true }], builds: [], bases: [], sources: [] } });
    assert.equal(url.searchParams.get('application'), 'old');
    if (url.pathname.endsWith('/upgrades/other'))
      return r.fulfill({ status: 400, json: { error: 'Cannot safely match Print.' } });
    assert(url.pathname.endsWith('/editions/one/upgrades/next'));
    if (r.request().method() === 'GET')
      return r.fulfill({ json: { name: recipe.name, before, after, review: 'review-' + ++reads } });
    assert.deepEqual(r.request().postDataJSON(), { name: 'Reports copy', review: 'review-' + reads });
    writes++;
    return r.fulfill({ status: 400, json: { error: 'The recipe changed. Compare again.' } });
  });
  await page.goto(origin + '/?workspace=existing&application=old#/recipes');
  const shortcut = page.getByRole('link', { name: /Upgrade available/ });
  await shortcut.waitFor();
  assert.equal(await shortcut.getAttribute('aria-label'), 'Upgrade available · v1.1.0 for Reports');
  assert.equal(await shortcut.getAttribute('href'), '#/recipes/one?upgrade');
  const manual = page.getByRole('link', { name: 'Manual', exact: true });
  await manual.waitFor();
  await page.getByRole('searchbox').fill('upgrade available');
  assert.equal(await manual.count(), 0);
  assert.equal(reads + writes, 0);
  await page.setViewportSize({ width: 390, height: 844 });
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  const selectAll = page.getByRole('checkbox', { name: 'Select all matching items' });
  await selectAll.check();
  assert(await page.getByRole('checkbox', { name: 'Select Reports' }).isChecked());
  await selectAll.uncheck();
  await shortcut.press('Enter');
  await page.setViewportSize({ width: 1280, height: 800 });
  const save = page.getByRole('button', { name: 'Save upgraded copy' });
  await page.getByRole('heading', { name: 'Portal' }).waitFor();
  await page.getByText(/Package bytes changed/).waitFor();
  await page.getByText('Feature changes · 1').click();
  await page.getByText('Writer · Required → Selected').waitFor();
  await page.setViewportSize({ width: 390, height: 844 });
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  const select = page.getByLabel('Destination version');
  await select.selectOption('other');
  await page.getByText('Cannot safely match Print.').waitFor();
  assert(await save.isDisabled());
  await select.selectOption('next');
  const name = page.getByLabel('New recipe name');
  await name.fill('Reports copy');
  page.once('dialog', d => d.dismiss());
  await page.getByRole('link', { name: 'Cancel' }).click();
  assert.equal(await name.inputValue(), 'Reports copy');
  assert.equal(writes, 0);
  await save.click();
  await page.getByText(/The recipe changed/).waitFor();
  assert(await save.isDisabled());
  await page.getByRole('button', { name: 'Compare again' }).click();
  await name.waitFor();
  assert.equal(await name.inputValue(), 'Reports copy');
  assert(await save.isEnabled());
  assert.equal(reads, 3);
  assert.equal(writes, 1);
  available = false;
  page.once('dialog', d => d.accept());
  await page.goto(origin + '/?workspace=existing&application=old#/recipes');
  await page.getByRole('link', { name: 'Reports', exact: true }).waitFor();
  assert.equal(await shortcut.count(), 0);
  assert.deepEqual(errors, []);
}

async function progressiveRecipe(page, origin) {
  const name = 'Private reporting';
  const app = { name: 'Reports', preset: 'starter', title: 'Exports', primary: 'api', targets: { api: 'Backend', web: 'Studio' } };
  const settings = { application: app, applicationLibrary: true, customApplication: true, applicationOwner: true, templates: {} };
  const recipe = { id: 'one', name, platform: 'linux/amd64', composition: { preset: app.preset, includeReference: true, approval: 'saved' } };
  const targets = ['api', 'web'].map(id => ({ id, platform: recipe.platform, enabled: [], packages: [], closure: [], settings: [], assets: [] }));
  const review = { digest: 'saved', availableFeatures: [], plan: { targets }, changes: { api: {}, web: {} } };
  const button = name => page.getByRole('button', { name, exact: true });
  const errors = [], events = [];
  page.on('pageerror', e => errors.push(e.message));
  page.on('console', msg => {
    if (msg.text().startsWith('RecipeTiming ')) events.push(JSON.parse(msg.text().slice(13)));
  });
  const pause = () => {
    let release;
    const wait = new Promise(resolve => { release = resolve; });
    return { wait, release };
  };
  const workspace = pause(), validation = pause(), editing = pause(), stale = pause();
  let reads = 0, checks = 0, catalogs = 0;
  await page.route(origin + '/cloud', r => r.fulfill({ json: { signedIn: true, workspaceSummary: true } }));
  await page.route(origin + '/cloud/workspaces', r => r.fulfill({ json: [{ id: 'team', role: 'Owner', name: 'Team' }] }));
  await page.route(origin + '/api/w/team/**', async r => {
    const path = new URL(r.request().url()).pathname.split('/').pop();
    if (path === 'workspace-summary') {
      if (++reads === 2) await workspace.wait;
      return r.fulfill({ json: { settings, recipes: [reads === 1 ? recipe : { ...recipe, name: name + ' updated' }],
        builds: [], bases: [], sources: [] } });
    }
    if (path === 'composition-reviews') {
      const check = ++checks;
      if (check === 1) {
        await validation.wait;
        return r.fulfill({ status: 409, json: { error: 'Check the package selection.' } });
      }
      if (check === 3) await editing.wait;
      if (check === 6) return r.fulfill({ status: 409, json: { error: 'Check the edited selection.' } });
      if (check === 4) {
        await stale.wait;
        return r.fulfill({ status: 409, json: { error: 'Superseded review' } });
      }
      return r.fulfill({ json: review });
    }
    if (path === 'host-mappings') return r.fulfill({ json: [] });
    if (path === 'capabilities') return ++catalogs === 1
      ? r.fulfill({ status: 503, json: { error: 'Library unavailable' } }) : r.fulfill({ json: [] });
    errors.push(path);
    await r.abort();
  });
  await page.goto(origin + '/?workspace=team&application=reports&timings=1#/recipes');
  await page.getByRole('link', { name, exact: true }).press('Enter');
  await page.getByText(/Showing the last loaded selections/).waitFor();
  await page.getByText('Exports', { exact: true }).waitFor();
  assert.equal(await button('Edit recipe').count(), 0);
  assert.equal(checks, 0);
  workspace.release();
  await page.getByRole('heading', { name: name + ' updated' }).waitFor();
  assert(await button('Edit recipe').isEnabled());
  assert(await button('Review build').isDisabled());
  assert.equal(catalogs, 0);
  assert.equal(await page.getByText('Approved', { exact: true }).count(), 0);
  validation.release();
  await button('Retry validation').click();
  await page.getByText('Approved', { exact: true }).waitFor();
  assert(await button('Review build').isEnabled());
  assert.equal(catalogs, 0);
  assert.equal(checks, 2);
  assert(events[0].failed >= events[0].overview && events[0].overview >= events[0].preview);
  await page.goto(origin + '/?workspace=team&application=reports&timings=1#/recipes');
  await page.setViewportSize({ width: 390, height: 844 });
  await page.getByRole('link', { name: name + ' updated' }).click();
  await button('Edit recipe').click();
  const field = page.getByLabel('Recipe name');
  await field.fill('Unsaved');
  await button('Retry loading choices').waitFor();
  assert(await button('Save changes').isDisabled());
  editing.release();
  await page.getByText('Approved', { exact: true }).waitFor({ state: 'attached' });
  assert.equal(await button('Review build').count(), 0);
  assert(events.some(e => e.superseded >= e.overview));
  assert(!events.some(e => 'ready' in e));
  await button('Retry loading choices').click();
  const choice = page.getByRole('checkbox', { name: /Exports/ });
  const changing = page.waitForRequest(r => r.url().includes('composition-reviews'));
  await choice.uncheck();
  await changing;
  await choice.check();
  await page.getByText('Approved', { exact: true }).waitFor({ state: 'attached' });
  const late = page.waitForResponse(r => r.url().includes('composition-reviews') && r.status() === 409);
  stale.release();
  await (await late).finished();
  await field.focus();
  assert.equal(await page.getByText('Superseded review').count(), 0);
  assert(await page.getByText('Approved', { exact: true }).count());
  assert.equal(await field.inputValue(), 'Unsaved');
  assert(await button('Save changes').isEnabled());
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  assert.equal(catalogs, 2);
  assert.equal(checks, 5);
  await choice.uncheck();
  await page.getByText('Check the edited selection.').waitFor();
  await button('Retry validation').click();
  await page.getByText('Approved', { exact: true }).waitFor({ state: 'attached' });
  assert.equal(await field.inputValue(), 'Unsaved');
  assert.equal(checks, 7);
  assert(!JSON.stringify(events).includes(name));
  assert.deepEqual(errors, []);
}

(async () => {
  const origin = process.argv[2];
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  let page = await browser.newPage();
  page.setDefaultTimeout(5000);
  try {
    await verify(page, origin);
    page = await browser.newPage();
    page.setDefaultTimeout(5000);
    await recipeUpgrade(page, origin);
    assert(await page.evaluate(() => performance.getEntriesByName('rivetline.upgrade.ready').length === 1));
    page = await browser.newPage();
    page.setDefaultTimeout(7500);
    await progressiveRecipe(page, origin);
    console.log('Passed progressive saved recipe, fresh validation, deferred choices and retry.');
    console.log('Passed recipe upgrade comparison, blocked matches and stale review recovery.');
    console.log('Passed catalog discovery, upgrade review, resume, trust and ownership.');
  } catch (e) {
    console.error((await page.locator('#view').innerText()).slice(0, 600));
    throw e;
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

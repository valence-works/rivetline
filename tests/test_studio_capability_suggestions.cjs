// CI uses isolated fixtures. For a disposable worker with the Elsa 4 Package catalog installed,
// pass --catalog=1.0.0 (legacy --catalog) or --catalog=1.1.0. Both save a test capability.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');

async function fixtures(page, origin) {
  const targets = { server: 'Backend', studio: 'Studio' };
  const host = id => ({ id, host: 'reports/' + id, packages: [], enabled: [], closure: [], settings: [], assets: [] });
  const application = { name: 'Reports', primary: 'server', preset: 'reports', labels: {}, targets,
    additionalTargets: { studio: { runtimeKind: 'ui' } }, runtimeKind: 'server', baseline: 'basic', reference: 'extended' };
  const catalog = { capabilities: [], contributions: [] };
  const routes = {
    settings: { application, applicationBundles: true, platforms: ['linux/amd64'], defaultPlatform: 'linux/amd64',
      templates: { manual: true }, sampleSource: {} },
    bases: [], editions: [], builds: [], 'package-sources': [], capabilities: [],
    contributions: ['1.0.0', '2.0.0'].map(version => ({
      title: 'Audit', id: 'audit', version, requires: [],
      mapping: { host: host('server').host, features: ['Log', 'Trace'], assets: [],
        settings: [{ feature: 'Log', name: 'Verbose', value: version === '2.0.0' }] }
    })),
    'composition-inspection': { catalog: JSON.stringify(catalog), mappings: '{"rules":[]}',
      baseline: { targets: Object.keys(targets).map(host) } }
  };
  const saved = [];
  await page.route(origin + '/cloud', r => r.fulfill({ status: 404 }));
  await page.route(origin + '/api/**', r => {
    const url = new URL(r.request().url()), path = url.pathname.slice(5);
    if (path === 'discovery') {
      const target = url.searchParams.get('target') || 'server';
      const role = target === 'server' ? 'Runtime' : 'Studio';
      const features = ['Reports', 'Other'].map(prefix => ({
        id: prefix + role, displayName: 'Invoice export (' + role + ')', packageId: prefix + '.Export.' + role,
        manifestVerified: true, requires: [], publicBooleanSettings: []
      }));
      if (target === 'studio') features.pop();
      else features.push({ ...features[0], id: 'OtherDepartment', packageId: 'Reports.Accounting.Runtime' });
      features.push({ ...features[0], id: 'Unconfirmed', manifestVerified: false });
      features.push({ ...features[0], capabilityGroupId: 'orders.user-tasks',
        ...(target === 'server' ? { id: 'AssignWork', displayName: 'Assign work', packageId: 'Workflow.Actions' }
          : { id: 'Inbox', displayName: 'My inbox', packageId: 'Portal.Widgets' }) });
      const issues = [];
      if (target === 'server') {
        for (const id of ['Log', 'Trace'])
          features.push({ ...features[0], id, packageId: 'Audit.' + id, displayName: id });
        issues.push({ host: 'Backend', kind: 'missing', chain: ['Log', 'Storage'], message: 'Requires Storage' });
      }
      return r.fulfill({ json: { host: host(target).host, issues, features, packages: features.map(f =>
        ({ package: { id: f.packageId, version: '1.0.0' }, staged: true })) } });
    }
    if (path.startsWith('capabilities/from-features')) {
      const input = r.request().postDataJSON();
      if (path.endsWith('/preview') && (input.title === 'Invalid' || input.existing.length))
        return r.fulfill({ status: 400, json: { error: 'Check the selected version.' } });
      if (!path.endsWith('/preview')) saved.push(input);
      const plan = { targets: Object.keys(targets).map(id => ({
        ...host(id), enabled: input.drafts.filter(d => d.target === id).map(d => d.feature)
      })) };
      return r.fulfill({ json: { definition: { ...input, contributions: [] }, plan, digest: 'reviewed-' + input.id } });
    }
    return Object.hasOwn(routes, path) ? r.fulfill({ json: routes[path] }) : r.fulfill({ status: 404 });
  });
  return saved;
}

async function verify(page, origin, catalog) {
  const declared = catalog === '1.1.0';
  const read = async name => (await page.request.get(origin + '/api/' + name)).json();
  const saved = catalog ? await read('capabilities') : await fixtures(page, origin);
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  const button = name => page.getByRole('button', { name, exact: true });
  const dialog = page.getByRole('dialog');
  const search = dialog.getByRole('searchbox');
  const validated = page.getByText('Plan validated', { exact: true });
  const approve = button('Approve and save');
  const shot = async name => {
    assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    if (process.env.RIVETLINE_SCREENSHOTS)
      await page.screenshot({ path: process.env.RIVETLINE_SCREENSHOTS + '/' + name + '.png' });
  };
  await page.goto(origin + '/#/explore/features?suggest=capabilities');
  await search.waitFor();
  if (!catalog) {
    const competing = await page.evaluate(async () => {
      const { capabilitySuggestions } = await import('/capability-suggestions.js');
      const contribution = key => ({ key, title: 'Reports', mapping: { features: ['Export'] } });
      const entries = ['server', 'studio'].map(target => ({
        host: target, feature: { id: 'Export', key: target + ':Export', target, packageId: 'Reports.Export' },
        existing: [contribution(target + '@1')]
      }));
      entries[0].existing.push(contribution('server@2'));
      return capabilitySuggestions(entries, []).map(g => g.hostCount);
    });
    assert.deepEqual(competing, [1, 1, 1]);
    const checks = await page.evaluate(async () => {
      const { capabilitySuggestions } = await import('/capability-suggestions.js');
      const entry = (target, id, capabilityGroupId, existing = []) => ({
        host: target, existing, feature: { id, target, key: target + ':' + id, displayName: 'Export',
          packageId: 'Reports.Export', manifestVerified: true, capabilityGroupId }
      });
      const suggest = entries => capabilitySuggestions(entries, []).map(g => [g.hostCount, g.confidence]);
      const mapping = { key: 'combined', title: 'Export', mapping: { features: ['A', 'B'] } };
      return {
        separate: suggest([entry('server', 'A', 'acme.foo-bar'), entry('studio', 'B', 'acme.foobar'),
          entry('web', 'C', undefined)]),
        mixed: suggest([entry('server', 'A', 'orders.task', [mapping]), entry('server', 'B', 'other.task', [mapping]),
          entry('studio', 'C', 'orders.task')]),
        partial: suggest([entry('server', 'A', 'orders.task', [mapping]), entry('server', 'B', undefined, [mapping]),
          entry('studio', 'C', 'orders.task')]),
        versions: suggest(['A', 'B'].map(id => entry('server', id, 'orders.task',
          [{ id: 'orders', key: 'orders@' + id, title: 'Export', mapping: { features: [id] } }]))),
        reused: suggest([entry('server', 'A', 'orders.task', [mapping]), entry('server', 'B', 'orders.task', [mapping]),
          entry('studio', 'C', 'orders.task')]),
        alternatives: suggest([entry('server', 'A', 'orders.task', [mapping, { ...mapping, key: 'other' }]),
          entry('server', 'B', 'orders.task'), entry('studio', 'C', 'orders.task')]),
        unverified: suggest([entry('server', 'A', 'orders.task'), { host: 'Studio', feature: {
          id: 'B', target: 'studio', key: 'studio:B', capabilityGroupId: 'orders.task', manifestVerified: false } }])
      };
    });
    assert.deepEqual(checks.separate, [[1, 'High'], [1, 'High'], [1, 'Low']]);
    assert.deepEqual(checks.mixed, [[1, 'Low'], [1, 'High']]);
    assert.deepEqual(checks.partial, [[1, 'Low'], [1, 'High']]);
    assert.deepEqual(checks.versions, [[1, 'Low'], [1, 'Low']]);
    assert.deepEqual(checks.reused, [[2, 'High']]);
    assert.deepEqual(checks.alternatives, [[1, 'Low'], [1, 'Low'], [1, 'Low']]);
    assert.deepEqual(checks.unverified, [[1, 'High']]);
  }
  assert(await search.evaluate(s => s === document.activeElement));
  if (catalog) {
    const suggestions = dialog.locator('.capability-suggestion');
    const summaries = await suggestions.locator('summary').allTextContents();
    assert.equal(summaries.length, 36);
    assert.equal(summaries.filter(s => /High confidence.*group elsa\./.test(s)).length, declared ? 16 : 0);
    assert.equal(summaries.filter(s => /High confidence.*library/.test(s)).length, declared ? 16 : 32);
    assert.equal(summaries.filter(s => /Low confidence.*no matching contribution/.test(s)).length, 4);
    // Confidence measures grouping, not compatibility. Check each plan on its own
    // against the installed baseline, including the four unmapped features.
    const labels = await suggestions.locator('button').evaluateAll(nodes => nodes.map(n => n.getAttribute('aria-label')));
    assert.equal(new Set(labels).size, 36);
    for (const label of labels) {
      await button(label).click();
      const review = page.locator('.feature-review .feature-basket');
      await review.locator('.notice, .form-error:not(:empty)').first().waitFor({ timeout: 30000 });
      assert.match(await review.innerText(), /Plan validated/, label);
      assert.equal(await review.locator('.host-impact').count(), 2, label);
      page.once('dialog', d => d.accept());
      await button('Discard suggestion').click();
      await search.waitFor();
    }
    assert.deepEqual(await read('capabilities'), saved);
    if (declared) {
      await search.fill('elsa.user-tasks');
      assert.equal(await suggestions.count(), 1);
      assert.equal(await suggestions.locator('.dependency-row p').filter({ hasText: /elsa\.user-tasks$/ }).count(), 4);
    }
  } else {
    await search.fill('orders.user-tasks');
    const card = dialog.locator('.capability-suggestion');
    assert.equal(await card.count(), 1);
    assert.match(await card.locator('summary').innerText(), /High confidence.*orders\.user-tasks/);
    await card.locator('summary').click();
    assert.match(await card.innerText(), /Workflow.Actions/);
    assert.match(await card.innerText(), /Portal.Widgets/);
    await shot('manifest-group');
    await page.setViewportSize({ width: 390, height: 844 });
    await shot('manifest-group-mobile');
    await button('Review User tasks orders.user-tasks').click();
    await validated.waitFor();
    assert.equal(await page.locator('.host-impact').count(), 2);
    await page.getByText(/Original suggestion.*High confidence.*orders\.user-tasks/).waitFor();
    assert.equal(saved.length, 0);
    page.once('dialog', d => d.accept());
    await button('Discard suggestion').click();
    await page.setViewportSize({ width: 1320, height: 950 });
    await search.waitFor();
  }
  await search.fill('no-such-behavior');
  await dialog.getByText(/No matches/).waitFor();
  await search.fill(catalog ? 'User tasks' : 'Invoice export');
  await dialog.getByLabel('Filter suggestions').selectOption('paired');
  const rows = dialog.locator('.capability-suggestion');
  assert.equal(await rows.count(), 1);
  const expectedReason = declared ? /High confidence.*declared group elsa\.user-tasks$/
    : catalog ? /High confidence.*library/ : /Medium confidence.*families/;
  assert.match(await rows.locator('summary').innerText(), expectedReason);
  await rows.locator('summary').click();
  assert.match(await rows.innerText(), /Backend.*Studio/);
  if (!catalog) assert.doesNotMatch(await rows.innerText(), /Other|Unconfirmed/);
  else assert.match(await rows.innerText(), /In library/);
  await shot('suggested-pair');
  await page.keyboard.press('Escape');
  await button('Suggest capabilities').click();
  await search.fill(catalog ? 'User tasks' : 'Invoice export');
  await dialog.getByLabel('Filter suggestions').selectOption('paired');
  await page.setViewportSize({ width: 390, height: 844 });
  await shot('suggested-pair-mobile');
  const open = declared ? 'Customize User tasks elsa.user-tasks'
    : catalog ? 'Customize User tasks' : 'Review Invoice export';
  await button(open).click();
  await validated.waitFor();
  if (catalog) {
    await button('Adjust features').click();
    const picked = page.locator('.feature-picked').filter({ hasText: 'Backend' });
    assert.equal(await picked.count(), 3);
    await picked.first().getByRole('button').click();
    await page.getByRole('button', { name: /Review selection/ }).click();
    // The full three-feature mapping must no longer be silently selected.
    const choices = page.locator('select[aria-label^="Contribution for"]');
    assert.deepEqual(await choices.evaluateAll(nodes => nodes.map(n => n.value)), ['', '']);
    page.once('dialog', d => d.accept());
    await button('Discard suggestion').click();
    await search.fill('User tasks');
    await button(open).click();
    await validated.waitFor();
  }
  await shot('suggested-review-mobile');
  assert.equal(await page.locator('.host-impact').count(), 2);
  const toggles = page.locator('.feature-proposal > label.check > input');
  assert.equal(await toggles.count(), 2);
  await toggles.last().uncheck();
  assert(await approve.isDisabled());
  await validated.waitFor();
  await page.locator('.host-impact').last().getByText('Unchanged').waitFor();
  await toggles.first().uncheck();
  await page.getByText(/Include at least one contribution/).waitFor();
  assert(await approve.isDisabled());
  await toggles.first().check();
  await toggles.last().check();
  const title = page.getByLabel('Capability name');
  if (!catalog) {
    await title.fill('Invalid');
    await page.getByRole('alert').filter({ hasText: 'Check the selected version.' }).waitFor();
    assert(await approve.isDisabled());
    await title.fill('Quarterly balance report');
    const identifier = page.getByLabel('Identifier', { exact: true });
    const version = page.getByLabel('Version', { exact: true });
    await identifier.fill('qbr');
    await version.fill('9.9.9');
    await button('Adjust features').click();
    const remove = page.locator('.feature-picked button');
    await remove.first().click();
    await remove.first().click();
    await page.getByText('Choose features for Quarterly balance report').waitFor();
    page.once('dialog', d => d.dismiss());
    await button('Discard draft').click();
    assert(await page.evaluate(async () => !(await import('/unsaved.js')).canLeave()));
    for (const role of ['Runtime', 'Studio'])
      await page.locator('.feature-row').filter({ hasText: 'Reports.Export.' + role }).getByRole('checkbox').first().check();
    await page.getByRole('button', { name: /Review selection/ }).click();
    assert.equal(await title.inputValue(), 'Quarterly balance report');
    assert.equal(await identifier.inputValue(), 'qbr');
    assert.equal(await version.inputValue(), '9.9.9');
    await validated.waitFor();
    assert(await approve.isEnabled());
    await identifier.fill('');
    await version.fill('1.0.0');
  }
  await title.fill('Operations inbox');
  await button('Adjust features').click();
  await page.getByRole('button', { name: /Review selection/ }).click();
  assert.equal(await title.inputValue(), 'Operations inbox');
  await validated.waitFor();
  await page.setViewportSize({ width: 1320, height: 950 });
  await shot('suggested-review');
  if (catalog) assert.deepEqual(await read('capabilities'), saved);
  else assert.equal(saved.length, 0);
  await approve.click();
  await page.getByText('Capability created', { exact: true }).waitFor();
  if (catalog) {
    const all = await read('capabilities');
    assert.equal(all.length, saved.length + 1);
    const item = all.find(c => c.title === 'Operations inbox');
    assert.deepEqual(item.contributions, saved.find(c => c.title === 'User tasks').contributions);
    await page.getByRole('link', { name: 'Create recipe' }).click();
    assert(await page.locator('.pilot-choice').filter({ hasText: item.title }).locator('input').isChecked());
  } else {
    assert.equal(saved.length, 1);
    assert.deepEqual(saved[0].drafts.map(d => d.feature), ['ReportsRuntime', 'ReportsStudio']);
    assert.equal(saved[0].digest, 'reviewed-operations-inbox');
    await button('Review another suggestion').click();
    await search.fill('Audit');
    assert.equal(await rows.count(), 2);
    assert.match(await rows.first().locator('summary').innerText(), /Low confidence.*Competing/);
    assert.match(await rows.first().innerText(), /audit@/);
    await button('Review Audit audit@2.0.0').click();
    const removeGroup = button('Remove contribution “Audit” (2 features)');
    await removeGroup.waitFor();
    assert(await approve.isDisabled());
    await removeGroup.click();
    await page.getByText('Choose features for Audit').waitFor();
    page.once('dialog', d => d.accept());
    await button('Discard draft').click();
    await button('Suggest capabilities').click();
    await search.waitFor();
    assert.equal(saved.length, 1);
  }
  assert.deepEqual(errors, []);
}

(async () => {
  const [, , origin, option, ...extra] = process.argv;
  assert(!extra.length && [undefined, '--catalog', '--catalog=1.0.0', '--catalog=1.1.0'].includes(option),
    'Expected a local URL and optionally --catalog=1.0.0 or --catalog=1.1.0');
  const catalog = option === '--catalog' ? '1.0.0' : option?.split('=')[1];
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  const page = await browser.newPage({ viewport: { width: 1320, height: 950 } });
  page.setDefaultTimeout(10000);
  try {
    await verify(page, origin, catalog);
    console.log('Passed grouped suggestions, host adjustments, validation and explicit approval.');
  } catch (e) {
    console.error((await page.locator('#view').innerText()).slice(-900));
    throw e;
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

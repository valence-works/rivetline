// Exercise the hosted editor and per-target downloads against an isolated workspace fixture.
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

(async () => {
  const origin = process.argv[2];
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  const page = await browser.newPage({ viewport: { width: 1200, height: 850 } });
  page.setDefaultTimeout(7500);
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  const platform = 'linux/amd64';
  const zero = '00000000-0000-0000-0000-000000000000';
  const pin = name => 'docker.io/example/' + name + '@sha256:' + '1'.repeat(64);
  const app = { name: 'Reports', preset: 'reports', title: 'Run on a schedule', capability: 'Scheduling',
    description: 'Build a reporting service and dashboard.', descriptionOfCapability: 'Generate reports at recurring intervals.',
    primary: 'server', baseline: 'core', reference: 'scheduling', platform, targets: { server: 'Backend', studio: 'Studio' },
    images: { server: pin('server'), studio: pin('studio') } };
  const settings = { application: app, cloudConnections: true, registryPublishing: true, templates: { manual: true },
    approvedImages: Object.values(app.images), approvedFeeds: ['https://example.test/nuget/index.json'], defaultPlatform: platform };
  const bases = [{ id: zero, name: 'Stock CShells Host', reference: pin('stock'), platforms: [platform] }];
  const review = include => ({
    digest: include ? 'with-schedules' : 'baseline', addedFeatures: include ? ['Scheduler'] : [],
    removedFeatures: [], addedDependencies: [], contexts: { server: 'server-context', studio: 'studio-context' },
    changes: Object.fromEntries(Object.keys(app.targets).map(id => [id, {
      addedFeatures: id === 'server' && include ? ['Scheduler'] : [],
      addedDependencies: [], removedFeatures: [], addedPackages: []
    }])),
    plan: { reasons: [], targets: Object.keys(app.targets).map(id => ({
      id, platform, baseImage: app.images[id], packageSource: 'packages', settings: [], assets: [],
      packages: [{ id: id + '.Lib', version: '1.0.0' }], closure: id === 'server' && include ? [{ id: 'Scheduler', requires: [] }] : []
    })) }
  });
  let recipe, build;
  const queued = [];
  const button = name => page.getByRole('button', { name, exact: true });
  const link = name => page.getByRole('link', { name, exact: true });
  const fits = async () => assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  try {
    await page.route(origin + '/cloud', r => r.fulfill({ json: { signedIn: true } }));
    await page.route(origin + '/cloud/workspaces', r => r.fulfill({ json: [{ id: 'demo', name: 'Test', role: 'Owner' }] }));
    await page.route(origin + '/api/w/demo/**', r => {
      const url = new URL(r.request().url());
      const key = url.pathname.slice('/api/w/demo/'.length);
      const body = r.request().method() === 'POST' && r.request().postDataJSON();
      if (key === 'composition-reviews') return r.fulfill({ json: review(body.includeReference) });
      if (body && ['editions', 'editions/r1'].includes(key)) {
        recipe = { ...body, id: 'r1' };
        return r.fulfill({ json: recipe });
      }
      if (body && key === 'editions/r1/builds') {
        queued.push(url.searchParams.get('approval'));
        build = { id: 'b1', status: 'Verified', createdAt: new Date().toISOString(), edition: recipe,
          receipt: { targets: review(true).plan.targets.map(t => ({ ...t, name: t.id, archive: t.id + '.oci.tar' })) } };
        return r.fulfill({ json: build });
      }
      const json = { settings, bases, registries: [], 'package-sources': [], builds: [], editions: recipe ? [recipe] : [],
        'builds/b1': build, 'editions/r1/builds': [build] }[key];
      if (!json) errors.push('Unexpected request to ' + key);
      return r.fulfill({ json: json || [] });
    });
    await page.goto(origin + '/?workspace=demo#/explore');
    await link('Foundations').waitFor();
    await fits();
    await link('Images').click();
    await button('Register by digest').click();
    await page.getByLabel('Approved image').selectOption(app.images.studio);
    assert.equal(await page.getByLabel('Pinned OCI reference').inputValue(), app.images.studio);
    await button('Cancel').click();
    await link('Foundations').click();
    await link('Create recipe').click();
    await page.getByLabel('Recipe name').fill('Reports on a schedule');
    await page.getByRole('checkbox', { name: /Run on a schedule/ }).check();
    await button('Review recipe').click();
    const hosts = page.getByRole('region', { name: 'Output images' });
    await hosts.waitFor();
    assert.match(await hosts.innerText(), /Backend[\s\S]*Studio/);
    await button('Save recipe').click();
    await button('Review build').waitFor();
    assert.equal(await button('Save as preset').count(), 0);
    await button('Review build').click();
    await button('Approve and build').click();
    await link('Backend OCI').waitFor();
    assert.deepEqual(queued, ['with-schedules']);
    assert.equal(recipe.composition.approval, queued[0]);
    assert.equal(await button('Push to registry').count(), 0);
    for (const [label, key] of [['Backend OCI', 'oci-server'], ['Studio OCI', 'oci-studio'], ['Download lock', 'lock'],
      ['Download receipt', 'receipt'], ['Download CI bundle', 'bundle']])
      assert.equal(await link(label).first().getAttribute('href'), '/api/w/demo/builds/b1/downloads/' + key);
    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto(origin + '/?workspace=demo#/explore/foundations');
    await link('Inspect preset').waitFor();
    await fits();
    assert.deepEqual(errors, []);
    console.log('Passed hosted foundation discovery, review, approval and paired image download links.');
  } catch (e) {
    console.error(errors, (await page.locator('body').innerText()).slice(-660));
    throw e;
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

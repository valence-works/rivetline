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
  const pushes = [];
  const registry = { id: 'target', host: 'docker.io', namespace: 'demo', name: 'Demo' };
  const manifest = name => 'sha256:' + (name === 'studio' ? 'b' : 'a').repeat(64);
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
          receipt: { targets: review(true).plan.targets.map(t => ({ ...t, name: t.id, archive: t.id + '.oci.tar', imageManifestDigest: manifest(t.id) })) } };
        return r.fulfill({ json: build });
      }
      if (body && key === 'builds/b1/push') {
        pushes.push(body);
        const failure = pushes.length === 1; // second upload failed
        const preflight = pushes.length === 2; // retry stopped before remote verification
        build.push = { registry, tag: body.tag, status: failure || preflight ? 'Failed' : 'Pushed',
          images: body.images.map(i => ({ ...i, reference: 'docker.io/demo/' + i.repository + ':' + body.tag,
            previousDigest: preflight && i.target === 'server' ? manifest(i.target) : null,
            digest: preflight || (failure && i.target === 'studio') ? null : manifest(i.target) })) };
        return r.fulfill({ json: build, status: 202 });
      }
      const json = { settings, bases, registries: [registry], 'package-sources': [], builds: [], editions: recipe ? [recipe] : [],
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
    for (const [label, key] of [['Backend OCI', 'oci-server'], ['Studio OCI', 'oci-studio'], ['Download lock', 'lock'],
      ['Download receipt', 'receipt'], ['Download CI bundle', 'bundle']])
      assert.equal(await link(label).first().getAttribute('href'), '/api/w/demo/builds/b1/downloads/' + key);
    await page.setViewportSize({ width: 390, height: 844 });
    await button('Push to registry').click();
    const dialog = page.locator('dialog');
    await page.getByLabel('Repository for Backend').fill('backend');
    await page.getByLabel('Repository for Studio').fill('studio');
    await page.getByLabel('Tag').fill('demo-1');
    for (const repo of ['backend', 'studio'])
      await dialog.getByText('docker.io/demo/' + repo + ':demo-1', { exact: true }).waitFor();
    assert(await dialog.evaluate(el => el.scrollWidth <= el.clientWidth));
    await button('Push images').click();
    await page.getByText('1 of 2 verified').waitFor();
    assert.equal(await button('Copy pinned reference').count(), 1);
    await page.reload();
    await button('Retry push').click();
    await dialog.getByText(/Previously published/).waitFor();
    assert.equal(await page.getByLabel('Tag').inputValue(), 'demo-1');
    await page.getByLabel('Tag').fill('next');
    assert.equal(await dialog.getByText(/Previously published/).count(), 0);
    await page.getByLabel('Tag').fill('demo-1');
    await button('Push images').click();
    await page.getByText('0 of 2 verified').waitFor();
    await page.getByText(/Previously verified digest/).waitFor();
    assert.equal(await button('Copy pinned reference').count(), 1);
    await button('Retry push').click();
    await dialog.getByText(/Previously published/).waitFor();
    await button('Push images').click();
    await page.getByText('2 of 2 verified').waitFor();
    assert.equal(await button('Copy pinned reference').count(), 2);
    assert.deepEqual(pushes[0], { registryId: registry.id, tag: 'demo-1',
      images: [{ target: 'server', repository: 'backend' }, { target: 'studio', repository: 'studio' }] });
    assert.deepEqual(pushes, [pushes[0], pushes[0], pushes[0]]);
    assert.equal(queued.length, 1);
    await fits();
    await page.goto(origin + '/?workspace=demo#/explore/foundations');
    await link('Inspect preset').waitFor();
    await fits();
    assert.deepEqual(errors, []);
    console.log('Passed hosted foundation discovery, review, approval, paired downloads, publishing and retry.');
  } catch (e) {
    console.error(errors, (await page.locator('body').innerText()).slice(-660));
    throw e;
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

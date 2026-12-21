// Disposable Studio with the Elsa 4 Package catalog. Only writes when explicitly requested.
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

(async () => {
  const origin = process.argv[2];
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  const page = await browser.newPage({ viewport: { width: 1113, height: 1315 } });
  page.setDefaultTimeout(12000);
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  const button = name => page.getByRole('button', { name, exact: true });
  const read = async path => (await page.request.get(origin + '/api/' + path)).json();
  const ids = ['ActivitiesCompensation', 'ActivitiesCompositionDesign', 'ActivitiesCompositionRuntime',
    'ActivitiesDispatchWorkflowDesign', 'ActivitiesGraphReleaseVerification'];
  const providers = ['Elsa.Workflows.Publishing.Releases.Runtime', 'Elsa.Workflows.Publishing.Releases'];
  try {
    const before = await read('contributions');
    await page.goto(origin + '/#/explore/features?suggest=true');
    const picker = page.getByRole('dialog');
    for (const id of ids) {
      await picker.getByRole('searchbox').fill(id);
      await picker.locator('.suggestion-row').filter({ has: page.getByText(id, { exact: true }) }).getByRole('checkbox').check();
    }
    const preview = page.waitForResponse(r => r.url().endsWith('/from-features/preview'));
    await button('Review contributions').click();
    const result = await (await preview).json();
    assert.ok(result.plan, result.error);
    const target = result.plan.targets.find(t => t.id === 'server');
    assert.ok(ids.every(id => target.enabled.includes(id)));
    assert.ok(!target.enabled.includes('WorkflowReleaseRuntime'));
    assert.ok(!target.closure.some(f => f.id === 'WorkflowReleaseCapture'));
    for (const id of ['WorkflowReleaseRuntime', 'WorkflowReleaseVerification', 'WorkflowReleaseTransport'])
      assert.ok(target.closure.some(f => f.id === id));
    for (const id of providers) assert.equal(target.packages.filter(p => p.id === id).length, 1);
    await page.getByText('Plan validated', { exact: true }).waitFor();
    assert.ok(await button('Create capability').isEnabled());
    const details = page.locator('.host-impact .dependency-details').first();
    await details.locator('summary').click();
    const text = await details.innerText();
    assert.match(text, /Required by ActivitiesGraphReleaseVerification/);
    assert.match(text, /Required by WorkflowReleaseRuntime/);
    assert.match(text, /Required by WorkflowReleaseVerification/);
    assert.deepEqual(await read('contributions'), before);
    for (const width of [1113, 390]) {
      await page.setViewportSize({ width, height: width === 390 ? 844 : 1315 });
      await details.scrollIntoViewIfNeeded();
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
      if (process.env.RIVETLINE_SCREENSHOTS)
        await page.screenshot({ path: process.env.RIVETLINE_SCREENSHOTS + '/dependencies-' + width + '.png' });
    }
    if (process.argv.includes('--save')) {
      const save = page.waitForResponse(r => r.url().endsWith('/from-features'));
      await button('Create capability').click();
      const saved = await (await save).json();
      assert.deepEqual(saved.plan.targets, result.plan.targets);
      const capability = (await read('capabilities')).find(c => c.id === saved.definition.id);
      const reviewed = await (await page.request.post(origin + '/api/composition-reviews', {
        headers: { 'X-Rivetline-Studio': '1' },
        data: { preset: 'elsa4.catalog-baseline', includeReference: false, capabilities: [capability] }
      })).json();
      assert.deepEqual(reviewed.plan.targets, result.plan.targets);
    }
    assert.deepEqual(errors, []);
    console.log('Five-feature release dependency review passed, save and replay:', process.argv.includes('--save'));
  } finally { await browser.close(); }
})().catch(e => { console.error(e); process.exitCode = 1; });

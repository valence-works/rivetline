// Run against a disposable Studio with the Elsa Core starter imported. Saves one capability.
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function verify(page, origin, fixture) {
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  page.setDefaultTimeout(10000);
  const read = async route => (await page.request.get(origin + '/api/' + route)).json();
  const link = name => page.getByRole('link', { name, exact: true });
  const button = name => page.getByRole('button', { name });
  const capture = async name => {
    if (process.env.SCREENSHOTS)
      await page.screenshot({ path: process.env.SCREENSHOTS + '/' + name + '.png' });
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), name);
  };
  const initial = await read('contributions');
  const search = page.getByLabel('Search features');
  const select = async id => {
    await search.fill(id);
    await page.locator('.feature-row').filter({ hasText: id }).first().locator('input').check();
  };
  const suffix = Date.now();
  const title = 'Scheduled handoffs ' + suffix;
  await page.goto(origin + '/#/explore');
  await link('Features').click();
  await button('Next').click();
  await page.getByText(/^Page 2 of /).waitFor();
  await button('Previous').click();
  await select('KernelActivitiesScheduling');
  await select('WorkflowsRuntimeKernelUserTasksApi');
  await select('WorkflowsActivationChannels');
  await search.clear();
  await page.getByLabel('Feature status').selectOption('selected');
  assert.equal(await page.locator('.feature-row').count(), 3);
  await page.evaluate(() => scrollTo(0, 0));
  await capture('features-browser');
  await button('Review selection').click();
  await button('Back to features').click();
  assert.equal(await page.locator('.feature-row input:checked').count(), 3);
  await button('Review selection').click();
  const mapping = id => page.getByLabel('Contribution for ' + id);
  assert.equal(await mapping('KernelActivitiesScheduling').inputValue(), 'example.scheduling/timer-activity');
  assert.equal(await mapping('WorkflowsRuntimeKernelUserTasksApi').inputValue(), 'elsa-starter.task-inbox@1.0.0');
  await mapping('WorkflowsActivationChannels').selectOption('');
  await page.getByText('Edit declaration and mapping').click();
  await page.getByLabel('Contribution identifier').fill('channels-' + suffix);
  await page.getByLabel('AllowAdHocChannels').selectOption('true');
  await page.getByText('Plan validated').waitFor();
  await page.getByLabel('Capability name').fill(title);
  assert.ok(await button('Create capability').isDisabled());
  await page.getByText('Plan validated').waitFor();
  const plan = await page.locator('.feature-basket').innerText();
  for (const effect of ['1 new · 2 reused', 'Wait for a user task', 'ActorUserTaskWaits = true',
    'AllowAdHocChannels = true', 'Elsa.Activities.Scheduling.dll', 'Unchanged']) assert.ok(plan.includes(effect), plan);
  assert.deepEqual(await read('contributions'), initial);
  await page.evaluate(() => scrollTo(0, 0));
  await capture('features-plan');
  await page.setViewportSize({ width: 390, height: 844 });
  await page.locator('.feature-basket').scrollIntoViewIfNeeded();
  await capture('features-plan-mobile');
  await button('Create capability').click();
  await page.getByText('Capability created').waitFor();
  assert.equal((await read('contributions')).length, initial.length + 1);
  assert.ok((await read('capabilities')).some(c => c.title === title));
  const preset = await link('Create preset').getAttribute('href');
  await page.setViewportSize({ width: 1360, height: 940 });
  const choice = page.locator('.pilot-choice').filter({ hasText: title }).locator('input');
  await link('Create recipe').click();
  assert.ok(await choice.isChecked());
  await page.goto(origin + '/' + preset);
  assert.ok(await choice.isChecked());
  await page.evaluate(() => localStorage.setItem('rivetline-studio-theme', 'dark'));
  await page.goto(origin + '/#/explore/features');
  await page.reload();
  await page.locator('.feature-row').first().waitFor();
  await page.setViewportSize({ width: 390, height: 844 });
  await select('KernelActivitiesScheduling');
  await search.clear();
  await page.evaluate(() => scrollTo(0, 0));
  await capture('features-dark-mobile');

  // Pass the source name printed by test_studio_features.py to exercise the uploaded packages as well.
  if (fixture) {
    await button('Browse feed').click();
    await page.getByLabel('Package source').selectOption({ label: fixture });
    const scan = button('Scan packages');
    const status = page.locator('.feed-scan [role=status]');
    const inspect = '**/api/discovery/inspect';
    await page.route(inspect, route => route.fulfill({ status: 400, json: { error: 'Invalid manifest.' } }), { times: 1 });
    await scan.click();
    await page.getByText('2 of 2 features').waitFor();
    assert.match(await status.innerText(), /Partial results/);
    assert.match(await page.locator('.feed-scan details').textContent(), /Invalid manifest/);
    await page.getByLabel('Package filter').fill('Acme.*');
    assert.equal(await page.locator('.feed-results').isVisible(), false);
    let pending;
    await page.route(inspect, route => { pending = route; }, { times: 1 });
    const intercepted = page.waitForRequest(inspect);
    await scan.click();
    await intercepted;
    await button('Stop').click();
    await pending.abort();
    await scan.waitFor();
    assert.match(await status.innerText(), /Stopped/);
    await scan.click();
    await page.getByText('4 of 4 features').waitFor();
    await page.getByLabel('Runtime', { exact: true }).selectOption('elsa.studio');
    const declarations = page.locator('.feed-feature');
    assert.equal(await declarations.count(), 2);
    assert.equal(await declarations.locator('button').count(), 0);
    assert.equal(new Set(await declarations.locator('dd:first-of-type').allTextContents()).size, 2);
    await page.getByLabel('Search feed features').fill('Reminders designer');
    await declarations.locator('summary').click();
    await capture('feed-feature-mobile');
    await page.getByLabel('Search feed features').fill('Tasks');
    await page.getByLabel('Runtime', { exact: true }).selectOption('elsa.server');
    assert.equal(await declarations.count(), 2);
    await declarations.first().locator('summary').click();
    await declarations.first().getByRole('button', { name: 'Review package' }).click();
    assert.ok(await page.getByLabel(/^Include Acme.Orders/).isChecked());
    await button('Back to features').click();
    assert.equal(await page.locator('.feature-row input:checked').count(), 1);
    await page.setViewportSize({ width: 1360, height: 940 });
    await button('Clear selection').click();
    await button('Add packages').click();
    await page.getByLabel('Package source').selectOption({ label: fixture });
    await page.getByLabel(/^Include Acme.Orders/).waitFor();
    await button('Select page').click();
    await button('Resolve packages').click();
    await button('Use reviewed packages').click();
    assert.equal(await page.locator('.feature-row').count(), 2);
    for (const name of ['Orders', 'Reminders'])
      await page.getByRole('checkbox', { name, exact: true }).check();
    await button('Review selection').click();
    await page.getByText('Plan validated').waitFor();
    await page.getByText('Included package graph').click();
    const basket = await page.locator('.feature-basket').innerText();
    for (const id of ['Acme.Orders.', 'Acme.Reminders.']) assert.ok(basket.includes(id + fixture));
    await page.goto(origin + '/#/explore/packages');
    await page.getByLabel('Package source').selectOption({ label: fixture });
    await button('Acme.Orders.' + fixture).first().click();
    await link('Explore features').click();
    assert.ok(await page.getByLabel(/^Include Acme.Orders/).isChecked());
    await button('Resolve packages').click();
    await button('Use reviewed packages').click();
    assert.equal(await page.locator('.feature-row').count(), 1);
  }
  assert.deepEqual(errors, []);
  console.log('Feature selection, reviewed mappings, save and recipe/preset handoff passed for ' + title);
}

(async () => {
  const origin = process.argv[2];
  assert.match(origin || '', /^http:\/\/127\.0\.0\.1:\d+$/, 'Supply a disposable Studio origin');
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    await verify(await browser.newPage({ viewport: { width: 1360, height: 940 } }), origin, process.argv[3]);
  } finally {
    await browser.close();
  }
})();

// Disposable local worker with the two-host Elsa 4 Package catalog installed.
// Upload the pinned Elsa.Studio.UserTasks archive to a source named Manifest demo first.
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

(async () => {
  const origin = process.argv[2];
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  const page = await browser.newPage({ viewport: { width: 1330, height: 940 } });
  page.setDefaultTimeout(15000);
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  const read = async path => (await page.request.get(origin + '/api/' + path)).json();
  const button = name => page.getByRole('button', { name, exact: true });
  const link = name => page.getByRole('link', { name, exact: true });
  const picker = page.getByRole('dialog');
  const search = picker.getByRole('searchbox');
  const feature = id => picker.locator('.suggestion-row').filter({ has: page.getByText(id, { exact: true }) }).getByRole('checkbox');
  const title = 'Team task inbox';
  const shot = async name => {
    if (process.env.RIVETLINE_SCREENSHOTS)
      await page.screenshot({ path: process.env.RIVETLINE_SCREENSHOTS + '/' + name + '.png' });
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  };
  try {
    const before = await read('contributions');
    await page.goto(origin + '/#/explore/packages');
    await page.getByLabel('Package source').selectOption({ label: 'Manifest demo' });
    await page.getByLabel('Include prerelease versions').check();
    await button('Elsa.Studio.UserTasks').click();
    await link('Suggest contributions').click();
    await feature('UserTasksStudio').waitFor();
    assert.equal(await picker.getByRole('checkbox').count(), 1);
    assert.ok(await search.evaluate(el => el === document.activeElement));
    await page.keyboard.press('Escape');
    await picker.waitFor({ state: 'detached' });
    await link('Capabilities').last().click();
    await page.locator('#theme-switch').click();
    await link('Suggest contributions').click();
    await search.fill('User tasks');
    await shot('manifest-search');
    await button('Select all 3 for User tasks · Backend').click();
    assert.equal(await picker.getByRole('checkbox', { checked: true }).count(), 3);
    // Removing an item in the selected-only view detaches the row immediately.
    await feature('WorkflowsRuntimeKernelUserTasksApi').click();
    await feature('WorkflowsRuntimeUserTaskArchiveEntityFrameworkCore').click();
    assert.equal(await picker.getByRole('checkbox', { checked: true }).count(), 1);
    await button('Show matches').click();
    await page.setViewportSize({ width: 390, height: 844 });
    await picker.getByRole('combobox').selectOption('studio');
    assert.equal(await picker.getByRole('checkbox').count(), 1);
    await feature('UserTasksStudio').check();
    await search.fill('unmatched');
    await picker.getByText(/No matches/).waitFor();
    await button('Show selected').click();
    assert.equal(await picker.locator(':checked[type=checkbox]').count(), 2);
    await shot('manifest-mobile');
    await button('Review contributions').click();
    await page.getByLabel('Capability name').fill(title);
    await page.getByText('Plan validated', { exact: true }).waitFor();
    await page.getByText('1 new · 1 reused').waitFor();
    const changes = page.locator('.host-impact');
    assert.match(await changes.nth(0).innerText(), /WorkflowsRuntimeUserTaskArchiveEntityFrameworkCore/);
    assert.match(await changes.nth(1).innerText(), /UserTasksStudio/);
    assert.deepEqual(await read('contributions'), before);
    await button('Back to features').click();
    await page.getByRole('button', { name: /Review selection/ }).click();
    assert.equal(await page.getByLabel('Capability name').inputValue(), title);
    await page.setViewportSize({ width: 1330, height: 940 });
    await page.getByText('Plan validated', { exact: true }).waitFor();
    await shot('manifest-plan');
    await button('Create capability').click();
    await page.getByText('Capability created', { exact: true }).waitFor();
    const saved = (await read('capabilities')).find(c => c.title === title);
    assert.equal(saved.contributions.length, 2);
    assert.equal((await read('contributions')).length, before.length + 1);
    await link('Create recipe').click();
    const selected = page.locator('.pilot-choice').filter({ hasText: title }).locator('input');
    assert.ok(await selected.isChecked());
    await page.getByLabel('Recipe name').fill('Team tasks demo');
    await button('Review recipe').click();
    await page.getByText(/One build will produce 2 images/).waitFor();
    await button('Save recipe').click();
    await button('Review build').waitFor();
    await page.reload();
    await button('Review build').waitFor();
    const recipe = (await read('editions')).find(e => e.name === 'Team tasks demo');
    assert.deepEqual(recipe.composition.capabilities.find(c => c.id === saved.id), saved);
    assert.deepEqual(errors, []);
    console.log('Manifest discovery, cross-host plan, atomic save and recipe reuse passed.');
  } catch (error) {
    console.error(errors, (await page.locator('#view').innerText()).slice(-900));
    throw error;
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });

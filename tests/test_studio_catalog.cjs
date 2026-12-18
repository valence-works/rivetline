// Opt-in browser check for a local Studio with the Core pilot staged.
// Run with Node and Playwright installed. No recipe is saved or built.
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function verify(page, origin) {
  const button = name => page.getByRole('button', { name, exact: true });
  const drawer = page.locator('dialog.inspect-drawer');
  const capabilities = page.locator('#navigation a[data-section="capabilities"]');
  const editions = async () => (await page.request.get(origin + '/api/editions')).json();
  const original = await editions();
  const eligible = original.filter(r => !r.archived && r.composition?.preset === 'elsa-core' && !r.composition.scheduling);

  await page.goto(origin + '/#/presets');
  const search = page.getByRole('searchbox', { name: 'Search application presets' });
  await search.fill('ActivitiesControlFlow');
  const core = page.locator('.catalog-entry').filter({ has: page.getByRole('link', { name: 'Elsa Core', exact: true }) });
  await core.getByRole('button', { name: 'Inspect' }).click();
  await drawer.getByText('Features (45)').waitFor();
  await page.keyboard.press('Escape');
  await search.fill('not-in-the-pilot');
  await button('Clear search').click();
  await button('Run on a schedule').click();
  await drawer.getByText('Timer activity', { exact: true }).waitFor();
  await page.keyboard.press('Escape');
  await core.getByRole('link', { name: 'Create recipe' }).click();
  await page.getByText('157 packages', { exact: false }).first().waitFor();
  assert.equal(await page.locator('.pilot-choice input').isChecked(), false);

  await capabilities.click();
  const query = page.getByRole('searchbox', { name: 'Search capabilities' });
  await query.fill('WorkflowsRuntimeScheduleCalculation');
  await button('Inspect').click();
  await drawer.getByText('Required dependencies (4)').click();
  await drawer.getByRole('button', { name: /WorkflowsRuntimeScheduleCalculation/ }).click();
  await drawer.getByText('Run on a schedule → Timer activity → KernelActivitiesScheduling').waitFor();
  await page.keyboard.press('Escape');
  assert.equal(await query.inputValue(), 'WorkflowsRuntimeScheduleCalculation');
  await page.getByRole('link', { name: 'Run on a schedule' }).click();
  await page.locator('#breadcrumbs a[href="#/capabilities"]').click();
  await page.getByRole('link', { name: 'Create recipe' }).click();
  await page.getByText('158 packages', { exact: false }).first().waitFor();
  assert.equal(await page.locator('.pilot-choice input').isChecked(), true);

  await capabilities.click();
  await query.waitFor();
  const add = button('Add to existing recipe');
  assert.equal(await add.isVisible(), eligible.length > 0);
  if (eligible.length) {
    await add.click();
    const picker = page.locator('#task-dialog select');
    assert.deepEqual(await picker.locator('option').allTextContents(), eligible.map(r => r.name));
    await picker.selectOption(eligible[0].id);
    await button('Open recipe').click();
    await page.getByText('Scheduling is selected for review.', { exact: false }).waitFor();
    assert.equal(await page.locator('.pilot-choice input').isChecked(), true);
    assert.equal(await page.getByLabel('Recipe name').inputValue(), eligible[0].name);
  }
  assert.deepEqual(await editions(), original);
}

(async () => {
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    await verify(await browser.newPage(), process.argv[2] || 'http://127.0.0.1:5187');
    console.log('Catalog search, inspection and recipe selection passed.');
  } finally {
    await browser.close();
  }
})();

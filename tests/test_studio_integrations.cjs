// Opt in with an isolated Essentials workspace. Creates one recipe without starting builds.
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

(async () => {
  const origin = process.argv[2];
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    const page = await browser.newPage();
    page.setDefaultTimeout(10000);
    const errors = [];
    page.on('pageerror', e => errors.push(e.message));
    const text = value => page.getByText(value, { exact: true }).first();
    const decisions = page.getByRole('combobox', { name: /Decisions/ });
    const check = page.getByRole('checkbox', { name: /Route purchase approvals/ });
    await page.goto(origin + '/#/recipes/new?preset=elsa-essentials');
    await page.getByLabel('Recipe name').fill('Purchases ' + Date.now());
    await text('Build ready · Deployment pending').waitFor();
    await check.check();
    await page.getByText('primary (default)', { exact: true }).nth(1).waitFor();
    await text('Customize connections').click();
    await page.getByLabel('New logical connection').fill('secondary');
    await text('Add connection').click();
    await text('Remove secondary').waitFor();
    await decisions.selectOption('secondary');
    await text('secondary (override)').waitFor();
    await check.uncheck();
    await page.getByText(/inactive or unknown/).waitFor();
    assert.ok(await text('Review recipe').isDisabled());
    await check.check();
    await text('secondary (override)').waitFor();
    await text('Review recipe').click();
    await text('Save recipe').click();
    await text('Edit recipe').click();
    await text('secondary (override)').waitFor();
    await text('Customize connections').click();
    assert.equal(await decisions.inputValue(), 'secondary');
    await decisions.selectOption('');
    await text('Remove secondary').click();
    await page.getByText('primary (default)', { exact: true }).nth(1).waitFor();
    await page.setViewportSize({ width: 390, height: 844 });
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    assert.deepEqual(errors, []);
    console.log('Connection editing, stale assignment, save, reopen, reset and mobile layout passed.');
  } finally {
    await browser.close();
  }
})();

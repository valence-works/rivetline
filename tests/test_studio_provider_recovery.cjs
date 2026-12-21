// Run through test_studio_provider_recovery.py to create the synthetic upload source.
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

(async () => {
  const origin = process.argv[2];
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  const page = await browser.newPage({ viewport: { width: 1113, height: 900 } });
  page.setDefaultTimeout(18000);
  const button = name => page.getByRole('button', { name, exact: true });
  const source = () => page.getByLabel('Package source').selectOption({ label: 'Provider recovery' });
  const include = name => page.getByLabel('Include Orders.' + name);
  try {
    await page.goto(origin + '/#/explore/features');
    await button('Add packages').click();
    await source();
    await include('Request').check();
    await button('Resolve packages').click();
    await page.getByText(/Catalog check · /).click();
    await page.getByText(/No provider for StoreOrder/).waitFor();
    await button('Use reviewed packages').click();
    await page.locator('.feature-row input').first().check();
    await page.getByRole('button', { name: /Review selection/ }).click();
    await page.getByLabel('Capability name').fill('Take orders');
    await page.getByRole('alert').filter({ hasText: 'PlaceOrder → StoreOrder' }).waitFor();
    assert.ok(await button('Create capability').isDisabled());
    await button('Find package').click();
    await source();
    await button('Scan packages').click();
    await page.getByText('2 of 4 features').waitFor();
    const left = page.locator('.feed-feature').filter({ hasText: 'Orders.Left' });
    await left.locator('summary').click();
    await left.getByRole('button', { name: 'Review package' }).click();
    assert.ok(await include('Request').isChecked());
    assert.ok(await include('Left').isChecked());
    await include('Right').check();
    await button('Resolve packages').click();
    await page.getByText(/Both Orders.Left and Orders.Right provide StoreOrder/).waitFor();
    await include('Right').uncheck();
    await button('Resolve packages').click();
    await button('Use reviewed packages').click();
    await page.getByRole('button', { name: /Review selection/ }).click();
    await page.getByText('Plan validated', { exact: true }).waitFor();
    assert.equal(await page.getByLabel('Capability name').inputValue(), 'Take orders');
    const details = await page.locator('.host-impact').first().innerText();
    assert.match(details, /Required by PlaceOrder/);
    assert.doesNotMatch(details, /OptionalMetrics|Orders.Right/);
    console.log('Missing feature, explicit provider choice, duplicate rejection and recovery passed.');
  } catch (e) {
    console.error((await page.locator('#view').innerText()).slice(-800));
    throw e;
  } finally { await browser.close(); }
})().catch(e => { console.error(e); process.exitCode = 1; });

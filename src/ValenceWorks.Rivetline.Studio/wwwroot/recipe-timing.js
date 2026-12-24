// Fixed names only. Keep one measurement per milestone in this tab.
// A click timestamp includes any delay before the hashchange handler runs.
let activation;
let previous;
document.addEventListener('click', event => {
  const link = event.target.closest?.('a[href^="#/recipes/"]');
  activation = link && !event.defaultPrevented && !event.metaKey && !event.ctrlKey && !event.shiftKey && !event.altKey
    ? { hash: link.hash, start: event.timeStamp, list: location.hash === '#/recipes' || !location.hash } : null;
});

export function beginRoute() {
  previous?.();
  previous = null;
  const click = activation;
  activation = null;
  return click?.hash === location.hash ? click : null;
}

export function recipeTiming(operation, click) {
  const now = performance.now();
  const start = click && click.start >= 0 && click.start <= now ? click.start : now;
  const prefix = 'rivetline.' + operation + '.';
  const diagnostics = new URLSearchParams(location.search).get('timings') === '1';
  const stages = {};
  let finished = false;
  function record(stage, from = start) {
    if (finished) return;
    const end = performance.now();
    stages[stage] = Math.round(end - from);
    try {
      performance.clearMeasures(prefix + stage);
      performance.measure(prefix + stage, { start: from, end });
    } catch { /* Older browsers can still open recipes. */ }
  }
  function finish(outcome) {
    if (finished) return;
    record(outcome);
    finished = true;
    if (diagnostics) console.info('RecipeTiming ' + JSON.stringify({ operation, ...stages }));
  }
  previous = () => finish('abandoned');
  record('route');
  return { record, finish };
}

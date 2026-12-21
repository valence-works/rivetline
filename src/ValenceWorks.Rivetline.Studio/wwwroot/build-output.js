const messages = {
  Queued: 'Build queued',
  Preparing: 'Preparing the workspace and staging packages',
  Dispatching: 'Requesting an Azure worker',
  WorkerReserved: 'Using the worker requested during review',
  WaitingForWorker: 'Waiting for the Azure worker to start',
  WorkerStarted: 'Azure worker started',
  Inputs: 'Preparing recipe inputs',
  PackageResolution: 'Verifying baked packages',
  BaseResolution: 'Checking the pinned base image',
  StartingBuilder: 'Starting Buildx',
  Assembly: 'Assembling the image with Buildx',
  ArtifactVerification: 'Verifying the OCI archive',
  WorkerRejected: 'Azure could not run the worker task',
  WorkerExited: 'Azure worker exited',
  Collecting: 'Collecting the image and receipt',
  Verified: 'Receipt committed',
  Failed: 'Build failed',
  Interrupted: 'Build interrupted'
};

export function buildPhase(build) {
  if (build.status === 'Verified') return messages.Verified;
  if (build.status !== 'Running') return null;
  return messages[build.output?.at(-1)?.step] ?? messages[build.phase];
}

function entries(build) {
  if (build.output?.length) return build.output;
  // Older records retain only their creation time and last state.
  const lines = [{ at: build.createdAt, step: 'Queued' }];
  if (build.status !== 'Queued') lines.push({
    step: build.status === 'Running' ? build.phase : build.status,
    target: build.target, exitCode: build.failure?.processExitCode
  });
  return lines;
}

export function buildOutput({ node, button, view }, build) {
  const previous = view.querySelector('.build-output');
  const same = previous?.dataset.id === build.id;
  const oldLog = previous?.querySelector('[role="log"]');
  const failed = ['Failed', 'Interrupted'].includes(build.status);
  const open = same ? previous.open || (failed && previous.hasAttribute('data-live')) : failed;
  const follow = !open || !oldLog || oldLog.scrollHeight - oldLog.scrollTop - oldLog.clientHeight < 6;
  const offset = oldLog?.scrollTop ?? 0;
  const focused = same && previous.contains(document.activeElement) ? document.activeElement.tagName : null;
  const live = ['Queued', 'Running'].includes(build.status);
  const lines = entries(build);
  const log = node('div', { class: 'build-log', role: 'log', 'aria-label': 'Build output', tabindex: '0' });
  const text = [];
  for (const { at, step, target, exitCode } of lines) {
    const time = at ? new Date(at).toLocaleTimeString([], { hourCycle: 'h23' }) : '—';
    const action = step === 'Inputs' && target ? 'Checking target inputs' : messages[step];
    const message = [action ?? 'Build in progress', target, step === 'Failed' ? build.failure?.category : null,
      Number.isInteger(exitCode) ? 'Exit code ' + exitCode : null].filter(Boolean).join(' · ');
    text.push(time + '  ' + message);
    log.append(node('div', { class: 'build-line', 'data-step': step },
      node('time', { datetime: at, title: at ? new Date(at).toLocaleString() : 'Time unavailable' }, time),
      node('span', {}, message)));
  }
  const copy = button('Copy output', async () => {
    try {
      await navigator.clipboard.writeText(text.join('\n'));
      copy.textContent = 'Copied';
    } catch {
      copy.textContent = 'Select and copy the text below';
    }
    setTimeout(() => { copy.textContent = 'Copy output'; }, 2500);
  }, 'text-action');
  const details = node('details', { class: 'build-output', 'data-id': build.id, 'data-live': live, open },
    node('summary', {}, 'Build output', node('span', { class: 'output-count' },
      live ? 'Live' : lines.length + (lines.length === 1 ? ' event' : ' events'))),
    node('div', { class: 'output-tools' }, node('span', {}, !build.output?.length && build.status !== 'Queued'
      ? 'Only the last status is available for this build.' : 'Local time'), copy),
    log);
  details.addEventListener('toggle', () => {
    if (details.open && follow) log.scrollTop = log.scrollHeight;
  });
  // Status changes redraw the page. Preserve the reader's position and keyboard focus.
  return { details, restore() {
    if (open) log.scrollTop = follow ? log.scrollHeight : offset;
    if (focused) (focused === 'BUTTON' ? copy : focused === 'DIV' ? log : details.querySelector('summary')).focus({ preventScroll: true });
  } };
}

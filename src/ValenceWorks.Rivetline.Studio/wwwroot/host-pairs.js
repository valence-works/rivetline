export async function hostPairsPage(ui, current) {
  const { node, p, button, panel, definitions, view, api, heading, link, primaryLink, navigate } = ui;
  const pairs = await api('/host-pairs');
  if (!current()) return;

  view.replaceChildren(...[heading('Host pairs', 'Register the two pinned hosts you want to review and build together.'),
    ...pairs.map(pair => {
      const error = node('p', { class: 'form-error', role: 'alert' });
      const open = '#/recipes/new?pair=' + encodeURIComponent(pair.id);
      const register = button('Register host pair', async () => {
        register.disabled = true;
        error.textContent = '';
        try {
          await api('/host-pairs', { id: pair.id, fingerprint: pair.fingerprint });
          await navigate(open, 'Host pair registered. Choose the capabilities for your application.');
        } catch (failure) {
          error.textContent = failure.message;
          register.disabled = false;
        }
      }, 'primary');
      return panel(pair.name,
        definitions([
          ['Backend', node('code', {}, pair.backend)],
          ['Studio', node('code', {}, pair.studio)],
          ['Target platform', pair.platform],
          ['Foundation revision', node('code', {}, pair.revision)]
        ]),
        node('div', { class: 'actions action-foot' },
          pair.registered ? primaryLink('Create recipe', open) : register,
          pair.registered ? link('Inspect Core', '#/inspect/core?pair=' + encodeURIComponent(pair.id), 'button') : null),
        error);
    }),
    pairs.length ? null : panel('No mounted host pairs',
      p('Stage a reviewed pair on the worker to make it available for registration.'))].filter(Boolean));
}

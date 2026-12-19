import { startingPoints } from './journey.js';

const kind = key => ({ preset: 'Preset', pair: 'Host pair', base: 'Base image', sample: 'Sample' })[key.split(':')[0]];
const title = row => row.choice.name ?? row.source.name;

export async function templatesPage(ui, params, current) {
  const { api, task, heading, button, link, p, node, view, label, notice, showError } = ui;
  let editor = await api('/recipe-templates/manage');
  if (!current()) return;
  const choices = () => editor.rows.map(row => ({ ...row.choice }));
  const remaining = () => editor.sources.filter(s => !editor.rows.some(r => r.choice.key === s.key));
  let saving = false;

  async function save(items, message, manual = editor.allowManualComposition, focus) {
    if (saving) return;
    saving = true;
    view.inert = true;
    try {
      editor = await api('/recipe-templates/manage', {
        revision: editor.revision, preferences: { items, allowManualComposition: manual }
      });
      if (current()) {
        render();
        notice(message);
      }
    } finally {
      saving = false;
      view.inert = false;
      if (current() && focus) {
        const control = Array.from(view.querySelectorAll('[aria-label]')).find(b => b.getAttribute('aria-label') === focus);
        (control?.disabled ? control.closest('.order-controls')?.querySelector('button:enabled') : control)?.focus();
      }
    }
  }

  function edit(row, initial) {
    const sources = row ? [row.source] : remaining();
    if (!sources.length) return;
    const source = node('select', { disabled: !!row }, sources.map(s => new Option(kind(s.key) + ' · ' + s.name, s.key)));
    if (initial) source.value = initial;
    const name = node('input', { required: true, maxlength: 90 });
    const description = node('input', { maxlength: 320 });
    const recommend = node('input', { type: 'checkbox', checked: !!row?.choice.recommended, disabled: !!row && !row.source.available });
    const selected = () => sources.find(s => s.key === source.value);
    const fill = () => {
      name.value = row?.choice.name ?? selected().name;
      description.value = row?.choice.description ?? selected().description;
    };
    source.onchange = fill;
    fill();
    const contents = [label('Start from', source), label('Template name', name), label('Description', description),
      node('label', { class: 'check' }, recommend, 'Recommend and preselect this template')];
    if (row?.custom) contents.push(button('Remove template', () => {
      task('Remove template?', [p('“' + title(row) + '” will disappear from Create recipe. Its inputs and existing recipes will stay in this workspace.')],
        'Remove template', () => save(choices().filter(c => c.key !== row.choice.key), 'Template removed.'));
    }, 'text-action danger'));
    task(row ? 'Edit template' : 'Add template', contents, row ? 'Save changes' : 'Add template', () => {
      const items = choices();
      const choice = row ? items.find(c => c.key === row.choice.key) : { key: source.value };
      if (!row) items.push(choice);
      choice.name = name.value.trim() === selected().name ? null : name.value.trim();
      choice.description = description.value.trim() === selected().description ? null : description.value.trim();
      if (recommend.checked) items.forEach(item => item.recommended = false);
      choice.recommended = recommend.checked;
      choice.hidden = !!row?.choice.hidden && !choice.recommended && !initial;
      return save(items, row ? 'Template updated.' : 'Template added.');
    });
  }

  function render() {
    const rows = editor.rows;
    const count = rows.filter(r => r.source.available && !r.choice.hidden).length;
    const list = node('ol', { class: 'template-list', 'aria-label': 'Template order' });
    rows.forEach((row, i) => {
      const { choice, source } = row;
      const name = title(row);
      const type = choice.key === 'sample:hello' ? 'Built-in sample' : kind(choice.key);
      const detail = name === source.name ? type + ' · ' + source.targets.length +
        (source.targets.length === 1 ? ' image' : ' images') : type + ' · ' + source.name;
      function move(delta) {
        const action = 'Move ' + name + (delta < 0 ? ' up' : ' down');
        const control = button(delta < 0 ? '↑' : '↓', () => {
          const order = choices();
          order.splice(i + delta, 0, ...order.splice(i, 1));
          save(order, 'Template order saved.', undefined, action).catch(showError);
        }, 'move-template');
        control.setAttribute('aria-label', action);
        control.title = action;
        control.disabled = !rows[i + delta];
        return control;
      }
      const show = node('input', { type: 'checkbox', role: 'switch', checked: !choice.hidden, 'aria-label': 'Show ' + name });
      show.onchange = () => {
        const items = choices();
        items[i].hidden = !show.checked;
        if (!show.checked) items[i].recommended = false;
        save(items, show.checked ? 'Template shown.' : 'Template hidden.', undefined, 'Show ' + name).catch(error => {
          show.checked = !choice.hidden;
          showError(error);
        });
      };
      const modify = button('Edit', () => edit(row));
      modify.setAttribute('aria-label', 'Edit ' + name);
      list.append(node('li', { class: 'template-row' },
        node('div', { class: 'template-info' }, node('div', { class: 'pills' }, node('strong', {}, name),
          choice.recommended ? node('span', { class: 'status active' }, 'Recommended') : null,
          !source.available ? node('span', { class: 'status' }, 'Unavailable') : null),
        p(detail, 'hint'),
        !source.available ? p('Restore or reconnect the original inputs to show this template.', 'hint') : null),
        node('div', { class: 'template-controls' }, node('div', { class: 'order-controls' }, move(-1), move(1)),
          node('label', { class: 'visibility' }, show, choice.hidden ? 'Hidden' : 'Shown'), modify)));
    });

    const manual = node('input', { type: 'checkbox', checked: editor.allowManualComposition, disabled: !editor.canEnableManual });
    manual.onchange = () => save(choices(), 'Creation settings saved.', manual.checked).catch(error => {
      manual.checked = editor.allowManualComposition;
      showError(error);
    });
    const add = editor.canAdd ? button('Add template', () => edit(), 'primary') : null;
    if (add) add.disabled = !remaining().length;
    view.replaceChildren(node('div', { class: 'template-admin' },
      heading('Recipe templates', 'Choose what people see when they create a recipe in this workspace.',
        [link('Preview', '#/templates/preview', 'button'), add]),
      node('section', { class: 'panel' },
        node('div', { class: 'template-summary' }, node('h2', {}, 'Starting points'), p(count + ' visible', 'hint')),
        rows.length ? list : p('No templates yet. Add a starting point from an available base image or preset.', 'hint'),
        editor.canAdd && add.disabled ? p('All available inputs are in the list. Register another base image or save a preset to add more.', 'hint') : null,
        !editor.canAdd ? p('The application host controls which templates are available.', 'hint') : null),
      node('section', { class: 'panel' }, node('label', { class: 'check' }, manual, 'Allow starting from scratch'),
        p(editor.canEnableManual ? 'Offer a link to choose a base image and packages without using a template.'
          : 'The application host requires a template.', 'hint'))));
  }
  render();
  const key = params.get('add');
  if (key) {
    history.replaceState(null, '', '#/templates');
    const row = editor.rows.find(r => r.choice.key === key);
    if (row || remaining().some(s => s.key === key)) edit(row, key);
    else notice('This starting point is unavailable.', true);
  }
}

export async function previewTemplates(ui, current) {
  const catalog = await ui.api('/recipe-templates');
  if (current()) startingPoints(ui, { catalog, preview: true });
}

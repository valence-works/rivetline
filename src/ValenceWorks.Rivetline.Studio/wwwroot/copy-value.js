export function copyValue({ node, button }, text, title) {
  const code = node('code', {}, text);
  const result = node('span', { role: 'status', class: 'hint' });
  const copy = button(title, async () => {
    try {
      await navigator.clipboard.writeText(text);
      result.textContent = 'Copied';
    } catch {
      const range = document.createRange();
      range.selectNodeContents(code);
      const selection = window.getSelection();
      selection.removeAllRanges();
      selection.addRange(range);
      result.textContent = 'Selected for manual copying';
    }
    setTimeout(() => { result.textContent = ''; }, 2500);
  }, 'text-action');
  return node('div', { class: 'copy-value' }, code, copy, result);
}

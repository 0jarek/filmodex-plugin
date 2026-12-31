// Dodanie repozytorium i instalacja pluginu na stronie Jellyfina, krok po kroku jak w instrukcji.
import { start, sleep } from './przegladarka.mjs';
const [base, cdp, outDir, repo, lang, version] = process.argv.slice(2);
const { open, login, has } = await start(base, cdp, outDir);
const w = await open({ mobile: false, lang });
// Napisy, których używają instrukcje.
const T = lang === 'pl'
  ? { manage: 'Zarządzaj repozytoriami', add: 'Nowe repozytorium', save: 'Dodaj', available: 'Dostępne', installed: 'Zainstalowano', install: 'Instalacja', uninstall: 'Odinstaluj', restart: 'Ponowne uruchomienie' }
  : { manage: 'Manage Repositories', add: 'New Repository', save: 'Add', available: 'Available', installed: 'Installed', install: 'Install', uninstall: 'Uninstall', restart: 'Restart' };
/** Widoczny przycisk albo odnośnik o dokładnie takim napisie. W oknie dialogowym, jeśli jest otwarte. */
const find = text => `[...(document.querySelector('[role=dialog]') ?? document).querySelectorAll('button, a, [role=button]')].find(e => e.offsetParent && e.innerText.trim() === ${JSON.stringify(text)})`;
const press = async text => { await w.until(text, `!!${find(text)}`); await w.js(`${find(text)}.click()`); await sleep(1500); };
await login(w, 'admin', 'admin-test');
// Język wybrany w ustawieniach wyświetlania tego konta.
await w.js(`localStorage.setItem(ApiClient.getCurrentUserId() + '-language', '${lang === 'pl' ? 'pl' : 'en-us'}')`); await w.send('Page.reload'); await sleep(3000);
await w.go('/web/#/dashboard/plugins');
await press(T.manage);
await press(T.add);
await w.until('okno nowego repozytorium', `document.querySelectorAll('[role=dialog] input').length >= 2`); await w.shot('katalog-repozytorium');
await w.js(`(() => { const set = (e, v) => { Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(e, v); e.dispatchEvent(new Event('input', { bubbles: true })); };
  const [name, url] = document.querySelectorAll('[role=dialog] input'); set(name, 'Filmodex'); set(url, ${JSON.stringify(repo)}); })()`);
await press(T.save);
await w.until('repozytorium na liście', has(repo)); await w.shot('katalog-repozytoria');
await w.go('/web/#/dashboard/plugins');
await press(version ? T.installed : T.available);
await w.until('plugin na liście', has('Filmodex')); await w.shot('katalog-dostepne');
await w.js(`[...document.querySelectorAll('a, button')].find(e => /Filmodex/.test(e.innerText + (e.getAttribute('aria-label') ?? '') + (e.getAttribute('href') ?? ''))).click()`);
await w.until('strona pluginu', `${has('Filmodex')} && !!(${find(version ? T.uninstall : T.install)})`); await sleep(3000); await w.shot('katalog-plugin');
console.log('  przyciski:', await w.js(`[...document.querySelectorAll('button')].filter(e => e.offsetParent && e.innerText.trim()).map(e => e.innerText.trim()).join(' | ')`));
if (version) {
  // Przy starszej, już zainstalowanej wersji przycisk jest dopiero w historii wydań.
  await w.js(`[...document.querySelectorAll('button')].find(e => e.innerText.startsWith('${version}')).click()`); await sleep(1500);
}
await press(T.install); await w.shot('katalog-ostrzezenie');
console.log('  okno:', (await w.js(`document.querySelector('[role=dialog]')?.innerText ?? ''`)).replace(/\s+/g, ' '));
await press(T.install);
await w.until('plugin zainstalowany', `!!document.querySelector('.MuiAlert-colorSuccess, .MuiAlert-standardSuccess')`, 60000); await w.shot('katalog-gotowe');
await w.go('/web/#/dashboard'); await sleep(4000); await w.shot('katalog-kokpit');
console.log('  kokpit:', await w.js(`[...document.querySelectorAll('button')].filter(e => e.offsetParent && e.innerText.trim()).map(e => e.innerText.trim()).join(' | ')`));
await press(T.restart); await w.shot('katalog-restart');
console.log('  okno:', (await w.js(`document.querySelector('[role=dialog]')?.innerText ?? ''`)).replace(/\s+/g, ' '));
await press(T.restart);
console.log('KATALOG OK'); process.exit(0);

// Co strona ustawień mówi o ostatnim porównaniu z portalem, po polsku i angielsku.
import { start } from './przegladarka.mjs';
const [base, cdp, outDir, stage] = process.argv.slice(2);
const { open, login, has, click, finish } = await start(base, cdp, outDir);
const texts = {
  zgodne: ['(zgodne)', '(matches)'],
  roznice: ['(wysłane różnice: 2)', '(differences sent: 2)'],
  niepelne: ['(niepełne, bo części plików lub folderów nie dało się odczytać; wysłane różnice: 0)', '(incomplete, because some files or folders could not be read; differences sent: 0)']
}[stage];
const w = await open({ mobile: false });
await login(w, 'admin', 'admin-test');
await w.go('/web/#/configurationpage?name=Filmodex');
await w.until('po polsku', `${has('Ostatnie porównanie z portalem')} && ${has(texts[0])} && ${has('Zastąpi ona obecną listę tego serwera w portalu.')}`);
await w.shot('sumy-' + stage);
await w.js(click('fxLang'));
await w.until('po angielsku', `${has('Last comparison with the portal')} && ${has(texts[1])} && ${has('It replaces the present list of this server in the portal.')}`);
finish();
console.log('SUMY OK'); process.exit(0);

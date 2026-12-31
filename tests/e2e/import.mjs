// Co strona ustawień mówi o pierwszym imporcie, po polsku i angielsku.
import { start } from './przegladarka.mjs';
const [base, cdp, outDir, stage] = process.argv.slice(2);
const { open, login, has, click, finish } = await start(base, cdp, outDir);
const partly = stage === 'niepelny', running = stage === 'trwa', w = await open({ mobile: false });
await login(w, 'admin', 'admin-test');
await w.go('/web/#/configurationpage?name=Filmodex');
await w.until('po polsku', partly ? `${has('Portal przyjął dane, które udało się odczytać: ')} && ${has('co najmniej jeden folder jest pusty lub nieczytelny')}` : running ? `${has('Trwa pierwszy import. Portal ma wszystkie pozycje i zbiera okładki. Wysłano okładek: 3.')} && ${has('gdy portal potwierdzi, że przyjął wszystko')}` : `${has('Portal przyjął wszystkie dane: ')} && !${has('Trwa pierwszy import')}`);
await w.shot('import-' + stage);
await w.js(click('fxLang'));
await w.until('po angielsku', partly ? has('The portal received the data that could be read: ') : running ? has('The first import is in progress.') : has('The portal received all data: '));
finish();
console.log('IMPORT OK'); process.exit(0);

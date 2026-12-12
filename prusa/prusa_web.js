// Panel sterowania drukarki - strona WWW (12.12.2026). Serwuje ja serwer WS (PrusaWeb, port 7804, /prusa.js);
// wczytuje ja panel.js na stronie panelu (192.168.0.234) i wstawia sie pod "UPS panel sterowania". To samo, co karta
// kafelka "Prusa — wydruk" na panelu. Dane: prusa-wifi na Netgearze przez serwer WS (/api/prusa/*): stan co 3 s (z konsola,
// gdy sekcja otwarta), historia temperatur co 10 s, moc gniazdka drukarki co 20 s.
(() => {
  if (document.getElementById('prusa-box')) return;
  // The printer plug's name (tuya.txt: prusa_gniazdko), put in by the server (PrusaWeb); kept out of the public code (12.12).
  const PLUG_RAW = "%GNIAZDKO%", PLUG = PLUG_RAW.startsWith('%') ? 'Drukarka 3D' : PLUG_RAW;   // not put in: a generic name
  const PLUG_H = PLUG.replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
  const me = document.currentScript;
  const base = me && me.src ? new URL(me.src).origin : '';
  const css = `
#prusa-box{margin:0 0 14px}
#prusa-box .pr-stat{padding:10px 12px;border-radius:8px;background:#1c1c1c;font-size:13px;line-height:1.6;margin-bottom:8px}
#prusa-box .pr-stat .thin{height:6px;border-radius:3px;background:#2a2a2a;overflow:hidden;margin-top:6px}
#prusa-box .pr-stat .thin>i{display:block;height:100%;background:#006eb4}
#prusa-box .dot{display:inline-block;width:8px;height:8px;border-radius:50%;margin-right:6px}
#prusa-box details>summary{display:block;padding:12px;border-radius:8px;background:#2a2a2a;color:#eee;font-weight:600;text-align:center;cursor:pointer;list-style:none}
#prusa-box details>summary::-webkit-details-marker{display:none}
#prusa-box details[open]>summary{margin-bottom:6px}
#prusa-box h3{font-size:14px;margin:20px 0 6px;color:#ddd}
#prusa-box table{width:100%;border-collapse:collapse;font-size:13px}
#prusa-box td{padding:3px 4px;vertical-align:top}
#prusa-box td:first-child{color:#888;white-space:nowrap;width:1%}
#prusa-box .v{color:#eee;font-variant-numeric:tabular-nums;word-break:break-word}
#prusa-box button{width:100%;padding:10px;border-radius:8px;border:0;background:#f5c518;color:#111;font-size:15px;font-weight:600;
  margin-top:4px;box-sizing:border-box;cursor:pointer}
#prusa-box button.danger{background:#772222;color:#eee}
#prusa-box button.armed{background:#c62828;color:#fff}
#prusa-box button.lit{background:#28964a;color:#fff}
#prusa-box button:disabled{opacity:.45;cursor:default}
#prusa-box .press,#prusa-box button.press{background:#0078d7 !important;color:#fff !important}
#prusa-box .two{display:grid;grid-template-columns:1fr 1fr;gap:8px}
#prusa-box .three{display:grid;grid-template-columns:1fr 1fr 1fr;gap:8px}
#prusa-box .three+.three{margin-top:8px}
#prusa-box .note{color:#888;font-size:12px;margin-top:6px;line-height:1.5}
#prusa-box .msg{font-size:13px;color:#f5c518;position:sticky;bottom:0;background:var(--pr-bg,#111);padding:0;z-index:2}
#prusa-box .msg:not(:empty){padding:8px 0}
#prusa-box .pbar{position:relative;height:26px;border-radius:6px;background:#1c1c1c;overflow:hidden;margin:8px 0}
#prusa-box .pbar>i{position:absolute;left:0;top:0;bottom:0;background:#006eb4}
#prusa-box .pbar>span{position:relative;display:block;text-align:center;line-height:26px;font-weight:600;color:#fff;font-size:14px}
#prusa-box canvas{width:100%;height:150px;display:block;background:#1c1c1c;border-radius:8px;margin-top:4px}
#prusa-box .seg{display:grid;grid-template-columns:repeat(3,1fr);gap:6px;position:sticky;top:0;z-index:2;padding:6px 0;background:var(--pr-bg,#111)}
#prusa-box .seg button{margin:0;padding:9px 4px;background:#2a2a2a;color:#eee}
#prusa-box .seg button.on{background:#f5c518;color:#111}
#prusa-box .ct{font-size:13px;color:#ccc;margin:14px 0 0;font-weight:600}
#prusa-box .ct .u{color:#888;font-weight:400}
#prusa-box .sdw{position:relative}
#prusa-box .sd{max-height:420px;overflow-y:auto;scrollbar-width:none;background:#1c1c1c;border-radius:8px;padding:4px}
#prusa-box .sd::-webkit-scrollbar{display:none}
#prusa-box .sdw.sc .sd{padding-right:26px}
#prusa-box .sbar{display:none;position:absolute;top:6px;bottom:6px;right:5px;width:14px;border-radius:7px;background:#282c34;touch-action:none;cursor:pointer}
#prusa-box .sdw.sc .sbar{display:block}
#prusa-box .sbar i{position:absolute;left:0;right:0;border-radius:7px;background:#969ca6}
#prusa-box .sd .f{padding:7px 9px;border-radius:6px;margin:3px 0;background:#262626;cursor:pointer;
  -webkit-user-select:none;user-select:none;-webkit-touch-callout:none}
#prusa-box .sd .f .n{font-weight:600;color:#eee;font-size:14px;word-break:break-all}
#prusa-box .sd .f .i{font-size:12px;color:#888;margin-top:1px}
#prusa-box .sd .f .i b{color:#ffcd5a;font-weight:400}
#prusa-box .sd .f.off{cursor:default}
#prusa-box .sd .f.off .n{color:#999}
#prusa-box .sd .f.armed{background:#c62828}
#prusa-box .sd .f.armed .i,#prusa-box .sd .f.armed .i b{color:#fff}
#prusa-box pre{background:#1c1c1c;border-radius:8px;padding:8px;font-size:12px;line-height:1.45;max-height:320px;overflow:auto;white-space:pre-wrap;
  word-break:break-all;margin:4px 0;color:#ccc}
#prusa-box pre .s{color:#96bee6}#prusa-box pre .e{color:#f85149}#prusa-box pre .w{color:#ffcd5a}
#prusa-box .big{font-size:26px;font-weight:700;margin:2px 0 0}`;
  const stl = document.createElement('style');
  stl.textContent = css;
  document.head.appendChild(stl);

  // pod sekcja UPS-a; gdy ups.js wczyta sie pozniej, sam wstawi sie nad nami (zaraz za linkiem podgladu ekranu)
  const box = document.createElement('div');
  box.id = 'prusa-box';
  const ups = document.getElementById('ups-box');
  const anchor = document.querySelector('a[href="/api/screen.bmp"]');
  if (ups) ups.insertAdjacentElement('afterend', box);
  else if (anchor) anchor.insertAdjacentElement('afterend', box);
  else if (document.getElementById('serwer')) document.getElementById('serwer').insertAdjacentElement('beforebegin', box);
  else document.body.appendChild(box);

  box.innerHTML = `
<div class=pr-stat id=pr-stat>${PLUG_H}: wczytuję…</div>
<details id=pr-det><summary>${PLUG_H} panel sterowania</summary>
  <div class=big id=pr-big></div><div class=note id=pr-bigsub style="margin-top:0"></div>
  <div class=pbar id=pr-bar><i></i><span></span></div>
  <table id=pr-read></table>
  <div id=pr-conn></div>
  <h3 id=pr-ph>Wydruk</h3>
  <table id=pr-print></table>
  <div class=two id=pr-pbtn><button data-k=pauza>Pauza</button><button data-k=anuluj class=danger data-ask="Tego nie da się wznowić.">Anuluj wydruk</button></div>
  <div class=note id=pr-pnote></div>
  <h3>Sterowanie</h3>
  <div class=note style="margin-top:0">Grzanie (dysza / stół °C)</div>
  <div class=three><button data-k=pla></button><button data-k=pet></button><button data-k=flex></button></div>
  <div class=three><button data-k=asa></button><button data-k=abs></button><button data-k=zimno>Wyłącz grzanie</button></div>
  <div class=note>Ruch i połączenie</div>
  <div class=three><button data-k=g28>Bazowanie</button><button data-k=m84>Silniki wył.</button><button data-k=rozlacz>Rozłącz</button></div>
  <div class=note id=pr-cnote></div>
  <h3>Karta SD</h3>
  <div class=note id=pr-sdnote style="margin-top:0;margin-bottom:6px"></div>
  <div class=sdw id=pr-sdw><div class=sd id=pr-sd></div><div class=sbar id=pr-sbar><i></i></div></div>
  <h3>Wykresy</h3>
  <div class=seg id=pr-rng><button data-r=0>sesja</button><button data-r=1>wydruk</button><button data-r=2>24 h</button></div>
  <div class=note id=pr-span style="margin-top:2px"></div>
  <div class=ct>Dysza <span class=u>(°C · przerywana: zadana)</span></div><canvas data-ch=0></canvas><div class=note data-cn=0></div>
  <div class=ct>Stół <span class=u>(°C · przerywana: zadana)</span></div><canvas data-ch=1></canvas><div class=note data-cn=1></div>
  <div class=ct>Moc pobierana <span class=u>(W · gniazdko „${PLUG_H}”)</span></div><canvas data-ch=2></canvas><div class=note data-cn=2></div>
  <h3>Konsola</h3>
  <pre id=pr-cons></pre>
  <div class=note>Dane: program prusa-wifi na routerze Netgear (most, port 8080) przez serwer WS. Pliki wysyłasz z PrusaSlicera: „Wyślij do drukarki” (drukarka „prusa-wifi”).
  Czerwone przyciski i druk z karty trzeba kliknąć dwa razy.</div>
  <div class=msg id=pr-msg></div>
</details>`;

  const $ = id => document.getElementById(id);
  const esc = s => String(s ?? '').replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
  const num = (v, d = 0) => v == null || isNaN(v) ? '–' : Number(v).toFixed(d).replace('.', ',');
  const pad = n => String(n).padStart(2, '0');
  const now = () => Date.now() / 1000;
  const hm = d => pad(d.getHours()) + ':' + pad(d.getMinutes());
  function dur(s) {
    s = Math.max(0, Math.round(s || 0));
    if (s < 90) return s + ' s';
    if (s < 3600) return Math.round(s / 60) + ' min';
    let h = Math.floor(s / 3600), m = Math.round((s - h * 3600) / 60);
    if (m === 60) { h++; m = 0; }
    return m ? `${h} h ${m} min` : `${h} h`;
  }
  function when(t) {
    const d = new Date(t * 1000), td = new Date(), y = new Date(td - 86400000);
    if (d.toDateString() === td.toDateString()) return hm(d);
    if (d.toDateString() === y.toDateString()) return 'wczoraj ' + hm(d);
    return d.getDate() + '.' + pad(d.getMonth() + 1) + ' ' + hm(d);
  }
  function sdWhen(d) {
    const td = new Date(), y = new Date(td - 86400000);
    if (d.toDateString() === td.toDateString()) return 'dziś ' + hm(d);
    if (d.toDateString() === y.toDateString()) return 'wczoraj ' + hm(d);
    return pad(d.getDate()) + '.' + pad(d.getMonth() + 1) + (d.getFullYear() !== td.getFullYear() ? '.' + d.getFullYear() : '') + ' ' + hm(d);
  }
  const size = b => b < 1048576 ? num(Math.max(1, Math.round(b / 1024))) + ' kB' : num(b / 1048576, 1) + ' MB';
  const temp = t => num(Math.round(t));
  const pliki = n => n === 1 ? '1 plik' : n % 10 >= 2 && n % 10 <= 4 && !(n % 100 >= 12 && n % 100 <= 14) ? n + ' pliki' : n + ' plików';

  // ---- stan prusa-wifi (te same reguly co karta na panelu, PowerScreen.Prusa.cs)
  let S = null, okAt = 0, err = '', M = null, hist = [], histState = 0, msgTimer = 0;
  const dead = () => !S || now() - okAt > 15;
  const st = () => (S && S.stan) || {};
  const pol = () => st().polaczenie || '';
  const D = () => st().druk || null;
  const Z = () => st().zapis || null;
  const dstan = () => (D() || {}).stan || '';
  const active = () => ['drukuje', 'pauza', 'anulowanie'].includes(dstan());
  const copying = () => (Z() || {}).stan === 'zapis';
  const ready = () => !dead() && pol() === 'gotowa';
  const tempOk = () => ready() && (st().teraz || 0) - (st().temp_czas || 0) < 15;
  const T = k => +((st().temp || {})[k] || 0);
  const tempPair = (k, kc) => T(kc) > 0 && Math.abs(T(k) - T(kc)) > 2 ? `${temp(T(k))}/${temp(T(kc))}°` : `${temp(T(k))}°`;
  const tempRow = (k, kc) => !tempOk() ? null : T(kc) > 0 && Math.abs(T(k) - T(kc)) > 2 ? `${temp(T(k))} → ${temp(T(kc))} °C` : `${temp(T(k))} °C`;
  // ile zostalo (w minutach) i o ktorej koniec: z drukarki (M73 - szacunek PrusaSlicera w pliku), a bez niego z dotychczasowego
  // postepu ("≈", po 2 min i 1 %); null, gdy jeszcze nie wiadomo
  function leftMin(d) {
    if (!d) return null;
    if (d.pozostalo_min != null && d.pozostalo_min >= 0) return { min: d.pozostalo_min, est: false };
    const p = d.procent || 0, s = d.czas_s || 0;
    return p >= 1 && p < 100 && s >= 120 ? { min: s / 60 * (100 - p) / p, est: true } : null;
  }
  const leftText = l => (l.est ? '≈ ' : '') + Math.round(l.min) + ' min';
  function endText(l) {
    const t = new Date(Date.now() + l.min * 60000), td = new Date(), tm = new Date(td.getTime() + 86400000);
    return (l.est ? 'ok. ' : '') + (t.toDateString() === td.toDateString() ? hm(t) : t.toDateString() === tm.toDateString() ? 'jutro ' + hm(t)
      : pad(t.getDate()) + '.' + pad(t.getMonth() + 1) + ' ' + hm(t));
  }
  const left = d => { const l = leftMin(d); return l ? `${leftText(l)} · koniec ${endText(l)}` : null; };
  // nazwa do pokazania: dluga z karty (firmware drukarki daje najwyzej 52 znaki - dluzsza przychodzi ucieta: "…" przed
  // ".gcode"), nazwa 8.3 z ".gcode" zamiast ".GCO"; nazwa z PrusaSlicera (indeks prusa-wifi) jest cala
  function niceName(n) {
    n = n || '';
    if (!n || /\.b?gcode$/i.test(n)) return n;
    const cut = n.length >= 52;
    n = n.replace(/\.(gcod|gco|gc|g)?$/i, '').trimEnd();
    return n + (cut ? '…' : '') + '.gcode';
  }
  function printName(d) {
    const p = (d && d.plik) || '', n = p.replace(/^\//, '');
    const f = sdFiles().find(x => x.name.toLowerCase() === n.toLowerCase());
    if (f) return f.title;
    return d && d.zrodlo === 'sd' && /^[^.\s]{1,8}\.[A-Za-z]{1,3}$/.test(n) ? niceName(n) : p;
  }
  const drukWord = s => ({ drukuje: 'drukuje', pauza: 'pauza', anulowanie: 'anulowanie…', zakonczony: 'zakończony', anulowany: 'anulowany', blad: 'błąd' })[s] || s;
  const zapisWord = s => ({ gotowe: 'skopiowany na kartę', blad: 'kopia nieudana', przerwany: 'kopia przerwana' })[s] || s || '';
  const zrodlo = d => d && d.zrodlo === 'sd' ? 'z karty' : 'przez USB';
  function lastOne() {   // ostatni wydruk albo kopia, co bylo pozniej
    const d = D(), z = Z();
    if (!d || !z) return [d, z];
    return (z.start || 0) > (d.start || 0) ? [null, z] : [d, null];
  }
  function cmdOk(k) {
    if (dead()) return false;
    const s = dstan(), idle = ready() && !active() && !copying();
    switch (k) {
      case 'pauza': return ready() && s === 'drukuje';
      case 'wznow': return ready() && s === 'pauza';
      case 'anuluj': return ready() && (s === 'drukuje' || s === 'pauza' || copying());
      case 'rozlacz': return (pol() === 'gotowa' || pol() === 'czeka') && !active() && !copying();
      default: return idle;
    }
  }
  // Materialy (12.12: „pla pet flex 1 linia, asa abs wyłącz grzanie 2 linia”): menu „Rozgrzej” drukarki
  // (Prusa-Firmware 3.14.1), dysza / stol °C – to samo co na panelu WS (PowerScreen.Prusa.cs, PrHeats).
  const HEAT = { pla: ['PLA', 215, 60], pet: ['PET', 230, 85], flex: ['FLEX', 240, 50], asa: ['ASA', 260, 105], abs: ['ABS', 255, 100] };
  Object.keys(HEAT).forEach(k => { const b = box.querySelector(`button[data-k=${k}]`); if (b) b.textContent = `${HEAT[k][0]} ${HEAT[k][1]}/${HEAT[k][2]}`; });
  const heating = () => { const k = Object.keys(HEAT).find(lit); return k ? HEAT[k][0] : ''; };
  // zielony: grzanie pod material (zadane ustawione), "Wyłącz grzanie" gdy grzanie wylaczone, a dysza albo stol jeszcze cieple
  function lit(k) {
    if (!tempOk() || active()) return false;
    const dc = T('dysza_cel'), sc = T('stol_cel'), is = (a, b) => Math.abs(a - b) < 0.5;
    if (HEAT[k]) return is(dc, HEAT[k][1]) && is(sc, HEAT[k][2]);
    if (k === 'zimno') return dc < 0.5 && sc < 0.5 && (T('dysza') > 45 || T('stol') > 35);
    return false;
  }
  const leftButton = () => dead() ? null : pol() === 'rozlaczona' ? 'polacz' : pol() === 'czeka' && !active() && !copying() ? 'rozlacz' : null;

  function msg(t, bad) {
    const m = $('pr-msg');
    m.textContent = t;
    m.style.color = bad ? '#f85149' : '#f5c518';
    clearTimeout(msgTimer);
    msgTimer = setTimeout(() => { m.textContent = ''; }, 15000);
  }
  async function run(k, what, plik) {
    msg(what + '…');
    try {
      const body = { k };
      if (plik) body.plik = plik;
      const r = await fetch(base + '/api/prusa/polecenie', { method: 'POST', body: new URLSearchParams(body) });
      const j = await r.json();
      msg(j.ok ? 'zrobione: ' + what : 'nie udało się: ' + j.tekst, !j.ok);
    } catch { msg('nie udało się: serwer WS nie odpowiada (port 7804)', true); }
    setTimeout(stan, 500);
  }
  // klikniety przycisk na chwile niebieski (jak na panelu)
  function flash(el) {
    el.classList.add('press');
    clearTimeout(el._pt);
    el._pt = setTimeout(() => el.classList.remove('press'), 300);
  }
  // przycisk "do potwierdzenia": pierwszy klik uzbraja (czerwony, 6 s), drugi wykonuje
  function armed(b, label, ask) {
    if (b.classList.contains('armed')) { disarm(b); return true; }
    box.querySelectorAll('.armed').forEach(disarm);
    b.classList.add('armed');
    if (b.tagName === 'BUTTON') b.textContent = 'Kliknij ponownie: ' + label;
    msg(label + ': ' + ask + ' Kliknij ponownie, żeby wykonać.');
    clearTimeout(b._t);
    b._t = setTimeout(() => disarm(b), 6000);
    return false;
  }
  function disarm(b) {
    b.classList.remove('armed');
    if (b.dataset.label) b.textContent = b.dataset.label;
    if (b.dataset.sd) { armedSd = null; armedDel = false; }
  }

  // ---- naglowek (zawsze widoczny) i odczyty
  function showStatus() {
    const s = $('pr-stat'), d = D(), z = Z();
    let col = '#666', txt, pct = null, barCol = '#006eb4';
    if (dead()) { col = '#f85149'; txt = err || 'router nie odpowiada (prusa-wifi na Netgearze)'; }
    else if (active()) {
      const p = dstan() === 'pauza';
      col = p || !ready() ? '#f5c518' : '#3fb950';
      pct = d.procent || 0; barCol = p ? '#96781e' : '#006eb4';
      txt = `${p ? (d.pauza_drukarki ? 'pauza – drukarka czeka na jej panelu' : 'PAUZA') : dstan() === 'anulowanie' ? 'anulowanie…' : 'drukuje ' + zrodlo(d)} ${num(Math.floor(pct))} %`
        + (leftMin(d) ? ` · zostało ${leftText(leftMin(d))} · koniec ${endText(leftMin(d))}` : '') + (ready() ? '' : ' · brak połączenia, druk z karty trwa');
    } else if (copying()) {
      col = '#3fb950'; pct = z.procent || 0;
      txt = `kopiuje na kartę ${num(Math.floor(pct))} %` + (z.kb_na_s > 0 ? ` · ${num(z.kb_na_s, 1)} kB/s` : '') + (z.pozostalo_s > 0 ? ` · zostało ${dur(z.pozostalo_s)}` : '');
    } else {
      const p = pol();
      col = p === 'gotowa' ? '#3fb950' : p === 'brak' ? '#f85149' : '#666';
      txt = p === 'gotowa' ? `gotowa` + (tempOk() ? ` · dysza ${tempPair('dysza', 'dysza_cel')} · stół ${tempPair('stol', 'stol_cel')}` : '')
          + (heating() ? ' · grzeje pod ' + heating() : lit('zimno') ? ' · stygnie' : '')
        : p === 'czeka' ? 'wyłączona? (drukarka nie odpowiada)' : p === 'rozlaczona' ? 'nie połączona' : p === 'brak' ? 'niewpięta w USB routera' : p || '–';
    }
    s.innerHTML = `<span class=dot style="background:${col}"></span><b>${PLUG_H} panel sterowania</b>: ${esc(txt)}`
      + (pct != null ? `<div class=thin><i style="width:${Math.min(100, Math.max(0, pct))}%;background:${barCol}"></i></div>` : '');
  }
  const row = (l, v, c) => `<tr><td>${esc(l)}</td><td class=v${c ? ` style="color:${c}"` : ''}>${esc(v ?? '–')}</td></tr>`;
  function bar(pct, color, text) {
    const b = $('pr-bar');
    b.querySelector('i').style.width = Math.min(100, Math.max(0, pct)) + '%';
    b.querySelector('i').style.background = color;
    b.querySelector('span').textContent = text;
  }
  function showReadings() {
    const d = D(), z = Z(), p = pol();
    const power = !M ? null : M.online === false ? 'gniazdko offline' : M.w != null ? num(M.w, M.w < 100 ? 1 : 0) + ' W' : null;
    let big = '–', sub = '', bigCol = '#eee', rows = '';
    if (dead()) {
      big = '–'; bigCol = '#666';
      sub = 'prusa-wifi na routerze nie odpowiada – bez niego nie ma podglądu ani wysyłania z PrusaSlicera; wydruk z karty trwa dalej na drukarce';
      bar(0, '#444', '–');
      rows = row('moc', power, '#78c8ff');
    } else if (active()) {
      const s = dstan(), pct = d.procent || 0;
      big = num(Math.floor(pct)) + ' %'; bigCol = s === 'pauza' ? '#ffcd5a' : '#eee';
      sub = !ready() ? 'brak połączenia – druk z karty trwa' : s === 'pauza' ? (d.pauza_drukarki ? 'pauza – dokończ na panelu drukarki' : 'pauza') : s === 'anulowanie' ? 'anulowanie…' : 'drukuje ' + zrodlo(d);
      bar(pct, s === 'pauza' ? '#96781e' : '#006eb4', num(Math.floor(pct * 10) / 10, 1) + ' %');
      const lm = leftMin(d);
      rows = row('plik', printName(d), '#78c8ff') + row('trwa', dur(d.czas_s)) + row('zostało', lm ? leftText(lm) : null, '#ffcd5a')
        + row('koniec', lm ? endText(lm) : null, '#ffcd5a')
        + row('dysza', tempRow('dysza', 'dysza_cel')) + row('stół', tempRow('stol', 'stol_cel')) + row('moc', power, '#78c8ff')
        + row('źródło', d.zrodlo === 'sd' ? 'karta drukarki' : 'router (USB)');
    } else if (copying()) {
      const pct = z.procent || 0;
      big = num(Math.floor(pct)) + ' %';
      sub = z.drukuj_po ? 'kopiuje na kartę, potem drukuje' : 'kopiuje na kartę';
      bar(pct, '#006eb4', 'kopia ' + num(Math.floor(pct)) + ' %');
      rows = row('plik', z.plik, '#78c8ff') + row('na karcie', z.sd_nazwa ? niceName(z.sd_nazwa) : null) + row('prędkość', z.kb_na_s > 0 ? num(z.kb_na_s, 1) + ' kB/s' : null)
        + row('zostało', z.pozostalo_s > 0 ? dur(z.pozostalo_s) : null, '#ffcd5a')
        + row('dysza', tempRow('dysza', 'dysza_cel')) + row('stół', tempRow('stol', 'stol_cel')) + row('moc', power, '#78c8ff');
    } else {
      [big, sub] = ({ gotowa: ['gotowa', 'nic się nie drukuje'], czeka: ['wyłączona?', 'port otwarty, drukarka nie odpowiada'],
        rozlaczona: ['rozłączona', 'drukarka wpięta, nie połączona'], brak: ['brak USB', 'drukarka niewpięta w USB routera'] })[p] || ['–', p];
      bigCol = p === 'gotowa' ? '#eee' : '#666';
      const [ld, lz] = lastOne();
      if (ld) {
        const pct = ld.stan === 'zakonczony' ? 100 : ld.procent || 0;
        bar(pct, ld.stan === 'zakonczony' ? '#28964a' : '#464a52', num(Math.floor(pct)) + ' %');
      } else bar(0, '#464a52', '0 %');
      rows = row('dysza', tempRow('dysza', 'dysza_cel')) + row('stół', tempRow('stol', 'stol_cel')) + row('moc', power, '#78c8ff')
        + row('karta', p !== 'gotowa' ? null : st().sd_karta ? pliki((st().sd_pliki || []).length) : 'brak listy')
        + row('druk', st().drukuj_z === 'usb' ? 'przez USB' : 'przez kartę')
        + (ld ? row('ostatni', drukWord(ld.stan) + (ld.start ? ' ' + when(ld.start + (ld.czas_s || 0)) : ''),
          ld.stan === 'zakonczony' ? '#3fb950' : ld.stan === 'blad' ? '#f85149' : '#ffcd5a')
          : lz ? row('ostatni', zapisWord(lz.stan), '#ffcd5a') : '')
        + row('firmware', st().firmware || null);
    }
    $('pr-big').textContent = big;
    $('pr-big').style.color = bigCol;
    $('pr-bigsub').textContent = sub;
    $('pr-read').innerHTML = rows;
    // Polacz / Rozlacz (jak lewy dol karty na panelu)
    const lb = leftButton(), c = $('pr-conn');
    const want = lb ? lb + (lb === 'polacz' && !st().auto_laczenie ? ':ask' : '') : '';
    if (c.dataset.w !== want) {
      c.dataset.w = want;
      c.innerHTML = !lb ? '' : lb === 'polacz'
        ? `<button data-k=polacz data-label="Połącz z drukarką"${st().auto_laczenie ? '' : ' class=danger data-ask="Połączenie zresetuje drukarkę (przerwie wydruk z jej karty, jeśli trwa)."'}>Połącz z drukarką</button>`
          + `<div class=note>${st().auto_laczenie ? 'bez resetu drukarki' : 'uwaga: połączenie resetuje drukarkę'}</div>`
        : `<button data-k=rozlacz data-label=Rozłącz>Rozłącz</button><div class=note>drukarka bez prądu? połączy się sama, gdy go dostanie</div>`;
    }
  }

  // ---- wydruk (trwajacy albo ostatni) albo kopia na karte
  function showPrint() {
    const act = active(), cp = copying();
    let [d, z] = act ? [D(), null] : cp ? [null, Z()] : lastOne();
    let rows = '', head = 'Wydruk';
    if (d) {
      const s = d.stan || '';
      head = act ? 'Wydruk' : 'Ostatni wydruk';
      rows = row('plik', printName(d), '#78c8ff')
        + row('stan', drukWord(s) + (s === 'pauza' && d.pauza_drukarki ? ' – drukarka czeka, dokończ na jej panelu' : ''),
          s === 'pauza' || s === 'anulowanie' ? '#ffcd5a' : s === 'blad' ? '#f85149' : s === 'zakonczony' ? '#3fb950' : null)
        + row('postęp', num(s === 'zakonczony' ? 100 : Math.floor((d.procent || 0) * 10) / 10, 1) + ' %')
        + row('źródło', d.zrodlo === 'sd' ? 'karta drukarki (wydruk nie zależy od routera)' : 'router przez USB (zanik prądu routera przerwie wydruk)')
        + row('start', d.start ? when(d.start) : null) + row('trwa', dur(d.czas_s))
        + (act ? row('zostało', left(d) || 'jeszcze nie wiadomo (po 2 min druku)', '#ffcd5a') : row('koniec', d.start ? when(d.start + (d.czas_s || 0)) : null))
        + (d.ponowienia > 0 ? row('ponowienia', d.ponowienia + ' (powtórzone linie USB)') : '')
        + (d.komunikat ? row('komunikat', d.komunikat, s === 'blad' ? '#f85149' : '#ffcd5a') : '');
    } else if (z) {
      const s = z.stan || '';
      head = cp ? 'Kopiowanie na kartę drukarki' : 'Ostatnia kopia na kartę';
      rows = row('plik', z.plik, '#78c8ff') + row('na karcie', z.sd_nazwa ? niceName(z.sd_nazwa) : null)
        + row('stan', cp ? 'kopiuje' : zapisWord(s), s === 'blad' ? '#f85149' : cp ? null : '#ffcd5a')
        + row('linie', `${num(z.linie)} / ${num(z.linie_razem)}`)
        + (cp ? row('prędkość', z.kb_na_s > 0 ? `${num(z.kb_na_s, 1)} kB/s · ${num(z.linii_na_s)} linii/s` : null) + row('zostało', z.pozostalo_s > 0 ? dur(z.pozostalo_s) : null, '#ffcd5a')
          : row('trwało', dur(z.czas_s)))
        + row('potem', z.drukuj_po ? 'druk z karty' : 'nic (tylko kopia)')
        + (z.komunikat ? row('komunikat', z.komunikat, s === 'blad' ? '#f85149' : '#ffcd5a') : '');
    } else rows = row('', dead() ? 'brak odczytu z routera' : 'nic się jeszcze nie drukowało od startu programu');
    if (!act && !cp && S) {
      const n = (S.pliki || []).length;
      if (st().oczekuje) rows += row('czeka', st().oczekuje + ' (na drukarkę)', '#ffcd5a');
      rows += row('w routerze', n ? pliki(n) + ' (znikną po użyciu)' : 'brak plików');
    }
    $('pr-ph').textContent = head;
    $('pr-print').innerHTML = rows;
    const pb = box.querySelector('#pr-pbtn [data-k=pauza], #pr-pbtn [data-k=wznow]'), cb = box.querySelector('#pr-pbtn [data-k=anuluj]');
    const paused = dstan() === 'pauza';
    pb.dataset.k = paused ? 'wznow' : 'pauza';
    pb.dataset.label = paused ? 'Wznów' : 'Pauza';
    if (!pb.classList.contains('armed')) pb.textContent = pb.dataset.label;
    pb.style.display = cp ? 'none' : '';
    pb.disabled = !(cmdOk('pauza') || cmdOk('wznow'));
    cb.dataset.label = cp ? 'Przerwij kopiowanie na kartę' : 'Anuluj wydruk';
    cb.dataset.ask = cp ? 'Niedokończony plik zostanie na karcie.' : 'Tego nie da się wznowić.';
    if (!cb.classList.contains('armed')) cb.textContent = cb.dataset.label;
    cb.disabled = !cmdOk('anuluj');
    $('pr-pbtn').className = cp ? '' : 'two';
    $('pr-pnote').textContent = act || cp ? '' : 'Pauza i anulowanie działają w trakcie wydruku.';
  }

  // ---- karta SD: od najnowszego; data wgrania z prusa-wifi albo z karty (FAT), bez daty na koncu
  let armedSd = null, armedDel = false, sdSig = '';   // armedDel: zaznaczony do usuniecia (przytrzymany), nie do druku
  function sdFiles() {
    const list = (st().sd_pliki || []).filter(f => f && f.nazwa).map(f => {
      let added = null;
      if (f.kiedy > 0) added = new Date(f.kiedy * 1000);
      else if (f.data_fat) { const m = /^(\d{4})-(\d\d)-(\d\d) (\d\d):(\d\d)$/.exec(f.data_fat); if (m) added = new Date(+m[1], m[2] - 1, +m[3], +m[4], +m[5]); }
      return { name: f.nazwa, size: f.rozmiar || 0, title: f.opis || niceName(f.dluga || f.nazwa), added };
    });
    return list.filter(f => f.added).sort((a, b) => b.added - a.added).concat(list.filter(f => !f.added).reverse());
  }
  function showSd() {
    const files = sdFiles(), rd = ready(), can = rd && !active() && !copying();
    $('pr-sdnote').textContent = dead() ? 'Router nie odpowiada.' : !rd ? 'Brak połączenia z drukarką – lista karty po „Połącz”.'
      : !st().sd_karta ? `Brak karty w drukarce albo lista jeszcze nieznana – czytam ją przy każdym otwarciu „${PLUG} panel sterowania”.`
      : !files.length ? 'Karta jest pusta.'
      : can ? `${pliki(files.length)} · kliknij plik dwa razy, żeby go wydrukować (sprawdź, czy stół jest pusty); przytrzymaj, żeby usunąć z karty`
      : `${pliki(files.length)} · trwa wydruk albo kopiowanie – nowy wydruk z karty po jego końcu`;
    const sig = JSON.stringify([can, rd ? files.map(f => [f.name, f.title, f.size, +f.added]) : null, new Date().toDateString()]);
    if (sig !== sdSig) {
      sdSig = sig;
      $('pr-sd').innerHTML = !rd ? '' : files.map(f => `<div class="f${can ? '' : ' off'}${armedSd === f.name ? ' armed' : ''}" data-sd="${esc(f.name)}" data-t="${esc(f.title)}">`
        + `<div class=n>${esc(f.title)}</div><div class=i>${f.added ? '<b>wgrany ' + esc(sdWhen(f.added)) + '</b>' : 'data nieznana'} · ${esc(size(f.size))}`
        + `</div></div>`).join('');
      $('pr-sdw').style.display = rd && files.length ? '' : 'none';
    }
    sdBar();
  }
  // Pasek przesuwania z boku listy (12.12, jak na panelu WS): kciuk = widoczna czesc listy; przeciaga sie go
  // mysza albo palcem, klik obok kciuka przenosi go pod kursor. Natywny pasek ukryty (na telefonie go nie widac).
  const sdEl = $('pr-sd'), sbar = $('pr-sbar'), thumb = sbar.firstElementChild;
  function sdBar() {
    const sc = () => sdEl.scrollHeight > sdEl.clientHeight + 1;
    if (sc() !== $('pr-sdw').classList.contains('sc')) $('pr-sdw').classList.toggle('sc', sc());
    if (!sc()) return;
    const h = sdEl.scrollHeight, v = sdEl.clientHeight, bh = sbar.clientHeight, th = Math.max(30, bh * v / h);
    thumb.style.height = th + 'px';
    thumb.style.top = ((bh - th) * sdEl.scrollTop / Math.max(1, h - v)) + 'px';
  }
  let sdDrag = null;
  function sdDragTo(e) {
    if (sdDrag === null) return;
    const r = sbar.getBoundingClientRect(), th = thumb.offsetHeight;
    const f = Math.min(1, Math.max(0, (e.clientY - r.top - sdDrag) / Math.max(1, r.height - th)));
    sdEl.scrollTop = f * (sdEl.scrollHeight - sdEl.clientHeight);
  }
  sbar.addEventListener('pointerdown', e => {
    e.preventDefault();
    try { sbar.setPointerCapture(e.pointerId); } catch { /* bez przechwycenia: ruch i tak idzie po pasku */ }
    const y = e.clientY - sbar.getBoundingClientRect().top, ty = thumb.offsetTop, th = thumb.offsetHeight;
    sdDrag = y >= ty && y <= ty + th ? y - ty : th / 2;
    sdDragTo(e);
  });
  sbar.addEventListener('pointermove', sdDragTo);
  sbar.addEventListener('pointerup', () => { sdDrag = null; });
  sbar.addEventListener('pointercancel', () => { sdDrag = null; });
  sdEl.addEventListener('scroll', sdBar);
  window.addEventListener('resize', sdBar);
  // Lista karty czytana od nowa przy kazdym otwarciu panelu (przycisku „Odśwież listę” juz nie ma, jak na panelu WS);
  // nie w trakcie druku ani kopiowania, najwyzej co 5 s.
  let sdWant = false, sdRead = 0;
  function sdRefresh() {
    if (!sdWant || !ready() || active() || copying() || now() - sdRead < 5) return;
    sdWant = false; sdRead = now();
    fetch(base + '/api/prusa/polecenie', { method: 'POST', body: new URLSearchParams({ k: 'sd-lista' }) })
      .then(() => setTimeout(stan, 1500)).catch(() => { /* nastepnym razem */ });
  }
  // Przytrzymanie pliku (12.12, jak na panelu WS: „dodaj kasowanie z karty sd, jak długo przytrzyma się plik”): 0,8 s
  // bez ruchu zaznacza plik do usuniecia (czerwony, pytanie), kolejne klikniecie w niego usuwa. Tylko gdy drukarka nic
  // nie robi – M30 zamyka otwarty plik karty, wiec usuwanie w trakcie druku z karty przerwaloby wydruk.
  let holdT = null, holdXY = null, holdDone = false;
  function holdStop() { clearTimeout(holdT); holdT = null; }
  sdEl.addEventListener('pointerdown', e => {
    holdStop();
    holdDone = false;
    const f = e.target.closest('[data-sd]');
    if (!f || f.classList.contains('off') || (e.pointerType === 'mouse' && e.button !== 0)) return;
    holdXY = [e.clientX, e.clientY];
    holdT = setTimeout(() => {
      holdT = null;
      holdDone = true;   // puszczenie po przytrzymaniu to nie klikniecie
      const name = f.dataset.sd, title = f.dataset.t;
      if (!cmdOk('sd-usun')) { msg('usuwanie z karty po końcu wydruku albo kopiowania', true); return; }
      box.querySelectorAll('.armed').forEach(disarm);
      armedSd = name; armedDel = true;
      f.classList.add('armed');
      msg(`Usunąć z karty: ${title}? Tego nie da się cofnąć. Kliknij plik ponownie, żeby usunąć.`);
      clearTimeout(f._t);
      f._t = setTimeout(() => { if (armedSd === name) { armedSd = null; armedDel = false; sdSig = ''; showSd(); } }, 8000);
    }, 800);
  });
  sdEl.addEventListener('pointermove', e => {
    if (holdT && Math.hypot(e.clientX - holdXY[0], e.clientY - holdXY[1]) > 10) holdStop();
  });
  ['pointerup', 'pointercancel', 'pointerleave', 'scroll'].forEach(t => sdEl.addEventListener(t, holdStop));
  sdEl.addEventListener('contextmenu', e => { if (e.target.closest('[data-sd]')) e.preventDefault(); });
  $('pr-sd').addEventListener('click', e => {
    if (holdDone) { holdDone = false; return; }
    const f = e.target.closest('[data-sd]');
    if (!f || f.classList.contains('off')) return;
    flash(f);
    const name = f.dataset.sd, title = f.dataset.t;
    if (armedSd !== name) {
      box.querySelectorAll('.armed').forEach(disarm);
      armedSd = name; armedDel = false;
      f.classList.add('armed');
      msg(`Drukować z karty: ${title}? Sprawdź, czy stół jest pusty. Kliknij plik ponownie, żeby drukować.`);
      clearTimeout(f._t);
      f._t = setTimeout(() => { if (armedSd === name) { armedSd = null; sdSig = ''; showSd(); } }, 8000);
      return;
    }
    const del = armedDel;
    armedSd = null; armedDel = false; sdSig = '';
    if (del) { if (cmdOk('sd-usun')) run('sd-usun', 'usuwam z karty: ' + title, name); }
    else if (cmdOk('sd-drukuj')) run('sd-drukuj', 'drukuję z karty: ' + title, name);
    showSd();
  });

  // ---- przyciski: pauza / anuluj / sterowanie / polacz
  const WHAT = { pauza: 'pauza', wznow: 'wznawiam', anuluj: () => copying() ? 'przerywam kopiowanie' : 'anuluję wydruk',
    zimno: 'wyłączam grzanie', g28: 'bazowanie', m84: 'wyłączam silniki', rozlacz: 'rozłączam', polacz: 'łączę z drukarką' };
  Object.keys(HEAT).forEach(k => { WHAT[k] = 'grzanie ' + HEAT[k][0]; });
  box.querySelectorAll('button[data-k]').forEach(b => { if (!b.dataset.label) b.dataset.label = b.textContent; });
  box.addEventListener('click', e => {
    const b = e.target.closest('button[data-k]');
    if (!b || b.disabled) return;
    flash(b);
    const k = b.dataset.k;
    if (b.dataset.ask && !armed(b, b.dataset.label, b.dataset.ask)) return;
    const w = WHAT[k];
    run(k, typeof w === 'function' ? w() : w || k);
  });
  function showCmds() {
    box.querySelectorAll('.three button[data-k]').forEach(b => {
      const k = b.dataset.k, on = lit(k);
      b.classList.toggle('lit', on);
      b.disabled = !cmdOk(k);
    });
    const now2 = heating() ? 'Grzeje pod ' + heating() : lit('zimno') ? 'Stygnie' : '';
    $('pr-cnote').innerHTML = (now2 ? `<span style="color:#7ee787">${now2}: dysza ${esc(tempPair('dysza', 'dysza_cel'))}, stół ${esc(tempPair('stol', 'stol_cel'))}.</span><br>` : '')
      + (dead() ? 'Router nie odpowiada – polecenia nie dojdą do drukarki.'
        : !ready() ? 'Drukarka nie jest połączona – polecenia działają po „Połącz z drukarką”.'
        : active() || copying() ? 'W trakcie wydruku albo kopiowania działają tylko Pauza, Wznów i Anuluj – grzanie i ruch po jego końcu.'
        : 'Grzanie wyłącza „Wyłącz grzanie” (drukarka sama po 30 min bezczynności). Bazowanie: wszystkie osie bez siatki stołu (G28 W). Silniki wył.: oś da się przesunąć ręką.');
  }

  // ---- konsola
  function showConsole() {
    const pre = $('pr-cons'), lines = (S && S.konsola) || null;
    if (!lines) { if (!pre.textContent) pre.textContent = dead() ? 'Router nie odpowiada.' : 'Konsola pusta (albo jeszcze nie odczytana).'; return; }
    const atEnd = pre.scrollTop + pre.clientHeight >= pre.scrollHeight - 8;
    pre.innerHTML = lines.slice(-120).map(l => {
      const c = /error|błąd/i.test(l) ? 'e' : l.startsWith('>') ? 's' : l.startsWith('!') ? 'w' : '';
      return c ? `<span class=${c}>${esc(l)}</span>` : esc(l);
    }).join('\n') || 'Konsola pusta.';
    if (atEnd) pre.scrollTop = pre.scrollHeight;
  }

  // ---- wykresy: dysza, stol (probki prusa-wifi co 5 s), moc (minuty gniazdka); zakres: sesja / wydruk / 24 h
  let rng = 0;
  try { rng = Math.min(2, Math.max(0, Math.round(+localStorage.getItem('prusa-rng') || 0))); } catch { /* bez pamieci przegladarki */ }
  const segBtns = [...$('pr-rng').querySelectorAll('button')];
  const showSeg = () => segBtns.forEach(b => b.classList.toggle('on', +b.dataset.r === rng));
  segBtns.forEach(b => b.addEventListener('click', () => {
    flash(b);
    rng = +b.dataset.r;
    try { localStorage.setItem('prusa-rng', String(rng)); } catch { /* jw. */ }
    showSeg(); charts();
  }));
  showSeg();
  for (let p = box.parentElement; p; p = p.parentElement) {
    const c = getComputedStyle(p).backgroundColor;
    if (c && c !== 'transparent' && !/^rgba\(.*,\s*0\)$/.test(c)) { box.style.setProperty('--pr-bg', c); break; }
  }
  function span() {
    const n = now();
    if (rng === 0) {
      if (!hist.length) return { why: histState === -1 ? 'prusa-wifi na routerze bez historii temperatur (wersja 1.0) – będzie po aktualizacji'
        : histState === 0 ? 'czekam na historię temperatur…' : 'brak odczytów temperatur (drukarka wyłączona albo niepołączona)', from: n - 3600, to: n, name: 'ostatnia godzina' };
      let i = hist.length - 1;
      while (i > 0 && hist[i][0] - hist[i - 1][0] <= 60) i--;
      const live = n - hist[hist.length - 1][0] <= 60, to = live ? n : hist[hist.length - 1][0];
      return { from: Math.min(hist[i][0], to - 600), to, name: live ? `sesja od ${when(hist[i][0])}` : `ostatnia sesja (${when(hist[i][0])})` };
    }
    if (rng === 1) {
      const d = D();
      if (!d || !d.start) return { why: 'od startu programu nie było jeszcze wydruku', from: n - 3600, to: n, name: 'ostatnia godzina' };
      const to = active() ? n : d.start + (d.czas_s || 0);
      return { from: d.start, to: Math.max(to, d.start + 600), name: (active() ? 'wydruk od ' : 'ostatni wydruk ') + when(d.start) };
    }
    return { from: n - 86400, to: n, name: 'ostatnie 24 h' };
  }
  function charts() {
    if (!$('pr-det').open) return;
    const sp = span(), n = now();
    $('pr-span').textContent = sp.name + (sp.why ? '' : ' · przerwy na wykresach = drukarka wyłączona albo niepołączona');
    const vis = hist.filter(p => p[0] >= sp.from - 10 && p[0] <= sp.to + 10);
    const tWhy = sp.why || (vis.length < 2 ? (histState === -1 ? 'prusa-wifi bez historii temperatur (wersja 1.0)' : 'brak odczytów temperatur w tym czasie') : null);
    const cv = box.querySelectorAll('canvas[data-ch]'), cn = i => box.querySelector(`[data-cn="${i}"]`);
    const stats = (a, u) => a.length ? `min ${num(Math.min(...a))} · śr. ${num(a.reduce((x, y) => x + y, 0) / a.length)} · max ${num(Math.max(...a))} ${u}` : '';
    chart(cv[0], sp, [{ pts: vis.map(p => [p[0], p[2]]), color: 'rgba(255,130,80,.65)', dash: true }, { pts: vis.map(p => [p[0], p[1]]), color: '#ff8250' }], 20, 40, tWhy);
    cn(0).textContent = tWhy ? '' : (tempOk() ? `teraz ${temp(T('dysza'))}${T('dysza_cel') > 0 ? ' / ' + temp(T('dysza_cel')) : ''} °C · ` : '') + stats(vis.map(p => p[1]), '°C');
    chart(cv[1], sp, [{ pts: vis.map(p => [p[0], p[4]]), color: 'rgba(255,205,90,.65)', dash: true }, { pts: vis.map(p => [p[0], p[3]]), color: '#ffcd5a' }], 20, 40, tWhy);
    cn(1).textContent = tWhy ? '' : (tempOk() ? `teraz ${temp(T('stol'))}${T('stol_cel') > 0 ? ' / ' + temp(T('stol_cel')) : ''} °C · ` : '') + stats(vis.map(p => p[3]), '°C');
    const mins = ((M && M.minuty) || []).filter(m => m[0] * 60 + 30 >= sp.from - 60 && m[0] * 60 + 30 <= sp.to + 60);
    const pts = mins.map(m => [m[0] * 60 + 30, m[1]]);
    if (sp.to === n && M && M.w != null && M.online !== false) pts.push([n, M.w]);
    const wh = ((M && M.minuty) || []).filter(m => m[0] * 60 >= sp.from && m[0] * 60 < sp.to).reduce((a, m) => a + m[1], 0) / 60;
    const pWhy = !M ? 'czekam na odczyt gniazdka…' : pts.length < 2 ? 'brak odczytów gniazdka w tym czasie' : null;
    chart(cv[2], sp, [{ pts, color: '#78c8ff', fill: 'rgba(120,200,255,.2)' }], 120, 20, pWhy);
    cn(2).textContent = pWhy ? '' : (M.w != null ? `teraz ${num(M.w, M.w < 100 ? 1 : 0)} W · ` : '')
      + stats(mins.filter(m => m[0] * 60 >= sp.from && m[0] * 60 < sp.to).map(m => m[1]), 'W')
      + (wh >= 0.05 ? ` · zużyte ${num(wh / 1000, 3)} kWh` : '');
  }
  function chart(cv, sp, series, gap, minSpan, why) {
    const dpr = window.devicePixelRatio || 1, W = cv.clientWidth, H = cv.clientHeight || 150;
    if (!W) return;
    cv.width = W * dpr; cv.height = H * dpr;
    const g = cv.getContext('2d');
    g.setTransform(dpr, 0, 0, dpr, 0, 0);
    g.clearRect(0, 0, W, H);
    const { from, to } = sp, n = now();
    const all = series.flatMap(s => s.pts.map(p => p[1])).filter(v => v != null && v > -50);
    let lo = 0, hi = all.length ? Math.max(...all) * 1.05 : minSpan * 2;
    if (hi - lo < minSpan) hi = minSpan;
    let step = 1;
    outer: for (let e = -2; e <= 6; e++) for (const f of [1, 2, 2.5, 5]) { step = f * 10 ** e; if (4 * step >= hi - 1e-9) { hi = 4 * step; break outer; } }
    const L = 38, R = W - 8, Tp = 10, B = H - 22;
    const X = t => L + (R - L) * (t - from) / Math.max(1, to - from), Y = v => B - (B - Tp) * Math.min(1.02, Math.max(-0.02, (v - lo) / (hi - lo)));
    g.font = '11px system-ui,sans-serif';
    g.strokeStyle = '#333'; g.fillStyle = '#888'; g.lineWidth = 1;
    for (let i = 0; i <= 4; i++) {
      const y = B - (B - Tp) * i / 4;
      g.beginPath(); g.moveTo(L, y); g.lineTo(R, y); g.stroke();
      g.fillText(num(lo + (hi - lo) * i / 4), 2, y + 4);
    }
    const ticks = [];
    if (to - from > 80000) for (let h = 24; h >= 0; h -= 6) { const t = n - h * 3600; ticks.push([t, h ? hm(new Date(t * 1000)) : 'teraz']); }
    else for (let i = 0; i <= 4; i++) { const t = from + (to - from) * i / 4; ticks.push([t, i === 4 && to === n ? 'teraz' : hm(new Date(t * 1000))]); }
    ticks.forEach(([t, lab]) => { const x = X(t); g.beginPath(); g.moveTo(x, Tp); g.lineTo(x, B); g.stroke(); g.fillText(lab, Math.min(Math.max(x - 14, L - 10), R - 30), H - 6); });
    if (why) { g.fillStyle = '#666'; g.fillText(why, L + 6, (Tp + B) / 2 + 4); return; }
    g.save();
    g.beginPath(); g.rect(L, Tp - 2, R - L + 1, B - Tp + 4); g.clip();
    series.forEach(s => {
      // probki -> kolumny pikseli (srednia), przerwa > gap s bez laczenia
      const runs = []; let run = null, col = null, sum = 0, cnt = 0, prev = null;
      const flush = () => { if (cnt && run) run.push([col, sum / cnt]); sum = 0; cnt = 0; };
      s.pts.filter(p => p[1] != null).sort((a, b) => a[0] - b[0]).forEach(([t, v]) => {
        if (!run || t - prev > gap) { flush(); run = []; runs.push(run); col = null; }
        const c = Math.round(X(t));
        if (c !== col) { flush(); col = c; }
        sum += v; cnt++; prev = t;
      });
      flush();
      runs.forEach(r => {
        if (r.length < 2) return;
        if (s.fill) { g.beginPath(); g.moveTo(r[0][0], B); r.forEach(p => g.lineTo(p[0], Y(p[1]))); g.lineTo(r[r.length - 1][0], B); g.closePath(); g.fillStyle = s.fill; g.fill(); }
        g.beginPath(); r.forEach((p, i) => i ? g.lineTo(p[0], Y(p[1])) : g.moveTo(p[0], Y(p[1])));
        g.setLineDash(s.dash ? [5, 4] : []); g.strokeStyle = s.color; g.lineWidth = s.dash ? 1.2 : 1.7; g.stroke();
      });
    });
    g.restore();
    g.setLineDash([]);
  }
  window.addEventListener('resize', charts);

  // ---- odswiezanie
  let lastHist = 0, lastMoc = 0, histBusy = false;
  async function loadHist() {
    if (histBusy) return;
    histBusy = true; lastHist = now();
    try {
      const od = hist.length ? hist[hist.length - 1][0] : 0;
      const r = await fetch(base + '/api/prusa/historia?od=' + od, { cache: 'no-store' });
      if (r.status === 404) histState = -1;
      else if (r.ok) {
        const j = await r.json();
        histState = 1;
        const add = (j.probki || []).filter(p => p[0] > od);
        if (add.length) { const cut = now() - 86400; hist = hist.concat(add).filter(p => p[0] >= cut); }
      }
    } catch { /* nastepnym razem */ }
    histBusy = false;
    charts();
  }
  async function loadMoc() {
    lastMoc = now();
    try { M = await (await fetch(base + '/api/prusa/moc', { cache: 'no-store' })).json(); } catch { /* jw. */ }
    showReadings(); charts();
  }
  async function stan() {
    const open = $('pr-det').open;
    try {
      const r = await fetch(base + '/api/prusa/stan?konsola=' + (open ? 1 : 0), { cache: 'no-store' });
      const j = await r.json();
      if (r.ok && j.stan) {
        if (!open && S && S.konsola) j.konsola = S.konsola;
        S = j; okAt = now(); err = '';
      } else err = j.blad ? 'prusa-wifi: ' + j.blad : 'router nie odpowiada';
    } catch { err = 'serwer WS nie odpowiada (port 7804)'; okAt = 0; }
    showStatus();
    if (!open) return;
    showReadings(); showPrint(); showSd(); showCmds(); showConsole();
    sdRefresh();
    if (now() - lastHist > 10) loadHist();
    if (now() - lastMoc > 20) loadMoc();
  }
  $('pr-det').addEventListener('toggle', () => {
    if (!$('pr-det').open) return;
    lastHist = lastMoc = 0; sdWant = true; sdEl.scrollTop = 0;   // lista od gory (najnowsze) i czytana od nowa
    stan();
  });
  stan();
  setInterval(stan, 3000);
})();

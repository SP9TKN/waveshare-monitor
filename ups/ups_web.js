// UPS panel sterowania (APC Smart-UPS SUA1500I) - strona WWW (12.12.2026). Serwuje ja ups.py (port 7807, /ups.js);
// wczytuje ja strona panelu (192.168.0.234, przez panel.js serwera WS) i wstawia sie pod "Podglad ekranu panelu";
// samodzielnie: http://710q:7807/. Dane: /api/stan co 3 s, historia co 60 s; polecenia i ustawienia: POST do ups.py.
(() => {
  if (document.getElementById('ups-box')) return;
  // The UPS's Tuya plug as named in the app: put in by ups.py when it serves this file (ups.txt: gniazdko).
  const PLUG_RAW = "%GNIAZDKO%", PLUG = PLUG_RAW.startsWith('%') ? 'UPS' : PLUG_RAW;   // not put in: a generic name
  const PLUG_H = PLUG.replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
  const me = document.currentScript;
  const base = me && me.src ? new URL(me.src).origin : '';
  const css = `
#ups-box{margin:0 0 14px}
#ups-box .ups-stat{padding:10px 12px;border-radius:8px;background:#1c1c1c;font-size:13px;line-height:1.6;margin-bottom:8px}
#ups-box .dot{display:inline-block;width:8px;height:8px;border-radius:50%;margin-right:6px}
#ups-box details>summary{display:block;padding:12px;border-radius:8px;background:#2a2a2a;color:#eee;font-weight:600;text-align:center;cursor:pointer;list-style:none}
#ups-box details>summary::-webkit-details-marker{display:none}
#ups-box details[open]>summary{margin-bottom:6px}
#ups-box h3{font-size:14px;margin:20px 0 6px;color:#ddd}
#ups-box table{width:100%;border-collapse:collapse;font-size:13px}
#ups-box td{padding:3px 4px;vertical-align:top}
#ups-box td:first-child{color:#888;white-space:nowrap;width:1%}
#ups-box .v{color:#eee;font-variant-numeric:tabular-nums}
#ups-box .row{margin:12px 0}
#ups-box .row label{display:flex;justify-content:space-between;margin-bottom:6px}
#ups-box select,#ups-box button,#ups-box input[type=number]{width:100%;padding:10px;border-radius:8px;border:1px solid #444;background:#1c1c1c;
  color:#eee;font-size:15px;box-sizing:border-box}
#ups-box button{background:#f5c518;color:#111;font-weight:600;border:0;margin-top:4px}
#ups-box button.danger{background:#772222;color:#eee}
#ups-box button.armed{background:#c62828;color:#fff}
#ups-box button:disabled{opacity:.45}
#ups-box .two{display:grid;grid-template-columns:1fr 1fr;gap:8px}
#ups-box .three{display:grid;grid-template-columns:1fr 1fr 1fr;gap:8px}
#ups-box .note{color:#888;font-size:12px;margin-top:6px;line-height:1.5}
#ups-box .msg{font-size:13px;color:#f5c518;min-height:18px;margin-top:8px}
#ups-box canvas{width:100%;height:170px;display:block;background:#1c1c1c;border-radius:8px;margin-top:4px}
#ups-box .seg{display:grid;grid-template-columns:repeat(4,1fr);gap:6px;position:sticky;top:0;z-index:2;padding:6px 0;background:var(--ups-bg,#111)}
#ups-box .seg button{margin:0;padding:9px 4px;background:#2a2a2a;color:#eee;font-weight:600}
#ups-box .seg button.on{background:#f5c518;color:#111}
#ups-box .ct{font-size:13px;color:#ccc;margin:14px 0 0;font-weight:600}
#ups-box .ct .u{color:#888;font-weight:400}
#ups-box .list{max-height:220px;overflow:auto;background:#1c1c1c;border-radius:8px;padding:4px 6px}
#ups-box .list td:first-child{color:#888}
#ups-box .big{font-size:26px;font-weight:700;margin:2px 0 0}`;
  const st = document.createElement('style');
  st.textContent = css;
  document.head.appendChild(st);

  const box = document.createElement('div');
  box.id = 'ups-box';
  const host = document.getElementById('ups');
  const anchor = document.querySelector('a[href="/api/screen.bmp"]');
  if (host) host.appendChild(box);
  else if (anchor) anchor.insertAdjacentElement('afterend', box);
  else if (document.getElementById('serwer')) document.getElementById('serwer').insertAdjacentElement('beforebegin', box);
  else document.body.appendChild(box);

  box.innerHTML = `
<div class=ups-stat id=ups-stat>UPS: wczytuję…</div>
<details id=ups-det><summary>UPS panel sterowania</summary>
  <div class=big id=ups-big></div><div class=note id=ups-bigsub style="margin-top:0"></div>
  <table id=ups-read></table>
  <h3>Wykresy</h3>
  <div class=seg id=ups-rng><button data-r=0>sesja</button><button data-r=1>24 h</button><button data-r=2>7 dni</button><button data-r=3>30 dni</button></div>
  <div class=note id=ups-span style="margin-top:2px"></div>
  <div id=ups-charts></div>
  <h3>Polecenia</h3>
  <div id=ups-cmds></div>
  <div class=msg id=ups-msg></div>
  <div class=note>Czerwone przyciski trzeba kliknąć dwa razy (jak wyłączanie gniazdek). Testy tylko przy zasilaniu z sieci; „Uśpij teraz” – gdy po wyłączeniu gniazdka UPS jest na baterii.<br>
  <span style="color:#ffcd5a">„Wyłącz drukarkę”: ten UPS wyłącza wyjście po ok. 1,5 min i przechodzi w czuwanie – potem włączy go tylko guzik na UPS-ie. W tym czasie można to odwołać przyciskiem „Włącz drukarkę”.</span></div>
  <h3>Ustawienia UPS-a</h3>
  <div id=ups-sets></div>
  <div class=note id=ups-setnote></div>
  <h3>Historia</h3>
  <div class=note id=ups-tot style="color:#bbb"></div>
  <div class=note id=ups-oc></div>
  <h3>Sesje druku</h3><div class=list><table id=ups-sess></table></div>
  <h3>Zdarzenia</h3><div class=list><table id=ups-ev></table></div>
  <div class=note>Dane: skrypt ups.py na 710q przez serwer NUT na routerze; UPS jest odpytywany tylko, gdy gniazdko „${PLUG_H}” jest włączone.</div>
</details>`;

  const $ = id => document.getElementById(id);
  const esc = s => String(s ?? '').replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
  const num = (v, d = 0) => v == null || isNaN(v) ? '–' : Number(v).toFixed(d).replace('.', ',');
  const pad = n => String(n).padStart(2, '0');
  const now = () => Date.now() / 1000;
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
    const hm = pad(d.getHours()) + ':' + pad(d.getMinutes());
    if (d.toDateString() === td.toDateString()) return hm;
    if (d.toDateString() === y.toDateString()) return 'wczoraj ' + hm;
    return d.getDate() + '.' + pad(d.getMonth() + 1) + ' ' + hm;
  }
  const REASONS = [['no transfer', 'nie było przejścia'], ['input voltage out of range', 'napięcie poza zakresem'], ['blackout', 'zanik napięcia'],
    ['brownout', 'za niskie napięcie'], ['low line', 'za niskie napięcie'], ['high line', 'za wysokie napięcie'], ['sag', 'chwilowy spadek napięcia'],
    ['spike', 'chwilowy skok napięcia'], ['rate of voltage', 'gwałtowna zmiana napięcia'], ['frequency', 'zła częstotliwość sieci'],
    ['distortion', 'zniekształcona sieć'], ['self test', 'test UPS-a'], ['test', 'test UPS-a'], ['out of range', 'poza zakresem']];
  const reason = r => { if (!r) return 'UPS nie podaje'; const l = r.toLowerCase(); const m = REASONS.find(x => l.includes(x[0])); return m ? m[1] : r; };
  function testText(t) {
    if (!t) return '–';
    const l = t.toLowerCase();
    return l.includes('no test') ? 'nie było testu' : l.includes('progress') ? 'w toku…' : l.includes('passed') ? 'zaliczony'
      : l.includes('warning') ? 'ostrzeżenie' : l.includes('error') || l.includes('fail') ? 'nieudany' : l.includes('abort') ? 'przerwany'
      : l.includes('scheduled') ? 'zaplanowany' : t;
  }
  const nutText = e => ({ 'DRIVER-NOT-CONNECTED': 'UPS niepodłączony do routera (kabel USB?)', 'DATA-STALE': 'UPS nie odświeża danych',
    'UNKNOWN-UPS': 'serwer NUT nie zna tego UPS-a', 'ACCESS-DENIED': 'serwer NUT odmawia (login)' })[e]
    || (String(e).startsWith('sieć') ? 'brak łączności z routerem (NUT)' : 'NUT: ' + e);
  const VCOL = { 'dobra': '#3fb950', 'do obserwacji': '#f5c518', 'do wymiany': '#f85149' };
  const ORDER = ['OL', 'OB', 'LB', 'RB', 'OVER', 'FSD', 'TRIM', 'BOOST', 'CHRG', 'CAL', 'OFF', 'BYPASS'];

  let S = null, hist = [], histT = 0, sess = [], evs = [], lastHist = 0, msgTimer = 0;
  const dead = () => !S || !S.t || now() - S.t > 90;
  const working = () => !dead() && ['praca', 'usypianie', 'usypia'].includes(S.stan);
  const T = () => (S && S.ups && S.ups.teraz) || {};
  const flags = () => new Set((T().status || '').split(' ').filter(Boolean));
  const cmdsOk = () => Object.keys((S && S.katalog && S.katalog.polecenia) || {});
  const verdict = () => (S && S.ocena && S.ocena.ocena) || 'za mało danych';
  // 12.12: points 1-10 (the word follows from them)
  const pkt = () => (S && S.ocena && S.ocena.punkty != null) ? S.ocena.punkty + '/10' : null;
  const verdictLong = () => pkt() ? pkt() + ' · ' + verdict() : verdict();

  function msg(t, bad) {
    const m = $('ups-msg');
    m.textContent = t;
    m.style.color = bad ? '#f85149' : '#f5c518';
    clearTimeout(msgTimer);
    msgTimer = setTimeout(() => { m.textContent = ''; }, 15000);
  }
  async function post(path, body, what) {
    msg(what + '…');
    try {
      const r = await fetch(base + path, { method: 'POST', body: new URLSearchParams(body) });
      const j = await r.json();
      msg(j.ok ? 'zrobione: ' + what : 'nie udało się: ' + j.tekst, !j.ok);
    } catch { msg('nie udało się: skrypt UPS-a nie odpowiada (port 7807)', true); }
    setTimeout(stan, 600);
  }

  // ---- stan i odczyty
  function showStatus() {
    const s = $('ups-stat'), t = T(), fl = flags(), st = dead() ? '' : S.stan;
    // test baterii (autotest po włączeniu albo z panelu): UPS chwilę na baterii, sieć jest - to nie zanik
    const ob = working() && fl.has('OB'), testOb = ob && t.ob_rodzaj === 'test', meant = st === 'usypianie' || st === 'usypia' || testOb;
    let col = '#666', txt;
    if (dead()) { col = '#f85149'; txt = 'skrypt ups.py nie działa'; }
    else if (working()) {
      col = ob && !meant ? '#f85149' : meant ? '#f5c518' : '#3fb950';
      txt = (ob && !meant ? 'NA BATERII – zostało ' : testOb ? 'test baterii – UPS chwilę na baterii · zapas ' : st === 'usypianie' ? 'gniazdko wyłączone – usypiam UPS · zostało ' : st === 'usypia' ? 'UPS zasypia · ' : 'pracuje · zapas ')
        + (t.czas_pracy_s != null ? dur(t.czas_pracy_s) : '–') + ` · bateria ${num(t.ladunek)} % · ${num(t.w)} W`;
    } else if (st === 'start') { col = S.blad ? '#f85149' : '#f5c518'; txt = 'szukam UPS-a… ' + (S.blad ? '(' + nutText(S.blad) + ')' : ''); }
    else txt = (S.wylaczony_od ? `wyłączony od ${when(S.wylaczony_od)}` : 'wyłączony') + ` · bateria ${pkt() || verdict()}`;
    s.innerHTML = `<span class=dot style="background:${col}"></span><b>UPS panel sterowania</b>: ${esc(txt)}`;
  }
  function row(l, v, c) { return `<tr><td>${esc(l)}</td><td class=v${c ? ` style="color:${c}"` : ''}>${esc(v ?? '–')}</td></tr>`; }
  function showReadings() {
    const t = T(), fl = flags(), st = dead() ? '' : S.stan, ob = working() && fl.has('OB'), testOb = ob && t.ob_rodzaj === 'test';
    const meant = st === 'usypianie' || st === 'usypia' || testOb;
    const last = S && S.ostatnia_sesja;
    // tylko to, co UPS podaje (SUA1500I fw 601 bez częstotliwości sieci i prądu; prąd szacuje skrypt: „≈”)
    const parts = (...p) => p.filter(x => x != null).join(' · ') || null;
    const val = (v, d, u) => v == null || isNaN(v) ? null : num(v, d) + ' ' + u;
    const amps = t.aout == null ? null : (t.aout_szac ? '≈ ' : '') + num(t.aout, 2) + ' A';
    const tr = t.przejscie;
    let big = '–', sub = '', rows = '';
    if (working()) {
      big = t.czas_pracy_s != null ? dur(t.czas_pracy_s) : '–';
      sub = ob ? 'zostało pracy na baterii (wg UPS-a)' : 'wytrzyma na baterii (wg UPS-a)';
      const words = [...fl].filter(f => !(f === 'DISCHRG' && fl.has('OB')))
        .sort((a, b) => (ORDER.indexOf(a) + 1 || 99) - (ORDER.indexOf(b) + 1 || 99)).map(f => (t.flagi || {})[f] || f);
      const alarm = ['LB', 'RB', 'OVER', 'FSD'].some(f => fl.has(f)) || (ob && !meant);
      rows = row('bateria', `${num(t.ladunek)} % · ${num(t.vbat, 1)} V`, '#78c8ff') + row('temperatura baterii', t.temp_bat != null ? num(t.temp_bat) + ' °C' : null)
        + row('obciążenie', parts(t.w == null ? null : (t.w_szac ? '≈ ' : '') + num(t.w) + ' W', val(t.obc_proc, 0, '%')))
        + row('z gniazdka', t.w_gniazdko != null && !ob ? `${num(t.w_gniazdko)} W (straty UPS-a ${num(t.straty_w)} W)` : null)
        + row('sieć', ob && !testOb ? 'brak – UPS na baterii' : parts(val(t.vin, 1, 'V'), val(t.hz, 1, 'Hz')), ob && !testOb ? (meant ? '#f5c518' : '#f85149') : null)
        + row('wyjście', parts(val(t.vout, 1, 'V'), amps, val(t.hz_out, 1, 'Hz')))
        + row('status', words.join(' · ') || null, alarm ? '#f85149' : ob || fl.has('OFF') ? '#f5c518' : '#3fb950')
        + row('przyczyna ost. przejścia na baterię', tr && tr.powod ? `${tr.powod} · ${when(tr.t)}` : reason(t.przyczyna))
        + row('ostatni test baterii', testText(t.test) + (t.test_t && !/progress/i.test(t.test || '') ? ' · ' + when(t.test_t) : ''))
        + (t.odliczanie_s != null ? row('odliczanie', `UPS wyłączy wyjście za ${dur(t.odliczanie_s)}`, '#f85149') : '');
    } else if (dead()) {
      sub = 'skrypt ups.py nie zapisuje stanu – serwer WS uruchamia go sam w ciągu pół minuty';
    } else if (st === 'start') {
      big = 'łączę…';
      sub = `szukam UPS-a od ${dur((S.t || 0) - ((S.sesja || {}).start || S.t || 0))}`;
      const g = S.gniazdko || {};
      rows = row('NUT', S.blad ? nutText(S.blad) : 'czekam na odpowiedź', S.blad ? '#f85149' : null)
        + row('gniazdko', ({ wl: 'włączone', wyl: 'wyłączone' })[g.stan] || g.powod || 'nieznany');
    } else {
      big = 'wyłączony';
      sub = S.wylaczony_od ? `od ${when(S.wylaczony_od)} (${dur(now() - S.wylaczony_od)}) – nie jest odpytywany (0 W)` : 'nie jest odpytywany';
      if (last) rows = row('ostatnia sesja', `${dur(last.czas_s)} (od ${when(last.start)})`) + row('drukarka', num(last.wh_wyjscie) + ' Wh', '#78c8ff')
        + row('z gniazdka', num(last.wh_wejscie) + ' Wh', '#ffcd5a') + row('bateria na koniec', num(last.ladunek_koniec) + ' %')
        + row('zaniki', String((last.zaniki || []).length)) + row('test', testText(last.test_wynik));
    }
    rows += row('ocena baterii', verdictLong(), VCOL[verdict()] || '#888');
    $('ups-big').textContent = big;
    $('ups-big').style.color = dead() || st === 'wylaczony' ? '#666' : ob ? (meant ? '#f5c518' : '#f85149') : '#eee';
    $('ups-bigsub').textContent = sub;
    $('ups-read').innerHTML = rows;
  }

  // ---- polecenia (te same co na panelu WS)
  const GROUPS = [['Testy', [['test.battery.start.quick', 'Test baterii'],
    ['test.battery.start.deep', 'Test głęboki', 'Głęboki test rozładowuje baterię prawie do końca (kalibracja czasu pracy); drukarka przez ten czas jest na baterii.'],
    ['test.battery.stop', 'Przerwij test'], ['test.panel.start', 'Test diod i brzęczyka']]],
    ['Drukarka (wyjście UPS-a)', [['load.on', 'Włącz drukarkę'], ['load.off', 'Wyłącz drukarkę', 'Trwający wydruk przepadnie.'],
      ['shutdown.reboot', 'Restart drukarki', 'UPS wyłączy wyjście i po chwili je włączy; trwający wydruk przepadnie.']]],
    ['UPS', [['shutdown.return', 'Uśpij teraz'], ['shutdown.stop', 'Odwołaj wyłączenie'],
      ['shutdown.stayoff', 'Wyłącz UPS na stałe', 'Drukarka straci prąd, a UPS włączysz potem tylko guzikiem na nim (gniazdko go nie obudzi).']]]];
  $('ups-cmds').innerHTML = GROUPS.map(([g, list]) => `<div class=note style="margin-top:10px">${esc(g)}</div><div class=${list.length === 4 ? 'two' : 'three'}>` +
    list.map(([c, l, ask]) => `<button data-cmd="${c}" data-label="${esc(l)}"${ask ? ` class=danger data-ask="${esc(ask)}"` : ''}>${esc(l)}</button>`).join('') + '</div>').join('');
  function cmdOk(c) {
    if (!working()) return false;
    const k = cmdsOk(), fl = flags();
    if (k.length && !k.includes(c)) return false;
    if (['test.battery.start.quick', 'test.battery.start.deep', 'test.panel.start'].includes(c) && fl.has('OB')) return false;
    if (c === 'shutdown.return') return S.stan === 'usypianie' && fl.has('OB');
    return true;
  }
  box.querySelectorAll('[data-cmd]').forEach(b => b.addEventListener('click', () => {
    const c = b.dataset.cmd, l = b.dataset.label;
    if (b.dataset.ask && !b.classList.contains('armed')) {
      box.querySelectorAll('button.armed').forEach(x => { x.classList.remove('armed'); x.textContent = x.dataset.label; });
      b.classList.add('armed');
      b.textContent = 'Kliknij ponownie: ' + l;
      msg(l + ': ' + b.dataset.ask + ' Kliknij ponownie, żeby wykonać.');
      clearTimeout(b._t);
      b._t = setTimeout(() => { b.classList.remove('armed'); b.textContent = l; }, 6000);
      return;
    }
    b.classList.remove('armed');
    b.textContent = l;
    post('/api/polecenie', { cmd: c }, l.toLowerCase());
  }));
  function showCmds() { box.querySelectorAll('[data-cmd]').forEach(b => { b.disabled = !cmdOk(b.dataset.cmd); }); }

  // ---- ustawienia
  const SETS = [['input.sensitivity', 'Czułość na zakłócenia sieci', 'sel'], ['ups.beeper.status', 'Alarm dźwiękowy', 'beep'],
    ['opt', 'Wyciszaj alarm przy usypianiu (gniazdkiem)', 'opt'], ['battery.runtime.low', 'Niska bateria: zostało czasu (s)', 'num'],
    ['battery.charge.low', 'Niska bateria: poziom (%)', 'num'], ['battery.charge.warning', 'Ostrzeżenie: poziom baterii (%)', 'num'],
    ['ups.delay.shutdown', 'Opóźnienie wyłączenia przy usypianiu (s)', 'num'], ['ups.delay.start', 'Opóźnienie włączenia wyjścia (s)', 'num']];
  const SENS = { low: 'niska', medium: 'średnia', normal: 'średnia', high: 'wysoka' };
  let setShape = '';
  function showSets() {
    const u = (S && S.ustawienia) || {}, k = cmdsOk();
    const shape = SETS.map(([key]) => key + ':' + (key === 'opt' ? 1 : u[key] ? (u[key].dozwolone || []).join('/') + (u[key].zapis ? 'w' : 'r') : '-')).join('|');
    if (shape !== setShape) {
      setShape = shape;
      $('ups-sets').innerHTML = SETS.map(([key, label, kind]) => {
        if (key !== 'opt' && !u[key]) return '';
        let ctl;
        if (kind === 'sel') {
          const vals = (u[key].dozwolone || ['low', 'medium', 'high']).slice().sort((a, b) => ['low', 'medium', 'normal', 'high'].indexOf(a) - ['low', 'medium', 'normal', 'high'].indexOf(b));
          ctl = `<select data-set="${key}">${vals.map(v => `<option value="${esc(v)}">${esc(SENS[v] || v)}</option>`).join('')}</select>`;
        } else if (kind === 'beep') ctl = `<div class=three><button data-beep=enable>włącz</button><button data-beep=disable>wyłącz</button><button data-beep=mute>wycisz teraz</button></div>`;
        else if (kind === 'opt') ctl = `<select data-opt=1><option value=1>tak – bez piszczenia</option><option value=0>nie</option></select>`;
        else ctl = `<input type=number data-set="${key}" step=1${u[key].zakres ? ` min=${u[key].zakres[0]} max=${u[key].zakres[1]}` : ''}>`;
        return `<div class=row><label>${esc(label)} <span class=val id="ups-v-${key.replace(/\./g, '-')}" style="color:#f5c518"></span></label>${ctl}</div>`;
      }).join('');
      box.querySelectorAll('select[data-set]').forEach(el => el.addEventListener('change', () =>
        post('/api/ustaw', { zmienna: el.dataset.set, wartosc: el.value }, 'czułość: ' + (SENS[el.value] || el.value))));
      box.querySelectorAll('input[data-set]').forEach(el => el.addEventListener('change', () => {
        if (el.value === '') return;
        post('/api/ustaw', { zmienna: el.dataset.set, wartosc: el.value }, SETS.find(x => x[0] === el.dataset.set)[1].toLowerCase() + ' = ' + el.value);
      }));
      box.querySelectorAll('[data-beep]').forEach(el => el.addEventListener('click', () => {
        const kk = cmdsOk(), b = el.dataset.beep;
        const c = b === 'mute' ? 'beeper.mute' : b === 'enable' ? (kk.length && !kk.includes('beeper.enable') ? 'beeper.on' : 'beeper.enable')
          : (kk.length && !kk.includes('beeper.disable') ? 'beeper.off' : 'beeper.disable');
        post('/api/polecenie', { cmd: c }, b === 'mute' ? 'wyciszam alarm' : b === 'enable' ? 'alarm włączony' : 'alarm wyłączony');
      }));
      box.querySelectorAll('[data-opt]').forEach(el => el.addEventListener('change', () =>
        post('/api/opcja', { klucz: 'wycisz_przy_usypianiu', wartosc: el.value }, 'wyciszanie przy usypianiu: ' + (el.value === '1' ? 'tak' : 'nie'))));
    }
    const w = working();
    SETS.forEach(([key, , kind]) => {
      const lab = $('ups-v-' + key.replace(/\./g, '-'));
      if (key === 'opt') {
        const el = box.querySelector('[data-opt]');
        if (el && document.activeElement !== el) el.value = S && S.opcje && S.opcje.wycisz_przy_usypianiu === false ? '0' : '1';
        if (el) el.disabled = dead();
        return;
      }
      const x = u[key];
      if (!x || !lab) return;
      const v = x.wartosc;
      lab.textContent = v == null ? '' : kind === 'sel' ? (SENS[v] || v) : kind === 'beep' ? ({ enabled: 'włączony', disabled: 'wyłączony', muted: 'wyciszony' })[v] || v
        : key === 'battery.runtime.low' ? dur(+v) : v + (key.includes('charge') ? ' %' : ' s');
      if (kind === 'beep') {
        box.querySelectorAll('[data-beep]').forEach(b => { b.disabled = !w || (k.length && !k.some(c => c.startsWith('beeper.'))); });
        return;
      }
      const el = box.querySelector(`[data-set="${key}"]`);
      if (!el) return;
      if (document.activeElement !== el && v != null) el.value = v;
      el.disabled = !w || !x.zapis;
    });
    $('ups-setnote').textContent = dead() ? 'Skrypt ups.py nie działa.' : w ? 'Ustawienia zapisują się w samym UPS-ie i zostają po jego wyłączeniu.'
      : 'UPS wyłączony – widać ostatnie znane wartości; zmienić je można, gdy UPS pracuje.';
  }

  // ---- wykresy (minuty z ups-historia.json): 5 jeden pod drugim, jeden przelacznik zakresu dla wszystkich (12.12)
  const SERIE = [['napięcie sieci', 'V'], ['moc: drukarka i z gniazdka', 'W'], ['bateria', '%'], ['napięcie baterii', 'V'], ['temperatura baterii', '°C']];
  $('ups-charts').innerHTML = SERIE.map(([t, u], i) =>
    `<div class=ct>${esc(t)} <span class=u>(${esc(u)})</span></div><canvas data-ser=${i}></canvas><div class=note data-cnote=${i}></div>`).join('');
  let rng = 0;
  try { rng = Math.min(3, Math.max(0, Math.round(+localStorage.getItem('ups-rng') || 0))); } catch { /* bez pamieci przegladarki */ }
  const segBtns = [...$('ups-rng').querySelectorAll('button')];
  const showSeg = () => segBtns.forEach(b => b.classList.toggle('on', +b.dataset.r === rng));
  segBtns.forEach(b => b.addEventListener('click', () => {
    rng = +b.dataset.r;
    try { localStorage.setItem('ups-rng', String(rng)); } catch { /* jw. */ }
    showSeg(); charts();
  }));
  showSeg();
  // tlo przyklejonego paska = tlo strony (wykresy przewijane pod nim nie przeswituja)
  for (let p = box.parentElement; p; p = p.parentElement) {
    const c = getComputedStyle(p).backgroundColor;
    if (c && c !== 'transparent' && !/^rgba\(.*,\s*0\)$/.test(c)) { box.style.setProperty('--ups-bg', c); break; }
  }

  function charts() {
    const n = now(), wrap = $('ups-charts');
    let from, to, span;
    if (rng === 0) {
      const s = (S && S.sesja) || (S && S.ostatnia_sesja);
      if (!s || !s.start) { $('ups-span').textContent = `Jeszcze nie było sesji – wykresy pokażą się po włączeniu gniazdka „${PLUG}”.`; wrap.style.display = 'none'; return; }
      from = s.start; to = S.sesja ? n : (s.koniec || n);
      if (to - from < 600) to = from + 600;
      span = S.sesja ? `sesja od ${when(from)}` : `ostatnia sesja (${when(from)})`;
    } else { from = n - [0, 86400, 7 * 86400, 30 * 86400][rng]; to = n; span = ['', 'ostatnie 24 h', 'ostatnie 7 dni', 'ostatnie 30 dni'][rng]; }
    const vis = hist.filter(m => m.t >= from - 60 && m.t <= to);
    if (!vis.length) { $('ups-span').textContent = `${span}: brak odczytów – UPS pracuje tylko podczas druku.`; wrap.style.display = 'none'; return; }
    wrap.style.display = '';
    $('ups-span').textContent = span + (rng ? ' · przerwy na wykresach = UPS był wyłączony' : '');
    wrap.querySelectorAll('canvas').forEach(cv => chart(cv, +cv.dataset.ser, vis, from, to, n));
  }

  function chart(cv, ser, vis, from, to, n) {
    const note = $('ups-charts').querySelector(`[data-cnote="${ser}"]`);
    const dpr = window.devicePixelRatio || 1, W = cv.clientWidth, H = cv.clientHeight || 170;
    if (!W) return;
    cv.width = W * dpr; cv.height = H * dpr;
    const g = cv.getContext('2d');
    g.setTransform(dpr, 0, 0, dpr, 0, 0);
    g.clearRect(0, 0, W, H);
    const key = ['vin', 'w', 'ld', 'vb', 'tb'][ser], unit = ['V', 'W', '%', 'V', '°C'][ser];
    const vals = vis.map(m => m[key]).filter(v => v != null);
    let all = vals.slice();
    if (ser === 0) vis.forEach(m => { if (m.vmin != null) all.push(m.vmin); if (m.vmax != null) all.push(m.vmax); });
    if (ser === 1) vis.forEach(m => { if (m.pw != null) all.push(m.pw); });
    let lo, hi;
    if (ser === 2) { lo = 0; hi = 100; }
    else {
      lo = all.length ? Math.min(...all) : 0; hi = all.length ? Math.max(...all) * (ser === 1 ? 1.1 : 1) : 10;
      if (ser === 1) lo = 0;
      const minSpan = [10, 10, 0, 1, 4][ser];
      if (hi - lo < minSpan) { const c = (hi + lo) / 2; lo = ser === 1 ? 0 : c - minSpan / 2; hi = ser === 1 ? Math.max(hi, minSpan) : c + minSpan / 2; }
      let step = 1;
      outer: for (let e = -2; e <= 6; e++) for (const f of [1, 2, 2.5, 5]) { step = f * 10 ** e; const l = Math.floor(lo / step + 1e-9) * step; if (l + 4 * step >= hi - 1e-9) { lo = l; hi = l + 4 * step; break outer; } }
    }
    const L = 38, R = W - 8, Tp = 10, B = H - 22;
    const X = t => L + (R - L) * (t - from) / (to - from), Y = v => B - (B - Tp) * Math.min(1.02, Math.max(-0.02, (v - lo) / (hi - lo)));
    g.font = '11px system-ui,sans-serif';
    g.strokeStyle = '#333'; g.fillStyle = '#888'; g.lineWidth = 1;
    for (let i = 0; i <= 4; i++) {
      const y = B - (B - Tp) * i / 4, v = lo + (hi - lo) * i / 4;
      g.beginPath(); g.moveTo(L, y); g.lineTo(R, y); g.stroke();
      g.fillText(num(v, (hi - lo) / 4 < 1 ? 1 : 0), 2, y + 4);
    }
    const ticks = [];
    if (rng === 0) for (let i = 0; i <= 4; i++) { const t = from + (to - from) * i / 4, d = new Date(t * 1000); ticks.push([t, pad(d.getHours()) + ':' + pad(d.getMinutes())]); }
    else if (rng === 1) for (let h = 24; h >= 0; h -= 6) { const t = n - h * 3600, d = new Date(t * 1000); ticks.push([t, h ? pad(d.getHours()) + ':' + pad(d.getMinutes()) : 'teraz']); }
    else for (let dd = rng === 2 ? 7 : 30; dd >= 0; dd -= rng === 2 ? 1 : 5) { const t = n - dd * 86400, d = new Date(t * 1000); ticks.push([t, dd ? pad(d.getDate()) + '.' + pad(d.getMonth() + 1) : 'teraz']); }
    ticks.forEach(([t, lab]) => { const x = X(t); g.beginPath(); g.moveTo(x, Tp); g.lineTo(x, B); g.stroke(); g.fillText(lab, Math.min(Math.max(x - 14, L - 10), R - 30), H - 6); });
    if (vals.length < 2) { note.textContent = 'brak odczytów w tym czasie'; return; }
    // minuty -> kolumny pikseli (srednia), przerwa > 5 min bez laczenia
    function runs(get, lo2, hi2) {
      const out = []; let run = null, col = null, sum = 0, cnt = 0, mn = Infinity, mx = -Infinity, prev = null;
      const flush = () => { if (cnt && run) run.push([col, sum / cnt, mn, mx]); sum = 0; cnt = 0; mn = Infinity; mx = -Infinity; };
      for (const m of vis) {
        const v = get(m);
        if (v == null) continue;
        if (!run || m.t - prev > 300) { flush(); run = []; out.push(run); col = null; }
        const c = Math.round(X(m.t));
        if (c !== col) { flush(); col = c; }
        sum += v; cnt++; mn = Math.min(mn, lo2 ? lo2(m) ?? v : v); mx = Math.max(mx, hi2 ? hi2(m) ?? v : v); prev = m.t;
      }
      flush();
      return out;
    }
    const line = (rs, color, fill) => rs.forEach(r => {
      if (r.length < 2) { g.fillStyle = color; g.fillRect(r[0][0] - 1, Y(r[0][1]) - 1, 3, 3); return; }
      if (fill) { g.beginPath(); g.moveTo(r[0][0], B); r.forEach(p => g.lineTo(p[0], Y(p[1]))); g.lineTo(r[r.length - 1][0], B); g.closePath(); g.fillStyle = fill; g.fill(); }
      g.beginPath(); r.forEach((p, i) => i ? g.lineTo(p[0], Y(p[1])) : g.moveTo(p[0], Y(p[1]))); g.strokeStyle = color; g.lineWidth = 1.6; g.stroke();
    });
    if (ser === 0) runs(m => m.vin, m => m.vmin, m => m.vmax).filter(r => r.length >= 2).forEach(r => {
      g.beginPath(); r.forEach((p, i) => i ? g.lineTo(p[0], Y(p[3])) : g.moveTo(p[0], Y(p[3]))); r.slice().reverse().forEach(p => g.lineTo(p[0], Y(p[2])));
      g.closePath(); g.fillStyle = 'rgba(120,200,255,.18)'; g.fill();
    });
    line(runs(m => m[key]), ser === 4 ? '#ffcd5a' : '#78c8ff', ser === 1 ? 'rgba(120,200,255,.2)' : null);
    if (ser === 1) line(runs(m => m.pw), '#ffcd5a', null);
    const f = v => num(v, ser === 3 ? 1 : 0);
    const avg = a => a.reduce((x, y) => x + y, 0) / a.length;
    const pws = vis.map(m => m.pw).filter(v => v != null);
    note.innerHTML = ser === 1
      ? `<span style="color:#78c8ff">drukarka</span> śr. ${f(avg(vals))} W` + (pws.length ? ` · <span style="color:#ffcd5a">z gniazdka (z UPS-em)</span> śr. ${f(avg(pws))} W` : '')
      : `min ${f(Math.min(...vals))} · śr. ${f(avg(vals))} · max ${f(Math.max(...vals))} ${unit}` + (ser === 0 ? ' (pasmo: min–max w minucie)' : '');
  }
  $('ups-det').addEventListener('toggle', () => { if ($('ups-det').open) { loadHist(); charts(); } });
  window.addEventListener('resize', () => { if ($('ups-det').open) charts(); });

  // ---- historia
  function showHistory() {
    let n = 0, secs = 0, wo = 0, wi = 0, z = 0;
    sess.forEach(s => { n++; secs += s.czas_s || 0; wo += s.wh_wyjscie || 0; wi += s.wh_wejscie || 0; z += (s.zaniki || []).length; });
    $('ups-tot').innerHTML = n ? `Sesje druku: ${n} · razem ${dur(secs)} · drukarka ${num(wo / 1000, 2)} kWh · z gniazdka ${num(wi / 1000, 2)} kWh<br>` +
      `<span style="color:#ffcd5a">Straty samego UPS-a: ${num(Math.max(0, wi - wo) / 1000, 2)} kWh${wi ? ` (${num((wi - wo) / wi * 100)} %)` : ''}</span> · zaniki prądu: ${z}`
      : 'Jeszcze żadnej sesji druku – podsumowania pojawią się po pierwszym wyłączeniu UPS-a.';
    const v = verdict(), why = (S && S.ocena && S.ocena.powody) || [];
    $('ups-oc').innerHTML = `<b style="color:${VCOL[v] || '#888'}">Ocena baterii: ${esc(verdictLong())}</b>` + why.map(p => '<br>• ' + esc(p)).join('');
    $('ups-sess').innerHTML = sess.length ? sess.slice().reverse().map(s => `<tr><td>${esc(when(s.start))}</td><td>${esc(dur(s.czas_s))}</td>` +
      `<td style="color:#78c8ff">${num(s.wh_wyjscie)} Wh</td><td>bat. min ${num(s.ladunek_min)} %</td><td style="color:#888">${esc(s.koniec_powod)}</td></tr>`).join('')
      : '<tr><td>–</td></tr>';
    const col = k => ['blad', 'alarm', 'zanik'].includes(k) ? '#f85149' : ['polecenie', 'ustawienie', 'test'].includes(k) ? '#78c8ff' : '#ccc';
    $('ups-ev').innerHTML = evs.length ? evs.slice().reverse().map(e => `<tr><td>${esc(when(e.t))}</td><td style="color:${col(e.rodzaj)}">${esc(e.tekst)}</td></tr>`).join('')
      : '<tr><td>–</td></tr>';
  }

  // ---- odswiezanie
  async function stan() {
    try {
      const r = await fetch(base + '/api/stan', { cache: 'no-store' });
      S = await r.json();
    } catch { S = null; }
    showStatus();
    if (!S) { $('ups-stat').innerHTML = '<span class=dot style="background:#f85149"></span><b>UPS panel sterowania</b>: skrypt ups.py nie odpowiada (port 7807)'; return; }
    showReadings(); showCmds(); showSets();
    if ($('ups-det').open && now() - lastHist > 60) loadHist();
  }
  async function loadHist() {
    lastHist = now();
    try {
      const [h, s, e] = await Promise.all([
        fetch(base + '/api/historia?od=' + (histT + 1), { cache: 'no-store' }).then(r => r.json()),
        fetch(base + '/api/sesje?n=50', { cache: 'no-store' }).then(r => r.json()),
        fetch(base + '/api/zdarzenia?n=60', { cache: 'no-store' }).then(r => r.json())]);
      if (h.length) { hist = hist.concat(h); histT = hist[hist.length - 1].t; const g = now() - 31 * 86400; hist = hist.filter(m => m.t >= g); }
      sess = s; evs = e;
      showHistory(); charts();
    } catch { /* nastepnym razem */ }
  }
  stan();
  setInterval(stan, 3000);
})();

'use strict';
// Everything that comes from the server is put in the page as text, never as HTML: rows and device names are written by others.
const icons = {
  Conflicts: 'M6 8.5c0 4 6 3.5 6 8M18 8.5c0 4-6 3.5-6 8M8.5 6a2.5 2.5 0 1 1-5 0 2.5 2.5 0 0 1 5 0zM20.5 6a2.5 2.5 0 1 1-5 0 2.5 2.5 0 0 1 5 0zM14.5 19a2.5 2.5 0 1 1-5 0 2.5 2.5 0 0 1 5 0z',
  Nodes: 'M5 4h14a2 2 0 0 1 2 2v3a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2zM5 13h14a2 2 0 0 1 2 2v3a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-3a2 2 0 0 1 2-2zM7 7.5h.01M7 16.5h.01',
  Agent: 'M12 3v3M5 9a3 3 0 0 1 3-3h8a3 3 0 0 1 3 3v7a3 3 0 0 1-3 3H8a3 3 0 0 1-3-3zM9.5 12v1.5M14.5 12v1.5',
  Policy: 'M4 7h10M18 7h2M4 17h2M10 17h10M18 7a2 2 0 1 1-4 0 2 2 0 0 1 4 0zM10 17a2 2 0 1 1-4 0 2 2 0 0 1 4 0z',
  History: 'M12 7v5l3 2M21 12a9 9 0 1 1-18 0 9 9 0 0 1 18 0z',
  Device: 'M8 3h8a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H8a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2zM11 17.5h2',
  Logo: 'M4 12a8 8 0 0 1 14-5.3L20 9M20 4v5h-5M20 12a8 8 0 0 1-14 5.3L4 15M4 20v-5h5',
  Done: 'M4 12.5l5 5L20 6.5'
};
const icon = (name, size = 16) => {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg'), path = document.createElementNS(svg.namespaceURI, 'path');
  for (const [k, v] of Object.entries({ width: size, height: size, viewBox: '0 0 24 24', 'aria-hidden': 'true' })) svg.setAttribute(k, v);
  path.setAttribute('d', icons[name]);
  svg.append(path);
  return svg;
};
function h(tag, props, ...children) {
  const element = document.createElement(tag);
  for (const [key, value] of Object.entries(props || {})) {
    if (value === undefined || value === null || value === false) continue;
    if (key.startsWith('on')) element.addEventListener(key.slice(2), value);
    else if (key === 'class') element.className = value;
    else element.setAttribute(key, value === true ? '' : value);
  }
  element.append(...children.flat(Infinity).filter((c) => c !== null && c !== undefined && c !== false));
  return element;
}
const $ = (id) => document.getElementById(id);
const plural = (n, one, many = one + 's') => `${n.toLocaleString('en')} ${n === 1 ? one : many}`;
const size = (bytes) => bytes < 1024 ? `${bytes} B` : bytes < 1048576 ? `${(bytes / 1024).toFixed(1)} KB` : `${(bytes / 1048576).toFixed(1)} MB`;
const utc = (text) => new Date(/Z|[+-]\d\d:\d\d$/.test(text) ? text : text + 'Z');
function ago(text) {
  if (!text) return 'Never';
  const minutes = Math.floor((Date.now() - utc(text)) / 60000);
  if (minutes < 1) return 'Just now';
  if (minutes < 60) return `${minutes} min ago`;
  if (minutes < 1440) return `${Math.floor(minutes / 60)} h ago`;
  return minutes < 43200 ? `${plural(Math.floor(minutes / 1440), 'day')} ago` : utc(text).toLocaleDateString();
}
const exact = (text) => text ? utc(text).toLocaleString() : undefined;

const types = {
  SameField: 'Same field changed twice', EditedAfterDelete: 'Changed after it was deleted', DeletedAfterEdit: 'Deleted after somebody changed it', DeletedWhileUsed: 'Deleted while in use',
  DuplicateKey: 'Two new rows with the same key', MissingRelated: 'Needs a row that is not there', MissingRow: 'The row is not there', ClosedRecord: 'The record is closed',
  LateChange: 'Arrived too late', Application: 'Held by the app'
};
const state = { nodes: [], canAdd: false, node: null, page: 'Conflicts', id: null, picks: {}, waiting: 0, drawn: '' };
const pages = ['Conflicts', 'Nodes', 'Agent', 'Policy', 'History'];

async function api(path, body) {
  const response = await fetch('api/' + path, body === undefined ? {} : { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Sync-Console': '1' }, body: JSON.stringify(body) });
  const text = await response.text();
  let data = null;
  try { data = text ? JSON.parse(text) : null; } catch { /* Not from the console, for example a login page. */ }
  if (!response.ok) throw new Error((data && data.message) || (response.status === 401 ? 'Your login has ended. Reload the page.' : !data && text && text.length < 400 ? text : `The server answered ${response.status}.`));
  if (text && data === null && text.trim() !== 'null') throw new Error('Your login has ended. Reload the page.');
  return data;
}
const nodeApi = (path, body) => api(`nodes/${encodeURIComponent(state.node)}/${path}`, body);

let toastTimer;
function toast(text, bad) {
  const element = $('toast');
  element.textContent = text;
  element.className = bad ? 'bad' : '';
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => { element.textContent = ''; }, bad ? 9000 : 4000);
}
/** Runs an action of a button once, says what went wrong, and draws the page again. */
const act = (run, done) => async (event) => {
  const button = event.currentTarget;
  button.disabled = true;
  try {
    const result = await run();
    if (result === false) return;
    if (done) toast(typeof done === 'function' ? done(result) : done);
    await draw(true);
  } catch (error) {
    toast(error.message, true);
  } finally {
    button.disabled = false;
  }
};
/** Asks before something that matters. Resolves to the values of the inputs, or false. */
function ask({ title, text, inputs = [], action, danger }) {
  return new Promise((resolve) => {
    const fields = inputs.map((i) => [i.name, h('input', { type: i.type || 'text', value: i.value, min: i.min, max: i.max, required: i.required, maxlength: 200 }), i.label]);
    const dialog = h('dialog', { 'aria-labelledby': 'dialog-title', onclose: () => { dialog.remove(); resolve(dialog.returnValue === 'yes' ? Object.fromEntries(fields.map(([n, input]) => [n, input.value])) : false); } },
      h('form', { method: 'dialog' }, h('div', { class: 'stack' }, h('h2', { id: 'dialog-title' }, title), text && h('p', { class: 'muted' }, text)),
        fields.map(([, input, label]) => h('label', {}, label, input)),
        h('div', { class: 'row' }, h('button', { class: 'btn', value: 'no', formnovalidate: true, type: 'submit' }, 'Cancel'), h('button', { class: 'btn ' + (danger ? 'danger' : 'main'), value: 'yes', type: 'submit' }, action))));
    document.body.append(dialog);
    dialog.showModal();
    if (fields.length === 0) dialog.querySelector('.btn:last-child').focus(); else fields[0][1].focus();
  });
}

const link = (page, id) => `#/${encodeURIComponent(state.node || '')}/${page}${id ? '/' + encodeURIComponent(id) : ''}`;
function readAddress() {
  const [node, page, id] = location.hash.replace(/^#\//, '').split('/').map(decodeURIComponent);
  state.node = state.nodes.some((n) => n.id === node) ? node : state.nodes[0] ? state.nodes[0].id : null;
  state.page = pages.includes(page) ? page : 'Conflicts';
  state.id = id || null;
}
function drawFrame() {
  $('top').replaceChildren(h('span', { class: 'logo' }, icon('Logo')), h('strong', {}, 'SyncFramework'), h('span', { class: 'muted', 'aria-hidden': 'true' }, '/'),
    state.nodes.length > 1
      ? h('select', { class: 'mono', 'aria-label': 'Node', onchange: (e) => { state.node = e.target.value; location.hash = link(state.page); } }, state.nodes.map((n) => h('option', { value: n.id, selected: n.id === state.node }, n.id)))
      : h('span', { class: 'mono' }, state.node || 'no node'));
  $('nav').replaceChildren(...pages.map((p) => h('a', { href: link(p), 'aria-current': p === state.page && 'page' }, icon(p), h('span', {}, p),
    p === 'Conflicts' && state.waiting > 0 && h('span', { class: 'count', 'aria-label': `${state.waiting} waiting` }, state.waiting > 999 ? '999+' : state.waiting))));
  document.title = `${state.page}${state.node ? ' · ' + state.node : ''}`;
}
const empty = (iconName, title, text, ...more) => h('main', {}, h('div', { class: 'empty' }, icon(iconName, 28), h('h2', {}, title), h('p', { class: 'muted' }, text), ...more));

let turn = 0;
/** Draws the page. A refresh in the background only touches the page when something changed, so it does not take the focus away. */
async function draw(force) {
  const mine = ++turn;
  try {
    const { nodes, canAdd } = await api('nodes');
    Object.assign(state, { nodes, canAdd });
    readAddress();
    const node = nodes.find((n) => n.id === state.node);
    let data = null;
    if (node && node.coordinated) {
      data = await load[state.page]();
      if (state.page !== 'Conflicts') state.waiting = (await nodeApi('conflicts?status=waiting')).length;
    } else if (node && state.page === 'Nodes') data = await load.Nodes();
    if (mine !== turn) return;
    const seen = JSON.stringify([location.hash, nodes, state.waiting, data], (k, v) => k === 'now' ? undefined : v) + Math.floor(Date.now() / 60000);
    if (!force && seen === state.drawn) return;
    state.drawn = seen;
    drawFrame();
    const view = !node ? empty('Nodes', 'No nodes yet', 'A node keeps the changes of one database and passes them on to its devices.', canAdd && addNodeButton())
      : !node.coordinated && state.page !== 'Nodes' ? empty(state.page, 'This node only passes changes on', 'Give it a SyncCoordinator to find conflicts, follow its devices and use policies.')
      : views[state.page](data);
    $('view').replaceChildren(...[view].flat());
  } catch (error) {
    if (mine !== turn) return;
    if (!$('view').firstChild) { drawFrame(); $('view').replaceChildren(empty('Nodes', 'The server does not answer', error.message, h('button', { class: 'btn', onclick: () => draw(true) }, 'Try again'))); }
    else if (force) toast(error.message, true);
  }
}

const load = {
  async Conflicts() {
    const waiting = await nodeApi('conflicts?status=waiting');
    state.waiting = waiting.length;
    const selected = state.id && !waiting.some((c) => c.id === state.id) ? await nodeApi('conflicts/' + encodeURIComponent(state.id)).catch(() => null) : waiting.find((c) => c.id === state.id) || waiting[0] || null;
    return { waiting, selected };
  },
  Nodes: () => nodeApi('overview'),
  Agent: () => nodeApi('agent'),
  Policy: () => nodeApi('policy'),
  async History() { const [events, conflicts] = await Promise.all([nodeApi('events'), nodeApi('conflicts?status=decided')]); return { events, conflicts }; }
};

const shortKey = (key) => /^[0-9a-f]{8}-[0-9a-f-]{27}$/i.test(key) ? key.slice(0, 8) : key;
const rowName = (item) => `${item.table} ${shortKey(item.key)}`;
const statusOf = (c) => c.status === 'Waiting' ? (c.proposal ? ['Proposal ready', 'orange'] : ['Waiting', 'orange']) : c.status === 'Refused' ? ['Refused', 'red'] : ['Resolved', 'green'];
const byWhom = (d) => !d ? '' : d.kind === 'Rule' ? `Rule: ${ruleNames[d.by] || d.by}` : d.kind === 'Agent' ? `Agent (${d.by})` : d.by === 'the console' ? 'A person at the console' : d.by;
const ruleNames = { KeepCurrent: "server's value stays", TakeIncoming: 'last to arrive wins', PreferDevices: 'preferred device wins', policy: 'policy', 'row arrived': 'the missing row arrived' };

/** The side that is picked for a field, or for a whole row when it has no fields to pick. */
function sideOf(conflict, index, field) {
  const picks = state.picks[conflict.id] || {}, from = conflict.decision || conflict.proposal;
  const key = field === null ? 'side' : `${index}/${field}`;
  if (!conflict.decision && picks[key]) return picks[key];
  if (from) return (field !== null && from.fields && from.fields[index] && from.fields[index][field]) || from.side;
  return 'current';
}
const views = {
  Conflicts({ waiting, selected }) {
    const queue = h('section', { class: 'queue', 'aria-label': 'Conflict queue' }, h('header', {}, h('h1', {}, 'Conflicts'), h('div', { class: 'muted' }, waiting.length === 0 ? 'Nothing is waiting' : `${waiting.length} waiting for you`)),
      h('div', { class: 'list' }, (selected && selected.status !== 'Waiting' ? [selected, ...waiting] : waiting).map((c) => {
        const [text, color] = statusOf(c);
        return h('button', { class: 'item', type: 'button', 'aria-pressed': String(selected !== null && c.id === selected.id), onclick: () => { location.hash = link('Conflicts', c.id); } },
          h('span', {}, h('b', {}, rowName(c.items[0]) + (c.items.length > 1 ? ` +${c.items.length - 1}` : '')), h('span', { class: 'age muted', title: exact(c.createdUtc) }, ago(c.createdUtc))),
          h('span', { class: 'muted' }, types[c.items[0].type] || c.items[0].type), h('span', { class: 'dot ' + color }, text));
      })));
    return [queue, selected ? conflictView(selected) : empty('Done', 'All settled', 'New conflicts show up here on their own.', h('a', { href: link('History') }, 'See what was decided'))];
  },

  Nodes(o) {
    const node = state.nodes.find((n) => n.id === state.node), devices = o.devices || [];
    const troubled = devices.filter((d) => d.state !== 'Active');
    const order = { Blocked: 3, Expired: 0, Late: 1, Active: 2 };
    const shown = [...devices].sort((a, b) => order[a.state] - order[b.state]).slice(0, devices.length > 4 ? 3 : 4);
    const buttons = [state.canAdd && addNodeButton(), h('a', { class: 'btn', href: `api/nodes/${encodeURIComponent(state.node)}/deltas`, download: '' }, 'Export deltas')];
    return h('main', {},
      h('div', { class: 'head' }, h('div', {}, h('h1', {}, state.node), h('div', { class: 'muted' }, !node.coordinated ? 'Stores and forwards changes' : troubled.length === 0 ? (devices.length ? 'Every device is up to date with the policy' : 'No device has connected yet') : troubled.length === 1 ? `${troubled[0].identity} is ${troubled[0].state.toLowerCase()}` : `${troubled.length} devices need a look`)), h('div', { class: 'row' }, buttons)),
      h('div', { class: 'card stats' },
        h('div', {}, h('span', { class: 'muted' }, 'Changes stored'), h('strong', {}, o.deltas.toLocaleString('en')), h('span', {}, size(o.bytes))),
        node.coordinated && h('div', {}, h('span', { class: 'muted' }, 'Conflicts'), h('strong', {}, o.waiting.toLocaleString('en')), h('span', {}, o.waiting ? h('a', { href: link('Conflicts') }, 'Review them') : 'Nothing is waiting')),
        node.coordinated && h('div', {}, h('span', { class: 'muted' }, 'Devices'), h('strong', {}, devices.length.toLocaleString('en')), h('span', { class: troubled.length ? 'orange strong' : '' }, troubled.length ? `${troubled.length} not active` : 'All active')),
        h('div', {}, h('span', { class: 'muted' }, 'Snapshot for new devices'), h('strong', { title: o.snapshot && exact(o.snapshot.createdUtc) }, o.snapshot ? ago(o.snapshot.createdUtc) : 'None'),
          h('span', {}, o.snapshot ? `${size(o.snapshot.size)}, ${o.snapshot.newer ? plural(o.snapshot.newer, 'newer change') + ' to pull' : 'complete'}` : 'New devices pull every change'))),
      (o.canBuildSnapshot || (node.coordinated && o.snapshot)) && h('div', { class: 'row' },
        o.canBuildSnapshot && h('button', { class: 'btn small', type: 'button', onclick: act(() => nodeApi('snapshot', { rebuild: false }), 'The snapshot is up to date') }, 'Update snapshot'),
        node.coordinated && o.snapshot && h('button', { class: 'btn small', type: 'button', onclick: act(purge, 'Old changes removed') }, 'Remove old changes…')),
      node.coordinated && devices.length > 0 && h('section', { class: 'card map', 'aria-label': 'Connection map', tabindex: '0' }, h('div', {},
        h('div', { class: 'box hub' }, icon('Nodes', 22), h('span', {}, h('b', { class: 'mono' }, state.node), h('small', { class: 'muted' }, plural(o.deltas, 'change')))), h('div', { class: 'trunk' }),
        h('div', { class: 'branches' }, shown.map((d) => h('div', { class: d.state === 'Active' ? '' : 'off' }, h('div', { class: 'box' }, h('span', { class: deviceState(d)[1] }, icon('Device', 22)), h('span', {}, h('b', { class: 'mono', title: d.identity }, d.identity), h('small', { class: deviceState(d)[1] }, deviceState(d)[0]))))),
          devices.length > shown.length && h('div', {}, h('div', { class: 'box' }, h('span', { class: 'muted strong' }, `and ${devices.length - shown.length} more`)))))),
      node.coordinated && devices.length > 0 && h('div', { class: 'card scroll' }, h('table', {}, h('thead', {}, h('tr', {}, ['Device', 'Status', 'Last push', 'Last pull'].map((t) => h('th', { scope: 'col' }, t)), h('th', { scope: 'col', class: 'num' }, 'Behind'), h('th', { scope: 'col' }, 'App'), h('th', { scope: 'col' }, h('span', { class: 'muted' }, 'Actions')))),
        h('tbody', {}, devices.map((d) => h('tr', {}, h('th', { scope: 'row', class: 'mono' }, d.identity),
          h('td', {}, h('span', { class: 'dot ' + deviceState(d)[1] }, d.state), deviceNotes(d).map((n) => h('div', { class: 'muted' }, n))),
          h('td', { class: 'nowrap', title: exact(d.lastPushUtc) }, ago(d.lastPushUtc)), h('td', { class: 'nowrap', title: exact(d.lastFetchUtc) }, ago(d.lastFetchUtc)), h('td', { class: 'num' }, d.behind.toLocaleString('en')), h('td', {}, d.schemaVersion || '–'),
          h('td', {}, h('div', { class: 'row' }, d.state !== 'Active' && d.state !== 'Blocked' && h('button', { class: 'btn small', type: 'button', 'aria-label': `Extend ${d.identity}`, onclick: act(() => extend(d), `${d.identity} counts as active`) }, 'Extend'),
            d.state === 'Blocked' ? h('button', { class: 'btn small', type: 'button', 'aria-label': `Unblock ${d.identity}`, onclick: act(() => nodeApi('devices/unblock', { device: d.identity }), `${d.identity} can sync again`) }, 'Unblock')
              : h('button', { class: 'btn small', type: 'button', 'aria-label': `Block ${d.identity}`, onclick: act(() => block(d), `${d.identity} is blocked`) }, 'Block')))))))));
  },

  Agent(a) {
    const total = a.rules + a.agent + a.people + a.waiting;
    const parts = [['rules', a.rules, 'settled by rules'], ['agent', a.agent, 'by the agent'], ['people', a.people, 'by people'], ['waiting', a.waiting, 'waiting']];
    const modes = [['Propose', 'Ask me'], ['Decide', 'Agent decides'], ['Off', 'No agent']];
    const bar = h('div', { class: 'bar', 'aria-hidden': 'true' }, parts.filter((p) => p[1]).map(([name, n]) => { const i = h('i', { class: name }); i.style.flex = `${n} 1 0`; return i; }));
    return h('main', {},
      h('div', { class: 'head' }, h('div', {}, h('h1', {}, 'Agent'), h('div', { class: 'muted' }, 'Rules run first. The agent only sees what they cannot settle.')), a.name && h('span', { class: 'tag' }, a.name)),
      !a.name && h('p', { class: 'note' }, 'No agent is connected yet. Add one on the server with AddSyncAgent and AddSyncMaintenance; until then people decide.'),
      h('section', { class: 'card pad', 'aria-label': 'Last 30 days' }, h('h2', {}, `${plural(total, 'conflict')} in the last 30 days`), total > 0 && bar,
        total > 0 && h('div', { class: 'legend' }, parts.map(([name, n, label]) => h('span', { class: name }, h('i'), h('strong', {}, n.toLocaleString('en')), h('span', { class: 'muted' }, label))))),
      h('section', { class: 'stack' }, h('h2', {}, 'What it may do, by table'),
        a.tables.length === 0 ? h('p', { class: 'muted' }, 'Tables show up here when the policy names them or a conflict happens in them.')
          : h('div', { class: 'card scroll' }, h('table', {}, h('thead', {}, h('tr', {}, h('th', { scope: 'col' }, 'Table'), h('th', { scope: 'col' }, 'Rule'), h('th', { scope: 'col' }, 'If the rule is not enough'))),
            h('tbody', {}, a.tables.map((t) => h('tr', {}, h('th', { scope: 'row', class: 'mono' }, t.table), h('td', {}, t.rule),
              h('td', {}, h('div', { class: 'seg', role: 'group', 'aria-label': t.table }, modes.map(([mode, label]) => h('button', { type: 'button', 'aria-pressed': String(t.mode === mode), onclick: act(() => t.mode === mode ? false : nodeApi('agent', { table: t.table, mode }), `${t.table}: ${label.toLowerCase()}`) }, label)))))))))),
      h('section', { class: 'stack' }, h('h2', {}, 'Recent decisions'), decisions(a.decisions)));
  },

  Policy(p) {
    return h('main', {}, h('div', { class: 'head' }, h('div', {}, h('h1', {}, p.name || 'Shared policy'), h('div', { class: 'muted' }, p.name ? 'This node has a special policy. What it does not set comes from the shared one.' : 'This node uses the policy that all nodes share.')), h('span', { class: 'tag' }, `Version ${p.version}`)),
      h('div', { class: 'card scroll' }, h('table', {}, h('thead', {}, h('tr', {}, ['Setting', 'Value', 'Comes from'].map((t) => h('th', { scope: 'col' }, t)))),
        h('tbody', {}, p.settings.map((s) => h('tr', {}, h('th', { scope: 'row' }, s.setting), h('td', {}, words(s.value)), h('td', {}, h('span', { class: 'tag' + (s.source === 'default' ? '' : ' set') }, s.source))))))));
  },

  History({ events, conflicts }) {
    return h('main', {}, h('div', {}, h('h1', {}, 'History'), h('div', { class: 'muted' }, 'What was decided, and what happened to the devices.')),
      h('section', { class: 'stack' }, h('h2', {}, 'Decisions'), decisions(conflicts)),
      h('section', { class: 'stack' }, h('h2', {}, 'Events'), events.length === 0 ? h('p', { class: 'muted' }, 'Nothing happened yet.')
        : h('div', { class: 'card scroll' }, h('table', {}, h('thead', {}, h('tr', {}, ['When', 'Device', 'What'].map((t) => h('th', { scope: 'col' }, t)))),
          h('tbody', {}, events.map((e) => h('tr', {}, h('td', { class: 'nowrap muted', title: exact(e.utc) }, ago(e.utc)), h('td', { class: 'mono' }, e.device || '–'), h('td', {}, e.text))))))));
  }
};
const words = (value) => ({ Ask: 'Ask', KeepCurrent: "The server's value stays", TakeIncoming: 'The last to arrive wins', PreferDevices: 'The preferred device wins', Propose: 'Proposes, a person approves', Decide: 'Decides', Off: 'Off', Required: 'Required', Warn: 'Warn', Accept: 'Accept', Hold: 'Hold for a decision', Refuse: 'Refuse' })[value] || value;

function decisions(list) {
  if (list.length === 0) return h('p', { class: 'muted' }, 'Nothing was decided yet.');
  return h('div', { class: 'card scroll' }, h('table', {}, h('thead', {}, h('tr', {}, ['When', 'Row', 'Problem', 'Result', 'Decided by'].map((t) => h('th', { scope: 'col' }, t)))),
    h('tbody', {}, list.map((c) => h('tr', {}, h('td', { class: 'nowrap muted', title: exact(c.decision && c.decision.decidedUtc) }, ago(c.decision ? c.decision.decidedUtc : c.createdUtc)),
      h('td', {}, h('a', { href: link('Conflicts', c.id) }, rowName(c.items[0]) + (c.items.length > 1 ? ` +${c.items.length - 1}` : ''))), h('td', {}, types[c.items[0].type]), h('td', {}, outcome(c)), h('td', { class: 'muted' }, byWhom(c.decision)))))));
}
function outcome(c) {
  if (c.status === 'Refused') return `Refused the change of ${c.device}`;
  const sides = new Set(c.items.flatMap((item, i) => (item.byField ? item.fields.map((f) => f.name) : [null]).map((f) => sideOf({ ...c, proposal: null }, i, f))));
  return sides.size > 1 ? 'Used some of each' : sides.has('incoming') ? `Took the change of ${c.device}` : 'Kept the version of the server';
}

function conflictView(c) {
  const open = c.status === 'Waiting', picks = state.picks[c.id] || (state.picks[c.id] = {});
  const pick = (key, side) => () => { picks[key] = side; const focus = document.activeElement && document.activeElement.dataset.key; draw(true).then(() => { const again = [...document.querySelectorAll('[data-key]')].find((e) => e.dataset.key === focus); if (again) again.focus(); }); };
  const wholeRows = c.items.some((i) => !i.byField);
  async function apply() {
    const side = wholeRows ? sideOf(c, 0, null) : 'current';
    const fields = c.items.map((item, i) => item.byField ? Object.fromEntries(item.fields.map((f) => [f.name, sideOf(c, i, f.name)])) : null);
    await nodeApi(`conflicts/${encodeURIComponent(c.id)}/decision`, { side, fields });
    delete state.picks[c.id];
    state.id = null;
    history.replaceState(null, '', link('Conflicts'));
  }
  const proposal = c.proposal && open && h('section', { class: 'card proposal', 'aria-label': 'Agent proposal' }, h('span', { class: 'badge' }, icon('Agent', 20)),
    h('div', {}, h('small', { class: 'muted' }, `Proposal of ${c.proposal.by}`), h('p', { class: 'big' }, outcome({ ...c, status: 'Resolved', decision: c.proposal }).replace('Took', 'Take').replace('Kept', 'Keep').replace('Used', 'Use')), h('p', { class: 'muted' }, c.proposal.reason)));
  const note = !c.proposal && c.agentNote && open && h('section', { class: 'card proposal' }, h('span', { class: 'badge quiet' }, icon('Agent', 20)), h('div', {}, h('small', { class: 'muted' }, 'The agent left this to you'), h('p', {}, c.agentNote)));
  const decided = c.decision && h('section', { class: 'card proposal' }, h('span', { class: 'badge' }, icon(c.decision.kind === 'Agent' ? 'Agent' : 'Done', 20)),
    h('div', {}, h('small', { class: 'muted' }, `${byWhom(c.decision)}, ${ago(c.decision.decidedUtc).toLowerCase()}`), h('p', { class: 'big' }, outcome(c)), c.decision.reason && h('p', { class: 'muted' }, c.decision.reason)));
  return h('main', {},
    h('div', { class: 'head' }, h('div', {}, h('h1', {}, rowName(c.items[0])), h('div', { class: 'muted' }, `Changed by ${c.device}, ${ago(c.createdUtc).toLowerCase()}${c.late ? ', after it was away' : ''}`)),
      open && h('div', { class: 'row' }, h('button', { class: 'btn', type: 'button', onclick: () => { delete state.picks[c.id]; draw(true); } }, 'Reset'), h('button', { class: 'btn main', type: 'button', onclick: act(apply, 'Applied. Every device gets it with its next pull.') }, 'Apply result'))),
    proposal, note, decided,
    c.items.map((item, i) => itemView(c, item, i, open, pick)),
    h('p', { class: 'muted' }, open ? `Until you decide, every device has the version of the server, ${c.device} too.` : `Policy ${c.policy || 'shared'}, version ${c.policyVersion}.`));
}
function itemView(c, item, i, open, pick) {
  const same = item.byField ? null : sideOf(c, i, null);
  const deletes = item.operation === 'Delete';
  const cell = (side, f) => {
    const key = item.byField ? `${i}/${f.name}` : 'side', chosen = (item.byField ? sideOf(c, i, f.name) : same) === side;
    const value = side === 'incoming' ? f.incoming : f.current;
    const label = side === 'incoming' ? (deletes ? 'deleted' : value === null ? f.current : value) : item.currentExists ? value : item.hasCurrent ? 'deleted' : 'not there';
    return h('td', { class: 'pick' }, h('button', { type: 'button', class: side === 'incoming' ? 'in' : 'cur', 'aria-pressed': String(chosen), 'aria-label': `${f.name}: ${label === null ? 'not there' : label}, from ${side === 'incoming' ? c.device : 'the server'}`, 'data-key': `${key}/${f.name}/${side}`, disabled: !open, onclick: pick(key, side) }, label === null ? '–' : label));
  };
  const result = (f) => {
    if (!open) return item.hasResult ? f.result : 'not there';
    const side = item.byField ? sideOf(c, i, f.name) : same;
    if (side === 'incoming') return deletes ? 'deleted' : f.incoming === null ? f.current : f.incoming;
    return item.currentExists ? f.current : item.hasCurrent ? 'deleted' : 'not there';
  };
  const fields = item.fields.length ? item.fields : [{ name: 'Row', original: null, incoming: deletes ? null : 'exists', current: item.currentExists ? 'exists' : null, result: 'exists' }];
  return h('section', { class: 'card scroll', 'aria-label': rowName(item) },
    h('div', { class: 'caption' }, h('h2', {}, c.items.length > 1 ? `${rowName(item)}: ${types[item.type].toLowerCase()}` : types[item.type]), h('div', { class: 'muted' }, item.reason)),
    h('table', { class: 'fields' }, h('thead', {}, h('tr', {}, h('th', { scope: 'col' }, 'Field'), h('th', { scope: 'col', class: 'first' }, 'Before'),
      h('th', { scope: 'col', class: 'device' }, h('span', {}, icon('Device'), c.device)), h('th', { scope: 'col', class: 'server' }, h('span', {}, icon('Nodes'), 'Server')), h('th', { scope: 'col', class: 'result' }, 'Result'))),
      h('tbody', {}, fields.map((f) => h('tr', {}, h('th', { scope: 'row' }, f.name), h('td', { class: 'first muted' }, f.original === null ? '–' : f.original), cell('incoming', f), cell('current', f), h('td', { class: 'result' }, result(f) === null ? '–' : result(f)))))));
}

function deviceState(d) {
  if (d.state === 'Blocked') return ['Blocked', 'red'];
  if (d.state === 'Expired') return ['Away for too long', 'orange'];
  if (d.state === 'Late') return ['Late', 'orange'];
  return d.behind ? [`${plural(d.behind, 'change')} behind`, 'blue'] : ['Up to date', 'green'];
}
function deviceNotes(d) {
  const notes = [];
  if (d.blockedReason) notes.push(d.blockedReason);
  if (d.needsSnapshot) notes.push('Must start from a snapshot');
  if (d.clockIsWrong) notes.push(`Clock ${Math.round(Math.abs(d.clockDifferenceSeconds) / 60)} min ${d.clockDifferenceSeconds > 0 ? 'ahead' : 'behind'}`);
  if (d.extendedUntilUtc && utc(d.extendedUntilUtc) > new Date()) notes.push(`Extended until ${utc(d.extendedUntilUtc).toLocaleDateString()}`);
  return notes;
}
async function block(d) {
  const answer = await ask({ title: `Block ${d.identity}?`, text: 'It cannot push or pull until you unblock it. What it did not send yet stays on it.', inputs: [{ name: 'reason', label: 'Reason' }], action: 'Block', danger: true });
  return answer && nodeApi('devices/block', { device: d.identity, reason: answer.reason });
}
async function extend(d) {
  const answer = await ask({ title: `Count ${d.identity} as active`, text: 'Its changes are not treated as late, and the changes it needs are kept.', inputs: [{ name: 'days', label: 'Days', type: 'number', value: 30, min: 1, max: 3650, required: true }], action: 'Extend' });
  return answer && nodeApi('devices/extend', { device: d.identity, days: Number(answer.days) });
}
async function purge() {
  const answer = await ask({ title: 'Remove old changes', text: 'Only changes that every active device has and the snapshot includes can go.', inputs: [{ name: 'days', label: 'Older than (days)', type: 'number', value: 90, min: 0, required: true }], action: 'Check' });
  if (!answer) return false;
  const olderThanDays = Number(answer.days), plan = await nodeApi('purge', { dryRun: true, olderThanDays });
  if (!plan.deltas) { toast(`Nothing to remove. ${plan.reason}`); return false; }
  const sure = await ask({ title: `Remove ${plural(plan.deltas, 'change')}?`, text: `${size(plan.bytes)}, up to ${plan.upToIndex}. This cannot be undone.${plan.heldBackBy ? ` ${plan.heldBackBy} still needs the later ones.` : ''}`, action: 'Remove', danger: true });
  return sure && nodeApi('purge', { dryRun: false, olderThanDays });
}
const addNodeButton = () => h('button', { class: 'btn main', type: 'button', onclick: act(async () => {
  const answer = await ask({ title: 'Add a node', text: 'Devices use its name to connect. One node for each database.', inputs: [{ name: 'id', label: 'Name', required: true }], action: 'Add' });
  if (!answer) return false;
  await api('nodes', { id: answer.id });
  history.replaceState(null, '', `#/${encodeURIComponent(answer.id.trim())}/Nodes`);
  return true;
}, 'The node is ready') }, 'Add node');

addEventListener('hashchange', () => { scrollTo(0, 0); draw(true); });
setInterval(() => { if (!document.hidden && !document.querySelector('dialog')) draw(false); }, 10000);
draw(true);

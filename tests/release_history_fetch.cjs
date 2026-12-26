// Preloaded only by check_release_history.py. No network fallback.
const fs = require('node:fs');
const path = require('node:path');
const file = name => path.join(__dirname, name);
global.fetch = async (url, init) => {
  const prefix = 'https://api.github.com/repos/fixture/synthetic/releases';
  if (!url.startsWith(prefix) || init.redirect !== 'error' ||
      !init.headers.authorization.startsWith('Bearer fixture_')) throw Error('scope');
  const route = url.slice(prefix.length);
  const action = init.method || 'GET';
  fs.appendFileSync(file('calls'), action + ' ' + route + '\n');
  const state = JSON.parse(fs.readFileSync(file('db.json')));
  const {rows, latest, fail} = state;
  const result = (value, headers) => new Response(JSON.stringify(value), {headers});
  if (action === 'GET' && route.startsWith('?per_page=100&page=')) {
    const page = Number(new URL(url).searchParams.get('page'));
    if (fail === 'page' && page === 2) return new Response(null,{status:503});
    const chunk = rows.slice((page-1)*100, page*100);
    return result(chunk, page*100 < rows.length ? {link:'<https://invalid.example/>; rel="next"'} : {});
  }
  if (route === '/latest') return result(rows.find(r => r.id===latest));
  const index = rows.findIndex(r=>route==='/'+r.id);
  if (index<0) throw Error('unknown route');
  if (action === 'GET') {
    if (fail === 'detail') rows[index].assets[0].size++;
    return result(rows[index]);
  }
  if (action !== 'DELETE') throw Error('unexpected method');
  if (rows[index].id===2) {
    if (fail === 'timeout') throw new DOMException('aborted','TimeoutError');
    if (fail === 'deny') return new Response(null,{status:403});
  }
  rows.splice(index,1);
  if (fail==='newLatest') state.latest=2;
  fs.writeFileSync(file('db.json'), JSON.stringify(state));
  return new Response(null,{status:204});
};

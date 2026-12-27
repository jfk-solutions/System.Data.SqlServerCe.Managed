// The benchmark emits unquoted identifiers and invariant decimal numbers.
const sizes = [5000, 50000, 100000, 1000000];
const providers = {
  Managed: 'Managed · default',
  Exclusive: 'Managed · exclusive',
  Safe: 'Managed · safe',
  CE4: 'Microsoft SQL CE 4',
  'Microsoft.Data.Sqlite': 'Microsoft.Data.Sqlite',
  'System.Data.SQLite': 'System.Data.SQLite'
};
const workloads = {
  Insert: ['Insert all rows', 'One transaction + close'],
  Scan: ['Read all rows', 'C# object array · ID + string'],
  Lookup: ['Primary key lookup', '100 queries → 100 C# strings'],
  Range: ['Range query', '1,000 C# objects · ID + string'],
  Max: ['MAX(Id)', 'One query'],
  Count: ['COUNT(*)', 'One query'],
  Open: ['Open database', 'Reopen after insert'],
  Update: ['Update', 'One row + commit'],
  Delete: ['Delete', 'One row + commit']
};

const plot = document.querySelector('#plot');
const controls = document.querySelector('#sizes');
const metric = document.querySelector('#metric');
const notes = {
  Milliseconds: 'Elapsed time for the complete operation. Shorter bars are faster.',
  CallerAllocated: 'Cumulative .NET allocations on the calling thread, including objects released during the operation. Lower values mean fewer bytes allocated.',
  PrivatePeak: 'Highest observed private memory of the entire process, including managed and native code. Includes memory already held at the start.',
  WorkingPeak: 'Highest observed working set of the entire process, including shared pages in RAM. Short operations may have only two samples.',
  SqliteHeapPeak: 'Peak outstanding bytes reported by SQLite during the operation. CE providers have no corresponding SQLite allocator. Dashes indicate unavailable data.'
};
const samples = new Map();
let selectedSize = 1000000;

function formatBytes(bytes) {
  if (bytes < 1024) return bytes + ' B';
  const unit = Math.min(3, Math.floor(Math.log2(bytes) / 10));
  return (bytes / (1024 ** unit)).toFixed(2) + ' ' + ['B', 'KiB', 'MiB', 'GiB'][unit];
}

function element(tag, text) {
  const node = document.createElement(tag);
  node.textContent = text;
  return node;
}

function benchmarkChart(name, description, series, timing) {
  const chart = document.createElement('article');
  chart.append(element('h3', name), element('p', description));
  const available = series.map(entry => entry.value).filter(v => v !== null);
  const scale = Math.max(1e-12, ...available);
  const best = Math.min(...available);
  const format = timing ? ms => ms >= 1000 ? (ms / 1000).toFixed(3) + ' s'
    : ms < 1 ? (ms * 1000).toFixed(1) + ' µs' : ms.toFixed(2) + ' ms' : formatBytes;
  series.forEach(({ label, runs, value }) => {
    const row = element('div', label);
    if (value === null) {
      row.classList.add('unavailable');
      row.append(element('b', '—'));
      chart.append(row);
      return;
    }
    if (value === best) row.classList.add('fastest');
    row.title = runs.length + ' runs, low to high · ' + runs.map(format).join(' · ');
    row.append(element('b', format(value)));
    row.style.setProperty('--extent', (100 * value / scale) + '%');
    chart.append(row);
  });
  return chart;
}

function render(size) {
  selectedSize = size;
  const field = metric.value;
  const timing = field === 'Milliseconds';
  document.querySelector('#metric-note').textContent = notes[field];
  document.querySelector('#time-note').hidden = !timing;
  for (const button of controls.children)
    button.setAttribute('aria-pressed', Number(button.value) === size);
  const seriesLabels = Object.entries(providers);
  const charts = [];
  const rates = {};
  for (const [work, [name, description]] of Object.entries(workloads)) {
    const series = seriesLabels.map(([key, label]) => {
      if (field === 'SqliteHeapPeak' && key !== 'Microsoft.Data.Sqlite' && key !== 'System.Data.SQLite')
        return { label, value: null };
      const runs = samples.get([field, key, size, work].join());
      if (runs?.length !== 3 || !runs.every(ms => Number.isFinite(ms) && ms >= 0))
        throw Error('Invalid benchmark data');
      runs.sort((a, b) => a - b);
      return { label, runs, value: runs[1] };
    });
    if (timing && (work === 'Insert' || work === 'Scan'))
      rates[work] = Math.round(size * 1000 / series[0].value).toLocaleString('en-US');
    charts.push(benchmarkChart(name, description, series, timing));
  }
  plot.replaceChildren(...charts);
  document.querySelector('#insert-rate').textContent = rates.Insert;
  document.querySelector('#scan-rate').textContent = rates.Scan;
  document.querySelector('#throughput').hidden = !timing;
  document.querySelector('#size-label').textContent = size.toLocaleString('en-US') + ' rows';
}

async function loadSamples(id, fields, provider) {
  const response = await fetch(document.querySelector(id).href);
  if (!response.ok) throw Error('Missing benchmark data');
  const [header, ...lines] = (await response.text()).trim().split(/\r?\n/);
  const names = header.split(',');
  for (const field of fields) {
    const index = names.indexOf(field);
    if (index < 0) throw Error('Missing measurement');
    for (const line of lines) {
      const row = line.split(',');
      if (row[index] === '') continue;
      const key = [field, provider ?? row[0], row[1], row[3]].join();
      if (!samples.has(key)) samples.set(key, []);
      samples.get(key).push(Number(row[index]));
    }
  }
}

async function loadBenchmarks() {
  await Promise.all([
    loadSamples('#measurements', ['Milliseconds']),
    loadSamples('#exclusive-data', ['Milliseconds'], 'Exclusive'),
    loadSamples('#safe-data', ['Milliseconds'], 'Safe')
  ]);
  for (const size of sizes) {
    const button = element('button', size.toLocaleString('en-US'));
    button.value = size;
    button.addEventListener('click', () => render(size));
    controls.append(button);
  }
  render(selectedSize);
  try {
    const fields = Object.keys(notes).slice(1);
    await Promise.all([
      loadSamples('#memory-data', fields),
      loadSamples('#exclusive-memory', fields, 'Exclusive'),
      loadSamples('#safe-memory', fields, 'Safe')
    ]);
    metric.addEventListener('change', () => render(selectedSize));
    metric.disabled = false;
  } catch {
    document.querySelector('#metric-note').textContent += ' Memory data unavailable.';
  }
}

loadBenchmarks().catch(() => {
  controls.replaceChildren();
  plot.textContent = 'Charts unavailable. Download the CSV below to view the measurements.';
});

const counts = {
  Membership: ['IN subquery', 'Look up 256 keys from an indexed range'],
  Correlated: ['Correlated EXISTS', 'Probe 128 keys with an extra filter'],
  Anti: ['NOT EXISTS', 'Find missing matches across a NULL boundary'],
  Hit: ['Composite index · hit', 'Match the first key in a 20,001-row range'],
  Miss: ['Composite index · miss', 'Rule out a key in the same range'],
};

const queryCases = {
  Ids: ['C# objects · ID only', '100,000 objects without text'],
  Ascii: ['C# objects · short text', '100,000 IDs and 10-character ASCII strings'],
  Unicode: ['C# objects · multilingual', '100,000 IDs and 64-character strings'],
  Ordered: ['Filter and sort', '50,000 objects with both strings in descending ID order'],
  MembershipRows: ['IN subquery', '256 objects with both strings'],
  CorrelatedRows: ['Correlated EXISTS', '64 objects from 128 candidate keys'],
  AntiRows: ['NOT EXISTS', '64 objects with no match across a NULL boundary'],
  HitRows: ['Composite index · hit', '4 objects with both strings'],
  MissRows: ['Composite index · miss', 'Empty array after searching 20,001 candidate keys'],
  Groups: ['GROUP BY + HAVING', 'Count and find both extremes in 10 groups'],
};

async function loadQueries() {
  const response = await fetch(document.querySelector('#query-data').href);
  if (!response.ok) throw Error('Missing query measurements');
  const data = await response.json();
  const charts = cases => Object.entries(cases).map(([key, [title, subtitle]]) => {
    const { sql, expected, ms } = data[key];
    const series = Object.entries(providers).map(([id, label]) => {
      const runs = ms[id].slice().sort((a, b) => a - b);
      if (runs.length !== 9 || !runs.every(t => Number.isFinite(t) && t > 0))
        throw Error('Invalid query measurements');
      return { label, runs, value: runs[4] };
    });
    const chart = benchmarkChart(title, subtitle, series, true);
    const details = document.createElement('details');
    const pre = document.createElement('pre');
    const formatted = sql.replace(/ (FROM|WHERE|GROUP BY|HAVING|ORDER BY|AND (?:NOT )?EXISTS) /g, '\n$1 ')
      .replace(/\(SELECT ([^)]+)\)$/, (_, body) => '(\n  SELECT ' +
        body.replace(/\n/g, '\n  ').replace(/ AND y\./g, '\n    AND y.') + '\n)');
    pre.append(element('code', formatted));
    details.append(element('summary', 'View SQL'), pre, element('p', key === 'Groups'
      ? 'Expected ' + expected + ' C# group objects, buckets 0–3 with 2,001 rows each. Both key extremes are checked.'
      : key in queryCases
        ? 'Expected ' + expected.toLocaleString('en-US') + ' C# objects. Every ID and projected string is checked after timing.'
        : 'Expected COUNT(*) = ' + expected));
    chart.append(details);
    return chart;
  });
  document.querySelector('#query-plot').replaceChildren(...charts(queryCases));
  document.querySelector('#count-plot').replaceChildren(...charts(counts));
}

loadQueries().catch(() => {
  document.querySelector('#query-plot').textContent = 'Charts unavailable. Download the query measurements below.';
});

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
  Scan: ['Read all rows', 'Check every key and value'],
  Lookup: ['Primary key lookup', '100 queries'],
  Range: ['Range query', '1,000 rows'],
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
    const chart = document.createElement('article');
    chart.append(element('h3', name), element('p', description));
    const available = series.map(entry => entry.value).filter(v => v !== null);
    const scale = Math.max(1e-12, ...available);
    const best = Math.min(...available);
    if (timing && (work === 'Insert' || work === 'Scan'))
      rates[work] = Math.round(size * 1000 / series[0].value).toLocaleString('en-US');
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
      row.title = 'Three runs, low to high · ' + runs.map(format).join(' · ');
      row.append(element('b', format(value)));
      row.style.setProperty('--extent', (100 * value / scale) + '%');
      chart.append(row);
    });
    charts.push(chart);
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

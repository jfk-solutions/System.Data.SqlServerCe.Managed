// The benchmark emits unquoted identifiers and invariant decimal numbers.
const sizes = [5000, 50000, 100000, 1000000];
const providers = {
  Managed: 'SQL CE Managed',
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
const samples = new Map();

function element(tag, text) {
  const node = document.createElement(tag);
  node.textContent = text;
  return node;
}

function render(size) {
  for (const button of controls.children)
    button.setAttribute('aria-pressed', Number(button.value) === size);
  const charts = [];
  const rates = {};
  for (const [work, [name, description]] of Object.entries(workloads)) {
    const series = Object.entries(providers).map(([key, label]) => {
      const runs = samples.get([key, size, work].join());
      if (runs?.length !== 3 || !runs.every(ms => Number.isFinite(ms) && ms > 0))
        throw Error('Invalid benchmark data');
      runs.sort((a, b) => a - b);
      return { label, runs, value: runs[1] };
    });
    const chart = document.createElement('article');
    chart.append(element('h3', name), element('p', description));
    const scale = Math.max(...series.map(entry => entry.value));
    const best = Math.min(...series.map(entry => entry.value));
    if (work === 'Insert' || work === 'Scan')
      rates[work] = Math.round(size * 1000 / series[0].value).toLocaleString('en-US');
    const format = ms => ms >= 1000 ? (ms / 1000).toFixed(3) + ' s'
      : ms < 1 ? (ms * 1000).toFixed(1) + ' µs' : ms.toFixed(2) + ' ms';
    series.forEach(({ label, runs, value }) => {
      const row = element('div', label);
      if (value === best) row.classList.add('fastest');
      row.title = 'Three runs, fastest to slowest · ' + runs.map(format).join(' · ');
      row.append(element('b', format(value)));
      row.style.setProperty('--extent', (100 * value / scale) + '%');
      chart.append(row);
    });
    charts.push(chart);
  }
  plot.replaceChildren(...charts);
  document.querySelector('#insert-rate').textContent = rates.Insert;
  document.querySelector('#scan-rate').textContent = rates.Scan;
  document.querySelector('#throughput').hidden = false;
  document.querySelector('#size-label').textContent = size.toLocaleString('en-US') + ' rows';
}

async function loadBenchmarks() {
  const response = await fetch(document.querySelector('#measurements').href);
  if (!response.ok) throw Error('Missing benchmark data');
  for (const line of (await response.text()).trim().split(/\r?\n/).slice(1)) {
    const [provider, size, , workload, ms] = line.split(',');
    const key = [provider, size, workload].join();
    if (!samples.has(key)) samples.set(key, []);
    samples.get(key).push(Number(ms));
  }
  for (const size of sizes) {
    const button = element('button', size.toLocaleString('en-US'));
    button.value = size;
    button.addEventListener('click', () => render(size));
    controls.append(button);
  }
  render(1000000);
}

loadBenchmarks().catch(() => {
  controls.replaceChildren();
  plot.textContent = 'Charts unavailable. Download the CSV below to view the measurements.';
});

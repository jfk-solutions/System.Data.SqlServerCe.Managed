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
  for (const [work, [name, description]] of Object.entries(workloads)) {
    const medians = Object.keys(providers).map(key => {
      const runs = samples.get([key, size, work].join());
      if (runs?.length !== 3) throw Error('Missing samples');
      return runs.sort((a, b) => a - b)[1];
    });
    const chart = document.createElement('article');
    chart.append(element('h3', name), element('p', description));
    const scale = Math.max(...medians);
    const seconds = scale >= 1000;
    Object.values(providers).forEach((label, index) => {
      const value = medians[index];
      const row = element('div', label);
      const time = seconds ? (value / 1000).toFixed(3) + ' s' : value.toFixed(2) + ' ms';
      row.append(element('b', time));
      row.style.setProperty('--extent', (100 * value / scale) + '%');
      chart.append(row);
    });
    charts.push(chart);
  }
  plot.replaceChildren(...charts);
  document.querySelector('#size-label').textContent = size.toLocaleString('en-US') + ' rows';
}

async function loadBenchmarks() {
  const response = await fetch('providers-x86.csv');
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

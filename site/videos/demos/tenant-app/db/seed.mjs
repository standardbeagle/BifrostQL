// Deterministic seed for Fieldstone (schema.sql): two tenant companies, three
// crews each, and a few thousand jobs. A seeded PRNG and fixed dates, so a
// re-record shows the same rows and counts.
//
//   node seed.mjs > seed.sql        (the stage calls seedSql() directly)
import {fileURLToPath} from 'node:url';

function prng(seed) {
  let s = seed >>> 0;
  return () => {
    s = (s + 0x6d2b79f5) >>> 0;
    let t = s;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
}

const q = (v) => (v === null || v === undefined ? 'NULL' : typeof v === 'number' ? String(v) : `N'${String(v).replace(/'/g, "''")}'`);
function inserts(table, cols, rows) {
  const out = [];
  for (let i = 0; i < rows.length; i += 500) {
    const chunk = rows.slice(i, i + 500).map((r) => `(${r.map(q).join(',')})`).join(',\n');
    out.push(`INSERT INTO dbo.${table} (${cols.join(',')}) VALUES\n${chunk};`);
  }
  return out.join('\n');
}

export const TENANTS = [
  {id: 1, name: 'Oakridge Lawn Co.', crews: ['North Lawn', 'South Lawn', 'Irrigation'],
    customers: ['Oakridge HOA', 'Maple Court', 'Willow Bend', 'Cedar Point Office Park', 'Elm St Library', 'Birchwood Condos', 'Riverside School', 'Hilltop Church']},
  {id: 2, name: 'Bluepine Tree Care', crews: ['Climb Crew A', 'Climb Crew B', 'Stump Grinding'],
    customers: ['Pinecrest Estates', 'Lakeview Hospital', 'Granite Ridge Apts', 'Harbor Mall', 'Summit Golf Club', 'Fox Run HOA', 'Meadowbrook Farm', 'Ashford Park']},
];
const STATUS = ['Scheduled', 'Scheduled', 'Done', 'Invoiced'];
const JOBS_PER_TENANT = [1340, 1185];

export function seedSql() {
  const rnd = prng(20261206);
  const out = [];
  out.push(inserts('Tenant', ['TenantId', 'Name'], TENANTS.map((t) => [t.id, t.name])));
  // Crews get identity ids in this order: tenant 1 -> 1..3, tenant 2 -> 4..6.
  out.push(inserts('Crew', ['TenantId', 'Name'], TENANTS.flatMap((t) => t.crews.map((c) => [t.id, c]))));
  const jobs = [];
  const day0 = Date.UTC(2026, 11, 7);
  // Interleave the tenants day by day, so an unscoped query mixes them.
  const counts = JOBS_PER_TENANT.slice();
  for (let n = 0; counts.some((c) => c > 0); n++) {
    TENANTS.forEach((t, ti) => {
      if (counts[ti]-- <= 0) return;
      const crew = ti * 3 + 1 + Math.floor(rnd() * 3);
      const day = new Date(day0 + Math.floor(n / 6) * 86400000).toISOString().slice(0, 10);
      const total = Math.round((80 + rnd() * 900) * 100) / 100;
      jobs.push([t.id, crew, t.customers[Math.floor(rnd() * t.customers.length)], day, STATUS[Math.floor(rnd() * STATUS.length)], total]);
    });
  }
  out.push(inserts('Job', ['TenantId', 'CrewId', 'Customer', 'ScheduledOn', 'Status', 'Total'], jobs));
  return out.join('\nGO\n') + '\nGO\n';
}

if (process.argv[1] === fileURLToPath(import.meta.url)) process.stdout.write(seedSql());

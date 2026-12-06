// Deterministic seed for the Hartwell Industrial Supply legacy database
// (schema.sql). Same rows on every run: a seeded PRNG, no wall clock, so a
// re-record shows the same customers, items and counts.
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

function inserts(table, cols, rows, {identity = false} = {}) {
  const out = [];
  if (identity) out.push(`SET IDENTITY_INSERT dbo.${table} ON;`);
  for (let i = 0; i < rows.length; i += 500) {
    const chunk = rows.slice(i, i + 500).map((r) => `(${r.map(q).join(',')})`).join(',\n');
    out.push(`INSERT INTO dbo.${table} (${cols.join(',')}) VALUES\n${chunk};`);
  }
  if (identity) out.push(`SET IDENTITY_INSERT dbo.${table} OFF;`);
  return out.join('\n');
}

export const WAREHOUSES = [
  ['CLE', 'Cleveland Main', 'Cleveland', 'OH'],
  ['DAY', 'Dayton Branch', 'Dayton', 'OH'],
  ['FWA', 'Fort Wayne DC', 'Fort Wayne', 'IN'],
];

const FAMILIES = [
  // prefix, description template pieces, UOM, price range
  ['HB', 'HEX BOLT', ['1/4-20', '5/16-18', '3/8-16', '1/2-13', '5/8-11'], ['X 1', 'X 1-1/2', 'X 2', 'X 3'], ['GR5 ZP', 'GR8 YZ', 'SS18-8'], 'BX', [6, 48]],
  ['HN', 'HEX NUT', ['1/4-20', '5/16-18', '3/8-16', '1/2-13', '3/4-10'], [''], ['GR5 ZP', 'GR8 YZ', 'NYLOC ZP', 'SS18-8'], 'BX', [4, 30]],
  ['FW', 'FLAT WASHER', ['1/4', '5/16', '3/8', '1/2', '5/8'], [''], ['USS ZP', 'SAE ZP', 'SS18-8'], 'BX', [3, 22]],
  ['SH', 'SOCKET HD CAP SCR', ['#10-24', '1/4-20', '5/16-18', '3/8-16'], ['X 3/4', 'X 1', 'X 1-1/2'], ['ALLOY BLK', 'SS18-8'], 'BX', [9, 60]],
  ['CB', 'CARBIDE END MILL', ['1/8', '1/4', '3/8', '1/2'], ['2FL', '4FL'], ['SQ END', 'BALL END', 'TIALN'], 'EA', [14, 95]],
  ['DB', 'JOBBER DRILL BIT', ['#29', '1/8', '3/16', '1/4', '5/16'], [''], ['HSS BLK OX', 'COBALT', 'TIN COAT'], 'EA', [2, 18]],
  ['AB', 'ABRASIVE DISC', ['4-1/2', '5', '7'], ['36 GR', '60 GR', '80 GR', '120 GR'], ['ZIRC FLAP', 'AL OX FIBER'], 'BX', [11, 70]],
  ['CW', 'CUTOFF WHEEL', ['4-1/2', '6', '14'], ['X .045', 'X 1/8'], ['TYPE 1', 'TYPE 27'], 'EA', [2, 24]],
  ['GL', 'NITRILE GLOVE', ['SM', 'MD', 'LG', 'XL'], [''], ['4 MIL BLUE', '6 MIL BLK', '8 MIL ORG'], 'BX', [8, 26]],
  ['TP', 'DUCT TAPE', ['2 IN', '3 IN'], ['X 60 YD'], ['SILVER', 'BLACK', 'HI-TACK'], 'RL', [5, 16]],
  ['LU', 'CUTTING FLUID', ['1 GAL', '5 GAL', '16 OZ'], [''], ['SEMI-SYN', 'SOLUBLE OIL', 'TAP MAGIC'], 'EA', [9, 140]],
  ['ZT', 'CABLE TIE', ['4 IN', '8 IN', '11 IN', '14 IN'], [''], ['NAT 18LB', 'BLK UV 50LB', 'SS 100LB'], 'BG', [3, 40]],
];
const VENDORS = ['FASTNL', 'MSCIND', 'GRNGR', 'ACMEFAS', 'NORTON', 'OSGUSA', 'SHOWA', '3M'];

const CO_A = ['Buckeye', 'Maumee', 'Cuyahoga', 'Lakeshore', 'Erie', 'Summit', 'Miami Valley', 'Tri-County', 'Riverbend', 'Ironton', 'Allen County', 'Wabash', 'Northcoast', 'Portage', 'Canal', 'Hocking', 'Scioto', 'Great Lakes', 'Keystone', 'Midwest', 'Heartland', 'Westgate', 'Elm Street', 'Brookpark', 'Clinton', 'Fairfield'];
const CO_B = ['Tool & Die', 'Fabrication', 'Machine Works', 'Precision', 'Mfg Co', 'Welding', 'Metal Spinning', 'Industrial', 'Plastics', 'Stamping', 'Gear & Spline', 'Hydraulics', 'Millwrights', 'Automation', 'Castings', 'Screw Products'];
const FIRST = ['Dave', 'Linda', 'Gary', 'Karen', 'Steve', 'Debbie', 'Mike', 'Brenda', 'Tom', 'Sue', 'Rick', 'Pam', 'Jeff', 'Tina', 'Doug', 'Carol', 'Mark', 'Joyce', 'Ray', 'Diane'];
const LAST = ['Kowalski', 'Miller', 'Schmidt', 'Novak', 'Baker', 'Hoffman', 'Yoder', 'Fischer', 'Bauer', 'Reed', 'Collins', 'Szabo', 'Price', 'Wagner', 'Lutz'];
const CITIES = [['Akron', 'OH', '330'], ['Toledo', 'OH', '419'], ['Lima', 'OH', '419'], ['Canton', 'OH', '330'], ['Elyria', 'OH', '440'], ['Mansfield', 'OH', '419'], ['Springfield', 'OH', '937'], ['Dayton', 'OH', '937'], ['Fort Wayne', 'IN', '260'], ['Muncie', 'IN', '765'], ['Erie', 'PA', '814'], ['Monroe', 'MI', '734']];
const SHIPVIA = ['UPS GRD', 'OUR TRUCK', 'WILL CALL', 'FEDEX FRT', 'R+L LTL'];
const TERMS = ['N30', 'N30', 'N30', 'N45', 'COD', '2N10'];

const ymd = (y, m, d) => `${y}${String(m).padStart(2, '0')}${String(d).padStart(2, '0')}`;

export function seedRows() {
  const r = prng(20100412);
  const pick = (a) => a[Math.floor(r() * a.length)];
  const int = (a, b) => a + Math.floor(r() * (b - a + 1));
  const money = (a, b) => Math.round((a + r() * (b - a)) * 100) / 100;

  const items = [];
  const seen = new Set();
  for (const [pfx, name, sizes, lens, finishes, uom, [lo, hi]] of FAMILIES) {
    for (const size of sizes) for (const len of lens) for (const fin of finishes) {
      if (r() < 0.25) continue;
      const code = `${pfx}-${String(int(100, 999))}${String(int(10, 99))}`;
      if (seen.has(code)) continue;
      seen.add(code);
      const desc = [name, size, len, fin].filter(Boolean).join(' ').slice(0, 60);
      items.push([code, desc, uom, money(lo, hi), pick(VENDORS), r() < 0.04 ? 1 : 0]);
    }
  }

  const stock = [];
  for (const it of items) {
    for (const [wh] of WAREHOUSES) {
      if (wh !== 'CLE' && r() < 0.35) continue;
      const reorder = pick([10, 12, 20, 24, 25, 40, 50, 100]);
      const qty = r() < 0.12 ? int(0, reorder - 1) : int(reorder, reorder * 8);
      const counted = r() < 0.85 ? ymd(int(2023, 2026), int(1, 11), int(1, 28)) : null;
      stock.push([wh, it[0], `${pick(['A', 'B', 'C', 'D', 'R'])}${int(1, 24)}-${int(1, 6)}`, qty, reorder, counted, null]);
    }
  }

  const customers = [];
  const names = new Set();
  for (let id = 1001; customers.length < 380; ) {
    const name = `${pick(CO_A)} ${pick(CO_B)}`;
    if (names.has(name)) continue;
    names.add(name);
    const [city, st, area] = pick(CITIES);
    customers.push([id++, name, `${pick(FIRST)} ${pick(LAST)}`, `(${area}) ${int(200, 989)}-${String(int(0, 9999)).padStart(4, '0')}`,
      city, st, pick([2500, 5000, 5000, 7500, 10000, 15000, 25000]), pick(TERMS), ymd(int(2009, 2024), int(1, 12), int(1, 28))]);
  }

  const orders = [];
  const lines = [];
  let lineId = 1;
  for (let ord = 500001; orders.length < 2600; ord++) {
    const cust = pick(customers);
    const y = int(2019, 2026);
    const status = y < 2026 ? (r() < 0.03 ? 'X' : 'S') : pick(['O', 'O', 'O', 'S', 'S', 'B']);
    orders.push([ord, cust[0], ymd(y, int(1, y === 2026 ? 11 : 12), int(1, 28)), pick(WAREHOUSES)[0], pick(SHIPVIA),
      r() < 0.6 ? `PO${int(10000, 99999)}` : null, status]);
    for (let n = int(1, 5); n > 0; n--) {
      const it = pick(items);
      lines.push([lineId++, ord, it[0], int(1, 40), it[3]]);
    }
  }
  return {items, stock, customers, orders, lines};
}

export function seedSql() {
  const {items, stock, customers, orders, lines} = seedRows();
  return [
    'SET NOCOUNT ON;',
    inserts('tblWarehouse', ['WhseCode', 'WhseName', 'City', 'State'], WAREHOUSES),
    inserts('tblItem', ['ItemNo', 'ItemDesc', 'UOM', 'UnitPrice', 'VendorCode', 'Discontinued'], items),
    inserts('tblStock', ['WhseCode', 'ItemNo', 'BinLoc', 'QtyOnHand', 'ReorderPt', 'LastCountDt', 'DeletedDt'], stock),
    inserts('tblCustomer', ['CustID', 'CustName', 'Contact', 'Phone', 'City', 'State', 'CreditLimit', 'TermsCode', 'DateAdded'], customers, {identity: true}),
    inserts('tblOrderHdr', ['OrdNo', 'CustID', 'OrdDate', 'ShipWhse', 'ShipVia', 'PONum', 'Status'], orders, {identity: true}),
    inserts('tblOrderLine', ['LineID', 'OrdNo', 'ItemNo', 'Qty', 'UnitPrice'], lines, {identity: true}),
  ].join('\nGO\n') + '\nGO\n';
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) {
  process.stdout.write(seedSql());
  const c = seedRows();
  process.stderr.write(Object.entries(c).map(([k, v]) => `${k}=${v.length}`).join(' ') + '\n');
}

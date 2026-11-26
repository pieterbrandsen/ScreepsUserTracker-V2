import assert from 'node:assert/strict';
import test from 'node:test';
import {
  chooseTier,
  createTableInfo,
  intervalSeconds,
  mergePartRows,
  partAggregates,
  planParts,
  planSource,
  ROLLUP_TIERS,
} from './rollupSource.js';

const day = iso => new Date(`${iso}T00:00:00.000Z`);
const tiers = (h1, h6, d1) => [
  { ...ROLLUP_TIERS[0], minTime: h1 },
  { ...ROLLUP_TIERS[1], minTime: h6 },
  { ...ROLLUP_TIERS[2], minTime: d1 },
];
// 1h kept 180 days, 6h a year, 1d forever, as the tracker is configured.
const now = day('2027-06-01');
const full = tiers(day('2026-12-03'), day('2026-06-01'), day('2025-01-01'));

test('reads intervals in seconds', () => {
  assert.equal(intervalSeconds('15m'), 900);
  assert.equal(intervalSeconds('4h'), 14400);
  assert.equal(intervalSeconds('7d'), 7 * 86400);
  assert.equal(intervalSeconds('nonsense'), 86400);
});

test('picks the coarsest tier still as fine as the interval when it reaches back', () => {
  assert.equal(chooseTier(full, day('2027-03-01'), intervalSeconds('4h')).name, '1h');
  assert.equal(chooseTier(full, day('2027-03-01'), intervalSeconds('12h')).name, '6h');
  assert.equal(chooseTier(full, day('2027-03-01'), intervalSeconds('7d')).name, '1d');
});

test('falls back to the finest tier that reaches back when the fine ones do not', () => {
  // A 4h view of the last two years: 1h stops at 180 days, 6h at a year, only 1d reaches.
  assert.equal(chooseTier(full, day('2025-06-01'), intervalSeconds('4h')).name, '1d');
  // 15m asks for finer than any tier: the finest one that reaches back.
  assert.equal(chooseTier(full, day('2027-03-01'), intervalSeconds('15m')).name, '1h');
});

test('takes the tier reaching furthest back when none reaches the start', () => {
  assert.equal(chooseTier(full, day('2020-01-01'), intervalSeconds('1d')).name, '1d');
  assert.equal(chooseTier(full, day('2020-01-01'), intervalSeconds('4h')).name, '1d');
  assert.equal(chooseTier(tiers(null, null, null), day('2020-01-01'), 86400), null);
});

test('counts a tier that starts on the first day of data as reaching back before it', () => {
  // Tracking began at 21:20: the 1h tier's first row is 21:00, the 1d tier's 00:00. A range
  // starting days earlier still gets hourly detail when it asks for it.
  const young = tiers(new Date('2026-08-24T21:00:00.000Z'), new Date('2026-08-24T18:00:00.000Z'), day('2026-08-24'));
  assert.equal(chooseTier(young, day('2026-08-20'), intervalSeconds('4h')).name, '1h');
  assert.equal(chooseTier(young, day('2026-08-20'), intervalSeconds('1d')).name, '1d');
});

test('reads raw alone while raw rows reach back to the start', () => {
  assert.deepEqual(planSource({ rawMin: day('2027-05-18'), tiers: full, from: day('2027-05-20'), to: now, sampleSeconds: 3600 }), { kind: 'raw' });
});

test('reads raw alone where there are no tiers, as on servers without retention', () => {
  assert.deepEqual(planSource({ rawMin: day('2027-05-18'), tiers: [], from: day('2026-01-01'), to: now, sampleSeconds: 3600 }), { kind: 'raw' });
});

test('splits at the first raw row when the range starts before it', () => {
  const plan = planSource({ rawMin: day('2027-05-18'), tiers: full, from: day('2027-03-01'), to: now, sampleSeconds: 14400 });
  assert.equal(plan.kind, 'mixed');
  assert.equal(plan.tier.name, '1h');
  assert.deepEqual(plan.split, day('2027-05-18'));
});

test('splits at the start of the first raw day, so no hour is read from both', () => {
  // The oldest raw row is a fraction past midnight; the 1h tier's row for that hour is stamped
  // 00:00:00.000. Splitting at the row itself would read that hour from the tier and from raw.
  const rawMin = new Date('2027-05-18T00:00:00.141Z');
  const plan = planSource({ rawMin, tiers: full, from: day('2027-03-01'), to: now, sampleSeconds: 14400 });
  assert.deepEqual(plan.split, day('2027-05-18'));
  const [tierPart, rawPart] = planParts(plan, 'mmo_room_history', day('2027-03-01'), now);
  assert.equal(tierPart.to.toISOString(), '2027-05-17T23:59:59.999Z');
  assert.deepEqual(rawPart.from, day('2027-05-18'));
  // A range starting inside that first raw day reads raw alone.
  assert.deepEqual(planSource({ rawMin, tiers: full, from: day('2027-05-18'), to: now, sampleSeconds: 3600 }), { kind: 'raw' });
});

test('reads only the tier when the whole range is older than the raw rows', () => {
  const plan = planSource({ rawMin: day('2027-05-18'), tiers: full, from: day('2027-01-01'), to: day('2027-02-01'), sampleSeconds: 86400 });
  assert.equal(plan.kind, 'tier');
  assert.equal(plan.tier.name, '1d');
});

test('reads the tier before the split and raw from it', () => {
  const plan = { kind: 'mixed', tier: ROLLUP_TIERS[0], split: day('2027-05-18') };
  assert.deepEqual(planParts(plan, 'mmo_room_history', day('2027-03-01'), now), [
    { table: 'mmo_room_history_1h', isTier: true, from: day('2027-03-01'), to: new Date('2027-05-17T23:59:59.999Z') },
    { table: 'mmo_room_history', isTier: false, from: day('2027-05-18'), to: now },
  ]);
  assert.deepEqual(planParts({ kind: 'tier', tier: ROLLUP_TIERS[2] }, 'mmo_room_history', day('2026-01-01'), day('2026-02-01')), [
    { table: 'mmo_room_history_1d', isTier: true, from: day('2026-01-01'), to: day('2026-02-01') },
  ]);
});

test('counts raw rows and tier samples with a value as the weight', () => {
  assert.deepEqual(partAggregates('creepcount', false), ['sum(creepcount)', 'count(creepcount)']);
  assert.deepEqual(partAggregates('creepcount', true),
    ['sum(creepcount * samples)', 'sum(CASE WHEN creepcount IS NULL THEN 0 ELSE samples END)']);
});

test('merges a bucket split across parts into the average of every raw window in it', () => {
  // One 7d bucket: in the tier, 2 hours averaging 3 over 6 windows and 4 over 6 windows (sum 42,
  // weight 12); in raw, 3 windows of 10 (sum 30, weight 3). The raw average is 72 / 15 = 4.8.
  const tierRows = [['2027-05-15T00:00:00.000000Z', 100, 42, 12, 7, 12, 'shard0']];
  const rawRows = [
    ['2027-05-15T00:00:00.000000Z', 200, 30, 3, null, 0, 'shard0'],
    ['2027-05-22T00:00:00.000000Z', 300, 5, 1, 2, 1, 'shard0'],
    ['2027-05-15T00:00:00.000000Z', 150, 8, 2, 1, 2, 'shard1'],
  ];
  assert.deepEqual(mergePartRows([tierRows, rawRows], 2), [
    ['2027-05-15T00:00:00.000000Z', 200, 4.8, 7 / 12, 'shard0'],
    ['2027-05-22T00:00:00.000000Z', 300, 5, 2, 'shard0'],
    ['2027-05-15T00:00:00.000000Z', 150, 4, 0.5, 'shard1'],
  ]);
});

test('leaves a value null where no window in the bucket had one', () => {
  assert.deepEqual(mergePartRows([[['2027-05-15T00:00:00.000000Z', 1, null, 0, 'shard0']]], 1),
    [['2027-05-15T00:00:00.000000Z', 1, null, 'shard0']]);
});

test('looks up tiers that exist and caches them', async () => {
  const calls = [];
  const exec = async sql => {
    calls.push(sql);
    if (sql.includes('tables()')) return [['mmo_room_history'], ['mmo_room_history_1h'], ['mmo_room_history_1d']];
    if (sql.includes('FROM mmo_room_history_1h')) return [['2026-12-03T00:00:00.000000Z']];
    if (sql.includes('FROM mmo_room_history_1d')) return [['2025-01-01T00:00:00.000000Z']];
    return [['2027-05-18T00:00:00.000000Z']];
  };
  let clock = 0;
  const info = createTableInfo(exec, { ttlMs: 1000, now: () => clock });

  const first = await info('mmo_room_history');
  assert.deepEqual(first.rawMin, day('2027-05-18'));
  assert.deepEqual(first.tiers.map(t => t.name), ['1h', '1d']);
  assert.deepEqual(first.tiers[1].minTime, day('2025-01-01'));

  const callsAfterFirst = calls.length;
  await info('mmo_room_history');
  assert.equal(calls.length, callsAfterFirst);
  clock = 2000;
  await info('mmo_room_history');
  assert.ok(calls.length > callsAfterFirst);
});

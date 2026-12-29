// Routes dashboard queries across a history table and the rollup tiers the tracker's retention
// job keeps beside it ({table}_1h, {table}_6h, {table}_1d). Raw rows are kept for a limited number
// of days and then dropped, so a range that reaches further back has to read a tier for that part.
//
// A rollup row is the average of `samples` raw windows. Each part is queried on its own table -
// QuestDB runs SAMPLE BY on a table in parallel, but not over a UNION, which measured 7x slower -
// and returns per bucket the sum of values and the number of raw windows behind them. Merging
// those and dividing gives exactly the average the raw rows would have given, also for a bucket
// that straddles the boundary.

export const ROLLUP_TIERS = [
  { name: '1h', seconds: 3600 },
  { name: '6h', seconds: 6 * 3600 },
  { name: '1d', seconds: 86400 },
];

const UNIT_SECONDS = { s: 1, m: 60, h: 3600, d: 86400, w: 7 * 86400, M: 30 * 86400, y: 365 * 86400 };

/** '15m' -> 900, '4h' -> 14400, '1M' -> ~a month. Unknown units count as a day. */
export function intervalSeconds(sampleInterval) {
  const match = /^(\d+)([smhdwMy])$/.exec(String(sampleInterval));
  if (!match) return 86400;
  return Number(match[1]) * UNIT_SECONDS[match[2]];
}

/**
 * The tier to read for the part of [from, ...) that raw rows no longer cover. Among tiers that
 * reach back to `from`, the coarsest one still as fine as the requested interval (fewest rows at
 * the resolution asked for); failing that the finest tier that reaches back; failing that the one
 * reaching furthest back. `tiers` carry `minTime` (a Date, or null when the tier is empty).
 */
export function chooseTier(tiers, from, sampleSeconds) {
  const available = tiers.filter(t => t.minTime);
  if (available.length === 0) return null;

  // Nothing is older than the first day any tier holds, so a range starting before it is
  // reached by every tier that starts that day - the 1h tier's first row may be 21:00 where the
  // 1d tier's is 00:00, but both hold all there is.
  const firstDay = new Date(Math.min(...available.map(t => +startOfDay(t.minTime))));
  const start = from < firstDay ? firstDay : from;
  const covering = available.filter(t => startOfDay(t.minTime) <= start);
  const fitting = covering.filter(t => t.seconds <= sampleSeconds);
  if (fitting.length > 0) return fitting.reduce((a, b) => (b.seconds > a.seconds ? b : a));
  if (covering.length > 0) return covering.reduce((a, b) => (b.seconds < a.seconds ? b : a));
  return available.reduce((a, b) => (b.minTime < a.minTime || (+b.minTime === +a.minTime && b.seconds < a.seconds) ? b : a));
}

/** Midnight UTC of the day `date` falls in. */
export function startOfDay(date) {
  return new Date(Date.UTC(date.getUTCFullYear(), date.getUTCMonth(), date.getUTCDate()));
}

/**
 * Which tables a query over [from, to] reads: `raw` alone while raw rows reach back to `from` (and
 * always where there are no tiers), otherwise the chosen tier up to the first raw day and raw from
 * there on. `split` is that boundary. It is the start of the first raw day, not its first row:
 * raw is dropped a whole UTC day at a time, tiers hold the days raw still has too, and a tier row
 * is stamped at the start of its period - at 00:00:00.000, just before the day's first raw row.
 */
export function planSource({ rawMin, tiers, from, to, sampleSeconds }) {
  const split = rawMin ? startOfDay(rawMin) : null;
  if (split && from >= split) return { kind: 'raw' };
  const tier = chooseTier(tiers, from, sampleSeconds);
  if (!tier) return { kind: 'raw' };
  if (!split || to < split) return { kind: 'tier', tier };
  return { kind: 'mixed', tier, split };
}

/**
 * The table and time range each part of a non-raw plan reads. The tier part ends a millisecond
 * before the split (the query template's upper bound is inclusive); the raw part starts at it.
 */
export function planParts(plan, rawTable, from, to) {
  const tierTable = `${rawTable}_${plan.tier.name}`;
  if (plan.kind === 'tier') return [{ table: tierTable, isTier: true, from, to }];
  return [
    { table: tierTable, isTier: true, from, to: new Date(+plan.split - 1) },
    { table: rawTable, isTier: false, from: plan.split, to },
  ];
}

/**
 * The two aggregates a part returns for one field: the sum of its values, and how many raw
 * windows with a value they stand for. A raw row is one window; a tier row is `samples` windows,
 * and a column that is null in it counts none.
 */
export function partAggregates(field, isTier) {
  return isTier
    ? [`sum(${field} * samples)`, `sum(CASE WHEN ${field} IS NULL THEN 0 ELSE samples END)`]
    : [`sum(${field})`, `count(${field})`];
}

/**
 * Merges part results into the rows the plain raw query would have returned. Part rows are
 * [time, tick, sum0, weight0, ..., sumN-1, weightN-1, ...metric]; merged rows are
 * [time, tick, value0, ..., valueN-1, ...metric], a bucket and series present in both parts
 * combined, value = sum / weight (null where nothing had a value), tick the later of the two.
 */
export function mergePartRows(parts, fieldCount) {
  const merged = new Map();
  for (const rows of parts) {
    for (const row of rows) {
      const metric = row.slice(2 + 2 * fieldCount);
      const key = JSON.stringify([new Date(row[0]).getTime(), ...metric]);
      let entry = merged.get(key);
      if (!entry) {
        entry = { time: row[0], tick: row[1], sums: new Array(fieldCount).fill(0), weights: new Array(fieldCount).fill(0), metric };
        merged.set(key, entry);
      } else if (row[1] !== null && (entry.tick === null || Number(row[1]) > Number(entry.tick))) {
        entry.tick = row[1];
      }

      for (let i = 0; i < fieldCount; i++) {
        entry.sums[i] += Number(row[2 + 2 * i] ?? 0);
        entry.weights[i] += Number(row[3 + 2 * i] ?? 0);
      }
    }
  }

  return [...merged.values()].map(e => [
    e.time,
    e.tick,
    ...e.sums.map((sum, i) => (e.weights[i] > 0 ? sum / e.weights[i] : null)),
    ...e.metric,
  ]);
}

/**
 * Looks up, and caches for `ttlMs`, the first timestamp of a raw table and of each tier that
 * exists. `exec(sql)` returns QuestDB's dataset rows.
 */
export function createTableInfo(exec, { ttlMs = 5 * 60 * 1000, now = () => Date.now() } = {}) {
  const cache = new Map();

  async function minTime(table) {
    const rows = await exec(`SELECT min(timestamp) FROM ${table}`);
    const value = rows?.[0]?.[0];
    return value ? new Date(value) : null;
  }

  async function load(rawTable) {
    const existing = new Set((await exec(
      `SELECT table_name FROM tables() WHERE table_name LIKE '${rawTable}%'`
    )).map(r => r[0]));

    const tiers = [];
    for (const tier of ROLLUP_TIERS) {
      const table = `${rawTable}_${tier.name}`;
      if (existing.has(table)) tiers.push({ ...tier, minTime: await minTime(table) });
    }

    return { rawMin: existing.has(rawTable) ? await minTime(rawTable) : null, tiers };
  }

  return async function tableInfo(rawTable) {
    const hit = cache.get(rawTable);
    if (hit && now() - hit.at < ttlMs) return hit.info;
    const info = await load(rawTable);
    cache.set(rawTable, { at: now(), info });
    return info;
  };
}

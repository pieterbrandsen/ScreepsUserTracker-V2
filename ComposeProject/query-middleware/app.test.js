import assert from 'node:assert/strict';
import test from 'node:test';
import {
  applyTeamParams,
  baseQuery,
  buildValuesQuery,
  planExecuteSource,
  substitutePart,
  buildRunComparisonQuery,
  formatRunStart,
  parseLooseBody,
  smoothRunComparisonData,
  substituteParameters,
  transformData,
  transformRunComparisonData,
} from './app.js';
import { planParts } from './rollupSource.js';

function createParams(overrides = {}) {
  return {
    datasource: 'mmo',
    data: 'structurecount',
    dataNames: 'Total',
    usedDataType: 'user',
    shards: ['shard0', 'shard1'],
    users: ['user1'],
    rooms: ['E1N1'],
    fromTime: '2026-09-01T00:00:00.000Z',
    toTime: '2026-09-02T00:00:00.000Z',
    sampleInterval: '4h',
    ...overrides,
  };
}

test('keeps individual user series at the selection limit', () => {
  const users = Array.from({ length: 100 }, (_, index) => `user${index}`);
  const params = applyTeamParams(createParams({ users }));

  assert.equal(params.aggregateSeries, false);
  assert.equal(params.metric, 'shard, user');
  assert.equal(params.users.length, 100);
});

test('aggregates every selected user above the selection limit', () => {
  const users = Array.from({ length: 101 }, (_, index) => `user${index}`);
  const params = applyTeamParams(createParams({ users, rooms: ['E1N1', 'E2N2'] }));
  const query = substituteParameters(baseQuery.query, params);

  assert.equal(params.aggregateSeries, true);
  assert.equal(params.metric, 'shard');
  assert.deepEqual(params.users, []);
  assert.deepEqual(params.rooms, []);
  assert.match(query, /max\(tick\) AS tick/);
  assert.match(query, /shard IN \('shard0','shard1'\)/);
  assert.doesNotMatch(query, /user IN/);
  assert.doesNotMatch(query, /room IN/);
});

test('keeps team queries grouped by team regardless of member count', () => {
  const users = Array.from({ length: 101 }, (_, index) => `user${index}`);
  const params = applyTeamParams(createParams({
    users: ['ignored'],
    teams: { alpha: users },
  }));

  assert.equal(params.aggregateSeries, false);
  assert.equal(params.metric.includes('AS team'), true);
  assert.equal(params.users.length, 101);
});

test('maps sampled rows to Grafana data points', () => {
  const data = transformData(createParams(), [[
    '2026-09-01T00:00:00.000000Z',
    123456,
    42.5,
    'shard0',
    'user1',
  ]]);

  assert.deepEqual(data, [{
    time: '2026-09-01T00:00:00.000000Z',
    tick: 123456,
    Total: 42.5,
    metric: 'shard0 user1',
  }]);
});

test('builds a run comparison query with tick and run filters', () => {
  const query = buildRunComparisonQuery({
    datasource: 'performance',
    data: 'controllerlevel',
    usedDataType: 'user',
    runs: ['run-a', 'run-b'],
    shards: ['performanceServer'],
    users: ['bot'],
    fromTick: 0,
    toTick: 50000,
  });

  assert.match(query, /FROM performance_user_history/);
  assert.match(query, /run_id IN \('run-a','run-b'\)/);
  assert.match(query, /tick >= 0 AND tick <= 50000/);
  assert.match(query, /shard IN \('performanceServer'\) AND user IN \('bot'\)/);
  assert.match(query, /GROUP BY tick, run_id, run_version, shard, user/);
});

test('leaves the tick filter out when neither bound is given', () => {
  const query = buildRunComparisonQuery({
    datasource: 'performance',
    data: 'controllerlevel',
    usedDataType: 'global',
    runs: ['run-a'],
    shards: ['performanceServer'],
    fromTick: '',
    toTick: '',
  });

  assert.doesNotMatch(query, /tick >=|tick <=/);
  assert.match(query, /WHERE run_id IN \('run-a'\)/);
});

test('applies only the bound that was supplied', () => {
  const lowerOnly = buildRunComparisonQuery({
    datasource: 'performance',
    data: 'controllerlevel',
    usedDataType: 'global',
    runs: ['run-a'],
    shards: ['performanceServer'],
    fromTick: 500,
  });

  assert.match(lowerOnly, /AND tick >= 500/);
  assert.doesNotMatch(lowerOnly, /tick <=/);

  const upperOnly = buildRunComparisonQuery({
    datasource: 'performance',
    data: 'controllerlevel',
    usedDataType: 'global',
    runs: ['run-a'],
    shards: ['performanceServer'],
    toTick: 900,
  });

  assert.match(upperOnly, /AND tick <= 900/);
  assert.doesNotMatch(upperOnly, /tick >=/);
});

test('rejects a tick bound that is not a whole tick number', () => {
  assert.throws(() => buildRunComparisonQuery({
    datasource: 'performance',
    data: 'controllerlevel',
    usedDataType: 'global',
    runs: ['run-a'],
    shards: ['performanceServer'],
    toTick: '50000; drop table x',
  }), /Invalid toTick/);
});

test('rejects a reversed tick range', () => {
  assert.throws(() => buildRunComparisonQuery({
    datasource: 'performance',
    data: 'controllerlevel',
    usedDataType: 'global',
    runs: ['run-a'],
    shards: ['performanceServer'],
    fromTick: 900,
    toTick: 100,
  }), /Invalid tick range/);
});

test('quotes a single bare value for every list parameter', () => {
  const parsed = parseLooseBody([
    '{',
    '  "datasource": "pandaserverperf",',
    '  "runs": 094009182026,',
    '  "shards": shard,',
    '  "users": W5N8,',
    '  "rooms": W5N8,',
    '  "toTick": ""',
    '}',
  ].join('\n'));

  assert.deepEqual(parsed.runs, ['094009182026']);
  assert.deepEqual(parsed.shards, ['shard']);
  assert.deepEqual(parsed.users, ['W5N8']);
  assert.deepEqual(parsed.rooms, ['W5N8']);
  assert.equal(parsed.datasource, 'pandaserverperf');
});

test('still expands the multi-value glob form', () => {
  const parsed = parseLooseBody('{"runs": {094009182026,092309182026}, "users": {a,b}}');

  assert.deepEqual(parsed.runs, ['094009182026', '092309182026']);
  assert.deepEqual(parsed.users, ['a', 'b']);
});

test('leaves a body that is already valid JSON alone', () => {
  const parsed = parseLooseBody('{"runs": ["a"], "shards": ["shard"], "fromTick": "5"}');

  assert.deepEqual(parsed.runs, ['a']);
  assert.equal(parsed.fromTick, '5');
});

test('rejects unsafe table and field identifiers in run comparisons', () => {
  assert.throws(() => buildRunComparisonQuery({
    datasource: 'performance; drop table x',
    data: 'controllerlevel',
    usedDataType: 'global',
    runs: ['run-a'],
    shards: ['performanceServer'],
    fromTick: 0,
    toTick: 100,
  }), /Invalid datasource/);
});

test('pivots comparison rows into one numeric series per run', () => {
  const data = transformRunComparisonData([
    [100, 'run-a', 'v1', 'performanceServer', 3],
    [100, 'run-b', 'v2', 'performanceServer', 4],
    [200, 'run-a', 'v1', 'performanceServer', 5],
  ]);

  // Every row shares the one shard, so naming it in each series would tell them apart no better.
  assert.deepEqual(data, [
    { tick: 100, 'v1 · run-a': 3, 'v2 · run-b': 4 },
    { tick: 200, 'v1 · run-a': 5 },
  ]);
});

test('keeps a metric column that actually separates the series', () => {
  const data = transformRunComparisonData([
    [100, 'run-a', 'v1', 'shard0', 3],
    [100, 'run-a', 'v1', 'shard1', 4],
  ]);

  assert.deepEqual(data, [
    { tick: 100, 'v1 · run-a · shard0': 3, 'v1 · run-a · shard1': 4 },
  ]);
});

test('reads the start time out of a HHmmMMDDYYYY run id', () => {
  assert.equal(formatRunStart('072909182026'), '09-18 07:29');
  assert.equal(formatRunStart('203209172026'), '09-17 20:32');
});

test('leaves a run id it cannot parse alone', () => {
  assert.equal(formatRunStart('run-20260917T184753150Z-7b44e7f4'), 'run-20260917T184753150Z-7b44e7f4');
  assert.equal(formatRunStart('unknown-run'), 'unknown-run');
});

test('leaves comparison data raw without a smoothing window', () => {
  const rows = [{ tick: 10, a: 1 }, { tick: 20, a: 5 }];
  assert.equal(smoothRunComparisonData(rows, undefined), rows);
  assert.equal(smoothRunComparisonData(rows, 0), rows);
});

test('averages each series over a centred window measured in ticks', () => {
  const data = smoothRunComparisonData([
    { tick: 10, a: 0 },
    { tick: 20, a: 6 },
    { tick: 30, a: 3 },
    { tick: 40, a: 9 },
  ], 20);

  // A 20-tick window reaches 10 ticks either side, so each point sees its neighbours and no further.
  assert.deepEqual(data, [
    { tick: 10, a: 3 },
    { tick: 20, a: 3 },
    { tick: 30, a: 6 },
    { tick: 40, a: 6 },
  ]);
});

test('smooths a series only over the ticks it has', () => {
  const data = smoothRunComparisonData([
    { tick: 10, a: 2, b: 4 },
    { tick: 20, a: 4, b: 8 },
    { tick: 30, a: 6 },
  ], 1000);

  // b stopped at tick 20: it is not invented at 30, and a's tail does not dilute it.
  assert.deepEqual(data, [
    { tick: 10, a: 4, b: 6 },
    { tick: 20, a: 4, b: 6 },
    { tick: 30, a: 4 },
  ]);
});

test('queries each part on its own table with sums and weights instead of averages', async () => {
  const params = applyTeamParams(createParams({ fromTime: '2026-08-01T00:00:00.000Z', toTime: '2026-11-26T00:00:00.000Z' }));
  const tableInfo = async table => {
    assert.equal(table, 'mmo_user_history');
    return {
      rawMin: new Date('2026-11-12T00:00:00.141Z'),
      tiers: [{ name: '1h', seconds: 3600, minTime: new Date('2026-08-24T00:00:00.000Z') }],
    };
  };

  const plan = await planExecuteSource(params, tableInfo);
  assert.equal(plan.kind, 'mixed');
  const [tier, raw] = planParts(plan, 'mmo_user_history', new Date(params.fromTime), new Date(params.toTime))
    .map(part => substitutePart(baseQuery.query, params, part));

  assert.match(tier, /FROM mmo_user_history_1h\s+WHERE timestamp >= '2026-08-01T00:00:00.000Z' AND timestamp <= '2026-11-11T23:59:59.999Z'/);
  assert.match(tier, /sum\(structurecount \* samples\) AS s0, sum\(CASE WHEN structurecount IS NULL THEN 0 ELSE samples END\) AS w0/);
  assert.match(raw, /FROM mmo_user_history\s+WHERE timestamp >= '2026-11-12T00:00:00.000Z' AND timestamp <= '2026-11-26T00:00:00.000Z'/);
  assert.match(raw, /sum\(structurecount\) AS s0, count\(structurecount\) AS w0/);
  for (const query of [tier, raw]) {
    assert.match(query, /AND shard IN \('shard0','shard1'\) AND user IN \('user1'\)/);
    assert.match(query, /SAMPLE BY 4h\s+ALIGN TO CALENDAR/);
    assert.doesNotMatch(query, /UNION/);
  }
});

test('keeps the raw query unchanged when the table has no tiers or the lookup fails', async () => {
  const params = applyTeamParams(createParams());
  const noTiers = await planExecuteSource(params, async () => ({ rawMin: null, tiers: [] }));
  const failed = await planExecuteSource(params, async () => { throw new Error('QuestDB down'); });

  assert.deepEqual(noTiers, { kind: 'raw' });
  assert.deepEqual(failed, { kind: 'raw' });
  assert.match(substituteParameters(baseQuery.query, params), /avg\(structurecount\) AS 'Total'/);
});

test('rejects an unsafe table name before any tier lookup', async () => {
  let looked = false;
  await assert.rejects(
    planExecuteSource(createParams({ datasource: "mmo; DROP TABLE x" }), async () => { looked = true; }),
    /Invalid datasource/);
  assert.equal(looked, false);
});

test('lists variable values from raw and the coarsest tier together', () => {
  const query = buildValuesQuery({ datasource: 'mmo', usedDataType: 'room', column: 'room', shards: ['shard0'], users: ['u1', "o'neil"] }, '1d');
  assert.equal(query,
    "SELECT value FROM (SELECT DISTINCT room AS value FROM mmo_room_history WHERE shard IN ('shard0') AND user IN ('u1','o''neil') " +
    "UNION SELECT DISTINCT room AS value FROM mmo_room_history_1d WHERE shard IN ('shard0') AND user IN ('u1','o''neil')) ORDER BY value");
});

test('lists variable values from raw alone where there are no tiers', () => {
  assert.equal(buildValuesQuery({ datasource: 'seasonal', usedDataType: 'user', column: 'user', shards: ['shardSeason'] }),
    "SELECT value FROM (SELECT DISTINCT user AS value FROM seasonal_user_history WHERE shard IN ('shardSeason')) ORDER BY value");
});

test('refuses a variable column the table type does not have', () => {
  assert.throws(() => buildValuesQuery({ datasource: 'mmo', usedDataType: 'user', column: 'room' }), /Invalid column/);
  assert.throws(() => buildValuesQuery({ datasource: 'mmo', usedDataType: 'user', column: 'user; DROP' }), /Invalid column/);
});

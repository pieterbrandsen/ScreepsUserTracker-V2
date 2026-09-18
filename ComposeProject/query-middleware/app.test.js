import assert from 'node:assert/strict';
import test from 'node:test';
import {
  applyTeamParams,
  baseQuery,
  buildRunComparisonQuery,
  substituteParameters,
  transformData,
  transformRunComparisonData,
} from './app.js';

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

  assert.deepEqual(data, [
    {
      tick: 100,
      'v1 · run-a · performanceServer': 3,
      'v2 · run-b · performanceServer': 4,
    },
    {
      tick: 200,
      'v1 · run-a · performanceServer': 5,
    },
  ]);
});

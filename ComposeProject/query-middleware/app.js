import express from 'express';
import axios from 'axios';
import cors from 'cors';
import bodyParser from 'body-parser';
import http from 'http';
import https from 'https';
import pg from 'pg';
import { createTableInfo, intervalSeconds, mergePartRows, partAggregates, planParts, planSource } from './rollupSource.js';

const { Pool } = pg;

const app = express();
app.use(bodyParser.text({ type: '*/*', limit: '500mb' }));

const PORT = 9001;
const QUESTDB_URL = 'http://questdb:9000';

// QuestDB's HTTP port serves the REST API, the web console and ILP ingestion together, so once
// http.user/http.password are set every REST call needs them too. Built once and left undefined
// when unset, which keeps this a no-op until auth is turned on.
const questHttpAuth = process.env.QUESTDB_HTTP_USER
  ? { username: process.env.QUESTDB_HTTP_USER, password: process.env.QUESTDB_HTTP_PASSWORD || '' }
  : undefined;

const pgPool = new Pool({
  host: process.env.QUESTDB_PG_HOST || 'questdb',
  port: Number.parseInt(process.env.QUESTDB_PG_PORT || '8812'),
  user: process.env.QUESTDB_PG_USER,
  password: process.env.QUESTDB_PG_PASSWORD,
  database: process.env.QUESTDB_PG_DATABASE || 'qdb',
  max: 20,
  idleTimeoutMillis: 30000,
  connectionTimeoutMillis: 600000,
  query_timeout: 600000,
  statement_timeout: 600000
});

const httpAgent = new http.Agent({
  keepAlive: true,
  keepAliveMsecs: 300000,
  maxSockets: 100,
  maxFreeSockets: 10,
  timeout: 600000
});

const httpsAgent = new https.Agent({
  keepAlive: true,
  keepAliveMsecs: 300000,
  maxSockets: 100,
  maxFreeSockets: 10,
  timeout: 600000
});

app.use(cors());
app.use(express.json({ limit: '500mb' }));

const globalDataTypeFilter = "AND shard IN ({{shards}})";
const userDataTypeFilter = "AND shard IN ({{shards}}) AND user IN ({{users}})";
const roomDataTypeFilter = "AND shard IN ({{shards}}) AND user IN ({{users}}) AND room IN ({{rooms}})";
const MAX_INDIVIDUAL_SERIES = 100;
const identifierPattern = /^[A-Za-z_][A-Za-z0-9_]*$/;

export const baseQuery = {
  query: `SELECT timestamp as time, max(tick) AS tick, {{data}}, {{metric}}
FROM {{datasource}}_{{usedDataType}}_history
WHERE timestamp >= '{{fromTime}}' AND timestamp <= '{{toTime}}'
{{usedDataTypeFilter}}
SAMPLE BY {{sampleInterval}}
ALIGN TO CALENDAR`,
  params: [
    'datasource',
    'metric',
    'data',
    'dataNames',
    'usedDataType',
    'shards',
    'users',
    'rooms',
    'fromTime',
    'toTime',
    'sampleInterval'
  ],
};

export const runComparisonQuery = {
  query: `SELECT tick, run_id, run_version, {{metric}}, avg({{data}}) AS value
FROM {{datasource}}_{{usedDataType}}_history
WHERE run_id IN ({{runs}}){{tickFilter}}
{{usedDataTypeFilter}}
GROUP BY tick, run_id, run_version, {{metric}}
ORDER BY tick`,
  params: [
    'datasource',
    'data',
    'usedDataType',
    'runs',
    'shards',
    'users',
    'rooms',
    'fromTick',
    'toTick',
    'smoothTicks'
  ],
  optionalParams: ['fromTick', 'toTick', 'smoothTicks'],
};

export function parseLooseBody(bodyText) {
  if (!bodyText || typeof bodyText !== 'string') return {};

  try {
    return JSON.parse(bodyText);
  } catch { }

  let normalized = bodyText;

  function quoteListItems(inner) {
    return inner
      .split(',')
      .map(v => v.trim())
      .filter(Boolean)
      .map(v => `"${v.replace(/^["']|["']$/g, '').replace(/"/g, '\\"')}"`)
      .join(',');
  }

  try {
    // Grafana writes a multi-value variable as {a,b}, but bare when exactly one value is selected.
    // A bare value is only valid JSON when it happens to be a number, so a run id starting before
    // 10:00 ("094009182026") or any room name ("W5N8") has to be quoted here or the body is lost.
    for (const key of ['shards', 'users', 'rooms', 'runs']) {
      normalized = normalized.replace(
        new RegExp(`"${key}"\\s*:\\s*\\{([^{}]*)\\}`, 'gs'),
        (_, inner) => `"${key}": [${quoteListItems(inner)}]`
      );
      normalized = normalized.replace(
        new RegExp(`"${key}"\\s*:\\s*([A-Za-z0-9_.\\-]+)(\\s*[,}])`, 'g'),
        (_, value, end) => `"${key}": ["${value}"]${end}`
      );
    }

    normalized = normalized.replace(/,(\s*[\]}])/g, '$1');

    return JSON.parse(normalized);
  } catch (err) {
    console.error('❌ Still failed to normalize partial JSON:', err.message);
    console.error('Normalized body start:', normalized.slice(0, 1000));
    console.error('Normalized body end:', normalized.slice(-1000));
    return {};
  }
}

function requireIdentifier(value, name) {
  if (!identifierPattern.test(String(value))) {
    throw new Error(`Invalid ${name}`);
  }
  return value;
}

const sampleIntervalPattern = /^\d+[smhdMy]$/;

function requireSampleInterval(value) {
  if (!sampleIntervalPattern.test(String(value))) {
    throw new Error('Invalid sampleInterval');
  }
  return value;
}

function escapeSqlString(value) {
  return String(value).replaceAll(/'/g, "''");
}

function formatArrayParam(value) {
  if (Array.isArray(value)) {
    return value.map(v => `'${escapeSqlString(v)}'`).join(',');
  }

  return `'${escapeSqlString(value)}'`;
}

export function hasTeams(params) {
  return params.teams && typeof params.teams === 'object' && Object.keys(params.teams).length > 0;
}

export function selectionSize(selection) {
  return Array.isArray(selection) ? selection.length : selection ? 1 : 0;
}

export function shouldAggregateSeries(params) {
  if (hasTeams(params)) {
    return false;
  }

  if (params.usedDataType === 'user') {
    return selectionSize(params.users) > MAX_INDIVIDUAL_SERIES;
  }

  if (params.usedDataType === 'room') {
    return selectionSize(params.users) > MAX_INDIVIDUAL_SERIES ||
      selectionSize(params.rooms) > MAX_INDIVIDUAL_SERIES;
  }

  return false;
}

function getTeamUsers(teams) {
  return [...new Set(Object.values(teams).flat())];
}

function buildTeamCase(teams) {
  const cases = Object.entries(teams).map(([teamName, users]) => {
    return `WHEN user IN (${formatArrayParam(users)}) THEN '${escapeSqlString(teamName)}'`;
  });

  return `CASE ${cases.join(' ')} ELSE 'unknown_team' END`;
}

export function getMetric(params) {
  if (params.aggregateSeries) {
    return 'shard';
  }

  if (hasTeams(params)) {
    const teamCase = buildTeamCase(params.teams);

    switch (params.usedDataType) {
      case 'global':
        return 'shard';
      case 'user':
        return `${teamCase} AS team`;
      case 'room':
        return `${teamCase} AS team, room`;
      default:
        return 'unknown_metric';
    }
  }

  switch (params.usedDataType) {
    case 'global':
      return 'shard';
    case 'user':
      return 'shard, user';
    case 'room':
      return 'shard, room';
    default:
      return 'unknown_metric';
  }
}

export function applyTeamParams(params) {
  if (hasTeams(params)) {
    params.users = getTeamUsers(params.teams);
  }

  params.aggregateSeries = shouldAggregateSeries(params);
  if (params.aggregateSeries) {
    params.users = [];
    params.rooms = [];
  }

  params.metric = getMetric(params);
  return params;
}

function getRequiredParams(params) {
  const required = [...baseQuery.params];

  if (params.usedDataType === 'global') {
    return required.filter(param => !['users', 'rooms'].includes(param));
  }

  if (params.usedDataType === 'user') {
    return required.filter(param => param !== 'rooms');
  }

  return required;
}

function validateExecuteParams(params) {
  // These land in identifier positions - a table name and aggregate arguments - where quoting
  // cannot save us, so they must look like identifiers or the request is refused. Everything the
  // caller supplies is otherwise interpolated into SQL as-is, and this endpoint is reachable from
  // the published port.
  requireIdentifier(params.datasource, 'datasource');
  if (!['global', 'user', 'room'].includes(params.usedDataType)) {
    throw new Error('Invalid usedDataType');
  }
  String(params.data).split(',').forEach(field => requireIdentifier(field.trim(), 'data field'));
  if (params.sampleInterval !== undefined) {
    requireSampleInterval(params.sampleInterval);
  }
}

/**
 * Where the history the query asks for lives: the raw table while it reaches back to fromTime,
 * otherwise a rollup tier for the older part (see rollupSource.js). Anything unexpected - no
 * tiers, an unparseable time, a failed lookup - reads the raw table, exactly as before tiers.
 */
export async function planExecuteSource(params, tableInfo) {
  validateExecuteParams(params);
  const from = new Date(params.fromTime);
  const to = new Date(params.toTime);
  if (Number.isNaN(+from) || Number.isNaN(+to)) return { kind: 'raw' };

  try {
    const info = await tableInfo(`${params.datasource}_${params.usedDataType}_history`);
    return planSource({ ...info, from, to, sampleSeconds: intervalSeconds(params.sampleInterval) });
  } catch (error) {
    console.error('Rollup lookup failed, reading the raw table:', error.message);
    return { kind: 'raw' };
  }
}

/**
 * The query for one part of a split plan: the template on that part's table and time range,
 * returning a sum and a weight per field instead of an average (see mergePartRows).
 */
export function substitutePart(query, params, part) {
  const partParams = { ...params, fromTime: part.from.toISOString(), toTime: part.to.toISOString() };
  return substituteParameters(
    query.replaceAll('{{datasource}}_{{usedDataType}}_history', part.table),
    partParams,
    (field, i) => {
      const [sum, weight] = partAggregates(field, part.isTier);
      return `${sum} AS s${i}, ${weight} AS w${i}`;
    });
}

const averageAggregate = (field, i, name) => `avg(${field}) AS '${name}'`;

export function substituteParameters(query, params, dataAggregates = averageAggregate) {
  validateExecuteParams(params);

  let substituted = query;

  if (params.aggregateSeries || params.usedDataType === 'global') {
    substituted = substituted.replaceAll('{{usedDataTypeFilter}}', globalDataTypeFilter);
  } else if (params.usedDataType === 'user') {
    substituted = substituted.replaceAll('{{usedDataTypeFilter}}', userDataTypeFilter);
  } else if (params.usedDataType === 'room') {
    substituted = substituted.replaceAll('{{usedDataTypeFilter}}', roomDataTypeFilter);
  }

  Object.keys(params).forEach(key => {
    let value = params[key];
    const placeholder = `{{${key}}}`;

    if (Array.isArray(value) || (typeof value === 'string' && ['shards', 'users', 'rooms'].includes(key))) {
      value = Array.isArray(value) ? formatArrayParam(value) : `'${escapeSqlString(value)}'`;
    }

    // fromTime and toTime sit inside quotes in the template, so an apostrophe would close the
    // string and the rest would be SQL.
    if (key === 'fromTime' || key === 'toTime') {
      value = escapeSqlString(value);
    }

    if (key === 'data') {
      const dataNames = params.dataNames.split(',').map(v => v.trim());
      const dataFields = value.split(',').map(v => v.trim());

      value = dataFields
        .map((field, i) => dataAggregates(field, i, escapeSqlString(dataNames[i])))
        .join(', ');
    }

    substituted = substituted.replaceAll(new RegExp(placeholder, 'g'), value);
  });

  return substituted;
}

// Blank means unbounded rather than zero, so an empty dashboard textbox widens the query instead of failing it.
function parseOptionalTick(value, name) {
  if (value === undefined || value === null || String(value).trim() === '') {
    return undefined;
  }

  const trimmed = String(value).trim();
  const tick = Number.parseInt(trimmed, 10);
  if (!Number.isSafeInteger(tick) || tick < 0 || String(tick) !== trimmed) {
    throw new Error(`Invalid ${name}`);
  }

  return tick;
}

function getComparisonRequiredParams(params) {
  const required = runComparisonQuery.params
    .filter(param => !runComparisonQuery.optionalParams.includes(param));
  if (params.usedDataType === 'global') {
    return required.filter(param => !['users', 'rooms'].includes(param));
  }
  if (params.usedDataType === 'user') {
    return required.filter(param => param !== 'rooms');
  }
  return required;
}

export function buildRunComparisonQuery(params) {
  requireIdentifier(params.datasource, 'datasource');
  requireIdentifier(params.data, 'data field');
  if (!['global', 'user', 'room'].includes(params.usedDataType)) {
    throw new Error('Invalid usedDataType');
  }

  const fromTick = parseOptionalTick(params.fromTick, 'fromTick');
  const toTick = parseOptionalTick(params.toTick, 'toTick');
  if (fromTick !== undefined && toTick !== undefined && toTick < fromTick) {
    throw new Error('Invalid tick range');
  }

  const bounds = [];
  if (fromTick !== undefined) {
    bounds.push(`tick >= ${fromTick}`);
  }
  if (toTick !== undefined) {
    bounds.push(`tick <= ${toTick}`);
  }

  const comparisonParams = {
    ...params,
    tickFilter: bounds.length > 0 ? `\n  AND ${bounds.join(' AND ')}` : '',
    metric: getMetric({ ...params, aggregateSeries: false }),
  };
  let query = runComparisonQuery.query;
  if (params.usedDataType === 'global') {
    query = query.replaceAll('{{usedDataTypeFilter}}', globalDataTypeFilter);
  } else if (params.usedDataType === 'user') {
    query = query.replaceAll('{{usedDataTypeFilter}}', userDataTypeFilter);
  } else {
    query = query.replaceAll('{{usedDataTypeFilter}}', roomDataTypeFilter);
  }

  for (const [key, rawValue] of Object.entries(comparisonParams)) {
    const placeholder = `{{${key}}}`;
    let value = rawValue;
    if (['runs', 'shards', 'users', 'rooms'].includes(key)) {
      value = formatArrayParam(rawValue);
    }
    query = query.replaceAll(placeholder, String(value));
  }
  return query;
}

export function transformData(params, dataArray) {
  const dataNames = params.dataNames.split(',').map(v => v.trim());
  const dataList = [];

  for (const entry of dataArray) {
    const dataEntry = { time: entry[0], tick: entry[1] };
    const metricParts = [];
    let valueIndex = 0;

    for (let i = 2; i < entry.length; i++) {
      const item = entry[i];

      if (typeof item === 'number') {
        dataEntry[dataNames[valueIndex]] = item;
        valueIndex++;
      } else if (typeof item === 'string') {
        metricParts.push(item);
      }
    }

    dataEntry.metric = metricParts.join(' ').trim();
    dataList.push(dataEntry);
  }

  return dataList;
}

// A run id is HHmmMMDDYYYY, so it already carries the start time; rendering it as a date is the
// same information in a form a legend can be read at a glance.
const runIdTimestampPattern = /^(\d{2})(\d{2})(\d{2})(\d{2})\d{4}$/;

export function formatRunStart(runId) {
  const match = runIdTimestampPattern.exec(runId);
  if (!match) {
    return runId;
  }

  const [, hour, minute, month, day] = match;
  return `${month}-${day} ${hour}:${minute}`;
}

export function transformRunComparisonData(dataArray) {
  const parsed = [];
  let metricWidth = 0;

  for (const entry of dataArray) {
    const metricParts = entry.slice(3, -1).map(part => (part === null ? '' : String(part)));
    if (metricParts.length > metricWidth) {
      metricWidth = metricParts.length;
    }

    parsed.push({
      tick: Number(entry[0]),
      runId: String(entry[1] || 'unknown-run'),
      version: String(entry[2] || ''),
      metricParts,
      value: entry.at(-1),
    });
  }

  // A metric column holding the same value on every row cannot tell two series apart, so it is
  // only noise in the legend. One shard, one user, and it disappears; add a second and it returns.
  const discriminating = [];
  for (let column = 0; column < metricWidth; column++) {
    const seen = new Set();
    for (const row of parsed) {
      seen.add(row.metricParts[column] || '');
    }
    discriminating.push(seen.size > 1);
  }

  const rowsByTick = new Map();
  for (const row of parsed) {
    const parts = [row.version, formatRunStart(row.runId)];
    for (let column = 0; column < metricWidth; column++) {
      if (discriminating[column] && row.metricParts[column]) {
        parts.push(row.metricParts[column]);
      }
    }

    const series = parts.filter(Boolean).join(' · ') || row.runId;
    const existing = rowsByTick.get(row.tick) || { tick: row.tick };
    existing[series] = row.value;
    rowsByTick.set(row.tick, existing);
  }

  return [...rowsByTick.values()].sort((left, right) => left.tick - right.tick);
}

// A centred moving average over a window measured in ticks, not rows, so the same setting means the
// same thing whatever the run's sample interval. Centred rather than trailing so a curve is smoothed
// in place instead of shifted later by half the window, which would misplace milestones.
// Each series is averaged only over its own samples: a run that ended earlier is not dragged towards
// zero by ticks it never reached, and keeps exactly the ticks it had.
export function smoothRunComparisonData(rows, windowTicks) {
  if (!windowTicks) {
    return rows;
  }

  const half = windowTicks / 2;
  const samplesBySeries = new Map();
  for (const row of rows) {
    for (const [series, value] of Object.entries(row)) {
      if (series === 'tick' || typeof value !== 'number' || !Number.isFinite(value)) {
        continue;
      }
      if (!samplesBySeries.has(series)) {
        samplesBySeries.set(series, []);
      }
      samplesBySeries.get(series).push({ tick: row.tick, value });
    }
  }

  const smoothedByTick = new Map(rows.map(row => [row.tick, { ...row }]));
  for (const [series, samples] of samplesBySeries) {
    let start = 0;
    let end = 0;
    let sum = 0;
    for (const sample of samples) {
      while (end < samples.length && samples[end].tick <= sample.tick + half) {
        sum += samples[end].value;
        end++;
      }
      while (samples[start].tick < sample.tick - half) {
        sum -= samples[start].value;
        start++;
      }
      smoothedByTick.get(sample.tick)[series] = sum / (end - start);
    }
  }

  return rows.map(row => smoothedByTick.get(row.tick));
}

async function executeQuery(finalQuery) {
  if (finalQuery.trim().length > 8000) {
    const pgResult = await pgPool.query(finalQuery.trim());
    return pgResult.rows.map(row => Object.values(row));
  }

  const questResponse = await axios.get(`${QUESTDB_URL}/exec`, {
        auth: questHttpAuth,
    params: { query: finalQuery.trim(), count: true },
    timeout: 600000,
    maxContentLength: Infinity,
    maxBodyLength: Infinity,
    httpAgent,
    httpsAgent
  });
  return questResponse.data?.dataset || questResponse.data || [];
}

const tableInfo = createTableInfo(executeQuery);

const valueColumns = { global: ['shard'], user: ['shard', 'user'], room: ['shard', 'user', 'room'] };

/**
 * Distinct values of one key column for a dashboard variable, from the raw table and its
 * coarsest rollup tier together: raw rows only reach back so far, and a user or room that
 * stopped appearing before that is still in the tier and still worth selecting.
 */
export function buildValuesQuery(params, coarsestTier) {
  requireIdentifier(params.datasource, 'datasource');
  if (!valueColumns[params.usedDataType]) throw new Error('Invalid usedDataType');
  const column = params.column;
  if (!valueColumns[params.usedDataType].includes(column)) throw new Error('Invalid column');

  const filters = [];
  if (column !== 'shard' && selectionSize(params.shards) > 0) filters.push(`shard IN (${formatArrayParam(params.shards)})`);
  if (column === 'room' && selectionSize(params.users) > 0) filters.push(`user IN (${formatArrayParam(params.users)})`);
  const where = filters.length > 0 ? ` WHERE ${filters.join(' AND ')}` : '';

  const rawTable = `${params.datasource}_${params.usedDataType}_history`;
  const tables = coarsestTier ? [rawTable, `${rawTable}_${coarsestTier}`] : [rawTable];
  const union = tables.map(table => `SELECT DISTINCT ${column} AS value FROM ${table}${where}`).join(' UNION ');
  return `SELECT value FROM (${union}) ORDER BY value`;
}

app.post('/api/values', async (req, res) => {
  const params = parseLooseBody(req.body);
  let finalQuery = '';
  try {
    buildValuesQuery(params); // validates every identifier before any table name is built from them
    const info = await tableInfo(`${params.datasource}_${params.usedDataType}_history`).catch(() => ({ tiers: [] }));
    const coarsest = info.tiers.filter(t => t.minTime).at(-1);
    finalQuery = buildValuesQuery(params, coarsest?.name);
    const rows = await executeQuery(finalQuery);
    res.json({ executedQuery: finalQuery, data: rows.map(row => ({ value: row[0] })) });
  } catch (error) {
    console.error('Values query error:', error.message);
    res.status(error.response ? error.response.status : 400).json({
      error: 'Values query failed',
      message: error.response?.data?.error || error.message,
      executedQuery: finalQuery,
    });
  }
});

app.get('/api/query', (req, res) => {
  res.json({
    ...baseQuery,
    optionalParams: ['teams'],
    teamsExample: {
      teamA: ['user1', 'user2'],
      teamB: ['user3']
    }
  });
});

app.get('/api/run-comparison', (req, res) => {
  res.json(runComparisonQuery);
});

app.post('/api/run-comparison', async (req, res) => {
  req.setTimeout(900000);
  res.setTimeout(900000);
  const params = parseLooseBody(req.body);
  let finalQuery = '';

  try {
    const requiredParams = getComparisonRequiredParams(params);
    const missingParams = requiredParams.filter(param => params[param] === undefined || params[param] === '');
    if (missingParams.length > 0) {
      return res.status(400).json({ error: 'Missing required parameters', missing: missingParams, required: requiredParams });
    }

    // Blank or 0 leaves the data raw, so the dashboard's default changes nothing.
    const smoothTicks = parseOptionalTick(params.smoothTicks, 'smoothTicks');
    finalQuery = buildRunComparisonQuery(params);
    const dataArray = await executeQuery(finalQuery);
    return res.json({
      executedQuery: finalQuery.trim(),
      parameters: params,
      data: smoothRunComparisonData(transformRunComparisonData(dataArray), smoothTicks)
    });
  } catch (error) {
    console.error('Run comparison query error:', error.message);
    if (error.response) {
      return res.status(error.response.status).json({
        error: 'QuestDB error',
        message: error.response.data?.error || error.message,
        executedQuery: finalQuery.trim()
      });
    }
    return res.status(500).json({ error: 'Internal server error', message: error.message, executedQuery: finalQuery.trim() });
  }
});

app.post('/api/execute', async (req, res) => {
  req.setTimeout(900000);
  res.setTimeout(900000);

  const params = applyTeamParams(parseLooseBody(req.body));
  let finalQuery = '';

  try {
    const requiredParams = getRequiredParams(params);
    const missingParams = requiredParams.filter(param => !params[param]);

    if (missingParams.length > 0) {
      console.log('Missing required parameters', missingParams);

      return res.status(400).json({
        error: 'Missing required parameters',
        missing: missingParams,
        required: requiredParams,
      });
    }

    const plan = await planExecuteSource(params, tableInfo);
    if (plan.kind !== 'raw') {
      const rawTable = `${params.datasource}_${params.usedDataType}_history`;
      const parts = planParts(plan, rawTable, new Date(params.fromTime), new Date(params.toTime));
      const queries = parts.map(part => substitutePart(baseQuery.query, params, part));
      finalQuery = queries.join(';\n');
      console.log('\r\n\r\nExecuting split query:', plan.kind, plan.tier.name, queries.map(q => q.length).join('+'), 'chars');
      const results = await Promise.all(queries.map(executeQuery));
      const fieldCount = String(params.data).split(',').length;
      const dataArray = mergePartRows(results, fieldCount);
      console.log(`Split query executed successfully, returned ${dataArray.length} rows.`);
      return res.json({ executedQuery: finalQuery, parameters: params, data: transformData(params, dataArray) });
    }

    finalQuery = substituteParameters(baseQuery.query, params);
    console.log('\r\n\r\nExecuting Query Length:', finalQuery.trim().length, 'chars');

    const queryLength = finalQuery.trim().length;

    if (queryLength > 8000) {
      console.log('Using PostgreSQL wire protocol (query too long for REST API)');

      const pgResult = await pgPool.query(finalQuery.trim());
      const dataArray = pgResult.rows.map(row => Object.values(row));

      console.log(`Query executed successfully via PG, returned ${dataArray.length} rows.`);

      res.json({
        executedQuery: finalQuery.trim(),
        parameters: params,
        data: transformData(params, dataArray)
      });
    } else {
      console.log('Using REST API');

      const questResponse = await axios.get(`${QUESTDB_URL}/exec`, {
        auth: questHttpAuth,
        params: {
          query: finalQuery.trim(),
          count: true
        },
        timeout: 600000,
        maxContentLength: Infinity,
        maxBodyLength: Infinity,
        httpAgent,
        httpsAgent
      });

      const dataArray = questResponse.data?.dataset || questResponse.data || [];

      console.log(`Query executed successfully via REST, returned ${dataArray.length} rows.`);

      res.json({
        executedQuery: finalQuery.trim(),
        parameters: params,
        data: transformData(params, dataArray)
      });
    }
  } catch (error) {
    console.error('Query execution error:', error.message);
    console.error('Executed Query:', finalQuery.trim());

    if (error.response) {
      res.status(error.response.status).json({
        error: 'QuestDB error',
        message: error.response.data?.error || error.message,
        executedQuery: finalQuery.trim()
      });
    } else {
      res.status(500).json({
        error: 'Internal server error',
        message: error.message
      });
    }
  }
});

app.get('/api/debug', (req, res) => {
  try {
    const params = applyTeamParams({ ...req.query });

    if (typeof params.teams === 'string') {
      params.teams = JSON.parse(params.teams);
      applyTeamParams(params);
    }

    const requiredParams = getRequiredParams(params);
    const missingParams = requiredParams.filter(param => !params[param]);

    if (missingParams.length > 0) {
      return res.status(400).json({
        error: 'Missing required parameters for debug',
        missing: missingParams,
        required: requiredParams,
      });
    }

    const finalQuery = substituteParameters(baseQuery.query, params);

    res.json({
      parameters: params,
      template: baseQuery.query,
      finalQuery: finalQuery.trim(),
      params: baseQuery.params,
    });
  } catch (error) {
    res.status(500).json({ error: error.message });
  }
});

if (process.env.NODE_ENV !== 'test') {
  const server = app.listen(PORT, () => {
    console.log(`Query Middleware running on port ${PORT}`);
    console.log(`Available endpoints:`);
    console.log(`  GET /api/query - Get base query template info`);
    console.log(`  POST /api/execute - Execute query with parameters`);
    console.log(`  GET /api/debug - Debug query substitution`);
    console.log(`\nScreeps Base Query Template:`);
    console.log(`\nParameters: ${baseQuery.params.join(', ')}`);
  });

  server.timeout = 900000;
  server.keepAliveTimeout = 900000;
  server.headersTimeout = 910000;
}

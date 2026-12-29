# ScreepsUserTracker

ScreepsUserTracker is a tool designed to track and analyze user activity in the game Screeps. It collects data from various sources, processes it, and provides insights into player behavior, performance, and trends over time.

## Performance run history

Run history is opt-in. Add these settings to the tracker's `App*.config` when tracking a server that resets its game tick between performance runs:

```xml
<add key="RUN_HISTORY_ENABLED" value="true" />
<add key="RUN_VERSION" value="my-bot-version-or-commit" />
<add key="RUN_VERSION_AUTO_INCREMENT" value="false" />
<add key="RUN_VERSION_PREFIX" value="my-bot" />
<add key="WRITE_HISTORY_FILES" value="true" />
```

`RUN_HISTORY_ENABLED` defaults to `false`, so regular trackers do not get run metadata or new QuestDB columns. `RUN_VERSION` is an optional static human-readable label; the tracker always generates a unique `run_id`. A backwards-moving server tick automatically starts a new run and resets that shard's synchronization cursor, allowing tick zero and later ticks to be collected again.

Set `RUN_VERSION_AUTO_INCREMENT=true` to replace the static version with `<prefix>-<number>`, incrementing only when a new run is created. The counter is persisted across tracker restarts. `RUN_VERSION_PREFIX` is used first, then `RUN_VERSION`, then `SERVER_NAME`, and finally `run` as fallbacks. For example, prefix `pandaserverperf` produces `pandaserverperf-1`, `pandaserverperf-2`, and so on.

When `WRITE_HISTORY_FILES` is enabled, raw room history is retained under `OBJECTS_FOLDER/Runs/<run_id>/History/<base_tick>/<room>.json`. Each run also has a `run.json` manifest containing its ID, version, timestamps, shard, and observed tick range. The small state file in `OBJECTS_FOLDER/Runs/.state` lets a tracker restart continue the same run when the server tick has not reset.

QuestDB history and tracker-performance rows receive `run_id`, `run_version`, and tick data only while run history is enabled. Grafana's **Performance Run Comparison** dashboard can select multiple runs and plots them against the numeric game tick rather than wall-clock time. The dashboard groups the same metrics as the MMO data dashboard into collapsible rows, and its **From tick** and **To tick** window follows the selected runs, defaulting to the lowest and highest tick recorded for them; type a value into either to zoom in. Existing rows collected before this option was enabled have no run ID and are not shown in that dashboard.

To remove unwanted completed runs from the performance server, run the interactive cleanup tool from `ComposeProject`:

```bash
./delete-perf-runs.py
```

It lists runs from both QuestDB and `objects/pandaserverperf/Runs`; enter their list numbers or IDs. It refuses to remove the active run and asks for confirmation. IDs can also be supplied directly, with `--dry-run` available for checking a selection first:

```bash
./delete-perf-runs.py --dry-run 094009182026 092309182026
./delete-perf-runs.py 094009182026 092309182026
```

QuestDB does not support row-level `DELETE`. The tool clears `run_id` and `run_version` in all four performance-server tables, which removes the selected runs from Grafana while retaining their rows as unlabelled historical data. It permanently deletes the matching raw run folders unless `--keep-files` is passed. HTTP credentials are read from `QUESTDB_HTTP_USER`/`QUESTDB_HTTP_PASSWORD`, the Compose admin variables, or `ComposeProject/.env`.

## History windows

`TICKS_IN_FILE` must match the number of ticks in each history file produced by the server. It controls the history request step and sync boundary. `TICKS_IN_OBJECT` controls the number of ticks averaged into each room, user, and global row.

Both settings must be positive. The output window must be either a multiple or an exact divisor of the file size; other combinations fail at startup.

| TICKS_IN_FILE | TICKS_IN_OBJECT | Output |
| --- | --- | --- |
| 100 | 10 | Ten separate 10-tick windows per file |
| 100 | 100 | One window per file |
| 100 | 1000 | One window after ten files |
| 100 | 30 or 150 | Invalid: windows do not align with files |

Each room's history file is fetched once, even when it contains multiple output windows. History state carries across those windows, and a multi-file window is retained between sync runs until its end is reached. Initial lookback rounds down to a boundary shared by files and output windows so the first window is complete.

The row's `tick` identifies the start of its window. Timestamps remain the source history-file timestamps (the final file for a multi-file window). Sub-file windows therefore share a timestamp; use `tick` to distinguish them. The existing 500-tick safety delay still applies, and finer output windows do not make history files available sooner.

## QuestDB detail

Add this optional setting to the server's app config (for Panda, `UserTrackerConsole/App.PandaServer.config`) and rebuild/restart that tracker:

```xml
<add key="QUESTDB_DETAILED_ENABLED" value="true" />
```

It defaults to `false` when absent. With detail enabled, room, user, and global history retain their existing summary columns and also include every numeric metric in the parsed structures, creep groups, and ground resources. Paths become lowercase columns with underscores, for example:

- `structures_rampart_hits`, `structures_extension_energycapacity`
- `structures_constructionsite_progress`, `structures_constructionsite_typesbuilding_spawn`
- `structures_storage_store_xgh2o`, `structures_terminal_store_xuh2o`
- `creeps_ownedcreeps_actionlog_harvest_inflow`, `creeps_enemycreeps_actionlog_attack_damage`
- `groundresources_energy`

Detailed `storetotals_*` covers all 84 resources currently declared by `Store`, including boost compounds and commodities. Totals cover storage, terminal, containers, and link energy; creep stores are exported separately under `creeps_*_store_*`. All detailed store-total resources are emitted, including zero stock. Compact mode retains the original 12-resource selection. `storetotal` sums the selected resources, so its coverage increases with detail enabled.

Summary metrics preserve fractional window averages, including rare intents and controller levels. All numeric history columns continue to be written as QuestDB doubles. Detailed columns are added by ingestion; disabling detail omits them from future rows without removing existing columns. Earlier rows are not retroactively enriched. Individual detailed store fields and dynamic dictionaries can be absent; a null in an older or compact row is not proof of zero stock.

To retain individual ticks, set `TICKS_IN_OBJECT=1` while keeping `TICKS_IN_FILE` at the server's actual file size. This works independently of detailed mode and creates 100 times as many rows as a 100-tick window. It still has the history publication/safety delay. A window mean cannot establish consecutive-tick behavior. Structure hit values are means of room-wide sums, not the minimum HP of an individual structure, and action amounts are the parser's estimates from body parts and boosts.

See [the September 2026 investigation](docs/tracker-data-2026-09-16.md) for the throughput diagnosis, validation, and measurement limits.

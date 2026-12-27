# Measurement tables · 27 December 2026

[Read the findings](../../tcp-comparison-20261227.md) · [Previous run](../../tcp-comparison-20261225.md) · [Performance archive](../../performance-archive.md)

Select a CSV to inspect the values on GitHub. Use **Download raw file** to work with a spreadsheet. Each file contains summaries of measured calls. An empty cell indicates that the metric does not apply or was unavailable. The host, transport, durability and test limits are in the [method](../../tcp-comparison-20261227.md#method).

| File | Rows | What to compare |
| --- | ---: | --- |
| [Single client](single-client.csv) | 443 | Matched 25 and 27 December input data and request sequences. One row per configuration and operation. |
| [Concurrent clients](concurrency.csv) | 153 | Nine workloads on each of 17 database configurations on 27 December. |
| [Earlier concurrent clients](concurrency-25-dec.csv) | 63 | The seven common reference profiles with bounded scheduling for native reads. The earlier test sent fewer calls. |
| [Startup](startup.csv) | 18 | Single-client opening and reopen times, then connection setup with a first read from the concurrent test. |
| [Transaction counts](transactions.csv) | 10 | Host transaction events in the five workloads with writers for each native serializer. |
| [Read visibility](read-visibility.csv) | 51 | Targeted reads before, during and after the corresponding write in three mixed workloads per profile. |
| [Cache operations](cache.csv) | 249 | Commands, objects, reply latency and the final wait, grouped by cache configuration. |
| [Cache restart](cache-restart.csv) | 18 | Remaining and recovered records after the completion check. |

## How to check the figures

- **Single client.** For each operation, the signed change in median time is `100 × (Dec 27 time / Dec 25 time − 1)`. A negative value means less time. The chart shows the magnitude and direction. The calculation uses unrounded times. For example, an update took 9.685 ms and 8.880 ms rounded, or 8.3% less. The first-call rows each have one sample, so the change column is empty. A percentile from one sample is that sample.
- **Throughput.** Divide `calls × 1000` by `wall_ms`. In the 48-client SegmentCore MP row, `4864 × 1000 / 1784.9098` gives 2,725.07 calls/s. A range is one call even though it returns 948 complete objects. Each row uses a separate elapsed interval. Never add the rates together.
- **Cache completion.** Divide `objects × 1000` by `ack_wall_ms + completion_wait_ms` when a completion wait exists. A bulk call can handle multiple objects. The wait applies to the entire operation phase. It is separate from the individual command percentiles.
- **Coverage.** Sum `calls_per_run` in the single-client table for 8,924 calls on 27 December, including 50 bulk-copy batches. Sum `calls` in the concurrent table for another 337,280. Sum `commands` in the cache table for 110,100. The restart table repeats the command totals for reference.

## Column guide

- `ms` means milliseconds. `us` means microseconds. Rates ending in `_s` count completions per second. P50 is the median and p95 is the 95th percentile.
- MP means MessagePack. PB means Protobuf over the same native TCP transport. HTTPS in an InterfaceDB profile means the test JSON gateway.
- `Hit` looks up a key. `Exact` searches an indexed field. `All` returns all 10,000 objects. `First` marks the initial search. `Warm` pools six later rounds after changes to the records. `Insert200` is a batch of 200.
- R counts readers and W counts writers. `8R` is eight key readers, `8R-range` is eight range readers and `32R16W` mixes 32 readers with 16 writers. A mixed call is either a key lookup, a range query or an update. The action-specific percentiles use just that action.
- The read visibility sample includes only reads targeting scheduled edits. `overlap_previous` and `overlap_new` count complete versions when the calls overlap. `after_ack` counts reads that began after the relevant write returned.
- The cache adapter uses metadata by default. Scalar snapshots are an opt-in read setting. Indexed cache operations used JSON. The ordinary cache operations used packed data.

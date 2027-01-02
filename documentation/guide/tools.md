<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Inspect your database and measure a workload

[InterfaceDB](../../README.md) › [Getting started](getting-started.md)

Choose the question you have. You can explore your model without learning every provider or running a benchmark.

## What does the application store?

Open a C# folder in [Interface DB Designer](../studio.md#open-a-c-folder) to inspect stored interfaces, compare versions and design drafts. The [read-only sample](../studio.md#run-the-sample) shows enrolled contracts, implementations, attributes and relationships. Only enroll data an operator is authorized to see.

## How many orders are in each state?

Use Status as the dimension and Count as the operation. A [grouped report](../cache-and-groups.md#define-a-group) can be built from one approved repository. A page cache and a cache of report totals have different jobs. Neither represents proof that all records are present.

## Where did this request spend its time?

Start with the search plan and then measure a representative operation. Look at the first call, repeated calls and the cost of returning every match. Enable [metrics, traces and fault logging](../telemetry.md) where needed and compare like-for-like paths.

## What would you like to do next?

- [Enroll a repository in Studio](../studio.md#enroll-application-repositories)
- [Configure Studio sign-in](../studio.md#configure-sign-in)
- [Add a page cache or a group](../studio.md#add-a-cache-or-a-group)
- [Measure index behavior](../telemetry.md#measuring-index-behavior)
- [Compare the database profiles](../../README.md#database-performance)
- [Compare the cache profiles](../../README.md#cache-performance)
- [Browse every public study and measurement file](../performance-archive.md)

---

[Choose another topic](topics.md) · [Getting started](getting-started.md) · [Compare features](../../README.md#compare-features)

<!--
Copyright (c) 2026 Ernie Gunning. All rights reserved.

Licensed under the InterfaceDB Source-Available License 1.0.
See LICENSE in the project root for license terms.
Sample code in guides is under the MIT License in LICENSES/MIT.txt.

https://github.com/ToolMaker/InterfaceDB
-->

# Using and distributing InterfaceDB

Ernie Gunning owns InterfaceDB. The [InterfaceDB Source-Available License 1.0](../LICENSE) permits commercial applications and self-hosting without a royalty. Two decisions matter for most teams. Do you provide a graphical interface? Are customers buying access to a database service?

This guide explains copies supplied under License 1.0. The license controls. **Previously published MIT releases, including [preview.24](https://github.com/ToolMaker/InterfaceDB/blob/v1.0.0-preview.24/LICENSE), keep their MIT terms.** Check the license shipped with the version you use. The license version is independent of the NuGet version.

## Where to put the credit

For each graphical application that uses the covered database, display this line once on its landing page (the home or start screen). A readable footer there is enough. The same rule applies when the database runs on the backend.

> Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB)

Copy this Markdown into a view that supports links.

```markdown
Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB)
```

A plain-text label is enough in an application that cannot render links. A single application with 100 screens needs the credit only on its landing page. A web app and a separate mobile app each need the credit on their own landing page. A credit shown only on a separate About or Credits screen does not meet section 4B.

**One credit covers both products.** When your application uses RadixForge through InterfaceDB, “Powered by InterfaceDB” is enough. You do not need a second “Powered by RadixForge” label. Keep the license, copyright and distribution notices that accompany both products. If you offer RadixForge separately, follow its own terms for that offering.

| What you provide | What you need to do |
| --- | --- |
| Paid shopping site using InterfaceDB for its catalog | Include the credit on the site’s landing page, even when all database calls happen on the backend. |
| Internal company dashboard using the engine | Show the credit on the dashboard’s landing page. No public announcement or public repository is required. |
| Private fork, development branch or internal batch job without a UI | Keep the notices with copies. No public credit or new screen is required. |
| Headless automation or CLI | No splash screen, command output or banner is required. |
| Chat assistant with a UI you control | Put the credit on the application's landing page. Keep replies free of promotional text. |
| MCP server supplying an interactive data explorer inside someone else's chat application | Put the credit on the start screen of the embedded explorer. You need no changes to the host application. |
| Text-only MCP tool accessed through a third-party chat client | Return the requested data. There is no UI to create and no branding to add to results. |
| Client built solely with the MIT contracts, connecting to someone else's database | Follow MIT for those components. Connection alone creates no InterfaceDB branding obligation for that client. |

Never add attribution to prompts, context, assistant replies, tool calls, tool results, records or API payloads to satisfy the license. An agent can still answer a question about the software it uses. A graphical resource delivered over a protocol may include its own visible credit.

## Cloud hosting and agents

You can use a cloud VM, container or infrastructure provider of your choice. You can charge for your application. A separate written agreement with Ernie Gunning is required to offer InterfaceDB itself as a managed database service, including through MCP. The distinction is what your customers can do with the service.

| Example | Separate database hosting permission |
| --- | --- |
| Run InterfaceDB in your own cloud account for internal operations | No |
| Store conversation history and preferences for customers of a paid assistant | No |
| Sell an MCP connector that connects to databases supplied and controlled by customers | No |
| Help a customer install InterfaceDB on infrastructure they control | No |
| Let customers create hosted databases, store arbitrary records and run queries for their own applications | Yes, even for a free tier or a renamed service |
| Bundle that general-purpose database offering into a larger AI platform | Yes, for the managed database offering |

A text-only MCP server can still be a managed database service. Conversely, a graphical dashboard may need credit without requiring a hosting agreement. These are independent decisions.

## Forks, redistribution and public offerings

Keep the copyright and license texts with copies or substantial portions of the covered software. Retain the applicable MIT and third-party notices. An ordinary application embedding the database follows the UI rule above. It need not market itself as a database.

If you publish a fork or offer InterfaceDB itself, use a credit such as the following.

> Powered by [InterfaceDB](https://github.com/ToolMaker/InterfaceDB), originally developed by Ernie Gunning.

Where a link cannot be displayed, include the full URL `https://github.com/ToolMaker/InterfaceDB`. Give the credit in all applicable places under section 4A.

- Put it in the public repository's main README, even for a renamed copy made outside GitHub.
- Include a top-level README or credits file in public distributions of the database. See section 4A for standalone files.
- Include it on the public package, product, marketplace and download pages you control for that offering.
- For an authorized hosted offering, include it on the public service page, or in public API documentation if there is no service page, or in the public offer if neither exists.

A fork badge or license file alone is insufficient. Avoid implying that Ernie Gunning endorses your build.

## Reading source, debugging and reverse engineering

Section 2A lets you inspect, build and modify the supplied source. Normal .NET reflection, contract discovery, client generation, debugging, testing, profiling and working with your own data remain permitted. For example, an MCP server can read a published contract and generate tools from it.

Reverse engineering, decompiling or disassembling covered binaries requires prior written permission from Ernie Gunning unless applicable law protects that activity from contractual restriction. Having an agent reconstruct code from a compiled assembly is subject to the same rule. The restriction does not change independent rights in older releases or MIT components. Permission to run a hosted service or omit a badge does not grant permission to reverse engineer.

## Written branding exemptions

You can request an exemption from Ernie Gunning. Identify the recipient, product, placement and proposed duration. A separate written agreement can grant an exemption for free, a one-time fee, recurring fees or royalties. Sending a request, paying money or sponsoring the project does not itself grant an exemption.

For example, a one-year agreement can waive the landing page credit for a named mobile app. Its web app and its public fork README still need their applicable credits. At expiry, restore the normal credit unless the agreement has been renewed. A waiver for a product page cannot remove a separate distribution credit on that page. Section 4C leaves copyright notices, distribution credits, public fork attribution and hosting requirements intact.

## Which parts use MIT?

The [MIT text](../LICENSES/MIT.txt) applies to the components in [section 1A](../LICENSE). This allows developers to reuse the contract packages, client sources listed there, examples and the Protobuf schema independently.

| Material | Terms in this source tree |
| --- | --- |
| `InterfaceDB.Core.Abstractions` and `InterfaceDB.Storage.Abstractions` | MIT, including the two standalone packages |
| Client and contract source paths listed in section 1A, `samples/`, `documentation/examples/` and sample code in the guides | MIT for those parts |
| `InterfaceDB.Transport` | The package combines client and server code. License 1.0 covers the bundle with MIT preserved for the listed portions. |
| `InterfaceDB.Serialization.Protobuf` | License 1.0 covers the implementation. The bundled `schemas/envelope.proto` is MIT. |
| Other database packages, engines, server code and Studio | License 1.0 subject to the individual exceptions and prior rights |
| A standalone SDK or MCP connector explicitly released under MIT | MIT for that component. Check the licenses of any dependencies it includes. |

You choose the license for your own application or independently written connector. Your code does not inherit the database license merely by calling an API. If you include the covered software or run it behind your product, comply with its terms for that use. A dependency such as RadixForge retains its own license.

## Before deployment

Read sections 5–9 of the [license](../LICENSE), including the warranty and liability terms and the limited business indemnity. Test recovery with independent backups, protect encryption keys and limit agent permissions to the operations and data each agent needs.

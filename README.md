# Telegraf

> Published at https://github.com/scadex-io/driver-telegraf as a read-only mirror. Questions and bug reports are welcome in its issues; pull requests are not taken there.

`io.scadex.driver.telegraf` 1.0.0: a module for the Scadex gateway. Telegraf agents: they push InfluxDB line protocol or JSON to the gateway, which turns the series tags are bound to into values.

| | |
| --- | --- |
| Licence | Apache-2.0: see `LICENSE` and `NOTICE` |
| Module contract | `sdkVersion` 1.9: loads on a gateway with the same major and the same or a newer minor |
| Needs a licence grant | yes (`requiresLicense`) |

## How it is used

A gateway loads a module from a folder holding its published files, `module.json` and `LICENSE`. The gateway's own repository (`platform`) carries
this repository as a git submodule at `modules/telegraf`, builds it into the image and runs the tests that exercise it. See the gateway's
`modules/README.md` for what a module is and how to install one at run time.

## Build it on its own

```bash
# the module contract comes from the Scadex.Sdk package; point restore at the feed that has it
dotnet build -p:RestoreAdditionalProjectSources=<feed-url-or-folder>
dotnet publish --configuration Release --output out/io.scadex.driver.telegraf      # out/io.scadex.driver.telegraf is a drop-in module folder
```

Inside a `platform` checkout there is a `../../sdk` folder, and the build uses that source instead of a package. `Directory.Packages.props` keeps
this module's package versions; they are copied from the gateway's, so keep them in step when either changes.

## Test it on its own

```bash
dotnet test tests/Scadex.Modules.Telegraf.Tests        # an agent's request in the test process, no gateway, no network
```

The tests build the module the way a gateway would load it (against the module contract only) and drive it with in-memory fakes: the line
protocol and Telegraf JSON readers, the series catalog, the link that publishes values to tags (with a clock the tests move), and the module's
write route, browse, discover and connection handling, each request made the way an agent's arrives. `tests/Directory.Build.targets` copies the
contract beside the tests, which the module's own build leaves out because a gateway supplies it. What goes through the gateway itself (the API
key as a Token or a Bearer, the roles that may post, the module's routes behind the policies, the dashboard) is tested in the gateway's repository.

## Before this repository is made public

Its history was carved out of the gateway's repository and its commit messages mention the gateway. Read the history for anything that is not
meant to be public (secrets, internal names, customer names) and put real licence terms in `LICENSE` and `module.json`.

## Licence

Apache License 2.0: see `LICENSE` and `NOTICE`. Copyright 2026 scadex.io.

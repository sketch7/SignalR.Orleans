---
name: arcane-dev-loop
description: "Use when choosing what to build, test, lint, or run while iterating on a change in an Arcane repo, including nx affected, changed-file scoping, and when to run e2e or visual tests."
---

# Arcane Dev Loop

A fast feedback loop is what keeps iteration cheap. Run the smallest check that proves the step
you just took, and save the expensive suites for when the work is complete.

## 1. Scope every check to the change

- Nx repos: use `nx affected -t <target>` (add `--base=origin/main` on a feature branch) or
  `nx run <project>:<target>` for the project you are editing. Avoid `nx run-many --all` while
  iterating.
- After editing a linked `link:` sibling source, add `--skip-nx-cache`. Nx doesn't hash files
  outside the workspace (see arcane-ngx-workspace-linking).
- Single tests: pass the changed spec file or a name filter, e.g. `vitest run <path>` or
  `dotnet test --filter <Name>`. Build only the touched project, not the whole solution.
- Lint and format the changed files, e.g. `git diff --name-only origin/main...` piped to the
  linter or formatter, unless the repo's command is already cheap.
- Before declaring the change done, run the repo's gates over the affected scope, including a
  build. Test, lint and format alone can miss a broken build.
- `tsc --noEmit` doesn't check Angular templates: a bad binding still exits 0. Run the Angular build.

## 1a. .NET repos with Nx

arcane.dotnet, cosmowrench.api, blueprint and rove run .NET through `@nx/dotnet`, with a plugin and the
`arcane-dotnet` command from `@arcane/schematics` (`src/dotnet-nx`; arcane.dotnet still has its own copy
in `tools/`). Every .NET project has `build`, `test`, `lint`, `fmt` and `fmt:check`, in Debug (default)
and `-c release`. A root `dotnet` project owns `restore`, `links` and `inspect`. The repo's AGENTS.md has
the full "what to run when" table.

- Default loop: `pnpm build` / `pnpm test:unit` (`run-many`). This is the exception to §1: the cache
  skips unchanged projects, and nothing changed takes under 3 s.
- Branch scope: `pnpm affected:build` / `affected:test`. In rove those are TS only: use
  `affected:cs:build` / `affected:cs:test` for .NET.
- Before pushing, build like CI. In cosmowrench.api, blueprint and rove that is `pnpm affected:ci`, the
  same `nx affected` call as their CI, integration tests included (needs Docker). In arcane.dotnet it is
  `affected:cs:build` / `affected:cs:test`; its CI builds and tests the whole solution.
- Integration tests (`Category=int`, needs Docker) in cosmowrench.api, blueprint and rove:
  `pnpm test:int` splits them over parallel processes on one SQL Server and fails if a listed test
  didn't run. An unchanged project is a cache hit. While iterating: `pnpm test:int --only <Name>`. For
  the branch: `pnpm affected:test:int`. `--shards <N>` sets the number of processes (1 to 1.8 GB each,
  plus SQL Server); the default follows from cores, memory and test time. After adding or speeding up
  many tests, refresh the split with `pnpm test:int:timings`. How to write them fast:
  `arcane-dotnet-integration-testing` §7.
- `nx affected` can't see sibling repos. After editing `sketch7.arcane.dotnet`, use `pnpm build`
  in the consumer; unchanged projects stay cache hits.
- `@nx/dotnet` runs one `dotnet build` per project (about 0.4 s each, with the MSBuild server the
  plugin turns on); a plain solution build is about 5 s flat. When a change has more than ~10
  dependents (e.g. `Arcane.Core`: ~25 s through Nx), iterate with `dotnet build <slnx>` and use Nx
  as the final check. Stop the MSBuild server with `dotnet build-server shutdown`.
- rove: a `:cs` / `:ts` suffix runs one stack (`build:cs`, `lint:ts`, …). Don't use `-p tag:…`. The
  client's .NET host is its own Nx project, `client-host` (only `build`; check its C# with
  `lint:changed`); `client` is only the Angular app.
- C# style: use `lint:changed` / `fmt:changed` (changed files vs `origin/main`) and `inspect`
  (ReSharper). In cosmowrench.api, blueprint and rove the existing code still fails `lint` and
  `fmt:check`, so both are no-ops for C# in CI: a green CI says nothing about C# style. Don't
  reformat whole projects there.
- Don't run a Debug and a `-c release` Nx run at the same time: they share `obj/project.assets.json`.
- `global.json` pins the SDK. It and `.editorconfig` are identical in the four repos: change them
  together. Change the plugin, the lint or the shard runner in arcane.artificer (`packages/schematics`),
  then bump `@arcane/schematics` in the repos. To try it first, build there and link `packages/schematics/dist`. Until arcane.dotnet uses the package, also change its
  copies in `tools/`.
- Watch isn't used: run `pnpm build`, then restart the resource in Aspire (`pnpm dev` in
  cosmowrench.api and rove, `pnpm start:deps` in blueprint).

## 2. E2E and visual tests

- Skip e2e and visual-regression suites while the work is in progress. They start the full
  stack and take minutes per run.
- Run them when the work is complete, or earlier only to verify a specific behaviour you cannot
  check otherwise. Then run only the affected specs or projects, e.g. one spec file or
  `nx affected -t e2e`, never the whole suite by default.
- Run `pnpm nx run client-e2e:gate` for the full local E2E and visual gate. The Nx task graph builds
  once, then runs both suites concurrently on separate stacks (~7–8 min warm vs ~11.5 min
  sequential). CI still calls `client-e2e:e2e` directly.
- Use the isolated sibling checkout layout for the gate and for
  `pnpm e2e`, `pnpm visual`, and `pnpm visual:baseline`. Run the gate with the dev API stopped
  and follow the setup in the [Cosmowrench README](https://github.com/sketch7/arcane.cosmowrench/blob/main/README.md#browser-end-to-end-tests).
- Update visual baselines only once the UI is final. See `arcane-e2e-testing` for stack preflight
  and visual baseline review.

## 3. Report what slows the loop

When a check is slow, flaky, or broader than it needs to be, tell the user what it costs and
propose a fix rather than silently paying for it. Typical suggestions:

- A target without Nx caching or with inputs too broad to cache.
- A test project that builds the whole solution, or a missing project filter.
- A watch mode, single-spec command, or narrower script that the repo should expose.
- Slow setup (containers, Aspire stack) started per run instead of reused.

Give a measured time where you have one and a concrete change. Apply it only if the user agrees,
since it usually touches shared config.

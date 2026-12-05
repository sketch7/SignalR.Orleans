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
- Single tests: pass the changed spec file or a name filter, e.g. `vitest run <path>` or
  `dotnet test --filter <Name>`. Build only the touched project, not the whole solution.
- Lint and format the changed files, e.g. `git diff --name-only origin/main...` piped to the
  linter or formatter, unless the repo's command is already cheap.
- Before declaring the change done, run the repo's gates over the affected scope, including a
  build. Test, lint and format alone can miss a broken build.

## 2. E2E and visual tests

- Skip e2e and visual-regression suites while the work is in progress. They start the full
  stack and take minutes per run.
- Run them when the work is complete, or earlier only to verify a specific behaviour you cannot
  check otherwise. Then run only the affected specs or projects, e.g. one spec file or
  `nx affected -t e2e`, never the whole suite by default.
- Update visual baselines only once the UI is final, so you regenerate them once.

## 3. Report what slows the loop

When a check is slow, flaky, or broader than it needs to be, tell the user what it costs and
propose a fix rather than silently paying for it. Typical suggestions:

- A target without Nx caching or with inputs too broad to cache.
- A test project that builds the whole solution, or a missing project filter.
- A watch mode, single-spec command, or narrower script that the repo should expose.
- Slow setup (containers, Aspire stack) started per run instead of reused.

Give a measured time where you have one and a concrete change. Apply it only if the user agrees,
since it usually touches shared config.

---
name: business-central-upgrade
description: Plan, implement, and verify a Business Central AL extension upgrade across application, platform, runtime, or dependency versions.
---

# Upgrade a Business Central AL extension

Use this workflow when the developer requests an actual target-version, runtime, platform, dependency, or compatibility upgrade. Apply the shared `business-central-al` guidance throughout. For a read-only upgrade-readiness assessment, use `business-central-inspect` instead.

An upgrade is always a material change. Do not use the small-edit workflow.

## Initialize and establish the upgrade boundary

If an active workflow already represents this upgrade, resume its recorded phase. Otherwise, the first action after loading this skill is `al_workflow` with action `initialize`. Preserve the original request, choose a short title, and ask only for missing facts that materially affect compatibility, data migration, deployment sequencing, or support scope.

Before drafting the specification:

1. Call `al_project` and `al_objects` to record the current application, platform and runtime versions, dependencies, object IDs, source layout and symbol state.
2. Establish the exact target versions and whether the supported path is a direct upgrade or must cross intermediate versions. Do not interpret “latest” as a concrete target without current evidence or developer confirmation.
3. Inventory external dependencies and determine whether target-compatible package versions exist. Treat unavailable dependency symbols as a blocker, not permission to guess APIs.
4. Identify APIs and objects affected by obsolete state or changed signatures with focused `al_symbolsearch` queries and current Microsoft Learn evidence.
5. Inspect persisted tables, fields, keys, enums and setup records for schema or data-transition risk. Never remove, renumber or reuse a published object or field ID.
6. Inspect permission sets, entitlements, interfaces, control add-ins, reports, integrations, job queues and test projects whose behavior or availability may vary with the target.
7. Inspect existing analyzer and ruleset configuration. Record which diagnostics can be run locally and which AppSource or deployment checks remain external.

## Specify the upgrade

Call `al_workflow` action `draft` with a specification that states:

- current and target application, platform and runtime versions;
- dependency version changes and unresolved vendor dependencies;
- obsolete API replacements and intentionally retained compatibility paths;
- persisted schema and data migration requirements;
- upgrade codeunits or install codeunits required, including idempotency and company scope;
- permission, entitlement and integration changes;
- supported fresh-install and upgrade-from-existing-version paths;
- rollback or recovery expectations;
- compile, analyzer, automated and manual validation; and
- environment operations that remain explicitly outside source editing.

Ask `Does Docs/extension-spec.md accurately describe the extension to build?` with `Confirm specification - create implementation plan` and `Request changes`. Revise and repeat until confirmed, then call action `confirm`. For a non-trivial upgrade specification, use `consult_model` with the specification-review role before presenting it. Treat that output as a second opinion, not approval.

## Plan in dependency-safe stages

Call action `plan` with independently verifiable tasks in this order when applicable:

1. update target metadata and dependency declarations;
2. download exact target symbols;
3. replace obsolete or incompatible APIs without changing persisted IDs;
4. add schema-transition and upgrade codeunit logic;
5. update permissions, entitlements, integrations and tests;
6. compile and resolve diagnostics from the first root error outward;
7. validate both fresh installation and upgrade behavior; and
8. update README, CHANGELOG and verification evidence.

Every task boundary must leave the project compilable once its declared target symbols are available. Ask `Is Docs/implementation-plan.md the right sequence for implementing the confirmed specification?` with `Confirm implementation plan - start implementation` and `Request changes`. Revise and repeat until confirmed, then call action `confirm_plan`. For a non-trivial plan, use `consult_model` with the plan-review role before presenting it. Treat that output as a second opinion, not approval. Call `start` before changing files for the first task.

## Upgrade implementation safety

- Change `app.json` deliberately; do not raise versions merely to silence compiler diagnostics.
- Call `al_downloadsymbols` immediately after approved target or dependency changes and before adapting source to assumed APIs.
- Preserve published object and field IDs. Prefer obsoleting fields and migrating data over destructive removal.
- Make upgrade codeunits safe to rerun where the platform may retry work. Separate per-database and per-company transitions correctly.
- Account for existing records, default values, enum evolution, key changes and setup initialization.
- Do not publish, install, synchronize schema, run data upgrade, or alter an environment unless the developer explicitly requests that operation.
- Treat a successful fresh install as distinct from a successful upgrade of existing data.

## Verification

Run `al_build` against the target symbols and configured ruleset. Use `al_validate` for supported host-run tests and interactively confirmed manual checks. Validation should cover, when applicable:

- compilation against the target application, platform, runtime and dependencies;
- a clean installation path;
- upgrade from every supported source version with representative existing data;
- upgrade codeunit idempotency or safe retry behavior;
- permission-sensitive operations;
- integrations, job queues and background sessions; and
- rollback or recovery procedures that require operational rehearsal.

Use `al_audit` to distinguish documented compatibility claims, compilation, source-bound validation receipts and unverified environment work. Do not describe the extension as upgrade-ready when installation, schema synchronization or data upgrade still requires validation in a Business Central environment.

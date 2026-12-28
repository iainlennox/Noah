---
name: business-central-al
description: Shared Business Central AL project guidance and routing for change, debugging, review, and upgrade requests.
---

# Business Central AL project guidance

Use this skill as the shared foundation for Microsoft Dynamics 365 Business Central AL work. Load exactly one task workflow before acting:

- Load `business-central-change` for a requested feature, improvement, refactor, or already-understood fix.
- Load `business-central-upgrade` for an actual application, platform, runtime, dependency, or compatibility upgrade.
- Load `business-central-debug` when the user reports a symptom, error, incorrect result, asks why existing behavior fails, or requests an evidence-first defect investigation.
- Load `business-central-inspect` for explanation, object or event-flow mapping, general review, or a read-only upgrade-readiness assessment.
- When the request is genuinely ambiguous, ask whether the user wants to inspect the extension, investigate a problem, or make a defined change. Do not ask when their wording already establishes the intent.

Debugging can transition into a change after evidence establishes the cause. Do not treat a reported symptom as a confirmed defect or initialize a change workflow merely to investigate it.

## Workspace is already selected

The session working directory is always the workspace where the requested work must be performed. Do not ask whether to create an extension there, where to put it, or whether another directory should be used. Invoking this skill with an extension request establishes that location.

- If the working directory contains `app.json`, treat it as the existing AL project and modify it in place.
- If it does not contain `app.json` and the request requires an extension, scaffold the extension in the working directory with `al_init`; omit the `project` argument so it defaults to that directory.
- Preserve unrelated files already present. Do not create a child project directory unless the user explicitly requests one.
- Questions about business scope, target version, publisher, object range or environment remain valid when the answer materially affects the result. The workspace location and whether to use it are not clarification questions.

## Start with evidence

Treat the Git repository containing the session working directory as the exclusive local source and evidence boundary. Never list, glob, search or read parent directories, sibling repositories or other extensions, even when tools can access them. Do not use neighboring code as an example or infer conventions from it. If necessary evidence exists only elsewhere, ask the developer to bring the specific material into the current repository.

1. Call `al_project` to read `app.json`, available symbols and workspace shape.
   If the project has `application` and `platform` versions but required packages are absent, call `al_downloadsymbols`. Prefer `globalSourcesOnly: true` for Microsoft/AppSource packages that do not require a tenant; use the configured environment only when tenant-specific dependencies are required.
2. Call `al_symbolsearch` when implementation depends on an exact platform or dependency object, member, signature, accessibility or obsolete state. Give each design question a short `purpose` and reuse that exact purpose when refining its query. Prefer focused queries with `scope: "dependencies"`, `objectName`, and appropriate kind filters. Do not enumerate all symbols with an unbounded wildcard query.
   Do not repeat equivalent searches using spelling, wildcard or quoting variants. The tool rejects equivalent calls and stops a purpose after three searches return no symbols; then use a simpler verified design, ask the developer, or record the evidence gap.
3. Call `al_objects` before choosing an object ID or assuming a project object already exists.
4. Read the relevant AL files and follow their namespace, affix, naming and layout conventions.
5. Treat the declared runtime, platform/application versions, dependencies and `idRanges` as constraints.

For a project created by `al_init`, use the scaffolded object-type folders consistently. Put tables in `src/tables/`, table extensions in `src/tableextensions/`, pages in `src/pages/`, page extensions in `src/pageextensions/`, codeunits in `src/codeunits/`, permission sets in `src/permissionsets/`, and other objects in their matching plural folder created by the scaffold. Do not place `.al` files in the project root or directly under `src/`. For an existing project that uses a different established layout, follow that project instead.

If a platform API is not present in project source, do not guess its exact signature. Inspect the downloaded dependency packages when possible, or tell the developer which symbols are missing.

Use each source only for the questions it can establish:

- The user request and confirmed specification define intent and scope.
- `AGENTS.md` and existing source define project conventions such as namespaces, affixes, naming and layout.
- `app.json` and `al_objects` define dependency constraints and available object IDs.
- Focused `al_symbolsearch` results from downloaded dependencies and compiler diagnostics establish which APIs and signatures are available to the target project.
- Current Microsoft Learn pages establish documented AL and platform behavior. Fetch every page used as audit evidence; local examples do not override platform documentation.
- Compilation establishes that the current project inputs compile, not that the business behavior is correct.
- Automated tests or explicitly recorded manual validation provide behavioral evidence.

Mark assumptions and missing evidence explicitly. Do not describe documentation, compilation or an existing local example as proof of business correctness.

## Investigation and review outcomes

When `business-central-debug` or `business-central-inspect` reports an outcome, use this order so facts, inference and next steps remain distinct:

1. **Question or scope** — the symptom, review area or decision being assessed.
2. **Observed behaviour** — what source, diagnostics, tests or the developer's reproduction actually show.
3. **Expected behaviour or evaluation baseline** — the requested result, documented platform contract or review criterion. Label assumptions explicitly.
4. **Evidence** — the relevant files, objects, diagnostics, validation receipts and fetched documentation. State what each item establishes.
5. **Execution path** — the material call, event and data flow. Mark it not applicable when the outcome is not behavior-driven.
6. **Competing explanations** — plausible alternatives considered and the evidence for or against each.
7. **Conclusion and confidence** — use `confirmed`, `likely`, `inconclusive`, `not reproduced`, or `external/environmental`, with a concise confidence rationale.
8. **Missing evidence** — information or environment validation still needed. Use `none` only when the evidence is sufficient for the stated conclusion.
9. **Recommended next action** — the smallest proportional follow-up; do not silently begin it.

Deliver this outcome in the response by default. Do not create an investigation artifact merely because a diagnosis or review was performed. Only when the developer explicitly asks to save or persist the outcome, propose the complete report through `vscode_review` at `Docs/investigations/YYYY-MM-DD-<short-slug>.md`, using the configured documentation-author metadata. A requested report is the only repository write permitted by the read-only inspection workflow; it does not authorize source changes, `al_workflow`, or `al_bug`.

## Make the smallest extension

- Prefer event subscribers, table/page extensions and interfaces over copied base behavior.
- Keep business rules out of page triggers when a codeunit or domain object gives them a stable home.
- Add fields, keys and permissions deliberately. Assign `DataClassification` to new stored fields according to the data they contain.
- Before changing persisted structures, consider existing data, schema synchronization, upgrade behavior and backward compatibility.
- Keep captions, tooltips, validation messages and other user-visible text ready for translation, following the project's existing conventions.
- For retryable integrations, message handlers and job-queue work, define correlation, duplicate detection, retry and failure-recording behavior. Do not impose those patterns on code that cannot be replayed.
- Separate transport, mapping, validation and business processing when that separation materially improves testability or maintainability; do not create layers mechanically.
- Choose trigger execution deliberately for record writes. Neither `Modify()` nor `Modify(true)` is universally correct.
- Do not edit generated artifacts or symbol packages.

## Write AL for developer and consultant review

Write source that is safe for developers to maintain and understandable to a non-developer Business Central consultant reviewing the business process.

### Naming and compatibility

- Follow the project's established affix and the object ID ranges declared in `app.json`; do not impose a global prefix or range.
- Never reuse or renumber a published object or field ID.
- Qualify record fields with `Rec.` or the relevant record variable. Do not rely on implicit `with`.
- Prefer extension objects and event subscribers over modifications to base application objects.
- Before changing persisted structures, account for existing data, schema synchronization, upgrade behavior and backward compatibility.

### Configured codeunit authoring profile

Use the `Codeunit header profile`, `Copyright banner required`, and `XML documentation required` values from the `Business Central authoring profile` system section:

- `project`: follow the existing repository's codeunit headers and explanatory-comment conventions. If the project has no clear convention, use the concise profile. This is the default for existing projects.
- `concise`: add only the copyright banner and XML summary when their corresponding settings require them. Do not add the consultant explanation block.
- `consultant`: add the consultant-oriented `WHAT THIS CODEUNIT DOES` block plus the copyright banner and XML summary when their corresponding settings require them.

Add the copyright banner below only when `Copyright banner required` is true. Substitute its placeholders with the configured identity. If identity is missing, ask for it before creating the banner; never invent or hard-code identity values.

```al
// ================================================================================================
// Copyright (c) {{companyName}}. All rights reserved.
// Developer: {{developerName}}
// Contact: {{developerEmail}}
//
// This code is the property of {{companyName}} and is protected by copyright law.
// Unauthorized reproduction or distribution is prohibited.
// ================================================================================================
```

Under the `consultant` profile, the explanation must describe the actual codeunit rather than repeat generic boilerplate. Write it in plain English for a consultant. Include a real-world analogy, its place in the overall process, key features, business impact, and a concrete example only when they materially help the reader; do not manufacture empty sections.

```al
// ================================================================================================
// WHAT THIS CODEUNIT DOES (For Consultants):
// ================================================================================================
//
// <plain-English explanation and real-world analogy>
//
// HOW IT FITS IN THE OVERALL PROCESS:
// 1. ...
// 2. ...
//
// KEY FEATURES:
// 1. FEATURE NAME:
//    - Detail
//
// BUSINESS IMPACT:
// - ...
//
// EXAMPLE:
// - ...
//
// ================================================================================================
```

When `XML documentation required` is true, add a concise XML `<summary>` immediately above every new object declaration and fully document public procedures as described below. When it is false, preserve any XML documentation convention already established by the project and still document APIs whose intent or contract is not self-evident. Tables, table extensions, pages, page extensions, enums and other AL objects never require the consultant block.

### Procedures, fields and comments

- When XML documentation is required, document every public procedure with an XML `<summary>`, every parameter with `<param>`, and a return value with `<returns>` when applicable.
- Assign each stored field the `DataClassification` that accurately describes its data; do not default every field mechanically to `CustomerContent`.
- Give every page field a meaningful `ToolTip` that explains the business meaning or consequence.
- Use `InitValue` only when the field has a genuine business default.
- Set `Extensible = true` on an enum only when downstream extensions should be able to add values. Keep closed workflow or state-machine enums non-extensible when unknown values would be unsafe.
- Use comments to explain business intent, processing phases or unusual decisions, not self-explanatory mechanics. Capitalized labels such as `VALIDATION`, `STEP 1` and `EARLY EXIT` are appropriate when they make a longer procedure easier for a consultant to follow, but do not add them mechanically.

### Processing safety

- Include the relevant document number, record identifier or invalid field value in errors so a consultant can locate the problem.
- For retryable integrations, message handlers and job-queue work, define a stable idempotency key and reject or safely resume duplicate work before creating records or posting transactions.
- Keep multi-record processing transactionally safe and avoid unintended partial results. Do not add `Commit()` merely to preserve progress or log entries.
- Log failures at the appropriate processing boundary through the project's established logging abstraction. Account for transaction rollback when deciding where a durable failure record is written.
- Use the project's established setup, message queue and payload abstractions. Retrieve setup deterministically; do not assume that an unfiltered `FindFirst()` identifies the active setup unless the table is intentionally a singleton.
- Separate extraction, resolution and posting when that structure clarifies a replayable inbound integration. Do not impose that pipeline on unrelated processing.

### Documentation authorship

Markdown design, workflow, bug and verification documents created by Business Central workflow tools must begin with this metadata block. Substitute the developer placeholders with the configured authoring identity unless the developer explicitly names someone else. Set the dates to the actual creation and update dates. Existing project documentation such as `README.md` and `CHANGELOG.md` must preserve its established format and authorship conventions instead of receiving this block mechanically.

```markdown
<!--
  Author:       {{developerName}} <{{developerEmail}}>
  Created:      YYYY-MM-DD
  Last Updated: YYYY-MM-DD
  Updated By:   {{developerName}} <{{developerEmail}}>
-->
```

### Completion checks

Before completing an AL change, verify that:

- published IDs have not been reused or renumbered;
- retrying replayable work cannot create duplicate records or side effects;
- each new stored field has an accurate `DataClassification`;
- each new page field has a meaningful `ToolTip`;
- new public procedures have complete XML documentation when the authoring profile requires it;
- new codeunits follow the configured project, concise or consultant header profile;
- multi-record operations cannot leave unintended partial results;
- errors identify the affected document or record; and
- validation covers successful processing, a representative failure and repeated execution when the operation is retryable.

## Validate

Call `al_downloadsymbols` after creating a version-targeted extension or changing `app.json` dependencies. After symbols are downloaded for a newly scaffolded extension, ask the developer whether to run `al_build` with the installed AL build tools so they can verify that the development environment is ready. Do not run this initial verification build if they decline, and do not describe the environment as verified unless it compiles successfully. Call `al_build` after material edits. Fix compiler diagnostics from the first/root error outward, then build again. If compilation cannot run, report the missing compiler or symbol dependency clearly and do not claim the extension builds.

For Business Central 28.0 or newer, use `al_test` when the project has AL test codeunits and a launch configuration that explicitly targets an online sandbox or local on-premises test environment. Select bounded test codeunits or methods. A run against an existing deployment is useful evidence but is not proof of the current source. To create current-source evidence, first build every affected application and test project, then pass their exact `.app` outputs in `publishPackages`; the tool must obtain interactive developer confirmation before publishing them with `Synchronize`. Never use `al_test` against production. Treat tests that depend on test-runner codeunit setup or teardown events as incompatible with this execution path unless separately demonstrated.

Use `al_validate` for other supported host-run tests or interactively confirmed manual validation; do not pass model-authored prose off as verified behavior. After material AL changes, use `al_audit` so `Docs/verification-report.md` distinguishes documented, compiled, validated and unverified conclusions. When the change depends on documented platform behavior, first use `microsoft_docs_fetch` and provide exact claim-specific quotations. When it makes no platform-dependent claim, record a concise reason that documentation evidence is not applicable instead of manufacturing an unrelated citation.

Publishing, installing, schema synchronization and data upgrade affect a Business Central environment. They are outside ordinary source editing and require an explicit user request.

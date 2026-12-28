---
name: business-central-inspect
description: Read-only explanation, mapping, review, and upgrade-readiness assessment of a Business Central AL extension.
---

# Inspect a Business Central AL extension

Use this workflow when the developer wants to understand an extension, map its objects or execution flow, assess maintainability, security, performance or upgrade readiness, or perform a general review without requesting a source change. Apply the shared `business-central-al` guidance throughout.

## Remain read-only

Do not initialize `al_workflow`, create a branch, call `al_bug`, or modify source, configuration or workflow state. Do not publish, install, synchronize schema, upgrade data, or alter a Business Central environment. If the developer later requests a change, load `business-central-change`. If inspection reveals a symptom that needs root-cause investigation, load `business-central-debug`. An explicitly requested investigation report is the sole permitted repository write and must follow the shared outcome guidance.

## Inspect from the business entry point

1. Call `al_project` and `al_objects` to establish the manifest, dependencies, object inventory and source layout.
2. Read the smallest relevant source set. Trace important behavior from its business entry point through pages, validations, subscribers, codeunits, integrations and persistence boundaries.
3. Use focused `al_symbolsearch` queries only when an exact dependency object, member, signature, accessibility or obsolete state matters.
4. Use current Microsoft Learn evidence for version-sensitive platform claims. Do not require external documentation for observations established entirely by project source.
5. Distinguish facts observed in source from inferred intent, risks, recommendations and missing evidence.

## Report for the requested audience

For an explanation, summarize the extension's purpose, main objects, entry points, data changed, integrations, permissions and operational dependencies. Use a small Mermaid diagram only when it materially clarifies an event flow or object relationship.

Present the overall result using the shared investigation outcome shape. For a review, group individual findings by correctness, upgrade safety, security and permissions, performance, maintainability, testability and operational support. For each material finding state:

- the affected file or object;
- the concrete evidence;
- impact and likelihood;
- confidence and missing evidence; and
- a proportional recommendation.

An observation becomes a confirmed defect only when evidence connects it to incorrect behavior or a violated documented platform contract. Do not persist a `BugNNN` finding or begin a fix workflow unless the developer explicitly requests it.

Do not save the review unless the developer explicitly asks for a persisted report. Saving the reviewed report does not authorize implementation of its recommendations.

For upgrade readiness, examine runtime, application and platform targets, dependencies, obsolete APIs, persisted schema, upgrade codeunits, permission changes and available validation. State which target version assumptions remain unverified.

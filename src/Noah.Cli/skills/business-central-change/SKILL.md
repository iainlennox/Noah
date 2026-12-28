---
name: business-central-change
description: Specify, plan, implement, review, and verify a defined Business Central AL feature, improvement, upgrade, refactor, or confirmed fix.
---

# Change a Business Central AL extension

Use this workflow when the requested outcome is a defined source change. Apply the shared `business-central-al` guidance throughout.

## Initialize the work

If an active workflow already represents the requested change, resume its recorded phase and do not initialize it again. For a new material change, the first action after loading this skill is `al_workflow` with action `initialize`. Preserve the user's original prompt verbatim, choose a short title, and include no more than five questions whose answers materially affect scope or behavior. Do not emit explanatory prose before initialization.

For an existing extension, initialization requires the clean base branch selected by `businessCentral.git.baseBranch` or derived from the configured remote default. It synchronizes with fast-forward-only semantics when `pullBeforeWork` is enabled, unless explicitly permitted to continue offline, then creates a unique `noah/<scope>-<workflow-id>` branch before writing workflow files. If synchronization or branch creation fails, stop and report the corrective action. Never implement requested work directly on the base branch. Before proposing source writes or advancing workflow tasks, verify that the recorded work branch is still checked out.

Do not replace an incomplete workflow. If the developer wants to replace it, explain that it must be completed or explicitly abandoned. Call `al_workflow` action `abandon` with the approved reason before initializing its replacement. Completed or abandoned workflow documents are archived under `Docs/workflows`; do not revise archives unless explicitly requested.

## Specify and plan

1. Inspect the project and gather evidence using the shared skill. Ask clarification questions through `al_questions`, using short mutually exclusive options where appropriate.
2. Call `al_workflow` action `draft` with a complete, testable specification. Ask `Does Docs/extension-spec.md accurately describe the extension to build?` with `Confirm specification - create implementation plan` and `Request changes`. Revise and repeat until confirmed, then call action `confirm`.
3. Call action `plan` with one to ten independently verifiable tasks in compile-time dependency order. Every task boundary must leave the project compilable. Ask `Is Docs/implementation-plan.md the right sequence for implementing the confirmed specification?` with `Confirm implementation plan - start implementation` and `Request changes`. Revise and repeat until confirmed, then call action `confirm_plan`.
4. Call action `start` before changing files for one task, validate it, then call action `complete`. Keep only one task in progress. Give `complete` a `summary` of what was built and what later tasks need to know: each task may run in a new conversation, which sees only the summaries, the specification and the plan.

Noah commits the work branch when a task completes and reports the result as `commit`. Do not commit, push or merge yourself unless the developer asks. If a commit failed, report why and carry on; the next task's commit includes the same changes. When the host says it will start the next task, stop with a short summary.

For non-trivial specifications, plans, and substantial AL changes, use `consult_model` with the matching review role before presenting them. Treat that output as a second opinion, not approval.

Keep the specification and plan current when confirmed scope changes. If implementation reveals an unsafe dependency order, choose the dependency-safe correction, revise the plan, and repeat plan review. Ask the developer only when the correction changes scope, behavior, or architecture.

Use a small Mermaid diagram when a workflow, event sequence, object relationship, or architecture is materially easier to understand visually.

## Small edits

For a small, unambiguous edit that does not change architecture, schema, dependencies, permissions, integrations, or business behavior, call `al_workflow` with action `initialize_small`. This creates the protected work branch without requiring specification or implementation-plan review. Inspect the target, present the complete proposed file through `vscode_review`, apply it only after approval, then validate proportionately with `al_validate`. Call action `complete_small` with the successful current-source `validationReceiptIds`. Update `README.md` or `CHANGELOG.md` only when the edit affects their documented behavior.

Approval of a specification or plan is not approval of a source diff. Present every human-authored source, configuration, or documentation file through `vscode_review`; never bypass review with `fs_write`, `fs_edit` or shell mutation. Dedicated workflow and audit tools may write their constrained artifacts directly.

## Documentation and completion

Every material plan ends with documentation work. Keep the root `README.md` accurate and add the feature or fix to root `CHANGELOG.md` under `Unreleased`, creating either file when missing. Reference the corresponding `BugNNN` document for a recorded fix. The workflow cannot complete until both documents have changed from their state at initialization.

After material AL changes, build and produce the evidence audit required by the shared skill. Run `al_audit` before completing the last task, so its report is in that task's commit. Keep documented, compiled, tested, and unverified conclusions distinct.

When automated AL tests are viable, include a test-extension task in the confirmed plan. Create or update test codeunits through the same `vscode_review` boundary, build the application and test projects, and use `al_test` for the relevant codeunits or methods. Publishing exact packages to a non-production target still requires explicit developer authorization and the tool's interactive confirmation. A passing run-only receipt whose deployment is not bound to the current build must remain reported as unverified for current-source completion.

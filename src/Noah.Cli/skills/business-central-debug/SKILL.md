---
name: business-central-debug
description: Investigate a reported Business Central AL symptom or failure, establish evidence and root cause, and transition a confirmed defect into a reviewed fix when requested.
---

# Debug a Business Central AL extension

Use this workflow when the user reports a symptom, error, unexpected result, regression, asks why existing behavior fails, or requests an evidence-first review for defects. Apply the shared `business-central-al` guidance throughout.

## Investigate before changing

Do not initialize a change workflow, create a branch, edit source, or call `al_bug` merely because a problem was reported. A symptom is not yet a confirmed defect.

1. Restate the observed and expected behavior briefly. Ask only for missing reproduction inputs that materially affect the investigation.
2. Call `al_project` and inspect the relevant source, objects, manifest constraints, and available symbols. Trace the execution path from the business entry point through subscribers, validations, posting routines, integrations, and persistence boundaries that can affect the symptom.
3. Reproduce with an existing automated test or safe local validation when available. Do not publish, install, synchronize schema, upgrade data, or alter a Business Central environment without an explicit request.
4. Test competing explanations against concrete evidence. Use focused `al_symbolsearch` queries and current Microsoft Learn evidence for version-sensitive platform behavior. Compiler success proves compilation only.
5. Report the result using the shared investigation outcome shape. Distinguish observations from inference and make the conclusion, confidence, missing evidence and smallest next action explicit.

Do not change code while the cause remains uncertain merely to see whether a speculative edit helps. Diagnostic logging or a minimal test may be proposed when it is the smallest way to obtain missing evidence, but it is a source change and must follow the change workflow and review boundary.

## Confirmed defects

A defect is confirmed only when evidence connects the observed behavior to project source or a violated documented platform contract. Style preferences, risks, and unsupported suspicions are not confirmed defects.

If the user requested diagnosis only, report the finding and stop without modifying the repository. Offer the concrete next step without silently beginning a fix.

Do not persist the diagnosis unless the developer explicitly asks for a saved report. Follow the shared outcome guidance for its reviewed path and location; saving a report is not approval to fix the defect.

If the user asked to fix the problem, or subsequently approves a fix:

1. Load `business-central-change` and initialize a change workflow using the original symptom plus the established evidence and root cause.
2. Call `al_bug` after initialization and before implementation. Supply business impact, concrete evidence, affected areas, expected and actual behavior, known reproduction steps, and the recommended fix. Let the tool choose the next number.
3. Reference the resulting `BugNNN` in the specification, plan, changelog, verification report, and final summary.
4. Add regression validation that fails for the established cause and passes with the fix whenever the project has a viable test seam. On Business Central 28.0 or newer, prefer a reviewed AL test codeunit executed with `al_test` against an explicitly authorized non-production target. Otherwise record the exact manual validation still required.

When a review—not a reported symptom—uncovers an evidence-supported defect, follow the same confirmation threshold. Record it with `al_bug` only inside an initialized change workflow or when the user explicitly asked for persisted review findings.

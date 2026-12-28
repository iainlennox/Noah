# code-review

A lightweight, on-demand code review checklist for pull-request-sized changes.
Load with `skill.load name: code-review` when doing a review pass.

## When to use
- Reviewing a diff or a specific file set before committing.
- Auditing a module for correctness, readability, or security.

## Procedure
1. Read the changed files with `fs.read` (at most a few at a time).
2. Evaluate against the checklist below.
3. Group findings by severity and cite `path:line` where possible.

## Checklist
- **Behaviour**: does the change actually match the stated intent? Any dead code?
- **Robustness**: error paths handled? Cancellation tokens propagated? Inputs validated?
- **Naming**: consistent with the surrounding module conventions?
- **Complexity**: is any duplicated logic better extracted as a primitive?
- **Security**: no secrets committed; no unvalidated shell/URL/data inputs; no overly
  broad permissions introduced.
- **Tests**: are edge cases covered? Is the change observable by a test?

## Output format
Return a ranked list: `HIGH / MEDIUM / LOW` per finding with a one-line fix suggestion.
End with two short sections: "What changed" and "What I would ship as-is".
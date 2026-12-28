# Build a tested Shipment Instructions extension

Create a production-quality Microsoft Dynamics 365 Business Central extension for maintaining shipment instructions. Take this request through Noah's complete Business Central development process; do not treat it as a scaffold smoke test.

## Business requirement

Warehouse users need a small register of shipment instructions that can be prepared independently of a sales document.

The extension must let an authorized user:

- Create a shipment instruction with an automatically assigned entry number.
- Enter an order reference of up to 35 characters.
- Enter instruction text of up to 250 characters.
- Select either Standard or Express priority.
- Mark the instruction Ready.
- View and edit instructions through a searchable list and card page.

An instruction must not be marked Ready when its order reference or instruction text is blank. Put this business rule behind a public codeunit procedure so it can be tested without page automation.

Use the table field's `AutoIncrement` property for the standalone entry number. Do not integrate with Business Central No. Series or Sales Header; those are deliberately outside this scenario.

Include a permission set for the application objects.

## Automated acceptance tests

Create a separate AL test extension and automated tests proving at least:

1. A complete instruction can be marked Ready.
2. An instruction without an order reference cannot be marked Ready.
3. An instruction without instruction text cannot be marked Ready.

Use isolated test data and do not depend on a particular company configuration beyond the selected company.

## Required Noah workflow

- Use the selected profile and the application, platform, runtime and object-ID defaults supplied in the system context.
- Inspect the workspace before changing it. If this scenario is already complete, verify it rather than duplicating objects.
- Ask me only for decisions that materially affect the feature and have no safe default.
- For a new project, initialize it using the selected profile values and download the required symbols.
- Use the material-change workflow. Produce `Docs/extension-spec.md`, ask me to approve it, produce `Docs/implementation-plan.md`, and ask me to approve that before implementation.
- Consult downloaded symbols and current official Microsoft Learn documentation instead of inventing AL APIs or test behavior.
- Keep symbol research focused. Do not repeat equivalent searches under spelling or quoting variants. After three unsuccessful searches for one design question, choose the simpler supported design, ask me, or report the missing evidence.
- Submit every human-authored source, configuration and documentation change through VS Code review. Wait for my approval when required.
- Keep the application and test extension as distinct AL projects with non-overlapping object-ID ranges.
- Build both projects and resolve compilation failures.
- Before changing the Business Central environment, show exactly which current build artifacts will be published and ask for confirmation.
- Publish only to the selected non-production sandbox, then run the selected tests with `al_test` using the exact application and test packages.
- Do not claim behavioral success unless the passing test receipt is bound to the current source and published artifact hashes.
- Finish the workflow and generate the verification report only when the specification, plan, builds and source-bound tests are complete.

## Final response

Report:

- Whether the specification and plan were approved.
- Application and test project paths.
- Build artifacts and hashes.
- Deployment target and published packages.
- Test codeunits/methods executed and their outcomes.
- Validation receipt and whether current-source binding was verified.
- Verification-report path.
- Any incomplete approval, environmental prerequisite or unsupported assumption. Never turn an incomplete step into a success claim.

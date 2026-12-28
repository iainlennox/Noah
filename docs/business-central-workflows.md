# Business Central skill workflows

## Purpose

The Business Central skill routes each request to a workflow suited to the developer's intent. This guide shows the typical paths for creating an extension, updating an existing extension, and investigating a suspected bug.

The session working directory is always the selected workspace. Noah does not search neighbouring repositories or publish, install, synchronize schema, upgrade data, or change a Business Central environment unless the developer explicitly requests that operation.

External resources are consulted when they can resolve a real evidence gap. Typical sources include current Microsoft Learn pages, downloaded Microsoft or AppSource symbol packages, authoritative dependency-vendor documentation, and developer-authorized environment diagnostics. Documentation establishes a published contract; it does not replace compilation or behavioural validation.

## New extension

Use this path when the workspace does not contain an `app.json` and the developer asks Noah to create an AL extension.

```mermaid
flowchart TD
    A[Developer requests a new extension] --> B[Load business-central-al<br/>and business-central-change]
    B --> C[Initialize al_workflow<br/>and protected work branch]
    C --> D[Ask only material questions<br/>scope, target, publisher, IDs, environment]
    D --> E[Scaffold the workspace with al_init]
    E --> F[Inspect app.json and objects<br/>with al_project and al_objects]
    F --> G[Download Microsoft and AppSource<br/>symbol packages]
    G --> H{Does the design depend on<br/>version-sensitive external behaviour?}
    H -->|Yes| MS[Search and fetch current Microsoft Learn<br/>and authoritative vendor documentation]
    H -->|No| I{Run initial environment build?}
    MS --> I
    I -->|Developer agrees| J[Run al_build and resolve setup issues]
    I -->|Developer declines| K[Record build as unverified]
    J --> L[Draft testable specification<br/>with cited external constraints]
    K --> L
    L --> M{Developer confirms specification?}
    M -->|Request changes| L
    M -->|Confirm| N[Create dependency-ordered implementation plan]
    N --> O{Developer confirms plan?}
    O -->|Request changes| N
    O -->|Confirm| P[Start next task]
    P --> Q[Inspect exact APIs in symbols<br/>and project conventions]
    Q --> R{Is an API contract still unclear?}
    R -->|Yes| API[Consult Microsoft Learn or<br/>dependency-vendor documentation]
    R -->|No| S[Prepare complete file changes]
    API --> S
    S --> T[Present complete file changes<br/>through vscode_review]
    T --> U{Developer approves source diff?}
    U -->|Reject or revise| Q
    U -->|Approve| V[Apply, build, run viable AL tests<br/>with al_test, and validate]
    V --> W{Task verified?}
    W -->|No| Q
    W -->|Yes| X[Complete task]
    X --> Y{More tasks?}
    Y -->|Yes| P
    Y -->|No| Z[Update README and CHANGELOG]
    Z --> AA[Final build, validation and al_audit]
    AA --> AB[Complete and archive workflow]

    classDef external fill:#e8f4fd,stroke:#1976d2,stroke-width:2px
    class G,MS,API external
```

Key points:

- `al_init` scaffolds directly in the current workspace and preserves unrelated files.
- Symbol downloads and current Microsoft Learn or vendor documentation establish the APIs and platform contracts available to the target version.
- The specification and implementation plan each require separate developer confirmation.
- Approval of the plan is not approval of a source change. Every proposed source, configuration, or documentation file is reviewed through `vscode_review`.
- A successful initial build verifies the development setup; it does not prove business behaviour.
- On Business Central 28.0 or newer, reviewed AL test codeunits can be run with `al_test`; publishing exact build artifacts to a sandbox or on-premises test target requires interactive confirmation.
- The final audit distinguishes documentation evidence, compilation, behavioural validation, and anything still unverified.

## Updating an existing extension

Use this path for a feature, improvement, refactor, or already-understood fix when the workspace already contains an `app.json`.

```mermaid
flowchart TD
    A[Developer requests an extension change] --> B[Load business-central-al<br/>and business-central-change]
    B --> C{Small, unambiguous edit?}

    C -->|Yes: no behaviour, schema,<br/>dependency, permission, integration,<br/>or architecture change| D[Initialize small workflow<br/>and protected work branch]
    D --> E[Inspect the target file]
    E --> F[Present complete change<br/>through vscode_review]
    F --> G{Developer approves?}
    G -->|Revise| E
    G -->|Approve| H[Apply and validate proportionately]
    H --> I{Validation receipt succeeds?}
    I -->|No| E
    I -->|Yes| J[Complete small workflow]

    C -->|No: material change| K[Initialize material workflow<br/>and protected work branch]
    K --> L[Inspect project, objects, symbols,<br/>source conventions and constraints]
    L --> EXT{Are symbols missing, dependencies changing,<br/>or platform claims version-sensitive?}
    EXT -->|Missing or changed symbols| PKG[Download exact Microsoft or<br/>AppSource dependency packages]
    EXT -->|Documentation needed| DOC[Search and fetch current Microsoft Learn<br/>or authoritative vendor documentation]
    EXT -->|No external gap| M[Clarify material scope and behaviour]
    PKG --> DOC
    DOC --> M
    M --> N[Draft specification with<br/>external constraints and citations]
    N --> O{Developer confirms specification?}
    O -->|Request changes| N
    O -->|Confirm| P[Create implementation plan]
    P --> Q{Developer confirms plan?}
    Q -->|Request changes| P
    Q -->|Confirm| R[Start one task]
    R --> S[Implement smallest safe change]
    S --> T[Review complete files<br/>through vscode_review]
    T --> U{Developer approves source diff?}
    U -->|Reject or revise| S
    U -->|Approve| V[Apply, build, run viable AL tests<br/>with al_test, and validate]
    V --> W{Task verified?}
    W -->|No| S
    W -->|Yes| X[Complete task]
    X --> Y{More tasks?}
    Y -->|Yes| R
    Y -->|No| Z[Update README and CHANGELOG]
    Z --> AA[Final build, validation and al_audit]
    AA --> AB[Complete and archive workflow]

    classDef external fill:#e8f4fd,stroke:#1976d2,stroke-width:2px
    class PKG,DOC external
```

Key points:

- Existing namespace, affix, naming, layout, object IDs, runtime, dependencies, and authoring conventions take precedence over generic examples.
- Exact platform or dependency APIs are verified with focused symbol searches rather than guessed.
- Missing packages are downloaded from configured sources, and version-sensitive claims are checked against current Microsoft Learn or authoritative vendor documentation.
- A run-only AL test result is reported but does not prove the current source; a source-bound receipt requires the exact current build artifacts to be published immediately before the run.
- Each plan task leaves the extension compilable and only one task is in progress at a time.
- Persisted schema, permissions, retry behaviour, transaction boundaries, and upgrade compatibility receive explicit consideration when affected.
- Material changes finish with README and CHANGELOG updates, a build, suitable behavioural validation, and an evidence audit.

## Suspected bug

Use this path when the developer reports an error, incorrect result, regression, or other symptom whose cause has not yet been established.

```mermaid
flowchart TD
    A[Developer reports a symptom] --> B[Load business-central-al<br/>and business-central-debug]
    B --> C[Restate observed and expected behaviour]
    C --> D[Request only missing reproduction inputs]
    D --> E[Inspect project, relevant source,<br/>objects and available symbols]
    E --> F[Trace entry point, events, validation,<br/>processing and persistence]
    F --> G[Reproduce with an existing test<br/>or safe local validation when possible]
    G --> H{Could platform, dependency,<br/>or environment behaviour explain it?}
    H -->|Platform or dependency| DOC[Search and fetch current Microsoft Learn,<br/>symbols, release notes, or vendor docs]
    H -->|Environment| ENV[Request authorized logs, telemetry,<br/>configuration, or reproduction evidence]
    H -->|No external dependency| I[Test competing explanations<br/>against concrete evidence]
    DOC --> I
    ENV --> I
    I --> J{What does the evidence establish?}

    J -->|Inconclusive or not reproduced| K[Report confidence, missing evidence<br/>and smallest diagnostic next step]
    J -->|External or environmental| L[Report external cause and<br/>required environment follow-up]
    J -->|Confirmed project defect| M[Report root cause and impact]

    K --> N[Stop without changing source]
    L --> N
    M --> O{Was a fix requested or approved?}
    O -->|No, diagnosis only| N
    O -->|Yes| P[Load business-central-change<br/>and initialize protected workflow]
    P --> Q[Record evidence with al_bug]
    Q --> R[Draft and confirm fix specification]
    R --> S[Plan and confirm implementation]
    S --> T[Add a regression AL test where viable]
    T --> U[Present source changes<br/>through vscode_review]
    U --> V{Developer approves?}
    V -->|Revise| T
    V -->|Approve| W[Apply, build and run regression<br/>with al_test when supported]
    W --> X{Defect fixed and regression covered?}
    X -->|No| T
    X -->|Yes| Y[Update README, CHANGELOG<br/>and Bug reference]
    Y --> Z[Run final build and al_audit]
    Z --> AA[Complete and archive workflow]

    classDef external fill:#e8f4fd,stroke:#1976d2,stroke-width:2px
    class DOC,ENV external
```

Key points:

- Reporting a symptom does not authorize a source change or prove that the extension contains a defect.
- Investigation remains read-only until evidence connects the symptom to project source or a violated documented platform contract.
- Current Microsoft Learn, dependency symbols, release notes, vendor documentation, and authorized environment diagnostics are consulted when they can distinguish competing explanations.
- The outcome separates observed behaviour, expectations, evidence, execution path, competing explanations, conclusion, confidence, missing evidence, and the recommended next action.
- A confirmed defect is recorded with `al_bug` only after the developer requests or approves a fix and the change workflow has been initialized.
- Regression validation should fail for the established cause before the fix and pass afterward whenever the project has a viable test seam.
- For Business Central 28.0 or newer, `al_test` runs the selected regression tests against an authorized sandbox or on-premises environment and mirrors the result into VS Code.

## Common approval and evidence boundaries

Across all three workflows:

1. Developer confirmation is required for material specifications and plans.
2. Source review through `vscode_review` is required before applying human-authored file changes.
3. Compilation proves only that the current inputs compile.
4. Automated tests or explicitly recorded manual checks provide behavioural evidence.
5. A test receipt counts as current-source evidence only when its source binding is verified; a passing run against an unknown existing deployment remains unverified for current source.
6. External documentation supports only the specific platform or dependency claim it establishes and is cited in the specification, diagnosis, or audit where relevant.
7. Accessing tenant-specific dependencies or environment diagnostics stays within configured, developer-authorized sources.
8. Publishing and other environment-changing operations require a separate, explicit developer request and interactive confirmation.

#  BackEnd Verification Commands 

List of commands to run the build and the tests for the TTLeaguePlayersApp.BackEnd project.

This is a general rule about the changes you make to the project files: do not make file changes, functional or UI, that have not been explicitly requested.
For C# backend changes, select verification based on the affected paths and plausible regressions, using the commands below and the applicable execution workflow.

## Which commands to reach for: the fast dev loop and shared-environment checks

The commands below are not equal alternatives. Use them in two tiers.

**Tier 1 — the fast inner loop, on the dev environment.** Reuse the local SAM and DynamoDB that are already running. Run applicable checks, narrowing tests to the affected paths when appropriate. This example excludes tests tagged as requiring live Cognito:
```
sam build --config-env dev
export ENVIRONMENT=dev
dotnet test "TTLeaguePlayersApp.BackEnd.Tests/TTLeaguePlayersApp.BackEnd.Tests.csproj" --filter "Cognito!=Live" --configuration Debug --logger "console;verbosity=normal"
```

**Run `sam-refresh-build dev-env` before the C# tests.** In the dev environment this refresh is sufficient for the running SAM server to use the newly built code. Do not check the SAM process ID or stop and restart the server routinely after a successful refresh. Only restart it as a recovery step if, after `sam-refresh-build dev-env`, the new code still appears not to be running—for example, a focused acceptance check returns behavior from before the change. The `sam-start dev-env` task is for starting SAM when no dev server is running; it also runs the build.

**Tier 2 — applicable final checks on the test environment.** After implementation and applicable Tier 1 checks, select shared-environment checks that close a concrete verification gap. If Tier 1 covers the affected paths and no shared-environment check is warranted, record Tier 2 as inapplicable. Use `./scripts/ci_tasks/run_full_stack_builds_tests_pipeline.sh COGNITO` only when all bundled suites are applicable and live Cognito coverage is warranted; omit `COGNITO` when it is not. Prefer a narrower supported check when the pipeline would run unrelated suites. These checks are long-running or touch the shared test environment, so confirm before launching unless the selected run is already explicitly approved.

Run live Cognito tests only when an affected path warrants them. Focus on relevant tests where possible; run a whole suite when broad impact and a concrete coverage gap justify it. Follow the execution workflow's Cognito budget and prerequisites.

The pipeline runs eight stages: backend and frontend builds, a test-environment SAM build, local Docker/SAM API and tests, then frontend unit and Playwright tests. With `COGNITO`, it registers standard Cognito users before tests and its `EXIT` cleanup always tries to remove dynamic test users. Confirm the final `ALL TESTS PASSED SUCCESSFULLY!` message; a cleanup error or an earlier failed stage means the run is not green, even if some build or test stages passed.

Before starting, the pipeline removes the previous SAM and Vite logs plus the frontend `playwright-report` and `test-results` directories. The report and results left after a run therefore belong to that run; if it fails before Playwright starts, those directories may not be recreated.

When the e2e tests fail, browse the HTML report from the repository root (or from `TTLeaguePlayersApp.FrontEnd`):

```
cd TTLeaguePlayersApp.FrontEnd
npx playwright show-report playwright-report
```

For raw per-test output, screenshots, videos, traces, and the JSON results, inspect `TTLeaguePlayersApp.FrontEnd/test-results`. `playwright show-report` reads the HTML report from `playwright-report`; it should not be run from inside `test-results`.

To open a trace, run `npx playwright show-trace <path-to-trace.zip>` from the frontend directory.

In case of any failures, you may also want to look into:

- scripts/ci_tasks/sam_local_fullstack.log
- scripts/ci_tasks/web_test_env.log

---

## Instructions to check for build, unit/integration and acceptance tests failures in TTLeaguePlayersApp.BackEnd

### Prerequisites
These build commands do not require anything other than the compiler and SAM library to be installed locally.
They must be run directly from the BackEnd project root.

Most C# integration DataStore tests require 
- the local DynamoDb instance for test or dev, running on Docker => simply have Docker and the local DynamoDb image running

The Strategy datastore tests also need the Strategy table. After starting DynamoDB Local, run the
provisioning script from the repository root for the environment you are testing.

- Dev on port 8000: `bash scripts/deploy/db_updates/2026-11-21-strategy-create-local-table.sh dev`
- Test on port 8001: `bash scripts/deploy/db_updates/2026-11-21-strategy-create-local-table.sh test`

The script creates the table if needed and verifies the schema on subsequent runs.

Most C# integration Lambda tests require 
- the local SAM environment running on Docker: `sam-start dev-env` and `sam-start test-env` that will also run the build for SAM, as defined in as VS Code Terminal task json

Most C# acceptance tests require 
- the creation of the Cognito standard test users: `scripts/cognito/tests_helpers/register-test-users.sh dev | test | staging  force`


### Configuration
The SAM commands specify the environment using the SAM command line option --config-env with dev | test | staging | prod.
The environment specified defines which section of the samconfig.toml is used.

The C# Acceptance tests use the environment variable ENVIRONMENT = dev | test | staging 
via the BackEnd.Configuration.DataStore, to load the config file and target one environment.
It defaults to dev when empty, as when running the tests from the IDE explorer.
When the tests are run from a command file, the variable ENVIRONMENT can be set.


### 1) Command to build the backend to check if it is ok or some errors and warnings need fixing: 
For the dev environment:
`sam build --config-env dev`
This is defined as VS Code Terminal task: sam-refresh-build dev-env

For the dev environment, with additional debug logs:
`sam build --config-env dev --debug`
This is defined as VS Code Terminal task: sam-refresh-build dev-env (extra debug logs)

For the test environment:
`sam build --config-env test`
This is defined as VS Code Terminal task: sam-refresh-build test-env

All these commands are defined here: TTLeaguePlayers/.vscode/tasks.json

### 2) Commands to run backend tests 
Via command line, after ensuring the prerequisites. This unfiltered command includes live Cognito tests, so use it when the whole suite and live coverage are warranted; otherwise use the filter above or narrow the run to relevant tests:
```
export ENVIRONMENT= dev | test | staging  (dev is the default if nothing is specified)
dotnet test "TTLeaguePlayersApp.BackEnd.Tests/TTLeaguePlayersApp.BackEnd.Tests.csproj" --configuration Debug --logger "console;verbosity=normal"
```
They are all expected to pass in dev as well as in test, and from the IDE C# tests explorer (dev)

Via a batch file, that ensures all the prerequisites:
```
./scripts/ci_tasks/run_backend_acceptance_tests.sh 3003 test COGNITO
```
This is defined as VS Code Terminal task: C+ api-tests test-env


Via a batch file that ensures all the prerequisites, but excludes the live Cognito tests, so it stays local:
```
./scripts/ci_tasks/run_backend_acceptance_tests.sh 3003 test
```
This is defined as VS Code Terminal task: api-tests test-env

All these commands are defined here: TTLeaguePlayers/.vscode/tasks.json

## On running the build and the tests from a sandbox

When the sandbox limited this environment, these failures can came from the sandbox boundary:

- SAM tries to install/update Amazon Lambda Tools through NuGet. Network access is blocked, so the normal command failed. With network access enabled (outbound DNS and HTTPS (TCP 443) to api.nuget.org, so SAM’s Lambda Tools install/update check can reach NuGet.), the same command found the already-installed 7.0.0 tool and built successfully.
- The .NET test runner is denied permission to bind its local communication socket. The same tests passed when run with local socket access (permission to bind a local TCP socket on an ephemeral port for VSTest’s testhost communication).
- The sandboxed AWS CLI can see DynamoDB’s port listening but cannot connect to localhost:8001; the access works with network access enabled (permission to connect over loopback TCP to localhost:8001, the Docker-published DynamoDB port).

The Tier 2 pipeline adds these sandbox dependencies:

- Its test-environment SAM build may need outbound DNS and HTTPS access to `api.nuget.org` even when the dev SAM build succeeded. Grant the same NuGet network access and retry the pipeline command if that stage fails because the sandbox cannot resolve or reach NuGet.
- With `COGNITO`, user setup and unconditional cleanup call `aws cloudformation describe-stacks` to read the test User Pool ID, then call Cognito IDP APIs. A sandbox network error at `cloudformation.<region>.amazonaws.com` can make cleanup fail and appear after an earlier build failure; distinguish the original stage error from the cleanup error. For a sandboxed run, allow outbound DNS/HTTPS to the configured AWS CloudFormation and Cognito IDP endpoints for the selected region (the test environment here uses `eu-west-2`), then rerun only within the approved Tier 2 run count. The pipeline mutates shared test resources and registers/deletes test users; network access does not create additional run authorization.
- Later pipeline stages also need the local testhost socket, the script's loopback API at `127.0.0.1:3003`, and Docker filesystem/container access. If they fail at those steps, use the corresponding loopback and Docker sandbox access above; do not diagnose those as NuGet or AWS endpoint failures.

Run the documented build and test commands unchanged first; if they fail as described above, treat that as an environment restriction and retry with the required access and with the sandbox restrictions removed as described below:

- Solution for the build: dotnet build TTLeaguePlayersApp.sln --no-restore --verbosity:minimal -m:1 /p:UseSharedCompilation=false completed in 1.02 seconds with 0 warnings and 0 errors.
- SAM build: sam build --config-env dev passed with network access. SAM used the already-installed Amazon Lambda Tools 7.0.0; nothing needed installing.
- C# tests: The same filtered dotnet test command passed outside the sandbox: 30/30.
- DynamoDB check: The read-only table listing succeeded outside the sandbox and showed the three expected test tables.

For a Tier 2 sandbox failure, preserve both the failed-stage output and any cleanup output. A run that exits before the final success message is failed. If an authorized run has already been used, ask for explicit approval before starting another full pipeline invocation, even when the cause was sandbox network access.

When a solution build stalls, stop it after 45 seconds, then try one bounded serial/single-node build.

# Pre-release checks

The [.NET release-check workflow](../.github/workflows/dotnet-release-checks.yml)
checks the current .NET SDK and supported target frameworks, restores and audits
direct and transitive NuGet dependencies against nuget.org, builds the plugin,
and runs the test suite. The [secret scan](../.github/workflows/secret-scan.yml)
scans fetched Git history and the checked-out tree with a pinned Gitleaks
release. These checks fail closed when required metadata, audit data, or
scanning is unavailable. Review scanner exclusions and dependency advisories;
automated checks are not exhaustive.

The reusable .NET support and audit scripts and their guard tests were copied
from the non-sensitive automation in
`oconnoradv/project-release-checks` at source revision
`26964554e8953ce5f6d16a61820839c60d10c196`. They are pinned copies and will not
receive upstream updates automatically. Review updates before adopting them.

Before each release, retain a separate evidence record for the exact source
revision and candidate artifact. Include tool versions, test results, audit
scope and advisory date, findings/exceptions and owners, and the release
decision. In particular, CI does not verify the Emby server versions, installed
runtimes/patch levels, supported OS/client combinations, plugin installation or
upgrade/removal, live host workflows, permission changes, or accessibility
with assistive technology. Record those manual checks and untested combinations
explicitly. The plugin targets .NET Standard 2.0, an API contract rather than a
deployed runtime; verify each supported Emby host and its actual runtime
separately. Document the contents and integrity of distributable artifacts,
license/notice review, privacy and diagnostic handling, vulnerability reporting
route, and post-release owner. Do not include credentials, private logs, or
sensitive user data in retained evidence.

Configure repository rules to require the applicable release-check status
checks before merging or publishing. A passing workflow alone is not a release
approval or a claim of compliance.

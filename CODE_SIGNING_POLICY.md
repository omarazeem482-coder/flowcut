# Code signing policy

FlowCut's official Windows downloads are built by GitHub Actions from the public
[`omarazeem482-coder/flowcut`](https://github.com/omarazeem482-coder/flowcut)
repository. This policy covers only those public release artifacts.

## Status

FlowCut is applying to the [SignPath Foundation](https://signpath.org/)
open-source code signing program. Once the application is approved, the covered
Windows release artifacts will use:

> Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

## Scope

Signed artifacts (per release, for x64 and ARM64):

- `FlowCut-Setup-x64.exe`, `FlowCut-Setup-ARM64.exe` — the installers
- `FlowCut.exe` and the project's own `FlowCut.*.dll` assemblies inside
  `FlowCut-x64.zip` and `FlowCut-ARM64.zip`

Bundled third-party open-source tools that FlowCut downloads at build time —
FFmpeg, yt-dlp and whisper.cpp — are not FlowCut's own code and are not signed
with the project's certificate. They keep whatever signatures their own
publishers provide.

## Source and build

- All signed artifacts are built only by the `Build FlowCut` GitHub Actions
  workflow (`.github/workflows/build.yml`) on GitHub-hosted Windows runners,
  from a commit in the public repository.
- The build is fully automated: no artifact is assembled or modified on a
  maintainer's local machine.

## Team roles

| Role | Person | Permissions |
| --- | --- | --- |
| Author | anyone | May open a pull request. |
| Reviewer / Approver | Omar Azeem ([@omarazeem482-coder](https://github.com/omarazeem482-coder)) | Reviews and merges changes; approves each signing request. |

## Release and approval

- Each signing request is approved manually by an approver named above.
- All team members use multi-factor authentication for both GitHub and SignPath.

## Privacy

The build and signing process does not collect any personal data from users of
FlowCut.

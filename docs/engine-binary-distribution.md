# Shipping `reelbolt-engine` on macOS, Windows and every platform

The engine binary is not released until every gate below is closed. A partial or Linux-only build
does not ship (the release decision is recorded in the initiative plan, not in code).

## macOS

- **An adopted scratch root is private and real; a created one is empty and mode 0700.** `initialize`
  takes a `scratchRoot`. When the directory already exists, the path-based claim
  (`PathScratchRootClaim`) refuses it unless it is a real directory (not a symbolic link), owned by
  the user running the engine, and not writable by group or others (an adopted directory may already
  be 0755; it just must not carry group/other write). A root the engine creates itself must be
  empty, private (0700) and owned by the caller. Covered by
  `ScratchRootTests.An_existing_root_adopted_by_path_must_be_a_private_real_directory` and the other
  `ScratchRootTests`.
- **macOS path swap.** The path-based fallback checks the root by path and opens the marker
  afterwards, so a folder swapped between the two could be adopted; this is the documented macOS
  residual (`docs/engine-binary.md`, "Initialize checks"); Linux uses the fd-relative claim, which
  is atomic.
- **The host passes a private per-user scratch root**, never `/tmp` or another shared folder (for
  example `~/Library/Application Support/ReelBolt/engine`). `initialize` also refuses the filesystem
  root, a home folder and a folder that contains one.
- **Run the scratch and initialize tests on a macOS runner** before shipping:
  `dotnet test tests/ReelBolt.Engine.Host.Tests --filter "FullyQualifiedName~ScratchRoot|FullyQualifiedName~InitializeValidation"`.

## Windows

The `ENGINE_PLATFORM_NOT_SUPPORTED` refusal at `initialize` is lifted in code. A Windows build is
not distributed until all of the following have passed on a Windows runner (the Windows engine job in
`.github/workflows/engine-windows.yml`); none of them has run there yet:

- Owner and access-list checks on the scratch root and every parent folder: implemented as
  `WindowsScratchRootClaim`, `WindowsAncestors` and the `WindowsAclRules` decision rules (handle-relative
  no-follow walk from the drive root, owner and DACL rules, protected owner-only DACL on a created
  root, root handle without `FILE_SHARE_DELETE`, `FileShare.None` marker, file-id comparison,
  handle-relative clearing of `work`; see `docs/engine-binary.md`). The rules are unit tested as plain
  data on Linux (`WindowsAclRulesTests`); the Windows-only tests in `ScratchRootTests`,
  `InitializeValidationTests` and `WindowsAclRulesTests` (junction, access-list and handle cases) must
  pass on the runner. Decision recorded: a parent folder that others may only add files and sub-folders to
  (the Unix sticky-folder equivalent, as on a drive root) is trusted; any other write, delete-child,
  change-permissions or take-ownership right for another principal makes the parent untrusted.
- A real Windows regular-file check for every media input: `initialize`'s `fontFile` and
  `captionFontsDir`, `media.probe`, `analysis.run`, each `render.timeline` asset `localPath` and each
  `segmentationMasks` `localPath`. Implemented in code, not yet run on Windows: `RegularFile.Is` and
  `RegularFile.OpenRead` open with `CreateFileW` and `FILE_FLAG_OPEN_REPARSE_POINT`, then refuse a
  reparse point (symbolic link, junction), a directory, a device or pipe and anything that is not a
  disk file, checking the opened handle with `GetFileInformationByHandle` and `GetFileType`.
  `IdentityOf` returns volume serial, file index, size, modification and change time. Paths go
  through `WindowsPaths`: UNC, device (`\\.\`), drive-relative (`C:x`), root-relative, alternate
  data stream, reserved-name and trailing dot or space forms are refused with named `WINDOWS_*`
  codes, `\\?\` and `\??\` prefixes are stripped, and `GetFinalPathNameByHandle` supplies the real
  path (short names, case, junction targets, long paths). Output commits use `MoveFileEx` without
  replace, and private folders get a protected owner-only DACL. A OneDrive or other cloud
  placeholder is a reparse point and is refused. The Windows-only tests (`WindowsRegularFileTests`,
  `WindowsPathConfinementTests`) are skipped elsewhere and must pass on a Windows runner before the
  platform refusal is lifted. The Linux/macOS cases are pinned by `RegularFileOpenTests`.
- The `doctor` hung-tool tests green on a Windows runner
  (`DoctorToolTests.A_silent_hung_tool_is_killed_on_windows` and its child-process and output-cap
  companions, skipped elsewhere).
- The full Engine.Host test suite green on Windows, with the process-spawning tests launched through
  the `dotnet` host rather than the test host executable.

## Every build

- **Fonts.** `fontFile` is an absolute existing regular file and `captionFontsDir` an absolute
  existing directory, both owned by root or the engine user; a group/other-writable directory is
  allowed only with the sticky bit (a shared directory such as `/tmp`), and this gate does not walk
  the ancestor folders the way `Executable` and `outputRoot` do.
- **Absolute tools.** The app passes absolute `ffmpegPath` and `ffprobePath`; the engine never
  searches `PATH` for a tool named in a request. The `PATH` fallback when they are absent is a known
  weakness for a host that cannot trust its `PATH`.
- **Run the binary on its own platform.** Publish with
  `infra/scripts/publish-engine.sh [--out DIR] [--version X.Y.Z[-pre]] [rid ...]` (defaults to all of
  `linux-x64`, `linux-arm64`, `linux-musl-x64`, `win-x64`, `osx-arm64`, `osx-x64`), then run
  `reelbolt-engine version` and `reelbolt-engine doctor` on each platform, plus a small render and
  analysis smoke case. Per rid the script writes `<out>/<rid>/reelbolt-engine[.exe]` with the
  `appsettings*.json` that sit beside it, and `<out>/reelbolt-engine_<version>_<rid>.tar.gz` (`.zip` for
  `win-*`) with the binary, the appsettings files and `LICENSE`, each with a `.sha256`.
- **Version.** `--version` sets the assembly and informational version; `reelbolt-engine version`, the
  `X-ReelBolt-Engine-Version` header and `doctor` print it without build metadata. An unstamped build
  reports `0.0.0-dev`.
- **Signing and notarisation.** Windows Authenticode and macOS codesign + notarisation before the
  artifacts are distributed; the release pipeline (`.github/workflows/engine-release.yml` when it
  lands) gets its own Security review for signing and provenance, as the earlier verdicts require.

## Status

| Gate | State |
|---|---|
| macOS scratch adoption (owner, mode, not-a-link) | implemented, Linux test green; macOS runner run pending |
| macOS private per-user scratch default | hosted by the host; documented here |
| Windows regular-file checks for every media input | implemented (`CreateFileW` handle check, path rules, no-replace commit, owner-only private folders); Windows runner run pending |
| Windows owner/ACL checks on the scratch root and its parents | implemented and platform refusal lifted; decision rules tested on Linux; Windows runner run pending |
| Windows `doctor` hung-tool tests on Windows | pending (tests skipped elsewhere) |
| Absolute `ffmpegPath`/`ffprobePath` | implemented and validated at `initialize` |
| Publish layout, versioned archives and checksums for six rids | implemented (`infra/scripts/publish-engine.sh`, `publish-engine.test.sh`); `linux-x64` run, `win-x64` cross-published |
| Platform smoke runs of the published binaries | `linux-x64` done; others pending |
| Signing / notarisation and release pipeline Security review | pending |

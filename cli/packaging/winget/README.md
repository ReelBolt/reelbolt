# winget manifest templates

Templates for the three-file winget manifest (schema 1.12.0) of `ReelBolt.reelbolt`. The `{{VERSION}}`,
`{{URL}}` and `{{SHA256}}` placeholders are filled by `render.sh` from a built release.

```sh
sh render.sh --version 0.6.0 --release-dir /path/to/downloaded/release
```

`--release-dir` holds the release's `SHA256SUMS`. The output goes to `out/<version>/`.

Status:

- Nothing has been submitted to `microsoft/winget-pkgs`. Rendering is local; submission is a separate,
  manual step.
- The Windows build is not code-signed. Windows SmartScreen may show "Windows protected your PC" the
  first time the file runs. The SHA-256 in the manifest checks integrity, not who published it.
- `PortableCommandAlias` is `reelbolt`, so the command works in a new terminal after install.

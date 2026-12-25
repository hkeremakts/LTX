# Tectonic for LTX

The official Tectonic lets a document read and write files outside its folder, also with `--untrusted`. A document on the server must not do that. `ltx.patch` closes both, and Tectonic never starts another program (such as `biber`).

- `.github/workflows/tectonic.yml` builds the official source (commit pinned there) with the patch for Windows and macOS, runs `check.sh` against the result, and publishes a release `tectonic-0.17.0-ltx.<n>`.
- The app downloads that release; `src/Ltx/Tectonic.cs` and `tools/setup.sh` hold its SHA-256.
- After a change to the patch: raise `<n>` in the workflow, then put the new name and checksums into both files.

Not possible with it: fonts installed on the computer (upload the font files to the project instead), and biblatex with `biber` (use `backend=bibtex`).

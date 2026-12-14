# FrameExtracting

## Releasing

"Push to release" means: push `main`, then push a new annotated version tag. The tag starts `.github/workflows/release.yml`, which builds the Windows and Linux packages and publishes the GitHub release.

1. Build first: `dotnet build` must show 0 errors.
2. Pick the next patch version after the latest tag (`git tag --sort=-creatordate | head -1`), for example `v0.2.1` → `v0.2.2`. Bump the minor version only when the user asks.
3. Create an annotated tag. The tag message is the release notes: a short title line, a blank line, then one user-facing bullet per change since the last tag.
   ```
   git tag -a v0.2.2 -F notes.txt
   ```
4. Push the branch, then the tag:
   ```
   git push origin main
   git push origin v0.2.2
   ```

The version comes from the tag. `VersionPrefix` in the csproj stays `0.0.0`, so nothing else needs editing.
Progress is on https://github.com/CWXDEV/FrameExtracting/actions. The GitHub CLI (`gh`) is not installed on the dev machine.

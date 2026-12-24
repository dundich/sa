# build scripts (bash)

Run the commands below from `build-sh/`. Start with `./do-build.sh` and use `./do-test.sh` for the full suite. Integration tests need Docker.

## Usage

```bash
# Build from scratch (clean + restore + build)
./do-build.sh

# Run tests
./do-test.sh

# Create NuGet packages
./do-package.sh

# Push packages into the repository-local feed (src/nupkgs, the one nuget.config maps)
./do-push-local.sh

# Push packages to nuget.org (API key from the environment, never echoed)
NUGET_API_KEY=... ./do-push-prod.sh

# Release the whole family: API fold -> gate -> pack -> commit -> publish -> baseline pin
./do-release.sh status
./do-release.sh prepare
./do-release.sh commit --tag --notes dist/release-0.22.0.md
./do-release.sh publish --push
./do-release.sh pin

# Enable long paths on Linux (create /sa symlink)
sudo ./do-fix-max-path-linux.sh

# Encrypt, decrypt and check Sa.Configuration secrets files
./do-secrets.sh encrypt secrets.txt --client lsr --env dev -o secrets.lsr.dev.pub
./do-secrets.sh decrypt secrets.lsr.dev.pub
./do-secrets.sh check

# Container images the integration suites need (PostgreSQL, SeaweedFS, Redis, Ryuk)
./do-docker-images.sh status
./do-docker-images.sh pull
./do-docker-images.sh save ./docker-images     # then copy the folder to the offline machine
./do-docker-images.sh load ./docker-images

# Route Docker Hub around a VPN tunnel (needs root; only those hosts are affected)
sudo ./do-docker-bypass.sh status
sudo ./do-docker-bypass.sh on
sudo ./do-docker-bypass.sh off
```

## Notes

- All scripts use `set -euo pipefail` for strict error handling.
- `./do-build.sh` really cleans: `dist/` is wiped and `dotnet clean` runs before `dotnet build`, so
  stale `bin/`/`obj/` cannot mask a broken tree. This makes a cold build slower by design.
- `dotnet test` runs both test targets (`net10.0` and `net11.0`) from the `src/` directory.
- Projects to package are defined in `tasks.sh` — same list as the PowerShell version.
- `./do-push-local.sh` pushes to `src/nupkgs` directly, so no machine-level NuGet source is needed;
  that folder is already the `Sa.*` source in the root `nuget.config`. A folder feed stores only
  `.nupkg` — `.snupkg` symbols need a symbol server, and NuGet warns that `--skip-duplicate` is not
  supported for this feed type.
- `./do-push-prod.sh` requires `NUGET_API_KEY` and exits before pushing anything when it is unset.
  `./do-push-prod-ex.sh` is the variant that takes the key as an argument.
- Both push scripts fail with a clear error when `dist/` has no packages: run `./do-package.sh` first.

## Guides

- [Prepare and publish a release](Release.md)
- [Prepare Docker images and limit test load](Containers.md)
- [Manage local secrets](Secrets.md)

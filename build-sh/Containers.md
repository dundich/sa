# Prepare Docker images and limit test load

[← build scripts (bash)](readme.md)

## Test container images

Every integration test class starts its own container, but the image is pulled **once** and then
reused from the local daemon — after that the suites need no registry at all. So a machine without
registry access (or behind a tunnel slow enough to make pulls impractical) can still run them.

- `./do-docker-images.sh pull` — pull the four images into the local daemon.
- `./do-docker-images.sh save` / `load` — offline transfer: save on a connected machine, copy the
  `*.tar` files, load on the isolated one.
- The image list lives in `tasks.sh` (`DOCKER_TEST_IMAGES`) and mirrors the fixture defaults in
  `src/Tests/Fixtures/Sa.Data.PostgreSql.Fixture/PostgreSqlFixtureSettings.cs`,
  `src/Tests/Fixtures/Sa.Data.S3.Fixture/S3FixtureSettings.cs` and
  `src/Tests/Sa.Outbox.RedisTests/OutboxRedisFixture.cs`. Update them when bumping a tag.

### S3 server image

The S3 suites run against **SeaweedFS** (`chrislusf/seaweedfs`), not MinIO. `minio/minio` no longer
answers anonymous pulls on Docker Hub (`denied: requested access to the resource is denied`), and
`quay.io/minio/minio` — MinIO's own registry — rejects anonymous pulls too.

The fixture starts `mini`, which runs master, volume, filer and the S3 gateway in one process, and
relies on three of its properties:

- the S3 gateway listens on **8333** (`mini` default; not MinIO's 9000);
- credentials come from `AWS_ACCESS_KEY_ID` / `AWS_SECRET_ACCESS_KEY` — with no config file present
  the gateway turns them into an admin identity, so requests must be signed;
- `-s3.autoCreateBucket=false`, otherwise writing to a missing bucket silently creates it and
  `ThrowIfBucketNotExists` stops throwing.

Both S3 suites pass on it: `Sa.Data.S3Tests` (78) and `Sa.HybridFileStorage.S3Tests` (48).

### When Docker Hub is unreachable or slow

If a VPN tunnel owns the default route, `docker pull` goes through the tunnel as well. That can turn
a 150 MB image into an hours-long download while the physical link is fast.

`./do-docker-bypass.sh on` adds host routes for the registry, its auth endpoint and the blob CDN
into the tunnel's policy-routing table, pointing at the physical gateway. Only those hosts are
affected; everything else keeps using the tunnel. `off` removes the routes.

- Route by IP, so run `on`, then `pull`, then `off` in one go — CDN addresses rotate between
  lookups.
- If `status` still shows `tun0` after `on`, the tunnel has a kill switch in nftables and routing
  alone is not enough; pausing the VPN for the duration of the pull is then the reliable option.

## Test resource limits

`./do-test.sh` deliberately throttles the run, because every integration test class boots its own
Testcontainers PostgreSQL and the default is to start all of them at once:

- `SA_TEST_PARALLELISM` — how many test assemblies may run at once (default `2`).
  `SA_TEST_PARALLELISM=6 ./do-test.sh` on a beefier machine.
- Per-assembly concurrency is capped separately by `src/Tests/xunit.runner.json`
  (`maxParallelThreads: 2`), which limits how many test classes run at once inside one assembly.

`test_run()` also builds with `--no-restore` and runs the tests with `--no-build --no-restore`,
restoring only when `.packages` at the repo root is missing. That keeps NuGet off the critical path — a restore
can stall behind a proxy. If a new package version lands in `src/Directory.Packages.props` the build
fails with a NuGet "run a restore" error; run `./do-build.sh` once.

Both switches are needed for `--max-parallel-test-modules` to be honoured at all: any implicit
restore, `-v` or `--filter` silently drops `dotnet test` back onto the MSBuild driver, and a warm
MSBuild worker node (hence `MSBUILDDISABLENODEREUSE=1`) does the same. The symptom is always
`MSBUILD : error MSB1001: Unknown switch`. See the "Test load is capped on purpose" section in
`AGENTS.md`.

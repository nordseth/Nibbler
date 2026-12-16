# Security self-assessment: publishing an OCI image with GitHub Actions

**Baseline:** [Nibbler CLI 1.17.1][cli] (`a3266f2`) and [nibbler-action v1.18][action] (`149a4cc`), using the Action's default CLI on GitHub-hosted Linux. This maintainer-led assessment uses public project evidence. It is not an independent audit or certification.

## Evidence and limits

| Boundary | What the public evidence establishes | What it does not establish |
|---|---|---|
| Workflow to executable | The [shipped installer][installer] checks a platform-specific SHA-256 digest before extracting the CLI. The four Linux pins match the [release asset digests][release]. | Pin agreement identifies expected bytes, not who produced them or whether the build was reproducible. Pin the Action itself to the assessed commit for a reproducible selection. |
| Login to publish job | [Action login][login] masks the password and encoded credential, combines explicit logins in a private job config, and registers [post-job cleanup][login-manifest]. Use the login action for each authenticated registry, including a private base-image registry. | The private config does not inherit Docker logins. Post-job cleanup is not guaranteed after runner loss. Standalone CLI login has a different lifetime. |
| Registry to token issuer | The [authentication handler][auth] answers challenges from the verified registry and selects credentials for **that registry**, not the token host. Discovery allows the registry to designate a different HTTPS issuer. A configured `nibblerTokenEndpoints` entry for the registry authority requires a matching HTTPS host, effective port and path. [Transport code][transport] and [boundary tests][auth-tests] cover redirect and cross-origin credential handling. | TLS authenticates the advertised host; it does not independently approve the issuer. Use an explicit endpoint pin when independent approval is required. Neither mode is a general outbound network allowlist. |
| Workspace to image | [Local descriptor tests][local-tests] cover digest-derived filenames and links; [archive tests][archive-tests] cover exclusions. [Integrity tests][integrity-tests] cover descriptor size and digest checks on transferred content. The manifest is published after content for that destination. | Exclusions are not a secret scanner. Stage only intended artifacts. Pre-existing remote blobs are not independently rehashed. Multiple destinations are not a transaction: one may succeed before another fails. |
| CLI to Action output | The [shipped Action][digest] creates a unique directory under absolute runner temp, reads the digest only after CLI success and removes the directory in `finally`. [Tests][digest-tests] cover workspace preservation and cleanup on success and failure. | This protects the Action's handoff, not arbitrary paths a standalone CLI caller passes to `--digest-file`, or the runner against hostile same-user processes. |
| Diagnostics | [CLI redaction tests][redaction] exercise credential headers, signed URL data and sensitive metadata. | Test coverage does not establish every consumer's log access, retention or deletion policy. Do not publish raw diagnostic logs as evidence. |

[Public CLI CI][cli-ci] passed at the assessed CLI commit. [Public Action CI][action-ci] compared the published manifest digest with the Action output on Linux x64, arm64 and musl-x64 against a job-local HTTPS registry. Musl-arm64 has an archive pin but was not in that runtime matrix. The digest check is not evidence that repository-scoped credentials deny unauthorized writes.

## What is trusted

A workflow selects the Action, base image, build inputs and destination registries. The Action installs the CLI and supplies arguments and credentials. The CLI reads the base manifest and config, builds layers from the workspace, transfers blobs and publishes a manifest to each destination. It does not execute the base image.

The assessment assumes trusted publish-job code, a stable workspace and runner temp directory, platform TLS validation, and an authorized registry operator. Files private to the runner user are not private from another step running as that user. Registry responses, local descriptor metadata, and workspace contents are inputs to validate, not authorities on what the workflow intended to publish.

## Evidence still needed

- **Maintainers:** Exercise a disposable authenticated registry in CI: publish to the permitted repository, independently compare the remote manifest digest with the Action output, and verify denial for a different repository using the same credentials.
- **Maintainers:** Link shipped artifacts to a release-specific dependency inventory and advisory review; document resource bounds for image metadata and archives. Source update tooling and a lockfile do not verify what is inside a binary.
- **Consumers:** Restrict publish identities to trusted workflow events and intended repositories. Pin the base image by digest when identity matters. Verify actual TLS and egress policy, registry ACLs, runner teardown and log access. Persistent self-hosted runners need their own isolation and cleanup evidence.

[cli]: https://github.com/nordseth/Nibbler/tree/a3266f2b2c1c0d0311d422f68688d73a0bf7dfac
[action]: https://github.com/nordseth/nibbler-action/tree/149a4cc9572781dd09b295824f5230cff0bc3b8d
[release]: https://github.com/nordseth/Nibbler/releases/tag/v1.17.1
[installer]: https://github.com/nordseth/nibbler-action/blob/149a4cc9572781dd09b295824f5230cff0bc3b8d/dist/index.js#L23631-L23675
[login]: https://github.com/nordseth/nibbler-action/blob/149a4cc9572781dd09b295824f5230cff0bc3b8d/src/login-config.ts
[login-manifest]: https://github.com/nordseth/nibbler-action/blob/149a4cc9572781dd09b295824f5230cff0bc3b8d/login/action.yml
[auth]: https://github.com/nordseth/Nibbler/blob/a3266f2b2c1c0d0311d422f68688d73a0bf7dfac/Nibbler/Utils/AuthenticationHandler.cs#L66-L209
[transport]: https://github.com/nordseth/Nibbler/blob/a3266f2b2c1c0d0311d422f68688d73a0bf7dfac/Nibbler/Utils/HttpClientFactory.cs
[auth-tests]: https://github.com/nordseth/Nibbler/blob/a3266f2b2c1c0d0311d422f68688d73a0bf7dfac/Nibbler.Test/RegistryCredentialBoundaryTest.cs
[local-tests]: https://github.com/nordseth/Nibbler/blob/a3266f2b2c1c0d0311d422f68688d73a0bf7dfac/Nibbler.Test/LocalImageFileTest.cs
[archive-tests]: https://github.com/nordseth/Nibbler/blob/a3266f2b2c1c0d0311d422f68688d73a0bf7dfac/Nibbler.Test/ArchiveSelectionTest.cs
[integrity-tests]: https://github.com/nordseth/Nibbler/blob/a3266f2b2c1c0d0311d422f68688d73a0bf7dfac/Nibbler.Test/DescriptorIntegrityTest.cs
[digest]: https://github.com/nordseth/nibbler-action/blob/149a4cc9572781dd09b295824f5230cff0bc3b8d/dist/index.js#L23748-L23757
[digest-tests]: https://github.com/nordseth/nibbler-action/blob/149a4cc9572781dd09b295824f5230cff0bc3b8d/test/login.test.cjs#L77-L96
[redaction]: https://github.com/nordseth/Nibbler/blob/a3266f2b2c1c0d0311d422f68688d73a0bf7dfac/Nibbler.Test/DiagnosticRedactionTest.cs
[cli-ci]: https://github.com/nordseth/Nibbler/actions/runs/47898774685
[action-ci]: https://github.com/nordseth/nibbler-action/actions/runs/47901996950

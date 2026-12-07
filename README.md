# Nibbler

[![NuGet (Nibbler)](https://img.shields.io/nuget/v/Nibbler)](https://www.nuget.org/packages/Nibbler/)

Nibbler is a tool for doing simple changes to OCI images, often called docker images. 
It is publised as a dotnet tool and as an executable where dotnet sdk is not installed.

The tool reads image meta data from a registry, makes changes to meta data and can add folders as new layers in the image.
It can not read image layers or execute anything inside the image.

Typical use case is adding build artifacts to create a new image from a existing base image created with another tool.
It does not need root or any other privileges, so is well suited for running in a Kubernetes pod.

## Status

Nibbler is kind of stable, it is used by some organizations in production pipelines.
Error handling and messages could be better.
The test set is limited, especially around authentication methods with different image registries.

See the [security assessment](docs/security/README.md) for the GitHub Actions publishing path and [SECURITY.md](SECURITY.md) to report a vulnerability privately.

## Why Nibbler

Why use Nibbler instead of other tools?

Nibbler was created because no tool could do simple changes to images in a secure environemnt. 

Solutions based on Dockerfile (like [docker](https://docs.docker.com/engine/reference/commandline/build/), [Kaniko  ](https://github.com/GoogleContainerTools/kaniko) and partly [Builda](https://github.com/containers/buildah)) are built around the Dockerfile and running operations inside the container that is being built.
When running on a build server this functionality is not needed, the artifacts are already created and only need to be copied into a new layer in the image.
Nibbler is inspired by tools like [Jib](https://github.com/GoogleContainerTools/jib). But its less opinionated and lets the user decide how to create the image.
Bazel might be a alternative, but does a lot more than just creating images.

Nibbler was created for building dotnet images, as such it is publised as as a dotnet cli tool. But its also made available an executable.
Nibbler is language agnostic, and can be used for creating images for other platforms, like node and go.

## Usage

Pin a base image with `--from-image registry.example:5000/team/image@sha256:<64 lowercase hex digits>`.
With `image:tag@sha256:...`, the digest selects the image, not the tag. Nibbler verifies the
pin against the raw manifest (or index), then checks the selected child, config and transferred
layers against their SHA-256 digests and byte lengths before publishing the destination manifest.
For blobs already present at the destination registry, Nibbler checks the size reported by HEAD
and trusts the registry's content-addressed storage rather than downloading them again.
A tag or a local `manifest.json` alone does not authenticate the base image.
Verification is per destination: a failed transfer can leave already-written blobs but does not
publish that destination's manifest or roll back earlier destinations.
Registry reads retain the HTTP client's deadline through the last body read (100 seconds by
default, also used when the client has no timeout). If authentication requires replaying an
already-read non-seekable layer, Nibbler opens a fresh source stream and verifies it again.
Integrity mismatches are not retried.

```
$ dotnet tool install --global Nibbler
$ nibbler --help
Nibbler v1.x.x
Do simple changes to OCI images

Usage: nibbler [options]

Options:
  -?|-h|--help            Show help information.
  --from-image            Set from image (required)
  --from-insecure         Insecure from registry (http)
  --from-skip-tls-verify  Skip verifying from registry TLS certificate
  --from-username         From registry username
  --from-password         From registry password
  --to-image              To image (required)
  --to-insecure           Insecure to registry (http)
  --to-skip-tls-verify    Skip verifying to registry TLS certificate
  --to-username           To registry username
  --to-password           To registry password
  --from-file             Read from image from file (alternative to --from-image)
  --to-file               Write image to file (alternative to --to-image)
  --to-images             Comma separated target images. Use docker config file for authentication, does not support
                          insecure. (alternative to --to-image)
  --add                   Add contents of a folder to the image 'sourceFolder:destFolder[:ownerId:groupId:permissions]'
  --addFolder             Add a folder to the image 'destFolder[:ownerId:groupId:permissions]'
  --non-reproducible      Don't produce a reproducible image
  --ignore-file           Require an ignore file (default: use .dockerignore in each --add source if present)
  --label                 Add label to the image 'name=value'
  --labels                Comma separated labels to the image 'name=value,name=value'
  --env                   Add a environment variable to the image 'name=value'
  --git-labels            Add common git labels to image, optionally define the path to the git repo.
  --git-labels-prefix     Specify the prefix of the git labels. (default: 'nibbler.git')
  --workdir               Set the working directory in the image
  --user                  Set the user in the image
  --cmd                   Set the image cmd
  --entrypoint            Set the image entrypoint
  -v|--debug              Verbose output (env and label values omitted)
  --trace                 Trace HTTP requests without header values or URL queries
  --dry-run               Does not push, only shows what would happen (use with -v)
  --docker-config         Specify docker config file for authentication with registry. (default: ~/.docker/config.json)
  --insecure              Insecure registry (http). Only use if base image and destination is the same registry.
  --skip-tls-verify       Skip verifying registry TLS certificate. Only use if base image and destination is the same
                          registry.
  --temp-folder           Set temp folder (default: ./.nibbler)
  --digest-file           Output image digest to file, optionally specify file
```

`--from-file` and `--to-file` use a directory containing `manifest.json` and one
file per config or layer (for example, `sha256_` followed by 64 lowercase hex
digits). Local descriptors accept canonical SHA-256, SHA-384, or SHA-512 digests.
Use a new directory for exports. The directory path and its image files must not
be symbolic links or other reparse points. Keep the directory and its parents
under your control while Nibbler is running.

Trace output includes HTTP methods, endpoint paths, header names, status codes, and timing.
It omits URL credentials, queries, fragments, and header values. Debug output reports image
config changes without printing their values. These protections apply to diagnostics only:
environment variables and labels are still stored in the image config and history.

## Login Command

Nibbler supports a `login` command to store credentials in your docker config file.

```
nibbler login <registry> -u <username> -p <password> [--docker-config <path>]
```

The CLI stores credentials in `~/.docker/config.json` by default. If you choose a custom location, pass the same `--docker-config` path to the build. With a matching config entry, you don't need `--from-username`/`--from-password` or `--to-username`/`--to-password`.

You can authenticate with multiple registries by running the login command multiple times.

## GitHub Actions

Nibbler is available as a GitHub Action for easy integration into CI/CD workflows. The [nibbler-action](https://github.com/nordseth/nibbler-action) provides automated setup and execution of Nibbler without manual installation.

The action includes:
- **Main action** - Build and push images using Nibbler
- **Login sub-action** - Prepare registry credentials for later Nibbler build steps in the same job. Unlike `nibbler login`, it does not download or run the CLI. It writes a private Docker-format config under `RUNNER_TEMP`, not `~/.docker/config.json`. The build action passes that file to the CLI, and the login post-step removes it at job end.
- **Metadata sub-action** - Generate image tags and labels from Git refs

Example usage (both steps pin the same action revision):
```yaml
- uses: nordseth/nibbler-action/login@f7c3ecc5dd3b5708c509caead28544be6e0fbb79
  with:
    registry: my-registry.com
    username: ${{ secrets.REGISTRY_USERNAME }}
    password: ${{ secrets.REGISTRY_PASSWORD }}

- uses: nordseth/nibbler-action@f7c3ecc5dd3b5708c509caead28544be6e0fbb79
  with:
    from-image: mcr.microsoft.com/dotnet/aspnet:10.0
    to-images: my-registry.com/repo/image:latest
    artifacts: artifacts
    app-path: /home/app
    entrypoint: dotnet MyApp.dll
```

See the [nibbler-action repository](https://github.com/nordseth/nibbler-action) for more details and examples.

The archive selection rules below apply to the action only when its `nibbler-version`
selects a CLI release containing this change. Updating this repository does not
change the binary used by an existing workflow.

### Selecting files for `--add`

By default, each `--add` reads `.dockerignore` in its **source folder**, not the
repository or working directory. If absent, files are included as before. Use
`--ignore-file=rules/custom` to select a different file instead, or bare
`--ignore-file` to require `.dockerignore`. An explicitly requested file must
exist for every source. The selected file itself and Nibbler's temporary folder
are omitted. Patterns match paths relative to each source, using `/`; the matcher
is not fully Docker-compatible. Nested `.dockerignore` files are not loaded.
File and directory links are stored as links, not copied or traversed; linked
source or ignore-file paths, unsupported reparse points, and targets too long
for the tar link header are rejected. Build from a stable source folder; do not
modify it while Nibbler is writing the layer.

**Migration:** If a build previously omitted `--ignore-file`, inspect its
source `.dockerignore` before upgrading: matching files will now be absent
from the layer. Adjust the rules, stage the intended files in a clean source
folder, or explicitly select an empty rules file for an unfiltered build.

## Example build script

```
dotnet publish -o $PWD/artifacts
nibbler \
	--from-image mcr.microsoft.com/dotnet/aspnet:10.0 \
	--to-image my-registy.com/repo/image:latest  \
	--add "artifacts:/home/app" \
	--workdir /home/app \
  --user app \
	--entrypoint "dotnet MyApp.dll" 
```

## Features

- Uses docker registry api v2
  - https://github.com/opencontainers/distribution-spec/blob/master/spec.md
- Supports oci image manifest and ocean image config spec
  - https://github.com/opencontainers/image-spec/blob/master/manifest.md
  - https://github.com/opencontainers/image-spec/blob/master/config.md
- Layers and image is created as "reproducible", that means dates in image config and in file system layers are always the same.
  - Files added are always set with same modified date (2000-01-01)
  - Can be overwrittern with "--non-reproducible"
- Uses docker-config.json for authentication.
  - HTTP and `--skip-tls-verify` registries remain usable anonymously. Nibbler only answers authentication challenges from the original registry over verified HTTPS.
  - For Bearer authentication, Nibbler uses the HTTPS token endpoint (`realm`) advertised by that registry, even when it is on another host. No separate issuer configuration is required. Anonymous builds request a token without credentials; authenticated builds use the credentials selected for the **registry**, not credentials looked up for the token host. This means the registry operator can choose where those credentials are sent. To restrict that choice, pin the endpoint as shown below. Token requests do not follow redirects.
  - HTTPS storage URLs may receive blob transfers, but not registry authorization. A storage server must accept the request anonymously or supply a signed URL rather than challenge for registry credentials.
- Uses "./.nibbler" to store layers
  - Folder is not cleaned up. Can be overwritten with "--temp-folder"
- Can store images locally, in a proprietary format, and be used to copy images
- Supports per-source [archive exclusions](#selecting-files-for---add).
  
### Using a separate token issuer

To require a particular token endpoint instead of discovering it from the registry, add a top-level `nibblerTokenEndpoints` map to your Docker config (`~/.docker/config.json` or `--docker-config`):

```json
{
  "nibblerTokenEndpoints": {
    "registry.example:5001": "https://issuer.example:8443/tenant/token"
  }
}
```

Use the registry's lowercase host and non-default HTTPS port, without a scheme, path or wildcard. Each entry **replaces** the default Bearer issuer policy for that registry only, for both pulls and pushes. The challenge must name the configured HTTPS host, effective port and exact case-sensitive path. Do not include credentials, a query string or a fragment in the endpoint. Nibbler adds the protocol's `service` and `scope` parameters itself. An invalid endpoint denies Bearer authentication instead of falling back. Basic challenges are still answered only at the registry itself.

The configured issuer can receive registry credentials. Treat this file as trusted input; do not use a config supplied by an untrusted build.

## Work arounds

For Docker Hub use "registry.hub.docker.com" as registry.
If using a _library_ image, remember to include "library" in the url.
If credentials for "registry.hub.docker.com" isn't found in docker config, Nibbler will fallback on "https://index.docker.io/v1/" as source for credentials.

Example login for Docker Hub:
```bash
nibbler login registry.hub.docker.com -u myusername -p mypassword
```
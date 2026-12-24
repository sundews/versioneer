# A Versioneer demo on Unraid

This sets up Versioneer and its PostgreSQL database as two containers on an Unraid server, and walks through a first
demo from a PC: an account, a prerelease numbered from git, and what a stable version needs. Optionally, it then makes
the server reachable from GitHub Actions for trusted publishing (no secrets in the workflow), which gives stable
versions.

It takes about 20 minutes. You need:
- Unraid 6.12 or later on an x86-64 machine (the image is built for `linux/amd64` and `linux/arm64`).
- A PC with the .NET 11 SDK and a checkout of this repository, to run `vnr`, the command-line client.
- Admin access to the GitHub repository `sundews/versioneer`, to publish the image once.

The examples call the Unraid server `tower`; use its name or IP address.

- [1. Publish the image](#1-publish-the-image)
- [2. Build vnr on the PC](#2-build-vnr-on-the-pc)
- [3. Prepare Unraid](#3-prepare-unraid)
- [4. Add the containers](#4-add-the-containers)
- [5. Try it](#5-try-it)
- [6. Optional: trusted publishing from GitHub Actions](#6-optional-trusted-publishing-from-github-actions)
- [Updating, backups and removing](#updating-backups-and-removing)
- [Troubleshooting](#troubleshooting)

## 1. Publish the image

The CI workflow pushes the server image to GitHub's container registry only when asked:

1. On GitHub, open the repository's **Actions** tab, pick the **CI** workflow, and press **Run workflow** on `main`
   with **Push the server image to GHCR** ticked.
2. When it has finished, the image is `ghcr.io/sundews/versioneer:main` (and `:sha-<commit>`).
3. A new package is private. For the demo, make it public: your GitHub profile → **Packages** → **versioneer** →
   **Package settings** → **Change visibility** → **Public**.

   To keep it private, log Unraid in to the registry in its terminal, with a personal access token that has
   `read:packages`. Unraid keeps `/root` in memory, so the login is gone after a reboot, and then **Check for
   Updates** fails. To keep it, copy it to the flash drive and restore it at boot:

   ```shell
   docker login ghcr.io -u <github-user>
   mkdir -p /boot/config/docker-auth && cp /root/.docker/config.json /boot/config/docker-auth/
   echo 'mkdir -p /root/.docker && cp /boot/config/docker-auth/config.json /root/.docker/' >> /boot/config/go
   ```

No GitHub access, or rather not publish? Build the image on any x86-64 machine with Docker and copy it over. Use a
file, not a pipe: Windows PowerShell 5.1 corrupts binary data piped between programs.

```shell
docker build -t versioneer:local .
docker save -o versioneer.tar versioneer:local
scp versioneer.tar root@tower:/tmp/
ssh root@tower "docker load -i /tmp/versioneer.tar && rm /tmp/versioneer.tar"
```

Then use `versioneer:local` as the repository in step 4.

## 2. Build vnr on the PC

`vnr` isn't on NuGet yet. Build it from the checkout:

```powershell
dotnet publish Source/Versioneer.Cli -c Release -r win-x64 -o artifacts/publish/vnr -p:PublishAot=false
```

`-p:PublishAot=false` skips Native AOT, which on Windows needs the Visual Studio C++ build tools. The CI workflow's
`vnr-packages-*` artifacts hold the dotnet tool packages too.

Work in a folder of its own, outside the checkout, so the keys you create never end up in a commit. So the examples
stay short:

```powershell
Set-Alias vnr "$PWD/artifacts/publish/vnr/vnr.exe"
New-Item -ItemType Directory -Force $HOME/versioneer-demo | Set-Location
$env:VERSIONEER_SERVER = 'http://tower:8080'
$admin = @('--key-id', 'admin', '--private-key', 'admin.pem')
```

Run the rest of the PC commands in that folder.

## 3. Prepare Unraid

Unraid removes Docker networks made on the command line when Docker restarts, unless you keep them: **Settings** →
**Docker** → stop Docker, switch to the **advanced view**, set **Preserve user defined networks** to **Yes**, and start
Docker again.

Then open a terminal on Unraid (the **>_** icon at the top right) and run:

```shell
# A Docker network of their own, so Versioneer reaches PostgreSQL by name and PostgreSQL publishes no port.
docker network create versioneer

# The keys go into a folder the Versioneer container reads as settings (one file per setting).
mkdir -p /mnt/user/appdata/versioneer/secrets
cd /mnt/user/appdata/versioneer/secrets
openssl ecparam -name prime256v1 -genkey -noout | openssl pkcs8 -topk8 -nocrypt -out Versioneer__Auth__SigningKey

# The templates, for the Docker tab.
for name in versioneer versioneer-postgres; do
  curl -fsSL -o /boot/config/plugins/dockerMan/templates-user/my-$name.xml \
    https://raw.githubusercontent.com/sundews/versioneer/main/Deployment/unraid/$name.xml \
    || { echo "Couldn't download $name.xml"; rm -f /boot/config/plugins/dockerMan/templates-user/my-$name.xml; }
done
```

If the downloads fail (a private repository, say), copy the templates from the checkout on the PC instead:
`scp Deployment/unraid/*.xml root@tower:/tmp/`, then on Unraid
`for f in /tmp/versioneer*.xml; do mv "$f" /boot/config/plugins/dockerMan/templates-user/my-$(basename "$f"); done`.

`Versioneer__Auth__SigningKey` is the private key that signs Versioneer's access tokens. It stays on the server.

The admin key is different: its private half stays on your PC and signs admin requests, and only its public half goes
to the server. On the PC, in the demo folder:

```powershell
vnr key generate --out admin
scp admin.pub root@tower:/mnt/user/appdata/versioneer/secrets/Versioneer__Admin__PublicKey
```

Back on Unraid, let the container's user (UID 1654) read the files (openssl writes the key readable by root only):

```shell
chmod 755 /mnt/user/appdata/versioneer/secrets
chmod 644 /mnt/user/appdata/versioneer/secrets/*
```

## 4. Add the containers

On the **Docker** tab:

1. **Add Container** → **Template**: `versioneer-postgres`. Set **Password** to a long random password (for example
   from `openssl rand -base64 24`), and **Apply**.
2. **Add Container** → **Template**: `versioneer`. Fill in:
   - **Repository**: `ghcr.io/sundews/versioneer:main`, or `versioneer:local` if you copied the image over.
   - **Connection string**: add the database password at the end:
     `Host=versioneer-postgres;Database=versioneer;Username=versioneer;Password=<the password>`.
   - **Public URL**: leave it empty for now. Without it, the server accepts requests at any address, which is what a
     LAN demo wants.
   - The **advanced** view has GitHub Actions already set up as a trusted issuer. That does nothing until a trust
     policy uses it. To turn it off, clear its three fields.
   - **Network type** is `versioneer` in both templates; if the dropdown doesn't offer it, the network is missing
     (step 3).

   **Apply**. Unraid pulls the image and starts the container. It waits for the database if that is still starting
   (up to a minute), and applies the database migrations on its first start.
3. Turn on **autostart** for both, with `versioneer-postgres` first: drag it above `versioneer` on the Docker tab. The
   template also restarts Versioneer if it stops because the database wasn't ready.

After half a minute, the container shows as **healthy** on the Docker tab. Its **WebUI** link opens
`http://tower:8080/v1/info`, which answers `{"name":"Versioneer","version":"0.1.0…"}`. The API is described at
`http://tower:8080/openapi/v1.json`. If the container isn't healthy, see [Troubleshooting](#troubleshooting).

## 5. Try it

Create an account, and list the accounts to see that the admin key works:

```powershell
vnr account create demo @admin
vnr account list @admin
```

Now be a CI job. It needs no key:

```powershell
git init -q demo; Set-Location demo; git commit -q --allow-empty -m first
vnr conclude --lease none -p nuget/Demo.Tool --stage feature --prerelease-format "u{DateTime}-{Stage}" --base 1.0
                                                            # 1.0.0-u20261220-…-feature: numbered from git, no server
vnr prepare -p nuget/Demo.Tool --stage production           # refused with 401: only a CI job's OIDC token takes a lease
git tag --list 'v.*'                                        # the released versions are the release tags (none yet)
Set-Location ..
```

What the demo shows: the versions live in the repository's release tags and pending markers (ADR 0024), so a
prerelease is numbered from git without the server. (`vnr` warns that it can't read the remote `origin`, which the demo
repository doesn't have, and uses the local tags.) A stable version needs the package's lease, which the server gives
only to a CI job's workload identity (its OIDC token), not to a key: section 6 sets that up. A re-run of the same CI run
gets the same version back. A repository with releases from before Versioneer brings them along as release tags that
match `tagPattern` (SPP's `v.X.Y.Z` tags do); there is nothing to import. With a `versioneer.yml` in a repository,
`vnr prepare` and `vnr conclude` find the package, the stages and the bump by themselves (see the
[README](../README.md#use-vnr-in-ci)).

## 6. Optional: trusted publishing from GitHub Actions

GitHub's runners can only reach the server over the internet, with https. On Unraid that usually means a reverse
proxy (Nginx Proxy Manager or SWAG from Community Applications, with a domain and a Let's Encrypt certificate) or a
tunnel (Cloudflare Tunnel, Tailscale Funnel). Expose only Versioneer's port 8080 through it.

Then, in the `versioneer` container's settings:
- **Public URL**: the https URL, e.g. `https://versioneer.example.com`. From now on, use that URL everywhere, from the
  LAN too: tokens and signed requests name it, and requests that name another address are refused.
- **Trusted proxy network** (advanced): the network the proxy connects from, e.g. `172.16.0.0/12` when the proxy is
  another container. Only needed if client addresses matter (rate limits per address).

On the PC, with `VERSIONEER_SERVER` set to the public URL, apply a trust policy for your repository
(`trust.yml`):

```yaml
account: demo
package: nuget/Demo*
policies:
  - name: github
    issuer: github
    match:
      repository: <your-user>/<your-repo>
      ref: refs/heads/main
    allow: [stable]
```

```powershell
vnr trust apply -f trust.yml @admin
```

`vnr` looks up the repository's and owner's GitHub IDs and pins them; for a private repository, set `GITHUB_TOKEN`
first. A workflow in that repository now gets stable versions without any secret; it pushes the pending marker and
the release tag with the checkout's token:

```yaml
on: push
permissions: { contents: write, id-token: write }
jobs:
  version:
    runs-on: ubuntu-latest
    env:
      VERSIONEER_SERVER: https://versioneer.example.com
    steps:
      - uses: actions/checkout@v4
        with: { fetch-depth: 0 }
      - uses: actions/setup-dotnet@v4
        with: { dotnet-version: 11.x }
      - name: Build vnr
        # Until vnr is published, build it from source.
        run: |
          git clone --depth 1 https://github.com/sundews/versioneer.git "$RUNNER_TEMP/versioneer"
          dotnet publish "$RUNNER_TEMP/versioneer/Source/Versioneer.Cli" -c Release -r linux-x64 -p:PublishAot=false -o "$RUNNER_TEMP/vnr"
      - name: Prepare
        id: prepare
        run: $RUNNER_TEMP/vnr/vnr prepare -p nuget/Demo.Tool --stage production -o ">|lease={Lease}{NL}" --output-file $GITHUB_OUTPUT
      - name: Version
        id: version
        run: >
          $RUNNER_TEMP/vnr/vnr conclude -p nuget/Demo.Tool --stage production --base 1.0
          --lease "${{ steps.prepare.outputs.lease }}" -o ">|version={Version}{NL}" --output-file $GITHUB_OUTPUT
      - name: Complete
        if: always()
        run: $RUNNER_TEMP/vnr/vnr complete --version "${{ steps.version.outputs.version }}" --publish-outcome "${{ job.status }}"
```

Run it twice from the **Actions** tab with **Re-run jobs**: the re-run gets the same version.

## Updating, backups and removing

- **Update**: after a new image is published, **Check for Updates** on the Docker tab, then **apply update**. The
  server applies new migrations when it starts. Back up first: migrations only go forward.
- **Backups**: the database holds everything. The Appdata Backup plugin can stop the containers and copy
  `/mnt/user/appdata/versioneer`, or dump the database while it runs:

  ```shell
  docker exec versioneer-postgres pg_dump -U versioneer -Fc versioneer > /mnt/user/backups/versioneer-$(date +%F).dump
  ```

  Keep the admin key (`admin.pem`) safe too; without it, nobody can manage the server.
- **Remove**: remove both containers on the Docker tab, then `docker network rm versioneer` and
  `rm -r /mnt/user/appdata/versioneer`.

More on configuration, upgrades and rotating the signing key: [self-hosting](self-hosting.md).

## Troubleshooting

| What you see | Why, and what to do |
|---|---|
| Pulling or updating the image fails with `unauthorized` or `denied` | The package is private, or Unraid forgot `docker login` at a reboot: make the package public, or log in again and keep the login (step 1). |
| The container stops at once; its log says `Access to the path '/run/secrets/…' is denied` | The container's user (UID 1654) can't read the secrets folder or a file in it: `chmod 755` the folder and `chmod 644` the files (step 3). |
| The log says `Set Versioneer:Auth:SigningKey` | The signing key file is missing or misnamed (it must be called `Versioneer__Auth__SigningKey`), or the **Secrets** path isn't the folder that holds it. |
| The log says `No password has been provided but the backend requires one`, or `password authentication failed` | The connection string has no password, or another one than the database's. PostgreSQL only reads its password when it creates the database; to start over, remove the `postgres` folder in appdata. |
| The log repeats `The database can't be reached yet`, then the container stops | Versioneer couldn't reach PostgreSQL for a minute: check that `versioneer-postgres` runs, that both containers are on the `versioneer` network, and that the host in the connection string is `versioneer-postgres`. |
| The container was healthy and turns unhealthy | `/health/ready` fails because the database stopped answering: check `versioneer-postgres`. |
| `vnr` says `The server refused the key 'admin'`, and mentions the audience | **Public URL** is set, but `vnr` uses another address: set `VERSIONEER_SERVER` to the public URL. |
| `vnr` says `Send an access token from /v1/auth/token` | No credentials. For an admin command, pass `@admin`, and define `$admin` (step 2) in the current PowerShell window. `vnr prepare` on a stable stage needs a CI job's OIDC token (step 6). |
| `vnr` says `LeaseRequiresWorkload` | `vnr prepare` signed in with a key, because `VERSIONEER_KEY_ID` and `VERSIONEER_PRIVATE_KEY` are set. They come before the job's OIDC token: remove them. |
| `vnr` says `This needs the admin key` | `vnr` signed in with something else than the admin key, e.g. a CI job's OIDC token. Pass `@admin`. |
| `vnr` says `The server refused the key 'admin': No admin key is configured` | `Versioneer__Admin__PublicKey` is missing from the secrets folder. If it refuses the key for another reason, the file holds another public key than `admin.pub`. |
| The console button on the Docker tab does nothing | The image has no shell, by design. Use the container's log, and `vnr`. |

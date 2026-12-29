# Working on DownloadServer

This library is the download server for charging stations and local controllers: it offers
files by HTTP GET and over SFTP, records who fetched what, and shows both in a web
interface, a JSON API and a command line. It is a kind of
[WWCP_Node](https://github.com/OpenChargingCloud/WWCP_Node). The program that starts it is
[DownloadServerCLI](https://github.com/OpenChargingCloud/DownloadServerCLI), which has this
repository as a submodule. Use English for code, comments, documentation and commit
messages.

## Find the right file

[README.md](README.md#the-source) lists what each source file is for. Beyond that:

| Area | Where |
| --- | --- |
| The `downloadServer` section of the configuration, and its defaults | `DownloadServer/DownloadServerSettings.cs`, `DownloadTLSConfiguration.cs` |
| Roles, and what each may do | `DownloadServer/DownloadServerAccess.cs` |
| Pages of the web interface | `DownloadServer/Frontend/src/pages/` |
| The stand-in server its tests ask | `DownloadServer/Frontend/test/downloadServer.ts` |
| Command line switches, `--help`, systemd units | DownloadServerCLI |
| Accounts, certificate store, SSH server, logging, and web interface parts imported as `@node/...` | WWCP_Node |
| HTTP, TLS, SSH, SFTP | [Hermod](https://github.com/Vanaheimr/Hermod) |

Fix a defect of WWCP_Node or Hermod there, not by working around it here.

## Rules to keep

**Files**

- The disk is what is offered. Keep no list of files that could say something else.
- Write a published file under a hidden name and move it into place once it is complete.
  Nobody may ever download half of a file.
- Send downloads from the disk as they are read. Never hold a whole file in memory, neither
  when it is published nor when it is fetched.
- Record every download, also one that was given up, with the bytes that were sent. Reading
  a file through `/content` of the JSON API is not a download and is not recorded.
- Area and file names come from outside. Check them as the existing code does, and never
  build a path from an unchecked name (`IsAreaName`, `IsFileName`).

**Access**

- Every route, command and SFTP operation asks for a permission on a resource, not for the
  name of a role: the configuration file may change what a role may do. The list of
  downloaders is the exception: it is the accounts in the `downloader` role.
- A `downloader` may download and nothing else. A `publisher` does not see who downloaded.
- The download port has a certificate of its own, never the web interface's. If TLS is
  asked for and there is no certificate, refuse the connection; do not fall back to plain
  HTTP.
- Downloads without credentials stay off unless the configuration turns them on.

**Scope**

- The server knows nothing about OCPP. A CSMS builds `SignedUpdateFirmware` from files it
  finds here. Uploads of logs and diagnostics belong to LogServerCLI.
- A setting that is missing means its default, and one that is wrong is refused with a
  sentence that names it. Existing configuration files and `downloads.jsonl` have to stay
  readable.
- Public members are used by DownloadServerCLI. If you rename one, change it there too.

## Build and test

You need the .NET 11 SDK and Node.js 22.18 or newer. The other repositories are referenced
by relative path and have to be checked out beside this one: Hermod, Styx, Norn, Urdr,
TOTP.NET, COSE.NET, MetrologicalCBOR.NET, WWCP_Node and WWCP_Core. In a checkout of
DownloadServerCLI they are its other submodules, at the commits that are tested together.

```sh
dotnet build DownloadServerTests/DownloadServerTests.csproj --configuration Release
dotnet test DownloadServerTests/DownloadServerTests.csproj --configuration Release --no-build
```

The build runs `npm ci` and `npm run build` itself and embeds the web interface.
`-p:SkipFrontendBuild=true` leaves that out and embeds what an earlier build left.

The web interface, in `DownloadServer/Frontend`:

```sh
npm run typecheck
npm run typecheck:test
npm test
```

- Run one test class with `--filter "FullyQualifiedName~DownloadPortMtlsTests"`.
- `DownloadServerConformance` runs WWCP_Node's conformance suite against a download server.
  If one of its tests fails, look first at what this node does differently.
- Tests listen on the loopback address, on ports of their own, and never need the Internet.
- This repository has no CI of its own. DownloadServerCLI builds and tests it, at the commit
  its submodule points to.
- Change `package.json` and `package-lock.json` together. TypeScript stays at 6.0.3.

## Style

Follow the code around you: block-scoped namespaces, `#region` sections, framework type
names (`String`, `Int32`, `Boolean`), aligned declarations, parameters in PascalCase, and
XML documentation on public members. New C# files start with the AGPL header of the
existing ones. A comment says why, not what.

## Prepare the change

- Check `git status` before editing, and keep changes you did not make.
- Add a test that fails without the change. For something that is refused, also test who is
  still let in.
- Update [README.md](README.md) when a setting, a route, a role or a default changes. The
  README of DownloadServerCLI describes them too.
- Do not commit or push unless you are asked to. Push here before DownloadServerCLI points
  to the new commit.
- Follow [SECURITY.md](SECURITY.md) for vulnerabilities. Ask before a commit reveals one
  that is not fixed yet.
- State which checks you ran and which you left out.

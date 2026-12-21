# NextIteration.SpectreConsole.Auth.Providers.GitHub

[![NuGet](https://img.shields.io/nuget/v/NextIteration.SpectreConsole.Auth.Providers.GitHub.svg)](https://www.nuget.org/packages/NextIteration.SpectreConsole.Auth.Providers.GitHub/)
[![Downloads](https://img.shields.io/nuget/dt/NextIteration.SpectreConsole.Auth.Providers.GitHub.svg)](https://www.nuget.org/packages/NextIteration.SpectreConsole.Auth.Providers.GitHub/)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](https://opensource.org/licenses/MIT)
[![.NET](https://img.shields.io/badge/.NET-10.0-purple.svg)](https://dotnet.microsoft.com/)
[![CI](https://github.com/StuartMeeks/NextIteration.SpectreConsole.Auth.Providers/actions/workflows/ci.yml/badge.svg)](https://github.com/StuartMeeks/NextIteration.SpectreConsole.Auth.Providers/actions/workflows/ci.yml)

GitHub credential provider for [**NextIteration.SpectreConsole.Auth**](https://www.nuget.org/packages/NextIteration.SpectreConsole.Auth).

Drops a ready-to-use `GitHubCredential`, `GitHubToken`, authentication service, a Spectre.Console `accounts add` collector that runs the OAuth **device flow** (the same flow `gh auth login` uses by default), and an `accounts list` display formatter into a CLI that already uses the core auth package.

---

## Install

```bash
dotnet add package NextIteration.SpectreConsole.Auth.Providers.GitHub
```

Requires the core package (`NextIteration.SpectreConsole.Auth`, major-capped range `[2.4.2,3.0.0)`) — NuGet pulls it in transitively. Core 1.x is not supported: core 2.0.0 added a `CancellationToken` to the interfaces these providers implement.

---

## Prerequisites

You need an **OAuth App** or a **GitHub App** with **device flow enabled** (a GitHub App gives you expiring tokens; see [Prefer expiring tokens](#prefer-expiring-tokens)):

1. Create an OAuth App under *GitHub → Settings → Developer settings → OAuth Apps* (or your org's settings).
2. Tick **Enable Device Flow** in the app's settings.
3. Note its **Client ID** — it's public (not a secret) and is what the collector prompts for.

No client secret is involved: the device flow authenticates the *user*, not the app's secret.

---

## Quick start

```csharp
using NextIteration.SpectreConsole.Auth;
using NextIteration.SpectreConsole.Auth.Providers.GitHub;

services.AddCredentialStore(opts =>
{
    opts.CredentialsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".my-cli", "credentials");
});

services.AddHttpClient();            // IHttpClientFactory is required
services.AddGitHubAuthProvider();

// ... then hook up the accounts branch in your Spectre.Console configurator
// (from the core package):
//
//   config.AddAccountsBranch();
```

From that point on:

```
my-cli accounts add        # prompts for GitHub (and any other registered providers)
my-cli accounts list       # shows the authenticated user, scopes, host, masked token
my-cli accounts select <id>
my-cli accounts delete <id>
```

Resolving a token in consumer code:

```csharp
public sealed class GitHubClient(GitHubAuthenticationService auth, IHttpClientFactory http)
{
    public async Task<string> GetRepositoriesAsync()
    {
        var token = await auth.AuthenticateAsync();
        using var client = http.CreateClient();
        client.BaseAddress = token.BaseUrl;
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token.AccessToken);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("my-cli/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return await client.GetStringAsync("user/repos");
    }
}
```

---

## The `accounts add` flow

The collector runs the OAuth device flow end to end:

1. **Prompts** for the GitHub host (default `github.com`), the OAuth App **client id**, and the requested **scopes** (default `repo read:org`).
2. **Requests a device code** — `POST {host}/login/device/code`.
3. **Shows you the user code and verification URL** (e.g. `https://github.com/login/device`). Open it in a browser and enter the code.
4. **Polls** `POST {host}/login/oauth/access_token` honouring the server `interval`, the `slow_down` back-off, and `authorization_pending`, until you authorise (or the code expires).
5. **Enriches** the credential — `GET {api}/user` confirms "authenticated as X" and records your login/name for the list display.

---

## What gets stored

Each `accounts add` run serialises a `GitHubCredential` into the encrypted keystore:

| Field                  | Source                | Notes                                                                            |
|------------------------|-----------------------|----------------------------------------------------------------------------------|
| `ClientId`             | prompt                | The OAuth App's public client id                                                 |
| `AccessToken`          | device flow           | The user access token                                                            |
| `RefreshToken`         | device flow           | Only present if the app issues **expiring** tokens; otherwise `null`               |
| `AccessTokenExpiresAt` | device flow           | Only present for expiring tokens; otherwise `null`                               |
| `Scopes`               | token response        | Space-delimited granted scopes, verbatim — empty if GitHub omits `scope`         |
| `WebBaseUrl`           | derived from host     | `https://github.com/` or `https://{host}/` for GitHub Enterprise Server          |
| `ApiBaseUrl`           | derived from host     | `https://api.github.com/` or `https://{host}/api/v3/` for Enterprise Server      |
| `Login` / `Name`       | `GET /user`           | The authenticated user's handle and display name                                |
| `Environment`          | derived from host     | `GitHubCom` / `Enterprise`                                                       |

`accounts list` shows the account (`login (name)`), the granted scopes, the API host, and the token masked as `xxxx...xxxx`.

---

## Authentication model

- **Classic OAuth App (non-expiring tokens).** The stored access token is used forever; `GitHubAuthenticationService.AuthenticateAsync()` is a straight pass-through. A revoked token surfaces as a `401` on first use.
- **App with expiring user tokens** (a GitHub App with token expiration on). The device flow also returns a refresh token and expiry. When the stored access token is expired (with a 30-second clock-skew buffer), the auth service refreshes it via `POST {host}/login/oauth/access_token` (`grant_type=refresh_token`) and **writes the new access token, its expiry and the rotated refresh token back to the store** before returning a fresh `GitHubToken`.

### Prefer expiring tokens

Expiring tokens come from a **GitHub App** rather than a classic OAuth App. Register a GitHub App, tick **Enable Device Flow**, and leave **User-to-server token expiration** on (*Developer settings → GitHub Apps → your app → Optional features*; it is on by default for new apps). Its client id works at the same prompt. A GitHub App takes its permissions from the app's settings, not from the scopes you enter, and the token response carries no scope, so `accounts list` shows `(none)` for scopes.

Access tokens then last eight hours and refresh tokens six months, so a token copied off the machine stops working on its own. That matters most when something else running as you, such as an AI coding agent or a compromised dependency, can read the credential store. See [Who can read your credentials](https://github.com/StuartMeeks/NextIteration.SpectreConsole.Auth#who-can-read-your-credentials) in the core package. Refreshing needs no client secret, because the tokens come from the device flow.

Before 2.5.0 the refreshed token was not saved. GitHub rotates the refresh token on every use, so the stored one was spent after the first refresh and the account had to be re-added at the next expiry. The write-back removes that, and expiring tokens now work until the refresh token itself lapses.

The write-back only happens through the parameterless `AuthenticateAsync()`, which knows which stored credential it read. `AuthenticateAsync(GitHubCredential)` refreshes a credential you pass in but never writes. The write-back is best effort, too:

- It only overwrites the credential the refresh started from. If another process refreshed first, or the selection moved to a different account, the newer data is kept.
- A store failure doesn't fail authentication. You still get the fresh token, and the next expiry may then need `accounts add` again.
- Two processes refreshing at the same moment both present the same refresh token, and GitHub accepts it only once. The loser gets *"GitHub token refresh was rejected"*; retrying picks up the token the winner stored.

---

## GitHub Enterprise Server

Enter your instance host (e.g. `ghe.example.com`) at the host prompt. The provider derives the web base (`https://ghe.example.com/`) and the REST API base (`https://ghe.example.com/api/v3/`) automatically, and labels the environment `Enterprise`.

---

## Named HttpClient

The collector and the refresh path resolve an `HttpClient` via `IHttpClientFactory.CreateClient("GitHub Credential Validator")`. Consumers who want to pre-configure it (proxies, retry handlers, custom user-agent) can:

```csharp
services.AddHttpClient(GitHubCredentialCollector.HttpClientName, c =>
{
    c.Timeout = TimeSpan.FromSeconds(30);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("my-cli/1.0");
});
```

The provider does not mutate `BaseAddress` or `DefaultRequestHeaders` on the client — every endpoint is passed as an absolute URI per request, and a `User-Agent` is set per request (GitHub rejects API calls without one).

---

## Supported platforms

Whatever the core package supports (currently Windows, macOS, Linux on .NET 8 and .NET 10).

---

## License

[MIT](../../LICENSE) © Stuart Meeks

using NextIteration.SpectreConsole.Auth.Persistence;
using NextIteration.SpectreConsole.Auth.Services;

using System.Net.Http.Headers;
using System.Text.Json;

namespace NextIteration.SpectreConsole.Auth.Providers.GitHub
{
    /// <summary>
    /// Projects the selected <see cref="GitHubCredential"/> into a
    /// <see cref="GitHubToken"/>. For a classic (non-expiring) OAuth App this is
    /// a straight pass-through of the stored token. For an app that issues
    /// expiring tokens, an expired access token is refreshed via
    /// <c>POST {WebBaseUrl}login/oauth/access_token</c> (<c>grant_type=refresh_token</c>)
    /// before the token is returned.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When the parameterless <see cref="AuthenticateAsync(CancellationToken)"/>
    /// refreshes the selected credential, it writes the new access token, its
    /// expiry and the <i>rotated</i> refresh token back to the store with
    /// <see cref="ICredentialManager.ReplaceCredentialAsync"/>. GitHub rotates
    /// the refresh token on every use, so without that write-back the stored
    /// one would be spent after the first refresh and the account would have to
    /// be re-added at the next expiry. With it, an app that issues
    /// expiring tokens keeps working until the refresh token itself lapses
    /// (six months by default).
    /// </para>
    /// <para>
    /// The write-back is best effort. It only replaces the credential the
    /// refresh started from (if another process changed the selection or
    /// refreshed it first, the newer data is left alone), and a store failure
    /// does not fail authentication: the freshly issued token is still
    /// returned. <see cref="AuthenticateAsync(GitHubCredential, CancellationToken)"/>
    /// never writes, because a credential passed in by the caller has no known
    /// place in the store.
    /// </para>
    /// <para>
    /// Consumers must register <c>IHttpClientFactory</c> (<c>services.AddHttpClient()</c>).
    /// </para>
    /// </remarks>
    public sealed class GitHubAuthenticationService : IAuthenticationService<GitHubCredential, GitHubToken>
    {
        /// <summary>
        /// Named HttpClient identity used for the refresh call. Shares the
        /// collector's name so a single <c>AddHttpClient</c> configuration
        /// covers both.
        /// </summary>
        public const string HttpClientName = GitHubCredentialCollector.HttpClientName;

        private const string RefreshGrantType = "refresh_token";

        private static readonly JsonSerializerOptions JsonOptions
            = new() { PropertyNameCaseInsensitive = true };

        private readonly ICredentialManager _credentialManager;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly Func<DateTimeOffset> _now;

        /// <summary>DI constructor.</summary>
        public GitHubAuthenticationService(
            ICredentialManager credentialManager,
            IHttpClientFactory httpClientFactory)
            : this(credentialManager, httpClientFactory, static () => DateTimeOffset.UtcNow)
        {
        }

        /// <summary>Test seam: lets the refresh path compute expiry against an injected clock.</summary>
        internal GitHubAuthenticationService(
            ICredentialManager credentialManager,
            IHttpClientFactory httpClientFactory,
            Func<DateTimeOffset> now)
        {
            ArgumentNullException.ThrowIfNull(credentialManager);
            ArgumentNullException.ThrowIfNull(httpClientFactory);
            ArgumentNullException.ThrowIfNull(now);

            _credentialManager = credentialManager;
            _httpClientFactory = httpClientFactory;
            _now = now;
        }

        /// <inheritdoc />
        public async Task<GitHubToken> AuthenticateAsync(CancellationToken cancellationToken = default)
        {
            var credentialJson = await _credentialManager
                .GetSelectedCredentialAsync(GitHubCredential.ProviderName, cancellationToken)
                .ConfigureAwait(false);

            if (string.IsNullOrEmpty(credentialJson))
            {
                throw new InvalidOperationException($"No {GitHubCredential.ProviderName} credential selected.");
            }

            var credential = DeserializeOrThrow<GitHubCredential>(
                credentialJson,
                GitHubCredential.JsonOptions,
                $"Failed to deserialize the stored {GitHubCredential.ProviderName} credential. It may have been written by an incompatible version — delete it and re-run `accounts add`.");

            ValidateCredential(credential);

            if (!NeedsRefresh(credential))
            {
                return PassThrough(credential);
            }

            var (token, refreshed) = await RefreshAsync(credential, cancellationToken).ConfigureAwait(false);
            await TryPersistRefreshAsync(credential.RefreshToken!, refreshed, cancellationToken).ConfigureAwait(false);
            return token;
        }

        /// <inheritdoc />
        public async Task<GitHubToken> AuthenticateAsync(GitHubCredential credential, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(credential);
            ValidateCredential(credential);

            if (!NeedsRefresh(credential))
            {
                return PassThrough(credential);
            }

            var (token, _) = await RefreshAsync(credential, cancellationToken).ConfigureAwait(false);
            return token;
        }

        /// <summary>
        /// Refresh only when the token is expired AND there is a refresh token
        /// to do it with; otherwise the stored token is passed straight through.
        /// </summary>
        private bool NeedsRefresh(GitHubCredential credential)
            => credential.AccessTokenExpiresAt is { } expiry
                && _now() >= expiry - GitHubToken.ExpiryClockSkew
                && !string.IsNullOrEmpty(credential.RefreshToken);

        private static GitHubToken PassThrough(GitHubCredential credential) => new()
        {
            AccessToken = credential.AccessToken,
            BaseUrl = credential.ApiBaseUrl,
            ExpiresAt = credential.AccessTokenExpiresAt,
        };

        /// <inheritdoc />
        public Task<bool> ValidateTokenAsync(GitHubToken token, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(token);
            return Task.FromResult(!token.IsExpired);
        }

        private async Task<(GitHubToken Token, GitHubCredential Refreshed)> RefreshAsync(
            GitHubCredential credential, CancellationToken cancellationToken)
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);

            using var request = new HttpRequestMessage(
                HttpMethod.Post, new Uri(EnsureTrailingSlash(credential.WebBaseUrl), "login/oauth/access_token"))
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = credential.ClientId,
                    ["refresh_token"] = credential.RefreshToken!,
                    ["grant_type"] = RefreshGrantType,
                }),
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd(GitHubCredentialCollector.UserAgent);

            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"GitHub token refresh failed: {(int)response.StatusCode} {response.StatusCode}. Body: {GitHubCredentialCollector.SanitiseErrorBody(body, credential.RefreshToken!)}");
            }

            var dto = DeserializeOrThrow<GitHubAccessTokenDto>(
                body,
                JsonOptions,
                "GitHub token refresh returned a success status with a body that did not deserialize.");

            if (!string.IsNullOrEmpty(dto.Error) || string.IsNullOrEmpty(dto.AccessToken))
            {
                throw new InvalidOperationException(
                    $"GitHub token refresh was rejected: {dto.Error ?? "no access token returned"}. The refresh token may be expired — run `accounts add` again.");
            }

            DateTimeOffset? expiresAt = dto.ExpiresIn is { } seconds
                ? _now() + TimeSpan.FromSeconds(seconds)
                : null;

            var token = new GitHubToken
            {
                AccessToken = dto.AccessToken!,
                BaseUrl = credential.ApiBaseUrl,
                ExpiresAt = expiresAt,
            };

            // Everything that identifies the account carries over; only the
            // token material changes. A response that omits refresh_token or
            // scope keeps the stored value rather than erasing it.
            var refreshed = new GitHubCredential
            {
                ClientId = credential.ClientId,
                AccessToken = dto.AccessToken!,
                RefreshToken = string.IsNullOrEmpty(dto.RefreshToken) ? credential.RefreshToken : dto.RefreshToken,
                AccessTokenExpiresAt = expiresAt,
                Scopes = dto.Scope ?? credential.Scopes,
                WebBaseUrl = credential.WebBaseUrl,
                ApiBaseUrl = credential.ApiBaseUrl,
                Login = credential.Login,
                Name = credential.Name,
                Environment = credential.Environment,
            };

            return (token, refreshed);
        }

        /// <summary>
        /// Writes a refreshed credential back over the selected one, provided
        /// the selected one still holds the refresh token this refresh spent.
        /// </summary>
        /// <remarks>
        /// The check closes the gap between reading the selected credential and
        /// writing it back: if the selection moved to another account, or a
        /// concurrent process refreshed and stored first, the stored refresh
        /// token no longer matches and the newer data is kept. Store failures
        /// are swallowed because the caller already holds a valid access token;
        /// failing now would throw that away and leave the store no better off.
        /// Cancellation still propagates.
        /// </remarks>
        private async Task TryPersistRefreshAsync(
            string spentRefreshToken, GitHubCredential refreshed, CancellationToken cancellationToken)
        {
            try
            {
                var summaries = await _credentialManager
                    .ListCredentialsAsync(GitHubCredential.ProviderName, cancellationToken)
                    .ConfigureAwait(false);
                var selected = summaries.FirstOrDefault(s => s.IsSelected);
                if (selected is null)
                {
                    return;
                }

                var currentJson = await _credentialManager
                    .GetCredentialByIdAsync(GitHubCredential.ProviderName, selected.AccountId, cancellationToken)
                    .ConfigureAwait(false);
                if (currentJson is null)
                {
                    return;
                }

                var current = JsonSerializer.Deserialize<GitHubCredential>(currentJson, GitHubCredential.JsonOptions);
                if (!string.Equals(current?.RefreshToken, spentRefreshToken, StringComparison.Ordinal))
                {
                    return;
                }

                _ = await _credentialManager
                    .ReplaceCredentialAsync(
                        selected.AccountId,
                        JsonSerializer.Serialize(refreshed, GitHubCredential.JsonOptions),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // Store backend failure (unreadable payload, keychain or keyring error).
            }
            catch (JsonException)
            {
                // The stored payload changed shape underneath us; leave it alone.
            }
            catch (IOException)
            {
                // File backend could not write.
            }
            catch (UnauthorizedAccessException)
            {
                // File backend was denied access.
            }
        }

        /// <summary>
        /// Guards against stored credentials whose required fields are
        /// present-but-empty (e.g. a hand-edited keystore) and against a
        /// downgraded API URL. Belt-and-braces: surfaces a clear message rather
        /// than shipping an empty bearer token over a cleartext channel.
        /// </summary>
        private static void ValidateCredential(GitHubCredential credential)
        {
            RequireNonWhitespace(credential.AccessToken, nameof(GitHubCredential.AccessToken));
            RequireNonWhitespace(credential.Environment, nameof(GitHubCredential.Environment));
            RequireSecureUrl(credential.ApiBaseUrl, nameof(GitHubCredential.ApiBaseUrl));
            RequireSecureUrl(credential.WebBaseUrl, nameof(GitHubCredential.WebBaseUrl));

            static void RequireNonWhitespace(string value, string fieldName)
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    throw new ArgumentException(
                        $"{fieldName} is required and must not be whitespace.",
                        fieldName);
                }
            }

            static void RequireSecureUrl(Uri url, string fieldName)
            {
                if (url.Scheme == Uri.UriSchemeHttps)
                {
                    return;
                }

                if (url.Scheme == Uri.UriSchemeHttp && url.IsLoopback)
                {
                    return;
                }

                throw new ArgumentException(
                    $"{fieldName} must use https (http is only accepted for loopback addresses).",
                    fieldName);
            }
        }
        /// <summary>
        /// Deserializes <paramref name="json"/>, turning both a literal
        /// <c>null</c> body and a <see cref="JsonException"/> into the same
        /// <see cref="InvalidOperationException"/>.
        /// </summary>
        /// <remarks>
        /// The bare <c>?? throw</c> this replaces only fired for a body that is
        /// the literal <c>null</c>. Anything merely malformed — an HTML captive
        /// portal interstitial, a truncated response, a payload missing a
        /// required member — escaped as a raw <see cref="JsonException"/> whose
        /// message names a System.Text.Json path and nothing the user can act
        /// on. The original exception is preserved as the inner exception.
        /// </remarks>
        private static TValue DeserializeOrThrow<TValue>(
            string json, JsonSerializerOptions? options, string failureMessage)
        {
            TValue? value;

            try
            {
                value = JsonSerializer.Deserialize<TValue>(json, options);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException(failureMessage, ex);
            }

            return value ?? throw new InvalidOperationException(failureMessage);
        }

        /// <summary>
        /// Returns <paramref name="baseUrl"/> guaranteed to end in <c>/</c>.
        /// </summary>
        /// <remarks>
        /// <see cref="Uri"/>'s relative-resolution rules replace the base's last
        /// path segment unless the base ends in a slash, so
        /// <c>https://gw.corp/adobe-ims</c> combined with <c>ims/token/v3</c>
        /// silently yields <c>https://gw.corp/ims/token/v3</c> — the gateway
        /// prefix is dropped and the request fails somewhere the user cannot
        /// see, with an error that points at their credentials rather than at
        /// the mangled URL. Normalising at the point of combination also fixes
        /// credentials already stored without the trailing slash.
        /// </remarks>
        internal static Uri EnsureTrailingSlash(Uri baseUrl)
        {
            if (baseUrl.AbsolutePath.EndsWith('/'))
            {
                return baseUrl;
            }

            return new UriBuilder(baseUrl) { Path = baseUrl.AbsolutePath + "/" }.Uri;
        }

    }
}

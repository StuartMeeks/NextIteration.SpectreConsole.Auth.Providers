using Spectre.Console;

using NextIteration.SpectreConsole.Auth.Commands;

using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace NextIteration.SpectreConsole.Auth.Providers.SoftwareOne
{
    /// <summary>
    /// Interactive collector for SoftwareOne credentials. Prompts for the
    /// API token (hidden), base URL, environment, and actor, then validates
    /// the token against the SoftwareOne Marketplace API to confirm it
    /// resolves to exactly one token record and to enrich the credential
    /// with the token's SoftwareOne-side metadata (token id/name +
    /// account id/name/type).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Marketplace API tokens have the shape <c>idt:TKN-xxxx-xxxx:secret</c>.
    /// The validation step takes the token id from the middle segment and
    /// performs an authenticated
    /// <c>GET {BaseUrl}/v1/accounts/api-tokens/{TKN-id}</c> call. If the
    /// token is not in that shape, or the lookup fails (network error,
    /// non-success status, a record for a different id, or a malformed
    /// response) the collector throws and the credential is <b>not</b> stored — failing fast keeps the keystore
    /// free of half-valid credentials that would 401 on first use anyway.
    /// </para>
    /// <para>
    /// Consumers must register <c>IHttpClientFactory</c> in DI
    /// (<c>services.AddHttpClient()</c>) — the collector's constructor
    /// depends on it. Registered automatically by
    /// <see cref="ServiceCollectionExtensions.AddSoftwareOneAuthProvider"/>.
    /// </para>
    /// </remarks>
    public sealed class SoftwareOneCredentialCollector : ICredentialCollector
    {
        /// <summary>
        /// Named HttpClient identity used by the collector for the
        /// validation lookup. Consumers wishing to pre-configure the
        /// client (proxy, retry handler, user-agent) can call
        /// <c>services.AddHttpClient(SoftwareOneCredentialCollector.HttpClientName, …)</c>.
        /// </summary>
        public const string HttpClientName = "SoftwareOne Credential Validator";

        private const string DefaultBaseUrl = "https://api.platform.softwareone.com/public/";

        // The literal prefix of every Marketplace API token
        // (idt:TKN-xxxx-xxxx:secret).
        private const string TokenPrefix = "idt:";

        // Cached composite format avoids re-parsing the format string on
        // every lookup (CA1863).
        private static readonly CompositeFormat TokenLookupPathFormat
            = CompositeFormat.Parse("v1/accounts/api-tokens/{0}");

        // Cached options for the lookup response — shared across calls
        // (CA1869).
        private static readonly JsonSerializerOptions TokenLookupJsonOptions
            = new() { PropertyNameCaseInsensitive = true };

        // Hard cap on the response-body slice we surface in exceptions.
        // Big enough to keep useful "invalid_token"-style payloads, small
        // enough that an upstream proxy echoing the full request can't bloat
        // logs or sneak a credential past our redaction.
        internal const int ErrorBodyMaxChars = 512;

        private readonly IHttpClientFactory _httpClientFactory;

        /// <summary>DI constructor.</summary>
        public SoftwareOneCredentialCollector(IHttpClientFactory httpClientFactory)
        {
            ArgumentNullException.ThrowIfNull(httpClientFactory);
            _httpClientFactory = httpClientFactory;
        }

        /// <inheritdoc />
        public string ProviderName => SoftwareOneCredential.ProviderName;

        /// <inheritdoc />
        public async Task<(string credentialData, string environment)> CollectAsync(CancellationToken cancellationToken = default)
        {
            var apiToken = await AnsiConsole.PromptAsync(
                new TextPrompt<string>("Enter API Token:")
                    .Secret()
                    .Validate(ValidateApiToken), cancellationToken).ConfigureAwait(false);

            var baseUrlInput = await AnsiConsole.PromptAsync(
                new TextPrompt<string>("Enter Base URL:")
                    .DefaultValue(DefaultBaseUrl)
                    .Validate(ValidateSecureBaseUrl), cancellationToken).ConfigureAwait(false);

            var environment = await AnsiConsole.PromptAsync(
                new SelectionPrompt<string>()
                    .Title("Select environment:")
                    .AddChoices(SoftwareOneCredential.SupportedEnvironments), cancellationToken).ConfigureAwait(false);

            var actor = await AnsiConsole.PromptAsync(
                new SelectionPrompt<string>()
                    .Title("Select actor:")
                    .AddChoices(SoftwareOneCredential.SupportedActors), cancellationToken).ConfigureAwait(false);

            var baseUrl = new Uri(baseUrlInput, UriKind.Absolute);

            // Validate the token against the SoftwareOne Marketplace API.
            // Failures throw; the caller never reaches the serialise step
            // and the credential is never stored.
            var tokenDto = await LookupTokenAsync(baseUrl, apiToken, cancellationToken).ConfigureAwait(false);

            var credential = new SoftwareOneCredential
            {
                ApiToken = apiToken,
                BaseUrl = baseUrl,
                Environment = environment,
                Actor = actor,
                TokenId = tokenDto.Id,
                TokenName = tokenDto.Name,
                AccountId = tokenDto.Account.Id,
                AccountName = tokenDto.Account.Name,
                AccountType = tokenDto.Account.Type,
            };

            return (JsonSerializer.Serialize(credential, SoftwareOneCredential.JsonOptions), credential.Environment);
        }

        /// <summary>
        /// Calls the Marketplace API to resolve the supplied token to its
        /// record. Returns the <see cref="SoftwareOneTokenDto"/> on success;
        /// throws <see cref="InvalidOperationException"/> on any failure mode
        /// (token not in the <c>idt:TKN-…:…</c> shape, HTTP error, a record
        /// for a different token id, malformed response).
        /// </summary>
        /// <remarks>
        /// This used to search with <c>GET v1/accounts/api-tokens?eq(token,'…')</c>.
        /// The Marketplace API no longer allows filtering on <c>token</c> and
        /// answers that with <c>400</c> ("Invalid property path"), so the token
        /// is now resolved by the id it carries. That also keeps the secret out
        /// of the request URL: only the token id is in the path.
        /// </remarks>
        internal async Task<SoftwareOneTokenDto> LookupTokenAsync(Uri baseUrl, string apiToken, CancellationToken cancellationToken = default)
        {
            if (!TryGetTokenId(apiToken, out var tokenId))
            {
                throw new InvalidOperationException(
                    "The SoftwareOne API token is not in the expected format (idt:TKN-xxxx-xxxx:secret). Copy the full token value from the Marketplace portal.");
            }

            var client = _httpClientFactory.CreateClient(HttpClientName);

            var requestUri = new Uri(EnsureTrailingSlash(baseUrl), string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                TokenLookupPathFormat,
                Uri.EscapeDataString(tokenId)));

            // ^ string.Format signature that takes CompositeFormat keeps
            //   CA1863 satisfied — unlike the plain string-format overload.

            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                // Sanitise before surfacing: a misbehaving upstream proxy can
                // echo the request — including the Authorization header that
                // carries the token — back into an error page. Redact the
                // literal token and cap the slice we keep so neither logs
                // nor exception aggregators receive credential material.
                var safeBody = SanitiseErrorBody(responseBody, apiToken);
                throw new InvalidOperationException(
                    $"SoftwareOne token lookup failed: {(int)response.StatusCode} {response.StatusCode}. Body: {safeBody}");
            }

            var match = DeserializeOrThrow<SoftwareOneTokenDto>(
                responseBody,
                TokenLookupJsonOptions,
                "SoftwareOne token lookup returned a success status with a body that did not deserialize to an API token record.");

            // `required` is satisfied by a property being *present* in the JSON,
            // not by its value being non-null, and RespectNullableAnnotations is
            // not enabled — so a record whose account object is JSON null would
            // reach the collector and throw a NullReferenceException on
            // tokenDto.Account.Id, mid-way through building the credential.
            if (match.Id is null || match.Name is null || match.Account is null)
            {
                throw new InvalidOperationException(
                    "SoftwareOne token lookup returned a 200 response whose token record was incomplete.");
            }

            // A gateway or mock that answers every path with the same record
            // would otherwise enrich the credential with another token's
            // metadata.
            if (!string.Equals(match.Id, tokenId, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"SoftwareOne token lookup for {tokenId} returned the record for {match.Id}. The Marketplace API response does not match the token; aborting rather than guessing.");
            }

            return match;
        }

        /// <summary>
        /// Extracts the token id from a Marketplace API token of the shape
        /// <c>idt:TKN-xxxx-xxxx:secret</c>. Returns <see langword="false"/>
        /// when the value is not in that shape.
        /// </summary>
        internal static bool TryGetTokenId(string? apiToken, out string tokenId)
        {
            tokenId = string.Empty;

            if (string.IsNullOrWhiteSpace(apiToken)
                || !apiToken.StartsWith(TokenPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var rest = apiToken.AsSpan(TokenPrefix.Length);
            var separator = rest.IndexOf(':');

            // Need a non-empty id and a non-empty secret after it.
            if (separator <= 0 || separator == rest.Length - 1)
            {
                return false;
            }

            var id = rest[..separator];

            foreach (var c in id)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c != '-')
                {
                    return false;
                }
            }

            tokenId = id.ToString();
            return true;
        }

        /// <summary>
        /// Prompt validator for the API token: rejects empty input and values
        /// that are not in the <c>idt:TKN-xxxx-xxxx:secret</c> shape, so a
        /// truncated paste is caught at the prompt rather than after the
        /// remaining questions.
        /// </summary>
        internal static ValidationResult ValidateApiToken(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return ValidationResult.Error("API token cannot be empty");
            }

            return TryGetTokenId(value, out _)
                ? ValidationResult.Success()
                : ValidationResult.Error("API token must be in the form idt:TKN-xxxx-xxxx:secret");
        }

        /// <summary>
        /// Accept the URL only if it's an absolute https URI, or an
        /// http loopback (so devs can point the collector at a local
        /// mock or proxy without compromising the token over the wire
        /// in real deployments).
        /// </summary>
        internal static ValidationResult ValidateSecureBaseUrl(string value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var parsed))
            {
                return ValidationResult.Error("Must be a valid absolute http(s) URL");
            }

            if (parsed.Scheme == Uri.UriSchemeHttps)
            {
                return ValidationResult.Success();
            }

            if (parsed.Scheme == Uri.UriSchemeHttp && parsed.IsLoopback)
            {
                return ValidationResult.Success();
            }

            return ValidationResult.Error(
                "Must use https. http is only accepted for loopback addresses (the SoftwareOne API token is sent with every request and must not traverse the network in cleartext).");
        }

        /// <summary>
        /// Strip the token value from the response body and truncate to
        /// <see cref="ErrorBodyMaxChars"/>. The token is what we're trying to
        /// prevent from leaking into logs; the truncation bounds size for
        /// everything else (memory pressure, noise in aggregators).
        /// </summary>
        /// <remarks>
        /// Both the raw value <em>and</em> its percent-encoded form are
        /// redacted. The threat this guards — an upstream proxy echoing the
        /// request URL — carries the token as
        /// <c>Uri.EscapeDataString(apiToken)</c>, so redacting only the literal
        /// missed the exact case it was written for: a token containing any of
        /// <c>: + / =</c> (all of which appear in real Marketplace tokens, e.g.
        /// the <c>idt:</c> prefix) survived redaction intact.
        /// </remarks>
        internal static string SanitiseErrorBody(string body, string apiToken)
        {
            if (string.IsNullOrEmpty(body))
            {
                return body;
            }

            var redacted = body;

            if (!string.IsNullOrEmpty(apiToken))
            {
                var encoded = Uri.EscapeDataString(apiToken);

                // Encoded form first: EscapeDataString only ever expands, so it
                // is the longer of the two and must not be left partially
                // rewritten by a raw-token match inside it. When the token needs
                // no escaping the two are equal and the second pass is a no-op.
                redacted = redacted.Replace(encoded, "<redacted>", StringComparison.Ordinal);
                redacted = redacted.Replace(apiToken, "<redacted>", StringComparison.Ordinal);
            }

            if (redacted.Length <= ErrorBodyMaxChars)
            {
                return redacted;
            }

            return string.Concat(redacted.AsSpan(0, ErrorBodyMaxChars), "… [truncated]");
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

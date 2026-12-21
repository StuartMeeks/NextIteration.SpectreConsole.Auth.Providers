using System.Net;

using Xunit;

namespace NextIteration.SpectreConsole.Auth.Providers.SoftwareOne.Tests
{
    /// <summary>
    /// Tests for <see cref="SoftwareOneCredentialCollector.LookupTokenAsync"/>,
    /// the Marketplace API validation call that's run at the end of
    /// <c>CollectAsync</c>. The interactive prompt flow itself is not unit
    /// tested (would need a Spectre test console harness); this exercise the
    /// HTTP path directly using a stub <see cref="IHttpClientFactory"/>.
    /// </summary>
    public sealed class SoftwareOneCredentialCollectorLookupTests
    {
        private static readonly Uri BaseUrl = new("https://api.softwareone.com/");

        // Marketplace tokens are idt:<token id>:<secret>; the lookup resolves
        // the token by the id it carries.
        private const string ApiToken = "idt:TKN-4134-7330:AbC+dEf/123=";

        private const string TokenRecordJson = """
            {
              "id": "TKN-4134-7330",
              "revision": 2,
              "name": "prod-deploy",
              "status": "Active",
              "account": { "id": "ACC-777", "name": "Contoso GmbH", "type": "Vendor", "status": "Active" }
            }
            """;

        [Fact]
        public async Task LookupTokenAsync_ReturnsTokenDto()
        {
            var http = StubHttpClientFactory.ReturningJson(TokenRecordJson);
            var collector = new SoftwareOneCredentialCollector(http);

            var token = await collector.LookupTokenAsync(BaseUrl, ApiToken);

            Assert.Equal("TKN-4134-7330", token.Id);
            Assert.Equal("prod-deploy", token.Name);
            Assert.Equal("ACC-777", token.Account.Id);
            Assert.Equal("Contoso GmbH", token.Account.Name);
            Assert.Equal("Vendor", token.Account.Type);
        }

        [Fact]
        public async Task LookupTokenAsync_SendsBearerAuthAndGetsTheTokenById()
        {
            var http = StubHttpClientFactory.ReturningJson(TokenRecordJson);
            var collector = new SoftwareOneCredentialCollector(http);

            await collector.LookupTokenAsync(BaseUrl, ApiToken);

            Assert.NotNull(http.LastRequest);
            Assert.Equal(HttpMethod.Get, http.LastRequest!.Method);
            Assert.Equal("Bearer", http.LastRequest.Headers.Authorization?.Scheme);
            Assert.Equal(ApiToken, http.LastRequest.Headers.Authorization?.Parameter);
            Assert.Equal(
                "https://api.softwareone.com/v1/accounts/api-tokens/TKN-4134-7330",
                http.LastRequest.RequestUri?.AbsoluteUri);
        }

        [Fact]
        public async Task LookupTokenAsync_NeverPutsTheSecretInTheRequestUrl()
        {
            // The old eq(token,'…') search carried the whole token in the query
            // string, where proxies and access logs see it. The id lookup must
            // carry only the token id.
            var http = StubHttpClientFactory.ReturningJson(TokenRecordJson);
            var collector = new SoftwareOneCredentialCollector(http);

            await collector.LookupTokenAsync(BaseUrl, ApiToken);

            var uri = http.LastRequest!.RequestUri!.AbsoluteUri;
            Assert.DoesNotContain("AbC", uri, StringComparison.Ordinal);
            Assert.DoesNotContain(Uri.EscapeDataString("AbC+dEf/123="), uri, StringComparison.Ordinal);
            Assert.Empty(http.LastRequest.RequestUri.Query);
        }

        [Theory]
        [InlineData("abc-123")]
        [InlineData("TKN-4134-7330")]
        [InlineData("idt:")]
        [InlineData("idt:TKN-4134-7330")]
        [InlineData("idt:TKN-4134-7330:")]
        [InlineData("idt::secret")]
        [InlineData("idt:TKN/../x:secret")]
        public async Task LookupTokenAsync_TokenNotInMarketplaceShape_ThrowsWithoutCallingTheApi(string apiToken)
        {
            var http = StubHttpClientFactory.ReturningJson(TokenRecordJson);
            var collector = new SoftwareOneCredentialCollector(http);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => collector.LookupTokenAsync(BaseUrl, apiToken));

            Assert.Contains("idt:TKN-xxxx-xxxx:secret", ex.Message, StringComparison.Ordinal);
            Assert.Null(http.LastRequest);
        }

        [Fact]
        public async Task LookupTokenAsync_RecordForADifferentToken_Throws()
        {
            var http = StubHttpClientFactory.ReturningJson("""
            { "id": "TKN-0000-0000", "name": "n", "account": { "id": "A", "name": "a", "type": "Vendor" } }
            """);
            var collector = new SoftwareOneCredentialCollector(http);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => collector.LookupTokenAsync(BaseUrl, ApiToken));

            Assert.Contains("TKN-0000-0000", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task LookupTokenAsync_When200RecordHasNullAccount_ThrowsInsteadOfNullReference()
        {
            var http = StubHttpClientFactory.ReturningJson(
                """{ "id": "TKN-4134-7330", "name": "n", "account": null }""");
            var collector = new SoftwareOneCredentialCollector(http);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => collector.LookupTokenAsync(BaseUrl, ApiToken));

            Assert.Contains("incomplete", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task LookupTokenAsync_When200BodyIsJsonNull_Throws()
        {
            var http = StubHttpClientFactory.ReturningJson("null");
            var collector = new SoftwareOneCredentialCollector(http);

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => collector.LookupTokenAsync(BaseUrl, ApiToken));
        }

        [Theory]
        [InlineData("idt:TKN-4134-7330:secret", "TKN-4134-7330")]
        // The secret may itself contain ':'; only the first separator after
        // the id matters.
        [InlineData("idt:TKN-1:se:cr:et", "TKN-1")]
        [InlineData("IDT:TKN-1:secret", "TKN-1")]
        public void TryGetTokenId_ExtractsTheIdSegment(string apiToken, string expected)
        {
            Assert.True(SoftwareOneCredentialCollector.TryGetTokenId(apiToken, out var id));
            Assert.Equal(expected, id);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("abc-123")]
        public void ValidateApiToken_RejectsValuesNotInMarketplaceShape(string value)
            => Assert.False(SoftwareOneCredentialCollector.ValidateApiToken(value).Successful);

        [Fact]
        public void ValidateApiToken_AcceptsAMarketplaceToken()
            => Assert.True(SoftwareOneCredentialCollector.ValidateApiToken(ApiToken).Successful);

        [Theory]
        [InlineData("https://api.softwareone.com/", "https://api.softwareone.com/v1/accounts/api-tokens/TKN-4134-7330")]
        [InlineData("https://api.softwareone.com", "https://api.softwareone.com/v1/accounts/api-tokens/TKN-4134-7330")]
        // Without normalisation a path-based base URL lost its prefix. The
        // Marketplace public API is itself path-based (…/public).
        [InlineData("https://api.platform.softwareone.com/public", "https://api.platform.softwareone.com/public/v1/accounts/api-tokens/TKN-4134-7330")]
        [InlineData("https://gateway.corp.example/softwareone/", "https://gateway.corp.example/softwareone/v1/accounts/api-tokens/TKN-4134-7330")]
        public async Task LookupTokenAsync_PreservesThePathOfAPathBasedBaseUrl(string baseUrl, string expectedUri)
        {
            var http = StubHttpClientFactory.ReturningJson(TokenRecordJson);
            var collector = new SoftwareOneCredentialCollector(http);

            await collector.LookupTokenAsync(new Uri(baseUrl, UriKind.Absolute), ApiToken);

            Assert.Equal(expectedUri, http.LastRequest!.RequestUri!.AbsoluteUri);
        }

        [Fact]
        public async Task LookupTokenAsync_HttpError_Throws_WithBodyInMessage()
        {
            var http = StubHttpClientFactory.ReturningJson(
                """{ "error": "unauthorized" }""",
                HttpStatusCode.Unauthorized);
            var collector = new SoftwareOneCredentialCollector(http);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => collector.LookupTokenAsync(BaseUrl, ApiToken));

            Assert.Contains("Unauthorized", ex.Message, StringComparison.Ordinal);
            Assert.Contains("unauthorized", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task LookupTokenAsync_HttpError_RedactsTokenFromBody()
        {
            // Simulate a misbehaving upstream proxy that echoes the request
            // (Authorization header included) back into the error body. The collector must redact the token before it lands in
            // the exception message — otherwise the credential leaks via logs.
            const string tokenValue = "idt:TKN-1:tok-secret-12345";
            var http = StubHttpClientFactory.ReturningJson(
                $$"""{ "error": "bad gateway", "request_url": "/v1/accounts/api-tokens?eq(token,'{{tokenValue}}')&limit=2" }""",
                HttpStatusCode.BadGateway);
            var collector = new SoftwareOneCredentialCollector(http);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => collector.LookupTokenAsync(BaseUrl, tokenValue));

            Assert.DoesNotContain(tokenValue, ex.Message, StringComparison.Ordinal);
            Assert.Contains("<redacted>", ex.Message, StringComparison.Ordinal);
            // The non-credential context ("bad gateway") should still be visible
            // — diagnostics aren't sacrificed for sanitisation.
            Assert.Contains("bad gateway", ex.Message, StringComparison.Ordinal);
        }

        [Theory]
        // A token needing no escaping — the case the original test used, and the
        // only one the old literal-only redaction actually covered.
        [InlineData("idt:TKN-1:tok-secret-12345")]
        // Real Marketplace tokens carry an "idt:" prefix and base64 payloads, so
        // ':' '+' '/' '=' are the norm, not the edge case. Each of these escapes
        // to something that does not contain the raw value, so redacting only
        // the literal left the token in the message verbatim.
        [InlineData("idt:TKN-1:AbC+dEf/123=")]
        [InlineData("idt:TKN-1:abc+def/ghi=")]
        [InlineData("idt:TKN-1:AbC-123_x")]
        [InlineData("idt:TKN-1:tok with spaces")]
        public async Task LookupTokenAsync_HttpError_RedactsPercentEncodedTokenFromBody(string tokenValue)
        {
            // A proxy echoing request data may put the percent-encoded form in
            // the body; both forms must be redacted.
            var encoded = Uri.EscapeDataString(tokenValue);
            var http = StubHttpClientFactory.ReturningJson(
                $$"""{ "error": "bad gateway", "request_url": "/v1/accounts/api-tokens?eq(token,'{{encoded}}')&limit=2" }""",
                HttpStatusCode.BadGateway);
            var collector = new SoftwareOneCredentialCollector(http);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => collector.LookupTokenAsync(BaseUrl, tokenValue));

            Assert.DoesNotContain(encoded, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(tokenValue, ex.Message, StringComparison.Ordinal);
            Assert.Contains("<redacted>", ex.Message, StringComparison.Ordinal);
            Assert.Contains("bad gateway", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void SanitiseErrorBody_RedactsBothRawAndEncodedForms()
        {
            const string token = "idt:AbC+dEf/123=";
            var encoded = Uri.EscapeDataString(token);
            Assert.NotEqual(token, encoded);

            var sanitised = SoftwareOneCredentialCollector.SanitiseErrorBody(
                $"raw={token} encoded={encoded}", token);

            Assert.DoesNotContain(token, sanitised, StringComparison.Ordinal);
            Assert.DoesNotContain(encoded, sanitised, StringComparison.Ordinal);
            Assert.Equal("raw=<redacted> encoded=<redacted>", sanitised);
        }

        [Fact]
        public async Task LookupTokenAsync_HttpError_TruncatesLargeBody()
        {
            var bigBody = new string('y', 4000);
            var http = StubHttpClientFactory.ReturningJson(bigBody, HttpStatusCode.InternalServerError);
            var collector = new SoftwareOneCredentialCollector(http);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => collector.LookupTokenAsync(BaseUrl, ApiToken));

            Assert.Contains("[truncated]", ex.Message, StringComparison.Ordinal);
            Assert.True(ex.Message.Length < 1024, $"Expected truncated message, was {ex.Message.Length} chars");
        }

        [Fact]
        public void SanitiseErrorBody_RedactsTokenWithinKeptWindowAndTruncates()
        {
            // Token sits well inside the first 512 chars so it's both redacted
            // and visible after truncation. Covers the common case: a small
            // error envelope wrapped in a much larger HTML page from a proxy.
            var body = new string('a', 200) + "tok-xyz" + new string('b', 1000);
            var sanitised = SoftwareOneCredentialCollector.SanitiseErrorBody(body, "tok-xyz");

            Assert.DoesNotContain("tok-xyz", sanitised, StringComparison.Ordinal);
            Assert.Contains("<redacted>", sanitised, StringComparison.Ordinal);
            Assert.EndsWith("[truncated]", sanitised, StringComparison.Ordinal);
        }

        [Fact]
        public void SanitiseErrorBody_TokenPastTruncationBoundary_StillRemovedFromOutput()
        {
            // Pathological case: token sits past the 512-char cap. Redaction
            // happens before truncation, but the truncated tail is dropped
            // entirely — so even though the literal "<redacted>" marker isn't
            // visible in the kept window, the token itself MUST NOT be either.
            var body = new string('a', 600) + "tok-xyz" + new string('b', 600);
            var sanitised = SoftwareOneCredentialCollector.SanitiseErrorBody(body, "tok-xyz");

            Assert.DoesNotContain("tok-xyz", sanitised, StringComparison.Ordinal);
            Assert.EndsWith("[truncated]", sanitised, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("https://api.softwareone.com/")]
        [InlineData("https://test.softwareone.com:8443/")]
        public void ValidateSecureBaseUrl_AcceptsHttps(string url)
        {
            var result = SoftwareOneCredentialCollector.ValidateSecureBaseUrl(url);
            Assert.True(result.Successful);
        }

        [Theory]
        [InlineData("http://127.0.0.1:8080/")]
        [InlineData("http://localhost:5000/")]
        public void ValidateSecureBaseUrl_AcceptsHttpLoopback(string url)
        {
            var result = SoftwareOneCredentialCollector.ValidateSecureBaseUrl(url);
            Assert.True(result.Successful);
        }

        [Theory]
        [InlineData("http://api.softwareone.com/")]
        [InlineData("http://example.com/")]
        public void ValidateSecureBaseUrl_RejectsCleartextHttpForNonLoopback(string url)
        {
            // The token rides in the Authorization header — cleartext http
            // would expose it on every hop.
            var result = SoftwareOneCredentialCollector.ValidateSecureBaseUrl(url);
            Assert.False(result.Successful);
            Assert.Contains("https", result.Message ?? string.Empty, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("ftp://example.com/")]
        [InlineData("not-a-url")]
        public void ValidateSecureBaseUrl_RejectsNonHttpSchemesAndGarbage(string url)
        {
            var result = SoftwareOneCredentialCollector.ValidateSecureBaseUrl(url);
            Assert.False(result.Successful);
        }

        [Theory]
        [InlineData("{ not json")]
        // A corporate captive portal answering the lookup with an HTML
        // interstitial is the realistic version of this.
        [InlineData("<html><body>Sign in to continue</body></html>")]
        [InlineData("")]
        public async Task LookupTokenAsync_MalformedJson_ThrowsInvalidOperation(string body)
        {
            // LookupTokenAsync's XML doc promises InvalidOperationException "on
            // any failure mode (HTTP error, zero matches, multiple matches,
            // malformed response)". This test previously asserted JsonException,
            // codifying the divergence rather than catching it.
            var http = StubHttpClientFactory.ReturningJson(body);
            var collector = new SoftwareOneCredentialCollector(http);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => collector.LookupTokenAsync(BaseUrl, ApiToken));

            Assert.IsType<System.Text.Json.JsonException>(ex.InnerException);
        }

        [Fact]
        public void Constructor_NullHttpClientFactory_Throws() => Assert.Throws<ArgumentNullException>(() => new SoftwareOneCredentialCollector(null!));
    }
}

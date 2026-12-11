using System.Reflection;
using System.Security.Cryptography;

using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Tokens;

using Moq;

namespace Wristband.AspNet.Auth.Jwt.Tests;

public class JwksProviderTests
{
    private const string Domain = "example.wristband.dev";
    private const string Kid = "test-kid";
    private const string FakeKeyJson = "{\"keys\":[{\"kty\":\"RSA\",\"kid\":\"test-kid\",\"n\":\"AQAB\",\"e\":\"AQAB\",\"use\":\"sig\",\"alg\":\"RS256\"}]}";

    private WristbandJwtValidatorConfig Options => new() { WristbandApplicationVanityDomain = Domain };

    private JwksProvider CreateProviderWithInjectedDependencies(
        out Mock<IJwksCache> mockCache,
        out Mock<IDocumentRetriever> mockRetriever)
    {
        mockCache = new Mock<IJwksCache>();
        mockRetriever = new Mock<IDocumentRetriever>();

        var provider = new JwksProvider(Options);

        var docRetrieverField = typeof(JwksProvider).GetField("_documentRetriever", BindingFlags.NonPublic | BindingFlags.Instance);
        docRetrieverField?.SetValue(provider, mockRetriever.Object);

        var keyRetrieverField = typeof(JwksProvider).GetField("_keySetRetriever", BindingFlags.NonPublic | BindingFlags.Instance);
        keyRetrieverField?.SetValue(provider, new JsonWebKeySetRetriever());

        var cacheField = typeof(JwksProvider).GetField("_jwksCache", BindingFlags.NonPublic | BindingFlags.Instance);
        cacheField?.SetValue(provider, mockCache.Object);

        return provider;
    }

    [Fact]
    public void Throws_When_Domain_Is_Missing()
    {
        var options = new WristbandJwtValidatorConfig();
        Assert.Throws<ArgumentException>(() => new JwksProvider(options));
    }

    [Fact]
    public void Returns_Expected_ValidationParameters()
    {
        var provider = new JwksProvider(Options);
        var parameters = provider.GetTokenValidationParameters();

        Assert.True(parameters.ValidateIssuer);
        Assert.Equal($"https://{Domain}", parameters.ValidIssuer);
        Assert.Contains("RS256", parameters.ValidAlgorithms);
        Assert.True(parameters.ValidateIssuerSigningKey);
        Assert.NotNull(parameters.IssuerSigningKeyResolver);
        Assert.Equal(TimeSpan.Zero, parameters.ClockSkew);
    }

    [Fact]
    public void Resolver_Throws_If_Kid_Is_Missing()
    {
        var provider = new JwksProvider(Options);
        var parameters = provider.GetTokenValidationParameters();

        Assert.Throws<SecurityTokenSignatureKeyNotFoundException>(() =>
            parameters.IssuerSigningKeyResolver("token", null, null, parameters));
    }

    [Fact]
    public void Resolver_Returns_Cached_Key_If_Found()
    {
        var mockCache = new Mock<IJwksCache>();
        var mockRetriever = new Mock<IDocumentRetriever>();

        var provider = CreateProviderWithInjectedDependencies(out mockCache, out mockRetriever);

        var mockKey = new RsaSecurityKey(RSA.Create()) { KeyId = Kid };
        SecurityKey outKey = mockKey;

        mockCache
            .Setup(x => x.TryGetKey(Kid, out outKey))
            .Returns(true);

        mockRetriever.Setup(r => r.GetDocumentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("some-valid-document");

        var parameters = provider.GetTokenValidationParameters();
        var result = parameters.IssuerSigningKeyResolver("token", null, Kid, parameters);

        // Assert
        Assert.Single(result);
        Assert.Equal(mockKey, result.Single());
    }

    [Fact]
    public void Resolver_Parses_Jwks_And_Caches_Matching_Key()
    {
        var provider = CreateProviderWithInjectedDependencies(out var mockCache, out var mockRetriever);
        mockCache.Setup(x => x.TryGetKey(Kid, out It.Ref<SecurityKey>.IsAny)).Returns(false);
        mockRetriever.Setup(r => r.GetDocumentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(FakeKeyJson);

        var parameters = provider.GetTokenValidationParameters();
        var result = parameters.IssuerSigningKeyResolver("token", null, Kid, parameters);

        var key = result.Single();
        Assert.Equal(Kid, key.KeyId);
        mockCache.Verify(x => x.AddOrUpdate(Kid, key), Times.Once);
    }

    [Fact]
    public void Resolver_Throws_If_Jwks_Missing_Key()
    {
        var badJwks = "{\"keys\":[]}";
        var provider = CreateProviderWithInjectedDependencies(out var mockCache, out var mockRetriever);
        mockCache.Setup(x => x.TryGetKey(Kid, out It.Ref<SecurityKey>.IsAny)).Returns(false);
        mockRetriever.Setup(r => r.GetDocumentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(badJwks);

        var parameters = provider.GetTokenValidationParameters();

        var ex = Assert.Throws<SecurityTokenSignatureKeyNotFoundException>(() =>
            parameters.IssuerSigningKeyResolver("token", null, Kid, parameters));

        Assert.Contains("No key found", ex.Message);
    }

    [Fact]
    public void Resolver_Retries_Failed_Jwks_Fetch_And_Returns_Key()
    {
        var provider = CreateProviderWithInjectedDependencies(out var mockCache, out var mockRetriever);
        mockCache.Setup(x => x.TryGetKey(Kid, out It.Ref<SecurityKey>.IsAny)).Returns(false);
        mockRetriever.SetupSequence(r => r.GetDocumentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("network error"))
            .ThrowsAsync(new Exception("network error"))
            .ReturnsAsync(FakeKeyJson);

        var parameters = provider.GetTokenValidationParameters();
        var keys = parameters.IssuerSigningKeyResolver("token", null, Kid, parameters);

        Assert.Single(keys);
        mockRetriever.Verify(r => r.GetDocumentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public void Resolver_Stops_After_Three_Failed_Jwks_Fetches()
    {
        var provider = CreateProviderWithInjectedDependencies(out var mockCache, out var mockRetriever);
        mockCache.Setup(x => x.TryGetKey(Kid, out It.Ref<SecurityKey>.IsAny)).Returns(false);
        mockRetriever.Setup(r => r.GetDocumentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("network error"));

        var parameters = provider.GetTokenValidationParameters();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        Assert.Throws<SecurityTokenSignatureKeyNotFoundException>(() =>
            parameters.IssuerSigningKeyResolver("token", null, Kid, parameters));

        mockRetriever.Verify(r => r.GetDocumentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
        Assert.True(stopwatch.ElapsedMilliseconds >= 190, "Expected about 100ms between each of the 3 attempts");
    }

    // A successful fetch without a matching key isn't a transient failure, so it isn't retried.
    [Fact]
    public void Resolver_Does_Not_Retry_When_Kid_Is_Not_In_Jwks()
    {
        var provider = CreateProviderWithInjectedDependencies(out var mockCache, out var mockRetriever);
        mockCache.Setup(x => x.TryGetKey("other-kid", out It.Ref<SecurityKey>.IsAny)).Returns(false);
        mockRetriever.Setup(r => r.GetDocumentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(FakeKeyJson);

        var parameters = provider.GetTokenValidationParameters();

        Assert.Throws<SecurityTokenSignatureKeyNotFoundException>(() =>
            parameters.IssuerSigningKeyResolver("token", null, "other-kid", parameters));
        mockRetriever.Verify(r => r.GetDocumentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Shared_HttpClient_Times_Out_After_Five_Seconds()
    {
        var sharedClientField = typeof(JwksProvider).GetField("SharedHttpClient", BindingFlags.NonPublic | BindingFlags.Static);
        var sharedClient = (HttpClient?)sharedClientField?.GetValue(null);

        Assert.NotNull(sharedClient);
        Assert.Equal(TimeSpan.FromSeconds(5), sharedClient.Timeout);
    }

    [Fact]
    public void Default_Document_Retrievers_Use_The_Shared_HttpClient()
    {
        var sharedClientField = typeof(JwksProvider).GetField("SharedHttpClient", BindingFlags.NonPublic | BindingFlags.Static);
        var sharedClient = sharedClientField?.GetValue(null);
        var docRetrieverField = typeof(JwksProvider).GetField("_documentRetriever", BindingFlags.NonPublic | BindingFlags.Instance);
        var retrieverClientField = typeof(HttpDocumentRetriever).GetField("_httpClient", BindingFlags.NonPublic | BindingFlags.Instance);

        var firstRetriever = docRetrieverField?.GetValue(new JwksProvider(Options));
        var secondRetriever = docRetrieverField?.GetValue(new JwksProvider(Options));

        Assert.NotNull(sharedClient);
        Assert.IsType<HttpDocumentRetriever>(firstRetriever);
        Assert.Same(sharedClient, retrieverClientField?.GetValue(firstRetriever));
        Assert.Same(sharedClient, retrieverClientField?.GetValue(secondRetriever));
    }

    // HttpClient throws TaskCanceledException when a request times out.
    [Fact]
    public void Resolver_Retries_Timed_Out_Jwks_Fetch_And_Returns_Key()
    {
        var provider = CreateProviderWithInjectedDependencies(out var mockCache, out var mockRetriever);
        mockCache.Setup(x => x.TryGetKey(Kid, out It.Ref<SecurityKey>.IsAny)).Returns(false);
        mockRetriever.SetupSequence(r => r.GetDocumentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("timed out"))
            .ThrowsAsync(new TaskCanceledException("timed out"))
            .ReturnsAsync(FakeKeyJson);

        var parameters = provider.GetTokenValidationParameters();
        var keys = parameters.IssuerSigningKeyResolver("token", null, Kid, parameters);

        Assert.Single(keys);
        mockRetriever.Verify(r => r.GetDocumentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    [Fact]
    public void Resolver_Throws_If_DocumentRetriever_Fails()
    {
        var provider = CreateProviderWithInjectedDependencies(out var mockCache, out var mockRetriever);
        mockCache.Setup(x => x.TryGetKey(Kid, out It.Ref<SecurityKey>.IsAny)).Returns(false);
        mockRetriever.Setup(r => r.GetDocumentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("network error"));

        var parameters = provider.GetTokenValidationParameters();

        var ex = Assert.Throws<SecurityTokenSignatureKeyNotFoundException>(() =>
            parameters.IssuerSigningKeyResolver("token", null, Kid, parameters));

        Assert.Contains("Unable to retrieve JWKS", ex.Message);
        Assert.Contains("network error", ex?.InnerException?.Message);
    }

    [Fact]
    public void Resolver_Throws_If_Kid_Does_Not_Match()
    {
        var invalidKid = "invalid-kid";
        var provider = CreateProviderWithInjectedDependencies(out var mockCache, out var mockRetriever);
        mockCache.Setup(x => x.TryGetKey(Kid, out It.Ref<SecurityKey>.IsAny)).Returns(false);
        mockRetriever.Setup(r => r.GetDocumentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(FakeKeyJson);

        var parameters = provider.GetTokenValidationParameters();
        var ex = Assert.Throws<SecurityTokenSignatureKeyNotFoundException>(() =>
            parameters.IssuerSigningKeyResolver("token", null, invalidKid, parameters));

        Assert.Contains("No key found", ex.Message);
    }

    [Fact]
    public void Resolver_Throws_If_Jwks_Request_Fails()
    {
        var provider = CreateProviderWithInjectedDependencies(out var mockCache, out var mockRetriever);
        mockCache.Setup(x => x.TryGetKey(Kid, out It.Ref<SecurityKey>.IsAny)).Returns(false);
        mockRetriever.Setup(r => r.GetDocumentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("HTTP request failed"));

        var parameters = provider.GetTokenValidationParameters();
        var ex = Assert.Throws<SecurityTokenSignatureKeyNotFoundException>(() =>
            parameters.IssuerSigningKeyResolver("token", null, Kid, parameters));

        Assert.Contains("Unable to retrieve JWKS", ex.Message);
        Assert.Contains("HTTP request failed", ex?.InnerException?.Message);
    }

    [Fact]
    public void Resolver_Throws_If_Jwks_Empty_But_Token_Valid()
    {
        var emptyJwks = "{\"keys\":[]}";
        var provider = CreateProviderWithInjectedDependencies(out var mockCache, out var mockRetriever);
        mockCache.Setup(x => x.TryGetKey(Kid, out It.Ref<SecurityKey>.IsAny)).Returns(false);
        mockRetriever.Setup(r => r.GetDocumentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(emptyJwks);

        var parameters = provider.GetTokenValidationParameters();
        var ex = Assert.Throws<SecurityTokenSignatureKeyNotFoundException>(() =>
            parameters.IssuerSigningKeyResolver("token", null, Kid, parameters));

        Assert.Contains("No key found", ex.Message);
    }
}

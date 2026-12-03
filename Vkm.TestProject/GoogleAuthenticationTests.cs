using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Vkm.Library.Service.Google;

namespace Vkm.TestProject;

[TestClass]
public class GoogleAuthenticationTests
{
    private string _directory;
    private string _clientPath;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(Path.GetTempPath(), "VkmAuthTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _clientPath = Path.Combine(_directory, "client.json");
        File.WriteAllText(_clientPath, "{\"installed\":{\"client_id\":\"id\",\"client_secret\":\"secret\"}}");
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_directory, true);

    private static GoogleOAuthToken Token(string access = "access", int minutes = 60) => new()
    {
        AccessToken = access, RefreshToken = "refresh", ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(minutes)
    };

    [TestMethod]
    public async Task ConcurrentCallsShareOneAuthorization()
    {
        var completion = new TaskCompletionSource<GoogleOAuthToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oauth = new FakeOAuth { Authorize = () => { entered.SetResult(true); return completion.Task; } };
        var auth = new GoogleAuthentication(_clientPath, new MemoryStore(), oauth);
        var first = auth.GetAccessTokenAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = auth.GetAccessTokenAsync();
        Assert.AreSame(first, second);
        completion.SetResult(Token());
        Assert.AreEqual("access", await first);
        Assert.AreEqual("access", await second);
        Assert.AreEqual(1, oauth.Authorizations);
    }

    [TestMethod]
    public async Task DenialSuppressesFurtherPrompts()
    {
        var oauth = new FakeOAuth();
        var auth = new GoogleAuthentication(_clientPath, new MemoryStore(), oauth);
        Assert.IsNull(await auth.GetAccessTokenAsync());
        Assert.IsNull(await auth.GetAccessTokenAsync());
        Assert.AreEqual(1, oauth.Authorizations);
    }

    [TestMethod]
    public async Task RestartReusesStoredToken()
    {
        var store = new MemoryStore();
        var first = new FakeOAuth { Authorize = () => Task.FromResult(Token()) };
        Assert.AreEqual("access", await new GoogleAuthentication(_clientPath, store, first).GetAccessTokenAsync());
        var second = new FakeOAuth();
        Assert.AreEqual("access", await new GoogleAuthentication(_clientPath, store, second).GetAccessTokenAsync());
        Assert.AreEqual(0, second.Authorizations);
        Assert.AreEqual(0, second.Refreshes);
    }

    [TestMethod]
    public async Task ExpiredTokenRefreshesAndPreservesRefreshToken()
    {
        var store = new MemoryStore { Data = JsonSerializer.SerializeToUtf8Bytes(Token(minutes: -1)) };
        var oauth = new FakeOAuth { Refresh = () => Task.FromResult((new GoogleOAuthToken { AccessToken = "new", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) }, (string)null)) };
        Assert.AreEqual("new", await new GoogleAuthentication(_clientPath, store, oauth).GetAccessTokenAsync());
        Assert.AreEqual("refresh", JsonSerializer.Deserialize<GoogleOAuthToken>(store.Data).RefreshToken);
        Assert.AreEqual(1, oauth.Refreshes);
        Assert.AreEqual(0, oauth.Authorizations);
    }

    [TestMethod]
    public async Task CorruptStoreAllowsAuthorization()
    {
        var store = new MemoryStore { ReadFailure = true };
        var oauth = new FakeOAuth { Authorize = () => Task.FromResult(Token()) };
        Assert.AreEqual("access", await new GoogleAuthentication(_clientPath, store, oauth).GetAccessTokenAsync());
        Assert.AreEqual(1, oauth.Authorizations);
        Assert.IsNotNull(store.Data);
    }

    [TestMethod]
    public async Task RevokedRefreshDeletesTokenAndSuppressesDeniedConsent()
    {
        var store = new MemoryStore { Data = JsonSerializer.SerializeToUtf8Bytes(Token(minutes: -1)) };
        var oauth = new FakeOAuth { Refresh = () => Task.FromResult(((GoogleOAuthToken)null, "invalid_grant")) };
        var auth = new GoogleAuthentication(_clientPath, store, oauth);
        Assert.IsNull(await auth.GetAccessTokenAsync());
        Assert.IsNull(await auth.GetAccessTokenAsync());
        Assert.AreEqual(1, store.Deletes);
        Assert.AreEqual(1, oauth.Refreshes);
        Assert.AreEqual(1, oauth.Authorizations);
        Assert.IsNull(store.Data);
    }

    [TestMethod]
    public async Task MissingConfigurationDoesNotPromptOrReadStore()
    {
        File.Delete(_clientPath);
        var store = new MemoryStore();
        var oauth = new FakeOAuth();
        var auth = new GoogleAuthentication(_clientPath, store, oauth);
        Assert.IsNull(await auth.GetAccessTokenAsync());
        Assert.IsNull(await auth.GetAccessTokenAsync());
        Assert.AreEqual(0, store.Reads);
        Assert.AreEqual(0, oauth.Authorizations);
    }

    [TestMethod]
    public async Task DesktopRefreshUsesInjectedHttpTransport()
    {
        var handler = new FakeHttpHandler();
        using var http = new HttpClient(handler);
        var oauth = new GoogleAuthentication.DesktopOAuth(http, _ => Assert.Fail("Browser must not open during refresh."));
        var response = await oauth.RefreshAsync("id", "secret", "refresh");
        Assert.AreEqual("updated", response.Token.AccessToken);
        Assert.IsNull(response.Error);
        Assert.IsTrue(handler.Body.Contains("grant_type=refresh_token"));
        Assert.IsTrue(handler.Body.Contains("refresh_token=refresh"));
    }

    [TestMethod]
    public async Task DpapiStorePersistsAndRejectsCorruptData()
    {
        var path = Path.Combine(_directory, "tokens.dat");
        var store = new GoogleTokenStore(path);
        var data = Encoding.UTF8.GetBytes("private token");
        await store.WriteAsync(data);
        CollectionAssert.AreEqual(data, await new GoogleTokenStore(path).ReadAsync());
        Assert.AreNotEqual("private token", Encoding.UTF8.GetString(File.ReadAllBytes(path)));
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        await Assert.ThrowsExceptionAsync<CryptographicException>(() => store.ReadAsync());
    }

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        public string Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("https://oauth2.googleapis.com/token", request.RequestUri.ToString());
            Body = await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"access_token\":\"updated\",\"expires_in\":3600}")
            };
        }
    }

    private sealed class MemoryStore : IGoogleTokenStore
    {
        public byte[] Data;
        public bool ReadFailure;
        public int Reads;
        public int Deletes;
        public Task<byte[]> ReadAsync() { Reads++; if (ReadFailure) throw new CryptographicException(); return Task.FromResult(Data); }
        public Task WriteAsync(byte[] data) { Data = data; return Task.CompletedTask; }
        public Task DeleteAsync() { Deletes++; Data = null; return Task.CompletedTask; }
    }

    private sealed class FakeOAuth : IGoogleOAuth
    {
        public int Authorizations;
        public int Refreshes;
        public Func<Task<GoogleOAuthToken>> Authorize = () => Task.FromResult<GoogleOAuthToken>(null);
        public Func<Task<(GoogleOAuthToken, string)>> Refresh = () => Task.FromResult(((GoogleOAuthToken)null, (string)null));
        public Task<GoogleOAuthToken> AuthorizeAsync(string clientId, string clientSecret) { Interlocked.Increment(ref Authorizations); return Authorize(); }
        public Task<(GoogleOAuthToken Token, string Error)> RefreshAsync(string clientId, string clientSecret, string refreshToken) { Interlocked.Increment(ref Refreshes); return Refresh(); }
    }
}
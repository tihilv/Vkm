using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Vkm.Library.Service.Google;

public sealed class GoogleOAuthToken
{
    [JsonPropertyName("access_token")] public string AccessToken { get; set; }
    [JsonPropertyName("refresh_token")] public string RefreshToken { get; set; }
    [JsonPropertyName("expires_at")] public DateTimeOffset ExpiresAt { get; set; }
}

public interface IGoogleOAuth
{
    Task<GoogleOAuthToken> AuthorizeAsync(string clientId, string clientSecret);
    Task<(GoogleOAuthToken Token, string Error)> RefreshAsync(string clientId, string clientSecret, string refreshToken);
}

/// <summary>Shares a single asynchronous desktop authorization and refresh operation.</summary>
public sealed class GoogleAuthentication
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    public static GoogleAuthentication Shared { get; } = new();
    private readonly object _gate = new();
    private readonly IGoogleTokenStore _store;
    private readonly IGoogleOAuth _oauth;
    private readonly string _clientPath;
    private Task<string> _flight;
    private GoogleOAuthToken _token;
    private bool _loaded;
    private bool _promptSuppressed;
    private DateTimeOffset _retryAfter;
    private int _failures;

    public GoogleAuthentication(string clientPath = null, GoogleTokenStore store = null)
        : this(clientPath, store ?? new GoogleTokenStore(), new DesktopOAuth(Http, OpenBrowser))
    {
    }

    public GoogleAuthentication(string clientPath, IGoogleTokenStore store, IGoogleOAuth oauth)
    {
        _clientPath = clientPath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Vkm", "Google", "client_secret.json");
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _oauth = oauth ?? throw new ArgumentNullException(nameof(oauth));
    }

    /// <summary>Returns an access token or null when unavailable; never waits synchronously for consent.</summary>
    public Task<string> GetAccessTokenAsync()
    {
        lock (_gate)
        {
            if (_flight != null && !_flight.IsCompleted) return _flight;
            if (DateTimeOffset.UtcNow < _retryAfter) return Task.FromResult<string>(null);
            return _flight = Task.Run(AuthenticateAsync);
        }
    }

    private async Task<string> AuthenticateAsync()
    {
        try
        {
            using var clientDocument = JsonDocument.Parse(await File.ReadAllTextAsync(_clientPath).ConfigureAwait(false));
            var client = clientDocument.RootElement.GetProperty("installed");
            string clientId = client.GetProperty("client_id").GetString();
            string clientSecret = client.GetProperty("client_secret").GetString();
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret)) throw new InvalidDataException();

            if (!_loaded)
            {
                try
                {
                    byte[] data = await _store.ReadAsync().ConfigureAwait(false);
                    if (data != null) _token = JsonSerializer.Deserialize<GoogleOAuthToken>(data);
                }
                catch (Exception ex) when (ex is IOException || ex is CryptographicException || ex is JsonException)
                {
                    _token = null;
                }
                _loaded = true;
            }

            if (_token != null && !string.IsNullOrEmpty(_token.AccessToken) && _token.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(1))
                return _token.AccessToken;

            if (!string.IsNullOrEmpty(_token?.RefreshToken))
            {
                var response = await _oauth.RefreshAsync(clientId, clientSecret, _token.RefreshToken).ConfigureAwait(false);
                if (response.Error == "invalid_grant")
                {
                    _token = null;
                    await _store.DeleteAsync().ConfigureAwait(false);
                }
                else
                {
                    if (response.Token == null) throw new IOException("Token refresh failed.");
                    response.Token.RefreshToken ??= _token.RefreshToken;
                    return await SaveAsync(response.Token).ConfigureAwait(false);
                }
            }

            if (_promptSuppressed) return null;
            _promptSuppressed = true;
            GoogleOAuthToken token = await _oauth.AuthorizeAsync(clientId, clientSecret).ConfigureAwait(false);
            if (token == null || string.IsNullOrEmpty(token.RefreshToken)) return null;
            string accessToken = await SaveAsync(token).ConfigureAwait(false);
            _promptSuppressed = false;
            return accessToken;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException ||
                                   ex is CryptographicException || ex is HttpRequestException || ex is OperationCanceledException ||
                                   ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception ||
                                   ex is HttpListenerException || ex is SocketException || ex is KeyNotFoundException)
        {
            _failures = Math.Min(_failures + 1, 6);
            _retryAfter = DateTimeOffset.UtcNow.AddSeconds(Math.Min(300, 5 * (1 << _failures)));
            return null;
        }
    }

    private async Task<string> SaveAsync(GoogleOAuthToken token)
    {
        await _store.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(token)).ConfigureAwait(false);
        _token = token;
        _failures = 0;
        _retryAfter = DateTimeOffset.MinValue;
        return token.AccessToken;
    }

    private static void OpenBrowser(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    public sealed class DesktopOAuth : IGoogleOAuth
    {
    private readonly HttpClient _http;
    private readonly Action<string> _openBrowser;

    public DesktopOAuth(HttpClient http, Action<string> openBrowser)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _openBrowser = openBrowser ?? throw new ArgumentNullException(nameof(openBrowser));
    }

    public Task<(GoogleOAuthToken Token, string Error)> RefreshAsync(string clientId, string clientSecret, string refreshToken) =>
        ExchangeAsync(new Dictionary<string, string>
        {
            ["client_id"] = clientId, ["client_secret"] = clientSecret,
            ["refresh_token"] = refreshToken, ["grant_type"] = "refresh_token"
        });

    public async Task<GoogleOAuthToken> AuthorizeAsync(string clientId, string clientSecret)
    {
        string verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        string state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        int port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        string redirect = $"http://127.0.0.1:{port}/";
        using var listener = new HttpListener();
        listener.Prefixes.Add(redirect);
        listener.Start();
        var query = new Dictionary<string, string>
        {
            ["client_id"] = clientId, ["redirect_uri"] = redirect, ["response_type"] = "code",
            ["scope"] = "https://www.googleapis.com/auth/gmail.readonly https://www.googleapis.com/auth/calendar.readonly",
            ["access_type"] = "offline", ["prompt"] = "consent", ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256", ["state"] = state
        };
        _openBrowser("https://accounts.google.com/o/oauth2/v2/auth?" + Encode(query));
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        while (true)
        {
            var context = await listener.GetContextAsync().WaitAsync(timeout.Token).ConfigureAwait(false);
            string returnedState = context.Request.QueryString["state"];
            bool valid = returnedState != null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(returnedState));
            byte[] message = Encoding.UTF8.GetBytes(valid ? "You may close this window." : "Invalid authorization response.");
            context.Response.StatusCode = valid ? 200 : 400;
            context.Response.ContentType = "text/plain; charset=utf-8";
            context.Response.ContentLength64 = message.Length;
            await context.Response.OutputStream.WriteAsync(message).ConfigureAwait(false);
            context.Response.Close();
            if (!valid) continue;
            string code = context.Request.QueryString["code"];
            if (string.IsNullOrEmpty(code)) return null;
            var response = await ExchangeAsync(new Dictionary<string, string>
            {
                ["client_id"] = clientId, ["client_secret"] = clientSecret, ["code"] = code,
                ["code_verifier"] = verifier, ["redirect_uri"] = redirect, ["grant_type"] = "authorization_code"
            }).ConfigureAwait(false);
            return response.Token;
        }
    }

    private async Task<(GoogleOAuthToken Token, string Error)> ExchangeAsync(Dictionary<string, string> values)
    {
        using var content = new FormUrlEncodedContent(values);
        using var response = await _http.PostAsync("https://oauth2.googleapis.com/token", content).ConfigureAwait(false);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        if (!response.IsSuccessStatusCode)
            return (null, json.RootElement.TryGetProperty("error", out var error) ? error.GetString() : null);
        var root = json.RootElement;
        string access = root.GetProperty("access_token").GetString();
        if (string.IsNullOrEmpty(access)) return (null, null);
        return (new GoogleOAuthToken
        {
            AccessToken = access,
            RefreshToken = root.TryGetProperty("refresh_token", out var refresh) ? refresh.GetString() : null,
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(root.GetProperty("expires_in").GetInt32())
        }, null);
    }

    }

    private static string Encode(Dictionary<string, string> values)
    {
        var parts = new List<string>();
        foreach (var item in values) parts.Add(Uri.EscapeDataString(item.Key) + "=" + Uri.EscapeDataString(item.Value));
        return string.Join("&", parts);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

}
using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Vkm.Library.Service.Google;

namespace Vkm.TestProject;

[TestClass]
public class GoogleMailTests
{
    [TestMethod]
    public async Task InboxApiUsesMessagesUnreadAndBearerToken()
    {
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.AreEqual("https://gmail.googleapis.com/gmail/v1/users/me/labels/INBOX", request.RequestUri.ToString());
            Assert.AreEqual("Bearer", request.Headers.Authorization.Scheme);
            Assert.AreEqual("token", request.Headers.Authorization.Parameter);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"messagesUnread\":7,\"threadsUnread\":2}") };
        }));
        Assert.AreEqual(7, await GoogleService.GetInboxUnreadCountAsync("token", http));
    }

    [TestMethod]
    public async Task InboxApiRejectsHttpErrors()
    {
        using var http = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)));
        await Assert.ThrowsExceptionAsync<HttpRequestException>(() => GoogleService.GetInboxUnreadCountAsync("token", http));
    }

    [TestMethod]
    public async Task MissingTokenDoesNotCallApi()
    {
        int authCalls = 0;
        int apiCalls = 0;
        var service = new GoogleService(() => { Interlocked.Increment(ref authCalls); return Task.FromResult<string>(null); },
            _ => { Interlocked.Increment(ref apiCalls); return Task.FromResult(1); }, _ => { });
        Assert.IsNull(service.GetUnreadMessageCount());
        await WaitFor(() => Volatile.Read(ref authCalls) == 1);
        Assert.IsNull(service.GetUnreadMessageCount());
        Assert.AreEqual(0, apiCalls);
    }

    [TestMethod]
    public async Task PollingIsNonblockingSingleFlightAndCachesCount()
    {
        var token = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var service = new GoogleService(() => { Interlocked.Increment(ref calls); return token.Task; },
            _ => Task.FromResult(3), _ => { });
        Parallel.For(0, 100, _ => Assert.IsNull(service.GetUnreadMessageCount()));
        await WaitFor(() => Volatile.Read(ref calls) == 1);
        token.SetResult("token");
        await WaitFor(() => service.GetUnreadMessageCount() == 3);
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task FailuresClearCacheAndRetryWithBackoff()
    {
        var now = DateTimeOffset.UtcNow;
        int calls = 0;
        var service = new GoogleService(() => Task.FromResult("token"), _ =>
        {
            int call = Interlocked.Increment(ref calls);
            return call == 1 ? Task.FromResult(4) : call == 2 ? Task.FromException<int>(new HttpRequestException()) : Task.FromResult(0);
        }, _ => { }, () => now);
        Assert.IsNull(service.GetUnreadMessageCount());
        await WaitFor(() => service.GetUnreadMessageCount() == 4);
        now = now.AddSeconds(31);
        Assert.AreEqual(4, service.GetUnreadMessageCount());
        await WaitFor(() => service.GetUnreadMessageCount() == null && Volatile.Read(ref calls) == 2);
        for (int i = 0; i < 10; i++) Assert.IsNull(service.GetUnreadMessageCount());
        Assert.AreEqual(2, calls);
        now = now.AddSeconds(11);
        await WaitFor(() => service.GetUnreadMessageCount() == 0);
        Assert.AreEqual(3, calls);
    }

    [TestMethod]
    public void ActivationOpensInboxAndHandlesBrowserFailure()
    {
        string url = null;
        var service = new GoogleService(() => Task.FromResult<string>(null), _ => Task.FromResult(0), value => url = value);
        service.Activate();
        Assert.AreEqual("https://mail.google.com/mail/u/0/#inbox", url);
        new GoogleService(() => Task.FromResult<string>(null), _ => Task.FromResult(0), _ => throw new InvalidOperationException()).Activate();
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (int i = 0; i < 200; i++)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        Assert.Fail("Timed out waiting for background refresh.");
    }

    private sealed class Handler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _send;
        public Handler(Func<HttpRequestMessage, HttpResponseMessage> send) => _send = send;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(_send(request));
    }
}
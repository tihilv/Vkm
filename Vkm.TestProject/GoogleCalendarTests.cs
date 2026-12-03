using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Vkm.Library.Interfaces.Service.Calendar;
using Vkm.Library.Service.Google;

namespace Vkm.TestProject;

[TestClass]
public class GoogleCalendarTests
{
    [TestMethod]
    public async Task ApiPagesExpandedEventsAndMapsTimes()
    {
        int calls = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.AreEqual("token", request.Headers.Authorization.Parameter);
            string query = Uri.UnescapeDataString(request.RequestUri.Query);
            StringAssert.Contains(query, "singleEvents=true");
            StringAssert.Contains(query, "timeMin=");
            StringAssert.Contains(query, "timeMax=");
            calls++;
            if (calls == 1) return Json("{\"nextPageToken\":\"next+page\",\"items\":[{\"start\":{\"dateTime\":\"2025-01-02T10:00:00+02:00\"},\"end\":{\"dateTime\":\"2025-01-02T11:00:00+02:00\"},\"summary\":\"recurring\",\"organizer\":{\"email\":\"a@example.com\"},\"htmlLink\":\"https://example.com/1\"}]}");
            StringAssert.Contains(query, "pageToken=next+page");
            return Json("{\"items\":[{\"start\":{\"date\":\"2025-01-03\"},\"end\":{\"date\":\"2025-01-05\"}},{\"status\":\"cancelled\"}]}");
        }));
        var result = await GoogleService.GetCalendarEventsAsync("token", new DateTime(2025, 1, 1), new DateTime(2025, 1, 8), http);
        Assert.AreEqual(2, calls);
        Assert.AreEqual(2, result.Length);
        Assert.AreEqual(DateTimeOffset.Parse("2025-01-02T10:00:00+02:00").LocalDateTime, result[0].Appointment.FromDateTime);
        Assert.AreEqual("a@example.com", result[0].Appointment.Organiser);
        Assert.AreEqual(new DateTime(2025, 1, 3), result[1].Appointment.FromDateTime);
        Assert.AreEqual(new DateTime(2025, 1, 5), result[1].Appointment.ToDateTime);
        Assert.IsNull(result[1].Url);
    }

    [TestMethod]
    public async Task ApiMapsNamedTimezoneAndRejectsHttpFailure()
    {
        using var http = new HttpClient(new Handler(_ => Json("{\"items\":[{\"start\":{\"dateTime\":\"2025-01-02T10:00:00\",\"timeZone\":\"UTC\"},\"end\":{\"dateTime\":\"2025-01-02T11:00:00\",\"timeZone\":\"UTC\"}}]}")));
        var result = await GoogleService.GetCalendarEventsAsync("token", DateTime.Today, DateTime.Today.AddDays(1), http);
        Assert.AreEqual(new DateTime(2025, 1, 2, 10, 0, 0, DateTimeKind.Utc).ToLocalTime(), result[0].Appointment.FromDateTime);
        using var failure = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)));
        await Assert.ThrowsExceptionAsync<HttpRequestException>(() => GoogleService.GetCalendarEventsAsync("token", DateTime.Today, DateTime.Today.AddDays(1), failure));
    }

    [TestMethod]
    public async Task PollingSingleFlightFiltersOverlapAndKeepsIdentityLinks()
    {
        var from = new DateTime(2025, 1, 1);
        var to = from.AddDays(1);
        var appointment = new AppointmentInfo(from.AddHours(1), from.AddHours(2), null, null, "event");
        var same = new AppointmentInfo(from.AddHours(1), from.AddHours(2), null, null, "event");
        var pending = new TaskCompletionSource<GoogleCalendarEvent[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        string opened = null;
        var service = Service((_, _, _) => { Interlocked.Increment(ref calls); return pending.Task; }, url => opened = url);
        Parallel.For(0, 100, _ => Assert.AreEqual(0, service.GetCalendar(from, to).Length));
        await WaitFor(() => Volatile.Read(ref calls) == 1);
        pending.SetResult(new[] { new GoogleCalendarEvent(appointment, "https://example.com/event"),
            new GoogleCalendarEvent(new AppointmentInfo(from.AddHours(-1), from, null, null, null), null),
            new GoogleCalendarEvent(new AppointmentInfo(to, to.AddHours(1), null, null, null), null) });
        await WaitFor(() => service.GetCalendar(from, to).Length == 1);
        Assert.AreEqual(1, calls);
        Assert.IsFalse(service.TryShowAppointment(same));
        Assert.IsTrue(service.TryShowAppointment(appointment));
        Assert.AreEqual("https://example.com/event", opened);
        Assert.AreEqual(0, service.GetCalendar(from.AddHours(2), to).Length);
        Assert.IsFalse(service.TryShowAppointment(null));
    }

    [TestMethod]
    public async Task FailureBacksOffAndDifferentIntervalsRefreshAndOldLinksSurvive()
    {
        var now = DateTimeOffset.UtcNow;
        var from = new DateTime(2025, 1, 1);
        var item = new AppointmentInfo(from, from.AddHours(1), null, null, null);
        int calls = 0;
        var service = Service((_, _, _) =>
        {
            int n = Interlocked.Increment(ref calls);
            if (n == 1) return Task.FromException<GoogleCalendarEvent[]>(new HttpRequestException());
            return Task.FromResult(n == 2 ? new[] { new GoogleCalendarEvent(item, "https://example.com") } : Array.Empty<GoogleCalendarEvent>());
        }, _ => { }, () => now);
        service.GetCalendar(from, from.AddDays(1));
        await WaitFor(() => Volatile.Read(ref calls) == 1);
        await Task.Delay(50);
        for (int i = 0; i < 10; i++) service.GetCalendar(from, from.AddDays(1));
        Assert.AreEqual(1, calls);
        now = now.AddSeconds(11);
        await WaitFor(() => service.GetCalendar(from, from.AddDays(1)).Length == 1);
        service.GetCalendar(from.AddDays(10), from.AddDays(11));
        await WaitFor(() => Volatile.Read(ref calls) == 3);
        Assert.IsTrue(service.TryShowAppointment(item));
    }

    [TestMethod]
    public async Task LinklessAndBrowserErrorsAreRejected()
    {
        var from = new DateTime(2025, 1, 1);
        var a = new AppointmentInfo(from, from.AddHours(1), null, null, null);
        var b = new AppointmentInfo(from, from.AddHours(2), null, null, null);
        var service = Service((_, _, _) => Task.FromResult(new[] { new GoogleCalendarEvent(a, null), new GoogleCalendarEvent(b, "https://example.com") }), _ => throw new InvalidOperationException());
        await WaitFor(() => service.GetCalendar(from, from.AddDays(1)).Length == 2);
        Assert.IsFalse(service.TryShowAppointment(a));
        Assert.IsFalse(service.TryShowAppointment(b));
    }

    private static GoogleService Service(Func<string, DateTime, DateTime, Task<GoogleCalendarEvent[]>> api, Action<string> browser, Func<DateTimeOffset> clock = null) =>
        new GoogleService(() => Task.FromResult("token"), _ => Task.FromResult(0), browser, clock, api);

    private static HttpResponseMessage Json(string json) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
    private static async Task WaitFor(Func<bool> condition)
    {
        for (int i = 0; i < 200; i++) { if (condition()) return; await Task.Delay(10); }
        Assert.Fail("Timed out waiting for background refresh.");
    }
    private sealed class Handler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _send;
        public Handler(Func<HttpRequestMessage, HttpResponseMessage> send) => _send = send;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(_send(request));
    }
}
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;
using Vkm.Api.Identification;
using Vkm.Library.Interfaces.Service.Calendar;
using Vkm.Library.Interfaces.Service.Mail;

namespace Vkm.Library.Service.Google
{
    public class GoogleService : IMailService, ICalendarService
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        private readonly Func<Task<string>> _getToken;
        private readonly Func<string, Task<int>> _getUnreadCount;
        private readonly Action<string> _openBrowser;
        private readonly Func<DateTimeOffset> _clock;
        private readonly object _gate = new object();
        private bool _refreshing;
        private int? _count;
        private int _failures;
        private DateTimeOffset _nextRefresh;
        private readonly Func<string, DateTime, DateTime, Task<GoogleCalendarEvent[]>> _getEvents;
        private readonly object _calendarGate = new object();
        private readonly ConditionalWeakTable<AppointmentInfo, EventLink> _eventLinks = new ConditionalWeakTable<AppointmentInfo, EventLink>();
        private AppointmentInfo[] _appointments = Array.Empty<AppointmentInfo>();
        private DateTime _calendarFrom, _calendarTo;
        private bool _calendarRefreshing, _calendarCached;
        private int _calendarFailures;
        private DateTimeOffset _calendarNextRefresh;

        private sealed class EventLink
        {
            public string Url { get; }
            public EventLink(string url) { Url = url; }
        }

        public GoogleService() : this(GoogleAuthentication.Shared.GetAccessTokenAsync,
            token => GetInboxUnreadCountAsync(token), url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })) { }

        public GoogleService(Func<Task<string>> getToken, Func<string, Task<int>> getUnreadCount,
            Action<string> openBrowser, Func<DateTimeOffset> clock = null,
            Func<string, DateTime, DateTime, Task<GoogleCalendarEvent[]>> getEvents = null)
        {
            _getToken = getToken ?? throw new ArgumentNullException(nameof(getToken));
            _getUnreadCount = getUnreadCount ?? throw new ArgumentNullException(nameof(getUnreadCount));
            _openBrowser = openBrowser ?? throw new ArgumentNullException(nameof(openBrowser));
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            _getEvents = getEvents ?? ((token, from, to) => GetCalendarEventsAsync(token, from, to));
        }

        public Identifier Id => new Identifier("Vkm.GoogleService");
        public string Name => "Google Mail and Calendar";

        public void Activate()
        {
            try { _openBrowser("https://mail.google.com/mail/u/0/#inbox"); }
            catch (Exception) { }
        }

        public int? GetUnreadMessageCount()
        {
            lock (_gate)
            {
                if (!_refreshing && _clock() >= _nextRefresh)
                {
                    _refreshing = true;
                    _ = Task.Run(RefreshMailAsync);
                }
                return _count;
            }
        }

        private async Task RefreshMailAsync()
        {
            int? count = null;
            try
            {
                var token = await _getToken().ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(token))
                {
                    var value = await _getUnreadCount(token).ConfigureAwait(false);
                    if (value >= 0) count = value;
                }
            }
            catch (Exception) { }

            lock (_gate)
            {
                _count = count;
                _failures = count.HasValue ? 0 : Math.Min(_failures + 1, 6);
                _nextRefresh = _clock().AddSeconds(count.HasValue ? 30 : Math.Min(300, 5 * (1 << _failures)));
                _refreshing = false;
            }
        }

        public static async Task<int> GetInboxUnreadCountAsync(string token, HttpClient http = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://gmail.googleapis.com/gmail/v1/users/me/labels/INBOX");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await (http ?? Http).SendAsync(request).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            return document.RootElement.GetProperty("messagesUnread").GetInt32();
        }

        public AppointmentInfo[] GetCalendar(DateTime from, DateTime to)
        {
            if (to <= from) return Array.Empty<AppointmentInfo>();
            lock (_calendarGate)
            {
                bool covered = _calendarCached && from >= _calendarFrom && to <= _calendarTo;
                if (!_calendarRefreshing && ((!covered && _calendarFailures == 0) || _clock() >= _calendarNextRefresh))
                {
                    _calendarRefreshing = true;
                    var queryFrom = from > DateTime.MinValue.AddMinutes(1) ? from.AddMinutes(-1) : from;
                    var queryTo = to < DateTime.MaxValue.AddMinutes(-1) ? to.AddMinutes(1) : to;
                    _ = Task.Run(() => RefreshCalendarAsync(queryFrom, queryTo));
                }
                return covered ? _appointments.Where(a => a.FromDateTime < to && a.ToDateTime > from).ToArray() : Array.Empty<AppointmentInfo>();
            }
        }

        private async Task RefreshCalendarAsync(DateTime from, DateTime to)
        {
            GoogleCalendarEvent[] events = null;
            try
            {
                var token = await _getToken().ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(token)) events = await _getEvents(token, from, to).ConfigureAwait(false);
            }
            catch (Exception) { }

            lock (_calendarGate)
            {
                if (events != null)
                {
                    var appointments = new List<AppointmentInfo>();
                    foreach (var item in events)
                    {
                        if (item?.Appointment == null) continue;
                        appointments.Add(item.Appointment);
                        _eventLinks.Remove(item.Appointment);
                        if (!string.IsNullOrWhiteSpace(item.Url)) _eventLinks.Add(item.Appointment, new EventLink(item.Url));
                    }
                    _appointments = appointments.ToArray();
                    _calendarFrom = from;
                    _calendarTo = to;
                    _calendarCached = true;
                }
                else
                {
                    _appointments = Array.Empty<AppointmentInfo>();
                    _calendarCached = false;
                }
                _calendarFailures = events != null ? 0 : Math.Min(_calendarFailures + 1, 6);
                _calendarNextRefresh = _clock().AddSeconds(events != null ? 30 : Math.Min(300, 5 * (1 << _calendarFailures)));
                _calendarRefreshing = false;
            }
        }

        public bool TryShowAppointment(AppointmentInfo appointmentInfo)
        {
            if (ReferenceEquals(appointmentInfo, null) || !_eventLinks.TryGetValue(appointmentInfo, out var link)) return false;
            try { _openBrowser(link.Url); return true; }
            catch (Exception) { return false; }
        }

        public static async Task<GoogleCalendarEvent[]> GetCalendarEventsAsync(string token, DateTime from, DateTime to, HttpClient http = null)
        {
            var events = new List<GoogleCalendarEvent>();
            string page = null;
            do
            {
                string url = "https://www.googleapis.com/calendar/v3/calendars/primary/events?singleEvents=true&timeMin=" +
                    Uri.EscapeDataString(new DateTimeOffset(from.ToUniversalTime()).ToString("O", CultureInfo.InvariantCulture)) +
                    "&timeMax=" + Uri.EscapeDataString(new DateTimeOffset(to.ToUniversalTime()).ToString("O", CultureInfo.InvariantCulture));
                if (page != null) url += "&pageToken=" + Uri.EscapeDataString(page);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await (http ?? Http).SendAsync(request).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                var root = document.RootElement;
                if (root.TryGetProperty("items", out var items))
                    foreach (var item in items.EnumerateArray())
                    {
                        if (GetString(item, "eventType") == "workingLocation")
                            continue;
                        
                        if (GetString(item, "status") == "cancelled" || !item.TryGetProperty("start", out var start) || !item.TryGetProperty("end", out var end) ||
                            !TryGetEventTime(start, out var startTime) || !TryGetEventTime(end, out var endTime) || endTime <= startTime) continue;
                        string organiser = item.TryGetProperty("organizer", out var organizer) && organizer.ValueKind == JsonValueKind.Object
                            ? GetString(organizer, "displayName") ?? GetString(organizer, "email") : null;
                        events.Add(new GoogleCalendarEvent(new AppointmentInfo(startTime, endTime, GetString(item, "location"), organiser, GetString(item, "summary")), GetString(item, "htmlLink")));
                    }
                page = GetString(root, "nextPageToken");
            } while (!string.IsNullOrEmpty(page));
            return events.ToArray();
        }

        private static string GetString(JsonElement element, string property) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static bool TryGetEventTime(JsonElement element, out DateTime result)
        {
            result = default;
            var date = GetString(element, "date");
            if (date != null) return DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out result);
            var dateTime = GetString(element, "dateTime");
            var zone = GetString(element, "timeZone");
            if (dateTime != null && dateTime.Length >= 19 && dateTime.IndexOfAny(new[] { 'Z', 'z', '+', '-' }, 19) < 0 && zone != null)
            {
                if (!DateTime.TryParse(dateTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local) ||
                    !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var timeZone) || timeZone.IsInvalidTime(local)) return false;
                result = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), timeZone).ToLocalTime();
                return true;
            }
            if (!DateTimeOffset.TryParse(dateTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) return false;
            result = parsed.LocalDateTime;
            return true;
        }
    }

    public sealed class GoogleCalendarEvent
    {
        public AppointmentInfo Appointment { get; }
        public string Url { get; }
        public GoogleCalendarEvent(AppointmentInfo appointment, string url) { Appointment = appointment; Url = url; }
    }
}
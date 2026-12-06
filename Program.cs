using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

const string CalendarPage = "https://www.vinterbadbryggen.com/Activity/ActivityView";
var stateFile = Environment.GetEnvironmentVariable("STATE_FILE")
                ?? Path.Combine(AppContext.BaseDirectory, "seen.json");

var config = new ConfigurationBuilder()
    .AddUserSecrets<Program>()
    .AddEnvironmentVariables()
    .Build();
var topic = config["Ntfy:Topic"] ?? throw new InvalidOperationException("Ntfy:Topic missing");

// 1. Date range: Monday this week -> Sunday next week (Copenhagen time)
var tz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
var nowLocal = TimeZoneInfo.ConvertTime(DateTime.UtcNow, tz);

// Run only between 06:00 and 01:00 Copenhagen time
if (nowLocal.Hour is >= 1 and < 6)
{
    Console.WriteLine($"{nowLocal:HH:mm} Outside 06:00-01:00, skipping.");
    return;
}

var monday = nowLocal.Date.AddDays(-(((int)nowLocal.DayOfWeek + 6) % 7));
var end = monday.AddDays(14).AddMilliseconds(-1);

string ToUtcIso(DateTime local) =>
    TimeZoneInfo.ConvertTimeToUtc(local, tz).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

var url = "https://www.vinterbadbryggen.com/api/activity/event/days" +
          $"?eventsToShow=300&fromOffset={ToUtcIso(monday)}&toTime={ToUtcIso(end)}";

// 2. Fetch and filter
using var http = new HttpClient();
var json = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
var days = await http.GetFromJsonAsync<List<Day>>(url, json) ?? [];

var gusEvents = days
    .SelectMany(d => d.Slots ?? [])
    .Where(s => s.Name?.Contains("gus", StringComparison.OrdinalIgnoreCase) == true)
    .ToList();

// 3. Compare with previous run
var firstRun = !File.Exists(stateFile);
var seen = firstRun
    ? new HashSet<string>()
    : JsonSerializer.Deserialize<HashSet<string>>(await File.ReadAllTextAsync(stateFile)) ?? [];

var newEvents = gusEvents
    .Where(e => !seen.Contains(e.EntityId))
    .OrderBy(e => e.StartTime)
    .ToList();

Console.WriteLine($"{DateTime.Now:HH:mm} Found {gusEvents.Count} gus events, {newEvents.Count} new.");

// 4. Notify
if (firstRun)
{
    Console.WriteLine("First run: baseline saved, no notification sent.");
}
else if (newEvents.Count > 0)
{
    var da = new CultureInfo("da-DK");
    var body = new StringBuilder();
    foreach (var e in newEvents)
        body.AppendLine($"{e.Name} - {e.StartTime.ToString("ddd dd.MM HH:mm", da)}-{e.EndTime:HH:mm} ({e.Booked}/{e.MaxAttendees})");

    var msg = new HttpRequestMessage(HttpMethod.Post, $"https://ntfy.sh/{topic}")
    {
        Content = new StringContent(body.ToString(), Encoding.UTF8)
    };
    msg.Headers.Add("Title", newEvents.Count == 1 ? "New gus activity" : $"{newEvents.Count} new gus activities");
    msg.Headers.Add("Click", CalendarPage);
    msg.Headers.Add("Priority", "high");

    var resp = await http.SendAsync(msg);
    Console.WriteLine($"Notification sent: {(int)resp.StatusCode}");
    Console.Write(body);
}

// 5. Save state
seen.UnionWith(gusEvents.Select(e => e.EntityId));
await File.WriteAllTextAsync(stateFile, JsonSerializer.Serialize(seen));

record Day(DateTime Date, List<Slot>? Slots);
record Slot(string EntityId, string Name, DateTime StartTime, DateTime EndTime,
            int Booked, int MaxAttendees, bool SignupOpen);
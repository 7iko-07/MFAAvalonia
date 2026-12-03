using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using MFAAvalonia.Configuration;
using MFAAvalonia.Extensions;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace MFAAvalonia.Helper;

internal sealed record ActivityDeadline(string Name, string Category, Uri Source,
    DateTimeOffset Deadline, string? DateOnlyText)
{
    public string DeadlineText => "ActivityDeadlineDate".ToLocalizationFormatted(false,
        DateOnlyText ?? Deadline.ToOffset(ActivityDeadlineFeed.Beijing)
            .ToString("yyyy-MM-dd HH:mm 'UTC+8'", CultureInfo.InvariantCulture));
}

public sealed partial class ActivityDeadlineRow : ObservableObject
{
    internal ActivityDeadline Activity { get; }
    public string Name => Activity.Name;
    public string SourceUrl => Activity.Source.AbsoluteUri;
    [ObservableProperty] private string _countdown = string.Empty;
    [ObservableProperty] private string _category = string.Empty;
    [ObservableProperty] private string _details = string.Empty;
    [ObservableProperty] private bool _urgent;

    internal ActivityDeadlineRow(ActivityDeadline activity) => Activity = activity;

    internal void Update(DateTimeOffset now)
    {
        var remaining = Activity.Deadline - now;
        Urgent = remaining.TotalHours <= 24;
        Category = ("ActivityCategory_" + Activity.Category).ToLocalization();
        Countdown = Activity.DateOnlyText is { } date
            ? Format("ActivityDeadlineDate", DateOnly.ParseExact(date, "yyyy-MM-dd")
                .ToString("M", CultureInfo.CurrentCulture))
            : remaining.TotalHours > 24 ? Format("ActivityDeadlineDays", (int)remaining.TotalDays)
            : remaining.TotalHours >= 1 ? Format("ActivityDeadlineHours", (int)remaining.TotalHours)
            : remaining.TotalMinutes >= 1 ? Format("ActivityDeadlineMinutes", (int)remaining.TotalMinutes)
            : "ActivityDeadlineSoon".ToLocalization();
        Details = $"{Name} · {Category}\n{Activity.DeadlineText}";
    }

    private static string Format(string key, object value) =>
        string.Format(CultureInfo.CurrentCulture, key.ToLocalization(), value);
}

public sealed partial class ActivityDeadlineFeed : ObservableObject
{
    private const string VisibilityKey = "UI.ShowActivityDeadlines";
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan Beijing = TimeSpan.FromHours(8);
    public static ActivityDeadlineFeed Instance { get; } = new();

    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(30) };
    private ActivityDeadline[] _activities = [];
    private Task? _initialization;
    private Uri? _url;
    private string _cachePath = string.Empty;
    private bool _refreshing;
    private DateTimeOffset _nextRefresh;

    public ObservableCollection<ActivityDeadlineRow> Rows { get; } = [];
    [ObservableProperty] private bool _supported;

    private bool _showOnDashboard = true;
    public bool ShowOnDashboard
    {
        get => _showOnDashboard;
        set
        {
            if (!SetProperty(ref _showOnDashboard, value)) return;
            GlobalConfiguration.SetValue(VisibilityKey, value.ToString());
            OnPropertyChanged(nameof(IsVisible));
        }
    }
    public bool IsVisible => Supported && ShowOnDashboard;

    private ActivityDeadlineFeed() { }

    public Task InitializeAsync() => _initialization ??= InitializeCoreAsync();

    private async Task InitializeCoreAsync()
    {
        var filename = Path.Combine(AppPaths.DataRoot, "activity_deadlines.json");
        if (!File.Exists(filename))
            filename = Path.Combine(AppPaths.InstallRoot, "activity_deadlines.json");
        if (!File.Exists(filename)) return;

        try
        {
            var settings = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(filename)).Value<string>("url");
            if (!TryWebUrl(settings, out _url)) return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
        {
            LoggerHelper.Warning($"活动截止数据源配置加载失败（{ex.GetType().Name}）");
            return;
        }

        _showOnDashboard = !bool.TryParse(GlobalConfiguration.GetValue(VisibilityKey), out var enabled) || enabled;
        Supported = true;
        OnPropertyChanged(nameof(ShowOnDashboard));
        OnPropertyChanged(nameof(IsVisible));
        var cacheKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_url.AbsoluteUri)));
        _cachePath = Path.Combine(AppPaths.ConfigDirectory, "activity-deadlines-" + cacheKey + ".json");
        try
        {
            if (File.Exists(_cachePath))
                AcceptJson(await File.ReadAllTextAsync(_cachePath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            LoggerHelper.Warning($"活动截止缓存加载失败（{ex.GetType().Name}）");
        }

        LanguageHelper.LanguageChanged += (_, _) => UpdateRows(DateTimeOffset.UtcNow);
        _timer.Tick += async (_, _) =>
        {
            var now = DateTimeOffset.UtcNow;
            UpdateRows(now);
            if (now >= _nextRefresh)
                await RefreshAsync();
        };
        _timer.Start();
        await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        if (_refreshing || _url is null) return;
        _refreshing = true;
        try
        {
            using var client = VersionChecker.CreateHttpClientWithProxy();
            client.Timeout = TimeSpan.FromSeconds(20);
            var json = await client.GetStringAsync(_url);
            AcceptJson(json);
            await SaveCacheAsync(json);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException
            or OperationCanceledException or System.Text.Json.JsonException or IOException)
        {
            LoggerHelper.Warning($"活动截止数据获取失败（{ex.GetType().Name}），继续使用上次数据");
        }
        finally
        {
            _nextRefresh = DateTimeOffset.UtcNow + RefreshInterval;
            _refreshing = false;
            UpdateRows(DateTimeOffset.UtcNow);
        }
    }

    private async Task SaveCacheAsync(string json)
    {
        var temporary = _cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, json);
            File.Move(temporary, _cachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LoggerHelper.Warning($"活动截止缓存写入失败（{ex.GetType().Name}）");
        }
    }

    private void AcceptJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("schema_version", out var version)
            || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1
            || !TryInstant(ReadString(root, "updated_at"), out _)
            || !root.TryGetProperty("events", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new System.Text.Json.JsonException("Invalid activity deadline document");

        var activities = new List<ActivityDeadline>();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            var name = ReadString(row, "name");
            var category = ReadString(row, "category");
            var end = ReadString(row, "deadline");
            if (string.IsNullOrWhiteSpace(name) || !TryWebUrl(ReadString(row, "source_url"), out var source)
                || category is not ("participation" or "exchange" or "claim" or "summon" or "purchase"))
                continue;
            var dateOnly = DateOnly.TryParseExact(end, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var day);
            if (dateOnly && day == DateOnly.MaxValue) continue;
            DateTimeOffset deadline;
            if (dateOnly)
                deadline = new DateTimeOffset(day.AddDays(1).ToDateTime(TimeOnly.MinValue), Beijing);
            else if (!TryInstant(end, out deadline))
                continue;
            activities.Add(new ActivityDeadline(name, category, source, deadline, dateOnly ? end : null));
        }
        if (activities.Count == 0 && rows.GetArrayLength() > 0)
            throw new System.Text.Json.JsonException("No valid activity deadlines");
        _activities = activities.Distinct().OrderBy(activity => activity.Deadline).ToArray();
        UpdateRows(DateTimeOffset.UtcNow);
    }

    internal string GetUpcomingNotification(DateTimeOffset now) => string.Join("\n\n",
        Upcoming(now).Select(activity => $"{activity.Name} · {activity.DeadlineText}\n{activity.Source.AbsoluteUri}"));

    private IEnumerable<ActivityDeadline> Upcoming(DateTimeOffset now)
    {
        var windowEnd = now.AddDays(3);
        return _activities.Where(activity =>
            activity.Deadline > now && activity.Deadline <= windowEnd);
    }

    private void UpdateRows(DateTimeOffset now)
    {
        var current = Upcoming(now);
        if (!current.SequenceEqual(Rows.Select(row => row.Activity)))
        {
            Rows.Clear();
            foreach (var activity in current)
                Rows.Add(new ActivityDeadlineRow(activity));
        }
        foreach (var row in Rows)
            row.Update(now);
    }

    private static string? ReadString(JsonElement row, string key) =>
        row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool TryInstant(string? value, out DateTimeOffset result)
    {
        result = default;
        return value is not null && value.Contains('T')
            && (value.EndsWith('Z') || (value.Length >= 6 && (value[^6] is '+' or '-') && value[^3] == ':'))
            && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out result);
    }

    private static bool TryWebUrl(string? value, [NotNullWhen(true)] out Uri? uri) =>
        Uri.TryCreate(value, UriKind.Absolute, out uri) && uri.Scheme is "http" or "https";
}

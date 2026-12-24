using MFAAvalonia.Helper;
using MFAAvalonia.Helper.ValueType;
using MFAAvalonia.ViewModels.UsersControls.Settings;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MFAAvalonia.Extensions.MaaFW;

public partial class MaaProcessor
{
    private sealed class RunNotification
    {
        public int DailyActivity = -1;
        public string? FailedTaskName;
        public Task StartNotification = Task.CompletedTask;
        public Task MemoryShopNotifications = Task.CompletedTask;
    }

    // The Shining Nikki claim action writes this line after reading the daily task page.
    private static readonly Regex DailyActivityResult = new(@"^info:今日活跃度 ([0-9]+)(?:，未达 120)?$");
    private RunNotification? _runNotification;

    internal void RecordDailyActivity(string line)
    {
        var run = Volatile.Read(ref _runNotification);
        if (run is null || !line.StartsWith("info:今日活跃度 ", StringComparison.Ordinal)) return;

        var match = DailyActivityResult.Match(line);
        if (match.Success && int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            Volatile.Write(ref run.DailyActivity, value);
    }

    internal void NotifyMemoryShopMatch(string line)
    {
        const string prefix = "info:";
        if (!line.StartsWith(prefix, StringComparison.Ordinal)) return;
        const string limited = "限时";
        var shopMessage = line.AsSpan(prefix.Length);
        if (shopMessage.StartsWith(limited, StringComparison.Ordinal)) shopMessage = shopMessage[limited.Length..];
        if (!shopMessage.StartsWith("回忆小铺：刷到需求商品，暂停刷新：", StringComparison.Ordinal)
            && !shopMessage.StartsWith("回忆小铺：刷到金币商品，暂停刷新：", StringComparison.Ordinal)) return;

        var run = Volatile.Read(ref _runNotification);
        if (run is null || ExternalNotificationSettingsUserControlModel.EnabledExternalNotificationProviderList.Count == 0) return;

        var send = Task.Run(() => SendRunNotificationAsync(line[prefix.Length..], "ServerChanMemoryShopTitle".ToLocalization()));
        Volatile.Write(ref run.MemoryShopNotifications, Task.WhenAll(run.MemoryShopNotifications, send));
    }

    private void StartRunNotification(bool onlyStart)
    {
        var run = new RunNotification();
        if (!onlyStart && ExternalNotificationSettingsUserControlModel.EnabledExternalNotificationProviderList.Count > 0)
        {
            var (count, activities) = DispatcherHelper.RunOnMainThread(() =>
                ActivityDeadlineFeed.Instance.GetUpcomingNotification(DateTimeOffset.UtcNow));
            if (count > 0)
            {
                var title = "ExternalNotificationActivityBeforeTasks".ToLocalization();
                run.StartNotification = SendRunNotificationAsync($"{title}\n\n{activities}",
                    "ServerChanActivityTitle".ToLocalizationFormatted(false, count.ToString(CultureInfo.CurrentCulture)));
            }
        }
        Volatile.Write(ref _runNotification, run);
    }

    private async Task SendRunEndNotificationAsync(MFATask.MFATaskStatus status, bool onlyStart)
    {
        var run = Interlocked.Exchange(ref _runNotification, null);
        if (status is not (MFATask.MFATaskStatus.SUCCEEDED or MFATask.MFATaskStatus.FAILED)
            || ExternalNotificationSettingsUserControlModel.EnabledExternalNotificationProviderList.Count == 0) return;

        string serverChanTitle;
        var message = new List<string>();
        if (status == MFATask.MFATaskStatus.FAILED)
        {
            serverChanTitle = "ServerChanTaskFailedTitle".ToLocalization();
            var instanceName = MaaProcessorManager.Instance.GetInstanceName(InstanceId);
            var failedTask = run?.FailedTaskName;
            message.Add(LangKeys.TaskFailed.ToLocalization());
            message.Add("ExternalNotificationInstanceName".ToLocalizationFormatted(false, instanceName));
            if (!string.IsNullOrWhiteSpace(failedTask))
                message.Add("ExternalNotificationFailedTaskName".ToLocalizationFormatted(false, failedTask));
        }
        else if (!onlyStart)
        {
            serverChanTitle = "ServerChanTaskCompletedTitle".ToLocalization();
            var settings = Instances.ExternalNotificationSettingsUserControlModel;
            message.Add(settings.EnabledCustom && !string.IsNullOrWhiteSpace(settings.CustomSuccessText)
                ? settings.CustomSuccessText : LangKeys.TaskAllCompleted.ToLocalization());
        }
        else
        {
            if (run is not null) await Volatile.Read(ref run.MemoryShopNotifications);
            return;
        }

        var activities = !onlyStart
            ? DispatcherHelper.RunOnMainThread(() => ActivityDeadlineFeed.Instance.GetUpcomingNotification(DateTimeOffset.UtcNow).Text)
            : string.Empty;
        if (activities.Length > 0)
        {
            message.Add(string.Empty);
            message.Add("ExternalNotificationActivityAfterTasks".ToLocalization());
            message.Add(activities);
        }
        var activity = run is null ? -1 : Volatile.Read(ref run.DailyActivity);
        if (activity >= 0)
        {
            if (activities.Length > 0) message.Add(string.Empty);
            message.Add("ExternalNotificationDailyActivity".ToLocalizationFormatted(false, activity.ToString(CultureInfo.CurrentCulture)));
        }

        if (run is not null) await Task.WhenAll(run.StartNotification, Volatile.Read(ref run.MemoryShopNotifications));
        await SendRunNotificationAsync(string.Join('\n', message), serverChanTitle);
    }

    private static async Task SendRunNotificationAsync(string message, string serverChanTitle)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await ExternalNotificationHelper.ExternalNotificationAsync(message, timeout.Token, serverChanTitle).WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            LoggerHelper.Warning("任务外部通知发送超时");
        }
        catch (Exception ex)
        {
            LoggerHelper.Warning($"任务外部通知发送失败（{ex.GetType().Name}）");
        }
    }
}

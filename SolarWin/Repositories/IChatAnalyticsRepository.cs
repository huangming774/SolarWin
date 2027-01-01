using SolarWin.Models.Analytics;

namespace SolarWin.Repositories;

public sealed record FastDashboardAggregates(
    IReadOnlyList<ActivityHeatmapCell> Heatmap,
    IReadOnlyList<MessageTrendPoint> Trend,
    IReadOnlyList<HourlyActivityPoint> Hourly);

public interface IChatAnalyticsRepository
{
    Task<IReadOnlyList<ConversationOption>> GetConversationsAsync(CancellationToken cancellationToken);

    async Task<FastDashboardAggregates> GetFastDashboardAggregatesAsync(
        AnalyticsFilter filter,
        CancellationToken cancellationToken)
    {
        var heatmap = await GetActivityHeatmapAsync(filter, cancellationToken).ConfigureAwait(false);
        var trend = await GetMessageTrendAsync(filter, cancellationToken).ConfigureAwait(false);
        var hourly = await GetHourlyActivityAsync(filter, cancellationToken).ConfigureAwait(false);
        return new FastDashboardAggregates(heatmap, trend, hourly);
    }

    Task<IReadOnlyList<ActivityHeatmapCell>> GetActivityHeatmapAsync(
        AnalyticsFilter filter,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<MessageTrendPoint>> GetMessageTrendAsync(
        AnalyticsFilter filter,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<GroupContributionItem>> GetGroupContributionAsync(
        string groupConversationId,
        DateTimeOffset startTime,
        DateTimeOffset endTime,
        int topN,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<HourlyActivityPoint>> GetHourlyActivityAsync(
        AnalyticsFilter filter,
        CancellationToken cancellationToken);

    IAsyncEnumerable<string> StreamTextMessagesAsync(
        AnalyticsFilter filter,
        int maximumMessageCount,
        CancellationToken cancellationToken);
}

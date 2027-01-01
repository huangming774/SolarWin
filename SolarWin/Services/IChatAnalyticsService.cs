using SolarWin.Models.Analytics;

namespace SolarWin.Services;

public sealed record DashboardChartsResult(
    IReadOnlyList<ActivityHeatmapCell> Heatmap,
    IReadOnlyList<MessageTrendPoint> Trend,
    IReadOnlyList<HourlyActivityPoint> Hourly,
    ChatAnalyticsSummary Summary);

public interface IChatAnalyticsService
{
    Task<IReadOnlyList<ConversationOption>> GetConversationsAsync(CancellationToken cancellationToken);

    async Task<DashboardChartsResult> GetDashboardChartsAsync(AnalyticsFilter filter, CancellationToken cancellationToken)
    {
        var heatmap = await GetActivityHeatmapAsync(filter, cancellationToken).ConfigureAwait(false);
        var trend = await GetMessageTrendAsync(filter, cancellationToken).ConfigureAwait(false);
        var hourly = await GetHourlyActivityAsync(filter, cancellationToken).ConfigureAwait(false);
        var summary = CalculateSummary(filter, heatmap, hourly);
        return new DashboardChartsResult(heatmap, trend, hourly, summary);
    }
    Task<IReadOnlyList<ActivityHeatmapCell>> GetActivityHeatmapAsync(AnalyticsFilter filter, CancellationToken cancellationToken);
    Task<IReadOnlyList<MessageTrendPoint>> GetMessageTrendAsync(AnalyticsFilter filter, CancellationToken cancellationToken);
    Task<IReadOnlyList<GroupContributionItem>> GetGroupContributionAsync(AnalyticsFilter filter, CancellationToken cancellationToken);
    Task<IReadOnlyList<HourlyActivityPoint>> GetHourlyActivityAsync(AnalyticsFilter filter, CancellationToken cancellationToken);
    Task<IReadOnlyList<WordFrequencyItem>> GetWordFrequenciesAsync(AnalyticsFilter filter, CancellationToken cancellationToken);
    Task<IReadOnlyList<WordCloudItem>> LayoutWordCloudAsync(IReadOnlyList<WordFrequencyItem> words, double width, double height, CancellationToken cancellationToken);
    ChatAnalyticsSummary CalculateSummary(AnalyticsFilter filter, IReadOnlyList<ActivityHeatmapCell> heatmap, IReadOnlyList<HourlyActivityPoint> hourly);
}

using SolarWin.Helpers;

namespace SolarWin.Tests;

public sealed class ChatQuietHoursTests
{
    private static ChatQuietHours Window(int startHour, int startMinute, int endHour, int endMinute, bool enabled = true)
        => new(enabled, new TimeSpan(startHour, startMinute, 0), new TimeSpan(endHour, endMinute, 0));

    private static TimeSpan At(int hour, int minute) => new(hour, minute, 0);

    [Fact]
    public void DisabledWindowIsNeverActive()
    {
        var window = Window(23, 0, 8, 0, enabled: false);

        Assert.False(window.IsActive(At(23, 30)));
        Assert.False(window.IsActive(At(3, 0)));
        Assert.False(window.IsActive(At(12, 0)));
    }

    [Fact]
    public void SameDayWindowIsActiveFromStartUntilBeforeEnd()
    {
        var window = Window(9, 0, 18, 0);

        Assert.True(window.IsActive(At(9, 0)));    // 边界：等于开始算在时段内
        Assert.True(window.IsActive(At(17, 59)));
        Assert.False(window.IsActive(At(18, 0)));  // 边界：等于结束不算
        Assert.False(window.IsActive(At(8, 59)));
    }

    [Fact]
    public void OvernightWindowCoversEveningAndEarlyMorning()
    {
        var window = Window(23, 0, 8, 0);

        Assert.True(window.IsActive(At(23, 0)));
        Assert.True(window.IsActive(At(23, 59)));
        Assert.True(window.IsActive(At(0, 0)));
        Assert.True(window.IsActive(At(7, 59)));
        Assert.False(window.IsActive(At(8, 0)));
        Assert.False(window.IsActive(At(22, 59)));
    }

    [Fact]
    public void EqualStartAndEndMeansAllDay()
    {
        var window = Window(0, 0, 0, 0);

        Assert.True(window.IsActive(At(0, 0)));
        Assert.True(window.IsActive(At(12, 34)));
        Assert.True(window.IsActive(At(23, 59)));
    }
}

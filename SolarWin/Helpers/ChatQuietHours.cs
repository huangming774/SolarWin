namespace SolarWin.Helpers;

/// <summary>
/// Daily quiet-hours window for chat popups, evaluated against the local time of day.
/// Equal start and end means all day; start later than end crosses midnight.
/// </summary>
public readonly record struct ChatQuietHours(bool Enabled, TimeSpan Start, TimeSpan End)
{
    public bool IsActive(TimeSpan localTimeOfDay)
    {
        if (!Enabled)
        {
            return false;
        }

        if (Start == End)
        {
            return true;
        }

        return Start < End
            ? localTimeOfDay >= Start && localTimeOfDay < End
            : localTimeOfDay >= Start || localTimeOfDay < End;
    }
}

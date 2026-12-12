using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;

namespace SolarWin.ViewModels;

/// <summary>Generic row for home social lists (friends, realms, tickets, etc.).</summary>
public partial class SocialListItemViewModel : ObservableObject
{
    public SocialListItemViewModel(
        string id,
        string title,
        string subtitle = "",
        string meta = "",
        object? payload = null)
    {
        Id = id;
        Title = title;
        Subtitle = subtitle;
        Meta = meta;
        Payload = payload;
    }

    public string Id { get; }

    public string Title { get; }

    public string Subtitle { get; }

    public string Meta { get; }

    public object? Payload { get; }

    /// <summary>Optional secondary id (e.g. account Guid) for actions.</summary>
    public Guid? AccountId { get; init; }

    public string? Slug { get; init; }

    public string Initials =>
        string.IsNullOrWhiteSpace(Title) ? "?" : Title.Trim()[..1].ToUpperInvariant();

    public Visibility SubtitleVisibility =>
        string.IsNullOrWhiteSpace(Subtitle) ? Visibility.Collapsed : Visibility.Visible;

    public Visibility MetaVisibility =>
        string.IsNullOrWhiteSpace(Meta) ? Visibility.Collapsed : Visibility.Visible;
}

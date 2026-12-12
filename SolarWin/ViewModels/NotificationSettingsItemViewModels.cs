using CommunityToolkit.Mvvm.ComponentModel;
using SolarWin.Models;

namespace SolarWin.ViewModels;

public sealed partial class NotificationPreferenceRowViewModel : ObservableObject
{
    public NotificationPreferenceRowViewModel(string topic, string description, NotificationPreferenceLevel level)
    {
        Topic = topic;
        Description = description;
        LevelIndex = (int)level;
        LastSavedLevelIndex = (int)level;
    }

    public string Topic { get; }
    public string Description { get; }

    public int LastSavedLevelIndex { get; set; }

    [ObservableProperty]
    public partial int LevelIndex { get; set; }

    public string LevelText => LevelIndex switch
    {
        1 => "静默",
        2 => "拒绝",
        _ => "正常",
    };

    partial void OnLevelIndexChanged(int value)
    {
        OnPropertyChanged(nameof(LevelText));
    }
}

public sealed partial class PostWatchPreferenceRowViewModel : ObservableObject
{
    public PostWatchPreferenceRowViewModel(PostWatchPreference value)
    {
        Source = value.Source;
        NotifyReactions = value.NotifyReactions;
        NotifyReplies = value.NotifyReplies;
        NotifyChains = value.NotifyChains;
        NotifyForwards = value.NotifyForwards;
        NotifyEdits = value.NotifyEdits;
    }

    public string Source { get; }

    public string DisplayName => Source switch
    {
        "bookmark" => "收藏过的帖子",
        "reaction" => "点过赞的帖子",
        "reply" => "回复过的帖子",
        _ => Source,
    };

    [ObservableProperty] public partial bool NotifyReactions { get; set; }
    [ObservableProperty] public partial bool NotifyReplies { get; set; }
    [ObservableProperty] public partial bool NotifyChains { get; set; }
    [ObservableProperty] public partial bool NotifyForwards { get; set; }
    [ObservableProperty] public partial bool NotifyEdits { get; set; }
}

public sealed class NotificationPushSubscriptionRowViewModel
{
    public NotificationPushSubscriptionRowViewModel(NotificationPushSubscription subscription)
    {
        Id = subscription.Id;
        Provider = subscription.Provider switch
        {
            NotificationPushProvider.Sop => "SOP",
            NotificationPushProvider.Fcm => "FCM",
            NotificationPushProvider.Apns => "APNS",
            NotificationPushProvider.UnifiedPush => "UnifiedPush",
            NotificationPushProvider.Appk => "Appk",
            _ => subscription.Provider.ToString(),
        };
        Device = string.IsNullOrWhiteSpace(subscription.DeviceId) ? "当前设备" : subscription.DeviceId!;
        Status = subscription.IsActivated ? "已启用" : "未启用";
    }

    public Guid Id { get; }
    public string Provider { get; }
    public string Device { get; }
    public string Status { get; }
}

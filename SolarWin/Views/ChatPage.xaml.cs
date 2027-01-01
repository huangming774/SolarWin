using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using SolarWin.Models;
using SolarWin.ViewModels;

namespace SolarWin.Views;

public sealed partial class ChatPage : Page
{
    private bool? _userShowGroupsOverride;
    private bool? _lastCompact;
    private bool? _lastNarrow;
    private bool? _lastShowGroups;

    public ChatViewModel ViewModel { get; }

    public ChatPage()
    {
        NavigationCacheMode = NavigationCacheMode.Enabled;
        ViewModel = App.Services.GetRequiredService<ChatViewModel>();
        InitializeComponent();
        Loaded += OnPageLoaded;
        SizeChanged += OnPageSizeChanged;
        Unloaded += OnPageUnloaded;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        UpdateResponsiveLayout(ActualWidth);
        // Uses cache when fresh; silent refresh when stale; full load only if empty.
        if (ViewModel.LoadCommand.CanExecute(null))
        {
            ViewModel.LoadCommand.Execute(null);
        }
    }

    private void OnPageSizeChanged(object sender, SizeChangedEventArgs args)
        => UpdateResponsiveLayout(args.NewSize.Width);

    private void OnPageLoaded(object sender, RoutedEventArgs args)
    {
        ViewModel.RoomSelected -= OnRoomSelected;
        ViewModel.RoomSelected += OnRoomSelected;
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs args)
    {
        ViewModel.RoomSelected -= OnRoomSelected;
    }

    private void UpdateResponsiveLayout(double width)
    {
        if (width <= 0)
        {
            return;
        }

        var compact = width < 820;
        var narrow = width < 640;
        var showGroups = _userShowGroupsOverride ?? !compact;
        if (_lastCompact == compact && _lastNarrow == narrow && _lastShowGroups == showGroups)
        {
            return;
        }

        _lastCompact = compact;
        _lastNarrow = narrow;
        _lastShowGroups = showGroups;
        LayoutRoot.Padding = narrow ? new Thickness(12, 12, 12, 10) : new Thickness(20, 16, 20, 14);
        LayoutRoot.ColumnSpacing = showGroups ? 14 : 0;
        GroupRailBorder.Visibility = showGroups ? Visibility.Visible : Visibility.Collapsed;
        GroupRailColumn.Width = showGroups ? new GridLength(compact ? 210 : 248) : new GridLength(0);
    }

    private void ToggleGroups_OnClick(object sender, RoutedEventArgs e)
    {
        var currentlyVisible = GroupRailBorder.Visibility == Visibility.Visible;
        _userShowGroupsOverride = !currentlyVisible;
        UpdateResponsiveLayout(ActualWidth);
    }

    private void RoomList_OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ChatRoomListItem item)
        {
            ViewModel.OpenRoomCommand.Execute(item);
        }
    }

    private void AcceptInvite_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ChatRoomListItem item }
            && ViewModel.AcceptInviteCommand.CanExecute(item))
        {
            ViewModel.AcceptInviteCommand.Execute(item);
        }
    }

    private void DeclineInvite_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ChatRoomListItem item }
            && ViewModel.DeclineInviteCommand.CanExecute(item))
        {
            ViewModel.DeclineInviteCommand.Execute(item);
        }
    }

    private void GroupList_OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ChatGroupItemViewModel group
            && ViewModel.UseGroupCommand.CanExecute(group))
        {
            ViewModel.UseGroupCommand.Execute(group);
        }
    }

    private void MoveRoomToGroup_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ChatRoomListItem room }
            && ViewModel.MoveRoomToCurrentGroupCommand.CanExecute(room))
        {
            ViewModel.MoveRoomToCurrentGroupCommand.Execute(room);
        }
    }

    private void RemoveRoomFromGroup_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ChatRoomListItem room }
            && ViewModel.RemoveRoomFromGroupCommand.CanExecute(room))
        {
            ViewModel.RemoveRoomFromGroupCommand.Execute(room);
        }
    }

    private void UserSearchBox_OnQuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        ViewModel.UserSearchQuery = args.QueryText ?? string.Empty;
        if (ViewModel.SearchUsersCommand.CanExecute(null))
        {
            ViewModel.SearchUsersCommand.Execute(null);
        }
    }

    private void UserSearch_OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is UserSearchResultItem user
            && ViewModel.StartDirectChatWithUserCommand.CanExecute(user))
        {
            ViewModel.StartDirectChatWithUserCommand.Execute(user);
        }
    }

    private void MessageSearchResults_OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ChatSearchResultItem item)
        {
            Frame?.Navigate(
                typeof(ChatDetailPage),
                new ChatMessageNavArgs(item.RoomId, item.MessageId),
                new SuppressNavigationTransitionInfo());
        }
    }

    private void StartDm_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: UserSearchResultItem user }
            && ViewModel.StartDirectChatWithUserCommand.CanExecute(user))
        {
            ViewModel.StartDirectChatWithUserCommand.Execute(user);
        }
    }

    private void OnRoomSelected(object? sender, ChatRoomListItem item)
    {
        Frame?.Navigate(typeof(ChatDetailPage), item, new SuppressNavigationTransitionInfo());
    }
}

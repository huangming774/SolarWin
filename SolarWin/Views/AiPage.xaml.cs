using System.Collections.Specialized;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using SolarWin.ViewModels;
using Windows.System;

namespace SolarWin.Views;

public sealed partial class AiPage : Page
{
    private readonly NotifyCollectionChangedEventHandler _messagesChangedHandler;
    private bool _scrollPending;

    public AiViewModel ViewModel { get; }

    public AiPage()
    {
        NavigationCacheMode = NavigationCacheMode.Enabled;
        ViewModel = App.Services.GetRequiredService<AiViewModel>();
        InitializeComponent();
        // AiViewModel is a singleton — subscribing from the constructor without a
        // matching unsubscribe rooted every visited page's visual tree forever.
        _messagesChangedHandler = (_, _) =>
        {
            UpdateEmptyState();
            ScheduleScrollToBottom();
        };
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        SyncApiKeyBox();
        UpdateEmptyState();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.LoadSettingsFromStore();
        SyncApiKeyBox();
        ViewModel.Messages.CollectionChanged -= _messagesChangedHandler;
        ViewModel.Messages.CollectionChanged += _messagesChangedHandler;
        UpdateEmptyState();

        // Rooms may have changed while the user was elsewhere.
        if (ViewModel.AllowLocalChat)
        {
            ViewModel.RefreshRoomsCommand.Execute(null);
        }

        // A quick action queued from chat detail runs as soon as the user lands here.
        _ = ViewModel.RunQueuedActionAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _scrollPending = false;
        ViewModel.Messages.CollectionChanged -= _messagesChangedHandler;
    }

    private void ScheduleScrollToBottom()
    {
        if (_scrollPending || ViewModel.Messages.Count == 0)
        {
            return;
        }

        _scrollPending = true;
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _scrollPending = false;
            if (!IsLoaded)
            {
                return;
            }

            ScrollToBottom();
        }))
        {
            _scrollPending = false;
        }
    }

    private void SyncApiKeyBox()
    {
        try
        {
            if (ApiKeyBox is not null && ApiKeyBox.Password != ViewModel.ApiKey)
            {
                ApiKeyBox.Password = ViewModel.ApiKey ?? string.Empty;
            }
        }
        catch
        {
            // PasswordBox may not be ready
        }
    }

    private void ApiKeyBox_OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox box)
        {
            ViewModel.ApiKey = box.Password ?? string.Empty;
        }
    }

    private void DraftBox_OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        var ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        if (ctrl.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)
            && ViewModel.SendCommand.CanExecute(null))
        {
            ViewModel.SendCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void ScrollToBottom()
    {
        try
        {
            if (MessageList.Items.Count == 0)
            {
                return;
            }

            MessageList.ScrollIntoView(MessageList.Items[^1]);
        }
        catch
        {
            // ignore
        }
    }

    private void UpdateEmptyState()
    {
        if (EmptyState is not null)
        {
            EmptyState.Visibility = ViewModel.Messages.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }
}

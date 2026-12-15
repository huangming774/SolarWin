using System.Windows.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SolarWin.Controls;

public sealed partial class PageStateOverlay : UserControl
{
    public static readonly DependencyProperty IsLoadingProperty =
        DependencyProperty.Register(nameof(IsLoading), typeof(bool), typeof(PageStateOverlay),
            new PropertyMetadata(false, OnStateChanged));

    public static readonly DependencyProperty IsEmptyProperty =
        DependencyProperty.Register(nameof(IsEmpty), typeof(bool), typeof(PageStateOverlay),
            new PropertyMetadata(false, OnStateChanged));

    public static readonly DependencyProperty HasErrorProperty =
        DependencyProperty.Register(nameof(HasError), typeof(bool), typeof(PageStateOverlay),
            new PropertyMetadata(false, OnStateChanged));

    public static readonly DependencyProperty LoadingMessageProperty =
        DependencyProperty.Register(nameof(LoadingMessage), typeof(string), typeof(PageStateOverlay),
            new PropertyMetadata("加载中…", OnTextChanged));

    public static readonly DependencyProperty EmptyMessageProperty =
        DependencyProperty.Register(nameof(EmptyMessage), typeof(string), typeof(PageStateOverlay),
            new PropertyMetadata("暂无内容", OnTextChanged));

    public static readonly DependencyProperty ErrorMessageProperty =
        DependencyProperty.Register(nameof(ErrorMessage), typeof(string), typeof(PageStateOverlay),
            new PropertyMetadata("出错了", OnTextChanged));

    public static readonly DependencyProperty RetryCommandProperty =
        DependencyProperty.Register(nameof(RetryCommand), typeof(ICommand), typeof(PageStateOverlay),
            new PropertyMetadata(null, OnRetryCommandChanged));

    public PageStateOverlay()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateVisualState();
        Unloaded += (_, _) => LoadingRing.IsActive = false;
        UpdateVisualState();
    }

    public bool IsLoading
    {
        get => (bool)GetValue(IsLoadingProperty);
        set => SetValue(IsLoadingProperty, value);
    }

    public bool IsEmpty
    {
        get => (bool)GetValue(IsEmptyProperty);
        set => SetValue(IsEmptyProperty, value);
    }

    public bool HasError
    {
        get => (bool)GetValue(HasErrorProperty);
        set => SetValue(HasErrorProperty, value);
    }

    public string LoadingMessage
    {
        get => (string)GetValue(LoadingMessageProperty);
        set => SetValue(LoadingMessageProperty, value);
    }

    public string EmptyMessage
    {
        get => (string)GetValue(EmptyMessageProperty);
        set => SetValue(EmptyMessageProperty, value);
    }

    public string ErrorMessage
    {
        get => (string)GetValue(ErrorMessageProperty);
        set => SetValue(ErrorMessageProperty, value);
    }

    public ICommand? RetryCommand
    {
        get => (ICommand?)GetValue(RetryCommandProperty);
        set => SetValue(RetryCommandProperty, value);
    }

    private static void OnRetryCommandChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PageStateOverlay overlay)
        {
            overlay.UpdateRetryButton();
        }
    }

    private void UpdateRetryButton()
    {
        RetryButton.Command = RetryCommand;
        RetryButton.Visibility = RetryCommand is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void OnStateChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PageStateOverlay overlay)
        {
            overlay.UpdateVisualState();
        }
    }

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PageStateOverlay overlay)
        {
            overlay.LoadingText.Text = overlay.LoadingMessage;
            overlay.EmptyText.Text = overlay.EmptyMessage;
            overlay.ErrorText.Text = string.IsNullOrWhiteSpace(overlay.ErrorMessage) ? "出错了" : overlay.ErrorMessage;
        }
    }

    private void UpdateVisualState()
    {
        // Priority: loading > error > empty
        var showLoading = IsLoading;
        var showError = !IsLoading && HasError;
        var showEmpty = !IsLoading && !HasError && IsEmpty;

        LoadingRing.IsActive = showLoading && IsLoaded;
        LoadingPanel.Visibility = showLoading ? Visibility.Visible : Visibility.Collapsed;
        ErrorPanel.Visibility = showError ? Visibility.Visible : Visibility.Collapsed;
        EmptyPanel.Visibility = showEmpty ? Visibility.Visible : Visibility.Collapsed;

        var visible = showLoading || showError || showEmpty;
        Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        IsHitTestVisible = visible;

        if (!string.Equals(LoadingText.Text, LoadingMessage, StringComparison.Ordinal))
        {
            LoadingText.Text = LoadingMessage;
        }

        if (!string.Equals(EmptyText.Text, EmptyMessage, StringComparison.Ordinal))
        {
            EmptyText.Text = EmptyMessage;
        }

        var errorText = string.IsNullOrWhiteSpace(ErrorMessage) ? "出错了" : ErrorMessage;
        if (!string.Equals(ErrorText.Text, errorText, StringComparison.Ordinal))
        {
            ErrorText.Text = errorText;
        }

        UpdateRetryButton();
    }
}

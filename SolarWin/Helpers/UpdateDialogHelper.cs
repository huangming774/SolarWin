using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SolarWin.Services;
using Windows.System;

namespace SolarWin.Helpers;

/// <summary>Presents a consistent Fluent dialog when a newer GitHub Release is available.</summary>
public static class UpdateDialogHelper
{
    private static readonly SemaphoreSlim DialogGate = new(1, 1);

    public static async Task ShowUpdateAvailableDialogAsync(
        XamlRoot xamlRoot,
        GitHubUpdateCheckResult result,
        bool allowSkip)
    {
        if (!result.HasUpdate || string.IsNullOrWhiteSpace(result.LatestVersion))
        {
            return;
        }

        if (!await DialogGate.WaitAsync(0).ConfigureAwait(true))
        {
            return;
        }

        try
        {
            var bodyPanel = new StackPanel
            {
                Spacing = 12,
                MinWidth = 360,
                MaxWidth = 460,
            };

            var summaryText = $"当前版本 v{result.CurrentVersion}  →  最新版本 {result.LatestVersion}";
            if (result.PublishedAt is { } published)
            {
                summaryText += $"（发布于 {published.ToLocalTime():yyyy-MM-dd}）";
            }

            bodyPanel.Children.Add(new TextBlock
            {
                Text = summaryText,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.WrapWholeWords,
            });

            if (!string.IsNullOrWhiteSpace(result.MatchingAssetName))
            {
                var sizePart = string.IsNullOrWhiteSpace(result.FormattedAssetSize)
                    ? string.Empty
                    : $"（{result.FormattedAssetSize}）";
                var assetLine = new TextBlock
                {
                    Text = $"推荐安装包：{result.MatchingAssetName}{sizePart}",
                    Opacity = 0.72,
                    TextWrapping = TextWrapping.WrapWholeWords,
                };
                if (Application.Current.Resources.TryGetValue("CaptionTextBlockStyle", out var captionObj)
                    && captionObj is Style captionStyle)
                {
                    assetLine.Style = captionStyle;
                }

                bodyPanel.Children.Add(assetLine);
            }

            var notesText = string.IsNullOrWhiteSpace(result.ReleaseNotes)
                ? "本次更新未附带详细说明，可点击下方链接前往 GitHub 发布页查看。"
                : result.ReleaseNotes!;

            var notesBlock = new TextBlock
            {
                Text = notesText,
                TextWrapping = TextWrapping.WrapWholeWords,
                IsTextSelectionEnabled = true,
            };

            var notesScroll = new ScrollViewer
            {
                MaxHeight = 240,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = notesBlock,
            };

            var notesBorder = new Border
            {
                Padding = new Thickness(12, 10, 12, 10),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Child = notesScroll,
            };

            if (Application.Current.Resources.TryGetValue("LayerFillColorDefaultBrush", out var bg)
                && bg is Brush bgBrush)
            {
                notesBorder.Background = bgBrush;
            }

            if (Application.Current.Resources.TryGetValue("CardStrokeColorDefaultBrush", out var border)
                && border is Brush borderBrush)
            {
                notesBorder.BorderBrush = borderBrush;
            }

            bodyPanel.Children.Add(notesBorder);

            var releasePageUrl = string.IsNullOrWhiteSpace(result.ReleasePageUrl)
                ? GitHubUpdateService.RepositoryReleasesUrl
                : result.ReleasePageUrl!;

            if (Uri.TryCreate(releasePageUrl, UriKind.Absolute, out var releaseUri))
            {
                bodyPanel.Children.Add(new HyperlinkButton
                {
                    Content = "在 GitHub 查看完整发布页",
                    NavigateUri = releaseUri,
                    Padding = new Thickness(0, 2, 0, 2),
                });
            }

            var dialog = new ContentDialog
            {
                XamlRoot = xamlRoot,
                Title = $"发现新版本 {result.LatestVersion}",
                Content = bodyPanel,
                PrimaryButtonText = !string.IsNullOrWhiteSpace(result.MatchingAssetUrl) ? "下载更新" : "前往发布页",
                SecondaryButtonText = allowSkip ? "忽略此版本" : string.Empty,
                CloseButtonText = allowSkip ? "稍后再说" : "关闭",
                DefaultButton = ContentDialogButton.Primary,
            };

            var choice = await dialog.ShowSafeAsync();
            if (choice == ContentDialogResult.Primary)
            {
                if (Uri.TryCreate(result.PreferredOpenUrl, UriKind.Absolute, out var targetUri))
                {
                    await Launcher.LaunchUriAsync(targetUri);
                }
            }
            else if (allowSkip && choice == ContentDialogResult.Secondary)
            {
                AppSettings.SkippedUpdateVersion = result.LatestVersion;
            }
        }
        catch
        {
            // Ignore if another ContentDialog is currently open or window is tearing down.
        }
        finally
        {
            DialogGate.Release();
        }
    }
}

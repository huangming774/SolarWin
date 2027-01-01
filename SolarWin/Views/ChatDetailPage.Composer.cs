using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;
using SolarWin.ViewModels;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace SolarWin.Views;

public sealed partial class ChatDetailPage
{
    private MediaPlayer? _voiceMediaPlayer;
    private MediaSource? _voiceMediaSource;
    private MessageItemViewModel? _playingVoiceItem;
    private string? _playingAudioAttachmentKey;
    private CancellationTokenSource? _voicePlayCts;

    // —— Pending Attachment / Embed Chip Actions & Cloud File Grid ——

    private void RemovePendingEmbed_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ChatComposeEmbed embed }
            && ViewModel.RemovePendingEmbedCommand.CanExecute(embed))
        {
            ViewModel.RemovePendingEmbedCommand.Execute(embed);
        }
    }

    private void RemovePendingAttachment_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ChatPendingAttachmentItem item }
            && ViewModel.RemovePendingAttachmentCommand.CanExecute(item))
        {
            ViewModel.RemovePendingAttachmentCommand.Execute(item);
        }
    }

    private async void CloudPickerFile_OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CloudDrivePickerFileItem item)
        {
            await ViewModel.ActivateCloudPickerItemAsync(item);
        }
    }

    // —— Tab 1 (附件): 4 Local Upload Buttons (Photos, Videos, Audio, Any File) ——

    private async void PickPhoto_OnClick(object sender, RoutedEventArgs e)
    {
        await PickAndUploadMultipleFilesAsync(
            PickerLocationId.PicturesLibrary,
            PickerViewMode.Thumbnail,
            (string[])[".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".heic", ".avif"]);
    }

    private async void PickVideo_OnClick(object sender, RoutedEventArgs e)
    {
        await PickAndUploadMultipleFilesAsync(
            PickerLocationId.VideosLibrary,
            PickerViewMode.Thumbnail,
            (string[])[".mp4", ".mov", ".mkv", ".webm", ".avi", ".m4v"]);
    }

    private async void PickAudio_OnClick(object sender, RoutedEventArgs e)
    {
        await PickAndUploadMultipleFilesAsync(
            PickerLocationId.MusicLibrary,
            PickerViewMode.List,
            (string[])[".mp3", ".wav", ".m4a", ".flac", ".ogg", ".opus", ".aac"]);
    }

    private async void PickGeneralFile_OnClick(object sender, RoutedEventArgs e)
    {
        await PickAndUploadMultipleFilesAsync(
            PickerLocationId.DocumentsLibrary,
            PickerViewMode.List,
            (string[])["*"]);
    }

    private async Task PickAndUploadMultipleFilesAsync(
        PickerLocationId startLocation,
        PickerViewMode viewMode,
        IReadOnlyList<string> extensions)
    {
        IReadOnlyList<Windows.Storage.StorageFile>? files;
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = startLocation,
                ViewMode = viewMode,
            };
            var hwnd = WindowNative.GetWindowHandle(App.Window);
            InitializeWithWindow.Initialize(picker, hwnd);
            foreach (var ext in extensions)
            {
                picker.FileTypeFilter.Add(ext);
            }

            files = await picker.PickMultipleFilesAsync();
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            ViewModel.ErrorMessage = ex.Message;
            return;
        }

        if (files is null || files.Count == 0)
        {
            return;
        }

        foreach (var file in files)
        {
            try
            {
                var props = await file.GetBasicPropertiesAsync();
                await using var stream = await file.OpenStreamForReadAsync();
                var mime = ResolveExtendedContentType(file.Name, file.ContentType);
                await ViewModel.AttachLocalMediaAsync(stream, file.Name, mime, (long)props.Size);
            }
            catch (Exception ex)
            {
                ViewModel.ErrorMessage = ex.Message;
                break;
            }
        }
    }

    private static string ResolveExtendedContentType(string fileName, string? contentType)
    {
        if (!string.IsNullOrWhiteSpace(contentType)
            && !string.Equals(contentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            return contentType;
        }

        return Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".heic" => "image/heic",
            ".avif" => "image/avif",
            ".mp4" or ".m4v" => "video/mp4",
            ".mov" => "video/quicktime",
            ".mkv" => "video/x-matroska",
            ".webm" => "video/webm",
            ".avi" => "video/x-msvideo",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".m4a" => "audio/mp4",
            ".flac" => "audio/flac",
            ".ogg" => "audio/ogg",
            ".opus" => "audio/opus",
            ".aac" => "audio/aac",
            ".pdf" => "application/pdf",
            ".zip" => "application/zip",
            ".json" => "application/json",
            ".txt" or ".md" => "text/plain",
            _ => "application/octet-stream",
        };
    }

    // —— Tab 0 (功能): 1. Survey Dialog ——

    private async void ComposeSurvey_OnClick(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null) return;
        var api = App.Services.GetRequiredService<ISolarApiClient>();

        List<SnSurvey> mySurveys = [];
        try
        {
            mySurveys = await api.GetMySurveysAsync();
            if (mySurveys.Count == 0)
            {
                mySurveys = await api.GetSurveysAsync(0, 20);
            }
        }
        catch
        {
            // Fall back to creation mode if listing fails.
        }

        var modeCombo = new ComboBox
        {
            Header = "方式",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "选择已有问卷", "快速新建并发布问卷" },
            SelectedIndex = mySurveys.Count > 0 ? 0 : 1,
        };

        var existingCombo = new ComboBox
        {
            Header = "选择问卷",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = mySurveys.Select(static s => $"{s.DisplayTitle}（{s.StatusLabel} · {s.AnswersCount} 票）").ToList(),
            SelectedIndex = mySurveys.Count > 0 ? 0 : -1,
            PlaceholderText = mySurveys.Count == 0 ? "暂无可用问卷，请切换至新建" : "请选择问卷",
        };

        var titleBox = new TextBox { Header = "问卷标题", PlaceholderText = "例如：周末聚会时间投票" };
        var descBox = new TextBox
        {
            Header = "补充说明（可选）",
            PlaceholderText = "填写投票背景或说明…",
            AcceptsReturn = true,
            MinHeight = 64,
            TextWrapping = TextWrapping.Wrap,
        };
        var anonCheck = new CheckBox { Content = "匿名参与", IsChecked = false };
        var createPanel = new StackPanel
        {
            Spacing = 10,
            Children = { titleBox, descBox, anonCheck },
        };

        void SyncSurveyMode()
        {
            var pickExisting = modeCombo.SelectedIndex == 0;
            existingCombo.Visibility = pickExisting ? Visibility.Visible : Visibility.Collapsed;
            createPanel.Visibility = pickExisting ? Visibility.Collapsed : Visibility.Visible;
        }

        modeCombo.SelectionChanged += (_, _) => SyncSurveyMode();
        SyncSurveyMode();

        var errorText = CreateDialogErrorBlock();
        var root = new StackPanel
        {
            Spacing = 12,
            MinWidth = 380,
            Children = { modeCombo, existingCombo, createPanel, errorText },
        };

        var dialog = new ContentDialog
        {
            Title = "发送 Survey 问卷",
            Content = root,
            PrimaryButtonText = "附加到消息",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        SnSurvey? chosenSurvey = null;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            errorText.Text = string.Empty;
            if (modeCombo.SelectedIndex == 0)
            {
                var idx = existingCombo.SelectedIndex;
                if (idx < 0 || idx >= mySurveys.Count)
                {
                    errorText.Text = "请选择一个已有问卷，或切换为新建问卷。";
                    args.Cancel = true;
                    return;
                }

                chosenSurvey = mySurveys[idx];
                return;
            }

            if (string.IsNullOrWhiteSpace(titleBox.Text))
            {
                errorText.Text = "请输入问卷标题。";
                args.Cancel = true;
                return;
            }

            var deferral = args.GetDeferral();
            try
            {
                var created = await api.CreateSurveyAsync(new SurveyRequest
                {
                    Title = titleBox.Text.Trim(),
                    Description = string.IsNullOrWhiteSpace(descBox.Text) ? null : descBox.Text.Trim(),
                    IsAnonymous = anonCheck.IsChecked == true,
                });
                try
                {
                    await api.PublishSurveyAsync(created.Id);
                    created.PublishedAt ??= DateTimeOffset.UtcNow;
                }
                catch
                {
                    // Draft surveys can still be attached if auto-publish is restricted.
                }

                chosenSurvey = created;
            }
            catch (Exception ex)
            {
                errorText.Text = "创建问卷失败：" + ((ex as SolarApiException)?.ApiMessage ?? ex.Message);
                args.Cancel = true;
            }
            finally
            {
                deferral.Complete();
            }
        };

        if (await dialog.ShowSafeAsync() == ContentDialogResult.Primary && chosenSurvey is not null)
        {
            if (ViewModel.SetOrReplacePendingEmbed(ChatComposerRules.BuildSurveyEmbed(chosenSurvey)))
            {
                DraftBox?.Focus(FocusState.Programmatic);
            }
        }
    }

    // —— Tab 0 (功能): 2. 支票 (Wallet Fund / Check) Dialog ——

    private async void ComposeFund_OnClick(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null) return;
        var api = App.Services.GetRequiredService<ISolarApiClient>();

        SnWallet? wallet = null;
        WalletPinStatusResponse pinStatus = new();
        List<SnWalletFund> existingFunds = [];
        try
        {
            var walletTask = api.GetWalletAsync();
            var pinTask = api.GetWalletPinStatusAsync();
            var fundsTask = api.GetWalletFundsAsync(0, 15);
            await Task.WhenAll(walletTask, pinTask, fundsTask);
            wallet = walletTask.Result;
            pinStatus = pinTask.Result;
            existingFunds = fundsTask.Result
                .Where(static f => !f.IsRaising && f.Status is 0 or 1)
                .ToList();
        }
        catch (Exception ex)
        {
            _toast.Error("加载钱包信息失败：" + ((ex as SolarApiException)?.ApiMessage ?? ex.Message));
            return;
        }

        var pockets = wallet?.Pockets?.Where(static p => !string.IsNullOrWhiteSpace(p.Currency)).ToList() ?? [];
        var modeCombo = new ComboBox
        {
            Header = "支票来源",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "创建新支票", "选择已有未领完支票" },
            SelectedIndex = pockets.Count > 0 ? 0 : (existingFunds.Count > 0 ? 1 : 0),
        };

        var existingFundCombo = new ComboBox
        {
            Header = "已有支票",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = existingFunds.Select(static f => f.SummaryLabel).ToList(),
            SelectedIndex = existingFunds.Count > 0 ? 0 : -1,
            PlaceholderText = existingFunds.Count == 0 ? "暂无未领完支票" : "选择支票",
        };

        var currencyCombo = new ComboBox
        {
            Header = "币种账户",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            DisplayMemberPath = nameof(SnWalletPocket.DisplayName),
            ItemsSource = pockets,
            SelectedIndex = pockets.Count > 0 ? 0 : -1,
        };

        var amountBox = new NumberBox
        {
            Header = "总金额",
            Minimum = 0.01,
            Value = 10,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };

        var splitsBox = new NumberBox
        {
            Header = "领取份数",
            Minimum = 1,
            Maximum = 100,
            Value = 1,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };

        var splitTypeCombo = new ComboBox
        {
            Header = "分配方式",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "平均分配（均分）", "拼手气（随机金额）" },
            SelectedIndex = 0,
        };

        var messageBox = new TextBox
        {
            Header = "支票寄语（可选）",
            PlaceholderText = "恭喜发财，大吉大利",
        };

        var pinBox = new PasswordBox
        {
            Header = "6 位钱包 PIN 码",
            MaxLength = 6,
            PlaceholderText = "输入 6 位数字支付密码",
            Visibility = pinStatus.ValidationRequired ? Visibility.Visible : Visibility.Collapsed,
        };

        var createPanel = new StackPanel
        {
            Spacing = 10,
            Children = { currencyCombo, amountBox, splitsBox, splitTypeCombo, messageBox, pinBox },
        };

        void SyncFundMode()
        {
            var createNew = modeCombo.SelectedIndex == 0;
            createPanel.Visibility = createNew ? Visibility.Visible : Visibility.Collapsed;
            existingFundCombo.Visibility = createNew ? Visibility.Collapsed : Visibility.Visible;
        }

        modeCombo.SelectionChanged += (_, _) => SyncFundMode();
        SyncFundMode();

        var errorText = CreateDialogErrorBlock();
        var root = new ScrollViewer
        {
            MaxHeight = 460,
            Content = new StackPanel
            {
                Spacing = 10,
                MinWidth = 380,
                Children = { modeCombo, existingFundCombo, createPanel, errorText },
            },
        };

        var dialog = new ContentDialog
        {
            Title = "发送支票",
            Content = root,
            PrimaryButtonText = "附加支票",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        SnWalletFund? selectedFund = null;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            errorText.Text = string.Empty;
            if (modeCombo.SelectedIndex == 1)
            {
                var idx = existingFundCombo.SelectedIndex;
                if (idx < 0 || idx >= existingFunds.Count)
                {
                    errorText.Text = "请选择一张已有支票。";
                    args.Cancel = true;
                    return;
                }

                selectedFund = existingFunds[idx];
                return;
            }

            if (wallet is null || currencyCombo.SelectedItem is not SnWalletPocket pocket || string.IsNullOrWhiteSpace(pocket.Currency))
            {
                errorText.Text = "当前没有可用的付款钱包币种。";
                args.Cancel = true;
                return;
            }

            if (double.IsNaN(amountBox.Value) || amountBox.Value <= 0)
            {
                errorText.Text = "请输入大于 0 的支票总金额。";
                args.Cancel = true;
                return;
            }

            var totalAmt = decimal.Round(Convert.ToDecimal(amountBox.Value), 2);
            if (totalAmt > pocket.AvailableAmount)
            {
                errorText.Text = $"余额不足（当前可用 {pocket.AvailableAmount:0.##} {pocket.CurrencyShort}）。";
                args.Cancel = true;
                return;
            }

            if (pinStatus.ValidationRequired
                && (pinBox.Password.Length != 6 || pinBox.Password.Any(static c => !char.IsDigit(c))))
            {
                errorText.Text = "请输入 6 位数字钱包 PIN 码。";
                args.Cancel = true;
                return;
            }

            var deferral = args.GetDeferral();
            try
            {
                var req = new CreateWalletFundRequest
                {
                    Currency = pocket.Currency,
                    TotalAmount = totalAmt,
                    AmountOfSplits = Math.Max(1, (int)Math.Round(double.IsNaN(splitsBox.Value) ? 1 : splitsBox.Value)),
                    SplitType = splitTypeCombo.SelectedIndex == 1 ? 1 : 0,
                    Message = string.IsNullOrWhiteSpace(messageBox.Text) ? null : messageBox.Text.Trim(),
                    PinCode = pinStatus.ValidationRequired ? pinBox.Password : null,
                    PayerWalletId = wallet.Id,
                    IsOpen = true,
                };

                var created = await api.CreateWalletFundAsync(req);
                if (created.Status != 0)
                {
                    var order = await api.CreateWalletFundOrderAsync(created.Id);
                    await api.PayWalletOrderAsync(order.Id, new PayWalletOrderRequest
                    {
                        PinCode = req.PinCode,
                        PayerWalletId = order.PayerWalletId ?? wallet.Id,
                    });
                    created = await api.GetWalletFundAsync(created.Id);
                }

                selectedFund = created;
            }
            catch (Exception ex)
            {
                errorText.Text = "创建支票失败：" + ((ex as SolarApiException)?.ApiMessage ?? ex.Message);
                args.Cancel = true;
            }
            finally
            {
                deferral.Complete();
            }
        };

        if (await dialog.ShowSafeAsync() == ContentDialogResult.Primary && selectedFund is not null)
        {
            if (ViewModel.SetOrReplacePendingEmbed(ChatComposerRules.BuildFundEmbed(selectedFund)))
            {
                DraftBox?.Focus(FocusState.Programmatic);
            }
        }
    }

    // —— Tab 0 (功能): 3. 位置 (Location) Dialog ——

    private async void ComposeLocation_OnClick(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null) return;
        var api = App.Services.GetRequiredService<ISolarApiClient>();

        var nameBox = new TextBox { Header = "位置名称", PlaceholderText = "例如：东京塔 / 学校图书馆" };
        var addressBox = new TextBox { Header = "详细地址（可选）", PlaceholderText = "城市、街道或门牌地址" };
        var latBox = new TextBox { Header = "纬度 (Latitude，可选)", PlaceholderText = "例如：35.658581" };
        var lonBox = new TextBox { Header = "经度 (Longitude，可选)", PlaceholderText = "例如：139.745433" };
        var coordsGrid = new Grid { ColumnSpacing = 10 };
        coordsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        coordsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(lonBox, 1);
        coordsGrid.Children.Add(latBox);
        coordsGrid.Children.Add(lonBox);

        var errorText = CreateDialogErrorBlock();
        var autoLocateBtn = new Button
        {
            Content = "自动填入当前城市大致位置（IP 地理信息）",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(8),
        };

        autoLocateBtn.Click += async (_, _) =>
        {
            try
            {
                autoLocateBtn.IsEnabled = false;
                errorText.Text = string.Empty;
                var geo = await api.GetIpGeoAsync();
                if (geo is null)
                {
                    errorText.Text = "未能获取当前网络地理信息，请手动填写。";
                    return;
                }

                if (string.IsNullOrWhiteSpace(nameBox.Text))
                {
                    nameBox.Text = geo.City ?? geo.Subdivision ?? geo.Country ?? "当前城市";
                }

                var addrParts = new[] { geo.Country, geo.Subdivision, geo.City }
                    .Where(static s => !string.IsNullOrWhiteSpace(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase);
                addressBox.Text = string.Join(" · ", addrParts);

                if (geo.Latitude is { } lat && geo.Longitude is { } lon)
                {
                    latBox.Text = lat.ToString("0.######", CultureInfo.InvariantCulture);
                    lonBox.Text = lon.ToString("0.######", CultureInfo.InvariantCulture);
                }
            }
            catch (Exception ex)
            {
                errorText.Text = "定位获取失败：" + ((ex as SolarApiException)?.ApiMessage ?? ex.Message);
            }
            finally
            {
                autoLocateBtn.IsEnabled = true;
            }
        };

        var root = new StackPanel
        {
            Spacing = 10,
            MinWidth = 380,
            Children = { autoLocateBtn, nameBox, addressBox, coordsGrid, errorText },
        };

        var dialog = new ContentDialog
        {
            Title = "分享位置",
            Content = root,
            PrimaryButtonText = "附加位置",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        string? resolvedWkt = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            errorText.Text = string.Empty;
            var hasLat = !string.IsNullOrWhiteSpace(latBox.Text);
            var hasLon = !string.IsNullOrWhiteSpace(lonBox.Text);

            if (hasLat || hasLon)
            {
                if (!double.TryParse(latBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)
                    || !double.TryParse(lonBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)
                    || !double.IsFinite(lat)
                    || !double.IsFinite(lon)
                    || lat is < -90 or > 90
                    || lon is < -180 or > 180)
                {
                    errorText.Text = "请输入有效的纬度（-90 ~ 90）和经度（-180 ~ 180）。";
                    args.Cancel = true;
                    return;
                }

                resolvedWkt = ChatComposerRules.FormatPointWkt(lat, lon);
            }

            if (string.IsNullOrWhiteSpace(nameBox.Text)
                && string.IsNullOrWhiteSpace(addressBox.Text)
                && string.IsNullOrWhiteSpace(resolvedWkt))
            {
                errorText.Text = "请至少填写位置名称、地址或经纬度中的一项。";
                args.Cancel = true;
            }
        };

        if (await dialog.ShowSafeAsync() == ContentDialogResult.Primary)
        {
            var embed = ChatComposerRules.BuildLocationEmbed(nameBox.Text, addressBox.Text, resolvedWkt);
            if (ViewModel.SetOrReplacePendingEmbed(embed))
            {
                DraftBox?.Focus(FocusState.Programmatic);
            }
        }
    }

    // —— Tab 0 (功能): 4. 日程 (Calendar Event) Dialog ——

    private async void ComposeCalendarEvent_OnClick(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null) return;
        var api = App.Services.GetRequiredService<ISolarApiClient>();

        List<SnUserCalendarEvent> events = [];
        try
        {
            events = await api.GetMyCalendarEventsAsync(
                DateTimeOffset.Now.AddDays(-7),
                DateTimeOffset.Now.AddDays(120));
        }
        catch
        {
            // Fall back to create mode.
        }

        var modeCombo = new ComboBox
        {
            Header = "方式",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "选择我的日程", "新建日程并分享" },
            SelectedIndex = events.Count > 0 ? 0 : 1,
        };

        var existingCombo = new ComboBox
        {
            Header = "选择日程",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = events.Select(static ev =>
            {
                var t = ev.StartTime?.ToLocalTime().ToString("MM-dd HH:mm") ?? "未定时间";
                return $"{ev.Title ?? "未命名日程"}（{t}）";
            }).ToList(),
            SelectedIndex = events.Count > 0 ? 0 : -1,
            PlaceholderText = events.Count == 0 ? "近期暂无日程，请切换至新建" : "选择日程",
        };

        var titleBox = new TextBox { Header = "日程标题", PlaceholderText = "例如：周末联机 / 项目评审" };
        var datePicker = new DatePicker { Header = "开始日期", Date = DateTimeOffset.Now };
        var timePicker = new TimePicker { Header = "开始时间", Time = DateTimeOffset.Now.TimeOfDay };
        var allDayCheck = new CheckBox { Content = "全天日程" };
        var locationBox = new TextBox { Header = "地点（可选）", PlaceholderText = "线上语音室 / 咖啡厅" };
        var descBox = new TextBox
        {
            Header = "备注（可选）",
            AcceptsReturn = true,
            MinHeight = 56,
            TextWrapping = TextWrapping.Wrap,
        };

        var createPanel = new StackPanel
        {
            Spacing = 10,
            Children = { titleBox, datePicker, timePicker, allDayCheck, locationBox, descBox },
        };

        void SyncCalendarMode()
        {
            var pickExisting = modeCombo.SelectedIndex == 0;
            existingCombo.Visibility = pickExisting ? Visibility.Visible : Visibility.Collapsed;
            createPanel.Visibility = pickExisting ? Visibility.Collapsed : Visibility.Visible;
        }

        modeCombo.SelectionChanged += (_, _) => SyncCalendarMode();
        SyncCalendarMode();

        var errorText = CreateDialogErrorBlock();
        var root = new ScrollViewer
        {
            MaxHeight = 460,
            Content = new StackPanel
            {
                Spacing = 10,
                MinWidth = 380,
                Children = { modeCombo, existingCombo, createPanel, errorText },
            },
        };

        var dialog = new ContentDialog
        {
            Title = "分享日程",
            Content = root,
            PrimaryButtonText = "附加日程",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        SnUserCalendarEvent? chosenEvent = null;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            errorText.Text = string.Empty;
            if (modeCombo.SelectedIndex == 0)
            {
                var idx = existingCombo.SelectedIndex;
                if (idx < 0 || idx >= events.Count)
                {
                    errorText.Text = "请选择一个日程，或切换为新建日程。";
                    args.Cancel = true;
                    return;
                }

                chosenEvent = events[idx];
                return;
            }

            if (string.IsNullOrWhiteSpace(titleBox.Text))
            {
                errorText.Text = "请输入日程标题。";
                args.Cancel = true;
                return;
            }

            var deferral = args.GetDeferral();
            try
            {
                var d = datePicker.Date;
                var t = allDayCheck.IsChecked == true ? TimeSpan.Zero : timePicker.Time;
                var start = new DateTimeOffset(d.Year, d.Month, d.Day, t.Hours, t.Minutes, 0, d.Offset);
                chosenEvent = await api.CreateCalendarEventAsync(new CreateCalendarEventRequest
                {
                    Title = titleBox.Text.Trim(),
                    Location = string.IsNullOrWhiteSpace(locationBox.Text) ? null : locationBox.Text.Trim(),
                    Description = string.IsNullOrWhiteSpace(descBox.Text) ? null : descBox.Text.Trim(),
                    StartTime = start,
                    EndTime = allDayCheck.IsChecked == true ? start.AddDays(1) : start.AddHours(1),
                    IsAllDay = allDayCheck.IsChecked == true,
                    Visibility = 1,
                });
            }
            catch (Exception ex)
            {
                errorText.Text = "创建日程失败：" + ((ex as SolarApiException)?.ApiMessage ?? ex.Message);
                args.Cancel = true;
            }
            finally
            {
                deferral.Complete();
            }
        };

        if (await dialog.ShowSafeAsync() == ContentDialogResult.Primary && chosenEvent is not null)
        {
            if (ViewModel.SetOrReplacePendingEmbed(ChatComposerRules.BuildCalendarEventEmbed(chosenEvent)))
            {
                DraftBox?.Focus(FocusState.Programmatic);
            }
        }
    }

    // —— Tab 0 (功能): 5. 作品状态 (Pulsar Work Status) Dialog ——

    private static readonly (string Key, string Label)[] PulsarDomains =
    [
        ("anime", "动画 (Anime)"),
        ("gaming", "游戏 (Gaming)"),
        ("book", "书籍 / 漫画 (Book)"),
        ("literature", "文学 (Literature)"),
        ("music", "音乐 (Music)"),
        ("video", "影视 (Video)"),
    ];

    private static readonly (string Key, string Label)[] PulsarStatuses =
    [
        ("watching", "在看 / 在玩"),
        ("plan_to_watch", "想看 / 想玩"),
        ("completed", "已完成"),
        ("on_hold", "搁置"),
        ("dropped", "抛弃"),
    ];

    private async void ComposeWorkStatus_OnClick(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null) return;
        var api = App.Services.GetRequiredService<ISolarApiClient>();

        var shelfEntries = new List<(PulsarCollection Shelf, PulsarCollectionItem Item, string Label)>();
        try
        {
            var shelves = await api.GetPulsarCollectionsAsync(0, 30);
            foreach (var shelf in shelves)
            {
                if (shelf.Items is not { Count: > 0 }) continue;
                foreach (var item in shelf.Items)
                {
                    var domainLabel = ChatComposerRules.GetPulsarDomainLabel(item.CatalogItem?.Domain ?? shelf.Domain);
                    var statusLabel = ChatComposerRules.GetPulsarStatusLabel(item.Status);
                    var suffix = string.IsNullOrEmpty(statusLabel) ? domainLabel : $"{domainLabel} · {statusLabel}";
                    shelfEntries.Add((shelf, item, $"{item.DisplayTitle}（{suffix}）"));
                }
            }
        }
        catch
        {
            // Pulsar shelf endpoint optional; custom input always works.
        }

        var modeCombo = new ComboBox
        {
            Header = "来源",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "从 Pulsar 书架选择", "自定义填写作品状态" },
            SelectedIndex = shelfEntries.Count > 0 ? 0 : 1,
        };

        var shelfCombo = new ComboBox
        {
            Header = "我的书架作品",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = shelfEntries.Select(static x => x.Label).ToList(),
            SelectedIndex = shelfEntries.Count > 0 ? 0 : -1,
            PlaceholderText = shelfEntries.Count == 0 ? "书架暂无作品，请切换至自定义填写" : "选择书架作品",
        };

        var domainCombo = new ComboBox
        {
            Header = "作品类型",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = PulsarDomains.Select(static d => d.Label).ToList(),
            SelectedIndex = 0,
        };

        var titleBox = new TextBox { Header = "作品名称", PlaceholderText = "例如：葬送的芙莉莲 / 艾尔登法环" };
        var subtitleBox = new TextBox { Header = "副标题 / 原名（可选）", PlaceholderText = "作者、平台或季度说明" };

        var statusCombo = new ComboBox
        {
            Header = "观看 / 游玩状态",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = PulsarStatuses.Select(static s => s.Label).ToList(),
            SelectedIndex = 0,
        };

        var ratingBox = new NumberBox
        {
            Header = "评分（1-10，0 为不评分）",
            Minimum = 0,
            Maximum = 10,
            Value = 0,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };

        var progressBox = new NumberBox
        {
            Header = "当前进度（集/话/章，可选）",
            Minimum = 0,
            Maximum = 99999,
            Value = double.NaN,
            PlaceholderText = "例如：12",
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };

        var noteBox = new TextBox
        {
            Header = "简评 / 吐槽（可选）",
            PlaceholderText = "写一句感想…",
            AcceptsReturn = true,
            MinHeight = 56,
            TextWrapping = TextWrapping.Wrap,
        };

        var customPanel = new StackPanel
        {
            Spacing = 10,
            Children = { domainCombo, titleBox, subtitleBox, statusCombo, ratingBox, progressBox, noteBox },
        };

        void SyncWorkStatusMode()
        {
            var fromShelf = modeCombo.SelectedIndex == 0;
            shelfCombo.Visibility = fromShelf ? Visibility.Visible : Visibility.Collapsed;
            customPanel.Visibility = fromShelf ? Visibility.Collapsed : Visibility.Visible;
        }

        modeCombo.SelectionChanged += (_, _) => SyncWorkStatusMode();
        SyncWorkStatusMode();

        var errorText = CreateDialogErrorBlock();
        var root = new ScrollViewer
        {
            MaxHeight = 470,
            Content = new StackPanel
            {
                Spacing = 10,
                MinWidth = 390,
                Children = { modeCombo, shelfCombo, customPanel, errorText },
            },
        };

        var dialog = new ContentDialog
        {
            Title = "分享作品状态",
            Content = root,
            PrimaryButtonText = "附加卡片",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        ChatComposeEmbed? builtEmbed = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            errorText.Text = string.Empty;
            if (modeCombo.SelectedIndex == 0)
            {
                var idx = shelfCombo.SelectedIndex;
                if (idx < 0 || idx >= shelfEntries.Count)
                {
                    errorText.Text = "请从书架中选择一部作品，或切换至自定义填写。";
                    args.Cancel = true;
                    return;
                }

                var picked = shelfEntries[idx];
                builtEmbed = ChatComposerRules.BuildWorkStatusEmbed(picked.Shelf, picked.Item);
                return;
            }

            if (string.IsNullOrWhiteSpace(titleBox.Text))
            {
                errorText.Text = "请输入作品名称。";
                args.Cancel = true;
                return;
            }

            var domainKey = domainCombo.SelectedIndex >= 0 && domainCombo.SelectedIndex < PulsarDomains.Length
                ? PulsarDomains[domainCombo.SelectedIndex].Key
                : "anime";
            var statusKey = statusCombo.SelectedIndex >= 0 && statusCombo.SelectedIndex < PulsarStatuses.Length
                ? PulsarStatuses[statusCombo.SelectedIndex].Key
                : "watching";
            int? rating = !double.IsNaN(ratingBox.Value) && ratingBox.Value >= 1
                ? (int)Math.Round(ratingBox.Value)
                : null;
            int? progress = !double.IsNaN(progressBox.Value) && progressBox.Value >= 0
                ? (int)Math.Round(progressBox.Value)
                : null;

            builtEmbed = ChatComposerRules.BuildWorkStatusEmbed(
                title: titleBox.Text,
                domain: domainKey,
                status: statusKey,
                rating: rating,
                progress: progress,
                subtitle: subtitleBox.Text,
                note: noteBox.Text);
        };

        if (await dialog.ShowSafeAsync() == ContentDialogResult.Primary && builtEmbed is not null)
        {
            if (ViewModel.SetOrReplacePendingEmbed(builtEmbed))
            {
                DraftBox?.Focus(FocusState.Programmatic);
            }
        }
    }

    // —— Chat Bubble Actions: Voice Playback, File Click & Rich Embed Card Interactions ——

    private async void VoiceMessagePlay_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: MessageItemViewModel item })
        {
            return;
        }

        if (ReferenceEquals(_playingVoiceItem, item) && item.IsPlayingVoice)
        {
            StopAndDisposeVoicePlayer();
            return;
        }

        var mediaUrl = item.VoiceMediaUrl;
        if (string.IsNullOrWhiteSpace(mediaUrl))
        {
            _toast.Warning("该语音消息暂未包含音频地址");
            return;
        }

        StopAndDisposeVoicePlayer();
        var cts = new CancellationTokenSource();
        _voicePlayCts = cts;
        _playingVoiceItem = item;
        item.IsLoadingVoice = true;

        try
        {
            var localPath = await DownloadAuthenticatedAudioToTempAsync(mediaUrl, item.MessageId.ToString("N"), cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            StartMediaPlayerFromFile(localPath, onEnded: () =>
            {
                item.IsPlayingVoice = false;
                item.IsLoadingVoice = false;
                if (ReferenceEquals(_playingVoiceItem, item))
                {
                    _playingVoiceItem = null;
                }
            });

            item.IsLoadingVoice = false;
            item.IsPlayingVoice = true;
        }
        catch (OperationCanceledException)
        {
            item.IsLoadingVoice = false;
            item.IsPlayingVoice = false;
        }
        catch (Exception ex)
        {
            item.IsLoadingVoice = false;
            item.IsPlayingVoice = false;
            _toast.Error("语音播放失败：" + ((ex as SolarApiException)?.ApiMessage ?? ex.Message));
        }
    }

    private async void AttachmentFile_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: MessageAttachmentViewModel att })
        {
            return;
        }

        var url = att.Url;
        if (string.IsNullOrWhiteSpace(url))
        {
            _toast.Warning("文件链接不可用");
            return;
        }

        var ext = Path.GetExtension(att.Name).ToLowerInvariant();
        var isAudio = att.MimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
            || ext is ".mp3" or ".wav" or ".m4a" or ".flac" or ".ogg" or ".opus" or ".aac";

        if (isAudio)
        {
            if (string.Equals(_playingAudioAttachmentKey, url, StringComparison.Ordinal))
            {
                StopAndDisposeVoicePlayer();
                _toast.Show("已停止播放音频");
                return;
            }

            StopAndDisposeVoicePlayer();
            var cts = new CancellationTokenSource();
            _voicePlayCts = cts;
            _playingAudioAttachmentKey = url;
            try
            {
                _toast.Show($"正在缓冲音频：{att.Name}");
                var localPath = await DownloadAuthenticatedAudioToTempAsync(url, att.FileId ?? "audio", cts.Token);
                if (cts.IsCancellationRequested) return;
                StartMediaPlayerFromFile(localPath, onEnded: () => _playingAudioAttachmentKey = null, extHint: ext);
                _toast.Success($"正在播放：{att.Name}（再次点击可停止）");
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _playingAudioAttachmentKey = null;
                _toast.Error("音频播放失败：" + ex.Message);
            }

            return;
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            await Launcher.LaunchUriAsync(uri);
        }
    }

    private async Task<string> DownloadAuthenticatedAudioToTempAsync(
        string url,
        string cacheSeed,
        CancellationToken cancellationToken)
    {
        var cacheDir = Path.Combine(Path.GetTempPath(), "SolarWinVoiceCache");
        Directory.CreateDirectory(cacheDir);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(url)))[..16];
        var ext = Path.GetExtension(new Uri(url, UriKind.RelativeOrAbsolute).IsAbsoluteUri
            ? new Uri(url).AbsolutePath
            : url);
        if (string.IsNullOrWhiteSpace(ext) || ext.Length > 6)
        {
            ext = ".wav";
        }

        var filePath = Path.Combine(cacheDir, $"{cacheSeed}_{hash}{ext}");
        if (!File.Exists(filePath) || new FileInfo(filePath).Length == 0)
        {
            var tempPath = Path.Combine(cacheDir, $"{cacheSeed}_{hash}_{Guid.NewGuid():N}.tmp");
            try
            {
                var api = App.Services.GetRequiredService<ISolarApiClient>();
                await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await api.DownloadToStreamAsync(url, fs, progress: null, cancellationToken);
                    await fs.FlushAsync(cancellationToken);
                }

                File.Move(tempPath, filePath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // Best-effort temp file cleanup.
                }

                throw;
            }

            PruneVoiceCacheDirectoryBestEffort(cacheDir, keepPath: filePath);
        }

        return filePath;
    }

    private static void PruneVoiceCacheDirectoryBestEffort(string cacheDir, string keepPath)
    {
        try
        {
            var files = new DirectoryInfo(cacheDir).GetFiles();
            if (files.Length <= 64)
            {
                return;
            }

            Array.Sort(files, static (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            var toDelete = files.Length - 48;
            for (var i = 0; i < files.Length && toDelete > 0; i++)
            {
                var info = files[i];
                if (string.Equals(info.FullName, keepPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (info.Extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase)
                    && DateTime.UtcNow - info.LastWriteTimeUtc < TimeSpan.FromMinutes(10))
                {
                    continue;
                }

                try
                {
                    info.Delete();
                    toDelete--;
                }
                catch
                {
                    // File may still be open; skip.
                }
            }
        }
        catch
        {
            // Cache pruning is strictly best-effort.
        }
    }

    private void StartMediaPlayerFromFile(string localFilePath, Action onEnded, string? extHint = null)
    {
        _ = extHint;
        DisposeMediaPlayerInstance(
            Interlocked.Exchange(ref _voiceMediaPlayer, null),
            Interlocked.Exchange(ref _voiceMediaSource, null));

        var player = new MediaPlayer();
        var source = MediaSource.CreateFromUri(new Uri(localFilePath));
        _voiceMediaPlayer = player;
        _voiceMediaSource = source;
        var disposed = 0;

        void CompleteAndRelease()
        {
            try
            {
                onEnded();
            }
            finally
            {
                var currentPlayer = Interlocked.CompareExchange(ref _voiceMediaPlayer, null, player);
                MediaSource? currentSource = null;
                if (ReferenceEquals(currentPlayer, player))
                {
                    currentSource = Interlocked.CompareExchange(ref _voiceMediaSource, null, source);
                }

                if (Interlocked.Exchange(ref disposed, 1) == 0)
                {
                    DisposeMediaPlayerInstance(
                        player,
                        ReferenceEquals(currentSource, source) ? source : source);
                }
            }
        }

        void HandleMediaFinished(MediaPlayer sender, object args)
        {
            if (DispatcherQueue is { } dq && dq.TryEnqueue(CompleteAndRelease))
            {
                return;
            }

            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                Interlocked.CompareExchange(ref _voiceMediaPlayer, null, player);
                Interlocked.CompareExchange(ref _voiceMediaSource, null, source);
                DisposeMediaPlayerInstance(player, source);
            }
        }

        player.MediaEnded += HandleMediaFinished;
        player.MediaFailed += HandleMediaFinished;
        player.Source = source;
        player.Play();
    }

    private void StopAndDisposeVoicePlayer()
    {
        var cts = Interlocked.Exchange(ref _voicePlayCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        if (_playingVoiceItem is { } prev)
        {
            prev.IsPlayingVoice = false;
            prev.IsLoadingVoice = false;
            _playingVoiceItem = null;
        }

        _playingAudioAttachmentKey = null;

        DisposeMediaPlayerInstance(
            Interlocked.Exchange(ref _voiceMediaPlayer, null),
            Interlocked.Exchange(ref _voiceMediaSource, null));
    }

    private static void DisposeMediaPlayerInstance(MediaPlayer? player, MediaSource? source)
    {
        if (player is not null)
        {
            try
            {
                player.Pause();
                player.Source = null;
                player.Dispose();
            }
            catch
            {
                // ignore disposal race
            }
        }

        if (source is not null)
        {
            try
            {
                source.Dispose();
            }
            catch
            {
                // ignore disposal race
            }
        }
    }

    private async void MessageEmbedCard_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: MessageEmbedCardViewModel card } || XamlRoot is null)
        {
            return;
        }

        switch (card.Type)
        {
            case "location":
                if (!string.IsNullOrWhiteSpace(card.Info.MapUrl)
                    && Uri.TryCreate(card.Info.MapUrl, UriKind.Absolute, out var mapUri))
                {
                    await Launcher.LaunchUriAsync(mapUri);
                }
                break;

            case "fund":
                if (card.Info.EntityId is { } fundId)
                {
                    await ShowFundEnvelopeDialogAsync(fundId);
                }
                break;

            case "survey":
                if (card.Info.EntityId is { } surveyId)
                {
                    await ShowSurveyParticipateDialogAsync(surveyId);
                }
                break;

            case "calendar_event":
                if (card.Info.EntityId is { } eventId)
                {
                    await ShowCalendarEventDetailDialogAsync(eventId);
                }
                break;

            case "work_status":
                await ShowWorkStatusDetailDialogAsync(card);
                break;
        }
    }

    private async Task ShowFundEnvelopeDialogAsync(Guid fundId)
    {
        if (XamlRoot is null) return;
        var api = App.Services.GetRequiredService<ISolarApiClient>();
        var myAccountId = App.Services.GetRequiredService<IAuthService>().CurrentAccount?.Id;

        SnWalletFund fund;
        try
        {
            fund = await api.GetWalletFundAsync(fundId);
        }
        catch (Exception ex)
        {
            _toast.Error("无法加载支票详情：" + ((ex as SolarApiException)?.ApiMessage ?? ex.Message));
            return;
        }

        var vm = new WalletFundItemViewModel(fund);
        var canClaim = vm.CanClaimForAccount(myAccountId);

        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        panel.Children.Add(new TextBlock
        {
            Text = $"{fund.TotalAmount:0.##} {fund.CurrencyDisplay}",
            FontSize = 24,
            FontWeight = FontWeights.Bold,
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"{vm.ModeText} · {vm.StatusText} · {vm.ProgressSummaryText}",
            FontSize = 13,
            Opacity = 0.78,
            TextWrapping = TextWrapping.Wrap,
        });

        if (!string.IsNullOrWhiteSpace(fund.Message))
        {
            panel.Children.Add(new Border
            {
                Padding = new Thickness(12, 8, 12, 8),
                CornerRadius = new CornerRadius(8),
                Child = new TextBlock
                {
                    Text = $"“{fund.Message.Trim()}”",
                    FontSize = 13.5,
                    TextWrapping = TextWrapping.Wrap,
                },
            });
        }

        var claimedRecipients = fund.Recipients?.Where(static r => r.IsReceived).ToList() ?? [];
        if (claimedRecipients.Count > 0)
        {
            var listPanel = new StackPanel { Spacing = 4, Margin = new Thickness(0, 6, 0, 0) };
            listPanel.Children.Add(new TextBlock
            {
                Text = $"领取记录（{claimedRecipients.Count}）",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Opacity = 0.75,
            });
            foreach (var r in claimedRecipients.Take(8))
            {
                var who = r.RecipientAccount?.Nick ?? r.RecipientAccount?.Name ?? "用户";
                listPanel.Children.Add(new TextBlock
                {
                    Text = $"• {who}：{r.Amount:0.##} {vm.CurrencyShort}",
                    FontSize = 12.5,
                });
            }

            panel.Children.Add(listPanel);
        }

        var errorText = CreateDialogErrorBlock();
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "支票详情",
            Content = panel,
            PrimaryButtonText = canClaim ? "立即领取支票" : string.Empty,
            CloseButtonText = "关闭",
            DefaultButton = canClaim ? ContentDialogButton.Primary : ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };

        if (canClaim)
        {
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                var deferral = args.GetDeferral();
                try
                {
                    await api.ReceiveWalletFundAsync(fundId);
                    _toast.Success("支票领取成功！");
                }
                catch (Exception ex)
                {
                    errorText.Text = "领取失败：" + ((ex as SolarApiException)?.ApiMessage ?? ex.Message);
                    args.Cancel = true;
                }
                finally
                {
                    deferral.Complete();
                }
            };
        }

        await dialog.ShowSafeAsync();
    }

    private async Task ShowSurveyParticipateDialogAsync(Guid surveyId)
    {
        if (XamlRoot is null) return;
        var api = App.Services.GetRequiredService<ISolarApiClient>();

        SnSurvey survey;
        try
        {
            survey = await api.GetSurveyAsync(surveyId);
        }
        catch (Exception ex)
        {
            _toast.Error("加载问卷失败：" + ((ex as SolarApiException)?.ApiMessage ?? ex.Message));
            return;
        }

        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        if (!string.IsNullOrWhiteSpace(survey.Description))
        {
            panel.Children.Add(new TextBlock
            {
                Text = survey.Description,
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.82,
            });
        }

        panel.Children.Add(new TextBlock
        {
            Text = $"状态：{survey.StatusLabel} · 已收到 {survey.AnswersCount} 份答卷",
            FontSize = 12,
            Opacity = 0.68,
        });

        var answerCollectors = new List<Func<(string Key, object? Value, bool MissingRequired)>>();
        if (survey.Questions is { Count: > 0 })
        {
            foreach (var q in survey.Questions)
            {
                var qKey = q.Id.ToString("D");
                var header = q.Required ? $"* {q.DisplayText}" : q.DisplayText;

                if (q.Type == SurveyQuestionType.SingleChoice && q.Options is { Count: > 0 } singleOpts)
                {
                    var combo = new ComboBox
                    {
                        Header = header,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        ItemsSource = singleOpts.Select(static o => o.Display).ToList(),
                        SelectedIndex = q.Required ? 0 : -1,
                    };
                    panel.Children.Add(combo);
                    answerCollectors.Add(() =>
                    {
                        var idx = combo.SelectedIndex;
                        if (idx < 0 || idx >= singleOpts.Count)
                        {
                            return (qKey, null, q.Required);
                        }

                        var opt = singleOpts[idx];
                        return (qKey, opt.Value ?? opt.Label ?? opt.Id.ToString("D"), false);
                    });
                }
                else if (q.Type == SurveyQuestionType.MultiChoice && q.Options is { Count: > 0 } multiOpts)
                {
                    var group = new StackPanel { Spacing = 4 };
                    group.Children.Add(new TextBlock { Text = header, FontWeight = FontWeights.SemiBold });
                    var boxes = new List<(SnSurveyOption Opt, CheckBox Box)>();
                    foreach (var opt in multiOpts)
                    {
                        var cb = new CheckBox { Content = opt.Display };
                        boxes.Add((opt, cb));
                        group.Children.Add(cb);
                    }

                    panel.Children.Add(group);
                    answerCollectors.Add(() =>
                    {
                        var chosen = boxes
                            .Where(static x => x.Box.IsChecked == true)
                            .Select(static x => x.Opt.Value ?? x.Opt.Label ?? x.Opt.Id.ToString("D"))
                            .ToList();
                        return (qKey, chosen, q.Required && chosen.Count == 0);
                    });
                }
                else
                {
                    var tb = new TextBox
                    {
                        Header = header,
                        PlaceholderText = q.Type == SurveyQuestionType.Rating ? "输入评分（例如 1-5）" : "输入回答…",
                    };
                    panel.Children.Add(tb);
                    answerCollectors.Add(() =>
                    {
                        var val = tb.Text?.Trim();
                        return (qKey, string.IsNullOrEmpty(val) ? null : val, q.Required && string.IsNullOrEmpty(val));
                    });
                }
            }
        }
        else
        {
            var quickFeedback = new TextBox
            {
                Header = "你的回应 / 投票意见",
                PlaceholderText = "输入你的回答…",
                AcceptsReturn = true,
                MinHeight = 64,
                TextWrapping = TextWrapping.Wrap,
            };
            panel.Children.Add(quickFeedback);
            answerCollectors.Add(() =>
            {
                var val = quickFeedback.Text?.Trim();
                return ("response", val, string.IsNullOrEmpty(val));
            });
        }

        var errorText = CreateDialogErrorBlock();
        panel.Children.Add(errorText);

        var canAnswer = survey.ArchivedAt is null && (survey.EndedAt is null || survey.EndedAt > DateTimeOffset.UtcNow);
        var dialog = new ContentDialog
        {
            Title = survey.DisplayTitle,
            Content = new ScrollViewer { MaxHeight = 460, Content = panel },
            PrimaryButtonText = canAnswer ? "提交答卷" : string.Empty,
            CloseButtonText = "关闭",
            DefaultButton = canAnswer ? ContentDialogButton.Primary : ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };

        if (canAnswer)
        {
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                errorText.Text = string.Empty;
                var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var collect in answerCollectors)
                {
                    var (key, val, missing) = collect();
                    if (missing)
                    {
                        errorText.Text = "请完成所有必填项后再提交。";
                        args.Cancel = true;
                        return;
                    }

                    if (val is not null)
                    {
                        dict[key] = val;
                    }
                }

                var deferral = args.GetDeferral();
                try
                {
                    await api.AnswerSurveyAsync(survey.Id, new SurveyAnswerRequest { Answer = dict });
                    _toast.Success("问卷提交成功！");
                }
                catch (Exception ex)
                {
                    errorText.Text = "提交失败：" + ((ex as SolarApiException)?.ApiMessage ?? ex.Message);
                    args.Cancel = true;
                }
                finally
                {
                    deferral.Complete();
                }
            };
        }

        await dialog.ShowSafeAsync();
    }

    private async Task ShowCalendarEventDetailDialogAsync(Guid eventId)
    {
        if (XamlRoot is null) return;
        var api = App.Services.GetRequiredService<ISolarApiClient>();

        var ev = await api.GetCalendarEventByIdAsync(eventId);
        if (ev is null)
        {
            _toast.Warning("未找到该日程或日程已被删除");
            return;
        }

        var panel = new StackPanel { Spacing = 8, MinWidth = 340 };
        var startStr = ev.StartTime?.ToLocalTime().ToString(ev.IsAllDay ? "yyyy-MM-dd（全天）" : "yyyy-MM-dd HH:mm") ?? "未指定";
        var endStr = !ev.IsAllDay && ev.EndTime is { } end
            ? $" 至 {end.ToLocalTime():yyyy-MM-dd HH:mm}"
            : string.Empty;
        panel.Children.Add(new TextBlock
        {
            Text = $"时间：{startStr}{endStr}",
            FontSize = 13.5,
        });

        if (!string.IsNullOrWhiteSpace(ev.Location))
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"地点：{ev.Location}",
                FontSize = 13.5,
            });
        }

        if (!string.IsNullOrWhiteSpace(ev.Description))
        {
            panel.Children.Add(new TextBlock
            {
                Text = ev.Description,
                FontSize = 13,
                Opacity = 0.85,
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var dialog = new ContentDialog
        {
            Title = ev.Title ?? "日程详情",
            Content = panel,
            CloseButtonText = "关闭",
            XamlRoot = XamlRoot,
        };
        await dialog.ShowSafeAsync();
    }

    private async Task ShowWorkStatusDetailDialogAsync(MessageEmbedCardViewModel card)
    {
        if (XamlRoot is null) return;
        var panel = new StackPanel { Spacing = 8, MinWidth = 340 };
        panel.Children.Add(new TextBlock
        {
            Text = card.BadgeText,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = card.AccentForeground,
        });
        if (!string.IsNullOrWhiteSpace(card.Subtitle))
        {
            panel.Children.Add(new TextBlock
            {
                Text = card.Subtitle,
                FontSize = 13.5,
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (!string.IsNullOrWhiteSpace(card.ExtraLine))
        {
            panel.Children.Add(new TextBlock
            {
                Text = card.ExtraLine,
                FontSize = 13,
                Opacity = 0.85,
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap,
            });
        }

        var dialog = new ContentDialog
        {
            Title = card.Title,
            Content = panel,
            CloseButtonText = "关闭",
            XamlRoot = XamlRoot,
        };
        await dialog.ShowSafeAsync();
    }

    private static TextBlock CreateDialogErrorBlock()
        => new()
        {
            FontSize = 12,
            Foreground = Application.Current.Resources["SystemFillColorCriticalBrush"] as Microsoft.UI.Xaml.Media.Brush,
            TextWrapping = TextWrapping.Wrap,
        };
}

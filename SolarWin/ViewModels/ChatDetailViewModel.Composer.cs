using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using SolarWin.Helpers;
using SolarWin.Models;
using SolarWin.Services;

namespace SolarWin.ViewModels;

public partial class ChatDetailViewModel
{
    private static readonly Brush DefaultPeerStatusDotBrush =
        new SolidColorBrush(ColorHelper.FromArgb(255, 0xF5, 0x9E, 0x0B));

    private SnAccountStatus? _cachedDirectMessageStatus;
    private SnAccountStatus? _cachedPeerMemberStatus;
    private readonly Stack<(string? FolderId, string Name)> _indexedFolderStack = new();
    private bool _recentUploadsLoadedOnce;
    private bool _indexedFilesLoadedOnce;

    // —— DM Peer Status Pill Banner (e.g. "[🟠] 对方上学。") ——

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PeerStatusBannerVisibility))]
    public partial bool HasPeerStatusBanner { get; private set; }

    [ObservableProperty]
    public partial string PeerStatusBannerText { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial Brush PeerStatusDotBrush { get; private set; } = DefaultPeerStatusDotBrush;

    public Visibility PeerStatusBannerVisibility =>
        HasPeerStatusBanner ? Visibility.Visible : Visibility.Collapsed;

    // —— Dynamic Composer Placeholder ("消息给 ラムです") ——

    public string ComposerPlaceholderText =>
        string.IsNullOrWhiteSpace(RoomTitle) || string.Equals(RoomTitle, "聊天", StringComparison.Ordinal)
            ? "输入消息…"
            : $"消息给 {RoomTitle}";

    // —— Expandable 3-Tab Bottom Drawer & Inline Voice Mode ——

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ComposerDrawerVisibility))]
    [NotifyPropertyChangedFor(nameof(ComposerToggleGlyph))]
    [NotifyPropertyChangedFor(nameof(ComposerToggleTooltip))]
    public partial bool IsComposerDrawerOpen { get; set; }

    /// <summary>0 = 功能, 1 = 附件, 2 = 贴图.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FeaturesTabVisibility))]
    [NotifyPropertyChangedFor(nameof(AttachmentsTabVisibility))]
    [NotifyPropertyChangedFor(nameof(StickersTabVisibility))]
    [NotifyPropertyChangedFor(nameof(FeaturesTabIndicatorVisibility))]
    [NotifyPropertyChangedFor(nameof(AttachmentsTabIndicatorVisibility))]
    [NotifyPropertyChangedFor(nameof(StickersTabIndicatorVisibility))]
    [NotifyPropertyChangedFor(nameof(FeaturesTabOpacity))]
    [NotifyPropertyChangedFor(nameof(AttachmentsTabOpacity))]
    [NotifyPropertyChangedFor(nameof(StickersTabOpacity))]
    public partial int ComposerDrawerTabIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VoiceComposeBarVisibility))]
    [NotifyPropertyChangedFor(nameof(TextComposeInputVisibility))]
    [NotifyPropertyChangedFor(nameof(ComposerToggleGlyph))]
    [NotifyPropertyChangedFor(nameof(ComposerToggleTooltip))]
    public partial bool IsVoiceComposeMode { get; set; }

    public Visibility ComposerDrawerVisibility =>
        IsComposerDrawerOpen ? Visibility.Visible : Visibility.Collapsed;

    public Visibility VoiceComposeBarVisibility =>
        IsVoiceComposeMode ? Visibility.Visible : Visibility.Collapsed;

    public Visibility TextComposeInputVisibility =>
        IsVoiceComposeMode ? Visibility.Collapsed : Visibility.Visible;

    public string ComposerToggleGlyph =>
        IsVoiceComposeMode
            ? "\uE72B"
            : (IsComposerDrawerOpen ? "\uE711" : "\uE710");

    public string ComposerToggleTooltip =>
        IsVoiceComposeMode
            ? "返回文字输入"
            : (IsComposerDrawerOpen ? "收起面板" : "展开功能与附件面板");

    public Visibility FeaturesTabVisibility =>
        ComposerDrawerTabIndex == 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility AttachmentsTabVisibility =>
        ComposerDrawerTabIndex == 1 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility StickersTabVisibility =>
        ComposerDrawerTabIndex == 2 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility FeaturesTabIndicatorVisibility =>
        ComposerDrawerTabIndex == 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility AttachmentsTabIndicatorVisibility =>
        ComposerDrawerTabIndex == 1 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility StickersTabIndicatorVisibility =>
        ComposerDrawerTabIndex == 2 ? Visibility.Visible : Visibility.Collapsed;

    public double FeaturesTabOpacity => ComposerDrawerTabIndex == 0 ? 1.0 : 0.62;

    public double AttachmentsTabOpacity => ComposerDrawerTabIndex == 1 ? 1.0 : 0.62;

    public double StickersTabOpacity => ComposerDrawerTabIndex == 2 ? 1.0 : 0.62;

    /// <summary>Location sharing is hidden in MLS encrypted rooms per Solian security policy.</summary>
    public Visibility LocationFeatureVisibility =>
        _requiresUnavailableMlsState ? Visibility.Collapsed : Visibility.Visible;

    partial void OnIsComposerDrawerOpenChanged(bool value)
    {
        if (value)
        {
            IsStickerPanelOpen = false;
            IsBotPanelOpen = false;
            EnsureActiveDrawerTabLoaded();
        }
    }

    partial void OnComposerDrawerTabIndexChanged(int value)
    {
        if (IsComposerDrawerOpen)
        {
            EnsureActiveDrawerTabLoaded();
        }
    }

    private void EnsureActiveDrawerTabLoaded()
    {
        switch (ComposerDrawerTabIndex)
        {
            case 1:
                EnsureActiveAttachmentSubTabLoaded();
                break;
            case 2:
                if (StickerPacks.Count == 0)
                {
                    _ = LoadStickerPacksAsync();
                }
                break;
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ToggleComposerDrawerAsync()
    {
        try
        {
            if (IsVoiceComposeMode)
            {
                if (IsRecording)
                {
                    await CancelVoiceRecordAsync().ConfigureAwait(true);
                }

                IsVoiceComposeMode = false;
                return;
            }

            IsComposerDrawerOpen = !IsComposerDrawerOpen;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private void SelectFeaturesTab()
    {
        IsVoiceComposeMode = false;
        ComposerDrawerTabIndex = 0;
        IsComposerDrawerOpen = true;
    }

    [RelayCommand]
    private void SelectAttachmentsTab()
    {
        IsVoiceComposeMode = false;
        ComposerDrawerTabIndex = 1;
        IsComposerDrawerOpen = true;
    }

    [RelayCommand]
    private void SelectStickersTab()
    {
        IsVoiceComposeMode = false;
        ComposerDrawerTabIndex = 2;
        IsComposerDrawerOpen = true;
    }

    [RelayCommand]
    private void EnterVoiceComposeMode()
    {
        if (RoomId == Guid.Empty || RejectPlaintextSendWhenEncrypted())
        {
            return;
        }

        IsComposerDrawerOpen = false;
        IsVoiceComposeMode = true;
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task ExitVoiceComposeModeAsync()
    {
        try
        {
            if (IsRecording)
            {
                await CancelVoiceRecordAsync().ConfigureAwait(true);
            }

            IsVoiceComposeMode = false;
        }
        catch (OperationCanceledException)
        {
        }
    }

    // —— Multi-Attachments & Pending Feature Embeds ——

    public ObservableCollection<ChatPendingAttachmentItem> PendingAttachments { get; } = [];

    public ObservableCollection<ChatComposeEmbed> PendingEmbeds { get; } = [];

    public bool HasPendingAttachments => PendingAttachments.Count > 0;

    public Visibility PendingAttachmentsVisibility =>
        PendingAttachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public string AttachmentsTabHeaderText =>
        PendingAttachments.Count > 0 ? $"附件 ({PendingAttachments.Count})" : "附件";

    public bool HasPendingEmbeds => PendingEmbeds.Count > 0;

    public Visibility PendingEmbedsVisibility =>
        PendingEmbeds.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    private void NotifyPendingAttachmentsChanged()
    {
        var first = PendingAttachments.FirstOrDefault();
        PendingImageFileId = first?.FileId;
        PendingImageName = first?.Name;
        PendingAttachmentMimeType = first?.MimeType;
        OnPropertyChanged(nameof(HasPendingAttachments));
        OnPropertyChanged(nameof(PendingAttachmentsVisibility));
        OnPropertyChanged(nameof(AttachmentsTabHeaderText));
        UpdateCanSend();
    }

    private void NotifyPendingEmbedsChanged()
    {
        OnPropertyChanged(nameof(HasPendingEmbeds));
        OnPropertyChanged(nameof(PendingEmbedsVisibility));
        UpdateCanSend();
    }

    public void AddOrUpdatePendingAttachment(ChatPendingAttachmentItem item)
    {
        if (string.IsNullOrWhiteSpace(item.FileId))
        {
            return;
        }

        for (var i = 0; i < PendingAttachments.Count; i++)
        {
            if (string.Equals(PendingAttachments[i].FileId, item.FileId, StringComparison.OrdinalIgnoreCase))
            {
                PendingAttachments[i] = item;
                NotifyPendingAttachmentsChanged();
                return;
            }
        }

        PendingAttachments.Add(item);
        NotifyPendingAttachmentsChanged();
    }

    [RelayCommand]
    private void RemovePendingAttachment(ChatPendingAttachmentItem? item)
    {
        if (item is null)
        {
            return;
        }

        if (PendingAttachments.Remove(item))
        {
            NotifyPendingAttachmentsChanged();
        }
    }

    public bool SetOrReplacePendingEmbed(ChatComposeEmbed embed)
    {
        ArgumentNullException.ThrowIfNull(embed);
        if (RejectPlaintextSendWhenEncrypted(mlsSupported: false))
        {
            return false;
        }

        for (var i = PendingEmbeds.Count - 1; i >= 0; i--)
        {
            if (string.Equals(PendingEmbeds[i].Type, embed.Type, StringComparison.OrdinalIgnoreCase))
            {
                PendingEmbeds.RemoveAt(i);
            }
        }

        PendingEmbeds.Add(embed);
        IsComposerDrawerOpen = false;
        NotifyPendingEmbedsChanged();
        return true;
    }

    [RelayCommand]
    private void RemovePendingEmbed(ChatComposeEmbed? item)
    {
        if (item is null)
        {
            return;
        }

        if (PendingEmbeds.Remove(item))
        {
            NotifyPendingEmbedsChanged();
        }
    }

    private void ResetComposerExtendedState()
    {
        _cachedDirectMessageStatus = null;
        _cachedPeerMemberStatus = null;
        HasPeerStatusBanner = false;
        PeerStatusBannerText = string.Empty;
        PeerStatusDotBrush = DefaultPeerStatusDotBrush;

        IsComposerDrawerOpen = false;
        ComposerDrawerTabIndex = 0;
        IsVoiceComposeMode = false;
        AttachmentSubTabIndex = 0;
        ManualFileIdInput = string.Empty;
        ManualFileStatusText = string.Empty;

        if (PendingAttachments.Count > 0)
        {
            PendingAttachments.Clear();
            NotifyPendingAttachmentsChanged();
        }

        if (PendingEmbeds.Count > 0)
        {
            PendingEmbeds.Clear();
            NotifyPendingEmbedsChanged();
        }

        OnPropertyChanged(nameof(LocationFeatureVisibility));
        OnPropertyChanged(nameof(ComposerPlaceholderText));
    }

    private void UpdatePeerStatusBanner(SnAccountStatus? directStatus, IEnumerable<SnChatMember>? members = null)
    {
        if (directStatus is not null)
        {
            _cachedDirectMessageStatus = directStatus;
        }

        if (members is not null)
        {
            var me = _authService.CurrentAccount?.Id;
            var peer = members.FirstOrDefault(m => me is null || m.AccountId != me.Value);
            if (peer?.Status is not null)
            {
                _cachedPeerMemberStatus = peer.Status;
            }
        }

        if (_room?.Type != ChatRoomType.Direct)
        {
            HasPeerStatusBanner = false;
            PeerStatusBannerText = string.Empty;
            return;
        }

        var banner = ChatComposerRules.ResolveDirectMessageStatusBanner(
            _cachedDirectMessageStatus,
            _cachedPeerMemberStatus);

        HasPeerStatusBanner = banner.ShouldShow;
        PeerStatusBannerText = banner.Text;
        if (banner.ShouldShow)
        {
            PeerStatusDotBrush = new SolidColorBrush(
                ColorHelper.FromArgb(255, banner.ColorR, banner.ColorG, banner.ColorB));
        }
    }

    // —— Attachment Tab: Cloud File Picker Sub-Tabs (最近上传 | 已索引文件 | 手动输入) ——

    /// <summary>0 = 最近上传, 1 = 已索引文件, 2 = 手动输入.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecentUploadsSubTabVisibility))]
    [NotifyPropertyChangedFor(nameof(IndexedFilesSubTabVisibility))]
    [NotifyPropertyChangedFor(nameof(ManualFileSubTabVisibility))]
    [NotifyPropertyChangedFor(nameof(RecentUploadsSubTabOpacity))]
    [NotifyPropertyChangedFor(nameof(IndexedFilesSubTabOpacity))]
    [NotifyPropertyChangedFor(nameof(ManualFileSubTabOpacity))]
    public partial int AttachmentSubTabIndex { get; set; }

    public Visibility RecentUploadsSubTabVisibility =>
        AttachmentSubTabIndex == 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility IndexedFilesSubTabVisibility =>
        AttachmentSubTabIndex == 1 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ManualFileSubTabVisibility =>
        AttachmentSubTabIndex == 2 ? Visibility.Visible : Visibility.Collapsed;

    public double RecentUploadsSubTabOpacity => AttachmentSubTabIndex == 0 ? 1.0 : 0.62;

    public double IndexedFilesSubTabOpacity => AttachmentSubTabIndex == 1 ? 1.0 : 0.62;

    public double ManualFileSubTabOpacity => AttachmentSubTabIndex == 2 ? 1.0 : 0.62;

    public RangeObservableCollection<CloudDrivePickerFileItem> RecentUploadFiles { get; } = [];

    public RangeObservableCollection<CloudDrivePickerFileItem> IndexedDriveFiles { get; } = [];

    [ObservableProperty]
    public partial bool IsLoadingRecentUploads { get; set; }

    [ObservableProperty]
    public partial string RecentUploadsStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsLoadingIndexedFiles { get; set; }

    [ObservableProperty]
    public partial string IndexedFilesStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IndexedUpButtonVisibility))]
    public partial string IndexedFolderPathText { get; set; } = "/ 根目录";

    public Visibility IndexedUpButtonVisibility =>
        _indexedFolderStack.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    public partial string ManualFileIdInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ManualFileStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsAddingManualFile { get; set; }

    partial void OnAttachmentSubTabIndexChanged(int value)
    {
        if (IsComposerDrawerOpen && ComposerDrawerTabIndex == 1)
        {
            EnsureActiveAttachmentSubTabLoaded();
        }
    }

    private void EnsureActiveAttachmentSubTabLoaded()
    {
        switch (AttachmentSubTabIndex)
        {
            case 0 when !_recentUploadsLoadedOnce && !IsLoadingRecentUploads:
                _ = LoadRecentUploadsAsync();
                break;
            case 1 when !_indexedFilesLoadedOnce && !IsLoadingIndexedFiles:
                _ = LoadIndexedFilesAsync(currentFolderId: null, folderTitle: null, resetRoot: true);
                break;
        }
    }

    [RelayCommand]
    private void SelectRecentUploadsSubTab() => AttachmentSubTabIndex = 0;

    [RelayCommand]
    private void SelectIndexedFilesSubTab() => AttachmentSubTabIndex = 1;

    [RelayCommand]
    private void SelectManualFileSubTab() => AttachmentSubTabIndex = 2;

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task LoadRecentUploadsAsync()
    {
        if (IsLoadingRecentUploads)
        {
            return;
        }

        try
        {
            IsLoadingRecentUploads = true;
            RecentUploadsStatusText = "正在加载最近上传…";
            var files = await _api.GetMyFilesAsync(parentId: null, offset: 0, take: 24).ConfigureAwait(true);
            var items = files
                .Where(static f => !f.IsFolder && !f.Recycled && !string.IsNullOrWhiteSpace(CloudFileUrlHelper.ResolveFileId(f)))
                .Select(static f => new CloudDrivePickerFileItem(f))
                .ToList();
            RecentUploadFiles.ReplaceAll(items);
            _recentUploadsLoadedOnce = true;
            RecentUploadsStatusText = items.Count == 0 ? "暂无最近上传文件" : string.Empty;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RecentUploadsStatusText = "加载失败：" + ((ex as SolarApiException)?.ApiMessage ?? ex.Message);
        }
        finally
        {
            IsLoadingRecentUploads = false;
        }
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private Task RefreshIndexedFilesAsync()
    {
        var current = _indexedFolderStack.Count > 0 ? _indexedFolderStack.Peek() : (null, "根目录");
        return LoadIndexedFilesAsync(current.Item1, current.Item2, resetRoot: false, pushStack: false);
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private Task NavigateIndexedUpAsync()
    {
        if (_indexedFolderStack.Count > 0)
        {
            _indexedFolderStack.Pop();
        }

        UpdateIndexedBreadcrumbText();
        var parent = _indexedFolderStack.Count > 0 ? _indexedFolderStack.Peek() : (null, "根目录");
        return LoadIndexedFilesAsync(parent.Item1, parent.Item2, resetRoot: false, pushStack: false);
    }

    public async Task ActivateCloudPickerItemAsync(CloudDrivePickerFileItem? item)
    {
        if (item is null)
        {
            return;
        }

        if (item.IsFolder)
        {
            await LoadIndexedFilesAsync(item.Id, item.Name, resetRoot: false, pushStack: true).ConfigureAwait(true);
            return;
        }

        if (_requiresUnavailableMlsState)
        {
            _toast.Error("MLS 加密房间暂不支持直接关联未加密网盘文件");
            return;
        }

        AddOrUpdatePendingAttachment(new ChatPendingAttachmentItem
        {
            FileId = item.Id,
            Name = item.Name,
            MimeType = item.MimeType,
            Size = item.File.Size,
            IsCloudLink = true,
        });
        _toast.Success($"已添加附件：{item.Name}");
    }

    private async Task LoadIndexedFilesAsync(
        string? currentFolderId,
        string? folderTitle,
        bool resetRoot,
        bool pushStack = false)
    {
        if (IsLoadingIndexedFiles)
        {
            return;
        }

        try
        {
            IsLoadingIndexedFiles = true;
            if (resetRoot)
            {
                _indexedFolderStack.Clear();
            }
            else if (pushStack && !string.IsNullOrWhiteSpace(currentFolderId))
            {
                _indexedFolderStack.Push((currentFolderId, string.IsNullOrWhiteSpace(folderTitle) ? "文件夹" : folderTitle!));
            }

            UpdateIndexedBreadcrumbText();
            IndexedFilesStatusText = "正在加载已索引文件…";

            var files = await _api.GetIndexedDriveFilesAsync(currentFolderId, offset: 0, take: 40).ConfigureAwait(true);
            var items = files
                .Where(static f => !f.Recycled && (f.IsFolder || !string.IsNullOrWhiteSpace(CloudFileUrlHelper.ResolveFileId(f))))
                .OrderByDescending(static f => f.IsFolder)
                .ThenByDescending(static f => f.CreatedAt)
                .Select(static f => new CloudDrivePickerFileItem(f))
                .ToList();
            IndexedDriveFiles.ReplaceAll(items);
            _indexedFilesLoadedOnce = true;
            IndexedFilesStatusText = items.Count == 0 ? "当前目录暂无已索引文件" : string.Empty;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            IndexedFilesStatusText = "加载失败：" + ((ex as SolarApiException)?.ApiMessage ?? ex.Message);
        }
        finally
        {
            IsLoadingIndexedFiles = false;
        }
    }

    private void UpdateIndexedBreadcrumbText()
    {
        if (_indexedFolderStack.Count == 0)
        {
            IndexedFolderPathText = "/ 根目录";
        }
        else
        {
            var names = _indexedFolderStack.Reverse().Select(static x => x.Name);
            IndexedFolderPathText = "/ " + string.Join(" / ", names);
        }

        OnPropertyChanged(nameof(IndexedUpButtonVisibility));
    }

    [RelayCommand(FlowExceptionsToTaskScheduler = true)]
    private async Task AddManualCloudFileAsync()
    {
        if (IsAddingManualFile)
        {
            return;
        }

        if (_requiresUnavailableMlsState)
        {
            ManualFileStatusText = "MLS 加密房间暂不支持直接关联未加密网盘文件。";
            return;
        }

        var fileId = ChatComposerRules.ExtractDysonFileId(ManualFileIdInput);
        if (string.IsNullOrWhiteSpace(fileId))
        {
            ManualFileStatusText = "请输入有效的 DysonFS 文件 ID 或链接。";
            return;
        }

        try
        {
            IsAddingManualFile = true;
            ManualFileStatusText = "正在查询文件信息…";
            var info = await _api.GetCloudFileInfoAsync(fileId).ConfigureAwait(true);
            var resolvedId = info?.Id ?? fileId;
            var name = !string.IsNullOrWhiteSpace(info?.Name) ? info!.Name! : resolvedId;
            var mime = !string.IsNullOrWhiteSpace(info?.MimeType) ? info!.MimeType! : "application/octet-stream";

            AddOrUpdatePendingAttachment(new ChatPendingAttachmentItem
            {
                FileId = resolvedId,
                Name = name,
                MimeType = mime,
                Size = info?.Size ?? 0,
                IsCloudLink = true,
            });

            ManualFileIdInput = string.Empty;
            ManualFileStatusText = $"已关联文件：{name}";
            _toast.Success($"已关联文件：{name}");
        }
        catch (OperationCanceledException)
        {
        }
        catch (SolarApiException ex)
        {
            ManualFileStatusText = "未找到该文件：" + (ex.ApiMessage ?? ex.Message);
        }
        catch (Exception ex)
        {
            ManualFileStatusText = "查询失败：" + ex.Message;
        }
        finally
        {
            IsAddingManualFile = false;
        }
    }

    private static Dictionary<string, JsonElement>? SerializePendingEmbedsToMeta(
        IReadOnlyList<ChatComposeEmbed> embeds)
    {
        if (embeds.Count == 0)
        {
            return null;
        }

        var payloads = embeds.Select(static e => e.WirePayload).ToList();
        var json = JsonSerializer.SerializeToElement(payloads, JsonDefaults.Options);
        return new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["embeds"] = json,
        };
    }

    private static void PopulateSendRequestEmbedsFromMessage(
        SnChatMessage sourceMessage,
        SendMessageRequest request)
    {
        if (sourceMessage.Meta is not { Count: > 0 } meta
            || !meta.TryGetValue("embeds", out var embedsEl)
            || embedsEl.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var embedsList = new List<Dictionary<string, object?>>();
        foreach (var item in embedsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var prop in item.EnumerateObject())
            {
                dict[prop.Name] = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString(),
                    JsonValueKind.Number when prop.Value.TryGetInt64(out var i64) => i64,
                    JsonValueKind.Number when prop.Value.TryGetDecimal(out var dec) => dec,
                    JsonValueKind.Number => prop.Value.GetDouble(),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    _ => prop.Value.Clone(),
                };
            }

            if (dict.Count > 0)
            {
                embedsList.Add(dict);
            }

            var type = dict.TryGetValue("type", out var rawType) ? rawType as string : null;
            var idStr = dict.TryGetValue("id", out var rawId) ? rawId as string : null;
            Guid? entityId = Guid.TryParse(idStr, out var gid) && gid != Guid.Empty ? gid : null;

            switch (type)
            {
                case "survey" when entityId.HasValue:
                    request.SurveyId ??= entityId;
                    break;
                case "fund" when entityId.HasValue:
                    request.FundId ??= entityId;
                    break;
                case "calendar_event" when entityId.HasValue:
                    request.CalendarEventId ??= entityId;
                    break;
                case "location":
                    request.LocationName ??= dict.TryGetValue("name", out var n) ? n as string : null;
                    request.LocationAddress ??= dict.TryGetValue("address", out var a) ? a as string : null;
                    request.LocationWkt ??= dict.TryGetValue("wkt", out var w) ? w as string : null;
                    break;
            }
        }

        if (embedsList.Count > 0)
        {
            request.Embeds = embedsList;
        }
    }
}

/// <summary>Item displayed in the composer Attachment cloud file grids (最近上传 / 已索引文件).</summary>
public sealed class CloudDrivePickerFileItem
{
    public CloudDrivePickerFileItem(SnCloudFile file)
    {
        File = file;
        Id = CloudFileUrlHelper.ResolveFileId(file) ?? file.Id ?? string.Empty;
        Name = string.IsNullOrWhiteSpace(file.Name) ? (string.IsNullOrEmpty(Id) ? "未命名" : Id) : file.Name!;
        IsFolder = file.IsFolder;
        MimeType = file.MimeType ?? "application/octet-stream";
        IsImage = !IsFolder && CloudFileUrlHelper.IsLikelyImage(file);
        var isVideo = !IsFolder && CloudFileUrlHelper.IsLikelyVideo(file);
        var isAudio = !IsFolder && MimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);

        ThumbnailSource = IsImage ? (string.IsNullOrWhiteSpace(Id) ? CloudFileUrlHelper.Resolve(file) : Id) : null;
        Glyph = IsFolder
            ? "\uE8B7"
            : IsImage
                ? "\uEB9F"
                : isVideo
                    ? "\uE714"
                    : isAudio
                        ? "\uE8D6"
                        : "\uE8A5";
        Subtitle = IsFolder ? "文件夹" : FormatBytes(file.Size);
    }

    public SnCloudFile File { get; }

    public string Id { get; }

    public string Name { get; }

    public bool IsFolder { get; }

    public bool IsImage { get; }

    public string MimeType { get; }

    public string? ThumbnailSource { get; }

    public Visibility ImageThumbVisibility => IsImage ? Visibility.Visible : Visibility.Collapsed;

    public Visibility IconVisibility => IsImage ? Visibility.Collapsed : Visibility.Visible;

    public string Glyph { get; }

    public string Subtitle { get; }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return string.Empty;
        if (bytes >= 1024L * 1024) return $"{bytes / (1024.0 * 1024.0):0.1} MB";
        if (bytes >= 1024) return $"{bytes / 1024.0:0.0} KB";
        return $"{bytes} B";
    }
}

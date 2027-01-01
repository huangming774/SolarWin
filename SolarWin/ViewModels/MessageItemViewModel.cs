using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.ViewModels;

/// <summary>Single chat bubble bound in the detail ListView.</summary>
public partial class MessageItemViewModel : ObservableObject
{
    /// <summary>Cap nested ItemsControl children so a single bubble cannot explode layout (#15).</summary>
    private const int MaxVisibleAttachments = 4;
    private const int MaxVisibleStickers = 6;

    // Shared immutable-by-convention empty collections so plain-text bubbles allocate zero child collections.
    private static readonly ObservableCollection<MessageContentBlockViewModel> EmptyContentBlocks = [];
    private static readonly ObservableCollection<MessageStickerViewModel> EmptyStickers = [];
    private static readonly ObservableCollection<MessageAttachmentViewModel> EmptyAttachments = [];
    private static readonly ObservableCollection<MessageEmbedCardViewModel> EmptyEmbeds = [];

    private static readonly string[] MetaStickerKeys = ["sticker_id", "sticker_image_id", "image_id"];
    private static readonly string[] MetaSingleFileKeys =
    [
        "file_id", "picture_id", "image_id", "attachment_id",
        "sticker_id", "sticker_image_id", "image",
    ];
    private static readonly string[] MetaArrayFileKeys = ["attachments_id", "file_ids", "attachment_ids", "images"];

    private ObservableCollection<MessageContentBlockViewModel>? _contentBlocks;
    private ObservableCollection<MessageStickerViewModel>? _stickers;
    private ObservableCollection<MessageAttachmentViewModel>? _attachments;
    private ObservableCollection<MessageEmbedCardViewModel>? _embeds;

    private static readonly Brush MineBubbleBrush = new LinearGradientBrush
    {
        StartPoint = new Windows.Foundation.Point(0, 0),
        EndPoint = new Windows.Foundation.Point(1, 1),
        GradientStops =
        {
            new GradientStop { Offset = 0, Color = Microsoft.UI.ColorHelper.FromArgb(74, 0, 120, 212) },
            new GradientStop { Offset = 1, Color = Microsoft.UI.ColorHelper.FromArgb(58, 109, 74, 219) },
        },
    };
    private static readonly Brush MineBubbleStroke = new SolidColorBrush(
        Microsoft.UI.ColorHelper.FromArgb(112, 0, 120, 212));
    private static readonly Brush OtherBubbleBrush = new SolidColorBrush(
        Microsoft.UI.ColorHelper.FromArgb(24, 128, 128, 128));
    private static readonly Brush OtherBubbleStroke = new SolidColorBrush(
        Microsoft.UI.ColorHelper.FromArgb(40, 128, 128, 128));
    /// <summary>Translucent gold tint flashed over the bubble for ~2.5s after a search-jump.</summary>
    private static readonly Brush HighlightOverlayBrush = new SolidColorBrush(
        Microsoft.UI.ColorHelper.FromArgb(72, 255, 193, 7));

    private bool _playSendAnimation;

    public MessageItemViewModel(
        SnChatMessage message,
        Guid? currentAccountId,
        DysonFileImageLoader imageLoader,
        bool playSendAnimation = false)
        : this(message, currentAccountId, imageLoader, MessagePrepPipeline.PrepareSingle(message), playSendAnimation)
    {
    }

    internal MessageItemViewModel(
        SnChatMessage message,
        Guid? currentAccountId,
        DysonFileImageLoader imageLoader,
        PreparedMessageText prepared,
        bool playSendAnimation = false)
    {
        Message = message;
        IsMine = IsSentByCurrentUser(message, currentAccountId);
        _playSendAnimation = playSendAnimation && IsMine;
        Alignment = IsMine ? HorizontalAlignment.Right : HorizontalAlignment.Left;

        var isImageType = string.Equals(message.Type, "image", StringComparison.OrdinalIgnoreCase)
            || string.Equals(message.Type, "media", StringComparison.OrdinalIgnoreCase)
            || string.Equals(message.Type, "sticker", StringComparison.OrdinalIgnoreCase);
        var isVideoType = string.Equals(message.Type, "video", StringComparison.OrdinalIgnoreCase);

        StickerPlaceholders = prepared.StickerPlaceholders;
        Content = prepared.DisplayContent;
        IsStickerOnly = prepared.IsStickerOnly;
        HasText = prepared.HasText;
        TextOpacity = HasText ? 1.0 : 0.0;
        ApplyPreparedContentBlocks(prepared.LinkPreviewUrl, prepared.FencedCodeBlocks);

        SenderName = ResolveSenderName(message, IsMine ? "我" : "对方");
        SenderAccountName = message.Sender?.Account?.Name
            ?? message.Sender?.Username;
        SenderAccountId = ResolveSenderAccountId(message);
        DeliveryStatusText = IsPending ? "同步中" : "已发送";
        ShowSenderName = !IsMine;
        SenderNameOpacity = IsMine ? 0.0 : 0.65;
        BubbleOpacity = IsMine ? 1.0 : 0.95;
        RefreshReactionText();

        AvatarUrl = CloudFileUrlHelper.ResolveAccountAvatar(message.Sender?.Account)
            ?? CloudFileUrlHelper.Resolve(message.Sender?.Account?.Profile?.Picture);
        HasAvatar = !string.IsNullOrWhiteSpace(AvatarUrl);
        // Avatars paint via FastWin2DImage + AvatarUrl (GPU). Initials show underneath until bitmap arrives.
        _ = imageLoader;
        AvatarOpacity = 0.0;
        InitialsOpacity = 1.0;
        Initials = string.IsNullOrWhiteSpace(SenderName) ? "?" : SenderName[..1].ToUpperInvariant();

        // Attachments (hard cap for ItemsControl under virtualized ListView; lazy-allocated only when non-empty)
        if (message.Attachments is { Count: > 0 })
        {
            var cap = Math.Min(message.Attachments.Count, MaxVisibleAttachments);
            _attachments = new ObservableCollection<MessageAttachmentViewModel>();
            for (var i = 0; i < cap; i++)
            {
                var att = message.Attachments[i];
                var vm = new MessageAttachmentViewModel(att, isVideoType);
                // Force image when message type says so
                if (isImageType && !vm.IsImage && !string.IsNullOrWhiteSpace(vm.FileId ?? vm.Url))
                {
                    _attachments.Add(new MessageAttachmentViewModel(ForceImage(att)));
                }
                else
                {
                    _attachments.Add(vm);
                }
            }
        }

        var meta = message.Meta is { Count: > 0 } m ? m : null;

        // meta may contain file ids: meta.file_id / meta.attachment_ids
        if (_attachments is null && meta is not null)
        {
            TryAddFromMeta(meta, isImageType);
        }

        // Rich embeds (Survey, 支票, 位置, 日程, 作品状态)
        var parsedEmbeds = meta is not null ? ChatComposerRules.ExtractMessageEmbeds(message) : [];
        if (parsedEmbeds.Count > 0)
        {
            _embeds = new ObservableCollection<MessageEmbedCardViewModel>();
            for (var i = 0; i < parsedEmbeds.Count; i++)
            {
                _embeds.Add(new MessageEmbedCardViewModel(parsedEmbeds[i]));
            }

            HasEmbeds = true;
        }

        // Voice message detection (POST /messages/voice or meta.voice_url)
        var isExplicitVoiceType = string.Equals(message.Type, "voice", StringComparison.OrdinalIgnoreCase)
            || string.Equals(message.Type, "audio", StringComparison.OrdinalIgnoreCase);
        var metaVoiceUrl = meta is not null ? TryExtractVoiceUrlFromMeta(meta) : null;
        if (isExplicitVoiceType || !string.IsNullOrWhiteSpace(metaVoiceUrl))
        {
            VoiceMediaUrl = metaVoiceUrl
                ?? ResolveFirstAudioAttachmentUrl(message.Attachments)
                ?? (_attachments is { Count: > 0 } ? _attachments[0].Url : null);
            IsVoiceMessage = true;
            VoiceDurationText = meta is not null ? FormatVoiceDurationFromMeta(meta) : string.Empty;

            // Avoid rendering both the dedicated voice player card and a duplicate generic file chip.
            if (isExplicitVoiceType
                && _attachments is { Count: 1 }
                && !_attachments[0].IsImage
                && !_attachments[0].IsVideo)
            {
                _attachments = null;
            }
        }
        else
        {
            VoiceDurationText = string.Empty;
        }

        HasAttachments = _attachments is { Count: > 0 };
        AttachmentsOpacity = HasAttachments ? 1.0 : 0.0;
        var hasImages = false;
        if (_attachments is not null)
        {
            for (var i = 0; i < _attachments.Count; i++)
            {
                if (_attachments[i].IsImage)
                {
                    hasImages = true;
                    break;
                }
            }
        }

        HasImages = hasImages;

        // Pre-seed stickers from meta.sticker_id when present (rare; usually markdown only).
        if (_stickers is null && meta is not null)
        {
            TrySeedStickerFromMeta(meta);
        }

        if (_stickers is { Count: > 0 })
        {
            RefreshStickerFlags();
        }

        // Quoted reply preview (replied_message nested or id-only)
        if (message.RepliedMessage is { } replied)
        {
            var who = replied.Sender?.Nick
                ?? replied.Sender?.Username
                ?? replied.Sender?.Account?.Nick
                ?? replied.Sender?.Account?.Name
                ?? "消息";
            var body = string.IsNullOrWhiteSpace(replied.Content)
                ? BuildMessageSummaryFallback(replied)
                : replied.Content!.Trim().Replace('\n', ' ');
            if (body.Length > 80)
            {
                body = body[..80] + "…";
            }

            ReplyPreviewText = $"{who}: {body}";
            HasReplyPreview = true;
            ReplyPreviewOpacity = 1.0;
        }
        else if (message.RepliedMessageId is { } rid && rid != Guid.Empty)
        {
            ReplyPreviewText = "回复一条消息";
            HasReplyPreview = true;
            ReplyPreviewOpacity = 1.0;
        }
        else
        {
            ReplyPreviewText = string.Empty;
            HasReplyPreview = false;
            ReplyPreviewOpacity = 0.0;
        }

        // Forwarded message preview. The API already supplies forwarded_message (or an id-only
        // placeholder), but without explicit UI properties the forwarded body becomes invisible.
        if (message.ForwardedMessage is { } forwarded)
        {
            ForwardedSenderName = ResolveSenderName(forwarded, "未知用户");
            ForwardedContent = BuildForwardedContent(forwarded);
            ForwardedTimeText = FormatTime(forwarded.CreatedAt);
            HasForwardedPreview = true;
        }
        else if (message.ForwardedMessageId is { } forwardedId && forwardedId != Guid.Empty)
        {
            ForwardedSenderName = "转发的消息";
            ForwardedContent = "原消息内容暂不可用";
            ForwardedTimeText = string.Empty;
            HasForwardedPreview = true;
        }
        else
        {
            ForwardedSenderName = string.Empty;
            ForwardedContent = string.Empty;
            ForwardedTimeText = string.Empty;
            HasForwardedPreview = false;
        }
    }

    public SnChatMessage Message { get; private set; }

    /// <summary>Keep the realized row, selection, loaded media and animation state on an acknowledgement.</summary>
    public bool TryApplyUpdate(SnChatMessage merged, Guid? currentAccountId)
    {
        var current = Message;
        if (IsMine != IsSentByCurrentUser(merged, currentAccountId)
            || !ChatMessageReconciliation.HasSameBubbleBody(current, merged))
        {
            return false;
        }

        if (!IsMine && (SenderName != ResolveSenderName(merged, "对方")
            || SenderAccountName != (merged.Sender?.Account?.Name ?? merged.Sender?.Username)
            || SenderAccountId != ResolveSenderAccountId(merged)
            || AvatarUrl != CloudFileUrlHelper.ResolveAccountAvatar(merged.Sender?.Account)))
        {
            return false;
        }

        var wasPending = IsPending;
        Message = merged;
        if (current.Id != merged.Id)
        {
            OnPropertyChanged(nameof(MessageId));
            OnPropertyChanged(nameof(CanOpenThread));
            OnPropertyChanged(nameof(ThreadButtonVisibility));
        }
        if (wasPending && !IsPending)
        {
            IsSendFailed = false;
            if (DeliveryStatusText is not ("已送达" or "已读")) DeliveryStatusText = "已发送";
            OnPropertyChanged(nameof(IsPending));
            OnPropertyChanged(nameof(PendingVisibility));
            OnPropertyChanged(nameof(ShowPending));
            OnPropertyChanged(nameof(SentVisibility));
        }
        if (current.CreatedAt != merged.CreatedAt) OnPropertyChanged(nameof(TimeText));
        if (current.RoomSequence != merged.RoomSequence) OnPropertyChanged(nameof(RoomSequence));
        if (current.Id != merged.Id || current.ThreadRepliesCount != merged.ThreadRepliesCount)
        {
            OnPropertyChanged(nameof(ThreadCountBadgeVisibility));
            OnPropertyChanged(nameof(HasThreadReplies));
            OnPropertyChanged(nameof(ThreadRepliesText));
        }
        if (current.ReactionsCount is { Count: > 0 } || merged.ReactionsCount is { Count: > 0 })
        {
            RefreshReactionText();
        }

        return true;
    }

    /// <summary>
    /// Returns true once for a newly sent local echo. ListView recycling and server
    /// reconciliation must not replay the entrance animation.
    /// </summary>
    public bool ConsumeSendAnimation()
    {
        if (!_playSendAnimation)
        {
            return false;
        }

        _playSendAnimation = false;
        return true;
    }

    /// <summary>
    /// Transfers an unconsumed local-send animation to a replacement VM during server
    /// reconciliation. If the old bubble already rendered, no animation is replayed.
    /// </summary>
    public bool TakePendingSendAnimation()
    {
        var pending = _playSendAnimation;
        _playSendAnimation = false;
        return pending;
    }

    public Guid MessageId => Message.Id;

    public bool IsMine { get; }

    public bool IsPending => IsMine && Message.Id == Guid.Empty;

    [ObservableProperty]
    public partial string DeliveryStatusText { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FailedVisibility))]
    [NotifyPropertyChangedFor(nameof(PendingVisibility))]
    [NotifyPropertyChangedFor(nameof(ShowPending))]
    public partial bool IsSendFailed { get; private set; }

    public Visibility FailedVisibility => IsSendFailed ? Visibility.Visible : Visibility.Collapsed;

    public void MarkSendUncertain()
    {
        WasAccepted = false;
        IsSendFailed = true;
        DeliveryStatusText = "发送状态未知";
    }

    public void MarkSendFailed()
    {
        WasAccepted = false;
        IsSendFailed = true;
        DeliveryStatusText = "发送失败";
    }

    public void MarkSendRetrying()
    {
        IsSendFailed = false;
        DeliveryStatusText = "重试中";
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPending))]
    [NotifyPropertyChangedFor(nameof(SentVisibility))]
    [NotifyPropertyChangedFor(nameof(PendingVisibility))]
    private partial bool WasAccepted { get; set; }

    public void MarkSubmitted()
    {
        IsSendFailed = false;
        WasAccepted = true;
        DeliveryStatusText = "已发送";
    }

    public void MarkDelivered()
    {
        IsSendFailed = false;
        WasAccepted = true;
        DeliveryStatusText = "已送达";
    }

    public void MarkRead()
    {
        IsSendFailed = false;
        WasAccepted = true;
        DeliveryStatusText = "已读";
    }

    public Visibility MineChromeVisibility => IsMine ? Visibility.Visible : Visibility.Collapsed;

    public Visibility OtherChromeVisibility => IsMine ? Visibility.Collapsed : Visibility.Visible;

    public Visibility PendingVisibility => ShowPending ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Set to <c>true</c> by <c>ChatDetailPage</c> right after a search-jump scroll, cleared
    /// after a short delay. Drives <see cref="HighlightOverlayVisibility"/> so the bubble
    /// flashes briefly to draw the eye.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HighlightOverlayVisibility))]
    public partial bool IsHighlighted { get; set; }

    public Visibility HighlightOverlayVisibility =>
        IsHighlighted ? Visibility.Visible : Visibility.Collapsed;

    public Brush HighlightOverlay => HighlightOverlayBrush;

    public Visibility SentVisibility => IsMine && (!IsPending || WasAccepted) ? Visibility.Visible : Visibility.Collapsed;

    public CornerRadius BubbleCornerRadius => IsMine
        ? new CornerRadius(16, 16, 4, 16)
        : new CornerRadius(16, 16, 16, 4);

    public HorizontalAlignment FooterAlignment => IsMine
        ? HorizontalAlignment.Right
        : HorizontalAlignment.Left;

    public Visibility SenderChromeVisibility =>
        IsMine ? Visibility.Collapsed : Visibility.Visible;

    public Brush BubbleBackground => IsMine ? MineBubbleBrush : OtherBubbleBrush;

    public Brush BubbleStroke => IsMine ? MineBubbleStroke : OtherBubbleStroke;

    /// <summary>True when this bubble quotes another message.</summary>
    public bool HasReplyPreview { get; }

    public double ReplyPreviewOpacity { get; }

    public Visibility ReplyPreviewVisibility =>
        HasReplyPreview ? Visibility.Visible : Visibility.Collapsed;

    public string ReplyPreviewText { get; }

    /// <summary>True when this bubble forwards another chat message.</summary>
    public bool HasForwardedPreview { get; }

    public Visibility ForwardedPreviewVisibility =>
        HasForwardedPreview ? Visibility.Visible : Visibility.Collapsed;

    public bool CanOpenThread => Message.Id != Guid.Empty;

    public Visibility ThreadButtonVisibility => CanOpenThread ? Visibility.Visible : Visibility.Collapsed;

    public Visibility ThreadCountBadgeVisibility =>
        Message.Id != Guid.Empty && Message.ThreadRepliesCount > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

    public string ThreadRepliesText =>
        Message.ThreadRepliesCount > 0 ? $"线程 {Message.ThreadRepliesCount}" : "线程";

    public string ForwardedSenderName { get; }

    public string ForwardedContent { get; }

    public string ForwardedTimeText { get; }

    public bool ShowSenderName { get; }

    /// <summary>Passport handle for opening profile (null if unknown).</summary>
    public string? SenderAccountName { get; }

    public Guid? SenderAccountId { get; }

    public bool CanOpenSenderProfile =>
        !IsMine
        && !string.IsNullOrWhiteSpace(SenderAccountName)
        && PostItemViewModel.LooksLikeAccountHandle(SenderAccountName);

    public UserProfileNavArgs? TryCreateSenderProfileArgs()
    {
        if (IsMine || string.IsNullOrWhiteSpace(SenderAccountName))
        {
            return null;
        }

        // Never open /stargate/accounts/{nick} with Chinese display names.
        if (!PostItemViewModel.LooksLikeAccountHandle(SenderAccountName))
        {
            return null;
        }

        return new UserProfileNavArgs(SenderAccountName, SenderAccountId, SenderName);
    }

    public double SenderNameOpacity { get; }

    public double BubbleOpacity { get; }

    public HorizontalAlignment Alignment { get; }

    public string Content { get; set; }

    public ObservableCollection<MessageContentBlockViewModel> ContentBlocks => _contentBlocks ?? EmptyContentBlocks;

    public string? LinkPreviewUrl { get; private set; }

    public Visibility LinkPreviewVisibility => string.IsNullOrWhiteSpace(LinkPreviewUrl)
        ? Visibility.Collapsed
        : Visibility.Visible;

    public bool HasText { get; set; }

    public bool HasLinkPreview => !string.IsNullOrWhiteSpace(LinkPreviewUrl);
    public bool HasCode
    {
        get
        {
            if (_contentBlocks is null) return false;
            for (var i = 0; i < _contentBlocks.Count; i++)
            {
                if (_contentBlocks[i].IsCode) return true;
            }

            return false;
        }
    }
    public bool HasPlainText => HasText && !HasCode;
    public bool HasThreadReplies => ThreadCountBadgeVisibility == Visibility.Visible;
    public bool ShowPending => IsPending && !WasAccepted && !IsSendFailed;

    public double TextOpacity { get; set; }

    public Visibility ContentBlocksVisibility =>
        HasText ? Visibility.Visible : Visibility.Collapsed;

    public bool HasCopyableText => !string.IsNullOrWhiteSpace(Content);

    public Visibility CopyActionVisibility =>
        HasCopyableText ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Full placeholders like <c>:prefix+slug:</c> still needing image resolve.</summary>
    public IReadOnlyList<string> StickerPlaceholders { get; private set; }

    /// <summary>True when the bubble is only stickers (no leftover text / file attachments).</summary>
    public bool IsStickerOnly { get; private set; }

    public ObservableCollection<MessageStickerViewModel> Stickers => _stickers ?? EmptyStickers;

    public bool HasStickers { get; private set; }

    public double StickersOpacity { get; private set; }

    public Visibility StickersVisibility =>
        HasStickers ? Visibility.Visible : Visibility.Collapsed;

    public Visibility AttachmentsVisibility =>
        HasAttachments ? Visibility.Visible : Visibility.Collapsed;

    public bool NeedsStickerLookup =>
        StickerPlaceholders.Count > 0
        && (_stickers?.Count ?? 0) < StickerPlaceholders.Count;

    public string SenderName { get; }

    public string TimeText => FormatTime(Message.CreatedAt);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReactions))]
    [NotifyPropertyChangedFor(nameof(ReactionVisibility))]
    public partial string ReactionText { get; set; } = string.Empty;

    public bool HasReactions => !string.IsNullOrWhiteSpace(ReactionText);

    public Visibility ReactionVisibility => HasReactions ? Visibility.Visible : Visibility.Collapsed;

    public void RefreshReactionText()
    {
        if (Message.ReactionsCount is not { Count: > 0 } reactions)
        {
            ReactionText = string.Empty;
            return;
        }

        StringBuilder? sb = null;
        string? single = null;
        foreach (var kv in reactions)
        {
            if (kv.Value <= 0)
            {
                continue;
            }

            if (single is null && sb is null)
            {
                single = $"{kv.Key}×{kv.Value}";
            }
            else
            {
                sb ??= new StringBuilder(single!, 32);
                sb.Append(' ').Append(kv.Key).Append('×').Append(kv.Value);
            }
        }

        ReactionText = sb is not null ? sb.ToString() : (single ?? string.Empty);
    }

    public void ApplyEditedContent(string text)
    {
        var raw = text ?? string.Empty;
        Message.Content = raw;
        var placeholders = ExtractStickerPlaceholders(raw);
        StickerPlaceholders = placeholders;
        var stripped = placeholders.Count > 0
            ? StripStickerPlaceholders(raw).Trim()
            : raw;
        Content = stripped;
        HasText = !string.IsNullOrWhiteSpace(Content);
        TextOpacity = HasText ? 1.0 : 0.0;
        IsStickerOnly = placeholders.Count > 0 && !HasText && !HasAttachments && !HasEmbeds && !IsVoiceMessage;

        if (placeholders.Count == 0)
        {
            if (_stickers is { Count: > 0 })
            {
                _stickers.Clear();
            }

            RefreshStickerFlags();
        }
        else
        {
            List<(string Placeholder, string FileId)>? retained = null;
            if (_stickers is { Count: > 0 })
            {
                for (var i = 0; i < _stickers.Count; i++)
                {
                    var old = _stickers[i];
                    if (string.IsNullOrWhiteSpace(old.FileId)) continue;
                    for (var j = 0; j < placeholders.Count; j++)
                    {
                        if (string.Equals(placeholders[j], old.Placeholder, StringComparison.OrdinalIgnoreCase))
                        {
                            (retained ??= []).Add((placeholders[j], old.FileId));
                            break;
                        }
                    }
                }

                _stickers.Clear();
            }

            if (retained is not null)
            {
                var large = IsStickerOnly || placeholders.Count <= 1;
                for (var i = 0; i < retained.Count; i++)
                {
                    EnsureStickerSlot(retained[i].Placeholder, retained[i].FileId, large);
                }
            }

            RefreshStickerFlags();
        }

        RefreshContentBlocks();
        OnPropertyChanged(nameof(StickerPlaceholders));
        OnPropertyChanged(nameof(IsStickerOnly));
        OnPropertyChanged(nameof(Content));
        OnPropertyChanged(nameof(HasText));
        OnPropertyChanged(nameof(HasPlainText));
        OnPropertyChanged(nameof(HasCode));
        OnPropertyChanged(nameof(HasLinkPreview));
        OnPropertyChanged(nameof(TextOpacity));
        OnPropertyChanged(nameof(ContentBlocksVisibility));
        OnPropertyChanged(nameof(HasCopyableText));
        OnPropertyChanged(nameof(CopyActionVisibility));
        OnPropertyChanged(nameof(IsPlainTextMessage));
        OnPropertyChanged(nameof(IsSingleImageMessage));
    }

    private void ApplyPreparedContentBlocks(
        string? linkPreviewUrl,
        IReadOnlyList<MessageTextScanner.FencedCodeMatch> codeBlocks)
    {
        LinkPreviewUrl = linkPreviewUrl;
        if (codeBlocks.Count == 0)
        {
            return;
        }

        _contentBlocks = [];
        PopulateContentBlocks(codeBlocks);
    }

    private void RefreshContentBlocks()
    {
        _contentBlocks?.Clear();
        LinkPreviewUrl = ExtractFirstWebUrl(Content);
        OnPropertyChanged(nameof(LinkPreviewUrl));
        OnPropertyChanged(nameof(LinkPreviewVisibility));
        if (string.IsNullOrEmpty(Content) || !Content.Contains("```", StringComparison.Ordinal))
        {
            return;
        }

        var codeBlocks = MessageTextScanner.FindFencedCodeBlocks(Content, MessagePrepPipeline.MaxCodeBlocksPerMessage);
        if (codeBlocks.Count == 0)
        {
            return;
        }

        var created = _contentBlocks is null;
        _contentBlocks ??= [];
        PopulateContentBlocks(codeBlocks);
        if (created)
        {
            OnPropertyChanged(nameof(ContentBlocks));
        }
    }

    private void PopulateContentBlocks(IReadOnlyList<MessageTextScanner.FencedCodeMatch> codeBlocks)
    {
        var cursor = 0;
        for (var i = 0; i < codeBlocks.Count; i++)
        {
            var block = codeBlocks[i];
            AddTextBlock(Content[cursor..block.Index]);
            _contentBlocks!.Add(MessageContentBlockViewModel.Code(block.Code, block.Language));
            cursor = block.Index + block.Length;
        }

        AddTextBlock(Content[cursor..]);
    }

    private void AddTextBlock(string text)
    {
        var normalized = text.Trim('\r', '\n');
        if (!string.IsNullOrWhiteSpace(normalized))
        {
            _contentBlocks!.Add(MessageContentBlockViewModel.Text(normalized));
        }
    }

    private static string? ExtractFirstWebUrl(string content)
        => MessageTextScanner.ExtractFirstWebUrl(content);

    /// <summary>Attach a resolved sticker bitmap slot (file id known; image loaded later).</summary>
    public MessageStickerViewModel EnsureStickerSlot(string placeholder, string? fileId, bool large)
    {
        if (_stickers is not null)
        {
            for (var i = 0; i < _stickers.Count; i++)
            {
                var existing = _stickers[i];
                if (string.Equals(existing.Placeholder, placeholder, StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrWhiteSpace(existing.FileId) && !string.IsNullOrWhiteSpace(fileId))
                    {
                        existing.FileId = fileId;
                    }

                    return existing;
                }
            }

            if (_stickers.Count >= MaxVisibleStickers)
            {
                // Cap nested ItemsControl children; still return a slot so callers do not NRE.
                return _stickers[^1];
            }
        }

        var created = _stickers is null;
        _stickers ??= [];
        var item = new MessageStickerViewModel(placeholder, fileId, large);
        _stickers.Add(item);
        if (created)
        {
            OnPropertyChanged(nameof(Stickers));
        }

        RefreshStickerFlags();
        return item;
    }

    /// <summary>Seed local echo with a known DysonFS file id (skip network lookup).</summary>
    public void SeedStickerFromFileId(string placeholder, string fileId)
    {
        if (string.IsNullOrWhiteSpace(fileId))
        {
            return;
        }

        EnsureStickerSlot(
            string.IsNullOrWhiteSpace(placeholder) ? $":sticker:" : placeholder,
            fileId,
            large: IsStickerOnly || StickerPlaceholders.Count <= 1);
    }

    /// <summary>Retains locally resolved sticker file ids when a server payload replaces a bubble.</summary>
    public void CopyResolvedStickersFrom(MessageItemViewModel source)
    {
        if (source._stickers is not { Count: > 0 } sourceStickers || StickerPlaceholders.Count == 0)
        {
            return;
        }

        for (var i = 0; i < sourceStickers.Count; i++)
        {
            var sticker = sourceStickers[i];
            if (string.IsNullOrWhiteSpace(sticker.FileId))
            {
                continue;
            }

            var matched = false;
            for (var j = 0; j < StickerPlaceholders.Count; j++)
            {
                if (string.Equals(StickerPlaceholders[j], sticker.Placeholder, StringComparison.OrdinalIgnoreCase))
                {
                    matched = true;
                    break;
                }
            }

            if (matched)
            {
                EnsureStickerSlot(
                    sticker.Placeholder,
                    sticker.FileId,
                    IsStickerOnly || StickerPlaceholders.Count <= 1);
            }
        }
    }

    private void RefreshStickerFlags()
    {
        HasStickers = _stickers is { Count: > 0 };
        StickersOpacity = HasStickers ? 1.0 : 0.0;
        OnPropertyChanged(nameof(HasStickers));
        OnPropertyChanged(nameof(StickersOpacity));
        OnPropertyChanged(nameof(StickersVisibility));
        OnPropertyChanged(nameof(NeedsStickerLookup));
    }

    private void TrySeedStickerFromMeta(Dictionary<string, System.Text.Json.JsonElement> meta)
    {
        for (var i = 0; i < MetaStickerKeys.Length; i++)
        {
            if (!meta.TryGetValue(MetaStickerKeys[i], out var el) || el.ValueKind != System.Text.Json.JsonValueKind.String)
            {
                continue;
            }

            var id = el.GetString();
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            var ph = StickerPlaceholders.Count > 0 ? StickerPlaceholders[0] : $":meta:{id}:";
            EnsureStickerSlot(ph, id, large: true);
            return;
        }
    }

    private static List<string> ExtractStickerPlaceholders(string content)
        => MessageTextScanner.ExtractStickerPlaceholders(content);

    private static string StripStickerPlaceholders(string content)
        => MessageTextScanner.StripStickerPlaceholders(content);

    public long RoomSequence => Message.RoomSequence;

    public string? AvatarUrl { get; }

    public bool HasAvatar { get; }

    [ObservableProperty]
    public partial BitmapImage? AvatarImage { get; set; }

    [ObservableProperty]
    public partial double AvatarOpacity { get; set; }

    [ObservableProperty]
    public partial double InitialsOpacity { get; set; }

    public string Initials { get; }

    public ObservableCollection<MessageAttachmentViewModel> Attachments => _attachments ?? EmptyAttachments;

    public ObservableCollection<MessageEmbedCardViewModel> Embeds => _embeds ?? EmptyEmbeds;

    public bool HasEmbeds { get; }

    public Visibility EmbedsVisibility => HasEmbeds ? Visibility.Visible : Visibility.Collapsed;

    public bool IsVoiceMessage { get; }

    public Visibility VoicePlayerVisibility => IsVoiceMessage ? Visibility.Visible : Visibility.Collapsed;

    public string? VoiceMediaUrl { get; }

    public string VoiceDurationText { get; }

    public Visibility VoiceDurationVisibility =>
        string.IsNullOrWhiteSpace(VoiceDurationText) ? Visibility.Collapsed : Visibility.Visible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VoicePlayGlyph))]
    [NotifyPropertyChangedFor(nameof(VoiceStatusLabel))]
    public partial bool IsPlayingVoice { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VoicePlayGlyph))]
    [NotifyPropertyChangedFor(nameof(VoiceStatusLabel))]
    public partial bool IsLoadingVoice { get; set; }

    public string VoicePlayGlyph => IsPlayingVoice ? "\uE71A" : "\uE768";

    public string VoiceStatusLabel =>
        IsLoadingVoice ? "语音加载中…" : (IsPlayingVoice ? "正在播放语音…" : "语音消息");

    public bool HasAttachments { get; }

    public double AttachmentsOpacity { get; }

    public bool HasImages { get; }

    /// <summary>Direct reference when the message carries a single image attachment (skips nested ItemsControl).</summary>
    public MessageAttachmentViewModel? SingleImageAttachment =>
        _attachments is { Count: 1 } list && list[0].IsImage ? list[0] : null;

    public double SingleImageAspectRatio => SingleImageAttachment?.ImageAspectRatio ?? 1.5;

    public string? SingleImageSourceKey => SingleImageAttachment?.ImageSourceKey;

    /// <summary>Immutable template archetype: plain text / code / link only (no media, stickers, embeds, voice, or forward).</summary>
    public bool IsPlainTextMessage =>
        !HasForwardedPreview && !HasAttachments && !HasStickers && StickerPlaceholders.Count == 0
        && !HasEmbeds && !IsVoiceMessage;

    /// <summary>Immutable template archetype: single image (optional plain-text caption), no code/link/forward/stickers/embeds/voice.</summary>
    public bool IsSingleImageMessage =>
        !HasForwardedPreview && !HasStickers && StickerPlaceholders.Count == 0 && !HasCode && !HasLinkPreview
        && !HasEmbeds && !IsVoiceMessage && SingleImageAttachment is not null;

    /// <summary>True once the avatar came from the authenticated loader; skips redundant re-sets.</summary>
    public bool AvatarAuthenticated { get; private set; }

    public void SetAuthenticatedAvatar(BitmapImage image)
    {
        AvatarImage = image;
        AvatarOpacity = 1.0;
        InitialsOpacity = 0.0;
        AvatarAuthenticated = true;
    }

    private void TryAddFromMeta(Dictionary<string, System.Text.Json.JsonElement> meta, bool forceImage)
    {
        void AddId(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return;
            }

            if (_attachments is not null)
            {
                for (var i = 0; i < _attachments.Count; i++)
                {
                    if (string.Equals(_attachments[i].FileId, id, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }
            }

            var file = new SnCloudFile { Id = id, MimeType = forceImage ? "image/jpeg" : null };
            _attachments ??= [];
            _attachments.Add(new MessageAttachmentViewModel(file));
        }

        for (var i = 0; i < MetaSingleFileKeys.Length; i++)
        {
            if (!meta.TryGetValue(MetaSingleFileKeys[i], out var el))
            {
                continue;
            }

            if (el.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                AddId(el.GetString()!);
            }
            else if (el.ValueKind == System.Text.Json.JsonValueKind.Object
                     && el.TryGetProperty("id", out var nestedId)
                     && nestedId.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                AddId(nestedId.GetString()!);
            }
        }

        for (var i = 0; i < MetaArrayFileKeys.Length; i++)
        {
            if (!meta.TryGetValue(MetaArrayFileKeys[i], out var el) || el.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                continue;
            }

            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    AddId(item.GetString()!);
                }
                else if (item.ValueKind == System.Text.Json.JsonValueKind.Object
                         && item.TryGetProperty("id", out var idEl)
                         && idEl.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    AddId(idEl.GetString()!);
                }
            }
        }
    }

    private static SnCloudFile ForceImage(SnCloudFile file)
        => new()
        {
            Id = file.Id,
            Name = file.Name,
            Url = file.Url,
            MimeType = string.IsNullOrWhiteSpace(file.MimeType) ? "image/jpeg" : file.MimeType,
            Size = file.Size,
            Width = file.Width,
            Height = file.Height,
            FileMeta = file.FileMeta,
        };

    private static bool IsSentByCurrentUser(SnChatMessage message, Guid? currentAccountId)
    {
        if (currentAccountId is null || currentAccountId == Guid.Empty)
        {
            return false;
        }

        if (message.Sender?.AccountId is Guid accountId && accountId == currentAccountId)
        {
            return true;
        }

        if (message.Sender?.Account?.Id is Guid nestedId && nestedId == currentAccountId)
        {
            return true;
        }

        return false;
    }

    private static Guid? ResolveSenderAccountId(SnChatMessage message)
        => message.Sender?.Account?.Id
           ?? (message.Sender?.AccountId is { } id && id != Guid.Empty ? id : null);

    private static string ResolveSenderName(SnChatMessage message, string fallback)
        => message.Sender?.Nick
           ?? message.Sender?.Username
           ?? message.Sender?.Account?.Nick
           ?? message.Sender?.Account?.Name
           ?? fallback;

    private static string BuildForwardedContent(SnChatMessage message)
    {
        if (message.DeletedAt is not null)
        {
            return "原消息已删除";
        }

        var body = message.Content?.Trim();
        var attachmentCount = message.Attachments?.Count ?? 0;
        if (string.IsNullOrWhiteSpace(body))
        {
            if (message.IsEncrypted)
            {
                body = "[加密消息]";
            }
            else if (attachmentCount > 0)
            {
                var hasImage = message.Attachments!.Any(CloudFileUrlHelper.IsLikelyImage);
                body = hasImage ? $"[图片 ×{attachmentCount}]" : $"[附件 ×{attachmentCount}]";
            }
            else
            {
                body = BuildMessageSummaryFallback(message);
            }
        }
        else if (attachmentCount > 0)
        {
            body += $"\n[附件 ×{attachmentCount}]";
        }

        const int maxLength = 500;
        return body.Length > maxLength ? body[..maxLength] + "…" : body;
    }

    private static string BuildMessageSummaryFallback(SnChatMessage message)
    {
        if (message.Attachments is { Count: > 0 })
        {
            var hasImage = message.Attachments.Any(CloudFileUrlHelper.IsLikelyImage);
            return hasImage ? $"[图片 ×{message.Attachments.Count}]" : $"[附件 ×{message.Attachments.Count}]";
        }

        var embeds = ChatComposerRules.ExtractMessageEmbeds(message);
        if (embeds.Count > 0)
        {
            var first = embeds[0];
            return $"[{first.BadgeText ?? "卡片"}] {first.Title}";
        }

        return message.Type?.ToLowerInvariant() switch
        {
            "sticker" => "[贴纸]",
            "audio" or "voice" => "[语音消息]",
            "video" => "[视频]",
            _ => "[消息]",
        };
    }

    private static string? TryExtractVoiceUrlFromMeta(Dictionary<string, System.Text.Json.JsonElement>? meta)
    {
        if (meta is not { Count: > 0 })
        {
            return null;
        }

        if (meta.TryGetValue("voice_url", out var urlEl) && urlEl.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            var raw = urlEl.GetString();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                return CloudFileUrlHelper.Normalize(raw);
            }
        }

        if (meta.TryGetValue("audio_id", out var audioEl) && audioEl.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            var id = audioEl.GetString();
            if (!string.IsNullOrWhiteSpace(id))
            {
                return CloudFileUrlHelper.DriveFileUrl(id);
            }
        }

        return null;
    }

    private static string? ResolveFirstAudioAttachmentUrl(List<SnCloudFile>? attachments)
    {
        if (attachments is not { Count: > 0 })
        {
            return null;
        }

        foreach (var att in attachments)
        {
            if (att.MimeType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true)
            {
                return CloudFileUrlHelper.Resolve(att);
            }

            var ext = Path.GetExtension(att.Name ?? string.Empty).ToLowerInvariant();
            if (ext is ".wav" or ".mp3" or ".m4a" or ".ogg" or ".opus" or ".aac" or ".flac")
            {
                return CloudFileUrlHelper.Resolve(att);
            }
        }

        return null;
    }

    private static string FormatVoiceDurationFromMeta(Dictionary<string, System.Text.Json.JsonElement>? meta)
    {
        if (meta is not { Count: > 0 })
        {
            return string.Empty;
        }

        double totalSeconds = 0;
        if (meta.TryGetValue("duration_ms", out var msEl) && msEl.TryGetDouble(out var ms) && ms > 0)
        {
            totalSeconds = ms / 1000.0;
        }
        else if (meta.TryGetValue("duration", out var secEl) && secEl.TryGetDouble(out var sec) && sec > 0)
        {
            totalSeconds = sec > 600 ? sec / 1000.0 : sec;
        }

        if (totalSeconds <= 0)
        {
            return string.Empty;
        }

        var span = TimeSpan.FromSeconds(Math.Max(1, Math.Round(totalSeconds)));
        return span.TotalHours >= 1
            ? span.ToString(@"h\:mm\:ss")
            : span.ToString(@"m\:ss");
    }

    private static string FormatTime(DateTimeOffset? time)
    {
        if (time is null)
        {
            return string.Empty;
        }

        return time.Value.ToLocalTime().ToString("HH:mm");
    }
}

/// <summary>Structured rich embed card (Survey / 支票 / 位置 / 日程 / 作品状态) inside a chat bubble.</summary>
public sealed class MessageEmbedCardViewModel
{
    private static readonly Brush FundAccentBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 245, 158, 11));
    private static readonly Brush FundBgBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(32, 245, 158, 11));
    private static readonly Brush FundBorderBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(96, 245, 158, 11));

    private static readonly Brush SurveyAccentBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 59, 130, 246));
    private static readonly Brush SurveyBgBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(28, 59, 130, 246));
    private static readonly Brush SurveyBorderBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(84, 59, 130, 246));

    private static readonly Brush LocationAccentBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 16, 185, 129));
    private static readonly Brush LocationBgBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(28, 16, 185, 129));
    private static readonly Brush LocationBorderBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(84, 16, 185, 129));

    private static readonly Brush CalendarAccentBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 139, 92, 246));
    private static readonly Brush CalendarBgBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(28, 139, 92, 246));
    private static readonly Brush CalendarBorderBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(84, 139, 92, 246));

    private static readonly Brush WorkStatusAccentBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 236, 72, 153));
    private static readonly Brush WorkStatusBgBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(28, 236, 72, 153));
    private static readonly Brush WorkStatusBorderBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(84, 236, 72, 153));

    public MessageEmbedCardViewModel(ChatMessageEmbedInfo info)
    {
        Info = info;
        ArtworkUrl = CloudFileUrlHelper.Normalize(info.ArtworkUrl);

        (Glyph, AccentForeground, CardBackground, CardBorder, ActionText, IsInteractive) = info.Type switch
        {
            "fund" => ("\uE8AB", FundAccentBrush, FundBgBrush, FundBorderBrush, "查看 / 领取", info.EntityId.HasValue),
            "survey" => ("\uE9D9", SurveyAccentBrush, SurveyBgBrush, SurveyBorderBrush, "参与问卷", info.EntityId.HasValue),
            "location" => ("\uE707", LocationAccentBrush, LocationBgBrush, LocationBorderBrush, "打开地图", !string.IsNullOrWhiteSpace(info.MapUrl)),
            "calendar_event" => ("\uE787", CalendarAccentBrush, CalendarBgBrush, CalendarBorderBrush, "查看日程", info.EntityId.HasValue),
            "work_status" => ("\uE9D5", WorkStatusAccentBrush, WorkStatusBgBrush, WorkStatusBorderBrush, "查看详情", true),
            _ => ("\uE723", SurveyAccentBrush, SurveyBgBrush, SurveyBorderBrush, "查看", false),
        };
    }

    public ChatMessageEmbedInfo Info { get; }

    public string Type => Info.Type;

    public string Title => Info.Title;

    public string Subtitle => Info.Subtitle ?? string.Empty;

    public Visibility SubtitleVisibility =>
        string.IsNullOrWhiteSpace(Info.Subtitle) ? Visibility.Collapsed : Visibility.Visible;

    public string BadgeText => Info.BadgeText ?? "卡片";

    public string ExtraLine => Info.ExtraLine ?? string.Empty;

    public Visibility ExtraLineVisibility =>
        string.IsNullOrWhiteSpace(Info.ExtraLine) ? Visibility.Collapsed : Visibility.Visible;

    public string? ArtworkUrl { get; }

    public Visibility ArtworkVisibility =>
        string.IsNullOrWhiteSpace(ArtworkUrl) ? Visibility.Collapsed : Visibility.Visible;

    public string Glyph { get; }

    public Brush AccentForeground { get; }

    public Brush CardBackground { get; }

    public Brush CardBorder { get; }

    public string ActionText { get; }

    public bool IsInteractive { get; }

    public Visibility ActionVisibility => IsInteractive ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>A plain-text or fenced-code section within one message body.</summary>
public sealed class MessageContentBlockViewModel
{
    private MessageContentBlockViewModel(string content, string language, bool isCode)
    {
        Content = content;
        Language = language;
        TextVisibility = isCode ? Visibility.Collapsed : Visibility.Visible;
        CodeVisibility = isCode ? Visibility.Visible : Visibility.Collapsed;
    }

    public string Content { get; }

    public string Language { get; }

    public Visibility TextVisibility { get; }
    public bool IsCode => CodeVisibility == Visibility.Visible;
    public bool IsText => !IsCode;

    public Visibility CodeVisibility { get; }

    public static MessageContentBlockViewModel Text(string content) => new(content, string.Empty, false);

    public static MessageContentBlockViewModel Code(string content, string language) => new(content, language, true);
}

/// <summary>Resolved or pending sticker image inside a chat bubble (GPU via FileId + FastWin2DImage).</summary>
public partial class MessageStickerViewModel : ObservableObject
{
    public MessageStickerViewModel(string placeholder, string? fileId, bool large)
        : this(placeholder, fileId, large ? 160.0 : 72.0, null)
    {
    }

    public MessageStickerViewModel(string placeholder, string? fileId, double maxSide, string? title = null)
    {
        Placeholder = placeholder;
        FileId = fileId;
        MaxSide = maxSide;
        Title = string.IsNullOrWhiteSpace(title)
            ? Services.StickerLookupCache.ExtractDefaultTitle(placeholder)
            : title!;
    }

    public string Placeholder { get; }

    /// <summary>DysonFS file id / URL for <c>FastWin2DImage.Source</c>.</summary>
    [ObservableProperty]
    public partial string? FileId { get; set; }

    /// <summary>Human-readable sticker name or slug for tooltip / accessibility.</summary>
    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    /// <summary>Max layout side — large for sticker-only bubbles, smaller for inline emotes.</summary>
    public double MaxSide { get; }

    /// <summary>Legacy BitmapImage slot (unused on GPU path; kept for compile compatibility).</summary>
    [ObservableProperty]
    public partial BitmapImage? Image { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial double ImageOpacity { get; set; }
}

using System.Text.Json;
using SolarWin.Data;
using SolarWin.Data.Entities;
using SolarWin.Helpers;
using SolarWin.Models;

namespace SolarWin.Tests;

public sealed class ChatMessageReconciliationRegressionTests
{
    [Theory]
    [InlineData(ChatMessageSource.Ws)]
    [InlineData(ChatMessageSource.Api)]
    public void ConfirmationAndRepeat_ReuseTextBody(ChatMessageSource source)
    {
        var pending = new SnChatMessage
        {
            ClientMessageId = "echo", Type = "text", Content = "你好", CreatedAt = DateTimeOffset.UtcNow
        };
        var server = new SnChatMessage
        {
            Id = Guid.NewGuid(), ClientMessageId = "echo", Type = "messages.new", Content = "你好",
            RoomSequence = 7, CreatedAt = pending.CreatedAt!.Value.AddSeconds(-1),
        };
        var confirmed = ChatMessageMapper.MergeExistingMessage(pending, server, source);
        Assert.True(ChatMessageReconciliation.HasSameBubbleBody(pending, confirmed));
        Assert.Equal(server.Id, confirmed.Id);
        Assert.Equal(7, confirmed.RoomSequence);

        server.ThreadRepliesCount = 1;
        server.ReactionsCount = new() { ["like"] = 1 };
        var repeated = ChatMessageMapper.MergeExistingMessage(confirmed, server, ChatMessageSource.Api);
        Assert.True(ChatMessageReconciliation.HasSameBubbleBody(confirmed, repeated));
        Assert.Equal(1, repeated.ThreadRepliesCount);
        Assert.Equal(1, repeated.ReactionsCount!["like"]);
    }

    [Fact]
    public void EncryptedConfirmation_PreservesLocalPlaintextWithoutRebuildingBody()
    {
        var local = new SnChatMessage { ClientMessageId = "local", Type = "text", Content = "本地明文" };
        var ack = new SnChatMessage
        {
            Id = Guid.NewGuid(), ClientMessageId = "local", Type = "message.new",
            IsEncrypted = true, Ciphertext = [1, 2, 3],
        };
        var merged = ChatMessageMapper.MergeExistingMessage(local, ack, ChatMessageSource.Api);

        Assert.True(ChatMessageReconciliation.HasSameBubbleBody(local, merged));
        Assert.Equal(local.Content, merged.Content);
        Assert.NotNull(merged.GetEncryptionMeta());
    }

    [Fact]
    public void RepeatedMediaAndQuote_ReuseBodyUntilDisplayedDataChanges()
    {
        var message = new SnChatMessage
        {
            Id = Guid.NewGuid(), Type = "image", Content = "照片",
            Attachments = [new SnCloudFile { Id = "pic", MimeType = "image/png" }],
            Meta = new() { ["sticker_id"] = JsonSerializer.SerializeToElement("sticker") },
            RepliedMessage = new SnChatMessage { Id = Guid.NewGuid(), Content = "原文" }
        };
        var copy = JsonSerializer.Deserialize<SnChatMessage>(JsonSerializer.Serialize(message))!;
        Assert.True(ChatMessageReconciliation.HasSameBubbleBody(message, copy));
        copy.Attachments![0].Id = "changed";
        Assert.False(ChatMessageReconciliation.HasSameBubbleBody(message, copy));
        copy.Attachments = message.Attachments;
        copy.RepliedMessage!.Content = "已编辑";
        Assert.False(ChatMessageReconciliation.HasSameBubbleBody(message, copy));
        copy.RepliedMessage = message.RepliedMessage;
        copy.Meta!["sticker_id"] = JsonSerializer.SerializeToElement("changed");
        Assert.False(ChatMessageReconciliation.HasSameBubbleBody(message, copy));
    }

    [Fact]
    public void EditAndRetraction_InvalidateOriginalBody()
    {
        var original = new SnChatMessage { Id = Guid.NewGuid(), Content = "初稿" };
        var edit = original.ShallowCopy();
        edit.Content = "改过的内容";
        Assert.False(ChatMessageReconciliation.HasSameBubbleBody(original, edit));

        var retracted = ChatMessageMapper.RetractedMessage(original, DateTimeOffset.UtcNow);
        Assert.False(ChatMessageReconciliation.HasSameBubbleBody(original, retracted));
    }

    [Fact]
    public void WebSocketThenHttpResult_UsesOneClientIdentity()
    {
        var clientId = "send-1";
        var server = new SnChatMessage { Id = Guid.NewGuid(), ClientMessageId = clientId };
        var pending = new SnChatMessage { Id = Guid.Empty, ClientMessageId = clientId };
        var messages = new List<SnChatMessage> { server };

        Assert.Equal(0, ChatMessageReconciliation.FindSameClientMessageIndex(messages, pending));
        Assert.True(ChatMessageReconciliation.HasSameClientMessageId(server, pending));
    }

    [Fact]
    public void HttpResultThenWebSocket_UsesOneClientIdentity()
    {
        var clientId = "send-2";
        var pending = new SnChatMessage { Id = Guid.Empty, ClientMessageId = clientId };
        var server = new SnChatMessage { Id = Guid.NewGuid(), ClientMessageId = clientId };
        var messages = new List<SnChatMessage> { pending };

        Assert.Equal(0, ChatMessageReconciliation.FindSameClientMessageIndex(messages, server));
        Assert.True(ChatMessageReconciliation.HasSameClientMessageId(pending, server));
    }
}

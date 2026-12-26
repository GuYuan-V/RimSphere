using RimSphere.Client.UI;
using RimSphere.Protocol;
using Xunit;

namespace RimSphere.Tests;

public sealed class ChatInboxTests
{
    [Fact]
    public void EnterKeepsComposingOrUnsentDraftAndQueuesOnlyOnce()
    {
        string draft = " 集合 ";
        var sent = new List<string>();
        bool Send(string text) { sent.Add(text); return true; }
        Assert.False(ChatInbox.Submit(ref draft, "sh", Send));
        Assert.False(ChatInbox.Submit(ref draft, "", _ => false));
        Assert.Equal(" 集合 ", draft);
        Assert.True(ChatInbox.Submit(ref draft, "", Send));
        Assert.Empty(draft);
        Assert.False(ChatInbox.Submit(ref draft, "", Send));
        Assert.Equal(["集合"], sent);
    }

    private static ChatBroadcastPacket Chat(string sender = "other", string body = "集合",
        ChatChannel channel = ChatChannel.Global, string target = "") =>
        new() { SenderId = sender, SenderName = "同名玩家", ChatChannel = channel, TargetPlayerId = target, Text = body };

    [Fact]
    public void PeerPreviewExpiresWhilePaused_AndUnreadStaysUntilViewed()
    {
        var inbox = new ChatInbox();
        Assert.NotNull(inbox.Accept(Chat(), "me", false, 50));
        Assert.Contains("集合", inbox.Preview(50));
        Assert.NotNull(inbox.Preview(50 + ChatInbox.PreviewMs - 1));
        Assert.Null(inbox.Preview(50 + ChatInbox.PreviewMs));
        Assert.Equal(1, inbox.Unread);
        inbox.MarkRead();
        Assert.Equal(0, inbox.Unread);
    }

    [Fact]
    public void OwnEchoDoesNotReplacePeerPreview_AndOpenTabNeverDuplicatesIt()
    {
        var inbox = new ChatInbox();
        Assert.NotNull(inbox.Accept(Chat("ME"), "me", false, 0));
        Assert.Null(inbox.Preview(0));
        inbox.Accept(Chat(), "me", false, 1);
        inbox.Accept(Chat("me", "收到"), "me", false, 2);
        Assert.Equal(1, inbox.Unread);
        Assert.Contains("集合", inbox.Preview(2));
        Assert.NotNull(inbox.Accept(Chat(), "me", true, 3));
        Assert.Null(inbox.Preview(3));
        Assert.Equal(0, inbox.Unread);
    }

    [Fact]
    public void BurstShowsOnlyLatestPreview_AndClearDiscardsIt()
    {
        var inbox = new ChatInbox();
        for (int i = 0; i < 300; i++) inbox.Accept(Chat(body: $"第{i}条"), "me", false, i);
        Assert.Equal(ChatInbox.HistoryLimit, inbox.Unread);
        Assert.Equal("99+", inbox.Badge);
        Assert.Contains("第299条", inbox.Preview(300));
        inbox.MarkRead();
        Assert.Null(inbox.Preview(301));
        Assert.Equal(0, inbox.Unread);
    }

    [Theory]
    [InlineData(ChatChannel.Private)]
    [InlineData(ChatChannel.Alliance)]
    public void RestrictedChannelsHideBodyInPreview(ChatChannel channel)
    {
        var inbox = new ChatInbox();
        var line = inbox.Accept(Chat(body: "内容仅限聊天窗口", channel: channel, target: "ME"), "me", false, 0);
        Assert.Equal("内容仅限聊天窗口", line?.Body);
        Assert.Contains("同名玩家", inbox.Preview(0));
        Assert.DoesNotContain("内容仅限聊天窗口", inbox.Preview(0));
    }

    [Fact]
    public void MisroutedPrivateAndForgedSystemChannelsAreRejected()
    {
        var inbox = new ChatInbox();
        Assert.Null(inbox.Accept(Chat(channel: ChatChannel.Private), "me", false, 0));
        Assert.Null(inbox.Accept(Chat(channel: ChatChannel.Private, target: "else"), "me", false, 0));
        Assert.Null(inbox.Accept(Chat(channel: ChatChannel.System), "me", false, 0));
        Assert.Null(inbox.Accept(Chat(), "", false, 0));
        Assert.NotNull(inbox.Accept(Chat("me", channel: ChatChannel.Private, target: "other"), "me", false, 0));
        Assert.Equal(0, inbox.Unread);
        Assert.Null(inbox.Preview(0));
    }

    [Fact]
    public void RichTextAndNewlinesAreLiteral_UnicodeTruncationStaysValid()
    {
        var packet = Chat(body: "<size=50>hello</size>\r\n\t下一行\u202E");
        packet.SenderName = "<b>name</b>";
        var inbox = new ChatInbox();
        var line = inbox.Accept(packet, "me", false, 0);
        Assert.Equal("＜size=50＞hello＜/size＞ 下一行", line?.Body);
        Assert.Equal("＜b＞name＜/b＞", line?.Sender);
        Assert.DoesNotContain("<", inbox.Preview(0));
        Assert.Equal("字…", ChatInbox.PlainText("字😀啊", 2));
        Assert.Null(inbox.Accept(Chat(body: " \u200B\r\n "), "me", false, 1));
    }
}

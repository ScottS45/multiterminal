using System;
using System.IO;
using System.Text.Json;
using MultiTerminal.Conversation;
using Xunit;

namespace MultiTerminal.Tests;

public sealed class ConversationAttachmentTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mt-files-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("shift.teclog", ".teclog")]
    [InlineData("report.pdf", ".pdf")]
    [InlineData("README", "")]
    [InlineData("preview.svg", ".svg")]
    [InlineData("app.exe", ".exe")]
    public void ArbitraryFilesStayLocalAndKeepTheirBytes(string name, string extension)
    {
        var store = new ConversationStore(_root);
        byte[] contents = { 0, 255, 1, 54, 89 };
        using var upload = store.BeginAttachment(name);
        upload.Stream.Write(contents);
        var attachment = upload.Complete();

        Assert.Equal(name, attachment.Name);
        Assert.Equal(extension, Path.GetExtension(attachment.Path));
        Assert.False(attachment.IsInlineImage);
        Assert.True(store.OwnsAttachment(attachment));
        Assert.NotEqual(store.AttachmentRoot, Path.GetDirectoryName(attachment.Path));
        Assert.Equal(contents, File.ReadAllBytes(attachment.Path));

        var input = JsonSerializer.SerializeToElement(CodexConversationClient.AttachmentInput(attachment));
        Assert.Equal("text", input.GetProperty("type").GetString());
        Assert.Contains(name, input.GetProperty("text").GetString());
    }

    [Fact]
    public void PreservesNativeImageInputAndSupportsLargeOrEmptyFiles()
    {
        var store = new ConversationStore(_root);
        byte[] png = { 137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 0 };
        var image = store.AddImage(png, "screenshot.png");
        Assert.True(image.IsInlineImage);
        Assert.True(store.OwnsAttachment(image));
        Assert.Equal("localImage", JsonSerializer.SerializeToElement(CodexConversationClient.AttachmentInput(image)).GetProperty("type").GetString());

        using var big = store.BeginAttachment("large.png");
        big.Stream.Write(png);
        big.Stream.SetLength(21L * 1024 * 1024);
        var file = big.Complete();
        Assert.False(file.IsInlineImage);
        Assert.Equal(21L * 1024 * 1024, new FileInfo(file.Path).Length);

        using var empty = store.BeginAttachment("empty");
        Assert.Equal(0, new FileInfo(empty.Complete().Path).Length);
    }

    [Fact]
    public void DisposingAnIncompleteUploadRemovesItsTemporaryFile()
    {
        var store = new ConversationStore(_root);
        using (var upload = store.BeginAttachment("canceled.zip")) upload.Stream.WriteByte(1);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "files")));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}

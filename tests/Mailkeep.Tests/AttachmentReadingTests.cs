using Mailkeep.Core;
using Mailkeep.Infrastructure;
using MimeKit;

namespace Mailkeep.Tests;

public sealed class AttachmentReadingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mailkeep-tests", Guid.NewGuid().ToString("N"));
    private readonly MailkeepServices _services;

    public AttachmentReadingTests()
    {
        _services = new MailkeepServices(_root);
        _services.Database.Initialize();
    }

    [Theory]
    [InlineData("attachment.EXE")]
    [InlineData("script.Js")]
    [InlineData("script.vbs")]
    [InlineData("document.hta")]
    [InlineData("shortcut.lnk")]
    [InlineData("photo.scr")]
    [InlineData("invoice.pdf.bat")]
    [InlineData("run.ps1")]
    [InlineData("picture.jpg.CMD. ")]
    [InlineData("program.com")]
    [InlineData("installer.msi")]
    [InlineData("image.iso")]
    [InlineData("note.one")]
    [InlineData("picture.exe.pdf")]
    [InlineData("macro.docm")]
    [InlineData("macro.dotm")]
    [InlineData("macro.xlsm")]
    [InlineData("macro.xltm")]
    [InlineData("macro.xlsb")]
    [InlineData("macro.pptm")]
    [InlineData("macro.potm")]
    [InlineData("macro.ppsm")]
    [InlineData("macro.ppam")]
    [InlineData("macro.sldm")]
    [InlineData("invoice.pdf.docm")]
    [InlineData("page.html")]
    [InlineData("page.HTM")]
    [InlineData("page.xhtml")]
    [InlineData("page.xht")]
    [InlineData("page.shtml")]
    [InlineData("drawing.svg")]
    [InlineData("drawing.svgz")]
    [InlineData("saved.mht")]
    [InlineData("saved.mhtml")]
    [InlineData("invoice\u202Efdp.txt")]
    public void UnsafeNamesAreBlockedBeforeShellLaunch(string name)
    {
        Assert.Throws<InvalidDataException>(() => AttachmentSafety.EnsureCanOpen(name));
    }

    [Fact]
    public void DisplayRemovesDirectionOverridesAndOrdinaryDottedNamesRemainOpenable()
    {
        Assert.Equal("invoicefdp.exe", AttachmentSafety.DisplayName("invoice\u202Efdp.exe"));
        AttachmentSafety.EnsureCanOpen("report.v2.pdf");
        AttachmentSafety.EnsureCanOpen("family.photo.jpg");
        AttachmentSafety.EnsureCanOpen("report.docx");
        AttachmentSafety.EnsureCanOpen("budget.xlsx");
        AttachmentSafety.EnsureCanOpen("slides.pptx");
    }

    [Theory]
    [InlineData("data:image/png;base64,AA==", ".png")]
    [InlineData("data:IMAGE/JPEG;base64,AA==", ".jpg")]
    [InlineData("data:image/webp,x", ".webp")]
    [InlineData("data:image/svg+xml;base64,AA==", null)]
    [InlineData("data:image/svg+xml,%3Csvg%3E", null)]
    [InlineData("data:text/html,x", null)]
    [InlineData("data:,x", null)]
    [InlineData("https://example.invalid/a.png", null)]
    public void OnlyRasterDataPicturesCanBeSaved(string address, string? extension)
        => Assert.Equal(extension, AttachmentSafety.DataPictureExtension(address));

    [Fact]
    public void SaveAllNamesNeverOverwriteAnExistingFile()
    {
        var folder = Path.Combine(_root, "save-all");
        Directory.CreateDirectory(folder);
        var free = AttachmentSafety.UniqueSavePath(folder, "report.pdf");
        Assert.Equal(Path.Combine(folder, "report.pdf"), free);
        File.WriteAllText(free, "existing");
        var second = AttachmentSafety.UniqueSavePath(folder, "report.pdf");
        Assert.Equal(Path.Combine(folder, "report (2).pdf"), second);
        File.WriteAllText(second, "second");
        Assert.Equal(Path.Combine(folder, "report (3).pdf"), AttachmentSafety.UniqueSavePath(folder, "report.pdf"));
        Directory.CreateDirectory(Path.Combine(folder, "report (3).pdf"));
        Assert.Equal(Path.Combine(folder, "report (4).pdf"), AttachmentSafety.UniqueSavePath(folder, "report.pdf"));
        // Names without an extension and with several dots keep their shape.
        File.WriteAllText(Path.Combine(folder, "picture-1"), "x");
        Assert.Equal(Path.Combine(folder, "picture-1 (2)"), AttachmentSafety.UniqueSavePath(folder, "picture-1"));
        File.WriteAllText(Path.Combine(folder, "archive.tar.gz"), "x");
        Assert.Equal(Path.Combine(folder, "archive.tar (2).gz"), AttachmentSafety.UniqueSavePath(folder, "archive.tar.gz"));
        // The existing file is untouched.
        Assert.Equal("existing", File.ReadAllText(Path.Combine(folder, "report.pdf")));
    }

    [Theory]
    [InlineData(MailContract.LiveSource)]
    [InlineData(MailContract.ArchiveSource)]
    public void DuplicateNamesExtractDistinctDecodedContentWithoutChangingTheMessage(string source)
    {
        using var message = new MimeMessage();
        message.Body = new Multipart("mixed")
        {
            new TextPart("plain") { Text = "The letter" },
            FilePart("report.bin", [0, 255, 13, 10, 128]),
            FilePart("report.bin", [1, 2, 3])
        };
        var (id, raw) = Store(message, source);
        var before = File.ReadAllBytes(raw);
        var content = _services.Database.GetMessage(id)!;
        Assert.Equal(2, content.Attachments.Count);
        var first = _services.Database.ExtractAttachment(id, 0);
        var second = _services.Database.ExtractAttachment(id, 1);
        Assert.NotEqual(first, second);
        if (OperatingSystem.IsWindows())
            Assert.Equal("[ZoneTransfer]\r\nZoneId=3\r\n", File.ReadAllText(first + ":Zone.Identifier"));
        Assert.Equal(new byte[] { 0, 255, 13, 10, 128 }, File.ReadAllBytes(first));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(second));
        Assert.Equal(before, File.ReadAllBytes(raw));
        Assert.Throws<ArgumentOutOfRangeException>(() => _services.Database.ExtractAttachment(id, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => _services.Database.ExtractAttachment(id, 2));
    }

    [Theory]
    [InlineData("../../outside.txt", "outside.txt")]
    [InlineData("..\\..\\outside.txt", "outside.txt")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("...", "attachment")]
    public void AttachmentNamesStayInsideThePreviewDirectory(string name, string expected)
    {
        using var message = new MimeMessage { Body = new Multipart("mixed")
        {
            new TextPart("plain") { Text = "The letter" }, FilePart(name, [7])
        } };
        var (id, _) = Store(message);
        var output = _services.Database.ExtractAttachment(id, 0);
        Assert.Equal(expected, Path.GetFileName(output));
        Assert.StartsWith(Path.GetFullPath(_services.Paths.PreviewDirectory) + Path.DirectorySeparatorChar, Path.GetFullPath(output));
        Assert.Equal(expected, _services.Database.GetMessage(id)!.Attachments[0].FileName);
    }

    [Fact]
    public void InlineImagesUseIncludedBytesWhileRemoteAndMissingImagesRemainUnchanged()
    {
        var builder = new BodyBuilder
        {
            HtmlBody = "<img src=\"cid:logo%40fixture\"><div background='cid:logo@fixture' style=\"background:url(cid:logo@fixture)\"></div>"
                + "<img src='https://example.invalid/remote.png'><img src='cid:missing'><p>cid:logo@fixture</p>"
        };
        var image = builder.LinkedResources.Add("logo.png", new byte[] { 1, 2, 3 }, new ContentType("image", "png"));
        image.ContentId = "logo@fixture";
        using var message = new MimeMessage { Body = builder.ToMessageBody() };
        var (id, raw) = Store(message);
        var original = File.ReadAllBytes(raw);
        var html = _services.Database.GetMessage(id)!.BodyHtml!;
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(html, "data:image/png;base64,AQID").Count);
        Assert.Contains("https://example.invalid/remote.png", html);
        Assert.Contains("src='cid:missing'", html);
        Assert.Contains("<p>cid:logo@fixture</p>", html);
        Assert.Equal(original, File.ReadAllBytes(raw));
    }

    [Fact]
    public void AContentIdOnANonImageDoesNotBecomeAnEmbeddedImage()
    {
        var builder = new BodyBuilder { HtmlBody = "<img src='cid:document'>" };
        var file = builder.LinkedResources.Add("document.txt", new byte[] { 65 }, new ContentType("text", "plain"));
        file.ContentId = "document";
        using var message = new MimeMessage { Body = builder.ToMessageBody() };
        var (id, _) = Store(message);
        Assert.Contains("src='cid:document'", _services.Database.GetMessage(id)!.BodyHtml);
    }

    [Fact]
    public void AttachedEmailCanBeSavedAsAnEmail()
    {
        using var nested = new MimeMessage { Subject = "Original subject", Body = new TextPart("plain") { Text = "Original body" } };
        using var message = new MimeMessage { Body = new Multipart("mixed")
        {
            new TextPart("plain") { Text = "Forwarded below" },
            new MessagePart { Message = nested, ContentDisposition = new ContentDisposition("attachment") }
        } };
        var (id, _) = Store(message);
        var output = _services.Database.ExtractAttachment(id, 0);
        Assert.Equal("message.eml", Path.GetFileName(output));
        using var saved = MimeMessage.Load(output);
        Assert.Equal("Original subject", saved.Subject);
        Assert.Equal("Original body", saved.TextBody.TrimEnd('\r', '\n'));
    }

    [Theory]
    [InlineData(MailContract.LiveSource)]
    [InlineData(MailContract.ArchiveSource)]
    public void ReadingPreservesReplyToMailboxesAndHandlesMissingOriginal(string source)
    {
        using var message = new MimeMessage { Body = new TextPart("plain") { Text = "Reply fixture" } };
        message.ReplyTo.Add(new MailboxAddress("Reply desk", "reply@example.invalid"));
        message.ReplyTo.Add(new MailboxAddress("Second desk", "second@example.invalid"));
        var (id, raw) = Store(message, source);
        var original = File.ReadAllBytes(raw);
        var replyTo = _services.Database.GetMessage(id)!.ReplyTo;
        Assert.Equal(new[] { "reply@example.invalid", "second@example.invalid" }, replyTo.Select(value => MailboxAddress.Parse(value).Address));
        Assert.Equal("Reply desk", MailboxAddress.Parse(replyTo[0]).Name);
        Assert.Equal(original, File.ReadAllBytes(raw));
        File.Delete(raw);
        Assert.Empty(_services.Database.GetMessage(id)!.ReplyTo);
    }

    private (long Id, string Raw) Store(MimeMessage message, string source = MailContract.LiveSource)
    {
        using var bytes = new MemoryStream();
        message.WriteTo(bytes);
        var raw = _services.Blobs.Put(bytes.ToArray());
        var id = _services.Database.Upsert(new MessageInput(source, "attachment-fixture", LocalFolderKinds.Inbox,
            Guid.NewGuid().ToString("N"), null, 0, "Attachment fixture", "sender@example.invalid", "Sender",
            ["recipient@example.invalid"], DateTimeOffset.UtcNow, bytes.Length, false, message.Attachments.Count(),
            message.TextBody ?? "", message.HtmlBody, raw));
        return (id, _services.Blobs.FullPath(raw));
    }

    private static MimePart FilePart(string name, byte[] bytes) => new("application", "octet-stream")
    {
        FileName = name, ContentDisposition = new ContentDisposition("attachment") { FileName = name },
        Content = new MimeContent(new MemoryStream(bytes)), ContentTransferEncoding = ContentEncoding.Base64
    };

    public void Dispose()
    {
        var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "mailkeep-tests")) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(_root).StartsWith(parent, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Invalid test root");
        Directory.Delete(_root, recursive: true);
    }
}

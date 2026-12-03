using System;
using System.IO;
using System.Linq;

namespace MultiTerminal.Conversation
{
    // Generic files stay outside the image-only WebView origin. Publish the attachment only after its copy succeeds.
    internal sealed class ConversationAttachmentUpload : IDisposable
    {
        private const long InlineImageLimit = 20 * 1024 * 1024;
        private readonly string _images;
        private readonly string _files;
        private readonly string _stagingPath;
        private readonly ConversationAttachment _attachment;
        private bool _complete;

        internal FileStream Stream { get; }

        internal ConversationAttachmentUpload(string images, string files, string name)
        {
            _images = images;
            _files = files;
            string filename = Path.GetFileName(name ?? "");
            _attachment = new() { Name = string.IsNullOrWhiteSpace(filename) ? "Attachment" : filename };
            Directory.CreateDirectory(files);
            _stagingPath = Path.Combine(files, _attachment.Id + ".upload");
            Stream = new FileStream(_stagingPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }

        internal ConversationAttachment Complete()
        {
            Span<byte> header = stackalloc byte[12];
            Stream.Position = 0;
            int bytes = Stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            var format = Stream.Length <= InlineImageLimit ? ImageFormat(header[..bytes]) : default;
            Stream.Dispose();

            _attachment.Mime = format.Mime ?? "application/octet-stream";
            var extension = format.Extension ?? Path.GetExtension(_attachment.Name);
            if (extension.Length > 32 || extension.Skip(1).Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-' && character != '_'))
                extension = "";
            string target = Path.Combine(_attachment.IsInlineImage ? _images : _files, _attachment.Id + extension);
            File.Move(_stagingPath, target);
            _complete = true;
            _attachment.Path = target;
            return _attachment;
        }

        private static (string Extension, string Mime) ImageFormat(ReadOnlySpan<byte> bytes)
        {
            if (bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return (".png", "image/png");
            if (bytes.StartsWith(new byte[] { 255, 216, 255 })) return (".jpg", "image/jpeg");
            if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)) return (".gif", "image/gif");
            if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8)) return (".webp", "image/webp");
            return default;
        }

        public void Dispose()
        {
            Stream.Dispose();
            if (_complete) return;
            try { File.Delete(_stagingPath); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}

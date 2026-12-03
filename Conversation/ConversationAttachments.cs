using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument
    {
        private const int AttachmentChunkSize = 512 * 1024;
        private ConversationAttachmentUpload _attachmentUpload;
        private string _attachmentUploadId;
        private long _attachmentUploadSize;
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
            Justification = "The import disposes its cancellation source when the asynchronous copy exits. Closing the document cancels it.")]
        private CancellationTokenSource _attachmentImport;

        private void ShowAttachment(ConversationAttachment attachment)
        {
            _draftAttachments[attachment.Id] = attachment;
            Post("attachment", AttachmentData(attachment));
        }

        private async Task ChooseFilesAsync()
        {
            if (_attachmentImport != null) return;
            using var picker = new OpenFileDialog { Filter = "All files|*.*", Multiselect = true,
                Title = "Attach files", DereferenceLinks = false, RestoreDirectory = true };
            if (picker.ShowDialog(this) != DialogResult.OK) return;

            using var import = new CancellationTokenSource();
            _attachmentImport = import;
            try
            {
                foreach (string path in picker.FileNames)
                {
                    if (_disposing) break;
                    try
                    {
                        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        using var upload = _store.BeginAttachment(Path.GetFileName(path));
                        await source.CopyToAsync(upload.Stream, import.Token);
                        if (!_disposing) ShowAttachment(upload.Complete());
                    }
                    catch (OperationCanceledException) when (import.IsCancellationRequested) { break; }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        Post("error", new { message = $"Could not attach {Path.GetFileName(path)}. {error.Message}" });
                    }
                }
            }
            finally { _attachmentImport = null; }
        }

        private void EnsureAttachmentsReady()
        {
            if (_attachmentUpload != null || _attachmentImport != null)
                throw new InvalidOperationException("Wait for the files to finish attaching, then send.");
        }

        private void HandleAttachmentUpload(JsonElement request)
        {
            string id = String(request, "uploadId");
            string action = String(request, "action");
            if (action == "cancel")
            {
                if (id == _attachmentUploadId) CancelAttachmentUpload();
                return;
            }

            string message = null;
            try
            {
                if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("The file attachment request is incomplete.");
                if (action == "begin")
                {
                    if (!request.TryGetProperty("size", out var size) || !size.TryGetInt64(out var length) || length < 0)
                        throw new InvalidOperationException("The file attachment size is invalid.");
                    CancelAttachmentUpload();
                    _attachmentUpload = _store.BeginAttachment(String(request, "name", "Attachment"));
                    _attachmentUploadId = id;
                    _attachmentUploadSize = length;
                }
                else if (_attachmentUpload == null || id != _attachmentUploadId)
                    throw new InvalidOperationException("This file transfer is no longer active. Attach the file again.");
                else if (action == "finish")
                {
                    if (_attachmentUpload.Stream.Length != _attachmentUploadSize)
                        throw new InvalidOperationException("The file transfer did not finish. Attach it again.");
                    ShowAttachment(_attachmentUpload.Complete());
                    CancelAttachmentUpload();
                }
                else if (action == "append")
                {
                    // The transport limit applies per chunk, regardless of the file's total size or type.
                    string encoded = String(request, "data");
                    if (encoded == null || encoded.Length > (AttachmentChunkSize + 2) / 3 * 4)
                        throw new InvalidOperationException("The file attachment chunk is invalid.");
                    byte[] bytes = Convert.FromBase64String(encoded);
                    if (bytes.Length > AttachmentChunkSize) throw new InvalidOperationException("The file attachment chunk is too large.");
                    if (bytes.LongLength > _attachmentUploadSize - _attachmentUpload.Stream.Position)
                        throw new InvalidOperationException("The file transfer exceeded its reported size.");
                    _attachmentUpload.Stream.Write(bytes);
                }
                else throw new InvalidOperationException("Unsupported file transfer action.");
            }
            catch (Exception error) when (error is InvalidOperationException or FormatException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                if (id == _attachmentUploadId) CancelAttachmentUpload();
                message = error.Message;
            }
            Post("attachmentUploadResult", new { id, message });
        }

        private void CancelAttachmentUpload()
        {
            _attachmentUpload?.Dispose();
            _attachmentUpload = null;
            _attachmentUploadId = null;
            _attachmentUploadSize = 0;
        }
    }
}

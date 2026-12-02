using Gallery.Contracts.Uploads;

namespace Gallery.Worker.Application.Processing;

public static class ProcessingFailure
{
    private const string Sha256DataKey = "Gallery.OriginalSha256";

    public static void Tag(Exception exception, string originalSha256) =>
        exception.Data[Sha256DataKey] = originalSha256;

    public static UploadRejected Reject(ProcessUpload message, Exception exception) =>
        new(
            message.UploadId,
            RejectionReason.ProcessingFailed,
            exception.Message,
            exception.Data[Sha256DataKey] as string);
}

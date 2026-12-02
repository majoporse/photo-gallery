namespace Gallery.Contracts.Uploads;

/// <summary>
/// The worker's answer for an Upload it will not render. A terminal processing
/// failure also carries the content hash needed to remove partial Derivatives.
/// </summary>
public sealed record UploadRejected(
    string UploadId,
    RejectionReason Reason,
    string? Detail = null,
    string? OriginalSha256 = null);

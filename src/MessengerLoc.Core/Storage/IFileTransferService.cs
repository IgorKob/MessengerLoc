namespace MessengerLoc.Core.Storage;

/// <summary>
/// Extension point for Phase 2 peer-to-peer file transfer over the existing TCP framing transport.
/// </summary>
public interface IFileTransferService
{
    Task<Guid> OfferFileAsync(Guid peerId, string filePath, CancellationToken cancellationToken = default);
    Task AcceptFileAsync(Guid transferId, string destinationPath, CancellationToken cancellationToken = default);
    Task RejectFileAsync(Guid transferId, CancellationToken cancellationToken = default);
}

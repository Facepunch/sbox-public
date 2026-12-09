namespace Sandbox.Services;

/// <summary>
/// Upload progress returned by the native Steam Workshop update.
/// </summary>
internal readonly record struct WorkshopProgress( ulong BytesProcessed, ulong BytesTotal, float Percent, Storage.Publisher.UpdateStatus Status );

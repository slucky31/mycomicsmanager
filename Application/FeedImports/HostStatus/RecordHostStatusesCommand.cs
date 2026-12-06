using Application.Abstractions.Messaging;

namespace Application.FeedImports.HostStatus;

// Reads the Debrid-Link status page and keeps the hosts whose state changed (HostStatusChange).
// Refresh: read now, not from the states cached a few minutes (Check now on Settings, Debrid-Link hosts).
public record RecordHostStatusesCommand(bool Refresh = false) : ICommand<RecordHostStatusesResult>;

// CameBackUp: hosts that were down at the previous reading and are up now.
public sealed record RecordHostStatusesResult(int Changes, IReadOnlyList<string> CameBackUp, int Deleted);

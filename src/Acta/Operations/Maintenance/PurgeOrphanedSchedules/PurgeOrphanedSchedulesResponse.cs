namespace Acta;

/// <summary>Rows deleted by one <see cref="PurgeOrphanedSchedulesCommand"/> batch.</summary>
internal readonly record struct PurgeOrphanedSchedulesResponse(int Purged);

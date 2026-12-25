using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// A scan, the adoption worker and an administrator can all be changing one folder's files. Each saves
/// only what it read, so the loser of a race finds out here and starts again from the current rows.
/// </summary>
internal static class LibraryConflicts
{
    /// <summary>How many times a change is tried again before it is reported.</summary>
    public const int MaxTries = 4;

    public static bool IsConflict(Exception exception) =>
        exception is DbUpdateConcurrencyException
        || exception is DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } };
}

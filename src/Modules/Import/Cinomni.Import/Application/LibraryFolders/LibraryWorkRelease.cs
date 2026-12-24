using Cinomni.Import.Contracts;
using Cinomni.Import.Persistence;
using Cinomni.Operations.Transactions;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Import.Application.LibraryFolders;

/// <summary>
/// What removing a title from the library means for its files. They stay on the disk and are left out, so
/// that the next scan does not put straight back what somebody just removed. Taking one back into account
/// is an explicit action.
/// </summary>
public sealed class LibraryWorkRelease(ImportDbContext dbContext, IUnitOfWork unitOfWork)
{
    /// <summary>Idempotent: files already let go of no longer name the work.</summary>
    /// <param name="filesDeleted">Whether the files Import landed are being deleted along with the title.</param>
    public async Task ReleaseAsync(Guid workId, bool filesDeleted, CancellationToken cancellationToken = default)
    {
        for (var tries = 1; ; tries++)
        {
            dbContext.ChangeTracker.Clear();
            try
            {
                await unitOfWork.ExecuteAsync(
                    async token =>
                    {
                        var files = await dbContext.LibraryFiles.Where(file => file.WorkId == workId).ToListAsync(token);
                        foreach (var file in files)
                        {
                            if (file.State == LibraryFileState.Missing)
                            {
                                // Neither the title nor the file is there any more.
                                dbContext.LibraryFiles.Remove(file);
                            }
                            else if (IsLetGo(file, filesDeleted))
                            {
                                file.LoseWork("Its title was removed from the library.");
                            }
                            else
                            {
                                file.UnlinkWork();
                            }
                        }

                        dbContext.LibraryWorks.RemoveRange(
                            await dbContext.LibraryWorks.Where(work => work.WorkId == workId).ToListAsync(token));
                        await dbContext.SaveChangesAsync(token);
                    },
                    cancellationToken);
                return;
            }
            catch (Exception exception) when (LibraryConflicts.IsConflict(exception) && tries < LibraryConflicts.MaxTries)
            {
                // A worker changed one of them meanwhile.
            }
        }
    }

    /// <summary>
    /// What played for the title, or was about to. So is a file that is being deleted with it, whatever was
    /// thought of it: deleting may have to wait for a disk, and a scan that ran meanwhile and found a file
    /// without a word about it would bring the title back. Its row goes when the file does. One that somebody
    /// had left out stays that: it was not the title's any more, and is not deleted with it.
    /// </summary>
    private static bool IsLetGo(LibraryFile file, bool filesDeleted) =>
        file.State is LibraryFileState.Registered or LibraryFileState.Adopting or LibraryFileState.Duplicate
        || (filesDeleted && file.Origin == LibraryFileOrigin.Imported && file.State != LibraryFileState.Ignored);
}

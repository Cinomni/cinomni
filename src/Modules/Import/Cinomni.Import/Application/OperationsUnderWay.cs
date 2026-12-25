using Cinomni.Import.Contracts;
using Cinomni.Import.Files;
using Cinomni.Import.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Cinomni.Import.Application;

/// <summary>
/// Keeps <see cref="OperationUnderWay"/>. It is written past the job that is being worked on, which must not
/// be saved half-way: a job that says it is moving files is one nobody would take up again.
/// </summary>
public sealed class OperationsUnderWay(ImportDbContext dbContext)
{
    /// <summary>
    /// Writes down what is about to happen. It is saved when this returns; when it could not be, nothing may
    /// be done to the file.
    /// </summary>
    public Task BeginAsync(
        Guid importJobId,
        FileOperationType type,
        string fromPath,
        string toPath,
        FileContent content,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var operation = new OperationUnderWay
        {
            ImportJobId = importJobId,
            Type = type,
            FromPath = fromPath,
            ToPath = toPath,
            Fingerprint = content.Fingerprint,
            ContentWrittenAt = content.WrittenAt.ToUniversalTime(),
            StartedAt = now.ToUniversalTime(),
        };
        return dbContext.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO import.operations_under_way
                (id, import_job_id, type, from_path, to_path, fingerprint, content_written_at, started_at)
            VALUES
                ({operation.Id}, {operation.ImportJobId}, {operation.Type.ToString()}, {operation.FromPath}, {operation.ToPath},
                 {operation.Fingerprint}, {operation.ContentWrittenAt}, {operation.StartedAt})
            """,
            cancellationToken);
    }

    /// <summary>What earlier runs of the job were cut short in, oldest first.</summary>
    public async Task<IReadOnlyList<OperationUnderWay>> ListAsync(Guid importJobId, CancellationToken cancellationToken = default) =>
        await dbContext.OperationsUnderWay.AsNoTracking()
            .Where(operation => operation.ImportJobId == importJobId)
            .OrderBy(operation => operation.StartedAt)
            .ToListAsync(cancellationToken);

    /// <summary>
    /// Forgets what the job's own record says from now on. Called in the transaction that saves that record.
    /// </summary>
    /// <param name="toPaths">Where the files went whose operations are over.</param>
    public Task EndAsync(Guid importJobId, IReadOnlyCollection<string> toPaths, CancellationToken cancellationToken = default) =>
        toPaths.Count == 0
            ? Task.CompletedTask
            : dbContext.OperationsUnderWay
                .Where(operation => operation.ImportJobId == importJobId && toPaths.Contains(operation.ToPath))
                .ExecuteDeleteAsync(cancellationToken);
}

using Microsoft.EntityFrameworkCore;

namespace Cinomni.Import.Persistence;

/// <summary>
/// EF Core context for the Import module. Owns the <c>import</c> schema: the
/// persisted, recoverable import jobs plus their <b>per-file matches</b>, file operations and
/// append-only history trail. The <c>file_matches</c> table is materialised by the series
/// slice, because a season pack lands many files under one job and every per-file value — target
/// path, asset id, units, media info — has to live somewhere other than the root.
/// </summary>
public sealed class ImportDbContext(DbContextOptions<ImportDbContext> options)
    : DbContext(options)
{
    public const string SchemaName = "import";

    public DbSet<ImportJob> Jobs => Set<ImportJob>();

    public DbSet<ImportFileMatch> Matches => Set<ImportFileMatch>();

    public DbSet<FileOperation> Operations => Set<FileOperation>();

    public DbSet<OperationUnderWay> OperationsUnderWay => Set<OperationUnderWay>();

    public DbSet<ImportHistoryRecord> History => Set<ImportHistoryRecord>();

    public DbSet<StoodDownAttempt> StoodDownAttempts => Set<StoodDownAttempt>();

    public DbSet<LibraryRoot> LibraryRoots => Set<LibraryRoot>();

    public DbSet<LibraryScan> LibraryScans => Set<LibraryScan>();

    public DbSet<LibraryScanSkip> LibraryScanSkips => Set<LibraryScanSkip>();

    public DbSet<LibraryFile> LibraryFiles => Set<LibraryFile>();

    public DbSet<LibraryWork> LibraryWorks => Set<LibraryWork>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(SchemaName);

        var job = modelBuilder.Entity<ImportJob>();
        job.ToTable("import_jobs");
        job.HasKey(x => x.Id);
        job.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
        job.Property(x => x.SourcePath).HasMaxLength(2048);
        job.Property(x => x.MatchedFilePath).HasMaxLength(2048);
        job.Property(x => x.MatchedFileHash).HasMaxLength(128);
        job.Property(x => x.TargetPath).HasMaxLength(2048);
        job.Property(x => x.Reason).HasMaxLength(500);
        job.Property(x => x.ReasonCode).HasMaxLength(ImportJob.ReasonCodeMaxLength);
        job.Property(x => x.FailureClass).HasConversion<string>().HasMaxLength(20);
        job.Property(x => x.MediaInfoJson).HasColumnType("jsonb");
        job.Property(x => x.RequestedUnitsJson).HasColumnType("jsonb");
        job.Ignore(x => x.RequestedUnitIds);
        job.Ignore(x => x.HasUnfinishedWork);
        // One import per completed download (idempotency of DownloadCompleted: get-or-create keys here).
        job.HasIndex(x => x.DownloadTaskId).IsUnique().HasDatabaseName("ix_import_jobs_download_task_id");
        job.HasIndex(x => x.IntentId).HasDatabaseName("ix_import_jobs_intent_id");
        // Pending-job lookups skip the terminal states (partial index).
        job.HasIndex(x => x.State).HasDatabaseName("ix_import_jobs_state");
        // What the every-minute look for due imports reads.
        job.HasIndex(x => x.NextAttemptAt)
            .HasFilter("state = 'Pending'")
            .HasDatabaseName("ix_import_jobs_pending");
        job.HasMany(x => x.Matches).WithOne().HasForeignKey(x => x.ImportJobId).OnDelete(DeleteBehavior.Cascade);
        job.HasMany(x => x.Operations).WithOne().HasForeignKey(x => x.ImportJobId).OnDelete(DeleteBehavior.Cascade);
        job.HasMany(x => x.History).WithOne().HasForeignKey(x => x.ImportJobId).OnDelete(DeleteBehavior.Cascade);

        var match = modelBuilder.Entity<ImportFileMatch>();
        match.ToTable("import_file_matches");
        match.HasKey(x => new { x.ImportJobId, x.Seq });
        match.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
        match.Property(x => x.SourcePath).HasMaxLength(2048);
        match.Property(x => x.Hash).HasMaxLength(128);
        match.Property(x => x.TargetPath).HasMaxLength(2048);
        match.Property(x => x.Reason).HasMaxLength(500);
        match.Property(x => x.ReasonCode).HasMaxLength(ImportJob.ReasonCodeMaxLength);
        match.Property(x => x.MediaInfoJson).HasColumnType("jsonb");
        // The asset id is the join into library.media_assets; unique because a match mints exactly one
        // asset id and reuses it forever — two matches sharing one would break the retry guarantee.
        match.HasIndex(x => x.AssetId).IsUnique().HasDatabaseName("ux_import_file_matches_asset_id");
        // Finding another import that already landed the same content.
        match.HasIndex(x => x.Hash).HasDatabaseName("ix_import_file_matches_hash");

        var operation = modelBuilder.Entity<FileOperation>();
        operation.ToTable("file_operations");
        operation.HasKey(x => new { x.ImportJobId, x.Seq });
        operation.Property(x => x.Type).HasConversion<string>().HasMaxLength(20);
        operation.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
        operation.Property(x => x.FromPath).HasMaxLength(2048);
        operation.Property(x => x.ToPath).HasMaxLength(2048);
        operation.Property(x => x.Fingerprint).HasMaxLength(128);

        var underWay = modelBuilder.Entity<OperationUnderWay>();
        underWay.ToTable("operations_under_way");
        underWay.HasKey(x => x.Id);
        underWay.Property(x => x.Id).ValueGeneratedNever();
        underWay.Property(x => x.Type).HasConversion<string>().HasMaxLength(20);
        underWay.Property(x => x.FromPath).HasMaxLength(2048);
        underWay.Property(x => x.ToPath).HasMaxLength(2048);
        underWay.Property(x => x.Fingerprint).HasMaxLength(128);
        underWay.HasIndex(x => x.ImportJobId).HasDatabaseName("ix_operations_under_way_import_job_id");
        underWay.HasOne<ImportJob>().WithMany().HasForeignKey(x => x.ImportJobId).OnDelete(DeleteBehavior.Cascade);

        var history = modelBuilder.Entity<ImportHistoryRecord>();
        history.ToTable("import_history");
        history.HasKey(x => new { x.ImportJobId, x.Seq });
        history.Property(x => x.FromState).HasConversion<string>().HasMaxLength(20);
        history.Property(x => x.ToState).HasConversion<string>().HasMaxLength(20);
        history.Property(x => x.Trigger).HasMaxLength(40);
        history.Property(x => x.Note).HasMaxLength(500);

        var stoodDown = modelBuilder.Entity<StoodDownAttempt>();
        stoodDown.ToTable("stood_down_attempts");
        stoodDown.HasKey(x => x.AttemptId);
        stoodDown.Property(x => x.AttemptId).ValueGeneratedNever();
        stoodDown.HasIndex(x => x.IntentId).HasDatabaseName("ix_stood_down_attempts_intent_id");

        ConfigureLibraryFolders(modelBuilder);
    }

    /// <summary>The folders the library keeps track of, their scans and what is known about each file.</summary>
    private static void ConfigureLibraryFolders(ModelBuilder modelBuilder)
    {
        var root = modelBuilder.Entity<LibraryRoot>();
        root.ToTable("library_roots");
        root.HasKey(x => x.Id);
        root.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
        root.Property(x => x.Name).HasMaxLength(LibraryRoot.NameMaxLength);
        root.Property(x => x.Path).HasMaxLength(LibraryRoot.PathMaxLength);
        root.HasIndex(x => x.Path).IsUnique().HasDatabaseName("ux_library_roots_path");
        // One configured library: two hosts starting on one database must not each add it.
        root.HasIndex(x => x.Kind)
            .IsUnique()
            .HasFilter("kind = 'Managed'")
            .HasDatabaseName("ux_library_roots_managed");

        var scan = modelBuilder.Entity<LibraryScan>();
        scan.ToTable("library_scans");
        scan.HasKey(x => x.Id);
        scan.Property(x => x.Trigger).HasConversion<string>().HasMaxLength(20);
        scan.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
        scan.Property(x => x.Phase).HasConversion<string>().HasMaxLength(20);
        scan.Property(x => x.Cursor).HasMaxLength(LibraryFile.PathMaxLength);
        scan.Property(x => x.Reason).HasMaxLength(LibraryScan.ReasonMaxLength);
        scan.Property(x => x.Detail).HasMaxLength(LibraryScan.DetailMaxLength);
        scan.Ignore(x => x.IsActive);
        scan.HasOne<LibraryRoot>().WithMany().HasForeignKey(x => x.RootId).OnDelete(DeleteBehavior.Cascade);
        // One active scan per folder, whoever asks: two requests that both saw none cannot both insert.
        scan.HasIndex(x => x.RootId)
            .IsUnique()
            .HasFilter("state IN ('Queued', 'Running')")
            .HasDatabaseName("ux_library_scans_active");
        scan.HasIndex(x => new { x.RootId, x.CreatedAt }).HasDatabaseName("ix_library_scans_root_created");

        var skip = modelBuilder.Entity<LibraryScanSkip>();
        skip.ToTable("library_scan_skips");
        skip.HasKey(x => new { x.ScanId, x.Reason });
        skip.Property(x => x.Reason).HasConversion<string>().HasMaxLength(20);
        // Deleted with its scan: only the last scans of a folder are kept.
        skip.HasOne<LibraryScan>().WithMany().HasForeignKey(x => x.ScanId).OnDelete(DeleteBehavior.Cascade);

        var file = modelBuilder.Entity<LibraryFile>();
        file.ToTable("library_files");
        file.HasKey(x => x.Id);
        file.Property(x => x.RelativePath).HasMaxLength(LibraryFile.PathMaxLength);
        file.Property(x => x.PathKey).HasMaxLength(64);
        file.Property(x => x.Fingerprint).HasMaxLength(LibraryFile.FingerprintMaxLength);
        file.Property(x => x.Identity).HasMaxLength(LibraryFile.IdentityMaxLength);
        file.Property(x => x.MediaInfoJson).HasColumnType("jsonb");
        file.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
        file.Property(x => x.ParsedTitle).HasMaxLength(LibraryFile.TitleMaxLength);
        file.Property(x => x.TitleKey).HasMaxLength(LibraryFile.TitleMaxLength);
        file.Property(x => x.Edition).HasMaxLength(LibraryFile.EditionMaxLength);
        file.Property(x => x.QualityJson).HasColumnType("jsonb");
        file.Property(x => x.MatchSource).HasConversion<string>().HasMaxLength(20);
        file.Property(x => x.Confidence).HasConversion<string>().HasMaxLength(20);
        file.Property(x => x.MatchProvider).HasMaxLength(LibraryFile.ProviderMaxLength);
        file.Property(x => x.MatchExternalId).HasMaxLength(LibraryFile.ExternalIdMaxLength);
        file.Property(x => x.MatchTitle).HasMaxLength(LibraryFile.TitleMaxLength);
        file.Property(x => x.CandidatesJson).HasColumnType("jsonb");
        file.Property(x => x.State).HasConversion<string>().HasMaxLength(20);
        file.Property(x => x.ReturnsTo).HasConversion<string>().HasMaxLength(20);
        file.Property(x => x.Reason).HasMaxLength(LibraryFile.ReasonMaxLength);
        file.Property(x => x.Detail).HasMaxLength(LibraryFile.DetailMaxLength);
        file.Property(x => x.DuplicateKind).HasConversion<string>().HasMaxLength(20);
        file.Property(x => x.Origin).HasConversion<string>().HasMaxLength(20);
        file.Property(x => x.Version).IsConcurrencyToken();
        file.HasOne<LibraryRoot>().WithMany().HasForeignKey(x => x.RootId).OnDelete(DeleteBehavior.Cascade);
        file.HasIndex(x => new { x.RootId, x.PathKey }).IsUnique().HasDatabaseName("ux_library_files_root_path");
        // One file behind an asset: what makes registering the same thing twice impossible.
        file.HasIndex(x => x.AssetId)
            .IsUnique()
            .HasFilter("state = 'Registered'")
            .HasDatabaseName("ux_library_files_registered_asset");
        file.HasIndex(x => new { x.RootId, x.State }).HasDatabaseName("ix_library_files_root_state");
        // Finding a moved file by its content, and a second name of a file by its inode.
        file.HasIndex(x => x.Fingerprint).HasDatabaseName("ix_library_files_fingerprint");
        file.HasIndex(x => x.Identity).HasDatabaseName("ix_library_files_identity");
        // Files of one title, and copies of one work.
        file.HasIndex(x => x.WorkId).HasDatabaseName("ix_library_files_work_id");
        file.HasIndex(x => new { x.MatchProvider, x.MatchExternalId }).HasDatabaseName("ix_library_files_match");
        file.HasIndex(x => x.NextAttemptAt)
            .HasFilter("state = 'Adopting'")
            .HasDatabaseName("ix_library_files_adopting");

        var work = modelBuilder.Entity<LibraryWork>();
        work.ToTable("library_works");
        work.HasKey(x => x.Id);
        work.Property(x => x.Key).HasMaxLength(LibraryWork.KeyMaxLength);
        work.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
        work.Property(x => x.Provider).HasMaxLength(LibraryFile.ProviderMaxLength);
        work.Property(x => x.ExternalId).HasMaxLength(LibraryFile.ExternalIdMaxLength);
        work.Property(x => x.Title).HasMaxLength(LibraryFile.TitleMaxLength);
        work.Property(x => x.Enrichment).HasConversion<string>().HasMaxLength(20);
        work.HasIndex(x => x.Key).IsUnique().HasDatabaseName("ux_library_works_key");
        work.HasIndex(x => x.WorkId).HasDatabaseName("ix_library_works_work_id");
        work.HasIndex(x => x.NextAttemptAt)
            .HasFilter("enrichment = 'Pending'")
            .HasDatabaseName("ix_library_works_pending");
    }
}

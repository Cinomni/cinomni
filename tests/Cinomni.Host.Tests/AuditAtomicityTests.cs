using System.Net;
using System.Text.Json;
using Cinomni.Identity.Application;
using Cinomni.Identity.Contracts;
using Cinomni.Kernel.Audit;
using Cinomni.Kernel.Results;
using Cinomni.Operations.Audit;
using Cinomni.Operations.Backup;
using Cinomni.Operations.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

/// <summary>
/// The activity log line and the change it describes commit together: when the line cannot be written
/// the change is not kept, and a call that changed nothing leaves no line saying it did.
/// </summary>
[Trait("Category", "RequiresDatabase")]
public sealed class AuditAtomicityTests : IAsyncLifetime
{
    private const string Database = "cinomni_test_audit_atomic";

    private readonly FailingAudit _failing = new();
    private InstallationTestHost _host = null!;
    private string _admin = null!;
    private Guid _adminId;

    public async Task InitializeAsync()
    {
        _host = await InstallationTestHost.StartAsync(
            Database,
            services => services.AddScoped<IAdminAudit>(provider => new SwitchedAudit(
                ActivatorUtilities.CreateInstance<AdminAuditService>(provider), _failing)));
        (_adminId, _admin) = await _host.SignInAsync("operator", UserRole.Administrator);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task A_role_change_whose_line_cannot_be_written_is_not_kept()
    {
        var (memberId, _) = await _host.SignInAsync("household-member", UserRole.Member);

        _failing.On = true;
        using var response = await _host.SendAsync(HttpMethod.Put, $"/api/identity/users/{memberId}/role", _admin,
            new { role = (int)UserRole.Administrator });
        _failing.On = false;

        Assert.False(response.IsSuccessStatusCode);
        await using var scope = _host.Services.CreateAsyncScope();
        var accounts = await scope.ServiceProvider.GetRequiredService<IUserProvisioning>().ListAsync();
        Assert.Equal(UserRole.Member, accounts.Single(a => a.Id.Value == memberId).Role);
    }

    [Fact]
    public async Task An_account_whose_line_cannot_be_written_is_not_created()
    {
        _failing.On = true;
        using var response = await _host.SendAsync(HttpMethod.Post, "/api/identity/users", _admin,
            new { username = "guest", password = InstallationTestHost.Password, role = (int)UserRole.Member });
        _failing.On = false;

        Assert.False(response.IsSuccessStatusCode);
        await using var scope = _host.Services.CreateAsyncScope();
        var accounts = await scope.ServiceProvider.GetRequiredService<IUserProvisioning>().ListAsync();
        Assert.DoesNotContain(accounts, a => a.Username == "guest");
    }

    [Fact]
    public async Task A_setup_decision_whose_line_cannot_be_written_is_not_kept()
    {
        _failing.On = true;
        using var response = await _host.SendAsync(HttpMethod.Put, "/api/operations/setup/adoption", _admin, new { skipped = true });
        _failing.On = false;

        Assert.False(response.IsSuccessStatusCode);
        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        Assert.Empty(await db.SetupDecisions.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task A_channel_that_does_not_exist_leaves_no_line_when_enabled_or_deleted()
    {
        var missing = Guid.NewGuid();
        using var enabled = await _host.SendAsync(HttpMethod.Put, $"/api/notifications/channels/{missing}/enabled", _admin,
            new { enabled = true });
        using var deleted = await _host.SendAsync(HttpMethod.Delete, $"/api/notifications/channels/{missing}", _admin);

        Assert.Equal(HttpStatusCode.NoContent, enabled.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        Assert.DoesNotContain(await db.AdminAudit.AsNoTracking().ToListAsync(), r => r.Action.StartsWith("channel.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Two_requests_to_skip_the_same_step_both_succeed_and_leave_one_decision()
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var response = await _host.SendAsync(HttpMethod.Put, "/api/operations/setup/metadata", _admin, new { skipped = true });
            return response.StatusCode;
        }));

        Assert.All(responses, status => Assert.Equal(HttpStatusCode.OK, status));
        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        Assert.Single(await db.SetupDecisions.AsNoTracking().Where(d => d.Step == "metadata").ToListAsync());
    }

    [Fact]
    public async Task A_manual_backup_that_finds_the_lock_taken_is_not_logged_as_a_failure()
    {
        var actor = _adminId;
        await using var scope = _host.Services.CreateAsyncScope();
        var administration = scope.ServiceProvider.GetRequiredService<BackupAdministration>();

        await administration.RecordManualRunAsync(
            actor,
            Result<BackupManifest>.Failure(new Error(BackupService.InProgressCode, "Another backup is running.")));

        var db = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var rows = await db.AdminAudit.AsNoTracking().Where(r => r.ActorId == actor).ToListAsync();
        var line = Assert.Single(rows);
        Assert.Equal("backup.deferred", line.Action);
        Assert.Equal(AdminAuditOutcome.Succeeded, line.Outcome);
        Assert.Equal(BackupService.InProgressCode, line.Detail);
    }

    private sealed class FailingAudit
    {
        public volatile bool On;
    }

    /// <summary>Writes the line the real way, then fails as a database that went away would.</summary>
    private sealed class SwitchedAudit(AdminAuditService inner, FailingAudit failing) : IAdminAudit
    {
        public async Task RecordAsync(AdminAuditEntry entry, CancellationToken cancellationToken = default)
        {
            await inner.RecordAsync(entry, cancellationToken);
            if (failing.On)
            {
                throw new InvalidOperationException("The activity log could not be written.");
            }
        }
    }
}

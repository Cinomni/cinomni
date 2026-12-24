using System.Net;
using System.Text.Json;
using Cinomni.Identity.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cinomni.Host.Tests;

/// <summary>Administrator recovery, own sessions and the forced password change, over real HTTP.</summary>
[Trait("Category", "RequiresDatabase")]
[Collection(MasterKeyCollection.Serial)]
public sealed class HouseholdRecoveryHttpTests
{
    private const string Database = "cinomni_test_host_household_recovery";
    private const string NewPassword = "a brand new passphrase 42";

    [Fact]
    public async Task A_temporary_password_ends_every_session_and_limits_the_account_until_it_is_changed()
    {
        await using var house = await Household.StartAsync($"{Database}_reset");
        var second = await house.TokenAsync("ana", InstallationTestHost.Password);

        using var reset = await house.SendAsync(house.Admin, HttpMethod.Post, $"/api/identity/users/{house.Ana.Id}/password-reset", new { });
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        string temporary;
        using (var body = await Household.JsonAsync(reset))
        {
            temporary = body.RootElement.GetProperty("temporaryPassword").GetString()!;
        }

        Assert.False(string.IsNullOrWhiteSpace(temporary));

        foreach (var token in new[] { house.Ana.Token, second })
        {
            using var old = await house.Host.SendAsync(HttpMethod.Get, "/api/identity/me", token);
            Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
        }

        using (var oldPassword = await house.LoginAsync("ana", InstallationTestHost.Password))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, oldPassword.StatusCode);
        }

        var token1 = await house.TokenAsync("ana", temporary);

        using (var me = await house.Host.SendAsync(HttpMethod.Get, "/api/identity/me", token1))
        using (var body = await Household.JsonAsync(me))
        {
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
            Assert.True(body.RootElement.GetProperty("mustChangePassword").GetBoolean());
            Assert.Equal("PasswordReset", body.RootElement.GetProperty("recoveryNotice").GetProperty("kind").GetString());
        }

        // Anything but the account endpoints is closed until the password is changed.
        using (var gated = await house.Host.SendAsync(HttpMethod.Get, "/api/catalog/works", token1))
        {
            Assert.Equal(HttpStatusCode.Forbidden, gated.StatusCode);
            Assert.Contains("identity.password_change_required", await gated.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        using (var changed = await house.Host.SendAsync(
            HttpMethod.Post, "/api/identity/password", token1, new { currentPassword = temporary, newPassword = NewPassword }))
        {
            Assert.True(changed.IsSuccessStatusCode, await changed.Content.ReadAsStringAsync());
        }

        var token2 = await house.TokenAsync("ana", NewPassword);
        using (var me = await house.Host.SendAsync(HttpMethod.Get, "/api/identity/me", token2))
        using (var body = await Household.JsonAsync(me))
        {
            Assert.False(body.RootElement.GetProperty("mustChangePassword").GetBoolean());
            Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("recoveryNotice").ValueKind);
        }

        using var open = await house.Host.SendAsync(HttpMethod.Get, "/api/catalog/works", token2);
        Assert.Equal(HttpStatusCode.OK, open.StatusCode);
    }

    [Fact]
    public async Task Recovery_refuses_oneself_allows_another_administrator_and_is_for_administrators_only()
    {
        await using var house = await Household.StartAsync($"{Database}_rules");

        using (var self = await house.SendAsync(house.Admin, HttpMethod.Post, $"/api/identity/users/{house.Admin.Id}/password-reset", new { }))
        {
            Assert.Equal(HttpStatusCode.Conflict, self.StatusCode);
        }

        using (var selfTwoFactor = await house.SendAsync(house.Admin, HttpMethod.Post, $"/api/identity/users/{house.Admin.Id}/two-factor/reset"))
        {
            Assert.Equal(HttpStatusCode.Conflict, selfTwoFactor.StatusCode);
        }

        using (var unknown = await house.SendAsync(house.Admin, HttpMethod.Post, $"/api/identity/users/{Guid.NewGuid()}/password-reset", new { }))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }

        foreach (var uri in new[]
        {
            $"/api/identity/users/{house.Bea.Id}/password-reset",
            $"/api/identity/users/{house.Bea.Id}/two-factor/reset",
            $"/api/identity/users/{house.Bea.Id}/sessions/revoke",
        })
        {
            using var denied = await house.SendAsync(house.Ana, HttpMethod.Post, uri, new { });
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }

        // A member who is not enrolled has no second factor to clear.
        using (var none = await house.SendAsync(house.Admin, HttpMethod.Post, $"/api/identity/users/{house.Bea.Id}/two-factor/reset"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
        }
    }

    [Fact]
    public async Task Own_sessions_are_listed_with_a_label_and_can_be_ended_one_by_one_or_all_others()
    {
        await using var house = await Household.StartAsync($"{Database}_sessions");
        const string Firefox = "Mozilla/5.0 (X11; Linux x86_64; rv:130.0) Gecko/20100101 Firefox/130.0";
        var phone = await house.TokenAsync("ana", InstallationTestHost.Password, Firefox);
        var third = await house.TokenAsync("ana", InstallationTestHost.Password);

        string phoneSession;
        using (var list = await house.Host.SendAsync(HttpMethod.Get, "/api/identity/sessions", phone))
        using (var body = await Household.JsonAsync(list))
        {
            var rows = body.RootElement.EnumerateArray().ToList();
            Assert.Equal(3, rows.Count);
            var current = Assert.Single(rows, r => r.GetProperty("isCurrent").GetBoolean());
            Assert.Equal("Firefox on Linux", current.GetProperty("label").GetString());
            phoneSession = current.GetProperty("id").GetString()!;
            Assert.DoesNotContain("Mozilla", body.RootElement.GetRawText(), StringComparison.Ordinal);
        }

        // Somebody else's session reads as missing.
        using (var theirs = await house.Host.SendAsync(HttpMethod.Delete, $"/api/identity/sessions/{phoneSession}", house.Bea.Token))
        {
            Assert.Equal(HttpStatusCode.NotFound, theirs.StatusCode);
        }

        using (var ended = await house.Host.SendAsync(HttpMethod.Delete, $"/api/identity/sessions/{phoneSession}", third))
        {
            Assert.Equal(HttpStatusCode.NoContent, ended.StatusCode);
        }

        using (var gone = await house.Host.SendAsync(HttpMethod.Get, "/api/identity/me", phone))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, gone.StatusCode);
        }

        using (var others = await house.Host.SendAsync(HttpMethod.Post, "/api/identity/sessions/revoke-others", third))
        using (var body = await Household.JsonAsync(others))
        {
            Assert.Equal(HttpStatusCode.OK, others.StatusCode);
            Assert.Equal(1, body.RootElement.GetProperty("ended").GetInt32());
        }

        using (var original = await house.Host.SendAsync(HttpMethod.Get, "/api/identity/me", house.Ana.Token))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, original.StatusCode);
        }

        using (var current = await house.Host.SendAsync(HttpMethod.Get, "/api/identity/me", third))
        {
            Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        }

        // The administrator signs the account out everywhere.
        using (var everywhere = await house.SendAsync(house.Admin, HttpMethod.Post, $"/api/identity/users/{house.Ana.Id}/sessions/revoke", new { }))
        {
            Assert.Equal(HttpStatusCode.NoContent, everywhere.StatusCode);
        }

        using (var after = await house.Host.SendAsync(HttpMethod.Get, "/api/identity/me", third))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        }
    }

    [Fact]
    public async Task Changing_ones_own_password_ends_the_other_sessions_and_sign_in_does_not_reveal_whether_an_account_exists()
    {
        await using var house = await Household.StartAsync($"{Database}_change");
        var other = await house.TokenAsync("bea", InstallationTestHost.Password);

        using (var changed = await house.Host.SendAsync(
            HttpMethod.Post, "/api/identity/password", house.Bea.Token,
            new { currentPassword = InstallationTestHost.Password, newPassword = NewPassword }))
        {
            Assert.True(changed.IsSuccessStatusCode);
        }

        using (var old = await house.Host.SendAsync(HttpMethod.Get, "/api/identity/me", other))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
        }

        using (var oldPassword = await house.LoginAsync("bea", InstallationTestHost.Password))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, oldPassword.StatusCode);
        }

        using var unknown = await house.LoginAsync("nobody-here", "whatever it is");
        using var wrong = await house.LoginAsync("bea", "whatever it is");
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.Equal(await unknown.Content.ReadAsStringAsync(), await wrong.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_command_line_resets_a_locked_out_administrator_and_refuses_what_it_cannot_do()
    {
        await using var house = await Household.StartAsync($"{Database}_cli");
        var command = IdentityCommandLine.TryParse(["identity", "reset-password", "owner", "--password-stdin"]);
        Assert.NotNull(command);

        var exit = await command!.RunAsync(house.Host.Services, new StringReader(NewPassword));
        Assert.Equal(0, exit);

        using (var old = await house.Host.SendAsync(HttpMethod.Get, "/api/identity/me", house.Admin.Token))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
        }

        var token = await house.TokenAsync("owner", NewPassword);
        using (var me = await house.Host.SendAsync(HttpMethod.Get, "/api/identity/me", token))
        using (var body = await Household.JsonAsync(me))
        {
            Assert.True(body.RootElement.GetProperty("mustChangePassword").GetBoolean());
        }

        // Nothing piped in: the account must be left as it is, not given a password nobody is shown.
        var emptyInput = IdentityCommandLine.TryParse(["identity", "reset-password", "ana", "--password-stdin"]);
        Assert.Equal(2, await emptyInput!.RunAsync(house.Host.Services, new StringReader(string.Empty)));
        using (var untouched = await house.Host.SendAsync(HttpMethod.Get, "/api/identity/me", house.Ana.Token))
        {
            Assert.Equal(HttpStatusCode.OK, untouched.StatusCode);
        }

        var unknown = IdentityCommandLine.TryParse(["identity", "reset-password", "nobody-here", "--password-stdin"]);
        Assert.Equal(1, await unknown!.RunAsync(house.Host.Services, new StringReader(NewPassword)));
        var usage = IdentityCommandLine.TryParse(["identity", "reset-password"]);
        Assert.Equal(2, await usage!.RunAsync(house.Host.Services, new StringReader(string.Empty)));
        var notEnrolled = IdentityCommandLine.TryParse(["identity", "reset-two-factor", "ana"]);
        Assert.Equal(1, await notEnrolled!.RunAsync(house.Host.Services, new StringReader(string.Empty)));
    }

    [Fact]
    public async Task A_second_recovery_before_the_first_is_answered_is_told_together_and_each_one_is_logged()
    {
        await using var house = await Household.StartAsync($"{Database}_both");

        using (var scope = house.Host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var ana = await db.Users.SingleAsync(u => u.Id == house.Ana.Id);
            ana.TotpSecretCipher = [1, 2, 3];
            ana.TotpSecretNonce = [4, 5, 6];
            ana.TotpSecretKeyId = "test";
            ana.TotpConfirmedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }

        using var reset = await house.SendAsync(house.Admin, HttpMethod.Post, $"/api/identity/users/{house.Ana.Id}/password-reset", new { });
        string temporary;
        using (var body = await Household.JsonAsync(reset))
        {
            temporary = body.RootElement.GetProperty("temporaryPassword").GetString()!;
        }

        using (var cleared = await house.SendAsync(house.Admin, HttpMethod.Post, $"/api/identity/users/{house.Ana.Id}/two-factor/reset"))
        {
            Assert.Equal(HttpStatusCode.NoContent, cleared.StatusCode);
        }

        var token = await house.TokenAsync("ana", temporary);
        using (var me = await house.Host.SendAsync(HttpMethod.Get, "/api/identity/me", token))
        using (var body = await Household.JsonAsync(me))
        {
            Assert.Equal("BothReset", body.RootElement.GetProperty("recoveryNotice").GetProperty("kind").GetString());
        }

        // The entries are written with the change itself, so a recovery is never without its record.
        using var audit = await house.SendAsync(house.Admin, HttpMethod.Get, "/api/operations/audit?limit=50");
        var text = await audit.Content.ReadAsStringAsync();
        Assert.Contains("account.password_reset", text, StringComparison.Ordinal);
        Assert.Contains("account.two_factor_reset", text, StringComparison.Ordinal);
    }
}

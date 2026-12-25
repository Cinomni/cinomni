using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Cryptography;
using Cinomni.Kernel.Security;
using Cinomni.Operations.Settings;

namespace Cinomni.Host.Tests;

/// <summary>
/// The second factor over real HTTP: enrolling, signing in with the authenticator and with a recovery code,
/// each code good for one use, and an administrator clearing it for somebody who lost the device. The codes
/// are computed here from the secret the server returned, the way an authenticator application does.
/// </summary>
[Trait("Category", "RequiresDatabase")]
[Collection(MasterKeyCollection.Serial)]
public sealed class SecondFactorHttpTests
{
    private const string MasterKey = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";

    [Fact]
    public async Task A_recovery_code_opens_the_account_once_and_an_administrator_can_clear_the_second_factor()
    {
        var name = SecretMasterKey.EnvironmentVariableName;
        var previous = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, MasterKey);
        try
        {
            await using var house = await Household.StartAsync(
                "cinomni_test_host_second_factor",
                // More sign-ins in a minute than the anonymous budget lets one address make.
                configuration: new Dictionary<string, string?> { ["Security:AnonymousRateLimit:Permits"] = "100" });
            var (secret, recoveryCodes) = await EnrolAsync(house);

            // The password alone no longer opens a session.
            var challenge = await ChallengeAsync(house);
            await RefusedAsync(house, challenge, "000000");

            var token = await RedeemAsync(house, challenge, recoveryCodes[0]);
            using (var me = await house.Host.SendAsync(HttpMethod.Get, "/api/identity/me", token))
            {
                Assert.Equal(HttpStatusCode.OK, me.StatusCode);
            }

            // Used once: neither the code nor the challenge opens a second one.
            await RefusedAsync(house, await ChallengeAsync(house), recoveryCodes[0]);
            await RefusedAsync(house, challenge, recoveryCodes[1]);

            // The authenticator, with the code of the next half minute: the current one was spent enrolling.
            var next = Code(secret, steps: 1);
            await RedeemAsync(house, await ChallengeAsync(house), next);
            await RefusedAsync(house, await ChallengeAsync(house), next);

            // The device is lost. The administrator sees who has a second factor, and clears it.
            var halfway = await ChallengeAsync(house);
            Assert.True(await HasSecondFactorAsync(house));
            using (var reset = await house.SendAsync(
                house.Admin, HttpMethod.Post, $"/api/identity/users/{house.Ana.Id}/two-factor/reset", new { }))
            {
                Assert.True(reset.IsSuccessStatusCode, await reset.Content.ReadAsStringAsync());
            }

            Assert.False(await HasSecondFactorAsync(house));
            await RefusedAsync(house, halfway, recoveryCodes[2]);
            using (var old = await house.Host.SendAsync(HttpMethod.Get, "/api/identity/me", token))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
            }

            // The password is enough again, and the account is told what was done to it.
            using var notified = await house.Host.SendAsync(
                HttpMethod.Get, "/api/identity/me", await house.TokenAsync("ana", InstallationTestHost.Password));
            using var body = await Household.JsonAsync(notified);
            Assert.Equal("TwoFactorReset", body.RootElement.GetProperty("recoveryNotice").GetProperty("kind").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, previous);
        }
    }

    private static async Task<(string Secret, string[] RecoveryCodes)> EnrolAsync(Household house)
    {
        string secret;
        using (var begun = await house.SendAsync(
            house.Ana, HttpMethod.Post, "/api/identity/two-factor/enroll", new { password = InstallationTestHost.Password }))
        {
            Assert.True(begun.IsSuccessStatusCode, await begun.Content.ReadAsStringAsync());
            using var body = await Household.JsonAsync(begun);
            secret = body.RootElement.GetProperty("secret").GetString()!;
        }

        using var confirmed = await house.SendAsync(
            house.Ana, HttpMethod.Post, "/api/identity/two-factor/confirm", new { code = Code(secret) });
        Assert.True(confirmed.IsSuccessStatusCode, await confirmed.Content.ReadAsStringAsync());
        using var codes = await Household.JsonAsync(confirmed);
        return (secret, [.. codes.RootElement.GetProperty("recoveryCodes").EnumerateArray().Select(c => c.GetString()!)]);
    }

    /// <summary>The first half of a sign-in: the password is right, and that is not a session.</summary>
    private static async Task<string> ChallengeAsync(Household house)
    {
        using var response = await house.LoginAsync("ana", InstallationTestHost.Password);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = await Household.JsonAsync(response);
        Assert.True(body.RootElement.GetProperty("twoFactorRequired").GetBoolean());
        Assert.False(body.RootElement.TryGetProperty("token", out _));
        return body.RootElement.GetProperty("challenge").GetString()!;
    }

    private static async Task<string> RedeemAsync(Household house, string challenge, string code)
    {
        using var response = await house.SendAsync(null, HttpMethod.Post, "/api/identity/login/two-factor", new { challenge, code });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        using var body = await Household.JsonAsync(response);
        return body.RootElement.GetProperty("token").GetString()!;
    }

    private static async Task RefusedAsync(Household house, string challenge, string code)
    {
        using var response = await house.SendAsync(null, HttpMethod.Post, "/api/identity/login/two-factor", new { challenge, code });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static async Task<bool> HasSecondFactorAsync(Household house)
    {
        using var response = await house.GetAsync(house.Admin, "/api/identity/users");
        using var body = await Household.JsonAsync(response);
        return body.RootElement.EnumerateArray()
            .Single(u => u.GetProperty("id").GetString() == house.Ana.Id.ToString())
            .GetProperty("twoFactorEnabled").GetBoolean();
    }

    /// <summary>RFC 6238 with the parameters every authenticator application assumes.</summary>
    [SuppressMessage("Security", "CA5350", Justification = "HMAC-SHA1 is what RFC 6238 and authenticator applications use.")]
    private static string Code(string secret, int steps = 0)
    {
        const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var key = new List<byte>();
        var (buffer, bits) = (0, 0);
        foreach (var letter in secret.TrimEnd('='))
        {
            buffer = (buffer << 5) | Alphabet.IndexOf(letter, StringComparison.Ordinal);
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                key.Add((byte)(buffer >> bits));
                buffer &= (1 << bits) - 1;
            }
        }

        var counter = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, (DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30) + steps);
        var hash = HMACSHA1.HashData(key.ToArray(), counter);
        var number = BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(hash[^1] & 0x0F)) & 0x7FFFFFFF;
        return (number % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }
}

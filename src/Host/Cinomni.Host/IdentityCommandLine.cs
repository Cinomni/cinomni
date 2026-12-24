using Cinomni.Identity.Application;
using Cinomni.Identity.Contracts;
using Cinomni.Kernel.Audit;

namespace Cinomni.Host;

/// <summary>
/// The Host's <c>identity</c> verbs: <c>reset-password</c> and <c>reset-two-factor</c>. They are the way
/// back for the administrator who is locked out of the only account that could recover anybody else,
/// and they exist as a command rather than a route for the reason the backup verbs do: whoever can run
/// one already has the node, and no network path should be able to take over an account.
/// <para>
/// They do exactly what an administrator's recovery does through the web — end every session, make the
/// member choose a password before anything else, leave the notice, record it in the activity log — so
/// there is one definition of recovery. They talk to the database only, so the installation may be
/// stopped or running; a running one picks the change up on the next request.
/// </para>
/// </summary>
internal sealed record IdentityCommandLine(string Verb, string? Username, bool PasswordFromStandardInput, string[] HostArguments)
{
    private const string RootVerb = "identity";

    private static readonly string[] Verbs = ["reset-password", "reset-two-factor"];

    private const int UsageExitCode = 2;

    /// <summary>Null when this is a normal start.</summary>
    public static IdentityCommandLine? TryParse(string[] args)
    {
        if (args.Length == 0 || !string.Equals(args[0], RootVerb, StringComparison.Ordinal))
        {
            return null;
        }

        var verb = args.Length > 1 ? args[1] : string.Empty;
        var consumed = 2;

        string? username = null;
        if (args.Length > 2 && !args[2].StartsWith('-'))
        {
            username = args[2];
            consumed = 3;
        }

        var rest = args.Skip(Math.Min(consumed, args.Length)).ToList();
        var fromStdin = rest.Remove("--password-stdin");
        return new IdentityCommandLine(verb, username, fromStdin, [.. rest]);
    }

    /// <summary>0 on success, 1 on a refusal, 2 on a usage mistake.</summary>
    public async Task<int> RunAsync(IServiceProvider services, TextReader input, CancellationToken cancellationToken = default)
    {
        if (!Verbs.Contains(Verb, StringComparer.Ordinal) || string.IsNullOrWhiteSpace(Username))
        {
            Console.Error.WriteLine(
                $"Usage: {RootVerb} reset-password <username> [--password-stdin]  |  {RootVerb} reset-two-factor <username>");
            return UsageExitCode;
        }

        await using var scope = services.CreateAsyncScope();
        var recovery = scope.ServiceProvider.GetRequiredService<IAccountRecovery>();
        var audit = scope.ServiceProvider.GetRequiredService<IAdminAudit>();

        if (await recovery.FindAsync(Username, cancellationToken) is not { } target)
        {
            Console.Error.WriteLine("No account has that name.");
            return 1;
        }

        if (Verb == "reset-password")
        {
            // Read from standard input, never from the argument list: arguments are visible to every
            // user of the machine in the process table.
            var chosen = PasswordFromStandardInput ? await input.ReadLineAsync(cancellationToken) : null;
            var result = await recovery.ResetPasswordAsync(target, actor: null, chosen, cancellationToken);
            if (result.IsFailure)
            {
                Console.Error.WriteLine($"Not changed: {result.Error.Message}");
                return 1;
            }

            await audit.RecordAsync(
                new AdminAuditEntry(null, "account.password_reset", "user", target.ToString(), Detail: "command line"),
                cancellationToken);

            if (PasswordFromStandardInput)
            {
                Console.WriteLine("The password was set.");
            }
            else
            {
                Console.WriteLine($"Temporary password: {result.Value}");
            }

            Console.WriteLine("The account was signed out everywhere and must choose its own password at the next sign-in.");
            return 0;
        }

        var cleared = await recovery.ResetTwoFactorAsync(target, actor: null, cancellationToken);
        if (cleared.IsFailure)
        {
            Console.Error.WriteLine($"Not changed: {cleared.Error.Message}");
            return 1;
        }

        await audit.RecordAsync(
            new AdminAuditEntry(null, "account.two_factor_reset", "user", target.ToString(), Detail: "command line"),
            cancellationToken);
        Console.WriteLine("Two-step sign-in was removed. The account was signed out everywhere and must choose a new password.");
        return 0;
    }
}

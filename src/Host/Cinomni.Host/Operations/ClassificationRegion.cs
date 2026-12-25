using Cinomni.Catalog.Contracts;
using Cinomni.Metadata.Application;
using Cinomni.Operations.Settings;

namespace Cinomni.Host.Operations;

/// <summary>
/// Holds the classification region to the regions there is a list of age ratings for. Metadata reads ratings by
/// region and Catalog orders them, and neither knows the other, so the rule that needs both lives here.
/// <para>
/// It judges a change and nothing else. A region that is stored already, or that the environment fixes, still
/// starts the installation and still behaves as it did, because refusing to start would take the library away and
/// replacing the value would decide for the administrator; the attention list names it instead.
/// </para>
/// </summary>
internal static class ClassificationRegion
{
    private static readonly string Key = ContentRatingSettingDefinitions.Region.Key;

    public static IServiceCollection AddClassificationRegionCheck(this IServiceCollection services) =>
        services.AddSingleton(new SettingsCheckRegistration([Key], Check));

    /// <summary>Whether a region is chosen that no list of age ratings exists for. No region at all is a choice of its own.</summary>
    public static bool IsUnsupported(string? region) =>
        !string.IsNullOrWhiteSpace(region) && !ContentRatingScale.HasLadder(region);

    private static IEnumerable<SettingError> Check(SettingsView candidate)
    {
        if (!IsUnsupported(candidate.GetString(ContentRatingSettingDefinitions.Region)))
        {
            return [];
        }

        return
        [
            new SettingError(
                [Key],
                "settings.not_a_member",
                $"There is no list of age ratings for that region. Choose one of {string.Join(", ", ContentRatingScale.Regions)}, "
                + "or leave it empty to read no age ratings."),
        ];
    }
}

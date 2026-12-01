using SkyCareer.Domain.Career;

namespace SkyCareer.Domain.Finance;

/// <summary>
/// Career pace: <see cref="CareerPace.Realistic"/> pays real-world rates; faster paces multiply mission pay and the
/// starting capital, while costs, aircraft prices and lease rates stay realistic. So profit grows faster than the factor.
/// </summary>
public static class CareerPaces
{
    public const decimal RealisticStartingCash = 350_000m;

    public static IReadOnlyList<CareerPace> All { get; } = Enum.GetValues<CareerPace>();

    public static decimal Factor(CareerPace pace) => pace switch
    {
        CareerPace.Relaxed => 2m,
        CareerPace.Fast => 3m,
        CareerPace.Rapid => 5m,
        CareerPace.Arcade => 10m,
        _ => 1m
    };

    /// <summary>Multiplier on mission pay, fixed in each offer when it is generated.</summary>
    public static decimal PayFactor(CareerPace pace) => Factor(pace);

    public static decimal StartingCash(CareerPace pace) => RealisticStartingCash * Factor(pace);
}

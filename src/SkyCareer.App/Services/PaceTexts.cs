using SkyCareer.Domain.Career;
using SkyCareer.Domain.Finance;
using SkyCareer.Localization;

namespace SkyCareer.App.Services;

/// <summary>Display texts of the career pace.</summary>
public static class PaceTexts
{
    public static string Name(CareerPace pace) => pace switch
    {
        CareerPace.Relaxed => L.T("Relaxed"),
        CareerPace.Fast => L.T("Fast"),
        CareerPace.Rapid => L.T("Rapid"),
        CareerPace.Arcade => L.T("Arcade"),
        _ => L.T("Realistic")
    };

    /// <summary>"Fast – pay ×3, 1,050,000 € starting capital".</summary>
    public static string Option(CareerPace pace) =>
        L.F("{0} – pay ×{1:0.#}, {2} starting capital", Name(pace), CareerPaces.PayFactor(pace), L.Eur(CareerPaces.StartingCash(pace)));
}
